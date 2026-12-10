using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Unicode;
using System.Threading.Tasks;

namespace SourceGit.Commands
{
    public partial class Diff : Command
    {
        [GeneratedRegex(@"^@@ \-(\d+),?\d* \+(\d+),?\d* @@")]
        private static partial Regex REG_INDICATOR();

        [GeneratedRegex(@"^index\s([0-9a-f]{6,64})\.\.([0-9a-f]{6,64})(\s[1-9]{6})?")]
        private static partial Regex REG_HASH_CHANGE();

        private const string PREFIX_LFS_NEW = "+version https://git-lfs.github.com/spec/";
        private const string PREFIX_LFS_DEL = "-version https://git-lfs.github.com/spec/";
        private const string PREFIX_LFS_MODIFY = " version https://git-lfs.github.com/spec/";
        private const long MAX_LINES = 50_000;
        private const long MAX_BYTES = 5 * 1024 * 1024;

        public Diff(string repo, Models.DiffOption opt, int unified, bool ignoreWhitespace, bool ignoreSizeLimit = false)
        {
            _result.TextDiff = new Models.TextDiff();
            _ignoreSizeLimit = ignoreSizeLimit;

            WorkingDirectory = repo;
            Context = repo;

            var builder = new StringBuilder(256);
            builder.Append("diff --no-color --no-ext-diff --patch ");
            if (Models.DiffOption.IgnoreCRAtEOL)
                builder.Append("--ignore-cr-at-eol ");
            if (ignoreWhitespace)
                builder.Append("--ignore-space-change ");
            builder.Append("--unified=").Append(unified).Append(' ');
            builder.Append(opt.ToString());

            Args = builder.ToString();
        }

        public async Task<Models.DiffResult> ReadAsync()
        {
            try
            {
                using var proc = new Process();
                proc.StartInfo = CreateGitStartInfo(true);
                proc.Start();

                // Parse the output line by line straight from the pipe. Once parsing stops (binary file or
                // diff too large), keep draining the pipe so git can exit, only counting lines and bytes.
                var stream = proc.StandardOutput.BaseStream;
                var buffer = new byte[64 * 1024];
                var start = 0;
                var end = 0;
                var parsing = true;
                long totalLines = 0;
                long totalBytes = 0;

                while (true)
                {
                    if (end == buffer.Length)
                    {
                        if (start > 0)
                        {
                            buffer.AsSpan(start, end - start).CopyTo(buffer);
                            end -= start;
                            start = 0;
                        }
                        else
                        {
                            Array.Resize(ref buffer, buffer.Length * 2);
                        }
                    }

                    var read = await stream.ReadAsync(buffer.AsMemory(end), CancellationToken).ConfigureAwait(false);
                    if (read == 0)
                        break;

                    totalLines += buffer.AsSpan(end, read).Count((byte)'\n');
                    totalBytes += read;

                    if (parsing && !_ignoreSizeLimit && (totalLines > MAX_LINES || totalBytes > MAX_BYTES))
                    {
                        parsing = false;
                        _result.LargeDiff = new Models.LargeDiff();
                        _result.TextDiff = null;
                        _deleted.Clear();
                        _added.Clear();
                        _last = null;
                    }

                    if (!parsing)
                    {
                        start = end = 0;
                        continue;
                    }

                    var scan = end;
                    end += read;
                    while (scan < end)
                    {
                        var idx = buffer.AsSpan(scan, end - scan).IndexOf((byte)'\n');
                        if (idx < 0)
                            break;

                        var lineEnd = scan + idx;
                        ParseLine(buffer.AsSpan(start, lineEnd - start));
                        start = scan = lineEnd + 1;

                        if (_result.IsBinary)
                        {
                            parsing = false;
                            break;
                        }
                    }

                    if (!parsing || start == end)
                        start = end = 0;
                }

                if (parsing && start < end)
                {
                    ParseLine(buffer.AsSpan(start, end - start));
                    totalLines++;
                }

                if (_result.LargeDiff != null)
                {
                    _result.LargeDiff.Lines = totalLines;
                    _result.LargeDiff.Size = totalBytes;
                }

                await proc.WaitForExitAsync(CancellationToken).ConfigureAwait(false);
            }
            catch
            {
                // Ignore exceptions.
            }

            if (_result.LargeDiff != null || _result.IsBinary || _result.IsLFS || _result.TextDiff.Lines.Count == 0)
            {
                _result.TextDiff = null;
            }
            else
            {
                ProcessInlineHighlights();
                _result.TextDiff.MaxLineNumber = Math.Max(_newLine, _oldLine);
            }

            return _result;
        }

