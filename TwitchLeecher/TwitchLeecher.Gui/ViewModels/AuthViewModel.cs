using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Input;
using TwitchLeecher.Core.Constants;
using TwitchLeecher.Core.Events;
using TwitchLeecher.Core.Languages;
using TwitchLeecher.Gui.Interfaces;
using TwitchLeecher.Gui.Types;
using TwitchLeecher.Services.Interfaces;
using TwitchLeecher.Shared.Commands;
using TwitchLeecher.Shared.Events;

namespace TwitchLeecher.Gui.ViewModels
{
    public class AuthViewModel : ViewModelBase
    {
        #region Fields

        private readonly IDialogService _dialogService;
        private readonly IAuthListener _authListener;
        private readonly IAuthService _authService;
        private readonly IEventAggregator _eventAggregator;

        private ICommand _connectCommand;

        #endregion Fields

        #region Constructor

        public AuthViewModel(
            IDialogService dialogService,
            IAuthListener authListener,
            IAuthService authService,
            IEventAggregator eventAggregator)
        {
            _dialogService = dialogService;
            _authListener = authListener;
            _authService = authService;
            _eventAggregator = eventAggregator;
        }

        #endregion Constructor

        #region Properties

        public ICommand ConnectCommand => _connectCommand ??= new DelegateCommand(Connect);

        #endregion Properties

        #region Methods

        private async void Connect()
        {
            try
            {
                TwitchSignInResult result = await _dialogService.ShowTwitchSignIn(true, true);

                if (result == null)
                {
                    await ConnectInBrowser();
                    return;
                }

                if (result.AccessToken == null)
                {
                    // Window closed before signing in
                    return;
                }

                if (await _authService.ValidateAuthentication(result.AccessToken, false) != true)
                {
                    await _dialogService.ShowMessageBox(Strings.Auth_NotValidated,
                        Strings.Auth_LoginError, MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                // sub-only access is always set up at sign-in, so the user never has to ask for it
                if (result.SubOnlyToken == null || await _authService.ValidateAuthentication(result.SubOnlyToken, true) != true)
                {
                    await _dialogService.ShowMessageBox(
                        Strings.Auth_SubOnlyNotEnabled,
                        Strings.Auth_SubOnly, MessageBoxButton.OK, MessageBoxImage.Warning);
                }

                _eventAggregator.GetEvent<AuthResultEvent>().Publish(true);
            }
            catch (Exception ex)
            {
                _dialogService.ShowAndLogException(ex);
            }
        }

        // Fallback for systems without a web view: the user's browser redirects to the localhost listener.
        // Sub-only is then a separate step: MainWindowVM opens its page after the sign-in.
        private async Task ConnectInBrowser()
        {
            string state = _authListener.StartListenForToken();

            try
            {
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
                    Strings.Auth_InstallWebView,
                    Strings.Auth_SignIn, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        #endregion Methods
    }
}
