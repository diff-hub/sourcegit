using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SourceGit.ViewModels
{
    public class RemoteFolderEntry
    {
        public string Name { get; init; }
        public string FullPath { get; init; }
        public bool IsRepository { get; init; }
        public bool IsParent { get; init; }
    }

    /// <summary>
    ///     Minimal folder browser for an SSH host: one round-trip per folder.
    /// </summary>
    public class RemoteFolderBrowser : ObservableObject
    {
        public string CurrentPath
        {
            get => _currentPath;
            private set => SetProperty(ref _currentPath, value);
        }

        public List<RemoteFolderEntry> Entries
        {
            get => _entries;
            private set => SetProperty(ref _entries, value);
        }

        public RemoteFolderEntry SelectedEntry
        {
            get => _selectedEntry;
            set
            {
                if (SetProperty(ref _selectedEntry, value) && value != null)
                    _onSelected?.Invoke(value.FullPath, value.IsRepository);
            }
        }

        public bool IsLoading
        {
            get => _isLoading;
            private set => SetProperty(ref _isLoading, value);
        }

        public string Error
        {
            get => _error;
            private set => SetProperty(ref _error, value);
        }

        public RemoteFolderBrowser(Action<string, bool> onSelected)
        {
            _onSelected = onSelected;
        }

        /// <summary>Lists `remoteDir` on `hostName`. An empty dir means the remote home folder.</summary>
        public async Task NavigateAsync(string hostName, string remoteDir)
        {
            if (string.IsNullOrWhiteSpace(hostName))
            {
                Error = "Pick a host first.";
                return;
            }

            IsLoading = true;
            Error = null;
            _hostName = hostName.Trim();
            var host = Models.RemoteHost.Get(hostName.Trim());

            // An explicit browse always tries to reach the host, even if it was offline a moment ago.
            var connected = await host.ConnectAsync(host.IsOffline);
            var (dir, entries, error) = await Task.Run(() =>
            {
                if (!connected)
                    return (remoteDir, new List<(string, bool)>(), $"{host.Name} is offline. {host.LastError}");

                var target = remoteDir;
                if (string.IsNullOrWhiteSpace(target) || target.StartsWith('~'))
                {
                    var home = Models.RemoteRepo.RunShell(host.Name, "printf '%s' \"$HOME\"");
                    var homeDir = home.ExitCode == 0 ? home.StdOut.Trim() : "/";
                    target = string.IsNullOrWhiteSpace(target) ? homeDir : homeDir + target.Substring(1);
                }

                var list = Models.RemoteRepo.ListDirectories(host, target, out var err);
                return (target, list, err);
            });

            IsLoading = false;
            if (!string.IsNullOrEmpty(error))
            {
                Error = error;
                return;
            }

            dir = dir.Length > 1 ? dir.TrimEnd('/') : dir;
            var result = new List<RemoteFolderEntry>();
            if (dir != "/")
            {
                var parent = dir.Substring(0, dir.LastIndexOf('/'));
                result.Add(new RemoteFolderEntry() { Name = "..", FullPath = parent.Length == 0 ? "/" : parent, IsParent = true });
            }

            foreach (var (name, isRepo) in entries)
                result.Add(new RemoteFolderEntry() { Name = name, FullPath = dir == "/" ? "/" + name : $"{dir}/{name}", IsRepository = isRepo });

            _selectedEntry = null;
            OnPropertyChanged(nameof(SelectedEntry));
            CurrentPath = dir;
            Entries = result;
        }

        /// <summary>Enters the selected folder (double-click).</summary>
        public async Task OpenSelectedAsync()
        {
            if (_selectedEntry != null && !string.IsNullOrEmpty(_hostName))
                await NavigateAsync(_hostName, _selectedEntry.FullPath);
        }

        private readonly Action<string, bool> _onSelected;
        private string _hostName;
        private string _currentPath = string.Empty;
        private List<RemoteFolderEntry> _entries = [];
        private RemoteFolderEntry _selectedEntry;
        private bool _isLoading;
        private string _error;
    }
}
