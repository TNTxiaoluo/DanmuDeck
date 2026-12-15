using System;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Windows;
using Forms = System.Windows.Forms;

namespace DanmuDeck.Relay
{
    // Tray app: the relay keeps running with the window closed; 退出 in the tray menu stops it.
    public partial class App : Application
    {
        private const string InstanceName = "DanmuDeckRelay.SingleInstance";
        private Mutex _single;
        private EventWaitHandle _activate;
        private RelayEngine _engine;
        private Forms.NotifyIcon _tray;
        private MainWindow _main;

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            _single = new Mutex(true, InstanceName, out bool first);
            _activate = new EventWaitHandle(false, EventResetMode.AutoReset, InstanceName + ".Show");
            if (!first)
            {
                // Already running: bring that window forward instead.
                _activate.Set();
                Shutdown();
                return;
            }
            new Thread(() => { while (_activate.WaitOne()) Dispatcher.BeginInvoke(new Action(ShowMain)); }) { IsBackground = true }.Start();

            _engine = new RelayEngine();
            _engine.Start();
            RelayHub.ScreenshotReceived += shot => Dispatcher.BeginInvoke(new Action(() =>
            {
                _balloonLog = false;
                _tray?.ShowBalloonTip(4000, "收到来自 " + shot.From + " 的截图", string.IsNullOrEmpty(shot.Title) ? Path.GetFileName(shot.Path) : shot.Title, Forms.ToolTipIcon.None);
            }));
            RelayHub.LogReceived += log => Dispatcher.BeginInvoke(new Action(() =>
            {
                _balloonLog = true;
                _tray?.ShowBalloonTip(4000, "收到来自 " + log.From + " 的日志", "已保存到 文档\\DanmuDeck\\Logs\\" + Path.GetFileName(log.Path), Forms.ToolTipIcon.None);
            }));
            CreateTray();

            bool background = Array.IndexOf(e.Args, "--background") >= 0;
            if (!background || !Store.Welcomed) ShowMain();
        }

        private void CreateTray()
        {
            var menu = new Forms.ContextMenuStrip();
            menu.Items.Add("打开 DanmuDeck Relay", null, (s, a) => ShowMain());
            menu.Items.Add("查看截图", null, (s, a) => { ShowMain(); _main.OpenScreenshots(); });
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("退出", null, (s, a) => Quit());
            Icon icon;
            using (var stream = GetResourceStream(new Uri("pack://application:,,,/Assets/relay.ico")).Stream) icon = new Icon(stream);
            _tray = new Forms.NotifyIcon { Icon = icon, Text = "DanmuDeck Relay", Visible = true, ContextMenuStrip = menu };
            _tray.MouseClick += (s, a) => { if (a.Button == Forms.MouseButtons.Left) ShowMain(); };
            _tray.BalloonTipClicked += (s, a) => { if (_balloonLog) MainWindow_OpenLogs(); else { ShowMain(); _main.OpenScreenshots(); } };
        }

        private bool _balloonLog;

        private static void MainWindow_OpenLogs() => DanmuDeck.Relay.MainWindow.OpenLogFolder();

        internal void ShowMain()
        {
            if (_main == null)
            {
                _main = new MainWindow();
                _main.Closed += (s, a) => _main = null;
            }
            _main.Show();
            if (_main.WindowState == WindowState.Minimized) _main.WindowState = WindowState.Normal;
            _main.Activate();
        }

        internal void Quit()
        {
            _tray.Visible = false;
            _tray.Dispose();
            _engine?.Dispose();
            Shutdown();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            if (_tray != null) _tray.Visible = false;
            base.OnExit(e);
        }
    }
}
