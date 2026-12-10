using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;

namespace SourceGit.ViewModels
{
    public class ScanRepositories : Popup
    {
        public bool UseCustomDir
        {
            get => _useCustomDir;
            set => SetProperty(ref _useCustomDir, value);
        }

        public string CustomDir
        {
            get => _customDir;
            set => SetProperty(ref _customDir, value);
        }

        public List<Models.ScanDir> ScanDirs
        {
            get;
        }

        public Models.ScanDir Selected
        {
            get => _selected;
            set => SetProperty(ref _selected, value, true);
        }

        public ScanRepositories()
        {
            ScanDirs = new List<Models.ScanDir>();

            var workspace = Preferences.Instance.GetActiveWorkspace();
            if (!string.IsNullOrEmpty(workspace.DefaultCloneDir))
                ScanDirs.Add(new Models.ScanDir(workspace.DefaultCloneDir, "Workspace"));

            if (!string.IsNullOrEmpty(Preferences.Instance.GitDefaultCloneDir))
                ScanDirs.Add(new Models.ScanDir(Preferences.Instance.GitDefaultCloneDir, "Global"));

            foreach (var host in Preferences.Instance.RemoteHosts)
            {
                if (host.Enabled && !string.IsNullOrWhiteSpace(host.DefaultDir))
                    ScanDirs.Add(new Models.ScanDir(Models.RemoteRepo.Prefix + host.Name + host.DefaultDir.TrimEnd('/'), host.Name));
            }

            if (ScanDirs.Count > 0)
                _selected = ScanDirs[0];
            else
                _useCustomDir = true;

            GetManagedRepositories(Preferences.Instance.RepositoryNodes, _managed);
        }

        public override async Task<bool> Sure()
        {
            string selectedDir;
            if (_useCustomDir)
            {
                if (string.IsNullOrEmpty(_customDir))
                {
                    Models.Notification.Send(null, "Missing root directory to scan!", true);
                    return false;
                }

                selectedDir = _customDir;
            }
            else
            {
                if (_selected == null || string.IsNullOrEmpty(_selected.Path))
                {
                    Models.Notification.Send(null, "Missing root directory to scan!", true);
                    return false;
                }

                selectedDir = _selected.Path;
            }

            selectedDir = Models.RemoteRepo.Normalize(selectedDir);
            if (Models.RemoteRepo.IsRemote(selectedDir))
                return await ScanRemoteAsync(selectedDir);

            if (!Directory.Exists(selectedDir))
                return true;

            ProgressDescription = $"Scan repositories under '{selectedDir}' ...";

            var minDelay = Task.Delay(500);
            var rootDir = new DirectoryInfo(selectedDir);
            var found = new List<string>();

            await GetUnmanagedRepositoriesAsync(rootDir, found, new EnumerationOptions()
            {
                AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
                IgnoreInaccessible = true,
            });

            // Make sure this task takes at least 0.5s to avoid the popup panel disappearing too quickly.
            await minDelay;

            var normalizedRoot = rootDir.FullName.Replace('\\', '/').TrimEnd('/');
            foreach (var f in found)
            {
                var parent = new DirectoryInfo(f).Parent!.FullName.Replace('\\', '/').TrimEnd('/');
                if (parent.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase))
                {
                    var node = Preferences.Instance.FindOrAddNodeByRepositoryPath(f, null, false, false);
                    await node.UpdateStatusAsync(false, null);
                }
                else if (parent.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase))
                {
                    var relative = parent.Substring(normalizedRoot.Length).TrimStart('/');
                    var group = FindOrCreateGroupRecursive(Preferences.Instance.RepositoryNodes, relative);
                    var node = Preferences.Instance.FindOrAddNodeByRepositoryPath(f, group, false, false);
                    await node.UpdateStatusAsync(false, null);
                }
            }

