using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace SourceGit.Models
{
    /// <summary>
    ///     Pilot support for repositories that live on another machine reachable over SSH.
    ///     A remote repository is addressed by a virtual path: `/ssh:&lt;host&gt;/absolute/path/on/host`.
    ///     Git processes for such paths are executed on the host through multiplexed SSH connections.
    /// </summary>
    public static partial class RemoteRepo
    {
        public const string Prefix = "/ssh:";

        public static bool IsRemote(string path)
        {
            return !string.IsNullOrEmpty(path) && path.StartsWith(Prefix, StringComparison.Ordinal);
        }

        public static bool TryParse(string path, out string host, out string remotePath)
        {
            host = null;
            remotePath = null;
            if (!IsRemote(path))
                return false;

            var rest = path.Substring(Prefix.Length).Replace('\\', '/');
            var idx = rest.IndexOf('/');
            if (idx < 0)
            {
                host = rest;
                remotePath = "/";
            }
            else
            {
                host = rest.Substring(0, idx);
                remotePath = rest.Substring(idx);
            }

            return host.Length > 0;
        }

        /// <summary>
        ///     Converts an absolute path printed by git on the remote host into the virtual form.
        /// </summary>
        public static string ToVirtual(string context, string path)
        {
            if (string.IsNullOrEmpty(path) || IsRemote(path) || !path.StartsWith('/'))
                return path;

            if (!TryParse(context, out var host, out _))
                return path;

            return Prefix + host + path;
        }

        public static string ToRemotePath(string path)
        {
            return TryParse(path, out _, out var remotePath) ? remotePath : path;
        }

        public static void NotifyUnsupported(string path, string feature)
        {
            Notification.Send(path, $"'{feature}' is not available for remote repositories.", true);
        }

        public static RemoteHost HostOf(string path)
        {
            return TryParse(path, out var host, out _) ? RemoteHost.Get(host) : null;
        }

        /// <summary>
        ///     Human readable form of a path: `host:/abs/path` for remote paths, unchanged otherwise.
        /// </summary>
        /// <summary>
        ///     Remote repositories are Linux-only: they rely on OpenSSH connection sharing (ControlMaster), which the
        ///     Windows OpenSSH client does not support, and the watch agent is a Linux x86_64 build. On other platforms
        ///     the remote UI is hidden and `host:/path` input is treated as a normal path.
        /// </summary>
        public static bool IsSupported => OperatingSystem.IsLinux();

        public static string CloneFolderWatermark => IsSupported ? "Local folder, or host:/path to clone on an SSH host" : string.Empty;

        public static string CloneFolderTip => IsSupported ? "Type host:/absolute/path (e.g. devbox:/home/me/repo) to clone on a remote host" : null;

        public static string ToDisplay(string path)
        {
            return TryParse(path, out var host, out var p) ? $"{host}:{p}" : path;
        }

        /// <summary>
        ///     Accepts user input in either `host:/abs/path` or `/ssh:host/abs/path` form and returns the virtual path.
        ///     Anything else is returned unchanged (local path).
        /// </summary>
        public static string Normalize(string input)
        {
            if (!IsSupported || string.IsNullOrWhiteSpace(input))
                return input;

            var text = input.Trim();
            if (IsRemote(text))
                return text.Length > Prefix.Length + 1 ? text.TrimEnd('/') : text;

            var m = REG_SCP_STYLE().Match(text);
            if (!m.Success)
                return input;

            var path = m.Groups[2].Value;
            if (path.Length > 1)
                path = path.TrimEnd('/');
            return Prefix + m.Groups[1].Value + path;
        }

        /// <summary>
        ///     Rewrites a git ProcessStartInfo whose working directory is a remote repository so that it runs
        ///     `git` on the remote host via SSH. Local files referenced in arguments (pathspec files, commit message
        ///     files, patches) are uploaded first and removed after the command finishes. While the host is offline the
        ///     command is replaced by one that fails immediately.
        /// </summary>
        public static void Adapt(ProcessStartInfo start)
        {
            if (!TryParse(start.WorkingDirectory, out var hostName, out var cwd))
                return;

            var host = RemoteHost.Get(hostName);
            if (!host.EnsureConnected())
            {
                start.FileName = "sh";
                start.Arguments = string.Empty;
                start.ArgumentList.Clear();
                start.ArgumentList.Add("-c");
                start.ArgumentList.Add("echo \"$0 is offline\" >&2; exit 255");
                start.ArgumentList.Add(hostName);
                start.WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                return;
            }

            var argv = SplitArguments(start.Arguments);
            foreach (var a in start.ArgumentList)
                argv.Add(a);

            var hostPrefix = Prefix + hostName;
            var uploads = new Dictionary<string, string>();
            var git = new StringBuilder("env LANG=C LC_ALL=C GIT_TERMINAL_PROMPT=0 git");
            foreach (var raw in argv)
            {
                var arg = raw.Replace(hostPrefix, string.Empty, StringComparison.Ordinal);
                arg = CollectUpload(arg, uploads);
                git.Append(' ').Append(Quote(arg));
            }

            foreach (var kv in uploads)
                Upload(host, kv.Key, kv.Value);

            var script = new StringBuilder();
            script.Append("cd ").Append(Quote(cwd)).Append(" || exit 1; ");
            if (uploads.Count == 0)
            {
                script.Append("exec ").Append(git);
            }
            else
            {
                script.Append(git).Append("; rc=$?; rm -f");
                foreach (var remote in uploads.Values)
                    script.Append(' ').Append(Quote(remote));
                script.Append("; exit $rc");
            }

            start.FileName = "ssh";
            start.Arguments = string.Empty;
            start.ArgumentList.Clear();
            host.AddSshOptions(start.ArgumentList, host.NextSlot(), !start.RedirectStandardInput);
            start.ArgumentList.Add(hostName);
            start.ArgumentList.Add(script.ToString());
            start.WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            start.Environment.Remove("SSH_ASKPASS");
            start.Environment.Remove("SSH_ASKPASS_REQUIRE");
            start.Environment.Remove("SOURCEGIT_LAUNCH_AS_ASKPASS");
            start.Environment.Remove("GIT_SSH_COMMAND");
        }

        /// <summary>
        ///     Runs a POSIX shell script on the remote host and waits for it.
        /// </summary>
        public static (int ExitCode, string StdOut, string StdErr) RunShell(string host, string script, byte[] stdin = null)
        {
            var rs = RunShellOn(RemoteHost.Get(host), script, stdin);
            return (rs.ExitCode, Encoding.UTF8.GetString(rs.StdOut), rs.StdErr);
        }

        public static (int ExitCode, byte[] StdOut, string StdErr) RunShellRaw(string host, string script, byte[] stdin = null)
        {
            return RunShellOn(RemoteHost.Get(host), script, stdin);
        }

        public static (int ExitCode, byte[] StdOut, string StdErr) RunShellOn(RemoteHost host, string script, byte[] stdin, bool skipGate = false, int timeoutMs = -1)
        {
            if (!skipGate && !host.EnsureConnected())
                return (255, [], $"{host.Name} is offline");

            var start = new ProcessStartInfo("ssh")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = stdin != null,
                StandardErrorEncoding = Encoding.UTF8,
            };
            host.AddSshOptions(start.ArgumentList, host.NextSlot(), stdin == null);
            start.ArgumentList.Add(host.Name);
            start.ArgumentList.Add(script);

            try
            {
                using var proc = Process.Start(start)!;
                if (stdin != null)
                {
                    proc.StandardInput.BaseStream.Write(stdin);
                    proc.StandardInput.Close();
                }

                var errTask = proc.StandardError.ReadToEndAsync();
                using var output = new MemoryStream();
                var outTask = proc.StandardOutput.BaseStream.CopyToAsync(output);
                if (!proc.WaitForExit(timeoutMs))
                {
                    proc.Kill();
                    return (255, [], "Timed out waiting for the host.");
                }

                outTask.Wait();
                if (proc.ExitCode == 255)
                    host.ReportPossibleFailure();
                return (proc.ExitCode, output.ToArray(), errTask.Result);
            }
            catch (Exception e)
            {
                return (-1, [], e.Message);
            }
        }

        /// <summary>
        ///     A long-running SSH session (used by the watcher). Stdin stays open so the remote side notices when we go away.
        /// </summary>
        public static ProcessStartInfo CreateSshStartInfo(RemoteHost host, string script)
        {
            var start = new ProcessStartInfo("ssh")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            host.AddSshOptions(start.ArgumentList, host.NextSlot(), false);
            start.ArgumentList.Add(host.Name);
            start.ArgumentList.Add(script);
            return start;
        }

        public static string Quote(string s)
        {
            return "'" + s.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        }

        /// <summary>
        ///     Lists sub-folders of a remote folder in one round-trip. Each entry tells whether it is a git repository.
        /// </summary>
        public static List<(string Name, bool IsRepository)> ListDirectories(RemoteHost host, string remoteDir, out string error)
        {
            error = null;
            var result = new List<(string, bool)>();
            var script = $"cd {Quote(remoteDir)} || exit 3; for d in * .[!.]*; do [ -d \"$d\" ] || continue; if [ -e \"$d/.git\" ]; then printf 'R %s\\n' \"$d\"; else printf 'D %s\\n' \"$d\"; fi; done; true";
            var rs = RunShellOn(host, script, null);
            if (rs.ExitCode != 0)
            {
                error = rs.ExitCode == 3 ? $"Folder '{remoteDir}' does not exist on {host.Name}." : rs.StdErr.Trim();
                return result;
            }

            foreach (var line in Encoding.UTF8.GetString(rs.StdOut).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.Length > 2)
                    result.Add((line.Substring(2), line[0] == 'R'));
            }

            result.Sort((a, b) =>
            {
                var hiddenA = a.Item1.StartsWith('.');
                var hiddenB = b.Item1.StartsWith('.');
                if (hiddenA != hiddenB)
                    return hiddenA ? 1 : -1;
                return string.Compare(a.Item1, b.Item1, StringComparison.OrdinalIgnoreCase);
            });
            return result;
        }

        /// <summary>
        ///     Finds git repositories under a remote folder with a single `find` (max depth 6, skips hidden folders and
        ///     node_modules, does not descend into repositories). Returns absolute remote paths of repository roots.
        /// </summary>
        public static List<string> FindRepositories(RemoteHost host, string remoteRoot, out string error)
        {
            error = null;
            var script = $"cd {Quote(remoteRoot)} || exit 3; find . -mindepth 1 -maxdepth 7 " +
                "\\( -name node_modules -o \\( -name '.?*' ! -name .git \\) \\) -prune -o -name .git -print -prune 2>/dev/null; true";
            var rs = RunShellOn(host, script, null);
            var result = new List<string>();
            if (rs.ExitCode != 0)
            {
                error = rs.ExitCode == 3 ? $"Folder '{remoteRoot}' does not exist on {host.Name}." : rs.StdErr.Trim();
                return result;
            }

            var root = remoteRoot.TrimEnd('/');
            var roots = new List<string>();
            foreach (var line in Encoding.UTF8.GetString(rs.StdOut).Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!line.EndsWith("/.git", StringComparison.Ordinal))
                    continue;

                var rel = line.Substring(0, line.Length - 5).TrimStart('.').TrimStart('/');
                if (rel.Length > 0)
                    roots.Add($"{root}/{rel}");
            }

            roots.Sort(StringComparer.Ordinal);
            foreach (var r in roots)
            {
                // Skip repositories nested in another found repository (submodules, vendored repos).
                if (result.Count > 0 && r.StartsWith(result[^1] + "/", StringComparison.Ordinal))
                    continue;
                result.Add(r);
            }

            return result;
        }

        /// <summary>
        ///     Splits a ProcessStartInfo.Arguments string with the same rules .NET uses on Unix.
        /// </summary>
        public static List<string> SplitArguments(string args)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(args))
                return result;

            var sb = new StringBuilder();
            var inQuotes = false;
            var hasArg = false;
            var i = 0;
            while (i < args.Length)
            {
                var c = args[i];
                if (c == '\\')
                {
                    var n = 0;
                    while (i < args.Length && args[i] == '\\')
                    {
                        n++;
                        i++;
                    }

                    if (i < args.Length && args[i] == '"')
                    {
                        sb.Append('\\', n / 2);
                        if (n % 2 == 1)
                        {
                            sb.Append('"');
                            i++;
                        }
                    }
                    else
                    {
                        sb.Append('\\', n);
                    }

                    hasArg = true;
                    continue;
                }

                if (c == '"')
                {
                    if (inQuotes && i + 1 < args.Length && args[i + 1] == '"')
                    {
                        sb.Append('"');
                        i += 2;
                        continue;
                    }

                    inQuotes = !inQuotes;
                    hasArg = true;
                    i++;
                    continue;
                }

                if (char.IsWhiteSpace(c) && !inQuotes)
                {
                    if (hasArg)
                    {
                        result.Add(sb.ToString());
                        sb.Clear();
                        hasArg = false;
                    }

                    i++;
                    continue;
                }

                sb.Append(c);
                hasArg = true;
                i++;
            }

            if (hasArg)
                result.Add(sb.ToString());

            return result;
        }

        // Local files the remote git needs: temp files (pathspecs, messages) and patch files picked by the user.
        // Returns the argument rewritten to point at the uploaded remote copy.
        private static string CollectUpload(string arg, Dictionary<string, string> uploads)
        {
            var prefix = string.Empty;
            var value = arg;
            var eq = arg.IndexOf('=');
            if (arg.StartsWith('-') && eq > 0)
            {
                prefix = arg.Substring(0, eq + 1);
                value = arg.Substring(eq + 1);
            }

            if (!value.StartsWith('/') || value.Length < 2)
                return arg;

            var isTemp = value.StartsWith(Path.GetTempPath(), StringComparison.Ordinal);
            var isPatch = value.EndsWith(".patch", StringComparison.OrdinalIgnoreCase) ||
                value.EndsWith(".diff", StringComparison.OrdinalIgnoreCase) ||
                value.EndsWith(".mbox", StringComparison.OrdinalIgnoreCase) ||
                value.EndsWith(".eml", StringComparison.OrdinalIgnoreCase);
            if ((!isTemp && !isPatch) || !File.Exists(value))
                return arg;

            if (!uploads.TryGetValue(value, out var remote))
            {
                remote = $"/tmp/sourcegit-upload-{Guid.NewGuid():N}{Path.GetExtension(value)}";
                uploads.Add(value, remote);
            }

            return prefix + remote;
        }

        private static void Upload(RemoteHost host, string localFile, string remoteFile)
        {
            var rs = RunShellOn(host, $"cat > {Quote(remoteFile)}", File.ReadAllBytes(localFile));
            if (rs.ExitCode != 0)
                throw new IOException($"Failed to upload '{localFile}' to '{host.Name}': {rs.StdErr}");
        }

        [System.Text.RegularExpressions.GeneratedRegex(@"^([A-Za-z0-9_.@-]{2,}):(/.*)$")]
        private static partial System.Text.RegularExpressions.Regex REG_SCP_STYLE();
    }

    /// <summary>
    ///     File-system helpers that work for both local and remote repository paths.
    /// </summary>
    public static class RepoFS
    {
        public static bool FileExists(string path)
        {
            if (!RemoteRepo.TryParse(path, out var host, out var p))
                return File.Exists(path);
            return RemoteRepo.RunShell(host, $"test -f {RemoteRepo.Quote(p)}").ExitCode == 0;
        }

        /// <summary>
        ///     For UI checks that run while building menus: a real check for local paths; remote paths are assumed to
        ///     exist (an SSH round-trip per menu would stall the UI, and the command reports a missing file anyway).
        /// </summary>
        public static bool FileExistsOrRemote(string path)
        {
            return RemoteRepo.IsRemote(path) || File.Exists(path);
        }

        public static bool DirectoryExists(string path)
        {
            if (!RemoteRepo.TryParse(path, out var host, out var p))
                return Directory.Exists(path);
            return RemoteRepo.RunShell(host, $"test -d {RemoteRepo.Quote(p)}").ExitCode == 0;
        }

        /// <summary>
        ///     Returns the subset of given paths that exist (file or directory). One round-trip for remote paths.
        /// </summary>
        public static HashSet<string> WhichExist(params string[] paths)
        {
            var result = new HashSet<string>();
            if (paths.Length == 0)
                return result;

            if (!RemoteRepo.TryParse(paths[0], out var host, out _))
            {
                foreach (var path in paths)
                {
                    if (File.Exists(path) || Directory.Exists(path))
                        result.Add(path);
                }

                return result;
            }

            var script = new StringBuilder("for p in");
            foreach (var path in paths)
                script.Append(' ').Append(RemoteRepo.Quote(RemoteRepo.ToRemotePath(path)));
            script.Append("; do test -e \"$p\" && printf '%s\\n' \"$p\"; done; true");

            var rs = RemoteRepo.RunShell(host, script.ToString());
            var found = new HashSet<string>(rs.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries));
            foreach (var path in paths)
            {
                if (found.Contains(RemoteRepo.ToRemotePath(path)))
                    result.Add(path);
            }

            return result;
        }

        public static string ReadAllText(string path)
        {
            if (!RemoteRepo.TryParse(path, out var host, out var p))
                return File.ReadAllText(path);

            var rs = RemoteRepo.RunShell(host, $"cat {RemoteRepo.Quote(p)}");
            if (rs.ExitCode != 0)
                throw new IOException(rs.StdErr);
            return rs.StdOut;
        }

        public static byte[] ReadAllBytes(string path)
        {
            if (!RemoteRepo.TryParse(path, out var host, out var p))
                return File.ReadAllBytes(path);

            var rs = RemoteRepo.RunShellRaw(host, $"cat {RemoteRepo.Quote(p)}");
            if (rs.ExitCode != 0)
                throw new IOException(rs.StdErr);
            return rs.StdOut;
        }

        public static long FileSize(string path)
        {
            if (!RemoteRepo.TryParse(path, out var host, out var p))
                return File.Exists(path) ? new FileInfo(path).Length : 0;

            var rs = RemoteRepo.RunShell(host, $"stat -c %s {RemoteRepo.Quote(p)}");
            return rs.ExitCode == 0 && long.TryParse(rs.StdOut.Trim(), out var size) ? size : 0;
        }

        public static void WriteAllText(string path, string content)
        {
            if (!RemoteRepo.TryParse(path, out var host, out var p))
            {
                File.WriteAllText(path, content);
                return;
            }

            var rs = RemoteRepo.RunShell(host, $"cat > {RemoteRepo.Quote(p)}", new UTF8Encoding(false).GetBytes(content));
            if (rs.ExitCode != 0)
                throw new IOException(rs.StdErr);
        }

        public static void DeleteFile(string path)
        {
            if (!RemoteRepo.TryParse(path, out var host, out var p))
            {
                if (File.Exists(path))
                    File.Delete(path);
                return;
            }

            RemoteRepo.RunShell(host, $"rm -f {RemoteRepo.Quote(p)}");
        }

        public static void DeleteDirectory(string path)
        {
            if (!RemoteRepo.TryParse(path, out var host, out var p))
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, true);
                return;
            }

            RemoteRepo.RunShell(host, $"rm -rf {RemoteRepo.Quote(p)}");
        }

        /// <summary>
        ///     Deletes a file or directory (recursively), whichever exists.
        /// </summary>
        public static void DeletePath(string path)
        {
            if (!RemoteRepo.TryParse(path, out var host, out var p))
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, true);
                else if (File.Exists(path))
                    File.Delete(path);
                return;
            }

            RemoteRepo.RunShell(host, $"rm -rf {RemoteRepo.Quote(p)}");
        }

        /// <summary>
        ///     Recursively deletes every given path that is a directory. One round-trip for remote paths.
        /// </summary>
        public static void DeleteDirectories(List<string> paths)
        {
            DeleteMany(paths, true);
        }

        /// <summary>
        ///     Deletes every given file or directory (recursively). One round-trip for remote paths.
        /// </summary>
        public static void DeletePaths(List<string> paths)
        {
            DeleteMany(paths, false);
        }

        private static void DeleteMany(List<string> paths, bool onlyDirectories)
        {
            if (paths.Count == 0)
                return;

            if (!RemoteRepo.TryParse(paths[0], out var host, out _))
            {
                foreach (var path in paths)
                {
                    if (Directory.Exists(path))
                        Directory.Delete(path, true);
                    else if (!onlyDirectories && File.Exists(path))
                        File.Delete(path);
                }

                return;
            }

            var script = new StringBuilder("for p in");
            foreach (var path in paths)
                script.Append(' ').Append(RemoteRepo.Quote(RemoteRepo.ToRemotePath(path)));
            script.Append(onlyDirectories ? "; do test -d \"$p\" && rm -rf -- \"$p\"; done; true" : "; do rm -rf -- \"$p\"; done");

            var rs = RemoteRepo.RunShell(host, script.ToString());
            if (rs.ExitCode != 0)
                throw new IOException(rs.StdErr);
        }

        /// <summary>
        ///     Folder where SourceGit keeps its own per-repository files (settings, UI states).
        ///     For remote repositories these are kept locally instead of in the remote git dir.
        /// </summary>
        public static string LocalStateDir(string gitDir)
        {
            if (!RemoteRepo.TryParse(gitDir, out var host, out var p))
                return gitDir;

            var safe = new StringBuilder();
            foreach (var c in host + p)
                safe.Append(char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_');

            var dir = Path.Combine(Native.OS.DataDir, "remote-state", safe.ToString());
            Directory.CreateDirectory(dir);
            return dir;
        }
    }
}
