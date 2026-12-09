using System.Net.Http;
using TuneBar.Core.Models;
using TuneBar.Core.Utilities;

namespace TuneBar.Core.Services;

public static class QqMusicCoverLookup
{
    private static readonly QqMusicApiClient Catalog = new();
    private static readonly HttpClient Images = new() { MaxResponseContentBufferSize = 512 * 1024 };
    private static readonly string[] ImageHosts = ["y.qq.com", "y.gtimg.cn"];
    private static readonly char[] ArtistSeparators = ['/', ';', '&', '、', '，', ','];

    public static Task<byte[]?> FetchAsync(TrackInfo track, CancellationToken cancellationToken) =>
        FetchAsync(track, Catalog, Images, cancellationToken);

    internal static async Task<byte[]?> FetchAsync(
        TrackInfo track, QqMusicApiClient catalog, HttpClient images, CancellationToken cancellationToken)
    {
        if (!track.SourceApp.Equals("QQMusic", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(track.Title) || track.Title == "Unknown Title" ||
            string.IsNullOrWhiteSpace(track.Artist) || track.Artist == "Unknown Artist")
        {
            return null;
        }

        string? albumMid = null;
        if (track.SongId is { Length: > 0 } songId)
        {
            albumMid = await TryFindAlbumAsync(async token =>
            {
                var song = QqMusicResponseMapper.MapSongDetail(
                    await catalog.GetSongAsync(songId, token).ConfigureAwait(false), songId);
                return song is null ? null : SelectAlbumMid(track, [song]);
            }, cancellationToken).ConfigureAwait(false);
        }

        var artistNames = track.Artist.Split(ArtistSeparators, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var query = $"{track.Title} {string.Join(' ', artistNames)}";
        albumMid ??= await TryFindAlbumAsync(async token => SelectAlbumMid(track, QqMusicResponseMapper.MapDesktopSearchResponse(
            await catalog.SearchDesktopCatalogAsync(query, token).ConfigureAwait(false))), cancellationToken).ConfigureAwait(false);
        albumMid ??= await TryFindAlbumAsync(async token => SelectAlbumMid(track, QqMusicResponseMapper.MapSearchResponse(
            await catalog.SearchAsync(query, token).ConfigureAwait(false))), cancellationToken).ConfigureAwait(false);

        if (albumMid is null) return null;

        foreach (var host in ImageHosts)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            attempt.CancelAfter(TimeSpan.FromSeconds(4));
            var uri = new Uri($"https://{host}/music/photo_new/T002R300x300M000{albumMid}.jpg");
            try
            {
                var bytes = await images.GetByteArrayAsync(uri, attempt.Token).ConfigureAwait(false);
                if (bytes is [0xff, 0xd8, 0xff, ..]) return bytes;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
                                       ex is HttpRequestException or OperationCanceledException)
            {
                // The same album image can be served by either QQ Music host.
            }
        }

        return null;
    }

    private static async Task<string?> TryFindAlbumAsync(
        Func<CancellationToken, Task<string?>> findAlbum, CancellationToken cancellationToken)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        attempt.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            return await findAlbum(attempt.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
                                   ex is HttpRequestException or OperationCanceledException or FormatException or QqMusicApiException)
        {
            return null;
        }
    }

    private static string? SelectAlbumMid(TrackInfo track, IReadOnlyList<QqMusicSearchSong> songs)
    {
        var title = Normalize(track.Title);
        var album = Normalize(track.Album);
        var artists = track.Artist.Split(ArtistSeparators, StringSplitOptions.RemoveEmptyEntries)
            .Select(Normalize).Where(static artist => artist.Length > 0).ToHashSet(StringComparer.Ordinal);
        if (title.Length == 0 || artists.Count == 0) return null;

        var matches = songs.Where(song =>
                song.AlbumMid is { Length: > 0 and <= 32 } && song.AlbumMid.All(char.IsAsciiLetterOrDigit) &&
                Normalize(song.Title) == title &&
                (album.Length == 0 || Normalize(song.Album) == album) &&
                artists.IsSubsetOf(song.Artists.Select(Normalize)) &&
                (track.Duration <= TimeSpan.Zero || song.Duration <= TimeSpan.Zero ||
                 (track.Duration - song.Duration).Duration() <= TimeSpan.FromSeconds(8)))
            .Select(static song => song.AlbumMid)
            .Distinct(StringComparer.Ordinal)
            .Take(2)
            .ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private static string Normalize(string value) =>
        string.Concat(ChineseScriptConverter.ToSimplified(value).ToLowerInvariant().Where(char.IsLetterOrDigit));
}
