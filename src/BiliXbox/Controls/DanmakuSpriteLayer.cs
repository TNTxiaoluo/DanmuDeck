using System;
using System.Collections.Generic;
using System.Numerics;
using BiliXbox.Models;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Composition;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.Graphics.Display;
using Windows.UI;
using Windows.UI.Composition;
using Windows.UI.Core;
using Windows.UI.Text;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Hosting;

namespace BiliXbox.Controls
{
    // Each message is laid out and drawn once (text, edge and colour) into
    // its own composition surface. A sprite shows the surface and a linear
    // key-frame animation on Offset.X moves it: the compositor thread draws
    // every frame, so the UI thread neither moves nor re-renders text.
    // The overlay's handout visual keeps the XAML clip and the person mask
    // on its host, so both still apply to these sprites.
    internal sealed class CompositionDanmakuSprites : IDanmakuSprites
    {
        private const int MaximumPooled = 96;

        private sealed class Sprite
        {
            internal SpriteVisual Visual;
            internal CompositionDrawingSurface Surface;
            internal CompositionSurfaceBrush Brush;
            internal float Pad, Y;
            internal bool Fixed, Shown;
        }

        private readonly FrameworkElement _host;
        private readonly Action _lost;
        private readonly CoreDispatcher _dispatcher;
        private readonly Compositor _compositor;
        private readonly ContainerVisual _root, _scrolling, _fixed;
        private readonly CompositionEasingFunction _linear;
        private readonly Stack<SpriteVisual> _pool = new Stack<SpriteVisual>();
        private readonly HashSet<Sprite> _live = new HashSet<Sprite>();
        private CanvasDevice _device;
        private CompositionGraphicsDevice _graphics;
        private bool _disposed;

        private CompositionDanmakuSprites(FrameworkElement host, Action lost)
        {
            _host = host; _lost = lost;
            _dispatcher = host.Dispatcher;
            _compositor = ElementCompositionPreview.GetElementVisual(host).Compositor;
            _root = _compositor.CreateContainerVisual();
            _scrolling = _compositor.CreateContainerVisual();
            _fixed = _compositor.CreateContainerVisual();
            _root.Children.InsertAtTop(_scrolling);
            _root.Children.InsertAtTop(_fixed);
            _root.Clip = _compositor.CreateInsetClip();
            _linear = _compositor.CreateLinearEasingFunction();
            CreateDevice();
            ElementCompositionPreview.SetElementChildVisual(host, _root);
        }

        internal static IDanmakuSprites Create(Canvas host, Action lost) => new CompositionDanmakuSprites(host, lost);

        private void CreateDevice()
        {
            _device = CanvasDevice.GetSharedDevice();
            _device.DeviceLost += Device_DeviceLost;
            if (_graphics == null)
            {
                _graphics = CanvasComposition.CreateCompositionGraphicsDevice(_compositor, _device);
                _graphics.RenderingDeviceReplaced += (s, e) => NotifyLost();
            }
            else CanvasComposition.SetCanvasDevice(_graphics, _device);
        }

