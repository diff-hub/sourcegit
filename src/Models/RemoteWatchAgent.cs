using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace SourceGit.Models
{
    /// <summary>
    ///     Headless mode used on the remote host: `sourcegit --remote-watch &lt;worktree&gt; &lt;gitdir&gt;`.
    ///     Prints coalesced change events to stdout, one per line:
    ///     `W &lt;path relative to worktree&gt;`, `G &lt;path relative to gitdir&gt;` or `E overflow`.
    ///     Exits when stdin is closed (the SSH channel went away).
    /// </summary>
    public static class RemoteWatchAgent
    {
        /// <summary>Identifies this exact build, so the client can tell whether the host runs the same agent.</summary>
        public static string BuildId => typeof(RemoteWatchAgent).Assembly.ManifestModule.ModuleVersionId.ToString("N").Substring(0, 12);

        public static int Run(string[] args)
        {
            if (args.Length > 0 && args[0].Equals("--version", StringComparison.Ordinal))
            {
                var version = typeof(RemoteWatchAgent).Assembly.GetName().Version;
                Console.Out.WriteLine($"sourcegit-agent {version?.ToString(3) ?? "0.0.0"} {BuildId}");
                return 0;
            }

            if (args.Length < 2 || !Directory.Exists(args[0]) || !Directory.Exists(args[1]))
            {
                Console.Error.WriteLine("usage: sourcegit --remote-watch <worktree> <gitdir>");
                return 2;
            }

            var pending = new HashSet<string>();
            var overflow = false;
            var sync = new object();

            void Add(char kind, string name)
            {
                if (string.IsNullOrEmpty(name))
                    return;

                lock (sync)
                {
                    if (pending.Count < 2000)
                        pending.Add($"{kind} {name.Replace('\n', ' ')}");
                    else
                        overflow = true;
                }
            }

            FileSystemWatcher Create(string path, char kind)
            {
                var w = new FileSystemWatcher(path)
                {
                    Filter = "*",
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.DirectoryName | NotifyFilters.FileName,
                    InternalBufferSize = 64 * 1024,
                };
                w.Created += (_, e) => Add(kind, e.Name);
                w.Changed += (_, e) => Add(kind, e.Name);
                w.Deleted += (_, e) => Add(kind, e.Name);
                w.Renamed += (_, e) =>
                {
                    Add(kind, e.OldName);
                    Add(kind, e.Name);
                };
                w.Error += (_, _) =>
                {
                    lock (sync)
                        overflow = true;
                };
                w.EnableRaisingEvents = true;
                return w;
            }

            using var wc = Create(args[0], 'W');
            using var git = Create(args[1], 'G');

            var stdinClosed = false;
            var reader = new Thread(() =>
            {
                try
                {
                    using var stdin = Console.OpenStandardInput();
                    var buf = new byte[256];
                    while (stdin.Read(buf, 0, buf.Length) > 0)
                    {
                        // Ignore input; we only care about EOF.
                    }
                }
                catch
                {
                    // Ignore
                }

                stdinClosed = true;
            })
            { IsBackground = true };
            reader.Start();

            var stdout = Console.Out;
            stdout.WriteLine("E ready");
            stdout.Flush();

            while (!stdinClosed)
            {
                Thread.Sleep(100);

                List<string> lines;
                bool sendOverflow;
                lock (sync)
                {
                    if (pending.Count == 0 && !overflow)
                        continue;

                    lines = [.. pending];
                    sendOverflow = overflow;
                    pending.Clear();
                    overflow = false;
                }

                try
                {
                    foreach (var line in lines)
                        stdout.WriteLine(line);
                    if (sendOverflow)
                    {
                        stdout.WriteLine("E overflow");
                        stdout.WriteLine("W .");
                    }
                    stdout.Flush();
                }
                catch
                {
                    return 0;
                }
            }

            return 0;
        }
    }
}
