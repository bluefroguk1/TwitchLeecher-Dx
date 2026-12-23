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

        // false when the system has no web view: signing in then uses the browser
        bool CanSignInInApp { get; }

        /// <summary>
        /// Shows the in-app Twitch sign-in. Returns null when this system has no web view,
        /// so the caller can fall back to the browser.
        /// </summary>
        Task<TwitchSignInResult> ShowTwitchSignIn(bool signIn, bool subOnly);
    }
}