using System;
using System.Collections.Generic;
using System.IO;

namespace SourceGit.ViewModels
{
    // An entry of the "Recently Used" section: a repository and the workspace it was used in.
    public class RecentTabItem
    {
        public TabVisit Visit { get; }
        public RepositoryNode Node { get; }
        public string WorkspaceName { get; }

        public RecentTabItem(TabVisit visit, bool isOtherWorkspace)
        {
            Visit = visit;
            Node = Preferences.Instance.FindNode(visit.RepoId) ?? new RepositoryNode()
            {
                Id = visit.RepoId,
                Name = Path.GetFileName(visit.RepoId),
                IsRepository = true,
            };
            WorkspaceName = isOtherWorkspace ? visit.Workspace.Name : string.Empty;
        }
    }

    public class LauncherPagesCommandPalette : ICommandPalette
    {
        public bool IsShowingRecent
        {
            get;
        } = Preferences.Instance.ShowRecentInTabSwitcher;

        // LauncherPage items in "Tabs" mode, RecentTabItem items in "Recently Used" mode.
        public List<object> VisiblePages
        {
            get => _visiblePages;
            private set => SetProperty(ref _visiblePages, value);
        }

        public List<RepositoryNode> VisibleRepos
        {
            get => _visibleRepos;
            private set => SetProperty(ref _visibleRepos, value);
        }

        public string SearchFilter
        {
            get => _searchFilter;
            set
            {
                if (SetProperty(ref _searchFilter, value))
                    UpdateVisible();
            }
        }

        public object SelectedPage
        {
            get => _selectedPage;
            set
            {
                if (SetProperty(ref _selectedPage, value) && value != null)
                    SelectedRepo = null;
            }
        }

        public RepositoryNode SelectedRepo
        {
            get => _selectedRepo;
            set
            {
                if (SetProperty(ref _selectedRepo, value) && value != null)
                    SelectedPage = null;
            }
        }

        public LauncherPagesCommandPalette(Launcher launcher)
        {
            _launcher = launcher;

            if (IsShowingRecent)
            {
                // Open tabs not in the recent list must stay reachable through "Open Repositories".
                var current = _launcher.ActivePage.Node;
                if (current.IsRepository)
                    _opened.Add(current.Id);

                foreach (var visit in _launcher.GetRecentVisits(Preferences.Instance.RecentInTabSwitcherCount))
                    _recentItems.Add(new RecentTabItem(visit, visit.Workspace != _launcher.ActiveWorkspace));
            }
            else
            {
                foreach (var page in _launcher.Pages)
                {
                    if (page.Node.IsRepository)
                        _opened.Add(page.Node.Id);
                }
            }

            CollectWorkspaceOnlyRepositories();
            UpdateVisible();
        }

        public void ClearFilter()
        {
            SearchFilter = string.Empty;
        }

        public void OpenOrSwitchTo()
        {
            _opened.Clear();
            _visiblePages.Clear();
            _visibleRepos.Clear();
            Close();

            if (_selectedPage is LauncherPage page)
                _launcher.ActivePage = page;
            else if (_selectedPage is RecentTabItem recent)
                _launcher.OpenRecentVisit(recent.Visit);
            else if (_selectedRepo != null)
                _launcher.OpenRepositoryInOwnerWorkspace(_selectedRepo);
        }

