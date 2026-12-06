namespace TaskbarLyrics.App;

internal readonly record struct AppSettingsChangeSet(
    bool IsInitialApplication,
    bool PlayerRecognitionChanged,
    bool LyricSyncServiceChanged,
    bool WordScanningChanged,
    bool TranslationDisplayChanged,
    bool SearchStatusDisplayChanged,
    bool AutoHideWhenNoPlaybackChanged,
    bool VisualStyleChanged,
    bool LyricsLayoutChanged,
    bool WindowLayoutChanged)
{
    public bool RequiresLyricsWindowApply =>
        IsInitialApplication ||
        PlayerRecognitionChanged ||
        LyricSyncServiceChanged ||
        WordScanningChanged ||
        TranslationDisplayChanged ||
        SearchStatusDisplayChanged ||
        AutoHideWhenNoPlaybackChanged ||
        VisualStyleChanged ||
        LyricsLayoutChanged ||
        WindowLayoutChanged;

    public static AppSettingsChangeSet Create(
        AppSettings current,
        AppSettings next,
        bool isInitialApplication = false)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(next);

        var playerRecognitionChanged = isInitialApplication ||
            current.EnableNetease != next.EnableNetease ||
            current.EnableQQMusic != next.EnableQQMusic ||
            current.EnableKugou != next.EnableKugou ||
            current.EnableSpotify != next.EnableSpotify ||
            current.EnableAppleMusic != next.EnableAppleMusic ||
            current.EnableSodaMusic != next.EnableSodaMusic ||
            current.EnableFoobar2000 != next.EnableFoobar2000 ||
            current.EnableBrowser != next.EnableBrowser ||
            !current.CustomPlayerSources.SequenceEqual(next.CustomPlayerSources) ||
            !AreSameStrings(current.SourceRecognitionOrder, next.SourceRecognitionOrder);

        var lyricSyncServiceChanged = isInitialApplication ||
            !AreSamePlayerSourceSettings(current.PlayerSources, next.PlayerSources);

        var wordScanningChanged = isInitialApplication ||
            current.EnableWordScanning != next.EnableWordScanning;

        var translationDisplayChanged = isInitialApplication ||
            current.ShowLyricTranslation != next.ShowLyricTranslation;

        var searchStatusDisplayChanged = isInitialApplication ||
            current.ShowLyricSearchStatus != next.ShowLyricSearchStatus ||
            !Equals(current.LyricsFallback, next.LyricsFallback);

        var autoHideWhenNoPlaybackChanged = isInitialApplication ||
            current.AutoHideWhenNoPlayback != next.AutoHideWhenNoPlayback;

        var visualStyleChanged = isInitialApplication ||
            current.SingleLineLyrics != next.SingleLineLyrics ||
            current.FontSize != next.FontSize ||
            current.ShowCover != next.ShowCover ||
            current.GetEnableControlPanel() != next.GetEnableControlPanel() ||
            current.ControlPanelTriggerMethod != next.ControlPanelTriggerMethod ||
            current.ControlPanelTriggerCover != next.ControlPanelTriggerCover ||
            current.ControlPanelTriggerLyrics != next.ControlPanelTriggerLyrics ||
            current.EmbeddedPanelBrightness != next.EmbeddedPanelBrightness ||
            current.EmbeddedPanelTintOpacity != next.EmbeddedPanelTintOpacity ||
            current.EmbeddedPanelBlurAmount != next.EmbeddedPanelBlurAmount ||
            current.CoverPosition != next.CoverPosition ||
            current.CoverSize != next.CoverSize ||
            current.CoverGap != next.CoverGap ||
            current.CoverCornerRadius != next.CoverCornerRadius ||
            current.GetLyricsLayoutScalePercent() != next.GetLyricsLayoutScalePercent() ||
            !string.Equals(current.FontFamily, next.FontFamily, StringComparison.Ordinal) ||
            !string.Equals(current.FontWeight, next.FontWeight, StringComparison.Ordinal) ||
            current.ForegroundColorMode != next.ForegroundColorMode ||
            !string.Equals(current.ForegroundColor, next.ForegroundColor, StringComparison.Ordinal) ||
            current.ShowBackground != next.ShowBackground ||
            current.BackgroundOpacity != next.BackgroundOpacity ||
            current.ShowBorder != next.ShowBorder ||
            current.ShowTextShadow != next.ShowTextShadow ||
            current.LyricsTextAlignment != next.LyricsTextAlignment;

        var lyricsLayoutChanged = isInitialApplication ||
            current.SingleLineLyrics != next.SingleLineLyrics ||
            current.FontSize != next.FontSize ||
            current.ShowCover != next.ShowCover ||
            current.CoverPosition != next.CoverPosition ||
            current.CoverSize != next.CoverSize ||
            current.CoverGap != next.CoverGap ||
            current.CoverCornerRadius != next.CoverCornerRadius ||
            current.GetLyricsLayoutScalePercent() != next.GetLyricsLayoutScalePercent();

        var windowLayoutChanged = isInitialApplication ||
            current.GetWindowWidth() != next.GetWindowWidth() ||
            current.HorizontalAnchor != next.HorizontalAnchor ||
            current.TaskbarAvoidanceEnabled != next.TaskbarAvoidanceEnabled ||
            current.XOffset != next.XOffset ||
            current.YOffset != next.YOffset ||
            current.TaskbarXAnchorPercent != next.TaskbarXAnchorPercent ||
            current.TaskbarYAnchorPercent != next.TaskbarYAnchorPercent ||
            current.LyricsDisplayMode != next.LyricsDisplayMode ||
            !AreSameStrings(current.SelectedDisplayIds, next.SelectedDisplayIds);

        return new AppSettingsChangeSet(
            isInitialApplication,
            playerRecognitionChanged,
            lyricSyncServiceChanged,
            wordScanningChanged,
            translationDisplayChanged,
            searchStatusDisplayChanged,
            autoHideWhenNoPlaybackChanged,
            visualStyleChanged,
            lyricsLayoutChanged,
            windowLayoutChanged);
    }

    private static bool AreSameStrings(List<string>? current, List<string>? next)
    {
        if (ReferenceEquals(current, next))
        {
            return true;
        }

        if (current is null || next is null || current.Count != next.Count)
        {
            return false;
        }

        for (var index = 0; index < current.Count; index++)
        {
            if (!string.Equals(current[index], next[index], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static bool AreSamePlayerSourceSettings(
        Dictionary<string, PlayerSourceSettings>? current,
        Dictionary<string, PlayerSourceSettings>? next)
    {
        if (ReferenceEquals(current, next))
        {
            return true;
        }

        if (current is null || next is null || current.Count != next.Count)
        {
            return false;
        }

        foreach (var (source, currentSettings) in current)
        {
            if (!next.TryGetValue(source, out var nextSettings) ||
                currentSettings?.LyricOffsetMilliseconds != nextSettings?.LyricOffsetMilliseconds ||
                !PlayerSourceSettings.NormalizeLyricProviders(currentSettings?.LyricProviders, source)
                    .SequenceEqual(PlayerSourceSettings.NormalizeLyricProviders(nextSettings?.LyricProviders, source)))
            {
                return false;
            }
        }

        return true;
    }
}
