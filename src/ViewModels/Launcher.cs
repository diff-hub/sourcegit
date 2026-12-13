using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using Avalonia.Collections;
using Avalonia.Threading;

using CommunityToolkit.Mvvm.ComponentModel;

namespace SourceGit.ViewModels
{
    // One use of a repository tab: which workspace it was in and which repository it showed.
    public record TabVisit(Workspace Workspace, string RepoId);

    // How a TabVisit is stored in preference.json. Workspaces have no id and their names are not unique.
    public record SavedTabVisit(int WorkspaceIndex, string RepoId);

    public class Launcher : ObservableObject
    {
        public string Title
        {
            get => _title;
            private set => SetProperty(ref _title, value);
        }

        public AvaloniaList<LauncherPage> Pages
        {
            get;
            private set;
        }

        public Workspace ActiveWorkspace
        {
            get => _activeWorkspace;
            private set => SetProperty(ref _activeWorkspace, value);
        }

        public LauncherPage ActivePage
        {
            get => _activePage;
            set
            {
                if (SetProperty(ref _activePage, value))
                    PostActivePageChanged();
            }
        }

        public ICommandPalette CommandPalette
        {
            get => _commandPalette;
            set => SetProperty(ref _commandPalette, value);
        }

        public Launcher(string startupRepo)
        {
            Models.Notification.Raised += DispatchNotification;
            _ignoreIndexChange = true;

            ActiveWorkspace = Preferences.Instance.GetActiveWorkspace();
            Pages = new AvaloniaList<LauncherPage>();
            AddNewTab();

            RestoreTabs(ActiveWorkspace.Repositories.ToArray());

            _ignoreIndexChange = false;

            if (!TryOpenRepositoryFromPath(startupRepo))
            {
                var activeIdx = ActiveWorkspace.ActiveIdx;
                if (activeIdx > 0 && activeIdx < Pages.Count)
                    ActivePage = Pages[activeIdx];
                else
                    ActivePage = Pages[0];
            }

            PostActivePageChanged();
        }

        public bool TryOpenRepositoryFromPath(string repo)
        {
            if (Models.RemoteRepo.IsRemote(repo))
            {
                var remoteNode = Preferences.Instance.FindOrAddNodeByRepositoryPath(Models.RemoteRepo.Normalize(repo), null, false);
                Welcome.Instance.Refresh();
                OpenRepositoryInTab(remoteNode, null);
                return true;
            }

            if (!string.IsNullOrEmpty(repo) && Models.RepoFS.DirectoryExists(repo))
            {
                var test = new Commands.QueryRepositoryRootPath(repo).GetResult();
                if (test.IsSuccess && !string.IsNullOrEmpty(test.StdOut))
                {
                    var node = Preferences.Instance.FindOrAddNodeByRepositoryPath(test.StdOut.Trim(), null, false);
                    Welcome.Instance.Refresh();
                    OpenRepositoryInTab(node, null);
                    return true;
                }
                else
                {
                    if (ActivePage is not { Data: Welcome { }, Popup: null })
                        AddNewTab();

                    ActivePage.Popup = new Init(ActivePage.Node.Id, repo, null, 0, test.StdErr ?? "Unknown error occurred while opening the repository.");
                    return true;
                }
            }

            return false;
        }

        public void CloseAll()
        {
            _ignoreIndexChange = true;

            foreach (var one in Pages)
                CloseRepositoryInTab(one, false);

            _ignoreIndexChange = false;
        }

        public void SwitchWorkspace(Workspace to)
        {
            if (to == null || to.IsActive)
                return;

            _ignoreIndexChange = true;

            var pref = Preferences.Instance;
            foreach (var w in pref.Workspaces)
                w.IsActive = false;

            ActiveWorkspace = to;
            to.IsActive = true;

            _cyclePages = null;

            foreach (var one in Pages)
                CloseRepositoryInTab(one, false);

            Pages.Clear();
            AddNewTab();

            RestoreTabs(to.Repositories.ToArray());

            var activeIdx = to.ActiveIdx;
            if (activeIdx >= 0 && activeIdx < Pages.Count)
                ActivePage = Pages[activeIdx];
            else
                ActivePage = Pages[0];

            _ignoreIndexChange = false;
            PostActivePageChanged();
            Preferences.Instance.Save();
            GC.Collect();
        }

