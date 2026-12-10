using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace SourceGit.Models
{
    public class Watcher : IDisposable
    {
        public class LockContext : IDisposable
        {
            public LockContext(Watcher target)
            {
                _target = target;
                Interlocked.Increment(ref _target._lockCount);
            }

            public void Dispose()
            {
                Interlocked.Decrement(ref _target._lockCount);
            }

            private Watcher _target;
        }

        public Watcher(IRepository repo, string fullpath, string gitDir)
        {
            _repo = repo;
            _root = new DirectoryInfo(fullpath).FullName;
            _watchers = new List<FileSystemWatcher>();

            if (RemoteRepo.IsRemote(fullpath))
            {
                _timer = new Timer(Tick, null, Timeout.Infinite, Timeout.Infinite);
                StartRemote(fullpath, gitDir);
                return;
            }

            var testGitDir = new DirectoryInfo(Path.Combine(fullpath, ".git")).FullName;
            var desiredDir = new DirectoryInfo(gitDir).FullName;
            if (testGitDir.Equals(desiredDir, StringComparison.Ordinal))
            {
                var combined = new FileSystemWatcher();
                combined.Path = fullpath;
                combined.Filter = "*";
                combined.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.DirectoryName | NotifyFilters.FileName;
                combined.IncludeSubdirectories = true;
                combined.Created += OnRepositoryChanged;
                combined.Renamed += OnRepositoryChanged;
                combined.Changed += OnRepositoryChanged;
                combined.Deleted += OnRepositoryChanged;
                combined.Error += OnWatcherError;
                combined.EnableRaisingEvents = false;

                _watchers.Add(combined);
            }
            else
            {
                var wc = new FileSystemWatcher();
                wc.Path = fullpath;
                wc.Filter = "*";
                wc.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.DirectoryName | NotifyFilters.FileName;
                wc.IncludeSubdirectories = true;
                wc.Created += OnWorkingCopyChanged;
                wc.Renamed += OnWorkingCopyChanged;
                wc.Changed += OnWorkingCopyChanged;
                wc.Deleted += OnWorkingCopyChanged;
                wc.Error += OnWatcherError;
                wc.EnableRaisingEvents = false;

                var git = new FileSystemWatcher();
                git.Path = gitDir;
                git.Filter = "*";
                git.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.DirectoryName | NotifyFilters.FileName;
                git.IncludeSubdirectories = true;
                git.Created += OnGitDirChanged;
                git.Renamed += OnGitDirChanged;
                git.Changed += OnGitDirChanged;
                git.Deleted += OnGitDirChanged;
                git.Error += OnWatcherError;
                git.EnableRaisingEvents = false;

                _watchers.Add(wc);
                _watchers.Add(git);
            }

            _timer = new Timer(Tick, null, Timeout.Infinite, Timeout.Infinite);

            // Starts filesystem watchers in another thread to avoid UI blocking
            Task.Run(() =>
            {
                try
                {
                    foreach (var watcher in _watchers)
                        watcher.EnableRaisingEvents = true;
                }
                catch
                {
                    // Ignore exceptions. This may occur while `Dispose` is called.
                }
            });
        }

        public IDisposable Lock()
        {
            return new LockContext(this);
        }

        /// <summary>
        ///     Whether the repository is visible (active tab, window not minimized). While inactive, branch, tag,
        ///     stash, submodule and commit refreshes are deferred until it becomes active again, and working copy
        ///     changes are refreshed at a slower cadence so the tab badge stays current.
        /// </summary>
        public void SetActive(bool active)
        {
            if (_isActive == active)
                return;

            _isActive = active;
            if (active)
                Wake();
        }

        public void MarkBranchUpdated()
        {
            Interlocked.Exchange(ref _updateBranch, 0);
            Interlocked.Exchange(ref _updateWC, 0);
        }

        public void MarkTagUpdated()
        {
            Interlocked.Exchange(ref _updateTags, 0);
        }

        public void MarkWorkingCopyUpdated()
        {
            Interlocked.Exchange(ref _updateWC, 0);
        }

        public void MarkStashUpdated()
        {
            Interlocked.Exchange(ref _updateStashes, 0);
        }

        public void MarkSubmodulesUpdated()
        {
            Interlocked.Exchange(ref _updateSubmodules, 0);
        }

        public void Dispose()
        {
            foreach (var watcher in _watchers)
            {
                watcher.EnableRaisingEvents = false;
                watcher.Dispose();
            }

            _watchers.Clear();
            _timer.Dispose();
            _timer = null;

            _disposed = true;
            try
            {
                if (_remoteProc is { HasExited: false })
                    _remoteProc.Kill();
            }
            catch
            {
                // Ignore
            }
        }

        /// <summary>For remote repositories: true while changes are detected by polling instead of the agent.</summary>
        public bool IsRemotePolling => _remotePolling;

        // Remote repositories: run `sourcegit --remote-watch` on the host and translate its output. The loop waits while
        // the host is offline, restarts the agent with backoff when the session drops, and polls when no agent is installed.
        private void StartRemote(string fullpath, string gitDir)
        {
            RemoteRepo.TryParse(fullpath, out var hostName, out var root);
            _host = RemoteHost.Get(hostName);
            var remoteGitDir = RemoteRepo.ToRemotePath(gitDir);
            var script = $"exec {RemoteHost.AgentCommand} --remote-watch {RemoteRepo.Quote(root)} {RemoteRepo.Quote(remoteGitDir)}";

            Task.Run(async () =>
            {
                var backoff = TimeSpan.FromSeconds(2);
                while (!_disposed)
                {
                    if (!_host.IsOnline || !_host.IsAgentReady)
                    {
                        _remotePolling = _host.IsOnline;
                        if (_remotePolling)
                            Wake();

                        await Task.Delay(2000).ConfigureAwait(false);
                        continue;
                    }

                    _remotePolling = false;
                    var gotReady = false;
                    try
                    {
                        _remoteProc = Process.Start(RemoteRepo.CreateSshStartInfo(_host, script))!;
                        _ = _remoteProc.StandardError.ReadToEndAsync();
                        while (await _remoteProc.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
                        {
                            if (!gotReady && line.StartsWith('E'))
                            {
                                gotReady = true;
                                backoff = TimeSpan.FromSeconds(2);
                            }

                            OnRemoteEvent(line);
                        }

                        await _remoteProc.WaitForExitAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        // Retry below.
                    }

                    if (_disposed)
                        break;

                    // Session ended: either the connection dropped (host heartbeat will notice) or the agent failed.
                    _host.ReportPossibleFailure();
                    _remotePolling = _host.IsOnline;
                    if (_remotePolling)
                        Wake();

                    await Task.Delay(backoff).ConfigureAwait(false);
                    backoff = TimeSpan.FromSeconds(Math.Min(30, backoff.TotalSeconds * 2));
                }
            });
        }

        private void OnRemoteEvent(string line)
        {
            if (line.Length < 2)
                return;

            var name = line.Substring(2);
            switch (line[0])
            {
                case 'G':
                    HandleGitDirFileChanged(name);
                    break;
                case 'W':
                    if (name.Equals(".git", StringComparison.Ordinal) ||
                        name.StartsWith(".git/", StringComparison.Ordinal) ||
                        name.EndsWith("/.git", StringComparison.Ordinal) ||
                        name.StartsWith(".vs/", StringComparison.Ordinal))
                        return;

                    if (name.Equals(".gitmodules", StringComparison.Ordinal))
                        Interlocked.Exchange(ref _updateSubmodules, DateTime.Now.AddSeconds(1).ToFileTime());
                    Interlocked.Exchange(ref _updateWC, DateTime.Now.AddSeconds(1).ToFileTime());
                    break;
                case 'E':
                    var desired = DateTime.Now.AddSeconds(.5).ToFileTime();
                    Interlocked.Exchange(ref _updateBranch, desired);
                    Interlocked.Exchange(ref _updateTags, desired);
                    Interlocked.Exchange(ref _updateStashes, desired);
                    break;
            }

            Wake();
        }

        private void Tick(object sender)
        {
            // Never run two ticks at once (a slow tick may overlap the next period); the skipped one is harmless.
            if (Interlocked.Exchange(ref _ticking, 1) == 1)
                return;

            try
            {
                if (_disposed || Interlocked.Read(ref _lockCount) > 0)
                    return;

                DoTick();
                StopTimerIfIdle();
            }
            finally
            {
                Interlocked.Exchange(ref _ticking, 0);
            }
        }

        private void DoTick()
        {
            if (_remotePolling && _host is { IsOnline: true })
            {
                _pollTicks++;
                if (_pollTicks % 100 == 0)
                    Interlocked.Exchange(ref _updateBranch, 1);
                else if (_pollTicks % 30 == 0)
                    Interlocked.Exchange(ref _updateWC, 1);
            }

            var now = DateTime.Now.ToFileTime();
            var active = _isActive;
            var refreshCommits = false;
            var refreshSubmodules = false;
            var refreshWC = false;

            // Inactive repositories leave the pending flags untouched until `SetActive(true)` wakes the timer,
            // then everything that is due is refreshed in a single tick (with only one `RefreshCommits`).
            if (active)
            {
                var oldUpdateBranch = Interlocked.Exchange(ref _updateBranch, -1);
                if (oldUpdateBranch > 0)
                {
                    if (now > oldUpdateBranch)
                    {
                        refreshCommits = true;
                        refreshSubmodules = _repo.MayHaveSubmodules();
                        refreshWC = true;

                        _repo.RefreshBranches();
                        _repo.RefreshWorktrees();
                    }
                    else
                    {
                        Interlocked.CompareExchange(ref _updateBranch, oldUpdateBranch, -1);
                    }
                }
            }

            if (refreshWC)
            {
                Interlocked.Exchange(ref _updateWC, -1);
                _lastWCRefreshTime = now;
                _repo.RefreshWorkingCopyChanges();
            }
            else
            {
                var oldUpdateWC = Interlocked.Exchange(ref _updateWC, -1);
                if (oldUpdateWC > 0)
                {
                    if (now > oldUpdateWC && (active || now > _lastWCRefreshTime + BackgroundWCRefreshInterval))
                    {
                        _lastWCRefreshTime = now;
                        _repo.RefreshWorkingCopyChanges();
                    }
                    else
                    {
                        Interlocked.CompareExchange(ref _updateWC, oldUpdateWC, -1);
                    }
                }
            }

            if (!active)
                return;

            if (refreshSubmodules)
            {
                Interlocked.Exchange(ref _updateSubmodules, -1);
                _repo.RefreshSubmodules();
            }
            else
            {
                var oldUpdateSubmodule = Interlocked.Exchange(ref _updateSubmodules, -1);
                if (oldUpdateSubmodule > 0)
                {
                    if (now > oldUpdateSubmodule)
                        _repo.RefreshSubmodules();
                    else
                        Interlocked.CompareExchange(ref _updateSubmodules, oldUpdateSubmodule, -1);
                }
            }

            var oldUpdateStashes = Interlocked.Exchange(ref _updateStashes, -1);
            if (oldUpdateStashes > 0)
            {
                if (now > oldUpdateStashes)
                    _repo.RefreshStashes();
                else
                    Interlocked.CompareExchange(ref _updateStashes, oldUpdateStashes, -1);
            }

            var oldUpdateTags = Interlocked.Exchange(ref _updateTags, -1);
            if (oldUpdateTags > 0)
            {
                if (now > oldUpdateTags)
                {
                    refreshCommits = true;
                    _repo.RefreshTags();
                }
                else
                {
                    Interlocked.CompareExchange(ref _updateTags, oldUpdateTags, -1);
                }
            }

            if (refreshCommits)
                _repo.RefreshCommits();
        }

        /// <summary>
        ///     Arms the 100 ms timer if it is not running. Must be called after setting a pending flag.
        /// </summary>
        private void Wake()
        {
            if (Interlocked.Exchange(ref _timerArmed, 1) == 1)
                return;

            ChangeTimer(100);
        }

        /// <summary>
        ///     Stops the timer when nothing is pending, so idle repositories do not wake the CPU. The timer is
        ///     disarmed before the final check, so a flag set concurrently is either seen here or its `Wake` re-arms.
        /// </summary>
        private void StopTimerIfIdle()
        {
            if (HasPendingWork())
                return;

            ChangeTimer(Timeout.Infinite);
            Interlocked.Exchange(ref _timerArmed, 0);

            if (HasPendingWork())
                Wake();
        }

        private bool HasPendingWork()
        {
            if (_remotePolling && _host is { IsOnline: true })
                return true;

            if (Interlocked.Read(ref _updateWC) > 0)
                return true;

            if (!_isActive)
                return false;

            return Interlocked.Read(ref _updateBranch) > 0 ||
                Interlocked.Read(ref _updateTags) > 0 ||
                Interlocked.Read(ref _updateStashes) > 0 ||
                Interlocked.Read(ref _updateSubmodules) > 0;
        }

        private void ChangeTimer(int period)
        {
            try
            {
                _timer?.Change(period, period);
            }
            catch (ObjectDisposedException)
            {
                // Disposed concurrently.
            }
        }

        private void OnRepositoryChanged(object o, FileSystemEventArgs e)
        {
            if (string.IsNullOrEmpty(e.Name) || e.Name.Equals(".git", StringComparison.Ordinal))
                return;

            var name = e.Name.Replace('\\', '/').TrimEnd('/');
            if (name.EndsWith("/.git", StringComparison.Ordinal))
                return;

            if (name.StartsWith(".git/", StringComparison.Ordinal))
                HandleGitDirFileChanged(name.Substring(5));
            else
                HandleWorkingCopyFileChanged(name, e.FullPath);

            Wake();
        }

        /// <summary>
        ///     The internal buffer overflowed (a large fetch or checkout writes thousands of files), so
        ///     some events were dropped and we cannot know which. Reload everything once things settle.
        /// </summary>
        private void OnWatcherError(object o, ErrorEventArgs e)
        {
            var desired = DateTime.Now.AddSeconds(1).ToFileTime();
            Interlocked.Exchange(ref _updateBranch, desired);
            Interlocked.Exchange(ref _updateTags, desired);
            Interlocked.Exchange(ref _updateStashes, desired);
            Interlocked.Exchange(ref _updateWC, desired);
            if (_repo.MayHaveSubmodules())
                Interlocked.Exchange(ref _updateSubmodules, desired);

            Wake();
        }

        private void OnGitDirChanged(object o, FileSystemEventArgs e)
        {
            if (string.IsNullOrEmpty(e.Name))
                return;

            var name = e.Name.Replace('\\', '/').TrimEnd('/');
            HandleGitDirFileChanged(name);
            Wake();
        }

        private void OnWorkingCopyChanged(object o, FileSystemEventArgs e)
        {
            if (string.IsNullOrEmpty(e.Name))
                return;

            var name = e.Name.Replace('\\', '/').TrimEnd('/');
            if (name.Equals(".git", StringComparison.Ordinal) ||
                name.StartsWith(".git/", StringComparison.Ordinal) ||
                name.EndsWith("/.git", StringComparison.Ordinal))
                return;

            HandleWorkingCopyFileChanged(name, e.FullPath);
            Wake();
        }

        private void HandleGitDirFileChanged(string name)
        {
            if (name.Contains("fsmonitor--daemon/", StringComparison.Ordinal) ||
                name.EndsWith(".lock", StringComparison.Ordinal) ||
                name.StartsWith("lfs/", StringComparison.Ordinal))
                return;

            if (name.StartsWith("modules", StringComparison.Ordinal))
            {
                if (name.EndsWith("/HEAD", StringComparison.Ordinal) ||
                    name.EndsWith("/ORIG_HEAD", StringComparison.Ordinal))
                {
                    var desired = DateTime.Now.AddSeconds(1).ToFileTime();
                    Interlocked.Exchange(ref _updateSubmodules, desired);
                    Interlocked.Exchange(ref _updateWC, desired);
                }
            }
            else if (name.Equals("MERGE_HEAD", StringComparison.Ordinal) ||
                name.Equals("AUTO_MERGE", StringComparison.Ordinal))
            {
                if (_repo.MayHaveSubmodules())
                    Interlocked.Exchange(ref _updateSubmodules, DateTime.Now.AddSeconds(1).ToFileTime());
            }
            else if (name.StartsWith("refs/tags", StringComparison.Ordinal))
            {
                Interlocked.Exchange(ref _updateTags, DateTime.Now.AddSeconds(.5).ToFileTime());
            }
            else if (name.StartsWith("refs/stash", StringComparison.Ordinal))
            {
                Interlocked.Exchange(ref _updateStashes, DateTime.Now.AddSeconds(.5).ToFileTime());
            }
            else if (name.Equals("HEAD", StringComparison.Ordinal) ||
                name.Equals("BISECT_START", StringComparison.Ordinal) ||
                name.StartsWith("refs/heads/", StringComparison.Ordinal) ||
                name.StartsWith("refs/remotes/", StringComparison.Ordinal) ||
                (name.StartsWith("worktrees/", StringComparison.Ordinal) && name.EndsWith("/HEAD", StringComparison.Ordinal)))
            {
                Interlocked.Exchange(ref _updateBranch, DateTime.Now.AddSeconds(.5).ToFileTime());
            }
            else if (name.Equals("packed-refs", StringComparison.Ordinal))
            {
                var desired = DateTime.Now.AddSeconds(.5).ToFileTime();
                Interlocked.Exchange(ref _updateBranch, desired);
                Interlocked.Exchange(ref _updateTags, desired);
            }
            else if (name.StartsWith("reftable/", StringComparison.Ordinal))
            {
                var desired = DateTime.Now.AddSeconds(.5).ToFileTime();
                Interlocked.Exchange(ref _updateBranch, desired);
                Interlocked.Exchange(ref _updateTags, desired);
                Interlocked.Exchange(ref _updateStashes, desired);
            }
            else if (name.StartsWith("objects/", StringComparison.Ordinal) || name.Equals("index", StringComparison.Ordinal))
            {
                Interlocked.Exchange(ref _updateWC, DateTime.Now.AddSeconds(1).ToFileTime());
            }
        }

        private void HandleWorkingCopyFileChanged(string name, string fullpath)
        {
            if (name.StartsWith(".vs/", StringComparison.Ordinal))
                return;

            if (name.Equals(".gitmodules", StringComparison.Ordinal))
            {
                var desired = DateTime.Now.AddSeconds(1).ToFileTime();
                Interlocked.Exchange(ref _updateSubmodules, desired);
                Interlocked.Exchange(ref _updateWC, desired);
                return;
            }

            var dir = Directory.Exists(fullpath) ? fullpath : Path.GetDirectoryName(fullpath);
            if (IsInSubmodule(dir))
            {
                Interlocked.Exchange(ref _updateSubmodules, DateTime.Now.AddSeconds(1).ToFileTime());
                return;
            }

            Interlocked.Exchange(ref _updateWC, DateTime.Now.AddSeconds(1).ToFileTime());
        }

        private bool IsInSubmodule(string folder)
        {
            if (string.IsNullOrEmpty(folder) || folder.Equals(_root, StringComparison.Ordinal))
                return false;

            if (File.Exists($"{folder}/.git"))
                return true;

            return IsInSubmodule(Path.GetDirectoryName(folder));
        }

        private const long BackgroundWCRefreshInterval = 5 * TimeSpan.TicksPerSecond;

        private Process _remoteProc;
        private RemoteHost _host;
        private volatile bool _remotePolling;
        private volatile bool _disposed;
        private long _pollTicks;
        private volatile bool _isActive = true;
        private long _lastWCRefreshTime;
        private int _timerArmed;
        private int _ticking;

        private readonly IRepository _repo;
        private readonly string _root;
        private List<FileSystemWatcher> _watchers;
        private Timer _timer;

        private long _lockCount;
        private long _updateWC;
        private long _updateBranch;
        private long _updateSubmodules;
        private long _updateStashes;
        private long _updateTags;
    }
}
