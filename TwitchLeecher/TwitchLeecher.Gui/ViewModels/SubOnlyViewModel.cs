using System.Windows.Input;
using Avalonia.Input.Platform;
using TwitchLeecher.Core.Events;
using TwitchLeecher.Core.Languages;
using TwitchLeecher.Core.Models;
using TwitchLeecher.Gui.Interfaces;
using TwitchLeecher.Gui.Views;
using TwitchLeecher.Services.Interfaces;
using TwitchLeecher.Shared.Commands;
using TwitchLeecher.Shared.Events;

namespace TwitchLeecher.Gui.ViewModels
{
    // The app only opens Twitch and copies the script: running it in their own browser stays the user's choice.
    public class SubOnlyViewModel : ViewModelBase
    {
        private readonly IAuthListener _authListener;
        private readonly IDialogService _dialogService;
        private readonly IEventAggregator _eventAggregator;
        private readonly INavigationService _navigationService;
        private readonly MainWindow _window;

        private ICommand _openTwitchCommand;
        private ICommand _copyCommand;
        private ICommand _closeCommand;

        private string _manualScript;
        private string _copyLabel = Strings.SubOnly_CopyScript;

        public SubOnlyViewModel(IAuthListener authListener, IDialogService dialogService, IEventAggregator eventAggregator,
            INavigationService navigationService, MainWindow window)
        {
            _authListener = authListener;
            _dialogService = dialogService;
            _eventAggregator = eventAggregator;
            _navigationService = navigationService;
            _window = window;
        }

        public string ManualScript
        {
            get => _manualScript;
            private set => SetProperty(ref _manualScript, value);
        }

        // "Copied" for a moment after a click
        public string CopyLabel
        {
            get => _copyLabel;
            private set => SetProperty(ref _copyLabel, value);
        }

        public string PasteText => string.Format(Strings.SubOnly_PasteText, ConsoleKeys("J"), ConsoleKeys("K"));

        public ICommand OpenTwitchCommand => _openTwitchCommand ??= new DelegateCommand(OpenTwitch);

        public ICommand CopyCommand => _copyCommand ??= new DelegateCommand(Copy);

        public ICommand CloseCommand => _closeCommand ??= new DelegateCommand(Close);

        public override void OnBeforeShown()
        {
            _eventAggregator.GetEvent<SubOnlyAuthChangedEvent>().Subscribe(Changed);

            // The listener only accepts the token together with this one-time code.
            string code = _authListener.StartListenForToken();
            ManualScript = "let token = document.cookie.match('(^|;)\\\\s*auth-token\\\\s*=\\\\s*([^;]+)')?.pop() || ''; " +
                           $"window.location.href = 'http://localhost:9342?code={code}&sub_token=' + token;";

            base.OnBeforeShown();
        }

        public override void OnBeforeHidden()
        {
            _eventAggregator.GetEvent<SubOnlyAuthChangedEvent>().Unsubscribe(Changed);
            base.OnBeforeHidden();
        }

        protected override List<MenuCommand> BuildMenu()
        {
            List<MenuCommand> menuCommands = base.BuildMenu() ?? new List<MenuCommand>();
            menuCommands.Add(new MenuCommand(CloseCommand, Strings.DownloadLog_Back, "fa-solid fa-arrow-left"));

            return menuCommands;
        }

        private static string ConsoleKeys(string letter) =>
            OperatingSystem.IsMacOS() ? "\u2325 \u2318 " + letter : string.Format(Strings.SubOnly_ConsoleKeys, letter);

        private void OpenTwitch()
        {
            try
            {
                _dialogService.OpenInBrowser("https://www.twitch.tv");
            }
            catch (Exception ex)
            {
                _dialogService.ShowAndLogException(ex);
            }
        }

        private async void Copy()
        {
            try
            {
                if (_window.Clipboard is { } clipboard)
                {
                    await clipboard.SetTextAsync(ManualScript);
                    CopyLabel = Strings.SubOnly_Copied;
                    await Task.Delay(2000);
                    CopyLabel = Strings.SubOnly_CopyScript;
                }
            }
            catch (Exception ex)
            {
                _dialogService.ShowAndLogException(ex);
            }
        }

        private void Close()
        {
            try
            {
                _navigationService.NavigateBack();
            }
            catch (Exception ex)
            {
                _dialogService.ShowAndLogException(ex);
            }
        }

        private void Changed(bool obj)
        {
            _navigationService.NavigateBack();
        }
    }
}
