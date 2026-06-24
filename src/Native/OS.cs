using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Avalonia;
using Avalonia.Controls;

namespace SourceGit.Native
{
    public static partial class OS
    {
        public interface IBackend
        {
            void SetupApp(AppBuilder builder);
            void SetupWindow(Window window);

            void HideSelf();
            void HideOtherApplications();
            void ShowAllApplications();

            string GetDataDir();
            string FindGitExecutable();
            string FindTerminal(Models.ShellOrTerminal shell);
            List<Models.ExternalTool> FindExternalTools();

            void OpenTerminal(string workdir, string args);
            void OpenInFileManager(string path);
            void OpenBrowser(string url);
            void OpenWithDefaultEditor(string file);
        }

        public static string DataDir
        {
            get;
            private set;
        } = string.Empty;

        public static string GitExecutable
        {
            get => _gitExecutable;
            set
            {
                if (_gitExecutable != value)
                {
                    _gitExecutable = value;
                    UpdateGitVersion();
                }
            }
        }

        public static string GitVersionString
        {
            get;
            private set;
        } = string.Empty;

        public static Version GitVersion
        {
            get;
            private set;
        } = new Version(0, 0, 0);

        public static string CredentialHelper
        {
            get;
            set;
        } = "manager";

        public static string ShellOrTerminal
        {
            get;
            set;
        } = string.Empty;

        public static string ShellOrTerminalArgs
        {
            get;
            set;
        } = string.Empty;

        public static string ShellOrTerminalType
        {
            get;
            set;
        } = string.Empty;

        public static List<Models.ExternalTool> ExternalTools
        {
            get;
            set;
        } = [];

        public static int ExternalMergerType
        {
            get;
            set;
        } = 0;

        public static string ExternalMergerExecFile
        {
            get;
            set;
        } = string.Empty;

        public static string ExternalMergeArgs
        {
            get;
            set;
        } = string.Empty;

        public static string ExternalDiffArgs
        {
            get;
            set;
        } = string.Empty;

        public static bool UseSystemWindowFrame
        {
            get => OperatingSystem.IsLinux() && _enableSystemWindowFrame;
            set => _enableSystemWindowFrame = value;
        }

        static OS()
        {
            if (OperatingSystem.IsWindows())
                _backend = new Windows();
            else if (OperatingSystem.IsMacOS())
                _backend = new MacOS();
            else if (OperatingSystem.IsLinux())
                _backend = new Linux();
            else
                throw new PlatformNotSupportedException();
        }

        public static void SetupDataDir()
        {
            // Allows running a side-by-side build with its own settings, e.g. SOURCEGIT_DATA_DIR=~/.sourcegit-pilot
            var customDataDir = Environment.GetEnvironmentVariable("SOURCEGIT_DATA_DIR");
            DataDir = string.IsNullOrEmpty(customDataDir) ? _backend.GetDataDir() : Path.GetFullPath(customDataDir);
            if (!Directory.Exists(DataDir))
                Directory.CreateDirectory(DataDir);
        }

        public static void SetupApp(AppBuilder builder)
        {
            _backend.SetupApp(builder);
        }

        public static void SetupExternalTools()
        {
            ExternalTools = _backend.FindExternalTools();
        }

        public static void SetupForWindow(Window window)
        {
            _backend.SetupWindow(window);
        }

        public static void HideSelf()
        {
            _backend.HideSelf();
        }

        public static void HideOtherApplications()
        {
            _backend.HideOtherApplications();
        }

        public static void ShowAllApplications()
        {
            _backend.ShowAllApplications();
        }

