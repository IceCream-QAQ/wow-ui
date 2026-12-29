using System.Diagnostics;
using WowUI.Platform.Abstractions;
using WowUI.Platform.Desktop;

namespace WowUI.Demo.Gallery;

/// <summary>Shows an opaque native placeholder while the real Gallery backend and first scene initialize.</summary>
internal sealed class GalleryStartupSplash : IDisposable
{
    private Win32NativeWindow? _window;
    private readonly long _readyTimestamp;
    private bool _disposed;

    public GalleryStartupSplash(int width, int height)
    {
        if (!OperatingSystem.IsWindows()) return;

        try
        {
            // Create and show on the main thread so ShowWindow/UpdateWindow paints the opaque class brush
            // before the host begins synchronous backend and Gallery initialization.
            _window = new Win32NativeWindow(
                "WowUI Gallery — Loading renderer...",
                width,
                height,
                enableDirectComposition: false,
                new WindowCreateOptions
                {
                    ChromeMode = WindowChromeMode.Borderless,
                    CenterOnScreen = false,
                    ActivateOnShow = false,
                    EnableDropTarget = false
                });
            _readyTimestamp = Stopwatch.GetTimestamp();
        }
        catch
        {
            _window = null;
        }
    }

    public bool IsReady => _window is not null;

    public double ReadyMsFrom(long startTimestamp)
        => _readyTimestamp == 0 ? double.NaN : Stopwatch.GetElapsedTime(startTimestamp, _readyTimestamp).TotalMilliseconds;

    public void Close()
    {
        if (_disposed) return;
        _window?.Dispose();
        _window = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        Close();
        _disposed = true;
    }
}
