using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using BiliXbox.Controls;
using BiliXbox.Models;
using BiliXbox.Services;
using Windows.Storage;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;

namespace BiliXbox
{
    public sealed partial class MainPage
    {
        // 定时关闭 pauses whatever is playing (video, live or cast) when the
        // time is up. It keeps counting across videos and in the background.
        private readonly SleepTimerState _sleepTimer = new SleepTimerState();
        private readonly Stopwatch _sleepClock = Stopwatch.StartNew();
        private OptionRow _sleepRow;
        private string _sleepTitle;

        private void InitializeSleepTimer()
        {
            _sleepRow = AddOptionRow(new[] { "关" }
                .Concat(SleepTimerState.PresetMinutes.Select(minutes => minutes.ToString(CultureInfo.InvariantCulture) + ":00"))
                .Concat(new[] { "自定义" }).Select(label => new KeyValuePair<string, object>("定时关闭：" + label, label)), SelectSleepTimer);
            UpdateSleepTimerUi();
        }

        private async void SelectSleepTimer(int choice)
        {
            int minutes;
            if (choice == 0)
            {
                _sleepTimer.Stop();
                UpdateSleepTimerUi();
                SetStatus("定时关闭已取消");
                return;
            }
            if (choice <= SleepTimerState.PresetMinutes.Length) minutes = SleepTimerState.PresetMinutes[choice - 1];
            else
            {
                try { minutes = await ChooseSleepMinutesAsync(); }
                catch (Exception ex) when (!(ex is OutOfMemoryException)) { SetStatus("自定义时间未能打开：" + Friendly(ex)); return; }
                if (minutes <= 0 || _disposed) return;
            }
            _sleepTimer.Start(_sleepClock.Elapsed, minutes, choice);
            UpdateSleepTimerUi();
            SetStatus("将在 " + SleepClosingTime(minutes) + " 自动暂停播放");
        }

        private static string SleepClosingTime(int minutes) => DateTime.Now.AddMinutes(minutes).ToString("HH:mm", CultureInfo.InvariantCulture);

        // Returns 0 when the panel is closed without starting.
        private async Task<int> ChooseSleepMinutesAsync()
        {
            var values = ApplicationData.Current.LocalSettings.Values;
            int minutes = SleepTimerState.ClampMinutes(values["sleepTimerCustomMinutes"] as int? ?? 90);
            var summary = new TextBlock { FontSize = 30, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 12) };
            Action show = () => summary.Text = SleepTimerState.Format(TimeSpan.FromMinutes(minutes)) + " 后关闭（" + SleepClosingTime(minutes) + "）";
            var panel = new StackPanel { Spacing = 10 };
            panel.Children.Add(summary);
            var rows = new List<Button>();
            foreach (var step in new[] { new KeyValuePair<string, int>("1 小时", 60), new KeyValuePair<string, int>("10 分钟", 10), new KeyValuePair<string, int>("1 分钟", 1) })
            {
                var pair = new Grid { ColumnSpacing = 10 };
                for (int column = 0; column < 2; ++column)
                {
                    int change = column == 0 ? -step.Value : step.Value;
                    string label = (column == 0 ? "减 " : "加 ") + step.Key;
                    var button = CreateTvPanelRow(label, () => { minutes = SleepTimerState.ClampMinutes(minutes + change); show(); });
                    button.HorizontalAlignment = HorizontalAlignment.Stretch;
                    button.HorizontalContentAlignment = HorizontalAlignment.Center;
                    AutomationProperties.SetName(button, label);
                    pair.ColumnDefinitions.Add(new ColumnDefinition());
                    Grid.SetColumn(button, column);
                    pair.Children.Add(button);
                    rows.Add(button);
                }
                panel.Children.Add(pair);
            }
            var start = CreateTvPanelRow("开始定时", () => FinishTvPanel(true));
            start.HorizontalContentAlignment = HorizontalAlignment.Center;
            panel.Children.Add(start);
            rows.Add(start);
            show();
            _tvPanelGridNavigation = (direction, focused) =>
            {
                int index = rows.IndexOf(focused), last = rows.Count - 1;
                Button target;
                if (direction == PlayerDirection.Down) target = index < 0 ? rows[0] : rows[Math.Min(last, index + 2)];
                else if (direction == PlayerDirection.Up) target = index < 0 || index < 2 ? TvPanelCloseButton : rows[index - 2];
                else if (index < 0 || index == last) return true;
                else target = rows[direction == PlayerDirection.Left ? index / 2 * 2 : index / 2 * 2 + 1];
                FocusGamepadControl(target);
                return true;
            };
            try
            {
                if (!await ShowTvPanelAsync("定时关闭 · 自定义", panel, rows, rows[3])) return 0;
                values["sleepTimerCustomMinutes"] = minutes;
                return minutes;
            }
            finally { _tvPanelGridNavigation = null; }
        }

        // Driven by the page clock, which also runs in the background.
        private void UpdateSleepTimer()
        {
            if (_disposed || !_sleepTimer.Active) return;
            if (_sleepTimer.TakeExpired(_sleepClock.Elapsed))
            {
                PlaybackDiagnosticsLog.Record("sleep-timer expired watching=" + _watching + " live=" + _liveVisible + " background=" + _inBackground);
                try { PauseForSleepTimer(); }
                catch (Exception ex) when (!(ex is OutOfMemoryException))
                { PlaybackDiagnosticsLog.Record("sleep-timer-failed hresult=" + ex.HResult.ToString("X8")); }
                SetStatus("定时关闭时间到，已暂停播放");
            }
            UpdateSleepTimerUi();
        }

        private void PauseForSleepTimer()
        {
            _directCastPlayer?.Pause();
            if (LiveHub.IsPlayingRoom) LiveHub.SetPlayingFromCast(false);
            if (!_watching) return;
            CancelDisplayPlayRequest();
            _wantsPlayback = _resumeAfterOpen = false;
            _media.Pause();
            ResetPlaybackBuffering();
            if (!_inBackground) { UpdatePlaybackUi(); ShowControls(); }
        }

        private void UpdateSleepTimerUi()
        {
            if (_sleepRow == null) return;
            string title = "定时关闭：" + (_sleepTimer.Active ? "剩余 " + SleepTimerState.Format(_sleepTimer.Remaining(_sleepClock.Elapsed)) : "关");
            if (title == _sleepTitle && _sleepRow.Selected == _sleepTimer.Choice) return;
            _sleepTitle = title;
            if (_sleepRow.Selected == _sleepTimer.Choice && _sleepTimer.Active) _sleepRow.Title.Text = title;
            else ShowOptionRow(_sleepRow, title, _sleepTimer.Choice);
        }
    }
}
