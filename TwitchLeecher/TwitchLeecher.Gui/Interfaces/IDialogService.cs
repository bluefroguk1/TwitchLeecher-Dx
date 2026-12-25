using TwitchLeecher.Core.Models;
using TwitchLeecher.Gui.Types;

namespace TwitchLeecher.Gui.Interfaces
{
    public interface IDialogService
    {
        Task<MessageBoxResult> ShowMessageBox(string message, string caption, MessageBoxButton buttons, MessageBoxImage icon);

        void ShowAndLogException(Exception ex);

        void OpenInBrowser(string url);

        void ShowFolderBrowserDialog(string folder, Action<bool, string> dialogCompleteCallback);

        void ShowFileBrowserDialog(CommonFileDialogFilter filter, string folder, Action<bool, string> dialogCompleteCallback);

        void ShowUpdateInfoDialog(UpdateInfo updateInfo);

        // once per release: lastRunVersion is the version that last saved the runtime data
        void ShowWhatsNewIfUpgraded(System.Version lastRunVersion);

        void SetBusy();
    }
}