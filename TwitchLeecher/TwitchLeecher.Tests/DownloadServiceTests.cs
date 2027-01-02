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

    [Theory]
    [InlineData(false, false, false, DownloadState.Paused)] // setting off
    [InlineData(true, false, false, DownloadState.Queued)]
    [InlineData(true, true, false, DownloadState.Paused)] // paused by the user
    [InlineData(true, false, true, DownloadState.Paused)] // started by the schedule, whose window is closed now
    public void ResumeOnStartup_StartsOnlyWhatWasNotPaused(bool resume, bool paused, bool scheduled, DownloadState expected)
    {
        var preferences = new PreferencesService(_folders, new EventAggregator());
        Preferences settings = preferences.CreateDefault();
        settings.AppResumeOnStartup = resume;
        settings.ScheduleEnabled = scheduled;
        settings.SchedulePauseAtEnd = true;
        settings.ScheduleStartHour = (DateTime.Now.Hour + 12) % 24;
        settings.ScheduleEndHour = (DateTime.Now.Hour + 13) % 24;
        preferences.Save(settings);

        DownloadService closed = Service();
        closed.Restore();
        closed.Enqueue(TestData.Params(), paused);
        closed.Downloads.Single().DownloadParams.StartedBySchedule = scheduled;
        closed.StopForExit();

        DownloadService started = Service();
        started.Restore();
        Assert.Equal(expected, started.Downloads.Single().DownloadState);
        Assert.Equal(scheduled, started.Downloads.Single().DownloadParams.WaitForSchedule);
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

public class ChatOnlyTests
{
    [Fact]
    public void ChatOnly_IsForTheChatFile_WithoutAVideoSizeOrVideoExtras()
    {
        DownloadParameters parameters = TestData.Params();
        parameters.DisableConversion = true;
        parameters.ChatOnly = true;

        Assert.True(parameters.DownloadChat);
        Assert.True(parameters.CanCrop);
        Assert.False(parameters.CanCompress);
        Assert.False(parameters.CanSaveSubtitles);
        Assert.Equal(0, parameters.EstimatedSizeBytes);
        Assert.Equal(Path.Combine("out", "video.chat.txt"), parameters.OutputPath);

        parameters.ChatFormat = ChatFormat.HtmlEmbedded;
        Assert.Equal(Path.Combine("out", "video.chat.html"), parameters.OutputPath);

        parameters.ChatOnly = false;
        Assert.False(parameters.DownloadChat);
        Assert.Equal(parameters.FullPath, parameters.OutputPath);
    }

    [Fact]
    public void ChatOnly_SurvivesTheSavedQueue_AndHasNothingToPlay()
    {
        DownloadParameters parameters = TestData.Params();
        parameters.ChatOnly = true;
        var download = new TwitchVideoDownload(parameters, new string('b', 32));
        download.SetDownloadState(DownloadState.Done);

        Assert.True(SavedDownload.From(download).ToDownload().DownloadParams.ChatOnly);
        Assert.False(download.CanPlay);
    }
}
