using Jellyfin.Plugin.TorBoxfin.Api;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using Xunit;

namespace Unit;

public sealed class PlaybackInfoTests
{
    // Jellyfin for Android TV opens the server's stream for a source it may play directly, and
    // otherwise needs a TranscodingUrl. Without either it stops without any message.
    [Fact]
    public void APlayableFileIsOfferedLikeAFileOnTheServer()
    {
        var source = Source();
        PlaybackInfoFilter.ServeThroughJellyfin(source);
        Assert.True(source.SupportsDirectPlay);
        Assert.False(source.IsRemote);
        Assert.Equal(MediaProtocol.File, source.Protocol);
    }

    [Fact]
    public void ARepackagedStreamStaysWithJellyfin()
    {
        var source = Source();
        source.TranscodingUrl = "/videos/1/master.m3u8";
        PlaybackInfoFilter.ServeThroughJellyfin(source);
        Assert.False(source.SupportsDirectPlay);
        Assert.False(source.IsRemote);
    }

    private static MediaSourceInfo Source() => new()
    {
        Protocol = MediaProtocol.Http,
        Path = "http://127.0.0.1:1/file",
        IsRemote = true,
        SupportsDirectPlay = true,
        SupportsDirectStream = true
    };
}
