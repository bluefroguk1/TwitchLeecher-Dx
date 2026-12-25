using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Input;
using TwitchLeecher.Core.Constants;
using TwitchLeecher.Core.Languages;
using TwitchLeecher.Gui.Interfaces;
using TwitchLeecher.Gui.Types;
using TwitchLeecher.Services.Interfaces;
using TwitchLeecher.Shared.Commands;

namespace TwitchLeecher.Gui.ViewModels
{
    public class AuthViewModel : ViewModelBase
    {
        #region Fields

        private readonly IDialogService _dialogService;
        private readonly IAuthListener _authListener;

        private ICommand _connectCommand;

        #endregion Fields

        #region Constructor

        public AuthViewModel(
            IDialogService dialogService,
            IAuthListener authListener)
        {
            _dialogService = dialogService;
            _authListener = authListener;
        }

        #endregion Constructor

        #region Properties

        public ICommand ConnectCommand => _connectCommand ??= new DelegateCommand(Connect);

        #endregion Properties

        #region Methods

        // Signing in happens in the user's own browser, which redirects to the localhost listener
        private async void Connect()
        {
            try
            {
                string state = _authListener.StartListenForToken();

                Process.Start(new ProcessStartInfo(Constants.AuthorizeUrl(state))
                {
                    UseShellExecute = true,
                    Verb = "open"
                });
            }
            catch (Win32Exception) when (!OperatingSystem.IsWindows())
            {
                // .NET opens links with xdg-open; when it's missing it tries to run the link itself
                await _dialogService.ShowMessageBox(Strings.Auth_NoBrowser + Environment.NewLine +
                    Strings.Auth_InstallXdgUtils,
                    Strings.Auth_SignIn, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch (Exception ex)
            {
                _dialogService.ShowAndLogException(ex);
            }
        }

        #endregion Methods
    }
}