        private void Device_DeviceLost(CanvasDevice sender, object args)
        {
            sender.DeviceLost -= Device_DeviceLost;
            _ = _dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                if (_disposed) return;
                try { CreateDevice(); } catch (Exception) { return; }
                NotifyLost();
            });
        }

        private void NotifyLost()
        {
            _ = _dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => { if (!_disposed) _lost?.Invoke(); });
        }

        public double Opacity { set { _root.Opacity = (float)Math.Max(0, Math.Min(1, value)); } }

        public void Resize(double width, double height)
        {
            _root.Size = new Vector2((float)Math.Max(0, width), (float)Math.Max(0, height));
        }

        // Physical pixels per overlay unit: the page sits in a Viewbox, and
        // the surface is drawn at the size it finally occupies on screen.
        private float RasterScale()
        {
            double scale = 1;
            try
            {
                var bounds = _host.TransformToVisual(null).TransformBounds(new Rect(0, 0, 100, 100));
                if (bounds.Width > 0) scale = bounds.Width / 100;
                scale *= DisplayInformation.GetForCurrentView().RawPixelsPerViewPixel;
            }
            catch (Exception) { }
            if (double.IsNaN(scale) || scale <= 0) scale = 1;
            return (float)Math.Max(0.5, Math.Min(4, scale));
        }

        public object Create(string text, double fontSize, int rgb, double maxWidth, double lineHeight,
            DanmakuStrokeStyle stroke, out double width)
        {
            width = 0;
            if (_disposed || string.IsNullOrEmpty(text)) return null;
            float scale = RasterScale();
            float pad = stroke == DanmakuStrokeStyle.Heavy ? 10 : stroke == DanmakuStrokeStyle.None ? 1 : 5;
            using (var format = new CanvasTextFormat
            {
                FontSize = (float)(fontSize * scale),
                FontWeight = FontWeights.SemiBold,
                WordWrapping = CanvasWordWrapping.NoWrap,
                TrimmingGranularity = CanvasTextTrimmingGranularity.Character,
                TrimmingSign = CanvasTrimmingSign.Ellipsis,
                Options = CanvasDrawTextOptions.EnableColorFont,
                // Han characters fall back to Chinese, not Japanese, glyphs
                // whatever the system display language.
                LocaleName = "zh-CN"
            })
            using (var layout = new CanvasTextLayout(_device, text, format, (float)(maxWidth * scale), (float)(lineHeight * scale)))
            {
                var bounds = layout.LayoutBounds;
                double textWidth = Math.Min(maxWidth * scale, Math.Max(1, bounds.Width));
                double textHeight = Math.Max(1, bounds.Height);
                width = textWidth / scale;
                float padPixels = pad * scale;
                var pixels = new Size(Math.Ceiling(textWidth + padPixels * 2), Math.Ceiling(textHeight + padPixels * 2));
                var surface = _graphics.CreateDrawingSurface(pixels, DirectXPixelFormat.B8G8R8A8UIntNormalized, DirectXAlphaMode.Premultiplied);
                try
                {
                    var color = Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
                    using (var session = CanvasComposition.CreateDrawingSession(surface))
                    {
                        session.Clear(Colors.Transparent);
                        if (stroke != DanmakuStrokeStyle.None)
                        {
                            using (var shape = new CanvasCommandList(session))
                            {
                                using (var draw = shape.CreateDrawingSession())
                                    draw.DrawTextLayout(layout, padPixels, padPixels, Colors.Black);
                                // The same edges as the former drop shadows:
                                // a tight halo (描边), a wide one (重墨), or
                                // a 45° offset (投影). Drawn once, not per frame.
                                if (stroke == DanmakuStrokeStyle.Shadow)
                                {
                                    using (var shadow = new ShadowEffect { Source = shape, BlurAmount = 0.75f * scale, ShadowColor = Color.FromArgb(230, 0, 0, 0) })
                                        session.DrawImage(shadow, 2 * scale, 2 * scale);
                                }
                                else
                                {
                                    float blur = (stroke == DanmakuStrokeStyle.Heavy ? 3f : 1.1f) * scale;
                                    using (var shadow = new ShadowEffect { Source = shape, BlurAmount = blur, ShadowColor = Colors.Black })
                                    {
                                        session.DrawImage(shadow);
                                        session.DrawImage(shadow);
                                    }
                                }
                            }
                        }
                        session.DrawTextLayout(layout, padPixels, padPixels, color);
                    }
                    var sprite = new Sprite { Surface = surface, Pad = pad };
                    sprite.Brush = _compositor.CreateSurfaceBrush(surface);
                    sprite.Brush.Stretch = CompositionStretch.Fill;
                    sprite.Visual = _pool.Count > 0 ? _pool.Pop() : _compositor.CreateSpriteVisual();
                    sprite.Visual.Brush = sprite.Brush;
                    sprite.Visual.Size = new Vector2((float)(pixels.Width / scale), (float)(pixels.Height / scale));
                    surface = null;
                    _live.Add(sprite);
                    return sprite;
                }
                finally { surface?.Dispose(); }
            }
        }

        public void Place(object handle, double x, double y, bool fixedLayer)
        {
            var sprite = handle as Sprite;
            if (sprite == null) return;
            sprite.Y = (float)y - sprite.Pad;
            sprite.Fixed = fixedLayer;
            sprite.Visual.Offset = new Vector3((float)x - sprite.Pad, sprite.Y, 0);
            if (!sprite.Shown)
            {
                (fixedLayer ? _fixed : _scrolling).Children.InsertAtTop(sprite.Visual);
                sprite.Shown = true;
            }
        }

        public void Move(object handle, double fromX, double toX, double seconds)
        {
            var sprite = handle as Sprite;
            if (sprite == null || seconds <= 0) return;
            var animation = _compositor.CreateScalarKeyFrameAnimation();
            animation.InsertKeyFrame(0, (float)fromX - sprite.Pad, _linear);
            animation.InsertKeyFrame(1, (float)toX - sprite.Pad, _linear);
            animation.Duration = TimeSpan.FromSeconds(Math.Max(0.001, Math.Min(3600, seconds)));
            sprite.Visual.Offset = new Vector3((float)fromX - sprite.Pad, sprite.Y, 0);
            sprite.Visual.StartAnimation("Offset.X", animation);
        }

        public void Stop(object handle, double x)
        {
            var sprite = handle as Sprite;
            if (sprite == null) return;
            sprite.Visual.StopAnimation("Offset.X");
            sprite.Visual.Offset = new Vector3((float)x - sprite.Pad, sprite.Y, 0);
        }

        public void Remove(object handle)
        {
            var sprite = handle as Sprite;
            if (sprite == null || !_live.Remove(sprite)) return;
            Release(sprite);
        }

        private void Release(Sprite sprite)
        {
            var visual = sprite.Visual;
            visual.StopAnimation("Offset.X");
            if (sprite.Shown) (sprite.Fixed ? _fixed : _scrolling).Children.Remove(visual);
            visual.Brush = null;
            sprite.Brush.Dispose();
            sprite.Surface.Dispose();
            if (_pool.Count < MaximumPooled && !_disposed) _pool.Push(visual);
            else visual.Dispose();
        }

        public void Clear()
        {
            foreach (var sprite in _live) Release(sprite);
            _live.Clear();
        }

        public void Dispose()
        {
            if (_disposed) return;
            Clear();
            _disposed = true;
            try { ElementCompositionPreview.SetElementChildVisual(_host, null); } catch (Exception) { }
            if (_device != null) _device.DeviceLost -= Device_DeviceLost;
            while (_pool.Count > 0) _pool.Pop().Dispose();
            _scrolling.Dispose(); _fixed.Dispose(); _root.Dispose();
            _graphics?.Dispose();
        }
    }
}
