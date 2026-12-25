using TwitchLeecher.Core.Models;
using TwitchLeecher.Gui.ViewModels;
using TwitchLeecher.Services.Interfaces;
using TwitchLeecher.Services.Services;
using TwitchLeecher.Shared.Events;

namespace TwitchLeecher.Tests;

public class DownloadViewModelTests
{
    // seconds in the ?t= of the link, for a video of two hours
    [Theory]
    [InlineData(3723, true)]
    [InlineData(null, false)]
    [InlineData(0, false)]
    [InlineData(7200, false)]
    public void LinkWithAStartTime_StartsTheRangeThere(int? link, bool cropped)
    {
        var folders = new TestFolders();

        try
        {
            IApiService api = Stub.For<IApiService>((method, _) => method switch
            {
                nameof(IApiService.GetVodAuthInfo) => new TwitchVideoAuthInfo("token", "signature", false, false),
                nameof(IApiService.GetPlaylistInfo) => new Dictionary<TwitchVideoQuality, string> { [TestData.Quality()] = "url" },
                _ => null
            });
            var preferences = new PreferencesService(folders, new EventAggregator());
            var filenames = new FilenameService();
            TwitchVideo video = TestData.Video(length: TimeSpan.FromHours(2));
            video.StartTime = link is int seconds ? TimeSpan.FromSeconds(seconds) : null;
            DownloadParameters parameters = new QuickDownloadService(api, null, preferences, filenames, null)
                .CreateDownloadParams(video, out _);

            var window = new DownloadViewModel(api, null, null, filenames, preferences, null, null) { DownloadParams = parameters };

            Assert.Equal(cropped, parameters.CropStart);
            Assert.Equal(cropped ? link.Value : 0, window.RangeStart);
            Assert.Equal(7200, window.RangeEnd);
        }
        finally
        {
            Directory.Delete(folders.GetAppDataFolder(), true);
        }
    }

    private static async Task<DownloadViewModel> WindowWithChapters(TestFolders folders, params (double Start, string Game)[] chapters)
    {
        IApiService api = Stub.For<IApiService>((method, _) => method == nameof(IApiService.GetChapters)
            ? chapters.Select(c => (TimeSpan.FromSeconds(c.Start), c.Game)).ToList()
            : null);
        var window = new DownloadViewModel(api, null, null, new FilenameService(), new PreferencesService(folders, new EventAggregator()), null, null)
        {
            DownloadParams = TestData.Params(TestData.Video(length: TimeSpan.FromHours(2)))
        };

        for (int i = 0; i < 100 && window.Chapters == null && chapters.Length > 1; i++)
        {
            await Task.Delay(20);
        }

        return window;
    }

    [Fact]
    public async Task ClickingAChapter_SetsTheRange_AndMovingAHandleClearsIt()
    {
        var folders = new TestFolders();

        try
        {
            DownloadViewModel window = await WindowWithChapters(folders, (0, "Chat"), (600.7, "Game"), (5000, "Chat"));

            Assert.Equal([600d, 5000d], window.ChapterMarkers);
            Assert.DoesNotContain(window.Chapters, c => c.IsSelected);

            window.SelectChapterCommand.Execute(window.Chapters[1]);
            Assert.Equal((600d, 5000d), (window.RangeStart, window.RangeEnd));
            Assert.Same(window.Chapters[1], Assert.Single(window.Chapters, c => c.IsSelected));
            Assert.Equal("Game · 00:10:00 – 01:23:20", window.ChapterInfo);

            window.RangeStart = 570;
            Assert.DoesNotContain(window.Chapters, c => c.IsSelected);

            // the last chapter runs to the end of the video, so the end is not cropped
            window.SelectChapterCommand.Execute(window.Chapters[2]);
            Assert.True(window.DownloadParams.CropStart);
            Assert.False(window.DownloadParams.CropEnd);

            window.WholeVideoCommand.Execute(null);
            Assert.False(window.DownloadParams.CropStart);
            Assert.DoesNotContain(window.Chapters, c => c.IsSelected);
        }
        finally
        {
            Directory.Delete(folders.GetAppDataFolder(), true);
        }
    }

    [Fact]
    public async Task OneChapter_ShowsNoBar()
    {
        var folders = new TestFolders();

        try
        {
            DownloadViewModel window = await WindowWithChapters(folders, (0, "Chat"));
            await Task.Delay(100);

            Assert.Null(window.Chapters);
            Assert.Null(window.ChapterMarkers);
        }
        finally
        {
            Directory.Delete(folders.GetAppDataFolder(), true);
        }
    }

    // a cropped file: chapters outside the part are left out, times count from its start
    [Fact]
    public void VideoMetadata_CutsChaptersToTheDownloadedPart()
    {
        string text = VideoMetadata.Build(TestData.Video(),
            [(TimeSpan.Zero, "A"), (TimeSpan.FromSeconds(100), "B"), (TimeSpan.FromSeconds(200), "C"), (TimeSpan.FromSeconds(300), "D")],
            TimeSpan.FromSeconds(150), TimeSpan.FromSeconds(250));

        Assert.EndsWith("\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=0\nEND=50000\ntitle=B\n" +
            "\n[CHAPTER]\nTIMEBASE=1/1000\nSTART=50000\nEND=100000\ntitle=C\n", text);
        Assert.DoesNotContain("title=A", text);
        Assert.DoesNotContain("title=D", text);
    }
}
