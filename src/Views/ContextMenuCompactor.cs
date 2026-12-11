using System;
using System.Collections.Generic;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace SourceGit.Views
{
    /// <summary>
    ///     Keeps branch / commit / tag context menus short: counts which actions are used and moves
    ///     the rarely used ones into a "More options" submenu. Item order is never changed.
    /// </summary>
    public static class ContextMenuCompactor
    {
        public static readonly AttachedProperty<string> ActionKeyProperty =
            AvaloniaProperty.RegisterAttached<MenuItem, string>("ActionKey", typeof(ContextMenuCompactor));

        public static string GetActionKey(MenuItem item) => item.GetValue(ActionKeyProperty);

        /// <summary>
        ///     Marks a menu item as a trackable action. <paramref name="kind"/> is one of the
        ///     <see cref="Models.ContextMenuUsage"/> menu kinds.
        /// </summary>
        public static MenuItem Track(this MenuItem item, string kind, string action)
        {
            item.SetValue(ActionKeyProperty, Models.ContextMenuUsage.MakeStatsKey(kind, action));
            return item;
        }

        /// <summary>
        ///     Hooks up usage counting for every tracked item and, when enabled in the preferences,
        ///     moves the less used actions into a "More options" submenu. Sections started by a
        ///     <c>section_header</c> item are compacted separately.
        /// </summary>
        public static void Compact(this ContextMenu menu, Control owner)
        {
            if (menu == null)
                return;

            var prefs = ViewModels.Preferences.Instance;
            var items = new List<object>();
            foreach (var item in menu.Items)
                items.Add(item);

            foreach (var item in items)
            {
                if (item is MenuItem mi)
                    HookUsage(mi, []);
            }

            if (!prefs.CompactContextMenus)
                return;

            // Split into sections at section headers.
            var sections = new List<List<object>>() { new() };
            foreach (var item in items)
            {
                if (item is MenuItem mi && mi.Classes.Contains("section_header") && sections[^1].Count > 0)
                    sections.Add([]);

                sections[^1].Add(item);
            }

            var result = new List<object>();
            var pending = new List<(MenuItem More, List<object> Hidden)>();
            var changed = false;
            foreach (var section in sections)
            {
                var compacted = CompactSection(section, owner, prefs.ContextMenuUsage, pending);
                if (compacted != null)
                    changed = true;

                if (result.Count > 0 && !IsSeparator(result[^1]))
                    result.Add(new MenuItem() { Header = "-" });

                result.AddRange(compacted ?? section);
            }

            if (!changed)
                return;

            // Detach every item from the menu before re-parenting it: an item added to another
            // ItemsControl while it still has a logical parent is not re-parented, and opening the
            // menu then crashes.
            for (int i = menu.Items.Count - 1; i >= 0; i--)
                menu.Items.RemoveAt(i);

            foreach (var (more, hidden) in pending)
            {
                foreach (var item in hidden)
                    more.Items.Add(item);
            }

            foreach (var item in Clean(result))
                menu.Items.Add(item);
        }

        private static List<object> CompactSection(List<object> section, Control owner, Dictionary<string, Models.MenuActionUsage> stats, List<(MenuItem, List<object>)> pending)
        {
            var actions = new List<Models.ContextMenuAction>();
            string kind = null;
            foreach (var item in section)
            {
                if (item is not MenuItem mi || GetActionKey(mi) is not { } key)
                    continue;

                var (itemKind, action) = Split(key);
                kind ??= itemKind;
                if (itemKind.Equals(kind, StringComparison.Ordinal))
                    actions.Add(new Models.ContextMenuAction(action, mi.IsEnabled));
            }

            if (kind == null)
                return null;

            var visible = Models.ContextMenuUsage.SelectVisible(kind, actions, stats);
            if (visible == null)
                return null;

            var shown = new List<object>();
            var hidden = new List<object>();
            foreach (var item in section)
            {
                if (IsSeparator(item))
                {
                    shown.Add(item);
                    hidden.Add(new MenuItem() { Header = "-" });
                    continue;
                }

                if (item is MenuItem mi && GetActionKey(mi) is { } key)
                {
                    var (itemKind, action) = Split(key);
                    if (itemKind.Equals(kind, StringComparison.Ordinal) && !visible.Contains(action))
                    {
                        hidden.Add(item);
                        continue;
                    }
                }

                shown.Add(item);
            }

            var more = new MenuItem();
            more.Header = App.Text("ContextMenu.MoreOptions");
            more.Icon = owner.CreateMenuIcon("Icons.More");
            pending.Add((more, Clean(hidden)));

            var output = Clean(shown);
            output.Add(new MenuItem() { Header = "-" });
            output.Add(more);
            return output;
        }

        private static void HookUsage(MenuItem item, List<string> keys)
        {
            if (IsSeparator(item))
                return;

            // Keys of all tracked ancestors count, so a click inside a tracked submenu (Copy › SHA)
            // counts for that submenu, and tag actions inside the commit menu also count for tags.
            var own = GetActionKey(item);
            if (own != null && !keys.Contains(own))
                keys = [.. keys, own];

            // The visibility-in-graph switcher holds toggle buttons that never raise Click: count a
            // change of the filter mode instead.
            if (item.Classes.Contains("filter_mode_switcher"))
            {
                if (keys.Count > 0 && item.Header is ViewModels.FilterModeInGraph switcher)
                {
                    var captured = keys;
                    switcher.PropertyChanged += (_, e) =>
                    {
                        if (e.PropertyName == nameof(ViewModels.FilterModeInGraph.IsFiltered))
                        {
                            foreach (var key in captured)
                                ViewModels.Preferences.Instance.RecordContextMenuUsage(key);
                        }
                    };
                }

                return;
            }

            // Count leaf clicks only: opening a submenu is not using an action.
            if (item.Items.Count == 0)
            {
                if (keys.Count == 0)
                    return;

                var captured = keys;
                item.AddHandler(MenuItem.ClickEvent, (_, _) =>
                {
                    foreach (var key in captured)
                        ViewModels.Preferences.Instance.RecordContextMenuUsage(key);
                }, RoutingStrategies.Bubble, true);
                return;
            }

            foreach (var child in item.Items)
            {
                if (child is MenuItem sub)
                    HookUsage(sub, keys);
            }
        }

        private static List<object> Clean(List<object> items)
        {
            var output = new List<object>();
            foreach (var item in items)
            {
                if (IsSeparator(item) && (output.Count == 0 || IsSeparator(output[^1])))
                    continue;

                output.Add(item);
            }

            while (output.Count > 0 && IsSeparator(output[^1]))
                output.RemoveAt(output.Count - 1);

            return output;
        }

        private static bool IsSeparator(object item)
        {
            return item is Separator || item is MenuItem { Header: "-" };
        }

        private static (string Kind, string Action) Split(string key)
        {
            var idx = key.IndexOf('.');
            return idx < 0 ? (string.Empty, key) : (key.Substring(0, idx), key.Substring(idx + 1));
        }
    }
}
