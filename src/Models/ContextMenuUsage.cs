using System;
using System.Collections.Generic;

namespace SourceGit.Models
{
    public class MenuActionUsage
    {
        public int Count { get; set; } = 0;
        public DateTime LastUsed { get; set; } = DateTime.MinValue;
    }

    public record ContextMenuAction(string Key, bool IsEnabled);

    public static class ContextMenuUsage
    {
        public const int MaxVisible = 7;
        public const int MinVisible = 3;

        public const string CurrentBranch = "CurrentBranch";
        public const string LocalBranch = "LocalBranch";
        public const string RemoteBranch = "RemoteBranch";
        public const string Tag = "Tag";
        public const string Commit = "Commit";

        /// <summary>
        ///     Ordered defaults per menu kind. The first <see cref="MinVisible"/> that are present
        ///     and enabled in a menu are shown when there is not enough usage data yet.
        /// </summary>
        public static readonly Dictionary<string, string[]> Defaults = new()
        {
            [CurrentBranch] = ["Pull", "Push", "FastForward", "CreateBranch", "CopyName"],
            [LocalBranch] = ["Checkout", "Merge", "Delete", "Push", "Rebase"],
            [RemoteBranch] = ["Checkout", "Merge", "Delete", "PullInto", "CompareWithHead"],
            [Tag] = ["CreateBranch", "Push", "Delete", "Checkout", "Copy"],
            [Commit] = ["CreateBranch", "CherryPick", "Copy", "Reset", "Revert"],
        };

        public static string BranchKind(Branch branch)
        {
            if (!branch.IsLocal)
                return RemoteBranch;

            return branch.IsCurrent ? CurrentBranch : LocalBranch;
        }

        public static string MakeStatsKey(string kind, string action)
        {
            return $"{kind}.{action}";
        }

        /// <summary>
        ///     Decides which actions stay on the first level of a context menu.
        /// </summary>
        /// <param name="kind">Menu kind, one of the constants above.</param>
        /// <param name="actions">Actions present in the menu, in menu order.</param>
        /// <param name="stats">Usage statistics, keyed by <see cref="MakeStatsKey"/>.</param>
        /// <returns>Keys of the actions to keep visible, or null when the menu should not be trimmed.</returns>
        public static HashSet<string> SelectVisible(string kind, IReadOnlyList<ContextMenuAction> actions, IReadOnlyDictionary<string, MenuActionUsage> stats)
        {
            var present = new List<ContextMenuAction>();
            var seen = new HashSet<string>();
            foreach (var a in actions)
            {
                if (seen.Add(a.Key))
                    present.Add(a);
            }

            // 1. Only actions used at least once can be visible: most used first, most recently used on ties.
            var used = new List<(string Key, MenuActionUsage Usage)>();
            foreach (var a in present)
            {
                if (stats != null && stats.TryGetValue(MakeStatsKey(kind, a.Key), out var usage) && usage.Count > 0)
                    used.Add((a.Key, usage));
            }

            used.Sort((l, r) =>
            {
                var byCount = r.Usage.Count.CompareTo(l.Usage.Count);
                return byCount != 0 ? byCount : r.Usage.LastUsed.CompareTo(l.Usage.LastUsed);
            });

            var visible = new HashSet<string>();
            for (int i = 0; i < used.Count && visible.Count < MaxVisible; i++)
                visible.Add(used[i].Key);

            // 2. Pad with the defaults of this menu kind.
            if (visible.Count < MinVisible && Defaults.TryGetValue(kind, out var defaults))
            {
                foreach (var key in defaults)
                {
                    if (visible.Count >= MinVisible)
                        break;

                    var action = present.Find(x => x.Key.Equals(key, StringComparison.Ordinal));
                    if (action is { IsEnabled: true })
                        visible.Add(key);
                }
            }

            // 3. Defaults not available in this menu (bare repo, no upstream, ...): use menu order.
            foreach (var a in present)
            {
                if (visible.Count >= MinVisible)
                    break;

                if (a.IsEnabled)
                    visible.Add(a.Key);
            }

            // Every action is visible: no "More options" needed.
            if (visible.Count >= present.Count)
                return null;

            return visible;
        }
    }
}
