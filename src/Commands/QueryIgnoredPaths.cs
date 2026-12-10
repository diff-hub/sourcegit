using System;
using System.Collections.Generic;

namespace SourceGit.Commands
{
    /// <summary>
    ///     Paths that match an ignore pattern (folders without the trailing slash). Everything below such a folder
    ///     is ignored too. Returns null on failure.
    /// </summary>
    public class QueryIgnoredPaths : Command
    {
        public QueryIgnoredPaths(string repo)
        {
            WorkingDirectory = repo;
            Context = repo;
            Args = "--no-optional-locks status --porcelain -z --ignored=matching --untracked-files=normal";
            RaiseError = false;
        }

        public HashSet<string> GetResult()
        {
            var rs = ReadToEnd();
            if (!rs.IsSuccess)
                return null;

            var paths = new HashSet<string>(StringComparer.Ordinal);
            var entries = rs.StdOut.Split('\0', StringSplitOptions.RemoveEmptyEntries);
            foreach (var entry in entries)
            {
                if (entry.Length > 3 && entry.StartsWith("!! ", StringComparison.Ordinal))
                    paths.Add(entry.Substring(3).TrimEnd('/'));
            }

            return paths;
        }
    }
}
