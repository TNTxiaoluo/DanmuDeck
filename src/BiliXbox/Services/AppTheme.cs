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
                        && value == (int)AppThemeChoice.Light ? AppThemeChoice.Light : AppThemeChoice.Dark; // 跟随系统 was removed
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

        public static Color Map(Color dark)
        {
            if (IsBrand(dark)) { var accent = AccentColor; return Color.FromArgb(dark.A, accent.R, accent.G, accent.B); }
            return IsLight ? ToLight(dark) : dark;
        }

        // ------------------------------------------------------------ accent and dimming

        private const string AccentKey = "appAccent", FocusAccentKey = "appFocusAccent", DimKey = "appDim";
        internal static readonly Color Brand = Color.FromArgb(255, 251, 114, 153);
        internal static readonly string[] AccentNames = { "哔哩粉", "天蓝", "薄荷绿", "活力橙", "薰衣紫", "樱桃红", "柠檬黄" };
        internal static readonly Color[] AccentColors =
        {
            Brand, Color.FromArgb(255, 102, 204, 255), Color.FromArgb(255, 79, 209, 165), Color.FromArgb(255, 255, 159, 67),
            Color.FromArgb(255, 167, 139, 250), Color.FromArgb(255, 255, 92, 108), Color.FromArgb(255, 245, 200, 76)
        };
        internal static readonly string[] DimNames = { "关", "轻", "中", "重" };
        private static readonly double[] DimOpacity = { 0, .12, .22, .32 };
        private static int? _accent, _dim;
        private static bool? _focusAccent;

        private static bool IsBrand(Color c) => c.R == Brand.R && c.G == Brand.G && c.B == Brand.B;

        private static int ReadIndex(string key, int count)
        {
            object saved;
            return ApplicationData.Current.LocalSettings.Values.TryGetValue(key, out saved) && saved is int value && value >= 0 && value < count ? value : 0;
        }

        public static int Accent
        {
            get { if (_accent == null) _accent = ReadIndex(AccentKey, AccentColors.Length); return _accent.Value; }
            set { _accent = value; ApplicationData.Current.LocalSettings.Values[AccentKey] = value; }
        }

        public static Color AccentColor => AccentColors[Accent];

        // Focused buttons and card rings use the accent colour instead of white
        // (dark theme) or near-black (light theme). On unless turned off.
        public static bool FocusAccent
        {
            get
            {
                if (_focusAccent == null)
                {
                    object saved;
                    _focusAccent = ApplicationData.Current.LocalSettings.Values.TryGetValue(FocusAccentKey, out saved) && saved is bool value ? value : true;
                }
                return _focusAccent.Value;
            }
            set { _focusAccent = value; ApplicationData.Current.LocalSettings.Values[FocusAccentKey] = value; }
        }

        // A black layer over the light interface (never over video).
        public static int DimLevel
        {
            get { if (_dim == null) _dim = ReadIndex(DimKey, DimNames.Length); return _dim.Value; }
            set { _dim = value; ApplicationData.Current.LocalSettings.Values[DimKey] = value; }
        }

        public static double DimOpacityFor(int level) => DimOpacity[Math.Max(0, Math.Min(DimOpacity.Length - 1, level))];

        // Opacity of the player's side panels (评论、画质、弹幕设置); 90% unless changed.
        private const string PanelOpacityKey = "playerPanelOpacity";
        internal static readonly int[] PanelOpacityPercents = { 100, 90, 80, 70, 60, 50 };
        private static int? _panelOpacity;
        public static int PanelOpacityIndex
        {
            get
            {
                if (_panelOpacity == null)
                {
                    object saved;
                    _panelOpacity = ApplicationData.Current.LocalSettings.Values.TryGetValue(PanelOpacityKey, out saved) && saved is int value
                        && value >= 0 && value < PanelOpacityPercents.Length ? value : 1;
                }
                return _panelOpacity.Value;
            }
            set { _panelOpacity = value; ApplicationData.Current.LocalSettings.Values[PanelOpacityKey] = value; }
        }

        // The panel colour of the current theme at the chosen opacity.
        public static Color PanelBackground
        {
            get
            {
                var tint = IsLight ? Color.FromArgb(255, 242, 242, 247) : Color.FromArgb(255, 0, 0, 0);
                return Color.FromArgb((byte)Math.Round(PanelOpacityPercents[PanelOpacityIndex] * 2.55), tint.R, tint.G, tint.B);
            }
        }

        // Text on an accent fill: every palette colour is light enough for dark text.
        internal static readonly Color OnAccent = Color.FromArgb(255, 17, 18, 22);

        // Repaints the accent in App.xaml's brushes (theme dictionaries keep
        // shared instances, so every ThemeResource user follows) and every
        // brush handed out by Brush(). Call before and after the page loads.
        public static void ApplyAccent()
        {
            var accent = AccentColor;
            var resources = Application.Current.Resources;
            foreach (var name in new[] { "Default", "Light" })
            {
                object value;
                if (!resources.ThemeDictionaries.TryGetValue(name, out value) || !(value is ResourceDictionary themed)) continue;
                SetBrush(themed, "ThBFFFB7299", accent);
                bool light = name == "Light";
                SetBrush(themed, "TvFocusFillBrush", FocusAccent ? accent : light ? Color.FromArgb(255, 20, 20, 22) : Color.FromArgb(255, 245, 245, 247));
                SetBrush(themed, "TvFocusRingBrush", FocusAccent ? accent : light ? Color.FromArgb(255, 20, 20, 20) : Color.FromArgb(255, 255, 255, 255));
                SetBrush(themed, "TvFocusForegroundBrush", FocusAccent ? OnAccent : light ? Color.FromArgb(255, 255, 255, 255) : Color.FromArgb(255, 17, 18, 22));
            }
            SetBrush(resources, "SystemControlHighlightAccentBrush", accent);
            SetBrush(resources, "SystemControlHighlightAltAccentBrush", accent);
            foreach (var pair in _brushes) pair.Value.Color = Map(pair.Key);
            foreach (var stop in _stops) stop.Target.Color = Map(stop.Dark);
        }

        private static void SetBrush(ResourceDictionary dictionary, string key, Color color)
        {
            object value;
            if (dictionary.TryGetValue(key, out value) && value is SolidColorBrush brush) brush.Color = color;
        }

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
