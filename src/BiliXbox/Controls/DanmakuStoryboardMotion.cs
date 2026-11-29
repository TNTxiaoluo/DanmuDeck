using System;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;

namespace BiliXbox.Controls
{
    // Render-transform animations are independent animations: the compositor
    // moves the message every frame even while the UI thread is busy
    // measuring new messages, decoding comments or handling input.
    internal sealed class DanmakuStoryboardMotion : IDanmakuMotion
    {
        private sealed class Handle
        {
            internal Storyboard Storyboard;
            internal DoubleAnimation Primary, Secondary;
            internal TranslateTransform PrimaryTarget, SecondaryTarget;
        }

        public object Start(object reuse, TranslateTransform primary, TranslateTransform secondary,
            double fromX, double toX, double seconds, double rate)
        {
            var handle = reuse as Handle;
            if (handle == null || handle.PrimaryTarget != primary || handle.SecondaryTarget != secondary)
            {
                handle = new Handle { Storyboard = new Storyboard(), PrimaryTarget = primary, SecondaryTarget = secondary };
                handle.Primary = Animation(primary);
                handle.Storyboard.Children.Add(handle.Primary);
                if (secondary != null)
                {
                    handle.Secondary = Animation(secondary);
                    handle.Storyboard.Children.Add(handle.Secondary);
                }
            }
            else handle.Storyboard.Stop();
            var duration = new Duration(TimeSpan.FromSeconds(Math.Max(0.001, seconds)));
            foreach (var animation in new[] { handle.Primary, handle.Secondary })
            {
                if (animation == null) continue;
                animation.From = fromX; animation.To = toX; animation.Duration = duration;
            }
            handle.Storyboard.SpeedRatio = rate > 0 ? rate : 1;
            handle.Storyboard.Begin();
            return handle;
        }

        public void Stop(object handle) => (handle as Handle)?.Storyboard.Stop();

        private static DoubleAnimation Animation(TranslateTransform target)
        {
            var animation = new DoubleAnimation { FillBehavior = FillBehavior.HoldEnd };
            Storyboard.SetTarget(animation, target);
            Storyboard.SetTargetProperty(animation, "X");
            return animation;
        }
    }
}
