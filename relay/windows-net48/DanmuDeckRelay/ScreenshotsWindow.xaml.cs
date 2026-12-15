using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace DanmuDeck.Relay
{
    // 截图: pictures sent from the console, newest first; click one for the viewer.
    public partial class ScreenshotsWindow : Window
    {
        internal sealed class Tile
        {
            public Screenshots.Shot Shot { get; init; }
            public BitmapImage Thumb { get; init; }
            public string Caption { get; init; }
            public string Meta { get; init; }
        }

        private List<Tile> _tiles = new List<Tile>();
        private int _index = -1;
        private readonly DispatcherTimer _toast;

        public ScreenshotsWindow()
        {
            InitializeComponent();
            _toast = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
            _toast.Tick += (s, e) => { _toast.Stop(); Toast.Visibility = Visibility.Collapsed; };
            RelayHub.ScreenshotReceived += OnReceived;
            Closed += (s, e) => RelayHub.ScreenshotReceived -= OnReceived;
            Reload();
        }

        private void OnReceived(Screenshots.Shot shot) => Dispatcher.BeginInvoke(new Action(() => { if (Viewer.Visibility != Visibility.Visible) Reload(); }));

        private static BitmapImage Load(string path, int width)
        {
            try
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad; // the file stays deletable
                image.UriSource = new Uri(path);
                if (width > 0) image.DecodePixelWidth = width;
                image.EndInit();
                image.Freeze();
                return image;
            }
            catch (Exception) { return null; }
        }

        private void Reload()
        {
            _tiles = Screenshots.List().Select(s => new Tile
            {
                Shot = s, Thumb = Load(s.Path, 600), Caption = string.IsNullOrEmpty(s.Title) ? Path.GetFileName(s.Path) : s.Title,
                Meta = string.Join(" · ", new[] { s.From, s.Time.ToString("yyyy-MM-dd HH:mm") }.Where(t => !string.IsNullOrEmpty(t)))
            }).ToList();
            Grid.ItemsSource = _tiles;
            Empty.Visibility = _tiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Summary.Text = _tiles.Count == 0 ? "保存到图片的截图在 图片\\DanmuDeck" : "共 " + _tiles.Count + " 张 · 保存到图片的截图在 图片\\DanmuDeck";
        }

        private void Tile_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as Button)?.Tag is Tile tile) Open(_tiles.IndexOf(tile));
        }

        private void Open(int index)
        {
            if (index < 0 || index >= _tiles.Count) return;
            _index = index;
            var tile = _tiles[index];
            Big.Source = Load(tile.Shot.Path, 0);
            ViewerCaption.Text = (index + 1) + " / " + _tiles.Count + "  ·  " + tile.Caption;
            ViewerMeta.Text = tile.Meta;
            Viewer.Visibility = Visibility.Visible;
            Viewer.Focus();
        }

        private void CloseViewer()
        {
            Viewer.Visibility = Visibility.Collapsed;
            Big.Source = null;
            _index = -1;
        }

        private void ShowToast(string text)
        {
            ToastText.Text = text;
            Toast.Visibility = Visibility.Visible;
            _toast.Stop();
            _toast.Start();
        }

        private void Previous_Click(object sender, RoutedEventArgs e) => Open(_index - 1);
        private void Next_Click(object sender, RoutedEventArgs e) => Open(_index + 1);
        private void Close_Click(object sender, RoutedEventArgs e) => CloseViewer();

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            if (_index < 0) return;
            try { ShowToast("已保存到 " + Screenshots.SaveToPictures(_tiles[_index].Shot)); }
            catch (Exception ex) { ShowToast("保存失败：" + ex.Message); }
        }

        private void Copy_Click(object sender, RoutedEventArgs e)
        {
            if (_index < 0) return;
            try { Clipboard.SetImage(Load(_tiles[_index].Shot.Path, 0)); ShowToast("已复制到剪贴板"); }
            catch (Exception ex) { ShowToast("复制失败：" + ex.Message); }
        }

        private void Delete_Click(object sender, RoutedEventArgs e)
        {
            if (_index < 0) return;
            if (MessageBox.Show(this, "删除这张截图？已保存到「图片」的不受影响。", "删除截图", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
            int at = _index;
            Big.Source = null;
            Screenshots.Delete(_tiles[at].Shot);
            Reload();
            RelayHub.Notify();
            if (_tiles.Count == 0) CloseViewer(); else Open(Math.Min(at, _tiles.Count - 1));
        }

        private void OpenSaved_Click(object sender, RoutedEventArgs e)
        {
            Directory.CreateDirectory(Screenshots.SavedFolder);
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + Screenshots.SavedFolder + "\"") { UseShellExecute = true });
        }

        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            if (Viewer.Visibility != Visibility.Visible) return;
            if (e.Key == Key.Escape) CloseViewer();
            else if (e.Key == Key.Left) Open(_index - 1);
            else if (e.Key == Key.Right) Open(_index + 1);
            else if (e.Key == Key.Delete) Delete_Click(sender, e);
            else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control) Copy_Click(sender, e);
            else if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control) Save_Click(sender, e);
            else return;
            e.Handled = true;
        }
    }
}