        public static void LogException(Exception ex)
        {
            if (ex == null)
                return;

            var crashDir = Path.Combine(DataDir, "crashes");
            if (!Directory.Exists(crashDir))
                Directory.CreateDirectory(crashDir);

            var time = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
            var file = Path.Combine(crashDir, $"{time}.log");
            using var writer = new StreamWriter(file);
            writer.WriteLine($"Crash::: {ex.GetType().FullName}: {ex.Message}");
            writer.WriteLine();
            writer.WriteLine("----------------------------");
            writer.WriteLine($"Version: {Assembly.GetExecutingAssembly().GetName().Version}");
            writer.WriteLine($"OS: {Environment.OSVersion}");
            writer.WriteLine($"Framework: {AppDomain.CurrentDomain.SetupInformation.TargetFrameworkName}");
            writer.WriteLine($"Source: {ex.Source}");
            writer.WriteLine($"Thread Name: {Thread.CurrentThread.Name ?? "Unnamed"}");
            writer.WriteLine($"App Start Time: {Process.GetCurrentProcess().StartTime}");
            writer.WriteLine($"Exception Time: {DateTime.Now}");
            writer.WriteLine($"Memory Usage: {Process.GetCurrentProcess().PrivateMemorySize64 / 1024 / 1024} MB");
            writer.WriteLine("----------------------------");
            writer.WriteLine();
            writer.WriteLine(ex);
            writer.Flush();
        }

        public static string FindGitExecutable()
        {
            return _backend.FindGitExecutable();
        }

        public static bool TestShellOrTerminal(Models.ShellOrTerminal shell)
        {
            return !string.IsNullOrEmpty(_backend.FindTerminal(shell));
        }

        public static void SetShellOrTerminal(Models.ShellOrTerminal shell)
        {
            ShellOrTerminal = shell != null ? _backend.FindTerminal(shell) : string.Empty;
            ShellOrTerminalArgs = shell.Args;
            ShellOrTerminalType = shell?.Type ?? string.Empty;
        }

        public static Models.DiffMergeTool GetDiffMergeTool(bool onlyDiff)
        {
            if (ExternalMergerType < 0 || ExternalMergerType >= Models.ExternalMerger.Supported.Count)
                return null;

            if (ExternalMergerType != 0 && (string.IsNullOrEmpty(ExternalMergerExecFile) || !File.Exists(ExternalMergerExecFile)))
                return null;

            return new Models.DiffMergeTool(ExternalMergerExecFile, onlyDiff ? ExternalDiffArgs : ExternalMergeArgs);
        }

        public static void AutoSelectExternalMergeToolExecFile()
        {
            if (ExternalMergerType >= 0 && ExternalMergerType < Models.ExternalMerger.Supported.Count)
            {
                var merger = Models.ExternalMerger.Supported[ExternalMergerType];
                var externalTool = ExternalTools.Find(x => x.Name.Equals(merger.Name, StringComparison.Ordinal));
                if (externalTool != null)
                    ExternalMergerExecFile = externalTool.ExecFile;
                else if (!OperatingSystem.IsWindows() && File.Exists(merger.Finder))
                    ExternalMergerExecFile = merger.Finder;
                else
                    ExternalMergerExecFile = string.Empty;

                ExternalDiffArgs = merger.DiffCmd;
                ExternalMergeArgs = merger.MergeCmd;
            }
            else
            {
                ExternalMergerExecFile = string.Empty;
                ExternalDiffArgs = string.Empty;
                ExternalMergeArgs = string.Empty;
            }
        }

        public static void OpenInFileManager(string path)
        {
            if (Models.RemoteRepo.IsRemote(path))
            {
                Models.RemoteRepo.NotifyUnsupported(path, "Open in file manager");
                return;
            }

            _backend.OpenInFileManager(path);
        }

        public static void OpenBrowser(string url)
        {
            if (!IsSafeBrowserTarget(url))
            {
                Models.Notification.Send(null, $"Blocked unsafe URL: {url}", true);
                return;
            }

            _backend.OpenBrowser(url);
        }

        private static bool IsSafeBrowserTarget(string url)
        {
            return Uri.IsWellFormedUriString(url, UriKind.Absolute) &&
                Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                (
                    uri.Scheme == Uri.UriSchemeHttp ||
                    uri.Scheme == Uri.UriSchemeHttps ||
                    uri.Scheme == Uri.UriSchemeFtp
                );
        }

        public static void OpenTerminal(string workdir)
        {
            if (Models.RemoteRepo.TryParse(workdir, out var host, out var remoteDir))
            {
                OpenRemoteTerminal(workdir, host, remoteDir);
                return;
            }

            if (string.IsNullOrEmpty(ShellOrTerminal))
                Models.Notification.Send(workdir, "Terminal is not specified! Please confirm that the correct shell/terminal has been configured.", true);
            else
                _backend.OpenTerminal(workdir, ShellOrTerminalArgs);
        }

