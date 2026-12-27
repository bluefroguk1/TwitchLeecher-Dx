using System.Collections.ObjectModel;
using TwitchLeecher.Core.Enums;
using TwitchLeecher.Core.Models;
using TwitchLeecher.Gui.Interfaces;
using TwitchLeecher.Gui.ViewModels;
using TwitchLeecher.Services.Interfaces;
using TwitchLeecher.Services.Services;
using TwitchLeecher.Shared.Events;

namespace TwitchLeecher.Tests;

public class SearchResultViewModelTests : IClassFixture<AutoDownloadServiceTests.UiThread>
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(0.5, 5)]
    [InlineData(0.999, 9)]
    [InlineData(1, 9)]
    [InlineData(-0.1, 0)]
    public void MousePosition_PicksThePicture_FromStartToEnd(double position, int expected)
    {
        Assert.Equal(expected, TwitchStoryboard.FrameIndex(position, 10));
    }

    [Fact]
    public async Task Preview_AsksTwitchOnlyWhenTheMouseStays_AndIsOptional()
    {
        var folders = new TestFolders();

        try
        {
            var events = new EventAggregator();
            var asked = new List<object>();
            IApiService api = Stub.For<IApiService>((method, args) =>
            {
                if (method == nameof(IApiService.GetStoryboard)) { asked.Add(args[0]); }
                return null;
            });
            var search = new SearchParameters(SearchType.Urls);
            ISearchService searches = Stub.For<ISearchService>((method, _) => method switch
            {
                "get_Videos" => new ObservableCollection<TwitchVideo>(),
                "get_LastSearchParams" => search,
                _ => null
            });
            var queue = new ObservableCollection<TwitchVideoDownload>();
            IDownloadService downloads = Stub.For<IDownloadService>((method, _) => method == "get_Downloads" ? queue : null);
            var results = new SearchResultViewModel(events, null, null, new PreferencesService(folders, events), searches, api, null, downloads, null, null);
            TwitchVideo passed = TestData.Video(id: "1");
            TwitchVideo left = TestData.Video(id: "2");
            TwitchVideo stayed = TestData.Video(id: "3");

            Task first = results.ShowPreviewAsync(passed, 0.5);
            Task second = results.ShowPreviewAsync(left, 0.5);
            results.EndPreview();
            await Task.WhenAll(first, second);
            Assert.Empty(asked);

            // moving on over the same thumbnail does not ask again
            Task third = results.ShowPreviewAsync(stayed, 0.1);
            await results.ShowPreviewAsync(stayed, 0.9);
            await third;
            Assert.Equal(["3"], asked);
            Assert.Null(stayed.Preview);
        }
        finally
        {
            Directory.Delete(folders.GetAppDataFolder(), true);
        }
    }

    [Fact]
    public void FirstFavourite_ShowsInTheSidebarAtOnce()
    {
        var folders = new TestFolders();

        try
        {
            var events = new EventAggregator();
            var preferences = new PreferencesService(folders, events);
            var search = new SearchParameters(SearchType.Channel);
            ISearchService searches = Stub.For<ISearchService>((method, _) => method switch
            {
                "get_Videos" => new ObservableCollection<TwitchVideo>(),
                "get_LastSearchParams" => search,
                _ => null
            });
            var queue = new ObservableCollection<TwitchVideoDownload>();
            IDownloadService downloads = Stub.For<IDownloadService>((method, _) => method == "get_Downloads" ? queue : null);
            var runtime = new RuntimeData();
            IRuntimeDataService runtimeData = Stub.For<IRuntimeDataService>((method, _) => method == "get_RuntimeData" ? runtime : null);
            var results = new SearchResultViewModel(events, null, null, preferences, searches, null, null, downloads, null, null);
            var page = new SearchViewModel(null, searches, null, null, preferences, runtimeData, events, null, results);
            var changed = new List<string>();
            page.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
            page.OnBeforeShown();

            preferences.CurrentPreferences.SearchFavouriteChannels.Add("someone");
            preferences.Save(preferences.CurrentPreferences);

            Assert.Contains(nameof(SearchViewModel.HasFavChannels), changed);
            Assert.True(page.HasFavChannels);
        }
        finally
        {
            Directory.Delete(folders.GetAppDataFolder(), true);
        }
    }

    // the external player is for downloaded files: it can't open a Twitch page
    [Fact]
    public void Thumbnail_OpensTwitchInTheBrowser_AlsoWithAnExternalPlayer()
    {
        var folders = new TestFolders();

        try
        {
            var events = new EventAggregator();
            var preferences = new PreferencesService(folders, events);
            preferences.CurrentPreferences.MiscUseExternalPlayer = true;
            preferences.CurrentPreferences.MiscExternalPlayer = Path.Combine(folders.GetTempFolder(), "no-such-player.exe");

            var opened = new List<object>();
            var failures = new List<object>();
            IDialogService dialogs = Stub.For<IDialogService>((method, args) =>
            {
                if (method == nameof(IDialogService.OpenInBrowser)) { opened.Add(args[0]); }
                if (method == nameof(IDialogService.ShowAndLogException)) { failures.Add(args[0]); }
                return null;
            });
            TwitchVideo video = TestData.Video();
            var videos = new ObservableCollection<TwitchVideo> { video };
            var search = new SearchParameters(SearchType.Urls);
            ISearchService searches = Stub.For<ISearchService>((method, _) => method switch
            {
                "get_Videos" => videos,
                "get_LastSearchParams" => search,
                _ => null
            });
            var queue = new ObservableCollection<TwitchVideoDownload>();
            IDownloadService downloads = Stub.For<IDownloadService>((method, _) => method == "get_Downloads" ? queue : null);
            IQuickDownloadService quick = Stub.For<IQuickDownloadService>((method, _) =>
                method == nameof(IQuickDownloadService.GetDefaultPath) ? Path.Combine(folders.GetTempFolder(), "video.mp4") : null);

            new SearchResultViewModel(events, dialogs, null, preferences, searches, null, quick, downloads, null, null)
                .ViewCommand.Execute(video.Id);

            Assert.Empty(failures);
            Assert.Equal([video.Url.ToString()], opened);
        }
        finally
        {
            Directory.Delete(folders.GetAppDataFolder(), true);
        }
    }
}
