using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace SourceGit.Models
{
    /// <summary>
    ///     Generates a patch that contains only the given (not necessarily contiguous) changed lines of a diff.
    /// </summary>
    public partial class SelectedLinesPatchGenerator
    {
        [GeneratedRegex(@"^@@ \-(\d+),?(\d*) \+(\d+),?(\d*) @@")]
        private static partial Regex REG_INDICATOR();

        public SelectedLinesPatchGenerator(DiffOption option, TextDiff diff, HashSet<int> selected)
        {
            _targetFile = option.Path;
            _diff = diff;
            _selected = selected;
        }

        /// <summary>
        ///     Writes the patch to the given file.
        ///     When `revert` is false, the patch is meant to be applied forwards onto the old side (staging).
        ///     When `revert` is true, the patch is meant to be applied with `--reverse` onto the new side
        ///     (unstaging or discarding).
        /// </summary>
        /// <returns>False if there is nothing to write.</returns>
        public bool Generate(string saveTo, bool revert)
        {
            var hunks = new List<(string, List<(char, TextDiffLine)>)>();
            var lines = _diff.Lines;
            var delta = 0;

            for (var i = 0; i < lines.Count; i++)
            {
                if (lines[i].Type != TextDiffLineType.Indicator)
                    continue;

                var match = REG_INDICATOR().Match(lines[i].Content);
                if (!match.Success)
                    continue;

                var oldStart = int.Parse(match.Groups[1].Value);
                var newStart = int.Parse(match.Groups[3].Value);
                var body = new List<(char, TextDiffLine)>();
                var oldCount = 0;
                var newCount = 0;
                var hasSelected = false;

                for (var j = i + 1; j < lines.Count && lines[j].Type != TextDiffLineType.Indicator; j++)
                {
                    var line = lines[j];
                    var isSelected = _selected.Contains(j);

                    switch (line.Type)
                    {
                        case TextDiffLineType.Normal:
                            body.Add((' ', line));
                            oldCount++;
                            newCount++;
                            break;
                        case TextDiffLineType.Added:
                            if (isSelected)
                            {
                                body.Add(('+', line));
                                newCount++;
                                hasSelected = true;
                            }
                            else if (revert)
                            {
                                // The line stays in the target, so it becomes context.
                                body.Add((' ', line));
                                oldCount++;
                                newCount++;
                            }
                            break;
                        case TextDiffLineType.Deleted:
                            if (isSelected)
                            {
                                body.Add(('-', line));
                                oldCount++;
                                hasSelected = true;
                            }
                            else if (!revert)
                            {
                                // The line stays in the target, so it becomes context.
                                body.Add((' ', line));
                                oldCount++;
                                newCount++;
                            }
                            break;
                    }
                }

                if (!hasSelected)
                    continue;

                // The side that the patch is applied onto keeps its original position. The other side is shifted by
                // the changes of the previous hunks that were written.
                string header;
                if (revert)
                {
                    var start = ShiftedStart(newStart, newCount, oldCount, delta);
                    header = $"@@ -{start},{oldCount} +{newStart},{newCount} @@";
                    delta += oldCount - newCount;
                }
                else
                {
                    var start = ShiftedStart(oldStart, oldCount, newCount, delta);
                    header = $"@@ -{oldStart},{oldCount} +{start},{newCount} @@";
                    delta += newCount - oldCount;
                }

                hunks.Add((header, body));
            }

            if (hunks.Count == 0)
                return false;

            using var writer = CreateWriter(saveTo, revert);
            foreach (var (header, body) in hunks)
            {
                writer.WriteLine(header);
                foreach (var (prefix, line) in body)
                    Append(writer, prefix, line);
            }

            return true;
        }

        private static int ShiftedStart(int baseStart, int baseCount, int otherCount, int delta)
        {
            // In unified diffs an empty range starts at the line *before* it, while a non-empty range starts at its
            // first line.
            var start = baseStart + delta;
            if (baseCount == 0 && otherCount > 0)
                start++;
            else if (baseCount > 0 && otherCount == 0)
                start--;

            return start;
        }

        private StreamWriter CreateWriter(string saveTo, bool revert)
        {
            var writer = new StreamWriter(saveTo) { NewLine = "\n" };
            writer.WriteLine($"diff --git \"a/{_targetFile}\" \"b/{_targetFile}\"");

            if (_diff.OldMode == 0)
            {
                if (_diff.NewMode == 0 || revert)
                {
                    writer.WriteLine($"index {_diff.OldHash}..{_diff.NewHash}");
                    writer.WriteLine($"--- a/{_targetFile}");
                }
                else
                {
                    writer.WriteLine($"new file mode {_diff.NewMode}");
                    writer.WriteLine($"--- /dev/null");
                }
            }
            else if (_diff.NewMode == 0)
            {
                writer.WriteLine($"index {_diff.OldHash}..{_diff.NewHash} {_diff.OldMode}");
                writer.WriteLine($"--- a/{_targetFile}");
            }
            else
            {
                writer.WriteLine($"--- a/{_targetFile}");
            }

            writer.WriteLine($"+++ b/{_targetFile}");
            return writer;
        }

        private static void Append(StreamWriter writer, char prefix, TextDiffLine line)
        {
            writer.Flush();

            writer.BaseStream.WriteByte((byte)prefix);
            writer.BaseStream.Write(line.RawContent);
            writer.BaseStream.WriteByte((byte)'\n');

            if (line.NoNewLineEndOfFile)
                writer.WriteLine("\\ No newline at end of file");
        }

        private readonly string _targetFile;
        private readonly TextDiff _diff;
        private readonly HashSet<int> _selected;
    }
}
