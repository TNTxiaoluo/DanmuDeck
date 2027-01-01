using BiliXbox.Models;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;

namespace BiliXbox.Controls
{
    // A screen with a person in it, turned like the picture will be: all four
    // directions stay distinguishable, unlike a plain frame.
    internal sealed class VideoRotationIcon : ContentControl
    {
        public VideoRotationIcon(int turns)
        {
            IsTabStop = false;
            IsHitTestVisible = false;
            // Square, so every direction takes the same room in its button.
            var root = new Grid { Width = 40, Height = 40 };
            var screen = new Grid
            {
                Width = 40, Height = 26, VerticalAlignment = VerticalAlignment.Center,
                RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5),
                RenderTransform = new RotateTransform { Angle = 90 * VideoRotation.Normalize(turns) }
            };
            // The glyph follows the button's text colour; the grey frame reads
            // on both the dark button and its light focus fill.
            var frame = new Border { BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(5),
                BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 142, 142, 147)) };
            var person = new FontIcon { FontFamily = new FontFamily("Segoe MDL2 Assets"), Glyph = "\uE77B", FontSize = 16 };
            screen.Children.Add(frame);
            screen.Children.Add(person);
            root.Children.Add(screen);
            Content = root;
        }
    }
}