        public void AddNewTab()
        {
            var page = new LauncherPage();
            Pages.Add(page);
            ActivePage = page;
        }

        public void MoveTab(LauncherPage from, LauncherPage to)
        {
            _ignoreIndexChange = true;

            var fromIdx = Pages.IndexOf(from);
            var toIdx = Pages.IndexOf(to);
            Pages.Move(fromIdx, toIdx);

            SyncWorkspaceRepositories();

            _ignoreIndexChange = false;
            ActivePage = from;
        }

        public void GotoNextTab()
        {
            if (Pages.Count == 1)
                return;

            var activeIdx = Pages.IndexOf(_activePage);
            var nextIdx = (activeIdx + 1) % Pages.Count;
            ActivePage = Pages[nextIdx];
        }

        public void GotoPrevTab()
        {
            if (Pages.Count == 1)
                return;

            var activeIdx = Pages.IndexOf(_activePage);
            var prevIdx = activeIdx == 0 ? Pages.Count - 1 : activeIdx - 1;
            ActivePage = Pages[prevIdx];
        }

        // Pages of the active workspace, the most recently used first. Pages that were never
        // activated (restored on startup) follow in tab-bar order.
        public List<LauncherPage> GetRecentPages()
        {
            var pages = new List<LauncherPage>();
            foreach (var visit in _recentVisits)
            {
                if (visit.Workspace != _activeWorkspace)
                    continue;

                var page = FindPage(visit.RepoId);
                if (page != null && !pages.Contains(page))
                    pages.Add(page);
            }

            foreach (var page in Pages)
            {
                if (!pages.Contains(page))
                    pages.Add(page);
            }

            return pages;
        }

        // Recently used repositories from every workspace, the most recent first, without the active one.
        public List<TabVisit> GetRecentVisits(int max)
        {
            PruneHistory();

            var current = CurrentVisit();
            var visits = new List<TabVisit>();
            foreach (var visit in _recentVisits)
            {
                if (visit == current)
                    continue;

                // E.g. a worktree that was removed since.
                if (!Models.RemoteRepo.IsRemote(visit.RepoId) && !Directory.Exists(visit.RepoId))
                    continue;

                visits.Add(visit);
                if (visits.Count >= max)
                    break;
            }

            return visits;
        }

        // Switches to the visit's workspace when needed, then to its tab (reopening it if it was closed).
        public void OpenRecentVisit(TabVisit visit)
        {
            ActivateVisit(visit);
        }

        public void GoBackInTabHistory()
        {
            PruneHistory();

            // The welcome page is not part of the history: going back from it returns to the last repository.
            var idx = CurrentVisit() == null ? _navIndex : _navIndex - 1;
            if (idx >= 0)
                NavigateTabHistory(idx);
        }

        public void GoForwardInTabHistory()
        {
            PruneHistory();
            if (_navIndex >= 0 && _navIndex < _navHistory.Count - 1)
                NavigateTabHistory(_navIndex + 1);
        }

        // Ctrl+Tab in "last used" mode. The first call snapshots the recently used order; each further call
        // (while Ctrl is held) moves one step deeper. EndRecentTabCycle commits the reached tab as the latest one.
        public void CycleRecentTabs(bool backward)
        {
            if (_cyclePages == null)
            {
                var pages = GetRecentPages();
                pages.Remove(_activePage);
                pages.Insert(0, _activePage);
                _cyclePages = pages;
                _cycleIdx = 0;
            }

            var count = _cyclePages.Count;
            for (var i = 0; i < count - 1; i++)
            {
                _cycleIdx = backward ? (_cycleIdx + count - 1) % count : (_cycleIdx + 1) % count;
                var page = _cyclePages[_cycleIdx];
                if (!Pages.Contains(page))
                    continue;

                _isCyclingRecentTabs = true;
                ActivePage = page;
                _isCyclingRecentTabs = false;
                return;
            }
        }

