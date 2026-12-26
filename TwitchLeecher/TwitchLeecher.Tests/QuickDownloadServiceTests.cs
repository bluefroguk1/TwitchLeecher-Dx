using TwitchLeecher.Core.Events;
using TwitchLeecher.Core.Models;
using TwitchLeecher.Services.Interfaces;
using TwitchLeecher.Services.Services;
using TwitchLeecher.Shared.Events;

namespace TwitchLeecher.Tests;

public class QuickDownloadServiceTests
{
    [Theory]
    [InlineData(false, "enable sub-only video download support")]
    [InlineData(true, "not subscribed to the channel")]
    public void SubOnlyVideo_SaysWhatToDo(bool subOnlyEnabled, string expected)
    {
        var events = new EventAggregator();
        IApiService api = ApiStub.Create(method => method == nameof(IApiService.GetVodAuthInfo)
            ? new TwitchVideoAuthInfo("token", "signature", false, true)
            : null);
        var service = new QuickDownloadService(api, new AuthService(api, events, null), null, null, null);
        events.GetEvent<SubOnlyAuthChangedEvent>().Publish(subOnlyEnabled);

        Assert.Null(service.CreateDownloadParams(TestData.Video(), out string problem));
        Assert.Contains(expected, problem);
    }
}
