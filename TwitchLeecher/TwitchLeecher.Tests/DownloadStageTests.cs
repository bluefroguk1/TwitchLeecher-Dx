using TwitchLeecher.Services.Services;

namespace TwitchLeecher.Tests;

public class DownloadStageTests
{
    [Fact]
    public void KeepsChunks_WhenTheNetworkFailsDuringChunks()
    {
        Assert.True(DownloadService.KeepsChunks(DownloadStage.Chunks, false));
        Assert.True(DownloadService.KeepsChunks(DownloadStage.Chunks, true));
    }

    [Fact]
    public void KeepsChunks_BeforeTheChunks_OnlyWhenResuming()
    {
        foreach (DownloadStage stage in new[] { DownloadStage.VodAccess, DownloadStage.Playlist, DownloadStage.DiskSpace })
        {
            Assert.True(DownloadService.KeepsChunks(stage, true));
            Assert.False(DownloadService.KeepsChunks(stage, false));
        }
    }

    [Fact]
    public void KeepsChunks_NotForAnyOtherStage()
    {
        foreach (DownloadStage stage in Enum.GetValues<DownloadStage>()
                     .Except([DownloadStage.Chunks, DownloadStage.VodAccess, DownloadStage.Playlist, DownloadStage.DiskSpace]))
        {
            Assert.False(DownloadService.KeepsChunks(stage, true));
        }
    }

    [Fact]
    public void FailureReason_EveryStageHasItsOwnText()
    {
        string[] texts = Enum.GetValues<DownloadStage>()
            .Select(stage => DownloadService.GetFailureReason(stage, null)).ToArray();

        Assert.Equal(texts.Length, texts.Distinct().Count());
    }

    [Fact]
    public void FailureReason_NamesNetworkAndDiskErrors()
    {
        Assert.Equal("Network error", DownloadService.GetFailureReason(DownloadStage.Chunks, new AggregateException(new HttpRequestException())));
        Assert.Equal("Couldn't load the playlist (network error)", DownloadService.GetFailureReason(DownloadStage.Playlist, new AggregateException(new HttpRequestException())));
        Assert.Equal("Disk error: full", DownloadService.GetFailureReason(DownloadStage.Joining, new AggregateException(new IOException("full"))));
    }
}
