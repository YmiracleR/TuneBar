using Xunit;

namespace TuneBar.App.Tests;

public sealed class AppAudioVolumeServiceTests
{
    [Theory]
    [InlineData("electron.app.douyin", null)]
    [InlineData(null, "electron.app.douyin")]
    [InlineData(null, "com.bytedance.douyin.desktop")]
    public void DouyinVolumeMatchesOnlyTheDesktopApp(string? source, string? aumid)
    {
        var tokens = AppAudioVolumeService.BuildMatchTokens(source, aumid);

        Assert.Equal("douyin", Assert.Single(tokens));
        Assert.True(AppAudioVolumeService.MatchesTokens(tokens, "Douyin", null));
        Assert.True(AppAudioVolumeService.MatchesTokens(tokens, null, @"\Device\HarddiskVolume2\Douyin\douyin.exe"));
        Assert.False(AppAudioVolumeService.MatchesTokens(tokens, "douyinlive", null));
        Assert.False(AppAudioVolumeService.MatchesTokens(tokens, "electron", null));
    }
}
