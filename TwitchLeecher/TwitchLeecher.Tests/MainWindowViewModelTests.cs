using System.Runtime.CompilerServices;
using Avalonia.Media.Imaging;
using TwitchLeecher.Core.Events;
using TwitchLeecher.Core.Models;
using TwitchLeecher.Gui.Interfaces;
using TwitchLeecher.Gui.ViewModels;
using TwitchLeecher.Services.Interfaces;
using TwitchLeecher.Services.Services;
using TwitchLeecher.Shared.Events;

namespace TwitchLeecher.Tests;

public class MainWindowViewModelTests : IClassFixture<AutoDownloadServiceTests.UiThread>
{
    private static MainWindowVM Window(TestFolders folders, EventAggregator events, IAuthService auth = null,
        INavigationService navigation = null, IRuntimeDataService runtime = null, IApiService api = null) =>
        new(events, auth, null, null, null, null, null, navigation, runtime, null,
            new PreferencesService(folders, events), null, api);

    [Fact]
    public void LogOut_ForgetsTheProfilePicture()
    {
        var folders = new TestFolders();

        try
        {
            var events = new EventAggregator();
            MainWindowVM window = Window(folders, events);
            // a real Bitmap needs a window system
            object picture = RuntimeHelpers.GetUninitializedObject(typeof(Bitmap));
            typeof(MainWindowVM).GetProperty(nameof(MainWindowVM.UserAvatar)).SetValue(window, picture);

            events.GetEvent<AuthChangedEvent>().Publish(false);

            Assert.Null(window.UserAvatar);
        }
        finally
        {
            Directory.Delete(folders.GetAppDataFolder(), true);
        }
    }

    // started offline: Settings asks for the name again
    [Fact]
    public async Task Settings_AsksForTheMissingName()
    {
        var folders = new TestFolders();

        try
        {
            var events = new EventAggregator();
            string name = null;
            var named = new TaskCompletionSource();
            IAuthService auth = Stub.For<IAuthService>((_, _) => name);
            IApiService api = Stub.For<IApiService>((method, _) =>
            {
                if (method != nameof(IApiService.ValidateAuthentication)) { return null; }
                name = "someone";
                return true;
            });
            var runtime = new RuntimeData { AuthInfo = new AuthInfo { AccessToken = "token" } };
            IRuntimeDataService runtimeData = Stub.For<IRuntimeDataService>((method, _) => method == "get_RuntimeData" ? runtime : null);
            INavigationService navigation = Stub.For<INavigationService>((_, _) => null);
            MainWindowVM window = Window(folders, events, auth, navigation, runtimeData, api);
            events.GetEvent<AuthChangedEvent>().Publish(true);
            window.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainWindowVM.UserName) && window.UserName != null) { named.TrySetResult(); }
            };

            window.ShowPreferencesCommand.Execute(null);

            await named.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("someone", window.UserName);
        }
        finally
        {
            Directory.Delete(folders.GetAppDataFolder(), true);
        }
    }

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
