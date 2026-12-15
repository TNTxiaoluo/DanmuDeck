using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DanmuDeck.Relay
{
    // 添加设备: the Xbox shows a 6-digit code, type it here.
    public partial class PairWindow : Window
    {
        private readonly Border[] _boxes = new Border[6];
        private readonly TextBlock[] _texts = new TextBlock[6];
        private string _platform;
        private bool _done;

        public PairWindow()
        {
            InitializeComponent();
            for (int i = 0; i < 6; ++i)
            {
                _texts[i] = new TextBlock { FontSize = 28, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                _boxes[i] = new Border { CornerRadius = new CornerRadius(10), Margin = new Thickness(4, 0, 4, 0), BorderThickness = new Thickness(2), Child = _texts[i] };
                _boxes[i].SetResourceReference(Border.BackgroundProperty, "SubtleFillColorSecondaryBrush");
                DigitRow.Children.Add(_boxes[i]);
            }
            RelayHub.PairEventRaised += OnPairEvent;
            // 弹幕舱 for Windows receives casts directly; only Xbox pairs with the relay.
            Loaded += (s, e) => Begin("xbox");
            Closed += (s, e) =>
            {
                RelayHub.PairEventRaised -= OnPairEvent;
                RelayHub.EndPairing();
            };
        }


        private void Begin(string platform)
        {
            _platform = platform;
            RelayHub.BeginPairing(platform);
            string device = platform == "xbox" ? "Xbox" : "那台电脑";
            CodeHint.Text = "在" + device + "上打开弹幕舱，屏幕中间会弹出 6 位配对码，把它输入到下面。";
            // Retail Xbox may not see the multicast: it scans the subnet, and the IP is the manual fallback.
            if (platform == "xbox") CodeHint.Text += "\n没有弹出？在 Xbox 弹幕舱「设置 → 手动连接中转」输入本机 IP：" + (RelayHub.LocalIp ?? "未连接局域网") + "（端口 " + RelayServer.Port + "）";
            CodeBox.Text = "";
            Error.Visibility = Visibility.Collapsed;
            RenderState(RelayHub.PairingCandidates());
            RenderDigits();
            CodeBox.Focus();
        }

        private void RenderState(int candidates)
        {
            Waiting.Visibility = candidates == 0 ? Visibility.Visible : Visibility.Collapsed;
            State.Text = candidates == 0 ? "正在等待" + (_platform == "xbox" ? " Xbox" : "设备") + "上的弹幕舱连接…"
                : candidates == 1 ? "弹幕舱已显示配对码" : candidates + " 台设备已显示配对码，输入其中一台的即可";
        }

        private void RenderDigits()
        {
            string code = CodeBox.Text;
            for (int i = 0; i < 6; ++i)
            {
                _texts[i].Text = i < code.Length ? code[i].ToString() : "";
                bool current = i == Math.Min(code.Length, 5) && CodeBox.IsKeyboardFocused;
                _boxes[i].SetResourceReference(Border.BorderBrushProperty, current ? "AccentFillColorDefaultBrush" : "ControlStrokeColorDefaultBrush");
            }
        }

        private void Digits_MouseDown(object sender, MouseButtonEventArgs e) { CodeBox.Focus(); RenderDigits(); }

        private void CodeBox_PreviewTextInput(object sender, TextCompositionEventArgs e) => e.Handled = !e.Text.All(char.IsDigit);

        private void CodeBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            string digits = new string(CodeBox.Text.Where(char.IsDigit).Take(6).ToArray());
            if (digits != CodeBox.Text) { CodeBox.Text = digits; CodeBox.CaretIndex = digits.Length; return; }
            RenderDigits();
            if (digits.Length < 6) return;
            if (RelayHub.PairingCandidates() == 0)
            {
                ShowError("还没有设备连上来。请确认弹幕舱已经打开，并且和这台电脑在同一个局域网。");
                return;
            }
            Error.Visibility = Visibility.Collapsed;
            State.Text = "正在验证…";
            RelayHub.SubmitCode(digits);
        }

        private void ShowError(string text)
        {
            Error.Text = text;
            Error.Visibility = Visibility.Visible;
        }

        private void OnPairEvent(PairEvent e) => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_done) return;
            switch (e.Kind)
            {
                case PairEventKind.Candidates: RenderState(e.Count); break;
                case PairEventKind.Failed:
                    ShowError(e.Count > 0 ? "配对码不对，还可以再试 " + e.Count + " 次。" : "错误次数太多，这次配对已作废。请在弹幕舱里重新开始。");
                    CodeBox.Text = "";
                    RenderState(RelayHub.PairingCandidates());
                    break;
                case PairEventKind.Succeeded:
                    _done = true;
                    MessageBox.Show(this, "已和「" + e.Name + "」配对。现在可以用手机的哔哩哔哩投屏到「云视听小电视」了。", "配对成功", MessageBoxButton.OK, MessageBoxImage.Information);
                    Close();
                    break;
            }
        }));

        private void Cancel_Click(object sender, RoutedEventArgs e) => Close();
    }
}
