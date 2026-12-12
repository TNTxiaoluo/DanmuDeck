using System;
using System.Collections.Generic;
using Windows.Storage;
using Windows.UI;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Media;

namespace BiliXbox.Services
{
    internal enum AppThemeChoice { Dark = 0, Light = 1, System = 2 }

    // Interface theme. XAML uses ThemeDictionaries (Default = dark, Light);
    // UI built in code describes its colours in the dark design and gets them
    // mapped here, so a theme switch can repaint those brushes in place.
    internal static class AppTheme
    {
        private const string SettingKey = "appTheme";
        // Strong references: a WeakReference to a XAML brush only holds its
        // managed wrapper, which can be collected while the native brush is
        // still painting an element, so a later theme switch missed it.
        // Brushes are shared per design colour (nothing mutates them), which
        // bounds the cache by the number of distinct colours.
        private static readonly Dictionary<Color, SolidColorBrush> _brushes = new Dictionary<Color, SolidColorBrush>();
        private static readonly List<Tracked> _stops = new List<Tracked>();
        private static AppThemeChoice? _choice;
        private static bool? _light;

        private struct Tracked
        {
            public GradientStop Target;
            public Color Dark;
        }

        public static AppThemeChoice Choice
        {
            get
            {
                if (_choice == null)
                {
                    object saved;
                    _choice = ApplicationData.Current.LocalSettings.Values.TryGetValue(SettingKey, out saved) && saved is int value
                        && Enum.IsDefined(typeof(AppThemeChoice), value) ? (AppThemeChoice)value : AppThemeChoice.Dark;
                }
                return _choice.Value;
            }
            set
            {
                _choice = value;
                ApplicationData.Current.LocalSettings.Values[SettingKey] = (int)value;
            }
        }

        public static bool IsLight
        {
            get { if (_light == null) _light = Resolve(Choice); return _light.Value; }
        }

        public static ElementTheme ElementTheme => IsLight ? ElementTheme.Light : ElementTheme.Dark;
        public static ApplicationTheme ApplicationTheme => IsLight ? ApplicationTheme.Light : ApplicationTheme.Dark;

        public static string Label(AppThemeChoice choice)
            => choice == AppThemeChoice.Light ? "浅色" : choice == AppThemeChoice.System ? "跟随系统" : "深色";

        public static bool Resolve(AppThemeChoice choice)
        {
            if (choice == AppThemeChoice.Light) return true;
            if (choice == AppThemeChoice.Dark) return false;
            try
            {
                var background = new UISettings().GetColorValue(UIColorType.Background);
                return background.R + background.G + background.B > 382;
            }
            catch (Exception) { return false; }
        }

        // Repaints every tracked brush and the page subtree. Returns whether
        // the effective theme changed.
        public static bool Apply(FrameworkElement root)
        {
            bool light = Resolve(Choice);
            bool changed = _light != light;
            _light = light;
            if (root != null) root.RequestedTheme = ElementTheme;
            if (!changed) return false;
            foreach (var pair in _brushes) pair.Value.Color = Map(pair.Key);
            foreach (var stop in _stops) stop.Target.Color = Map(stop.Dark);
            return true;
        }

        public static SolidColorBrush Brush(byte a, byte r, byte g, byte b) => Brush(Color.FromArgb(a, r, g, b));

        // Shared brush for a colour of the dark design, repainted on a theme
        // switch. Do not change its Color: other elements use the same brush.
        public static SolidColorBrush Brush(Color dark)
        {
            SolidColorBrush brush;
            if (!_brushes.TryGetValue(dark, out brush)) _brushes[dark] = brush = new SolidColorBrush(Map(dark));
            return brush;
        }

        // Brushes for UI drawn over video (player chrome, live room): always
        // the dark design, whatever the interface theme.
        public static SolidColorBrush Fixed(byte a, byte r, byte g, byte b) => new SolidColorBrush(Color.FromArgb(a, r, g, b));

        public static GradientStop Stop(Color dark, double offset)
        {
            var stop = new GradientStop { Color = Map(dark), Offset = offset };
            _stops.Add(new Tracked { Target = stop, Dark = dark });
            return stop;
        }

        public static Color Map(Color dark) => IsLight ? ToLight(dark) : dark;

        // Theme resource from App.xaml for the current theme (indexer lookups
        // on Application.Resources follow the launch theme, not later switches).
        public static object Resource(string key)
        {
            object value;
            var dictionaries = Application.Current.Resources.ThemeDictionaries;
            if (dictionaries.TryGetValue(IsLight ? "Light" : "Default", out value) && value is ResourceDictionary themed
                && themed.TryGetValue(key, out value)) return value;
            return Application.Current.Resources[key];
        }

        // The dark design inverted for a light page. Neutral greys flip their
        // lightness (dark surfaces become light surfaces, light text becomes
        // dark text, white glass becomes black glass and the reverse); brand
        // colours stay, pastel text colours are darkened for contrast. The Light
        // dictionary in App.xaml uses the same mapping.
        internal static Color ToLight(Color c)
        {
            int max = Math.Max(c.R, Math.Max(c.G, c.B)), min = Math.Min(c.R, Math.Min(c.G, c.B));
            if (max - min > 48)
            {
                if (min <= 125) return c;
                return Color.FromArgb(c.A, (byte)(c.R * .58), (byte)(c.G * .58), (byte)(c.B * .58));
            }
            int v = (c.R + c.G + c.B) / 3;
            if (v < 60)
            {
                if (c.A < 255) return Color.FromArgb(c.A, 242, 242, 247);
                if (v <= 16) return Color.FromArgb(255, 242, 242, 247);
                if (v <= 34) return Color.FromArgb(255, 255, 255, 255);
                return Color.FromArgb(255, 229, 229, 234);
            }
            int target = v >= 128 ? Math.Max(20, 240 - v) : 255 - v;
            int delta = target - v;
            return Color.FromArgb(c.A, Clamp(c.R + delta), Clamp(c.G + delta), Clamp(c.B + delta));
        }

        private static byte Clamp(int value) => (byte)Math.Max(0, Math.Min(255, value));
    }
}
