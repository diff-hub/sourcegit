using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Threading.Tasks;

namespace SourceGit.ViewModels
{
    /// <summary>
    ///     Opens (or initializes) a repository on an SSH host: pick a host, then a folder (typed or browsed).
    /// </summary>
    public class OpenRemoteRepository : Popup
    {
        public List<string> Hosts
        {
            get;
        }

        [Required(ErrorMessage = "Host is required")]
        public string Host
        {
            get => _host;
            set
            {
                if (SetProperty(ref _host, value, true))
                    OnHostChanged();
            }
        }

        [Required(ErrorMessage = "Remote folder is required")]
        [CustomValidation(typeof(OpenRemoteRepository), nameof(ValidateRemotePath))]
        public string RemotePath
        {
            get => _remotePath;
            set => SetProperty(ref _remotePath, value, true);
        }

        public RemoteFolderBrowser Browser
        {
            get;
        }

        public bool IsBrowsing
        {
            get => _isBrowsing;
            set => SetProperty(ref _isBrowsing, value);
        }

        public List<RepositoryNode> Groups
        {
            get;
        }

        public RepositoryNode Group
        {
            get => _group;
            set => SetProperty(ref _group, value);
        }

        public List<int> Bookmarks
        {
            get;
        }

        public int Bookmark
        {
            get => _bookmark;
            set => SetProperty(ref _bookmark, value);
        }

        public OpenRemoteRepository(string pageId)
        {
            _pageId = pageId;

            // Enabled hosts first (already used), then aliases from ~/.ssh/config.
            var hosts = new List<string>();
            foreach (var h in Preferences.Instance.RemoteHosts)
            {
                if (h.Enabled && !string.IsNullOrWhiteSpace(h.Name) && !hosts.Contains(h.Name))
                    hosts.Add(h.Name);
            }
            foreach (var h in Models.SshConfig.ListHosts())
            {
                var disabled = Preferences.Instance.RemoteHosts.Any(x => x.Name == h && !x.Enabled);
                if (!disabled && !hosts.Contains(h))
                    hosts.Add(h);
            }
            Hosts = hosts;

            Browser = new RemoteFolderBrowser((path, _) => RemotePath = path);

            Groups = new List<RepositoryNode>();
            Groups.Add(new RepositoryNode { Name = "No Group (Uncategorized)", Id = string.Empty });
            Group = Groups[0];
            CollectGroups(Groups, Preferences.Instance.RepositoryNodes);

            Bookmarks = new List<int>();
            for (var i = 0; i < Models.Bookmarks.Brushes.Length; i++)
                Bookmarks.Add(i);

            if (hosts.Count > 0)
                Host = hosts[0];
        }

        public static ValidationResult ValidateRemotePath(string path, ValidationContext _)
        {
            if (string.IsNullOrWhiteSpace(path) || !path.Trim().StartsWith('/'))
                return new ValidationResult("Use an absolute path on the host, e.g. /home/me/repo");
            return ValidationResult.Success;
        }

        public async Task BrowseAsync()
        {
            IsBrowsing = true;
            await Browser.NavigateAsync(_host, string.IsNullOrWhiteSpace(_remotePath) ? DefaultDirOf(_host) : _remotePath.Trim());
        }

        public override async Task<bool> Sure()
        {
            var hostName = _host.Trim();
            var host = Models.RemoteHost.Get(hostName);

            ProgressDescription = $"Connecting to {hostName} ...";
            if (!await host.ConnectAsync(host.IsOffline))
            {
                Models.Notification.Send(_pageId, $"Cannot connect to {hostName}: {host.LastError}", true);
                return false;
            }

            var remotePath = _remotePath.Trim();
            if (remotePath.Length > 1)
                remotePath = remotePath.TrimEnd('/');
            var virtualPath = Models.RemoteRepo.Prefix + hostName + remotePath;
            var parent = _group is { Id: not "" } ? _group : null;

            ProgressDescription = $"Checking {Models.RemoteRepo.ToDisplay(virtualPath)} ...";
            var exists = await Task.Run(() => Models.RepoFS.DirectoryExists(virtualPath));
            if (!exists)
            {
                Models.Notification.Send(_pageId, $"Folder '{remotePath}' does not exist on {hostName}.", true);
                return false;
            }

            var test = await new Commands.QueryRepositoryRootPath(virtualPath).GetResultAsync();
            if (!test.IsSuccess || string.IsNullOrWhiteSpace(test.StdOut))
            {
                // Not a repository: offer to initialize it, like "Open Local Repository" does.
                var launcher = App.GetLauncher();
                foreach (var page in launcher.Pages)
                {
                    if (page.Node.Id.Equals(_pageId, StringComparison.Ordinal))
                    {
                        page.Popup = new Init(page.Node.Id, virtualPath, parent, _bookmark, test.StdErr);
                        break;
                    }
                }

                return false;
            }

            host.Enabled = true;
            if (string.IsNullOrWhiteSpace(host.DefaultDir))
            {
                var root = Models.RemoteRepo.ToRemotePath(test.StdOut.Trim());
                var idx = root.LastIndexOf('/');
                host.DefaultDir = idx > 0 ? root.Substring(0, idx) : "/";
            }

            var node = Preferences.Instance.FindOrAddNodeByRepositoryPath(test.StdOut.Trim(), parent, true);
            node.Bookmark = _bookmark;
            Welcome.Instance.Refresh();
            node.Open();
            return true;
        }

        private void OnHostChanged()
        {
            IsBrowsing = false;
            if (string.IsNullOrWhiteSpace(_remotePath) || _remotePath == _lastDefault)
            {
                _lastDefault = DefaultDirOf(_host);
                RemotePath = _lastDefault;
            }
        }

        private static string DefaultDirOf(string hostName)
        {
            if (string.IsNullOrWhiteSpace(hostName))
                return string.Empty;

            var host = Preferences.Instance.RemoteHosts.FirstOrDefault(h => h.Name == hostName.Trim());
            return host?.DefaultDir ?? string.Empty;
        }

        private void CollectGroups(List<RepositoryNode> outs, List<RepositoryNode> collections)
        {
            foreach (var node in collections)
            {
                if (!node.IsRepository)
                {
                    outs.Add(node);
                    CollectGroups(outs, node.SubNodes);
                }
            }
        }

        private readonly string _pageId;
        private string _host = string.Empty;
        private string _remotePath = string.Empty;
        private string _lastDefault = string.Empty;
        private bool _isBrowsing;
        private RepositoryNode _group;
        private int _bookmark;
    }
}