        public void EndRecentTabCycle()
        {
            if (_cyclePages == null)
                return;

            _cyclePages = null;
            if (_activePage != null)
                RecordTabVisit(_activePage);
        }

        public void CloseTab(LauncherPage page)
        {
            if (Pages.Count == 1)
            {
                var last = Pages[0];
                if (last.Data is RemotePlaceholder lastPlaceholder)
                {
                    _activeWorkspace.Repositories.Clear();
                    _activeWorkspace.ActiveIdx = 0;
                    lastPlaceholder.Dispose();

                    Welcome.Instance.ClearSearchFilter();
                    last.Node = new RepositoryNode() { Id = Guid.NewGuid().ToString() };
                    last.Data = Welcome.Instance;
                    last.Popup?.Cleanup();
                    last.Popup = null;

                    PostActivePageChanged();
                    return;
                }

                if (last.Data is Repository repo)
                {
                    _activeWorkspace.Repositories.Clear();
                    _activeWorkspace.ActiveIdx = 0;

                    if (last.Node.IsUnmanaged)
                        last.Node.SaveMinimalInfo(repo.GitDir);
                    repo.Close();

                    Welcome.Instance.ClearSearchFilter();
                    last.Node = new RepositoryNode() { Id = Guid.NewGuid().ToString() };
                    last.Data = Welcome.Instance;
                    last.Popup?.Cleanup();
                    last.Popup = null;

                    PostActivePageChanged();
                    GC.Collect();
                }
                else
                {
                    App.Quit(0);
                }

                return;
            }

            page ??= _activePage;

            var removeIdx = Pages.IndexOf(page);
            var activeIdx = Pages.IndexOf(_activePage);
            if (removeIdx == activeIdx)
                ActivePage = Pages[removeIdx > 0 ? removeIdx - 1 : removeIdx + 1];

            CloseRepositoryInTab(page);
            Pages.RemoveAt(removeIdx);
            GC.Collect();
        }

        public void CloseOtherTabs()
        {
            if (Pages.Count == 1)
                return;

            _ignoreIndexChange = true;

            var id = ActivePage.Node.Id;
            foreach (var one in Pages)
            {
                if (one.Node.Id != id)
                    CloseRepositoryInTab(one);
            }

            Pages = new AvaloniaList<LauncherPage> { ActivePage };
            OnPropertyChanged(nameof(Pages));

            _activeWorkspace.ActiveIdx = 0;
            _ignoreIndexChange = false;
            GC.Collect();
        }

        public void CloseRightTabs()
        {
            _ignoreIndexChange = true;

            var endIdx = Pages.IndexOf(ActivePage);
            for (var i = Pages.Count - 1; i > endIdx; i--)
            {
                CloseRepositoryInTab(Pages[i]);
                Pages.Remove(Pages[i]);
            }

            _ignoreIndexChange = false;
            GC.Collect();
        }

        public void OpenRepositoryInTab(string repo, LauncherPage page)
        {
            OpenRepositoryInTab(FindOrCreateNode(repo), null);
        }

        // If the repository is not open here but belongs to another workspace,
        // switch to that workspace instead of adding it to the current one.
        public void OpenRepositoryInOwnerWorkspace(RepositoryNode node)
        {
            var id = Normalize(node.Id);
            var inCurrent = Pages.Any(p => p.Node.Id == node.Id) ||
                _activeWorkspace.Repositories.Any(r => Normalize(r) == id);

            if (!inCurrent)
            {
                var owner = Preferences.Instance.Workspaces.Find(w =>
                    w != _activeWorkspace && w.Repositories.Any(r => Normalize(r) == id));

                if (owner != null)
                {
                    // The tab restored by the switch is only a step on the way: keep it out of the history.
                    _suppressVisitRecording = true;
                    SwitchWorkspace(owner);
                    _suppressVisitRecording = false;
                }
            }

            OpenRepositoryInTab(node, null);
            RecordTabVisit(_activePage);

            static string Normalize(string path) => path.Replace('\\', '/').TrimEnd('/');
        }