        private void ParseLine(ReadOnlySpan<byte> lineBytes)
        {
            var line = Encoding.UTF8.GetString(lineBytes);
            if (ParseFileModeChange(line))
                return;

            if (ParseLFSChange(line))
                return;

            // Raw bytes are only needed (for patch generation) when they can't be recovered from the decoded text.
            var isUtf8 = Utf8.IsValid(lineBytes);

            if (_result.TextDiff.Lines.Count == 0)
            {
                if (line.StartsWith("Binary", StringComparison.Ordinal))
                {
                    _result.IsBinary = true;
                    return;
                }

                if (string.IsNullOrEmpty(_result.OldHash))
                {
                    var match = REG_HASH_CHANGE().Match(line);
                    if (!match.Success)
                        return;

                    _result.OldHash = match.Groups[1].Value;
                    _result.NewHash = match.Groups[2].Value;
                }
                else
                {
                    var match = REG_INDICATOR().Match(line);
                    if (!match.Success)
                        return;

                    _oldLine = int.Parse(match.Groups[1].Value);
                    _newLine = int.Parse(match.Groups[2].Value);
                    _last = new Models.TextDiffLine(Models.TextDiffLineType.Indicator, line, isUtf8 ? null : lineBytes.ToArray(), 0, 0);
                    _result.TextDiff.Lines.Add(_last);
                }
            }
            else
            {
                if (line.Length == 0)
                {
                    ProcessInlineHighlights();
                    _last = new Models.TextDiffLine(Models.TextDiffLineType.Normal, "", null, _oldLine, _newLine);
                    _result.TextDiff.Lines.Add(_last);
                    _oldLine++;
                    _newLine++;
                    return;
                }

                var ch = line[0];
                var rawContent = isUtf8 ? null : lineBytes[1..].ToArray();
                if (ch == '-')
                {
                    _result.TextDiff.DeletedLines++;
                    _last = new Models.TextDiffLine(Models.TextDiffLineType.Deleted, line.Substring(1), rawContent, _oldLine, 0);
                    _deleted.Add(_last);
                    _oldLine++;
                }
                else if (ch == '+')
                {
                    _result.TextDiff.AddedLines++;
                    _last = new Models.TextDiffLine(Models.TextDiffLineType.Added, line.Substring(1), rawContent, 0, _newLine);
                    _added.Add(_last);
                    _newLine++;
                }
                else if (ch != '\\')
                {
                    ProcessInlineHighlights();
                    var match = REG_INDICATOR().Match(line);
                    if (match.Success)
                    {
                        _oldLine = int.Parse(match.Groups[1].Value);
                        _newLine = int.Parse(match.Groups[2].Value);
                        _last = new Models.TextDiffLine(Models.TextDiffLineType.Indicator, line, isUtf8 ? null : lineBytes.ToArray(), 0, 0);
                        _result.TextDiff.Lines.Add(_last);
                    }
                    else
                    {
                        _last = new Models.TextDiffLine(Models.TextDiffLineType.Normal, line.Substring(1), rawContent, _oldLine, _newLine);
                        _result.TextDiff.Lines.Add(_last);
                        _oldLine++;
                        _newLine++;
                    }
                }
                else if (line.Equals("\\ No newline at end of file", StringComparison.Ordinal))
                {
                    _last.NoNewLineEndOfFile = true;
                }
            }
        }

