using TaskbarLyrics.Core.Abstractions;
using TaskbarLyrics.Core.Services;

namespace TaskbarLyrics.App;

internal sealed record MusicSessionServices(
    IMusicSessionProvider SessionProvider,
    IMediaPlaybackController PlaybackController,
    IPlayerRecognitionController PlayerRecognitionController);

internal interface IAppCompositionRoot : IDisposable
{
    MusicSessionServices CreateMusicSessionServices();

    LyricSyncService CreateLyricSyncService(AppSettings settings);

    void ClearLyricCache();

    IReadOnlyCollection<string> GetEnabledPlayerSources(AppSettings settings);
}

internal sealed class AppCompositionRoot : IAppCompositionRoot
{
    private readonly IResolvedLyricCache _resolvedLyricCache;
    private readonly Action _clearPipelineCache;

    public AppCompositionRoot()
        : this(JsonResolvedLyricCache.CreateDefault(), LyricPipelineCache.ClearDefault)
    {
    }

    internal AppCompositionRoot(
        IResolvedLyricCache resolvedLyricCache,
        Action? clearPipelineCache = null)
    {
        _resolvedLyricCache = resolvedLyricCache ??
            throw new ArgumentNullException(nameof(resolvedLyricCache));
        _clearPipelineCache = clearPipelineCache ?? LyricPipelineCache.ClearDefault;
    }

    public MusicSessionServices CreateMusicSessionServices()
    {
        var provider = new SmtcMusicSessionProvider();
        return new MusicSessionServices(provider, provider, provider);
    }

    public LyricSyncService CreateLyricSyncService(AppSettings settings)
    {
        var coordinator = CreateLyricResolutionCoordinator(settings, _resolvedLyricCache);
        return new LyricSyncService(
            coordinator,
            sourceApp => TimeSpan.FromMilliseconds(settings.GetPlayerLyricOffsetMilliseconds(sourceApp)));
    }

    internal static LyricResolutionCoordinator CreateLyricResolutionCoordinator(
        AppSettings settings,
        IResolvedLyricCache? resolvedLyricCache = null)
    {
        var sources = new ILyricSource[]
        {
            new QqMusicLyricSource(),
            new KugouLyricSource(),
            new NeteaseLyricSource(),
            new LrcLibLyricSource()
        };
        var cache = LyricPipelineCache.CreateDefault();
        return new LyricResolutionCoordinator(
            sources,
            [new LyricifyPayloadDecoder()],
            [new LyricifyPayloadParser()],
            cache,
            localProvider: null,
            resolvedLyricCache: resolvedLyricCache,
            sourceSelectionResolver: track => settings.GetLyricSourceSelection(track.SourceApp));
    }

    public void ClearLyricCache()
    {
        _clearPipelineCache();
        _resolvedLyricCache.Clear();
    }

    public void Dispose()
    {
        if (_resolvedLyricCache is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    public IReadOnlyCollection<string> GetEnabledPlayerSources(AppSettings settings)
    {
        var sources = new List<string>();
        if (settings.EnableQQMusic) sources.Add("QQMusic");
        if (settings.EnableNetease) sources.Add("Netease");
        if (settings.EnableKugou) sources.Add("Kugou");
        if (settings.EnableSpotify) sources.Add("Spotify");
        var overridden = settings.CustomPlayerSources.Select(source => PlayerSourceIdentity.NormalizeAdditional(source.SourceAppUserModelId))
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (settings.EnableAppleMusic && !overridden.Contains("AppleMusic")) sources.Add("AppleMusic");
        if (settings.EnableSodaMusic && !overridden.Contains("SodaMusic")) sources.Add("SodaMusic");
        if (settings.EnableFoobar2000 && !overridden.Contains("Foobar2000")) sources.Add("Foobar2000");
        if (settings.EnableBrowser) sources.Add("Browser");
        sources.AddRange(settings.CustomPlayerSources.Where(source => source.Enabled)
            .Select(source => source.SourceAppUserModelId));
        return sources;
    }
}
