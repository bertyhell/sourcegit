using System;
using System.Collections.Generic;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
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
        ///     <c>section_header</c> item are compacted separately, but share one submenu at the end
        ///     of the menu, in which the section headers are repeated.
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
            var overflow = new List<object>();
            foreach (var section in sections)
            {
                var (shown, hidden) = CompactSection(section, prefs.ContextMenuUsage);

                if (result.Count > 0)
                    result.Add(new MenuItem() { Header = "-" });

                result.AddRange(shown);

                if (hidden.Count == 0)
                    continue;

                if (overflow.Count > 0)
                    overflow.Add(new MenuItem() { Header = "-" });

                if (section[0] is MenuItem header && header.Classes.Contains("section_header"))
                    overflow.Add(CloneSectionHeader(header));

                overflow.AddRange(hidden);
            }

            if (overflow.Count == 0)
                return;

            // Detach every item from the menu before re-parenting it: an item added to another
            // ItemsControl while it still has a logical parent is not re-parented, and opening the
            // menu then crashes.
            for (int i = menu.Items.Count - 1; i >= 0; i--)
                menu.Items.RemoveAt(i);

            var more = new MenuItem();
            more.Header = App.Text("ContextMenu.MoreOptions");
            more.Icon = owner.CreateMenuIcon("Icons.More");
            foreach (var item in overflow)
                more.Items.Add(item);

            result.Add(new MenuItem() { Header = "-" });
            result.Add(more);

            foreach (var item in Clean(result))
                menu.Items.Add(item);
        }

        private static (List<object> Shown, List<object> Hidden) CompactSection(List<object> section, Dictionary<string, Models.MenuActionUsage> stats)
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
                return (section, []);

            var visible = Models.ContextMenuUsage.SelectVisible(kind, actions, stats);
            if (visible == null)
                return (section, []);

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

            return (Clean(shown), Clean(hidden));
        }

        private static MenuItem CloneSectionHeader(MenuItem header)
        {
            var clone = new MenuItem() { Header = header.Header };
            clone.Classes.Add("section_header");

            // A control can only have one parent, so the icon can not be shared.
            if (header.Icon is Path icon)
                clone.Icon = new Path() { Data = icon.Data, Width = icon.Width, Height = icon.Height, Stretch = icon.Stretch };

            return clone;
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
