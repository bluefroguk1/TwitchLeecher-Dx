using TwitchLeecher.Core.Events;
using TwitchLeecher.Core.Models;
using TwitchLeecher.Gui.Interfaces;
using TwitchLeecher.Gui.ViewModels;
using TwitchLeecher.Services.Interfaces;
using TwitchLeecher.Services.Services;
using TwitchLeecher.Shared.Events;

namespace TwitchLeecher.Tests;

public class MainWindowViewModelTests
{
    private static MainWindowVM Window(TestFolders folders, EventAggregator events, IAuthService auth = null,
        INavigationService navigation = null, IRuntimeDataService runtime = null, IApiService api = null) =>
        new(events, auth, null, null, null, null, null, navigation, runtime, null,
            new PreferencesService(folders, events), null, api);

    // the logo is on the sign-in page too
    [Fact]
    public void Logo_OpensSearch_OnlyWhenSignedIn()
    {
        var folders = new TestFolders();

        try
        {
            var events = new EventAggregator();
            var shown = 0;
            INavigationService navigation = Stub.For<INavigationService>((method, _) =>
            {
                if (method == nameof(INavigationService.ShowSearch)) { shown++; }
                return null;
            });
            IAuthService auth = Stub.For<IAuthService>((_, _) => "someone");
            IApiService api = Stub.For<IApiService>((_, _) => null);
            MainWindowVM window = Window(folders, events, auth, navigation, api: api);

            window.ShowSearchCommand.Execute(null);
            Assert.Equal(0, shown);

            events.GetEvent<AuthChangedEvent>().Publish(true);
            window.ShowSearchCommand.Execute(null);
            Assert.Equal(1, shown);
        }
        finally
        {
            Directory.Delete(folders.GetAppDataFolder(), true);
        }
    }
}
