using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using TuneBar.Core.Utilities;

namespace TuneBar.App;

internal sealed class TaskbarLyricsSurface : IDisposable
{
    private readonly Window _window;
    private readonly FrameworkElement _visual;
    private readonly Decorator _root;
    private readonly HwndSource _source;

    private TaskbarLyricsSurface(Window window, FrameworkElement visual, Decorator root, HwndSource source)
    {
        _window = window;
        _visual = visual;
        _root = root;
        _source = source;
    }

    internal IntPtr Handle => _source.IsDisposed ? IntPtr.Zero : _source.Handle;

    internal static TaskbarLyricsSurface? TryCreate(Window window, IntPtr taskbar)
    {
        if (window.Content is not FrameworkElement visual) return null;

        var parameters = new HwndSourceParameters("TuneBar taskbar lyrics", 1, 1)
        {
            ParentWindow = taskbar,
            WindowStyle = 0x40000000, // WS_CHILD
            ExtendedWindowStyle = 0x08000000, // WS_EX_NOACTIVATE
            UsesPerPixelTransparency = true,
            AcquireHwndFocusInMenuMode = false,
            HwndSourceHook = HandleMessage
        };

        HwndSource? source = null;
        var root = new Decorator();
        try
        {
            // Create the layered HWND as a child. Reparenting an existing WPF window
            // loses its DWM surface on some Windows 11 builds.
            source = new HwndSource(parameters);
            window.Content = null;
            // Keep the HwndSource layout root visible during the lyrics entrance animation.
            root.Child = visual;
            source.RootVisual = root;
            return new TaskbarLyricsSurface(window, visual, root, source);
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            source?.Dispose();
            root.Child = null;
            if (window.Content is null) window.Content = visual;
            Log.Diagnostic("EMBED", $"TaskbarChildUnavailable Error={exception.GetType().Name} (0x{exception.HResult:X8})");
            return null;
        }
    }

    private static IntPtr HandleMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != 0x0021 /* WM_MOUSEACTIVATE */) return IntPtr.Zero;
        handled = true;
        return new IntPtr(3); // MA_NOACTIVATE: deliver the click without focusing the taskbar.
    }

    public void Dispose()
    {
        if (!_source.IsDisposed)
        {
            _source.RootVisual = null;
            _source.Dispose();
        }
        _root.Child = null;
        if (_window.Content is null) _window.Content = _visual;
    }
}
