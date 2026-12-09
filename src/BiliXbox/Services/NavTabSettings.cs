using System;
using System.Collections.Generic;
using System.Linq;
using Windows.Storage;

namespace BiliXbox.Services
{
    // Top navigation tabs. The first five map to HomeSection values in order.
    internal enum NavTab { Live, Recommendations, Popular, Animation, Film, History, Favorites, Activity }

    internal sealed class NavTabEntry
    {
        public NavTab Tab { get; }
        public bool Visible { get; set; }
        public NavTabEntry(NavTab tab, bool visible) { Tab = tab; Visible = visible; }
        public bool IsSection => NavTabSettings.IsSection(Tab);
    }

    internal static class NavTabSettings
    {
        private const string OrderKey = "navTabOrder", HiddenKey = "navTabHidden";
        public static readonly NavTab[] DefaultOrder = (NavTab[])Enum.GetValues(typeof(NavTab));

        public static bool IsSection(NavTab tab) => tab <= NavTab.Film;

        public static string Label(NavTab tab)
        {
            switch (tab)
            {
                case NavTab.Live: return "直播";
                case NavTab.Recommendations: return "推荐";
                case NavTab.Popular: return "热门";
                case NavTab.Animation: return "番剧";
                case NavTab.Film: return "影视";
                case NavTab.History: return "历史";
                case NavTab.Favorites: return "收藏";
                default: return "动态";
            }
        }

        public static List<NavTabEntry> Defaults() => DefaultOrder.Select(tab => new NavTabEntry(tab, true)).ToList();

        public static List<NavTabEntry> Load()
        {
            var values = ApplicationData.Current.LocalSettings.Values;
            object order, hidden;
            return Parse(values.TryGetValue(OrderKey, out order) ? order as string : null,
                values.TryGetValue(HiddenKey, out hidden) ? hidden as string : null);
        }

        public static void Save(IEnumerable<NavTabEntry> entries)
        {
            var list = Normalize(entries);
            var values = ApplicationData.Current.LocalSettings.Values;
            values[OrderKey] = string.Join(",", list.Select(entry => entry.Tab.ToString()));
            values[HiddenKey] = string.Join(",", list.Where(entry => !entry.Visible).Select(entry => entry.Tab.ToString()));
        }

        // Unknown names are ignored, missing tabs are appended visible, and a
        // configuration that hides every section shows 推荐 again.
        internal static List<NavTabEntry> Parse(string order, string hidden)
        {
            var hiddenTabs = new HashSet<NavTab>(Split(hidden));
            return Normalize(Split(order).Select(tab => new NavTabEntry(tab, !hiddenTabs.Contains(tab)))
                .Concat(DefaultOrder.Select(tab => new NavTabEntry(tab, !hiddenTabs.Contains(tab)))));
        }

        internal static List<NavTabEntry> Normalize(IEnumerable<NavTabEntry> entries)
        {
            var seen = new HashSet<NavTab>();
            var list = new List<NavTabEntry>();
            foreach (var entry in entries ?? Enumerable.Empty<NavTabEntry>())
                if (entry != null && Enum.IsDefined(typeof(NavTab), entry.Tab) && seen.Add(entry.Tab))
                    list.Add(new NavTabEntry(entry.Tab, entry.Visible));
            foreach (var tab in DefaultOrder) if (seen.Add(tab)) list.Add(new NavTabEntry(tab, true));
            if (!list.Any(entry => entry.IsSection && entry.Visible))
                list.First(entry => entry.Tab == NavTab.Recommendations).Visible = true;
            return list;
        }

        // The page shown at start and on Back: 推荐 when visible, otherwise
        // the first visible section in the configured order.
        public static NavTab HomeTab(IEnumerable<NavTabEntry> entries)
        {
            var visible = entries.Where(entry => entry.IsSection && entry.Visible).Select(entry => entry.Tab).ToList();
            return visible.Contains(NavTab.Recommendations) ? NavTab.Recommendations : visible.FirstOrDefault();
        }

        private static IEnumerable<NavTab> Split(string value)
        {
            foreach (var part in (value ?? "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
            {
                NavTab tab;
                if (Enum.TryParse(part.Trim(), out tab) && Enum.IsDefined(typeof(NavTab), tab)) yield return tab;
            }
        }
    }
}
