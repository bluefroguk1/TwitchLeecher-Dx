using System.Collections.ObjectModel;
using TwitchLeecher.Core.Enums;
using TwitchLeecher.Core.Models;
using TwitchLeecher.Gui.Interfaces;
using TwitchLeecher.Gui.ViewModels;
using TwitchLeecher.Services.Interfaces;
using TwitchLeecher.Services.Services;
using TwitchLeecher.Shared.Events;

namespace TwitchLeecher.Tests;

public class SearchResultViewModelTests
{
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
