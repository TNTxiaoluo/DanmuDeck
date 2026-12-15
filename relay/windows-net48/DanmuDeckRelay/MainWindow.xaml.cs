using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DanmuDeck.Relay
{
    public partial class MainWindow : Window
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunName = "DanmuDeckRelay";
        private readonly DispatcherTimer _refresh;
        private bool _dirty = true;
        private ScreenshotsWindow _screenshots;

        internal sealed record DeviceRow(string DeviceId, string Name, string Detail, string Glyph);

        public MainWindow()
        {
            InitializeComponent();
            AutoStart.IsChecked = AutoStartEnabled;
            // Hub events arrive on network threads: render at most 4 times a second.
            RelayHub.Changed += MarkDirty;
            _refresh = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (s, e) => { if (_dirty) Render(); }, Dispatcher);
            Closed += (s, e) => { RelayHub.Changed -= MarkDirty; _refresh.Stop(); };
            Loaded += (s, e) =>
            {
                Render();
                if (!Store.Welcomed)
                {
                    Store.Welcomed = true;
                    if (Store.Pairings().Count == 0) AddDevice_Click(this, null);
                }
            };
        }

        private void MarkDirty() => _dirty = true;

        private void Render()
        {
            _dirty = false;
            var pairings = Store.Pairings();
            var online = RelayHub.OnlinePeers().ToList();
            var target = RelayHub.Target();
            Devices.ItemsSource = pairings.Select(p =>
            {
                bool isOnline = online.Any(o => o.DeviceId == p.DeviceId);
                string kind = p.Platform == "windows" ? "Windows" : "Xbox";
                string state = isOnline ? "在线" + (target?.DeviceId == p.DeviceId ? " · 正在接收投屏" : "") : "离线";
                return new DeviceRow(p.DeviceId, p.Name, kind + " · " + state, p.Platform == "windows" ? "" : "");
            }).ToList();
            NoDevices.Visibility = pairings.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            if (RelayHub.Failure != null)
            {
                StatusTitle.Text = "出现问题";
                StatusText.Text = RelayHub.Failure + "。可能是端口被占用，或者已经有一个 Relay 在运行。";
                StatusGlyph.Text = "";
            }
            else if (RelayHub.PairingTarget != null)
            {
                StatusTitle.Text = "正在配对";
                StatusText.Text = "请在弹幕舱里查看配对码";
                StatusGlyph.Text = "";
            }
            else if (online.Count > 0)
            {
                StatusTitle.Text = "可以投屏";
                StatusText.Text = string.Join("、", online.Select(o => o.Name)) + " 在线 · 手机上选「云视听小电视」投屏 · 本机 " + (RelayHub.LocalIp ?? "-");
                StatusGlyph.Text = "";
            }
            else
            {
                StatusTitle.Text = "正在运行";
                StatusText.Text = (pairings.Count == 0 ? "还没有配对设备" : "等待设备上线：在 Xbox 上打开弹幕舱") + " · 本机 " + (RelayHub.LocalIp ?? "未连接局域网");
                StatusGlyph.Text = "";
            }

            int count = Screenshots.List().Count;
            ScreenshotCount.Text = count == 0 ? "还没有收到截图" : "共 " + count + " 张";
            int logs = Screenshots.LogCount();
            LogCount.Text = logs == 0 ? "还没有收到日志 · 在弹幕舱 设置 里导出" : "共 " + logs + " 份 · 文档\\DanmuDeck\\Logs";
            Activity.Text = string.Join(Environment.NewLine, RelayHub.Recent(12));
        }

        private void AddDevice_Click(object sender, RoutedEventArgs e)
        {
            new PairWindow { Owner = this }.ShowDialog();
            Render();
        }

        private void Remove_Click(object sender, RoutedEventArgs e)
        {
            if ((sender as Button)?.Tag is not DeviceRow row) return;
            if (MessageBox.Show(this, "取消与「" + row.Name + "」的配对？之后需要重新输入配对码。", "取消配对", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
            RelayHub.Unpair(row.DeviceId);
            Render();
        }

        private void LinkBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) CastLink_Click(sender, e);
        }

        private async void CastLink_Click(object sender, RoutedEventArgs e)
        {
            string text = LinkBox.Text.Trim();
            if (text.Length == 0) return;
            LinkResult.Visibility = Visibility.Visible;
            if (RelayHub.Target() == null) { LinkResult.Text = "没有在线的设备：请先在 Xbox 上打开弹幕舱。"; return; }
            CastLink.IsEnabled = false;
            LinkResult.Text = "正在识别链接…";
            try
            {
                var result = await ShareLink.ResolveAsync(text);
                if (result == null) LinkResult.Text = "没有识别出视频、番剧或直播间链接。";
                else if (result.Unsupported) LinkResult.Text = "暂不支持番剧季度链接（" + result.Label + "），请复制具体某一集的链接。";
                else
                {
                    LinkResult.Text = "正在投屏 " + result.Label + "…";
                    var reply = await RelayHub.SendCommand("Play", result.Params);
                    LinkResult.Text = reply != null ? "已投到 " + RelayHub.Target()?.Name + "：" + result.Label : "设备没有响应，请看看弹幕舱上的提示。";
                    if (reply != null) LinkBox.Clear();
                }
            }
            finally { CastLink.IsEnabled = true; }
        }

        private void Screenshots_Click(object sender, RoutedEventArgs e) => OpenScreenshots();

        private void Logs_Click(object sender, RoutedEventArgs e) => OpenLogFolder();

        internal static void OpenLogFolder()
        {
            try
            {
                System.IO.Directory.CreateDirectory(Screenshots.LogFolder);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", "\"" + Screenshots.LogFolder + "\"") { UseShellExecute = true });
            }
            catch (Exception) { }
        }

        internal void OpenScreenshots()
        {
            if (_screenshots == null)
            {
                _screenshots = new ScreenshotsWindow { Owner = this };
                _screenshots.Closed += (s, a) => _screenshots = null;
            }
            _screenshots.Show();
            _screenshots.Activate();
        }

        private static bool AutoStartEnabled
        {
            get { using var key = Registry.CurrentUser.OpenSubKey(RunKey); return key?.GetValue(RunName) != null; }
        }

        private void AutoStart_Click(object sender, RoutedEventArgs e)
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (AutoStart.IsChecked == true) key.SetValue(RunName, "\"" + System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName + "\" --background");
            else key.DeleteValue(RunName, false);
        }
    }
}
