using TuneBar.App;
using Xunit;

namespace TuneBar.App.Tests;

public sealed class AppsFolderCatalogTests
{
    private static readonly AppsFolderCatalog Catalog = new(
    [
        new RegisteredAppEntry("汽水音乐", "com.soda.music"),
        new RegisteredAppEntry("Visual Studio Code", "Microsoft.VisualStudioCode"),
        new RegisteredAppEntry("QQ", "QQ"),
        new RegisteredAppEntry("抖音", "com.bytedance.douyin.desktop")
    ]);

    [Theory]
    [InlineData("汽水音乐", "com.soda.music")]
    [InlineData("com.soda.music", "com.soda.music")]
    [InlineData("COM.SODA.MUSIC", "com.soda.music")]
    [InlineData("Visual Studio Code", "Microsoft.VisualStudioCode")]
    [InlineData("Microsoft.VisualStudioCode", "Microsoft.VisualStudioCode")]
    [InlineData(" 汽水音乐 ", "com.soda.music")]
    [InlineData("electron.app.douyin", "com.bytedance.douyin.desktop")]
    [InlineData("com.bytedance.douyin.desktop", "com.bytedance.douyin.desktop")]
    public void ResolvesRegisteredUserModelIdFromIdOrDisplayName(string identifier, string expected)
    {
        Assert.Equal(expected, Catalog.TryResolveUserModelId(identifier));
    }

    [Theory]
    [InlineData("QQMusic.exe")]
    [InlineData("electron.app.douyinlive")]
    [InlineData("https://pixpin.cn")]
    [InlineData("CNEventWindowClass")]
    [InlineData("")]
    [InlineData(null)]
    public void ReturnsNullWhenNoEntryMatches(string? identifier)
    {
        Assert.Null(Catalog.TryResolveUserModelId(identifier));
    }

    [Fact]
    public void PrefersRegisteredUserModelIdOverDisplayName()
    {
        var catalog = new AppsFolderCatalog(
        [
            new RegisteredAppEntry("示例播放器", "other.app"),
            new RegisteredAppEntry("另一个名称", "示例播放器")
        ]);

        Assert.Equal("示例播放器", catalog.TryResolveUserModelId("示例播放器"));
    }
}
