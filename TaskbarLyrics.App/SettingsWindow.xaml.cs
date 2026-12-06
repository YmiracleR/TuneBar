using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using TaskbarLyrics.Core.Utilities;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace TaskbarLyrics.App;

public partial class SettingsWindow : Wpf.Ui.Controls.FluentWindow
{
    private readonly AppSettings _settings;
    private readonly Action _clearLyricCache;
    private bool _isWebReady;
    private bool _isNavigationReady;
    private bool _isClosed;
    private Stopwatch? _closeStopwatch;
    private string? _pendingPage;
    private string _currentPage = "sources";
    private bool _hasPendingPreviewChanges;
    private string? _taskbarEmbeddingStatus;
    private CancellationTokenSource? _playerSessionDiscoveryCancellation;
    private Dictionary<string, AvailablePlayerSession> _discoveredPlayerSessions =
        new(StringComparer.OrdinalIgnoreCase);

    internal SettingsWindow(AppSettings settings, Action clearLyricCache)
    {
        InitializeComponent();
        AppIconProvider.ApplyWindowIcon(this);
        _settings = settings;
        _clearLyricCache = clearLyricCache;
        ApplyWindowTheme();

        SourceInitialized += SettingsWindow_SourceInitialized;
        Loaded += SettingsWindow_Loaded;
        Activated += SettingsWindow_Activated;
        StateChanged += SettingsWindow_StateChanged;
        Closing += SettingsWindow_Closing;
        Closed += SettingsWindow_Closed;
        NativeWindowTheme.ThemeChanged += OnWindowThemeChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
    }

    private void SettingsWindow_SourceInitialized(object? sender, EventArgs e)
    {
        ApplyInitialWindowBounds();
        ApplyWindowTheme();
    }

    private void ApplyInitialWindowBounds()
    {
        var workArea = SystemParameters.WorkArea;
        MinWidth = Math.Min(MinWidth, workArea.Width);
        MinHeight = Math.Min(MinHeight, workArea.Height);
        Width = Math.Clamp(Width, MinWidth, workArea.Width);
        Height = Math.Clamp(Height, MinHeight, workArea.Height);
    }

    private void SettingsWindow_Loaded(object? sender, RoutedEventArgs e)
    {
        TaskObserver.Observe(InitializeSettingsWebViewAsync(), "settings web view initialization");
    }

    private void SettingsWindow_Activated(object? sender, EventArgs e)
    {
        ApplyWindowTheme();
    }

    private void SettingsWindow_StateChanged(object? sender, EventArgs e)
    {
        TaskObserver.Observe(PushWindowStateToWebAsync(), "settings window state update");
    }

    private void SettingsWindow_Closing(object? sender, CancelEventArgs e)
    {
        _closeStopwatch = Stopwatch.StartNew();
        LogCloseStage("Closing");
    }

    private void SettingsWindow_Closed(object? sender, EventArgs e)
    {
        _isClosed = true;
        _isWebReady = false;
        LogCloseStage("Closed.Begin");
        var playerDiscoveryCancellation = Interlocked.Exchange(ref _playerSessionDiscoveryCancellation, null);
        playerDiscoveryCancellation?.Cancel();
        playerDiscoveryCancellation?.Dispose();
        if (_hasPendingPreviewChanges)
        {
            SaveSettings();
            _hasPendingPreviewChanges = false;
        }

        NativeWindowTheme.ThemeChanged -= OnWindowThemeChanged;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;

        if (SettingsWebView.CoreWebView2 is not null)
        {
            SettingsWebView.CoreWebView2.WebMessageReceived -= SettingsWebView_WebMessageReceived;
            SettingsWebView.CoreWebView2.Navigate("about:blank");
        }

        SettingsWebView.Dispose();
        LogCloseStage("Closed.End");
    }

    private void LogCloseStage(string stage)
    {
        _closeStopwatch ??= Stopwatch.StartNew();
        Log.Debug($"[SHUTDOWN] Scope='SettingsWindow' Stage='{stage}' ElapsedMs={_closeStopwatch.ElapsedMilliseconds} ThreadId={Environment.CurrentManagedThreadId}");
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return;
        }

