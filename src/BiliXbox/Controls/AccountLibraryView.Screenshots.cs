using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;

namespace BiliXbox.Controls
{
    // 已保存的截图: the screenshots kept on this device. Works without an
    // account; the grid and its full-screen viewer live in ScreenshotGalleryView.
    public sealed partial class AccountLibraryView
    {
        private ScreenshotGalleryView _screenshotView;
        private Button _screenshots;

        private void InitializeScreenshotPane()
        {
            _screenshots = SectionButton("\uE722", "已保存的截图", "View 键截下的图片", OpenScreenshots, "AccountScreenshots");
            Add(_overview, _screenshots, 0, 5);
            _screenshotView = new ScreenshotGalleryView { Visibility = Visibility.Collapsed, Margin = new Thickness(20, 8, 20, 0) };
            Add(_root, _screenshotView, 1, 0);
        }

        private void OpenScreenshots() => Push(new ViewState { Pane = LibraryPane.Screenshots, Title = "已保存的截图" });

        private void RenderScreenshots()
        {
            if (_screenshotView == null) return;
            bool shown = _state.Pane == LibraryPane.Screenshots;
            bool wasVisible = _screenshotView.Visibility == Visibility.Visible;
            _screenshotView.Visibility = shown ? Visibility.Visible : Visibility.Collapsed;
            if (shown && !wasVisible) _screenshotView.Show();
            else if (!shown && wasVisible) _screenshotView.Hide();
        }

        private void FocusScreenshots()
        {
            if (_screenshotView.HasRows || _screenshotView.ViewerOpen) _screenshotView.FocusCurrent();
            else Focus(_back);
        }

        private bool WithinScreenshots(DependencyObject node)
        {
            while (node != null)
            {
                if (ReferenceEquals(node, _screenshotView)) return true;
                node = VisualTreeHelper.GetParent(node);
            }
            return false;
        }

        // true when the gallery handled the direction.
        private bool NavigateScreenshots(PlayerDirection direction)
        {
            var current = FocusManager.GetFocusedElement() as DependencyObject;
            if (_screenshotView.ViewerOpen || WithinScreenshots(current))
            {
                if (!_screenshotView.Navigate(direction)) Focus(_back);
                return true;
            }
            if (direction == PlayerDirection.Down && _screenshotView.HasRows) { _screenshotView.FocusCurrent(); return true; }
            return false;
        }

        // Y (or Delete on a keyboard): delete this picture in the viewer,
        // otherwise arm / confirm 全部删除.
        public bool DeleteScreenshots()
            => _state.Pane == LibraryPane.Screenshots && _screenshotView.DeleteShortcut();
    }
}
