using System.Runtime.CompilerServices;
using Avalonia.Media.Imaging;
using TwitchLeecher.Core.Events;
using TwitchLeecher.Gui.ViewModels;
using TwitchLeecher.Services.Services;
using TwitchLeecher.Shared.Events;

namespace TwitchLeecher.Tests;

public class MainWindowVMTests
{
    [Fact]
    public void LogOut_ForgetsTheProfilePicture()
    {
        var folders = new TestFolders();

        try
        {
            var events = new EventAggregator();
            var window = new MainWindowVM(events, null, null, null, null, null, null, null,
                new PreferencesService(folders, events), null, null);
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
}