        public void OpenRepositoryInTab(RepositoryNode node, LauncherPage page)
        {
            foreach (var one in Pages)
            {
                if (one.Node.Id == node.Id)
                {
                    ActivePage = one;
                    return;
                }
            }

            OpenRepositoryInPage(node, page);
        }

        // Restores the saved tabs of a workspace without opening them: each tab gets a PendingRepository that is
        // opened when the tab is first activated (see PostActivePageChanged).
        private void RestoreTabs(string[] repos)
        {
            var restored = false;
            foreach (var repo in repos)
            {
                var node = FindOrCreateNode(repo);
                if (Pages.Any(p => p.Node.Id == node.Id))
                    continue;

                if (!Models.RemoteRepo.IsRemote(node.Id))
                {
                    if (!Directory.Exists(node.Id))
                    {
                        _activePage.Notifications.Add(new Models.Notification
                        {
                            Group = node.Id,
                            Message = "Repository does NOT exist any more. Please remove it.",
                            IsError = true,
                        });
                        continue;
                    }

                    // Unmanaged nodes keep their name and bookmark in the git dir; load them so the tab looks right.
                    if (node.IsUnmanaged)
                    {
                        var isBare = new Commands.IsBareRepository(node.Id).GetResult();
                        var gitDir = isBare ? node.Id : GetRepositoryGitDir(node.Id);
                        if (!string.IsNullOrEmpty(gitDir))
                            node.LoadMinimalInfo(gitDir);
                    }
                }

                var pending = new PendingRepository(node);
                if (_activePage.Node.IsRepository)
                {
                    Pages.Add(new LauncherPage(node, null) { Data = pending });
                }
                else
                {
                    _activePage.Node = node;
                    _activePage.Data = pending;
                }

                restored = true;
            }

            if (restored)
                SyncWorkspaceRepositories();
        }

        private RepositoryNode FindOrCreateNode(string repo)
        {
            var normalizedPath = repo.Replace('\\', '/').TrimEnd('/');
            return Preferences.Instance.FindNode(normalizedPath) ?? new RepositoryNode
            {
                Id = normalizedPath,
                Name = Path.GetFileName(normalizedPath),
                Bookmark = 0,
                IsRepository = true,
                IsUnmanaged = true
            };
        }

        private void OpenRepositoryInPage(RepositoryNode node, LauncherPage page)
        {
            if (Models.RemoteRepo.IsRemote(node.Id))
            {
                OpenRemoteRepositoryInTab(node, page);
                return;
            }

            if (!Directory.Exists(node.Id))
            {
                ActivePage.Notifications.Add(new Models.Notification
                {
                    Group = node.Id,
                    Message = "Repository does NOT exist any more. Please remove it.",
                    IsError = true,
                });
                return;
            }

            var isBare = new Commands.IsBareRepository(node.Id).GetResult();
            var gitDir = isBare ? node.Id : GetRepositoryGitDir(node.Id);
            if (string.IsNullOrEmpty(gitDir))
            {
                ActivePage.Notifications.Add(new Models.Notification
                {
                    Group = node.Id,
                    Message = "Given path is not a valid git repository!",
                    IsError = true,
                });
                return;
            }

            if (node.IsUnmanaged)
                node.LoadMinimalInfo(gitDir);

            var repo = new Repository(isBare, node.Id, gitDir);
            repo.Open();

            if (page == null)
            {
                if (_activePage == null || _activePage.Node.IsRepository)
                {
                    page = new LauncherPage(node, repo);
                    Pages.Add(page);
                }
                else
                {
                    page = _activePage;
                    page.Node = node;
                    page.Data = repo;
                }
            }
            else
            {
                page.Node = node;
                page.Data = repo;
            }

            SyncWorkspaceRepositories();

            if (_activePage == page)
                PostActivePageChanged();
            else
                ActivePage = page;
        }