        private void UpdateVisible()
        {
            var pages = new List<object>();
            CollectVisiblePages(pages);

            var repos = new List<RepositoryNode>();
            CollectVisibleRepository(repos, Preferences.Instance.RepositoryNodes);
            foreach (var node in _workspaceOnlyRepos)
            {
                if (IsRepositoryMatched(node))
                    repos.Add(node);
            }

            // In "Recently Used" mode, a repository listed above is not repeated below.
            if (_recentItems.Count > 0)
            {
                var listed = new HashSet<string>();
                foreach (var item in pages)
                {
                    if (item is RecentTabItem recent)
                        listed.Add(recent.Visit.RepoId);
                }

                repos.RemoveAll(r => listed.Contains(r.Id));
            }

            var autoSelectPage = _selectedPage;
            var autoSelectRepo = _selectedRepo;

            if (_selectedPage != null)
            {
                if (pages.Contains(_selectedPage))
                {
                    // Keep selection
                }
                else if (pages.Count > 0)
                {
                    autoSelectPage = pages[0];
                }
                else if (repos.Count > 0)
                {
                    autoSelectPage = null;
                    autoSelectRepo = repos[0];
                }
                else
                {
                    autoSelectPage = null;
                }
            }
            else if (_selectedRepo != null)
            {
                if (repos.Contains(_selectedRepo))
                {
                    // Keep selection
                }
                else if (repos.Count > 0)
                {
                    autoSelectRepo = repos[0];
                }
                else if (pages.Count > 0)
                {
                    autoSelectPage = pages[0];
                    autoSelectRepo = null;
                }
                else
                {
                    autoSelectRepo = null;
                }
            }
            else if (pages.Count > 0)
            {
                autoSelectPage = pages[0];
                autoSelectRepo = null;
            }
            else if (repos.Count > 0)
            {
                autoSelectPage = null;
                autoSelectRepo = repos[0];
            }
            else
            {
                autoSelectPage = null;
                autoSelectRepo = null;
            }

            VisiblePages = pages;
            VisibleRepos = repos;
            SelectedPage = autoSelectPage;
            SelectedRepo = autoSelectRepo;
        }

        private void CollectVisiblePages(List<object> pages)
        {
            if (IsShowingRecent)
            {
                foreach (var item in _recentItems)
                {
                    if (IsRepositoryMatched(item.Node) ||
                        (!string.IsNullOrEmpty(item.WorkspaceName) && item.WorkspaceName.Contains(_searchFilter, StringComparison.OrdinalIgnoreCase)))
                        pages.Add(item);
                }

                return;
            }

            foreach (var page in _launcher.Pages)
            {
                if (page == _launcher.ActivePage)
                    continue;

                if (string.IsNullOrEmpty(_searchFilter) ||
                    page.Node.Name.Contains(_searchFilter, StringComparison.OrdinalIgnoreCase) ||
                    (page.Node.IsRepository && page.Node.Id.Contains(_searchFilter, StringComparison.OrdinalIgnoreCase)))
                    pages.Add(page);
            }
        }

        private void CollectVisibleRepository(List<RepositoryNode> outs, List<RepositoryNode> nodes)
        {
            foreach (var node in nodes)
            {
                if (!node.IsRepository)
                {
                    CollectVisibleRepository(outs, node.SubNodes);
                    continue;
                }

                if (!_opened.Contains(node.Id) && IsRepositoryMatched(node))
                    outs.Add(node);
            }
        }

        private bool IsRepositoryMatched(RepositoryNode node)
        {
            return string.IsNullOrEmpty(_searchFilter) ||
                node.Id.Contains(_searchFilter, StringComparison.OrdinalIgnoreCase) ||
                node.Name.Contains(_searchFilter, StringComparison.OrdinalIgnoreCase);
        }

        // Repositories opened from the Submodules or Worktrees panel are not added to the
        // repository tree; they only live in their workspace's tab list. Build lightweight
        // nodes for them once, so they can be found (and their workspace switched to) here.
        private void CollectWorkspaceOnlyRepositories()
        {
            var known = new HashSet<string>(_opened);
            CollectRepositoryIds(known, Preferences.Instance.RepositoryNodes);

            foreach (var workspace in Preferences.Instance.Workspaces)
            {
                foreach (var repo in workspace.Repositories)
                {
                    var id = repo.Replace('\\', '/').TrimEnd('/');
                    if (!known.Add(id))
                        continue;

                    _workspaceOnlyRepos.Add(new RepositoryNode()
                    {
                        Id = id,
                        Name = Path.GetFileName(id),
                        Bookmark = 0,
                        IsRepository = true,
                        IsUnmanaged = true
                    });
                }
            }
        }

        private static void CollectRepositoryIds(HashSet<string> outs, List<RepositoryNode> nodes)
        {
            foreach (var node in nodes)
            {
                if (node.IsRepository)
                    outs.Add(node.Id);
                else
                    CollectRepositoryIds(outs, node.SubNodes);
            }
        }

        private Launcher _launcher = null;
        private HashSet<string> _opened = new HashSet<string>();
        private List<object> _visiblePages = [];
        private List<RecentTabItem> _recentItems = [];
        private List<RepositoryNode> _visibleRepos = [];
        private List<RepositoryNode> _workspaceOnlyRepos = [];
        private string _searchFilter = string.Empty;
        private object _selectedPage = null;
        private RepositoryNode _selectedRepo = null;
    }
}
