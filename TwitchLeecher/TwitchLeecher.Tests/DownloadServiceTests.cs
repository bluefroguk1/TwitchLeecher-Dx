using System.Text.Json;
using TwitchLeecher.Core.Enums;
using TwitchLeecher.Core.Models;
using TwitchLeecher.Services.Services;
using TwitchLeecher.Shared.Events;

namespace TwitchLeecher.Tests;

public class DownloadServiceTests : IDisposable
{
    private readonly TestFolders _folders = new();

    public void Dispose() => Directory.Delete(_folders.GetAppDataFolder(), true);

    private DownloadService Service()
    {
        // the service listens on the UI thread, which the event aggregator takes from here
        SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
        var events = new EventAggregator();
        var service = new DownloadService(null, new PreferencesService(_folders, events), null, events, _folders);
        service.Pause(); // nothing starts by itself
        return service;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ResumedDownloadInTheQueue_LeavesNoChunks(bool remove)
    {
        DownloadService service = Service();
        service.Enqueue(TestData.Params(), true);
        TwitchVideoDownload download = service.Downloads.Single();
        string chunks = Path.Combine(_folders.GetTempFolder(), download.Id);
        Directory.CreateDirectory(chunks);
        File.WriteAllText(Path.Combine(chunks, "0.ts"), "chunk");

        service.Resume(download.Id);
        Assert.Equal(DownloadState.Queued, download.DownloadState);
        Assert.True(Directory.Exists(chunks));

        if (remove)
        {
            service.Remove(download.Id);
        }
        else
        {
            service.Cancel(download.Id);
        }

        Assert.False(Directory.Exists(chunks));
    }

    [Fact]
    public void LockedQueueFile_IsNotOverwritten()
    {
        string file = Path.Combine(_folders.GetAppDataFolder(), "downloads.json");
        var saved = new TwitchVideoDownload(TestData.Params(), new string('a', 32));
        File.WriteAllText(file, JsonSerializer.Serialize(new SavedDownloadQueue { Downloads = [SavedDownload.From(saved)] },
            SavedDownloadQueueJson.Default.SavedDownloadQueue));
        string before = File.ReadAllText(file);
        DownloadService service = Service();

        using (File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            service.Restore();
        }

        Assert.Empty(service.Downloads);
        service.StopForExit(); // saves the queue
        Assert.Equal(before, File.ReadAllText(file));

        service.Restore();
        Assert.Equal(saved.Id, service.Downloads.Single().Id);
    }

    [Fact]
    public void PausedDownload_ShowsItsLogOnlyAfterAnError()
    {
        var download = new TwitchVideoDownload(TestData.Params());
        download.SetDownloadState(DownloadState.Paused);
        Assert.False(download.ShowsLog);

        download.SetFailureReason("Network error");
        Assert.True(download.ShowsLog);
    }

    [Fact]
    public void FinishedDownload_SaysWhenTheVideoHasNoCaptions()
    {
        var download = new TwitchVideoDownload(TestData.Params());
        download.SetDownloadState(DownloadState.Done);
        Assert.StartsWith("Saved to ", download.DetailLine);

        download.AppendLog(TwitchVideoDownload.NO_CAPTIONS);
        Assert.StartsWith("This video has no captions", download.DetailLine);
        Assert.EndsWith(download.DownloadParams.Folder, download.DetailLine);
    }
}