        // Opens the configured terminal emulator running `ssh -t host` in the repository folder. Reuses the
        // connection's control socket, so it opens instantly and needs no extra authentication.
        private static void OpenRemoteTerminal(string workdir, string hostName, string remoteDir)
        {
            if (!OperatingSystem.IsLinux() || string.IsNullOrEmpty(ShellOrTerminal))
            {
                Models.RemoteRepo.NotifyUnsupported(workdir, "Open in terminal");
                return;
            }

            // How each terminal takes "run this command" (null = command goes right after the options).
            var execFlag = ShellOrTerminalType switch
            {
                "gnome-terminal" => "--",
                "ptyxis" => "--new-window --",
                "wezterm" => "start --",
                "xfce4-terminal" or "mate-terminal" or "deepin-terminal" => "-x",
                "foot" or "kitty" => null,
                _ => "-e",
            };

            var host = Models.RemoteHost.Get(hostName);
            var ssh = new List<string>();
            host.AddSshOptions(ssh, 0, false);
            ssh.Remove("-T");
            ssh.Add("-t");
            ssh.Add(hostName);
            ssh.Add($"cd {Models.RemoteRepo.Quote(remoteDir)} && exec \"${{SHELL:-/bin/sh}}\" -l");

            var start = new ProcessStartInfo();
            start.FileName = ShellOrTerminal;
            start.WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (execFlag != null)
            {
                foreach (var a in execFlag.Split(' '))
                    start.ArgumentList.Add(a);
            }
            start.ArgumentList.Add("ssh");
            foreach (var a in ssh)
                start.ArgumentList.Add(a);

            try
            {
                Process.Start(start);
            }
            catch (Exception e)
            {
                Models.Notification.Send(workdir, $"Failed to start '{ShellOrTerminal}'. Reason: {e.Message}", true);
            }
        }

        public static void OpenWithDefaultEditor(string file)
        {
            if (Models.RemoteRepo.IsRemote(file))
            {
                Models.RemoteRepo.NotifyUnsupported(file, "Open with default editor");
                return;
            }

            _backend.OpenWithDefaultEditor(file);
        }

        public static string GetAbsPath(string root, string sub)
        {
            var fullpath = Path.Combine(root, sub);
            if (OperatingSystem.IsWindows())
                return fullpath.Replace('/', '\\');

            return fullpath;
        }

        public static string GetRelativePathToHome(string path)
        {
            if (Models.RemoteRepo.IsRemote(path))
                return Models.RemoteRepo.ToDisplay(path);

            if (OperatingSystem.IsWindows())
                return path;

            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var prefixLen = home.EndsWith('/') ? home.Length - 1 : home.Length;
            if (path.StartsWith(home, StringComparison.Ordinal))
                return $"~{path.AsSpan(prefixLen)}";

            return path;
        }

        private static void UpdateGitVersion()
        {
            if (string.IsNullOrEmpty(_gitExecutable) || !File.Exists(_gitExecutable))
            {
                GitVersionString = string.Empty;
                GitVersion = new Version(0, 0, 0);
                return;
            }

            var start = new ProcessStartInfo();
            start.FileName = _gitExecutable;
            start.Arguments = "--version";
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            start.StandardOutputEncoding = Encoding.UTF8;
            start.StandardErrorEncoding = Encoding.UTF8;

            try
            {
                using var proc = Process.Start(start)!;
                var rs = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit();
                if (proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(rs))
                {
                    GitVersionString = rs.Trim();

                    var match = REG_GIT_VERSION().Match(GitVersionString);
                    if (match.Success)
                    {
                        var major = int.Parse(match.Groups[1].Value);
                        var minor = int.Parse(match.Groups[2].Value);
                        var build = int.Parse(match.Groups[3].Value);
                        GitVersion = new Version(major, minor, build);
                        GitVersionString = GitVersionString.Substring(11).Trim();
                    }
                }
            }
            catch
            {
                // Ignore errors
            }
        }

        [GeneratedRegex(@"^git version[\s\w]*(\d+)\.(\d+)[\.\-](\d+).*$")]
        private static partial Regex REG_GIT_VERSION();

        private static IBackend _backend = null;
        private static string _gitExecutable = string.Empty;
        private static bool _enableSystemWindowFrame = false;
    }
}
