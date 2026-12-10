using System;
using System.Collections.Generic;
using System.IO;

namespace SourceGit.Models
{
    /// <summary>
    ///     Reads host aliases from the user's OpenSSH client configuration (`~/.ssh/config` and its `Include`s).
    /// </summary>
    public static class SshConfig
    {
        public static List<string> ListHosts()
        {
            var hosts = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var visited = new HashSet<string>(StringComparer.Ordinal);
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            Parse(Path.Combine(home, ".ssh", "config"), home, hosts, seen, visited, 0);
            return hosts;
        }

        private static void Parse(string file, string home, List<string> hosts, HashSet<string> seen, HashSet<string> visited, int depth)
        {
            if (depth > 8 || !visited.Add(file) || !File.Exists(file))
                return;

            string[] lines;
            try
            {
                lines = File.ReadAllLines(file);
            }
            catch
            {
                return;
            }

            foreach (var raw in lines)
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#'))
                    continue;

                var sep = line.IndexOfAny([' ', '\t', '=']);
                if (sep <= 0)
                    continue;

                var key = line.Substring(0, sep);
                var value = line.Substring(sep + 1).Trim().TrimStart('=').Trim();

                if (key.Equals("Host", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var name in value.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (name.IndexOfAny(['*', '?', '!']) >= 0)
                            continue;
                        if (seen.Add(name))
                            hosts.Add(name);
                    }
                }
                else if (key.Equals("Include", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var pattern in value.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
                    {
                        foreach (var included in Expand(pattern, home))
                            Parse(included, home, hosts, seen, visited, depth + 1);
                    }
                }
            }
        }

        // Supports `~`, relative paths (relative to ~/.ssh) and a wildcard in the file name part.
        private static IEnumerable<string> Expand(string pattern, string home)
        {
            var path = pattern.StartsWith('~') ? home + pattern.Substring(1) : pattern;
            if (!Path.IsPathRooted(path))
                path = Path.Combine(home, ".ssh", path);

            var dir = Path.GetDirectoryName(path);
            var name = Path.GetFileName(path);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                return [];

            if (name.IndexOfAny(['*', '?']) < 0)
                return [path];

            try
            {
                var files = Directory.GetFiles(dir, name);
                Array.Sort(files, StringComparer.Ordinal);
                return files;
            }
            catch
            {
                return [];
            }
        }
    }
}