        private void OpenRemoteRepositoryInTab(RepositoryNode node, LauncherPage page)
        {
            var placeholder = new RemotePlaceholder(node, LoadRemoteRepositoryAsync);
            if (page == null)
            {
                if (_activePage == null || _activePage.Node.IsRepository)
                {
                    page = new LauncherPage(node, null) { Data = placeholder };
                    Pages.Add(page);
                }
                else
                {
                    page = _activePage;
                    page.Node = node;
                    page.Data = placeholder;
                }
            }
            else
            {
                page.Node = node;
                page.Data = placeholder;
            }

            SyncWorkspaceRepositories();

            if (_activePage == page)
                PostActivePageChanged();
            else
                ActivePage = page;

            _ = LoadRemoteRepositoryAsync(placeholder);
        }

        // Connects to the host and swaps the placeholder for the real repository. Safe to call repeatedly (Retry,
        // host came back online); does nothing if the tab was closed or already loaded meanwhile.
        private async Task LoadRemoteRepositoryAsync(RemotePlaceholder placeholder)
        {
            if (placeholder.IsOpening)
                return;

            placeholder.IsOpening = true;
            placeholder.OpenError = null;

            var node = placeholder.Node;
            var online = await placeholder.Host.ConnectAsync(placeholder.Host.IsOffline);
            if (!online)
            {
                placeholder.IsOpening = false;
                return;
            }

            string gitDir = null;
            Repository repo = null;
            string error = null;
            await Task.Run(() =>
            {
                try
                {
                    gitDir = new Commands.QueryGitDir(node.Id).GetResult();
                    if (string.IsNullOrEmpty(gitDir))
                    {
                        error = placeholder.Host.IsOnline
                            ? "The folder does not exist on the host or is not a git repository."
                            : null;
                        return;
                    }

                    repo = new Repository(false, node.Id, gitDir);
                }
                catch (Exception e)
                {
                    error = e.Message;
                }
            });

            placeholder.IsOpening = false;
            if (repo == null)
            {
                placeholder.OpenError = error;
                return;
            }

            var page = Pages.FirstOrDefault(p => p.Data == placeholder);
            if (page == null)
                return;

            if (node.IsUnmanaged)
                node.LoadMinimalInfo(gitDir);

            repo.Open();
            page.Data = repo;
            placeholder.Dispose();

            if (_activePage == page)
                PostActivePageChanged();
            else
                repo.SetActive(false);
        }

        private void SyncWorkspaceRepositories()
        {
            _activeWorkspace.Repositories.Clear();
            foreach (var p in Pages)
            {
                if (p.Data is Repository r)
                    _activeWorkspace.Repositories.Add(r.FullPath);
                else if (p.Data is RemotePlaceholder ph)
                    _activeWorkspace.Repositories.Add(ph.Node.Id);
                else if (p.Data is PendingRepository pending)
                    _activeWorkspace.Repositories.Add(pending.Node.Id);
            }
        }

        private void DispatchNotification(Models.Notification notification)
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.Invoke(() => DispatchNotification(notification));
                return;
            }

            if (string.IsNullOrEmpty(notification.Group))
            {
                _activePage?.Notifications.Add(notification);
                return;
            }

            foreach (var page in Pages)
            {
                var id = page.Node.Id.Replace('\\', '/').TrimEnd('/');
                if (id.Equals(notification.Group, StringComparison.OrdinalIgnoreCase))
                {
                    page.Notifications.Add(notification);
                    return;
                }
            }

