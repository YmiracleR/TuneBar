using System.Net;
using System.Net.Http;
using TuneBar.Core.Models;
using TuneBar.Core.Services;
using Xunit;

namespace TuneBar.Core.Tests;

public sealed class QqMusicCoverLookupTests
{
    private static readonly TrackInfo Track = new(
        "test", "安和桥", "宋冬野", "安和桥北", "QQMusic", TimeSpan.FromSeconds(251));
    private const string CatalogResponse = """
        {"code":0,"data":{"song":{"list":[
          {"songid":1,"songname":"安和桥 (Live)","singer":[{"name":"宋冬野"}],"albumname":"安和桥北","albummid":"live"},
          {"songid":2,"songname":"安和桥","singer":[{"name":"其他歌手"}],"albumname":"安和桥北","albummid":"wrongArtist"},
          {"songid":3,"songname":"安和桥","singer":[{"name":"宋冬野"}],"albumname":"合辑","albummid":"compilation"},
          {"songid":5002687,"songname":"安和桥","singer":[{"name":"宋冬野"}],"albumname":"安和桥北","albummid":"002VeS6r4L5fLZ","interval":251}
        ]}}}
        """;

    [Fact]
    public async Task MissingSmtcThumbnailCanUseTheMatchingQqAlbum()
    {
        using var catalog = Catalog(CatalogResponse);
        byte[] jpeg = [0xff, 0xd8, 0xff, 0xe0];
        using var images = new HttpClient(new Handler(request =>
        {
            Assert.Equal("https://y.qq.com/music/photo_new/T002R300x300M000002VeS6r4L5fLZ.jpg",
                request.RequestUri?.AbsoluteUri);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(jpeg) };
        }));

        Assert.Equal(jpeg, await QqMusicCoverLookup.FetchAsync(Track, catalog, images, CancellationToken.None));
    }

    [Fact]
    public async Task DesktopResultsUseTheFullTitleAndBothArtistsForACollaboration()
    {
        const string response = """
            {"code":0,"search":{"code":0,"data":{"body":{"song":{"list":[
              {"id":2,"title":"合唱 (DJ版)","name":"合唱","singer":[{"name":"甲"},{"name":"乙"}],"album":{"name":"合唱","mid":"dj"}},
              {"id":3,"title":"合唱","singer":[{"name":"甲"},{"name":"乙"}],"album":{"name":"合唱","mid":"duet"}}
            ]}}}}}
            """;
        var track = Track with { Title = "合唱", Artist = "甲/乙", Album = "合唱", Duration = TimeSpan.Zero };
        using var catalog = new QqMusicApiClient(() => new HttpClient(new Handler(request =>
        {
            Assert.Equal("u.y.qq.com", request.RequestUri?.Host);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response) };
        })));
        byte[] jpeg = [0xff, 0xd8, 0xff, 0xe0];
        using var images = new HttpClient(new Handler(request =>
        {
            Assert.EndsWith("M000duet.jpg", request.RequestUri?.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(jpeg) };
        }));

        Assert.Equal(jpeg, await QqMusicCoverLookup.FetchAsync(track, catalog, images, CancellationToken.None));
    }

    [Fact]
    public async Task AFailedImageHostDoesNotPreventLoadingTheSameAlbumFromTheOtherHost()
    {
        using var catalog = Catalog(CatalogResponse);
        byte[] jpeg = [0xff, 0xd8, 0xff, 0xe0];
        var requestedHosts = new List<string>();
        using var images = new HttpClient(new Handler(request =>
        {
            var host = request.RequestUri!.Host;
            requestedHosts.Add(host);
            if (host == "y.qq.com") throw new HttpRequestException();
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(jpeg) };
        }));

        Assert.Equal(jpeg, await QqMusicCoverLookup.FetchAsync(Track, catalog, images, CancellationToken.None));
        Assert.Equal(["y.qq.com", "y.gtimg.cn"], requestedHosts);
    }

    [Fact]
    public async Task MultipleAlbumsWithoutAlbumMetadataDoNotChooseAnArbitraryCover()
    {
        using var catalog = Catalog(CatalogResponse);
        using var images = new HttpClient(new Handler(_ => throw new InvalidOperationException("Unexpected image request.")));

        Assert.Null(await QqMusicCoverLookup.FetchAsync(Track with { Album = "" }, catalog, images, CancellationToken.None));
    }

    [Fact]
    public async Task AStaleSongIdFallsBackToMatchingMetadata()
    {
        using var catalog = new QqMusicApiClient(() => new HttpClient(new Handler(request =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(request.Method == HttpMethod.Post
                    ? """{"code":0,"data":[{"id":123,"songname":"上一首歌","singer":[{"name":"宋冬野"}],"albumname":"安和桥北","albummid":"stale"}]}"""
                    : CatalogResponse)
            })));
        using var images = new HttpClient(new Handler(request =>
        {
            Assert.EndsWith("002VeS6r4L5fLZ.jpg", request.RequestUri?.AbsolutePath);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("Not an image") };
        }));

        Assert.Null(await QqMusicCoverLookup.FetchAsync(Track with { SongId = "123" }, catalog, images, CancellationToken.None));
    }

    private static QqMusicApiClient Catalog(string response) => new(() => new HttpClient(new Handler(
        _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(response) })));

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
