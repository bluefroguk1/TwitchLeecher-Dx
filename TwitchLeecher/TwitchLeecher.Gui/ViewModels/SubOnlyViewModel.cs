using TwitchLeecher.Core.Events;
using TwitchLeecher.Gui.Interfaces;
using TwitchLeecher.Services.Interfaces;
using TwitchLeecher.Shared.Events;

namespace TwitchLeecher.Gui.ViewModels
{
    public class SubOnlyViewModel : ViewModelBase
    {
        private readonly IAuthListener _authListener;
        private readonly IEventAggregator _eventAggregator;
        private readonly INavigationService _navigationService;

        private string _manualScript;

        public SubOnlyViewModel(IAuthListener authListener, IEventAggregator eventAggregator, INavigationService navigationService)
        {
            _authListener = authListener;
            _eventAggregator = eventAggregator;
            _navigationService = navigationService;
        }

        public string ManualScript
        {
            get => _manualScript;
            private set => SetProperty(ref _manualScript, value);
        }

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

        private void Changed(bool obj)
        {
            _navigationService.NavigateBack();
        }
    }
}