            _activePage?.Notifications.Add(notification);
        }

        private string GetRepositoryGitDir(string repo)
        {
            if (Models.RemoteRepo.IsRemote(repo))
                return new Commands.QueryGitDir(repo).GetResult();

            var fullpath = Path.Combine(repo, ".git");
            if (Directory.Exists(fullpath))
            {
                if (Directory.Exists(Path.Combine(fullpath, "refs")) &&
                    Directory.Exists(Path.Combine(fullpath, "objects")) &&
                    File.Exists(Path.Combine(fullpath, "HEAD")))
                    return fullpath;

                return null;
            }

            if (File.Exists(fullpath))
            {
                var redirect = File.ReadAllText(fullpath).Trim();
                if (redirect.StartsWith("gitdir: ", StringComparison.Ordinal))
                    redirect = redirect.Substring(8);

                if (!Path.IsPathRooted(redirect))
                    redirect = Path.GetFullPath(Path.Combine(repo, redirect));

                if (Directory.Exists(redirect))
                    return redirect;

                return null;
            }

            return new Commands.QueryGitDir(repo).GetResult();
        }

        private void CloseRepositoryInTab(LauncherPage page, bool removeFromWorkspace = true)
        {
            if (page.Data is PendingRepository pending && removeFromWorkspace)
                _activeWorkspace.Repositories.Remove(pending.Node.Id);

            if (page.Data is RemotePlaceholder placeholder)
            {
                if (removeFromWorkspace)
                    _activeWorkspace.Repositories.Remove(placeholder.Node.Id);
                placeholder.Dispose();
            }

            if (page.Data is Repository repo)
            {
                if (removeFromWorkspace)
                    _activeWorkspace.Repositories.Remove(repo.FullPath);

                if (page.Node.IsUnmanaged)
                    page.Node.SaveMinimalInfo(repo.GitDir);

                repo.Close();
            }

            page.Popup?.Cleanup();
            page.Popup = null;
            page.Data = null;
        }

        public void SetWindowMinimized(bool minimized)
        {
            if (_isWindowMinimized == minimized)
                return;

            _isWindowMinimized = minimized;
            UpdateRepositoriesActiveState();
        }

        // Only the visible repository refreshes at full rate; the others defer until they are activated.
        private void UpdateRepositoriesActiveState()
        {
            foreach (var page in Pages)
            {
                if (page.Data is Repository repo)
                    repo.SetActive(!_isWindowMinimized && page == _activePage);
            }
        }

        private void PostActivePageChanged()
        {
            UpdateRepositoriesActiveState();

            if (_ignoreIndexChange)
                return;

            if (_activePage is { Data: PendingRepository pending })
            {
                // First activation of a restored tab. Opening it calls back into this method with the new data.
                OpenRepositoryInPage(pending.Node, _activePage);
                if (_activePage.Data is not PendingRepository)
                    return;

                // It could not be opened (the error is in the page's notifications): show the welcome page instead.
                Welcome.Instance.ClearSearchFilter();
                _activePage.Node = new RepositoryNode() { Id = Guid.NewGuid().ToString() };
                _activePage.Data = Welcome.Instance;
                SyncWorkspaceRepositories();
            }

            if (_activePage is { Data: Repository repo })
                _activeWorkspace.ActiveIdx = _activeWorkspace.Repositories.IndexOf(repo.FullPath);
            else if (_activePage is { Data: RemotePlaceholder ph })
                _activeWorkspace.ActiveIdx = _activeWorkspace.Repositories.IndexOf(ph.Node.Id);

            var builder = new StringBuilder(512);
            builder.Append(string.IsNullOrEmpty(_activePage.Node.Name) ? "Repositories" : _activePage.Node.Name);

            var workspaces = Preferences.Instance.Workspaces;
            if (workspaces.Count == 0 || workspaces.Count > 1 || workspaces[0] != _activeWorkspace)
                builder.Append(" - ").Append(_activeWorkspace.Name);

            Title = builder.ToString();
            CommandPalette = null;

            if (!_isCyclingRecentTabs)
                RecordTabVisit(_activePage);
        }

        private void RecordTabVisit(LauncherPage page)
        {
            if (_suppressVisitRecording || page is not { Node.IsRepository: true })
                return;

            var visit = new TabVisit(_activeWorkspace, page.Node.Id);
            _recentVisits.Remove(visit);
            _recentVisits.Insert(0, visit);
            if (_recentVisits.Count > MaxTabHistory)
                _recentVisits.RemoveAt(_recentVisits.Count - 1);

            if (_isNavigatingTabHistory)
                return;

            if (_navIndex >= 0 && _navHistory[_navIndex] == visit)
                return;

            // Like a browser: visiting a tab after going back drops the forward entries.
            if (_navIndex < _navHistory.Count - 1)
                _navHistory.RemoveRange(_navIndex + 1, _navHistory.Count - _navIndex - 1);

            _navHistory.Add(visit);
            if (_navHistory.Count > MaxTabHistory)
                _navHistory.RemoveAt(0);

            _navIndex = _navHistory.Count - 1;
        }

        private void NavigateTabHistory(int idx)
        {
            _navIndex = idx;
            _isNavigatingTabHistory = true;
            ActivateVisit(_navHistory[idx]);
            _isNavigatingTabHistory = false;
        }

        private void ActivateVisit(TabVisit visit)
        {
            if (visit.Workspace != _activeWorkspace)
            {
                _suppressVisitRecording = true;
                SwitchWorkspace(visit.Workspace);
                _suppressVisitRecording = false;
            }

            _suppressVisitRecording = true;
            var page = FindPage(visit.RepoId);
            if (page != null)
                ActivePage = page;
            else
                OpenRepositoryInTab(visit.RepoId, null);
            _suppressVisitRecording = false;

            RecordTabVisit(_activePage);
        }

        private LauncherPage FindPage(string repoId)
        {
            foreach (var page in Pages)
            {
                if (page.Node.Id == repoId)
                    return page;
            }

            return null;
        }

        private TabVisit CurrentVisit()
        {
            return _activePage is { Node.IsRepository: true } ? new TabVisit(_activeWorkspace, _activePage.Node.Id) : null;
        }

        // Forgets deleted workspaces everywhere. Back/forward also skips tabs that were closed since; the
        // recently used list keeps them, so they can be reopened from the tab switcher.
        private void PruneHistory()
        {
            var workspaces = Preferences.Instance.Workspaces;
            _recentVisits.RemoveAll(v => !workspaces.Contains(v.Workspace));

            var kept = new List<TabVisit>();
            var newIdx = -1;
            for (var i = 0; i < _navHistory.Count; i++)
            {
                var visit = _navHistory[i];
                if (IsVisitOpen(visit) && (kept.Count == 0 || kept[^1] != visit))
                    kept.Add(visit);

                if (i == _navIndex)
                    newIdx = kept.Count - 1;
            }

            _navHistory = kept;
            _navIndex = newIdx < 0 && kept.Count > 0 ? 0 : newIdx;
        }

        private bool IsVisitOpen(TabVisit visit)
        {
            if (!Preferences.Instance.Workspaces.Contains(visit.Workspace))
                return false;

            if (visit.Workspace == _activeWorkspace)
                return FindPage(visit.RepoId) != null;

            foreach (var repo in visit.Workspace.Repositories)
            {
                if (repo.Replace('\\', '/').TrimEnd('/') == visit.RepoId)
                    return true;
            }

            return false;
        }

        private const int MaxTabHistory = 100;

        private Workspace _activeWorkspace;
        private LauncherPage _activePage;
        private bool _ignoreIndexChange;
        private bool _isWindowMinimized;
        private string _title = string.Empty;
        private ICommandPalette _commandPalette;
        private readonly List<TabVisit> _recentVisits = Preferences.Instance.RecentVisits;
        private List<TabVisit> _navHistory = [];
        private bool _suppressVisitRecording;
        private int _navIndex = -1;
        private bool _isNavigatingTabHistory;
        private bool _isCyclingRecentTabs;
        private List<LauncherPage> _cyclePages;
        private int _cycleIdx;
    }
}
