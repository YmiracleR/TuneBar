namespace TaskbarLyrics.App;

internal readonly record struct EmbeddedTaskbarPosition(double Width, double Height, double Left, double Top)
{
    // The lyrics keep their built-in anchor: left aligned and vertically centered on a horizontal
    // taskbar, top aligned on a vertical one. Taskbar avoidance may still move the region to free space.
    internal static EmbeddedTaskbarPosition Calculate(AppSettings settings, TaskbarBounds taskbar, double pixelsPerDip)
    {
        var embedded = settings;
        if (settings.UseFloatingWindow)
        {
            embedded = settings.Clone();
            embedded.UseFloatingWindow = false;
        }
        var metrics = LyricsLayoutMetrics.Create(embedded, pixelsPerDip, taskbar);
        var width = metrics.IsVertical ? taskbar.Width
            : AppSettings.ClampEffectiveWindowWidth(settings.WindowWidth, taskbar.Width);
        var height = Math.Min(metrics.DesiredWindowHeight, taskbar.Height);
        var left = EmbeddedTaskbarLayoutCalculator.CalculateHorizontalLeft(taskbar.Width, width, settings.HorizontalAnchor, settings.XOffset);
        var top = EmbeddedTaskbarLayoutCalculator.CalculateVerticalTop(taskbar.Height, height, settings.YOffset, alignTop: metrics.IsVertical);
        return new(width, height,
            EmbeddedTaskbarLayoutCalculator.ClampHorizontalLeft(left, taskbar.Width, width),
            EmbeddedTaskbarLayoutCalculator.ClampVerticalTop(top, taskbar.Height, height));
    }
}