        private bool ParseFileModeChange(string line)
        {
            if (line.StartsWith("old mode ", StringComparison.Ordinal))
            {
                _result.OldMode = line.Substring(9);
                return true;
            }

            if (line.StartsWith("new mode ", StringComparison.Ordinal))
            {
                _result.NewMode = line.Substring(9);
                return true;
            }

            if (line.StartsWith("deleted file mode ", StringComparison.Ordinal))
            {
                _result.OldMode = line.Substring(18);
                return true;
            }

            if (line.StartsWith("new file mode ", StringComparison.Ordinal))
            {
                _result.NewMode = line.Substring(14);
                return true;
            }

            return false;
        }

        private bool ParseLFSChange(string line)
        {
            if (_result.IsLFS)
            {
                if (line.StartsWith("-oid sha256:", StringComparison.Ordinal))
                    _result.LFSDiff.Old.Oid = line.Substring(12);
                else if (line.StartsWith("-size ", StringComparison.Ordinal))
                    _result.LFSDiff.Old.Size = long.Parse(line.AsSpan(6));
                else if (line.StartsWith("+oid sha256:", StringComparison.Ordinal))
                    _result.LFSDiff.New.Oid = line.Substring(12);
                else if (line.StartsWith("+size ", StringComparison.Ordinal))
                    _result.LFSDiff.New.Size = long.Parse(line.AsSpan(6));
                else if (line.StartsWith(" size ", StringComparison.Ordinal))
                    _result.LFSDiff.New.Size = _result.LFSDiff.Old.Size = long.Parse(line.AsSpan(6));

                return true;
            }

            if (_result.TextDiff.Lines.Count != 1)
                return false;

            var isLFS = (_oldLine == 1 && _newLine == 1 && line.StartsWith(PREFIX_LFS_MODIFY, StringComparison.Ordinal)) ||
                (_oldLine == 1 && _newLine == 0 && line.StartsWith(PREFIX_LFS_DEL, StringComparison.Ordinal)) ||
                (_oldLine == 0 && _newLine == 1 && line.StartsWith(PREFIX_LFS_NEW, StringComparison.Ordinal));

            if (isLFS)
            {
                _result.IsLFS = true;
                _result.LFSDiff = new Models.LFSDiff();
                return true;
            }

            return false;
        }

        private void ProcessInlineHighlights()
        {
            if (_deleted.Count > 0)
            {
                if (_added.Count == _deleted.Count)
                {
                    for (int i = _added.Count - 1; i >= 0; i--)
                    {
                        var left = _deleted[i];
                        var right = _added[i];

                        if (left.Content.Length > 1024 || right.Content.Length > 1024)
                            continue;

                        var chunks = Models.TextInlineChange.Compare(left.Content, right.Content);
                        if (chunks.Count > 4)
                            continue;

                        foreach (var chunk in chunks)
                        {
                            if (chunk.DeletedCount > 0)
                                left.Highlights.Add(new Models.TextRange(chunk.DeletedStart, chunk.DeletedCount));

                            if (chunk.AddedCount > 0)
                                right.Highlights.Add(new Models.TextRange(chunk.AddedStart, chunk.AddedCount));
                        }
                    }
                }

                _result.TextDiff.Lines.AddRange(_deleted);
                _deleted.Clear();
            }

            if (_added.Count > 0)
            {
                _result.TextDiff.Lines.AddRange(_added);
                _added.Clear();
            }
        }

        private readonly bool _ignoreSizeLimit = false;
        private readonly Models.DiffResult _result = new Models.DiffResult();
        private readonly List<Models.TextDiffLine> _deleted = new List<Models.TextDiffLine>();
        private readonly List<Models.TextDiffLine> _added = new List<Models.TextDiffLine>();
        private Models.TextDiffLine _last = null;
        private int _oldLine = 0;
        private int _newLine = 0;
    }
}