            Preferences.Instance.AutoRemoveInvalidNode();
            Preferences.Instance.Save();
            Welcome.Instance.Refresh();
            return true;
        }

        // Remote: one `find` on the host. Repositories are grouped under a group named after the host, mirroring the
        // folder structure below the scanned root.
        private async Task<bool> ScanRemoteAsync(string root)
        {
            Models.RemoteRepo.TryParse(root, out var hostName, out var remoteRoot);
            var host = Models.RemoteHost.Get(hostName);

            ProgressDescription = $"Connecting to {hostName} ...";
            if (!await host.ConnectAsync(host.IsOffline))
            {
                Models.Notification.Send(null, $"Cannot scan: {hostName} is offline. {host.LastError}", true);
                return false;
            }

            ProgressDescription = $"Scan repositories under '{Models.RemoteRepo.ToDisplay(root)}' ...";
            var minDelay = Task.Delay(500);
            string error = null;
            var found = await Task.Run(() => Models.RemoteRepo.FindRepositories(host, remoteRoot, out error));
            await minDelay;

            if (!string.IsNullOrEmpty(error))
            {
                Models.Notification.Send(null, error, true);
                return false;
            }

            var normalizedRoot = remoteRoot.TrimEnd('/');
            var added = 0;
            foreach (var remotePath in found)
            {
                var virtualPath = Models.RemoteRepo.Prefix + hostName + remotePath;
                if (IsManaged(virtualPath))
                    continue;

                var parentDir = remotePath.Substring(0, remotePath.LastIndexOf('/'));
                var relative = parentDir.Length > normalizedRoot.Length ? parentDir.Substring(normalizedRoot.Length).Trim('/') : string.Empty;
                var groupPath = string.IsNullOrEmpty(relative) ? hostName : $"{hostName}/{relative}";
                var group = FindOrCreateGroupRecursive(Preferences.Instance.RepositoryNodes, groupPath);
                Preferences.Instance.FindOrAddNodeByRepositoryPath(virtualPath, group, false, false);
                added++;
            }

            host.Enabled = true;
            if (string.IsNullOrWhiteSpace(host.DefaultDir))
                host.DefaultDir = normalizedRoot;

            Preferences.Instance.Save();
            Welcome.Instance.Refresh();
            Models.Notification.Send(null, $"Found {found.Count} repositories on {hostName} ({added} new).", false);
            _ = Welcome.Instance.UpdateStatusAsync(false, null);
            return true;
        }

        private void GetManagedRepositories(List<RepositoryNode> group, HashSet<string> repos)
        {
            foreach (var node in group)
            {
                if (node.IsRepository)
                    repos.Add(OperatingSystem.IsLinux() ? node.Id : node.Id.ToLower(CultureInfo.CurrentCulture));
                else
                    GetManagedRepositories(node.SubNodes, repos);
            }
        }

        private async Task GetUnmanagedRepositoriesAsync(DirectoryInfo dir, List<string> outs, EnumerationOptions opts, int depth = 0)
        {
            var subdirs = dir.GetDirectories("*", opts);
            foreach (var subdir in subdirs)
            {
                if (subdir.Name.StartsWith(".", StringComparison.Ordinal) ||
                    subdir.Name.Equals("node_modules", StringComparison.Ordinal))
                    continue;

                ProgressDescription = $"Scanning {subdir.FullName}...";

                var normalizedSelf = subdir.FullName.Replace('\\', '/').TrimEnd('/');
                if (IsManaged(normalizedSelf))
                    continue;

                var gitDir = Path.Combine(subdir.FullName, ".git");
                if (Directory.Exists(gitDir) || File.Exists(gitDir))
                {
                    var test = await new Commands.QueryRepositoryRootPath(subdir.FullName).GetResultAsync();
                    if (test.IsSuccess && !string.IsNullOrEmpty(test.StdOut))
                    {
                        var normalized = test.StdOut.Trim().Replace('\\', '/').TrimEnd('/');
                        if (!IsManaged(normalized))
                            outs.Add(normalized);
                    }

                    continue;
                }

                var isBare = await new Commands.IsBareRepository(subdir.FullName).GetResultAsync();
                if (isBare)
                {
                    outs.Add(normalizedSelf);
                    continue;
                }

                if (depth < 5)
                    await GetUnmanagedRepositoriesAsync(subdir, outs, opts, depth + 1);
            }
        }

        private RepositoryNode FindOrCreateGroupRecursive(List<RepositoryNode> collection, string path)
        {
            RepositoryNode node = null;
            foreach (var name in path.Split('/'))
            {
                node = FindOrCreateGroup(collection, name);
                collection = node.SubNodes;
            }

            return node;
        }

        private RepositoryNode FindOrCreateGroup(List<RepositoryNode> collection, string name)
        {
            foreach (var node in collection)
            {
                if (node.Name.Equals(name, StringComparison.Ordinal))
                    return node;
            }

            var added = new RepositoryNode()
            {
                Id = Guid.NewGuid().ToString(),
                Name = name,
                IsRepository = false,
                IsExpanded = true,
            };
            collection.Add(added);

            Preferences.Instance.SortNodes(collection);
            return added;
        }

        private bool IsManaged(string path)
        {
            if (OperatingSystem.IsLinux())
                return _managed.Contains(path);

            return _managed.Contains(path.ToLower(CultureInfo.CurrentCulture));
        }

        private HashSet<string> _managed = new();
        private bool _useCustomDir = false;
        private string _customDir = string.Empty;
        private Models.ScanDir _selected = null;
    }
}
