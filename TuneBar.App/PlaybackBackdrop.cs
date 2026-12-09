using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using TuneBar.Core.Utilities;
using Drawing = System.Drawing;
using Image = System.Windows.Controls.Image;

namespace TuneBar.App;

internal sealed class PlaybackBackdrop : Canvas
{
    private readonly BlurEffect _blur = new() { RenderingBias = RenderingBias.Performance };
    private readonly RectangleGeometry _clip = new();
    private readonly Image _image;
    private Rect _capturedBounds = Rect.Empty;

    public PlaybackBackdrop()
    {
        IsHitTestVisible = false;
        Clip = _clip;
        _image = new Image { Stretch = Stretch.Fill, Effect = _blur };
        Children.Add(_image);
        Visibility = Visibility.Collapsed;
    }

    internal double BlurRadius => _blur.Radius;
    internal double CornerRadius => _clip.RadiusX;
    internal ImageSource? Source => _image.Source;

    internal void Update(FrameworkElement surface, Drawing.Rectangle displayBounds, double radius,
        double cornerRadius, FrameworkElement? underlay = null)
    {
        _blur.Radius = radius;
        _clip.RadiusX = _clip.RadiusY = cornerRadius;
        var bounds = NativeWindowInteraction.GetScreenBounds(surface);
        if (radius <= 0 || bounds.IsEmpty || displayBounds.IsEmpty)
        {
            Clear();
            return;
        }

        _clip.Rect = new Rect(0, 0, surface.ActualWidth, surface.ActualHeight);
        if (_capturedBounds != bounds)
        {
            Clear();
            Capture(bounds, displayBounds, VisualTreeHelper.GetDpi(surface).DpiScaleX, underlay);
        }
        Visibility = _image.Source is null ? Visibility.Collapsed : Visibility.Visible;
    }

    internal void Clear()
    {
        _image.Source = null;
        _capturedBounds = Rect.Empty;
        Visibility = Visibility.Collapsed;
    }

    private void Capture(Rect bounds, Drawing.Rectangle displayBounds, double scale, FrameworkElement? underlay)
    {
        var padding = (int)Math.Ceiling(AppSettings.MaxEmbeddedPanelBlurAmount * scale);
        var area = new Drawing.Rectangle((int)bounds.X, (int)bounds.Y, (int)Math.Round(bounds.Width), (int)Math.Round(bounds.Height));
        area.Inflate(padding, padding);
        var capture = Drawing.Rectangle.Intersect(area, displayBounds);
        if (capture.Width <= 0 || capture.Height <= 0) return;

        try
        {
            BitmapSource image = CaptureDesktop(capture);
            var underlayBounds = underlay is null ? Rect.Empty : NativeWindowInteraction.GetScreenBounds(underlay);
            if (underlay is not null && underlayBounds.IntersectsWith(new Rect(capture.X, capture.Y, capture.Width, capture.Height)))
            {
                image = IncludeUnderlay(image, capture, underlay, underlayBounds);
            }

            SetLeft(_image, (capture.Left - bounds.Left) / scale);
            SetTop(_image, (capture.Top - bounds.Top) / scale);
            _image.Width = capture.Width / scale;
            _image.Height = capture.Height / scale;
            _image.Source = image;
            _capturedBounds = bounds;
        }
        catch (ExternalException exception)
        {
            Log.Diagnostic("CONTROL_PANEL", $"Backdrop unavailable: 0x{exception.HResult:X}");
        }
    }

    private static WriteableBitmap CaptureDesktop(Drawing.Rectangle capture)
    {
        const Drawing.Imaging.PixelFormat format = Drawing.Imaging.PixelFormat.Format32bppRgb;
        using var bitmap = new Drawing.Bitmap(capture.Width, capture.Height, format);
        using (var graphics = Drawing.Graphics.FromImage(bitmap))
        {
            // SourceCopy excludes the layered popup and playback card windows.
            graphics.CopyFromScreen(capture.Location, Drawing.Point.Empty, capture.Size, Drawing.CopyPixelOperation.SourceCopy);
        }

        var image = new WriteableBitmap(capture.Width, capture.Height, 96, 96, PixelFormats.Bgr32, null);
        var pixels = bitmap.LockBits(new Drawing.Rectangle(Drawing.Point.Empty, capture.Size), Drawing.Imaging.ImageLockMode.ReadOnly, format);
        try
        {
            image.WritePixels(new Int32Rect(0, 0, capture.Width, capture.Height), pixels.Scan0,
                pixels.Stride * pixels.Height, pixels.Stride, 0, 0);
        }
        finally { bitmap.UnlockBits(pixels); }
        image.Freeze();
        return image;
    }

    private static RenderTargetBitmap IncludeUnderlay(BitmapSource desktop, Drawing.Rectangle capture,
        FrameworkElement underlay, Rect underlayBounds)
    {
        // The popup renders in its own window. Composite the playback card into its backdrop before blurring.
        var dpi = VisualTreeHelper.GetDpi(underlay);
        var card = new RenderTargetBitmap((int)Math.Ceiling(underlayBounds.Width), (int)Math.Ceiling(underlayBounds.Height),
            dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        card.Render(underlay);

        var composition = new DrawingVisual();
        using (var drawing = composition.RenderOpen())
        {
            drawing.DrawImage(desktop, new Rect(0, 0, capture.Width, capture.Height));
            drawing.DrawImage(card, new Rect(underlayBounds.Left - capture.Left, underlayBounds.Top - capture.Top,
                underlayBounds.Width, underlayBounds.Height));
        }

        var result = new RenderTargetBitmap(capture.Width, capture.Height, 96, 96, PixelFormats.Pbgra32);
        result.Render(composition);
        result.Freeze();
        return result;
    }
}