        Dispatcher.BeginInvoke(
            () => TaskObserver.Observe(PushSettingsToWebAsync(), "settings display list update"),
            DispatcherPriority.Background);
    }

    private async Task InitializeSettingsWebViewAsync()
    {
        if (_isWebReady || _isClosed)
        {
            return;
        }

        var userDataFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "BarTune",
            "WebView2",
            "Settings");
        var environment = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
        if (_isClosed)
        {
            return;
        }

        try
        {
            await SettingsWebView.EnsureCoreWebView2Async(environment);
        }
        catch (Exception) when (_isClosed)
        {
            return;
        }

        if (_isClosed)
        {
            return;
        }

        ApplyWindowTheme();

        var core = SettingsWebView.CoreWebView2;
        core.Settings.IsStatusBarEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.IsZoomControlEnabled = false;
        core.Settings.IsBuiltInErrorPageEnabled = false;
        core.WebMessageReceived += SettingsWebView_WebMessageReceived;

        await core.AddScriptToExecuteOnDocumentCreatedAsync(CreateInitialPageScript(_pendingPage));
        await core.AddScriptToExecuteOnDocumentCreatedAsync(Text.CreateWebBootstrap());
        if (_isClosed) return;

        var htmlPath = Path.Combine(AppContext.BaseDirectory, "Web", "Settings", "settings.html");
        SettingsWebView.Source = new Uri(htmlPath);
        _isWebReady = true;
    }

    internal void ReloadForUiLanguage()
    {
        TaskObserver.Observe(ReloadForUiLanguageAsync(), "settings web view language reload");
    }

    private async Task ReloadForUiLanguageAsync()
    {
        if (_isClosed || SettingsWebView.CoreWebView2 is null)
        {
            return;
        }

        Title = Text.T("UI_TaskbarLyricsSettings_27");
        _pendingPage = _currentPage;
        await SettingsWebView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(CreateInitialPageScript(_currentPage));
        await SettingsWebView.CoreWebView2.AddScriptToExecuteOnDocumentCreatedAsync(Text.CreateWebBootstrap());
        if (!_isClosed)
        {
            SettingsWebView.CoreWebView2.Reload();
        }
    }

    private void SettingsWebView_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        TaskObserver.Observe(HandleSettingsWebMessageAsync(e), "settings web message");
    }

    private async Task HandleSettingsWebMessageAsync(CoreWebView2WebMessageReceivedEventArgs e)
    {
        var messageJson = e.TryGetWebMessageAsString();
        if (string.IsNullOrWhiteSpace(messageJson))
        {
            messageJson = e.WebMessageAsJson;
        }

        var message = SettingsWebMessageRouter.Parse(messageJson);
        if (message?.Type is null)
        {
            return;
        }

        switch (message.Type)
        {
            case "ready":
                _isNavigationReady = true;
                await PushSettingsToWebAsync();
                await PushWindowStateToWebAsync();
                await PushPendingNavigationAsync();
                break;
            case "update":
                ApplyWebSettingUpdate(message.Key, message.Value);
                _hasPendingPreviewChanges = !await SaveSettingsAndNotifyWebAsync();
                if (RequiresSettingsStateRefresh(message.Key))
                {
                    await PushSettingsToWebAsync();
                }
                else if (IsLyricsLayoutSetting(message.Key))
                {
                    await PushLyricsLayoutPreviewAsync();
                }
                break;
            case "previewUpdate":
                if (!IsPreviewableSetting(message.Key))
                {
                    break;
                }

                ApplyWebSettingUpdate(message.Key, message.Value);
                _hasPendingPreviewChanges = true;
                if (System.Windows.Application.Current is App previewApp)
                {
                    previewApp.PreviewSettings(_settings);
                }

                if (IsLyricsLayoutSetting(message.Key))
                {
                    await PushLyricsLayoutPreviewAsync(includeInputBounds: false);
                }
                break;
            case "reorderSources":
                ApplySourceOrder(message.Value);
                await SaveSettingsAndNotifyWebAsync();
                break;
            case "discoverPlayerSessions":
                await DiscoverPlayerSessionsAsync();
                break;
            case "addPlayerSource":
                if (SettingsWebMessageRouter.TryParseCustomPlayerSourceAddRequest(message.Value, out var addRequest) &&
                    _discoveredPlayerSessions.TryGetValue(addRequest.SourceAppUserModelId, out var discovered) &&
                    !discovered.IsBuiltIn &&
                    _settings.AddCustomPlayerSource(addRequest.SourceAppUserModelId, addRequest.DisplayName,
                        addRequest.IconDataUrl, addRequest.PresetIconId, addRequest.PresetIconColor,
                        addRequest.Enabled, addRequest.LyricProviders))
                {
                    await SaveSettingsAndNotifyWebAsync();
                    await PushSettingsToWebAsync();
                }
                else if (_isWebReady && SettingsWebView.CoreWebView2 is not null)
                {
                    await SettingsWebView.ExecuteScriptAsync(WebViewMessageScriptFactory.Dispatch(
                        "settingsApp", "playerSourceActionResult", new { message = Text.T("UI_CannotAddThePlayerRefreshMediaSessionsAndRetry") }));
                }
                break;
            case "removePlayerSource":
                if (message.Value is { ValueKind: JsonValueKind.String } removePayload &&
                    _settings.RemoveCustomPlayerSource(removePayload.GetString()))
                {
                    await SaveSettingsAndNotifyWebAsync();
                    await PushSettingsToWebAsync();
                }
                break;
            case "updatePlayerSource":
                if (SettingsWebMessageRouter.TryParseCustomPlayerSourceAddRequest(message.Value, out var updateRequest) &&
                    _settings.UpdateCustomPlayerSource(updateRequest.SourceAppUserModelId, updateRequest.DisplayName,
                        updateRequest.IconDataUrl, updateRequest.PresetIconId, updateRequest.PresetIconColor))
                {
                    await SaveSettingsAndNotifyWebAsync();
                    await PushSettingsToWebAsync();
                }
                else if (_isWebReady && SettingsWebView.CoreWebView2 is not null)
                {
                    await SettingsWebView.ExecuteScriptAsync(WebViewMessageScriptFactory.Dispatch(
                        "settingsApp", "playerSourceActionResult", new { message = Text.T("UI_CannotSavePlayerInformationPleaseRetry") }));
                }
                break;
            case "resetDefaults":
                await ResetDefaultsAsync();
                break;
            case "resetWindowPresentation":
                if (!SettingsWebMessageRouter.TryParseWindowPresentation(message.Value, out _)) break;
                _settings.ResetWindowPresentation(floating: false);
                ClampEmbeddedLayoutToCurrentDisplays();
                await SaveSettingsAndNotifyWebAsync();
                await PushSettingsToWebAsync();
                break;
            case "resetLyricsLayoutBase":
                _settings.ResetLyricsLayoutBase();
                await SaveSettingsAndNotifyWebAsync();
                await PushSettingsToWebAsync();
                break;
            case "clearCache":
                _clearLyricCache();
                break;
            case "settingsPageChanged":
                HandleSettingsPageChanged(message.Value);
                break;
            case "pickColor":
                await PickForegroundColorAsync();
                break;
            case "showLyricsWindow":
                if (System.Windows.Application.Current is App lyricsApp)
                {
                    lyricsApp.ShowLyricsWindow();
                }
                break;
            case "openExternalLink":
                if (message.Value.HasValue)
                {
                    OpenExternalLink(ReadString(message.Value.Value, string.Empty));
                }
                break;
            case "windowDrag":
                NativeWindowInteraction.BeginDrag(this);
                break;
            case "windowResizeStart":
                NativeWindowInteraction.BeginResize(this, message.Value.HasValue
                    ? ReadString(message.Value.Value, string.Empty)
                    : string.Empty);
                break;
            case "windowMinimize":
                WindowState = WindowState.Minimized;
                break;
            case "windowMaximize":
                ToggleMaximizeRestore();
                break;
            case "windowClose":
                Close();
                break;
        }
    }

    private async Task PushSettingsToWebAsync()
    {
        if (!_isWebReady || SettingsWebView.CoreWebView2 is null)
        {
            return;
        }

        var payload = CreateSettingsPayload();
        await SettingsWebView.ExecuteScriptAsync(
            WebViewMessageScriptFactory.Dispatch("settingsApp", "settingsState", new
            {
                settings = payload,
                fonts = FontCatalogService.GetOptions(),
                uiLanguages = CreateUiLanguageOptions()
            }));
    }

    private async Task DiscoverPlayerSessionsAsync()
    {
        var cancellationToken = (_playerSessionDiscoveryCancellation ??= new CancellationTokenSource()).Token;
        try
        {
            var sessions = await PlayerMediaSessionDiscovery.DiscoverAsync(cancellationToken);
            _discoveredPlayerSessions = sessions.ToDictionary(
                session => session.SourceAppUserModelId,
                StringComparer.OrdinalIgnoreCase);
            if (_isWebReady && SettingsWebView.CoreWebView2 is not null)
            {
                await SettingsWebView.ExecuteScriptAsync(WebViewMessageScriptFactory.Dispatch(
                    "settingsApp", "playerSessions", new { status = "ready", sessions }));
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Log.Diagnostic("SMTC", $"PlayerSessionDiscoveryFailed Exception='{exception.GetType().Name}'");
            if (_isWebReady && SettingsWebView.CoreWebView2 is not null)
            {
                await SettingsWebView.ExecuteScriptAsync(WebViewMessageScriptFactory.Dispatch(
                    "settingsApp", "playerSessions", new { status = "error", sessions = Array.Empty<AvailablePlayerSession>() }));
            }
        }
    }

    private async Task PushLyricsLayoutPreviewAsync(bool includeInputBounds = true)
    {
        if (!_isWebReady || SettingsWebView.CoreWebView2 is null)
        {
            return;
        }

        await SettingsWebView.ExecuteScriptAsync(
            WebViewMessageScriptFactory.Dispatch(
                "settingsApp",
                "lyricsLayoutPreview",
                CreateLyricsLayoutPreview(includeInputBounds)));
    }

    public async Task ApplyExternalSettingsAsync(AppSettings settings)
    {
        CopySettings(settings, _settings);
        await PushSettingsToWebAsync();
    }

    public async Task NavigateToPageAsync(string pageId)
    {
        _pendingPage = pageId;
        await PushPendingNavigationAsync();
    }

    private async Task PushPendingNavigationAsync()
    {
        if (!_isNavigationReady || !_isWebReady || SettingsWebView.CoreWebView2 is null || string.IsNullOrWhiteSpace(_pendingPage))
        {
            return;
        }

        var page = _pendingPage;
        _pendingPage = null;
        await SettingsWebView.ExecuteScriptAsync(
            WebViewMessageScriptFactory.Dispatch("settingsApp", "navigate", new { page }));
    }

    private void HandleSettingsPageChanged(JsonElement? value)
    {
        var page = value is { ValueKind: JsonValueKind.String } ? value.Value.GetString() : null;
        if (!string.IsNullOrWhiteSpace(page))
        {
            _currentPage = page;
        }
    }

    private async Task ResetDefaultsAsync()
    {
        var defaultSettings = new AppSettings();
        App.ApplyStartupForegroundColor(defaultSettings);
        CopySettings(defaultSettings, _settings);
        await SaveSettingsAndNotifyWebAsync();
        await PushSettingsToWebAsync();
    }

    private static string CreateInitialPageScript(string? page) =>
        $"window.taskbarLyricsInitialPage = {JsonSerializer.Serialize(page ?? string.Empty)};";

    private static List<WebLanguageOption> CreateUiLanguageOptions()
    {
        var options = new List<WebLanguageOption>
        {
            new() { Value = string.Empty, Name = Text.T("UI_AutoDetect") }
        };
        options.AddRange(Text.Languages.Select(language => new WebLanguageOption
        {
            Value = language.Id,
            Name = language.Name
        }));
        return options;
    }

    private static string GetAppVersion()
    {
        var assembly = typeof(SettingsWindow).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            var plusIndex = informational.IndexOf('+');
            return plusIndex > 0 ? informational[..plusIndex] : informational;
        }

        var version = assembly.GetName().Version;
        return version is null ? "1.0.0" : $"{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}";
    }

    private WebSettingsPayload CreateSettingsPayload()
    {
        _settings.NormalizePlayerSources();
        _settings.NormalizeLyricsTextAlignment();
        _settings.NormalizeCoverPosition();
        _settings.NormalizeWindowLayout();
        var availableDisplays = DisplayMonitorService.GetDisplays();
        var targetDisplays = LyricsDisplayTargetSelector.Select(
            availableDisplays,
            _settings.LyricsDisplayMode,
            _settings.SelectedDisplayIds);
        var taskbarConstraints = TaskbarEmbeddingLayoutPolicy.FromDisplays(targetDisplays);
        var previewDisplay = targetDisplays.FirstOrDefault(display => display.IsPrimary) ?? (targetDisplays.Count > 0 ? targetDisplays[0] : null);
        var previewDpi = previewDisplay?.PixelsPerDip ?? VisualTreeHelper.GetDpi(this).DpiScaleX;
        var layoutMetrics = CreateEmbeddedLayoutPreviewMetrics(_settings, previewDpi,
            previewDisplay is null ? null : TaskbarPlacementService.GetTaskbarBounds(previewDisplay, previewDpi));
        var inputBounds = TaskbarEmbeddingLayoutPolicy.GetInputBounds(
            _settings,
            taskbarConstraints,
            SystemParameters.WorkArea.Width);
        var (xAnchor, yAnchor) = (_settings.TaskbarXAnchorPercent, _settings.TaskbarYAnchorPercent);
        if ((!xAnchor.HasValue || !yAnchor.HasValue) && previewDisplay is not null)
        {
            var taskbar = EmbeddedTaskbarAnchor.GetEmbeddingBounds(previewDisplay) ??
                TaskbarPlacementService.GetTaskbarBounds(previewDisplay, previewDpi);
            var anchor = EmbeddedTaskbarPosition.GetAnchorPercents(_settings, taskbar, previewDpi);
            (xAnchor, yAnchor) = (anchor.X, anchor.Y);
        }

        var payload = new WebSettingsPayload
        {
            SourceRecognitionOrder = NormalizeSourceOrder(_settings.SourceRecognitionOrder),
            CustomPlayerSources = _settings.CustomPlayerSources.ToList(),
            EnableNetease = _settings.EnableNetease,
            EnableQQMusic = _settings.EnableQQMusic,
            EnableKugou = _settings.EnableKugou,
            EnableSpotify = _settings.EnableSpotify,
            EnableAppleMusic = _settings.EnableAppleMusic,
            EnableSodaMusic = _settings.EnableSodaMusic,
            EnableFoobar2000 = _settings.EnableFoobar2000,
            EnableBrowser = _settings.EnableBrowser,
            PlayerLyricOffsets = _settings.PlayerSources.ToDictionary(
                pair => pair.Key,
                pair => pair.Value.LyricOffsetMilliseconds,
                StringComparer.OrdinalIgnoreCase),
            PlayerLyricProviders = _settings.PlayerSources.ToDictionary(
                pair => pair.Key,
                pair => pair.Value.LyricProviders,
                StringComparer.OrdinalIgnoreCase),
            DefaultPlayerLyricOffsets = _settings.PlayerSources.Keys.ToDictionary(
                source => source,
                AppSettings.GetDefaultPlayerLyricOffsetMilliseconds,
                StringComparer.OrdinalIgnoreCase),
            ShowLyricsOnStartup = _settings.ShowLyricsOnStartup,
            AutoHideWhenNoPlayback = _settings.AutoHideWhenNoPlayback,
            StartWithWindows = _settings.StartWithWindows,
            ShowLyricTranslation = _settings.ShowLyricTranslation,
            ShowLyricSearchStatus = _settings.ShowLyricSearchStatus,
            LyricsFallback = _settings.GetLyricsFallback(),
            EnableWordScanning = _settings.EnableWordScanning,
            ToolWindowTheme = _settings.ToolWindowTheme,
            UiLanguage = _settings.UiLanguage,
            FontSize = _settings.FontSize,
            ShowCover = _settings.ShowCover,
            SingleLineLyrics = _settings.SingleLineLyrics,
            EnableControlPanel = _settings.EnableControlPanel,
            ControlPanelTriggerMethod = _settings.ControlPanelTriggerMethod,
            ControlPanelTriggerCover = _settings.ControlPanelTriggerCover,
            ControlPanelTriggerLyrics = _settings.ControlPanelTriggerLyrics,
            EmbeddedPanelBrightness = _settings.EmbeddedPanelBrightness,
            EmbeddedPanelTintOpacity = _settings.EmbeddedPanelTintOpacity,
            EmbeddedPanelBlurAmount = _settings.EmbeddedPanelBlurAmount,
            CoverSize = _settings.CoverSize,
            CoverGap = _settings.CoverGap,
            CoverCornerRadius = _settings.CoverCornerRadius,
            LyricsLayoutScalePercent = _settings.LyricsLayoutScalePercent,
            EffectiveFontSize = layoutMetrics.FontSize,
            EffectiveCoverSize = layoutMetrics.CoverSize,
            EffectiveCoverGap = layoutMetrics.CoverGap,
            EffectiveCoverCornerRadius = layoutMetrics.CoverCornerRadius,
            EffectiveWindowWidth = AppSettings.ClampEffectiveWindowWidth(
                _settings.GetWindowWidth(),
                taskbarConstraints.MaxWidth),
            FontFamily = FontCatalogService.ResolveInstalledFamily(AppSettings.NormalizeFontFamily(_settings.FontFamily)) ?? AppSettings.BundledFontFamily,
            FontWeight = NormalizeFontWeight(_settings.FontWeight),
            ForegroundColorMode = _settings.ForegroundColorMode,
            ForegroundColor = _settings.ForegroundColor,
            ShowBackground = _settings.ShowBackground,
            BackgroundOpacity = _settings.BackgroundOpacity,
            ShowBorder = _settings.ShowBorder,
            ShowTextShadow = _settings.ShowTextShadow,
            WindowWidth = _settings.WindowWidth,
            TaskbarAvoidanceEnabled = _settings.TaskbarAvoidanceEnabled,
            LyricsTextAlignment = _settings.LyricsTextAlignment,
            CoverPosition = _settings.CoverPosition,
            TaskbarXAnchorPercent = xAnchor ?? 0,
            TaskbarYAnchorPercent = yAnchor ?? 50,
            UseFloatingWindow = false,
            TaskbarEmbeddingAvailable = inputBounds.IsSupported,
            TaskbarMaxWidth = inputBounds.MaxTaskbarWidth,
            TaskbarMaxHeight = inputBounds.MaxTaskbarHeight,
            TaskbarMaxScalePercent = inputBounds.MaxScalePercent,
            TaskbarMaxFontSize = inputBounds.MaxFontSize,
            TaskbarMaxCoverSize = inputBounds.MaxCoverSize,
            TaskbarMaxCoverGap = inputBounds.MaxCoverGap,
            TaskbarMaxWindowWidth = inputBounds.MaxWindowWidth,
            TaskbarEmbeddingStatus = _taskbarEmbeddingStatus,
            LyricsDisplayMode = _settings.LyricsDisplayMode,
            SelectedDisplayIds = _settings.SelectedDisplayIds.ToList(),
            AvailableDisplays = availableDisplays
                .Select(display => new WebDisplayMonitor
                {
                    Id = display.Id,
                    Name = display.Name,
                    IsPrimary = display.IsPrimary,
                    Width = display.Width,
                    Height = display.Height
                })
                .ToList(),
            AppVersion = GetAppVersion(),
            RepositoryUrl = "https://github.com/YmiracleR/BarTune"
        };
        _taskbarEmbeddingStatus = null;
        return payload;
    }

    private Dictionary<string, object> CreateLyricsLayoutPreview(bool includeInputBounds)
    {
        var availableDisplays = DisplayMonitorService.GetDisplays();
        var targetDisplays = LyricsDisplayTargetSelector.Select(
            availableDisplays,
            _settings.LyricsDisplayMode,
            _settings.SelectedDisplayIds);
        var taskbarConstraints = TaskbarEmbeddingLayoutPolicy.FromDisplays(targetDisplays);
        var previewDisplay = targetDisplays.FirstOrDefault(display => display.IsPrimary) ?? (targetDisplays.Count > 0 ? targetDisplays[0] : null);
        var previewDpi = previewDisplay?.PixelsPerDip ?? VisualTreeHelper.GetDpi(this).DpiScaleX;
        var metrics = CreateEmbeddedLayoutPreviewMetrics(_settings, previewDpi,
            previewDisplay is null ? null : TaskbarPlacementService.GetTaskbarBounds(previewDisplay, previewDpi));
        return CreateLyricsLayoutPreviewPayload(
            _settings,
            metrics,
            taskbarConstraints,
            SystemParameters.WorkArea.Width,
            includeInputBounds);
    }

    internal static Dictionary<string, object> CreateLyricsLayoutPreviewPayload(
        AppSettings settings,
        LyricsLayoutMetrics metrics,
        TaskbarEmbeddingConstraints taskbarConstraints,
        double fallbackWidth,
        bool includeInputBounds)
    {
        var preview = new Dictionary<string, object>
        {
            ["scalePercent"] = settings.LyricsLayoutScalePercent,
            ["fontSize"] = AppSettings.ClampFontSize(settings.FontSize),
            ["coverSize"] = AppSettings.ClampCoverSize(settings.CoverSize),
            ["coverGap"] = AppSettings.ClampCoverGap(settings.CoverGap),
            ["coverCornerRadius"] = AppSettings.ClampCoverCornerRadius(
                settings.CoverCornerRadius,
                AppSettings.ClampCoverSize(settings.CoverSize)),
            ["effectiveFontSize"] = metrics.FontSize,
            ["effectiveCoverSize"] = metrics.CoverSize,
            ["effectiveCoverGap"] = metrics.CoverGap,
            ["effectiveCoverCornerRadius"] = metrics.CoverCornerRadius,
            ["effectiveWindowWidth"] = AppSettings.ClampEffectiveWindowWidth(
                settings.GetWindowWidth(),
                !taskbarConstraints.IsSupported ? fallbackWidth : taskbarConstraints.MaxWidth)
        };

        if (!includeInputBounds)
        {
            return preview;
        }

        var inputBounds = TaskbarEmbeddingLayoutPolicy.GetInputBounds(
            settings,
            taskbarConstraints,
            fallbackWidth);
        preview["taskbarEmbeddingAvailable"] = inputBounds.IsSupported;
        preview["taskbarMaxWidth"] = inputBounds.MaxTaskbarWidth;
        preview["taskbarMaxHeight"] = inputBounds.MaxTaskbarHeight;
        preview["taskbarMaxScalePercent"] = inputBounds.MaxScalePercent;
        preview["taskbarMaxFontSize"] = inputBounds.MaxFontSize;
        preview["taskbarMaxCoverSize"] = inputBounds.MaxCoverSize;
        preview["taskbarMaxCoverGap"] = inputBounds.MaxCoverGap;
        preview["taskbarMaxWindowWidth"] = inputBounds.MaxWindowWidth;
        return preview;
    }

    internal static LyricsLayoutMetrics CreateEmbeddedLayoutPreviewMetrics(AppSettings settings, double pixelsPerDip, TaskbarBounds? taskbar = null)
    {
        var embeddedSettings = settings.Clone();
        embeddedSettings.UseFloatingWindow = false;
        return LyricsLayoutMetrics.Create(embeddedSettings, pixelsPerDip, taskbar);
    }

    private List<string> NormalizeSourceOrder(IEnumerable<string>? order)
    {
        return PlayerSourceIdentity.NormalizeOrder(order,
            _settings.CustomPlayerSources.Select(source => source.SourceAppUserModelId));
    }

    private static string NormalizeFontWeight(string? value)
    {
        return value?.Trim() switch
        {
            "Light" => "Light",
            "Normal" => "Normal",
            "Medium" => "Medium",
            "SemiBold" => "SemiBold",
            "Bold" => "Bold",
            _ => "SemiBold"
        };
    }

    private void ApplyWebSettingUpdate(string? key, JsonElement? value)
    {
        if (key is null || value is null)
        {
            return;
        }

        var element = value.Value;
        const string playerLyricOffsetPrefix = "playerLyricOffset:";
        const string playerLyricProvidersPrefix = "playerLyricProviders:";
        const string customPlayerEnabledPrefix = "customPlayerEnabled:";
        if (key.StartsWith(customPlayerEnabledPrefix, StringComparison.Ordinal))
        {
            if (element.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                _settings.SetCustomPlayerSourceEnabled(key[customPlayerEnabledPrefix.Length..], element.GetBoolean());
            }
            return;
        }
        if (key.StartsWith(playerLyricProvidersPrefix, StringComparison.Ordinal))
        {
            if (SettingsWebMessageRouter.TryParseLyricProviderPreferences(element, out var providers))
            {
                _settings.SetPlayerLyricProviders(key[playerLyricProvidersPrefix.Length..], providers);
            }
            return;
        }
        if (key.StartsWith(playerLyricOffsetPrefix, StringComparison.Ordinal))
        {
            var sourceApp = key[playerLyricOffsetPrefix.Length..];
            var offset = (int)Math.Round(ReadDouble(
                element,
                _settings.GetPlayerLyricOffsetMilliseconds(sourceApp)));
            _settings.SetPlayerLyricOffsetMilliseconds(sourceApp, offset);
            return;
        }

        switch (key)
        {
            case "enableQQMusic":
                _settings.EnableQQMusic = ReadBool(element, _settings.EnableQQMusic);
                break;
            case "enableNetease":
                _settings.EnableNetease = ReadBool(element, _settings.EnableNetease);
                break;
            case "enableKugou":
                _settings.EnableKugou = ReadBool(element, _settings.EnableKugou);
                break;
            case "enableSpotify":
                _settings.EnableSpotify = ReadBool(element, _settings.EnableSpotify);
                break;
            case "enableBrowser":
                _settings.EnableBrowser = ReadBool(element, _settings.EnableBrowser);
                break;
            case "enableAppleMusic":
                _settings.EnableAppleMusic = ReadBool(element, _settings.EnableAppleMusic);
                break;
            case "enableSodaMusic":
                _settings.EnableSodaMusic = ReadBool(element, _settings.EnableSodaMusic);
                break;
            case "enableFoobar2000":
                _settings.EnableFoobar2000 = ReadBool(element, _settings.EnableFoobar2000);
                break;
            case "showLyricsOnStartup":
                _settings.ShowLyricsOnStartup = ReadBool(element, _settings.ShowLyricsOnStartup);
                break;
            case "autoHideWhenNoPlayback":
                _settings.AutoHideWhenNoPlayback = ReadBool(element, _settings.AutoHideWhenNoPlayback);
                break;
            case "startWithWindows":
                _settings.StartWithWindows = ReadBool(element, _settings.StartWithWindows);
                StartupService.SetEnabled(_settings.StartWithWindows);
                break;
            case "showLyricTranslation":
                _settings.ShowLyricTranslation = ReadBool(element, _settings.ShowLyricTranslation);
                break;
            case "showLyricSearchStatus":
                _settings.ShowLyricSearchStatus = ReadBool(element, _settings.ShowLyricSearchStatus);
                break;
            case "lyricsFallback":
                if (LyricsFallbackSettings.TryRead(element, out var fallback) && !fallback.UsesSpectrum)
                {
                    _settings.LyricsFallback = fallback;
                    _settings.SyncFallbackSpectrumMode();
                }
                break;
            case "enableWordScanning":
                _settings.EnableWordScanning = ReadBool(element, _settings.EnableWordScanning);
                break;
            case "toolWindowTheme":
                if (Enum.TryParse<ToolWindowTheme>(ReadString(element, _settings.ToolWindowTheme.ToString()), true, out var toolWindowTheme))
                {
                    _settings.ToolWindowTheme = toolWindowTheme;
                }
                break;
            case "showBackground":
                _settings.ShowBackground = ReadBool(element, _settings.ShowBackground);
                break;
            case "showBorder":
                _settings.ShowBorder = ReadBool(element, _settings.ShowBorder);
                break;
            case "showTextShadow":
                _settings.ShowTextShadow = ReadBool(element, _settings.ShowTextShadow);
                break;
            case "uiLanguage":
                _settings.UiLanguage = Text.NormalizeLanguagePreference(ReadString(element, _settings.UiLanguage));
                break;
            case "lyricsDisplayMode":
                _settings.LyricsDisplayMode = ReadEnum(element, _settings.LyricsDisplayMode);
                break;
            case "selectedDisplayIds":
                _settings.SelectedDisplayIds = ReadStringList(element);
                _settings.NormalizeDisplaySelection();
                break;
            case "fontSize":
                _settings.FontSize = AppSettings.ClampFontSize(ReadDouble(element, _settings.FontSize));
                break;
            case "showCover":
                _settings.ShowCover = ReadBool(element, _settings.ShowCover);
                break;
            case "singleLineLyrics":
                _settings.SingleLineLyrics = ReadBool(element, _settings.SingleLineLyrics);
                break;
            case "enableControlPanel":
                _settings.EnableControlPanel = ReadBool(element, _settings.EnableControlPanel);
                break;
            case "controlPanelTriggerMethod":
                _settings.ControlPanelTriggerMethod = ReadEnum(element, _settings.ControlPanelTriggerMethod);
                break;
            case "controlPanelTriggerCover":
                _settings.ControlPanelTriggerCover = ReadBool(element, _settings.ControlPanelTriggerCover);
                break;
            case "controlPanelTriggerLyrics":
                _settings.ControlPanelTriggerLyrics = ReadBool(element, _settings.ControlPanelTriggerLyrics);
                break;
            case "embeddedPanelBrightness":
                _settings.EmbeddedPanelBrightness = ReadDouble(element, _settings.EmbeddedPanelBrightness);
                break;
            case "embeddedPanelTintOpacity":
                _settings.EmbeddedPanelTintOpacity = ReadDouble(element, _settings.EmbeddedPanelTintOpacity);
                break;
            case "embeddedPanelBlurAmount":
                _settings.EmbeddedPanelBlurAmount = ReadDouble(element, _settings.EmbeddedPanelBlurAmount);
                break;
            case "coverSize":
                _settings.CoverSize = AppSettings.ClampCoverSize(ReadDouble(element, _settings.CoverSize));
                _settings.CoverCornerRadius = AppSettings.ClampCoverCornerRadius(_settings.CoverCornerRadius, _settings.CoverSize);
                break;
            case "coverGap":
                _settings.CoverGap = AppSettings.ClampCoverGap(ReadDouble(element, _settings.CoverGap));
                break;
            case "coverCornerRadius":
                _settings.CoverCornerRadius = AppSettings.ClampCoverCornerRadius(ReadDouble(element, _settings.CoverCornerRadius), _settings.CoverSize);
                break;
            case "lyricsLayoutScalePercent":
                _settings.LyricsLayoutScalePercent = AppSettings.ClampLyricsLayoutScalePercent(
                    ReadDouble(element, _settings.LyricsLayoutScalePercent));
                break;
            case "fontFamily":
                _settings.FontFamily = AppSettings.NormalizeFontFamily(ReadString(element, _settings.FontFamily));
                break;
            case "fontWeight":
                _settings.FontWeight = NormalizeFontWeight(ReadString(element, _settings.FontWeight));
                break;
            case "foregroundColor":
                _settings.ForegroundColorMode = ForegroundColorMode.Custom;
                _settings.ForegroundColor = NormalizeColor(ReadString(element, _settings.ForegroundColor));
                break;
            case "foregroundColorMode":
                _settings.ForegroundColorMode = ReadForegroundColorMode(element, _settings.ForegroundColorMode);
                ApplyForegroundColorMode();
                break;
            case "backgroundOpacity":
                _settings.BackgroundOpacity = Math.Clamp(ReadDouble(element, _settings.BackgroundOpacity), 0, 1);
                break;
            case "windowWidth":
                _settings.WindowWidth = Math.Clamp(
                    ReadDouble(element, _settings.WindowWidth),
                    AppSettings.MinimumWindowWidth,
                    AppSettings.MaximumWindowWidth);
                break;
            case "taskbarAvoidanceEnabled":
                _settings.TaskbarAvoidanceEnabled = ReadBool(element, _settings.TaskbarAvoidanceEnabled);
                break;
            case "lyricsTextAlignment":
                _settings.NormalizeLyricsTextAlignment();
                var textAlignment = ReadString(element, string.Empty);
                if (Enum.TryParse<LyricsTextAlignment>(textAlignment, ignoreCase: true, out var parsedTextAlignment) &&
                    Enum.IsDefined(parsedTextAlignment))
                {
                    _settings.LyricsTextAlignment = parsedTextAlignment;
                }
                break;
            case "coverPosition":
                _settings.NormalizeCoverPosition();
                var coverPosition = ReadString(element, string.Empty);
                if (Enum.TryParse<CoverPosition>(coverPosition, ignoreCase: true, out var parsedCoverPosition) &&
                    Enum.IsDefined(parsedCoverPosition))
                {
                    _settings.CoverPosition = parsedCoverPosition;
                }
                break;
            case "taskbarXAnchorPercent":
                _settings.TaskbarXAnchorPercent = ReadTaskbarAnchorPercent(element, _settings.TaskbarXAnchorPercent);
                break;
            case "taskbarYAnchorPercent":
                _settings.TaskbarYAnchorPercent = ReadTaskbarAnchorPercent(element, _settings.TaskbarYAnchorPercent);
                break;
        }

        if (IsTaskbarBoundedLayoutSetting(key))
        {
            ClampEmbeddedLayoutToCurrentDisplays();
        }
    }

    private void ClampEmbeddedLayoutToCurrentDisplays()
    {
        TaskbarEmbeddingLayoutPolicy.ClampToConstraints(
            _settings,
            GetCurrentTaskbarConstraints());
    }

    private TaskbarEmbeddingConstraints GetCurrentTaskbarConstraints()
    {
        var displays = DisplayMonitorService.GetDisplays();
        var targetDisplays = LyricsDisplayTargetSelector.Select(
            displays,
            _settings.LyricsDisplayMode,
            _settings.SelectedDisplayIds);
        return TaskbarEmbeddingLayoutPolicy.FromDisplays(targetDisplays);
    }

    private static bool IsTaskbarBoundedLayoutSetting(string? key)
    {
        return key is "fontSize" or
            "singleLineLyrics" or
            "showCover" or
            "coverSize" or
            "coverGap" or
            "coverCornerRadius" or
            "lyricsLayoutScalePercent" or
            "windowWidth" or
            "lyricsDisplayMode" or
            "selectedDisplayIds";
    }

    private static bool RequiresSettingsStateRefresh(string? key)
    {
        return key is "foregroundColorMode" or "showCover" or
            "controlPanelTriggerMethod" or "controlPanelTriggerCover" or "controlPanelTriggerLyrics";
    }

    private static bool IsLyricsLayoutSetting(string? key)
    {
        return key is "showCover" or
            "singleLineLyrics" or
            "fontSize" or
            "coverSize" or
            "coverGap" or
            "coverCornerRadius" or
            "lyricsLayoutScalePercent" or
            "windowWidth" or
            "lyricsDisplayMode" or
            "selectedDisplayIds";
    }

    private static bool IsPreviewableSetting(string? key)
    {
        return key is
            "backgroundOpacity" or
            "embeddedPanelBrightness" or
            "embeddedPanelTintOpacity" or
            "embeddedPanelBlurAmount" or
            "coverGap" or
            "coverCornerRadius" or
            "lyricsLayoutScalePercent" or
            "windowWidth" or
            "taskbarXAnchorPercent" or
            "taskbarYAnchorPercent";
    }

    internal static double? ReadTaskbarAnchorPercent(JsonElement element, double? fallback) =>
        AppSettings.NormalizeTaskbarAnchorPercent(ReadDouble(element, double.NaN)) ?? fallback;

    private void ApplySourceOrder(JsonElement? value)
    {
        if (value is null || value.Value.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        _settings.SourceRecognitionOrder = NormalizeSourceOrder(value.Value.EnumerateArray()
            .Select(x => x.GetString())
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x!));
    }

    private async Task PickForegroundColorAsync()
    {
        using var dialog = new Forms.ColorDialog
        {
            FullOpen = true
        };

        if (TryParseMediaColor(_settings.ForegroundColor, out var currentColor))
        {
            dialog.Color = Drawing.Color.FromArgb(currentColor.R, currentColor.G, currentColor.B);
        }

        if (dialog.ShowDialog() != Forms.DialogResult.OK)
        {
            return;
        }

        _settings.ForegroundColor = $"#FF{dialog.Color.R:X2}{dialog.Color.G:X2}{dialog.Color.B:X2}";
        _settings.ForegroundColorMode = ForegroundColorMode.Custom;
        await SaveSettingsAndNotifyWebAsync();
        await PushSettingsToWebAsync();
    }

    private void ApplyForegroundColorMode()
    {
        ForegroundColorPolicy.ApplySelectedMode(
            _settings,
            App.IsSystemUiUsingLightTheme());
    }

    private async Task PushWindowStateToWebAsync()
    {
        if (!_isWebReady || SettingsWebView.CoreWebView2 is null)
        {
            return;
        }

        var state = WindowState == WindowState.Maximized ? "maximized" : "normal";
        await SettingsWebView.ExecuteScriptAsync(
            WebViewMessageScriptFactory.Dispatch("settingsApp", "windowState", state));
    }

    private static void OpenExternalLink(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("https" or "http"))
        {
            return;
        }

        Process.Start(new ProcessStartInfo(uri.AbsoluteUri)
        {
            UseShellExecute = true
        });
    }

    private bool SaveSettings()
    {
        _settings.NormalizeControlPanelTriggers();
        if (System.Windows.Application.Current is App app)
        {
            return app.SaveSettings(_settings.Clone());
        }

        return false;
    }

    private async Task<bool> SaveSettingsAndNotifyWebAsync()
    {
        var success = SaveSettings();
        await NotifySettingsSaveResultAsync(success);
        return success;
    }

    private async Task NotifySettingsSaveResultAsync(bool success)
    {
        if (!_isWebReady || SettingsWebView.CoreWebView2 is null)
        {
            return;
        }

        await SettingsWebView.ExecuteScriptAsync(
            WebViewMessageScriptFactory.Dispatch(
                "settingsApp",
                "settingsSaveResult",
                new { success }));
    }

    private static bool ReadBool(JsonElement element, bool fallback)
    {
        return element.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(element.GetString(), out var value) => value,
            _ => fallback
        };
    }

    private static double ReadDouble(JsonElement element, double fallback)
    {
        return element.ValueKind switch
        {
            JsonValueKind.Number when element.TryGetDouble(out var value) && double.IsFinite(value) => value,
            JsonValueKind.String when double.TryParse(element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) => value,
            _ => fallback
        };
    }

    private static string ReadString(JsonElement element, string fallback)
    {
        return element.ValueKind == JsonValueKind.String
            ? element.GetString() ?? fallback
            : fallback;
    }

    private static TEnum ReadEnum<TEnum>(JsonElement element, TEnum fallback)
        where TEnum : struct, Enum
    {
        return element.ValueKind == JsonValueKind.String &&
            Enum.TryParse<TEnum>(element.GetString(), ignoreCase: true, out var value)
                ? value
                : fallback;
    }

    private static List<string> ReadStringList(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Array)
        {
            return element.EnumerateArray()
                .Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : null)
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value!)
                .ToList();
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            return element.GetString()?
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .ToList() ?? new List<string>();
        }

        return new List<string>();
    }

    private static string NormalizeColor(string color)
    {
        if (string.IsNullOrWhiteSpace(color))
        {
            return AppSettings.LightForegroundColor;
        }

        var trimmed = color.Trim();
        return trimmed.Length == 7 && trimmed.StartsWith('#')
            ? $"#FF{trimmed[1..]}"
            : trimmed;
    }

    private static ForegroundColorMode ReadForegroundColorMode(JsonElement element, ForegroundColorMode fallback)
    {
        if (element.ValueKind == JsonValueKind.String &&
            Enum.TryParse<ForegroundColorMode>(element.GetString(), out var stringValue) &&
            Enum.IsDefined(stringValue))
        {
            return stringValue;
        }

        if (element.ValueKind == JsonValueKind.Number &&
            element.TryGetInt32(out var intValue) &&
            Enum.IsDefined(typeof(ForegroundColorMode), intValue))
        {
            return (ForegroundColorMode)intValue;
        }

        return fallback;
    }

    private static bool TryParseMediaColor(string? color, out System.Windows.Media.Color parsedColor)
    {
        parsedColor = Colors.White;
        if (string.IsNullOrWhiteSpace(color))
        {
            return false;
        }

        try
        {
            if (System.Windows.Media.ColorConverter.ConvertFromString(color.Trim()) is System.Windows.Media.Color mediaColor)
            {
                parsedColor = mediaColor;
                return true;
            }
        }
        catch (FormatException)
        {
            return false;
        }

        return false;
    }

    private static void CopySettings(AppSettings source, AppSettings target)
    {
        target.SourceRecognitionOrder = source.SourceRecognitionOrder.ToList();
        target.CustomPlayerSources = source.CustomPlayerSources.ToList();
        target.EnableNetease = source.EnableNetease;
        target.EnableQQMusic = source.EnableQQMusic;
        target.EnableKugou = source.EnableKugou;
        target.EnableSpotify = source.EnableSpotify;
        target.EnableAppleMusic = source.EnableAppleMusic;
        target.EnableSodaMusic = source.EnableSodaMusic;
        target.EnableFoobar2000 = source.EnableFoobar2000;
        target.EnableBrowser = source.EnableBrowser;
        source.NormalizePlayerSources();
        target.PlayerSources = source.PlayerSources.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.Clone(),
            StringComparer.OrdinalIgnoreCase);
        target.ShowLyricsOnStartup = source.ShowLyricsOnStartup;
        target.AutoHideWhenNoPlayback = source.AutoHideWhenNoPlayback;
        target.StartWithWindows = source.StartWithWindows;
        target.ShowLyricTranslation = source.ShowLyricTranslation;
        target.ShowLyricSearchStatus = source.ShowLyricSearchStatus;
        target.LyricsFallback = source.LyricsFallback?.Normalized();
        target.EnableWordScanning = source.EnableWordScanning;
        target.ToolWindowTheme = source.ToolWindowTheme;
        target.UiLanguage = source.UiLanguage;
        target.UseSafeFontSizeRange = source.UseSafeFontSizeRange;
        target.FontSize = source.FontSize;
        target.UseSafeCoverSizeRange = source.UseSafeCoverSizeRange;
        target.ShowCover = source.ShowCover;
        target.SingleLineLyrics = source.SingleLineLyrics;
        target.EnableControlPanel = source.EnableControlPanel;
        target.ControlPanelTriggerMethod = source.ControlPanelTriggerMethod;
        target.ControlPanelTriggerCover = source.ControlPanelTriggerCover;
        target.ControlPanelTriggerLyrics = source.ControlPanelTriggerLyrics;
        target.EmbeddedPanelBrightness = source.EmbeddedPanelBrightness;
        target.EmbeddedPanelTintOpacity = source.EmbeddedPanelTintOpacity;
        target.EmbeddedPanelBlurAmount = source.EmbeddedPanelBlurAmount;
        target.CoverSize = source.CoverSize;
        target.CoverGap = source.CoverGap;
        target.CoverCornerRadius = source.CoverCornerRadius;
        target.LyricsLayoutScalePercent = source.LyricsLayoutScalePercent;
        target.FontFamily = source.FontFamily;
        target.FontWeight = source.FontWeight;
        target.ForegroundColorMode = source.ForegroundColorMode;
        target.ForegroundColor = source.ForegroundColor;
        target.ShowBackground = source.ShowBackground;
        target.BackgroundOpacity = source.BackgroundOpacity;
        target.ShowBorder = source.ShowBorder;
        target.ShowTextShadow = source.ShowTextShadow;
        target.WindowWidth = source.WindowWidth;
        target.HorizontalAnchor = source.HorizontalAnchor;
        target.TaskbarAvoidanceEnabled = source.TaskbarAvoidanceEnabled;
        target.LyricsTextAlignment = source.LyricsTextAlignment;
        target.CoverPosition = source.CoverPosition;
        target.XOffset = source.XOffset;
        target.YOffset = source.YOffset;
        target.TaskbarXAnchorPercent = source.TaskbarXAnchorPercent;
        target.TaskbarYAnchorPercent = source.TaskbarYAnchorPercent;
        target.UseFloatingWindow = false;
        target.LyricsDisplayMode = source.LyricsDisplayMode;
        target.SelectedDisplayIds = source.SelectedDisplayIds.ToList();
    }

    private void ToggleMaximizeRestore()
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void OnWindowThemeChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.HasShutdownStarted)
        {
            return;
        }

        Dispatcher.BeginInvoke(ApplyWindowTheme);
    }

    private void ApplyWindowTheme()
    {
        NativeWindowTheme.Apply(this, SettingsWebView);
    }

    private sealed class WebLanguageOption
    {
        public string Value { get; set; } = "";
        public string Name { get; set; } = "";
    }

    private sealed class WebSettingsPayload
    {
        public string UiLanguage { get; set; } = "";
        public List<string> SourceRecognitionOrder { get; set; } = new();
        public List<CustomPlayerSource> CustomPlayerSources { get; set; } = [];
        public bool EnableNetease { get; set; }
        public bool EnableQQMusic { get; set; }
        public bool EnableKugou { get; set; }
        public bool EnableSpotify { get; set; }
        public bool EnableAppleMusic { get; set; }
        public bool EnableSodaMusic { get; set; }
        public bool EnableFoobar2000 { get; set; }
        public bool EnableBrowser { get; set; }
        public Dictionary<string, int> PlayerLyricOffsets { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, List<LyricProviderPreference>> PlayerLyricProviders { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, int> DefaultPlayerLyricOffsets { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public bool ShowLyricsOnStartup { get; set; }
        public bool AutoHideWhenNoPlayback { get; set; }
        public bool StartWithWindows { get; set; }
        public bool ShowLyricTranslation { get; set; }
        public bool ShowLyricSearchStatus { get; set; }
        public LyricsFallbackSettings LyricsFallback { get; set; } = new();
        public bool EnableWordScanning { get; set; }
        public ToolWindowTheme ToolWindowTheme { get; set; }
        public double FontSize { get; set; }
        public bool ShowCover { get; set; }
        public bool SingleLineLyrics { get; set; }
        public bool EnableControlPanel { get; set; }
        public ControlPanelTriggerMethod ControlPanelTriggerMethod { get; set; }
        public bool ControlPanelTriggerCover { get; set; }
        public bool ControlPanelTriggerLyrics { get; set; }
        public double EmbeddedPanelBrightness { get; set; }
        public double EmbeddedPanelTintOpacity { get; set; }
        public double EmbeddedPanelBlurAmount { get; set; }
        public double CoverSize { get; set; }
        public double CoverGap { get; set; }
        public double CoverCornerRadius { get; set; }
        public double LyricsLayoutScalePercent { get; set; }
        public double EffectiveFontSize { get; set; }
        public double EffectiveCoverSize { get; set; }
        public double EffectiveCoverGap { get; set; }
        public double EffectiveCoverCornerRadius { get; set; }
        public double EffectiveWindowWidth { get; set; }
        public string FontFamily { get; set; } = "";
        public string FontWeight { get; set; } = "";
        public ForegroundColorMode ForegroundColorMode { get; set; }
        public string ForegroundColor { get; set; } = "";
        public bool ShowBackground { get; set; }
        public double BackgroundOpacity { get; set; }
        public bool ShowBorder { get; set; }
        public bool ShowTextShadow { get; set; }
        public double WindowWidth { get; set; }
        public bool TaskbarAvoidanceEnabled { get; set; }
        public LyricsTextAlignment LyricsTextAlignment { get; set; }
        public CoverPosition CoverPosition { get; set; }
        public double TaskbarXAnchorPercent { get; set; }
        public double TaskbarYAnchorPercent { get; set; }
        public bool UseFloatingWindow { get; set; }
        public bool TaskbarEmbeddingAvailable { get; set; }
        public double TaskbarMaxWidth { get; set; }
        public double TaskbarMaxHeight { get; set; }
        public double TaskbarMaxScalePercent { get; set; }
        public double TaskbarMaxFontSize { get; set; }
        public double TaskbarMaxCoverSize { get; set; }
        public double TaskbarMaxCoverGap { get; set; }
        public double TaskbarMaxWindowWidth { get; set; }
        public string? TaskbarEmbeddingStatus { get; set; }
        public LyricsDisplayMode LyricsDisplayMode { get; set; }
        public List<string> SelectedDisplayIds { get; set; } = [];
        public List<WebDisplayMonitor> AvailableDisplays { get; set; } = [];
        public string AppVersion { get; set; } = "";
        public string RepositoryUrl { get; set; } = "";
    }

    private sealed class WebDisplayMonitor
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public bool IsPrimary { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
    }
}
