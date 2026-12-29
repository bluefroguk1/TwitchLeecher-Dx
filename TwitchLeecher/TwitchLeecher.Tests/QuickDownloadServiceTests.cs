using TwitchLeecher.Core.Events;
using TwitchLeecher.Core.Models;
using TwitchLeecher.Services.Interfaces;
using TwitchLeecher.Services.Services;
using TwitchLeecher.Shared.Events;

namespace TwitchLeecher.Tests;

public class QuickDownloadServiceTests
{
    [Theory]
    [InlineData(false, "Set up sub-only downloads")]
    [InlineData(true, "subscribed to this channel")]
    public void SubOnlyVideo_SaysWhatToDo(bool subOnlyEnabled, string expected)
    {
        var events = new EventAggregator();
        IApiService api = Stub.For<IApiService>((method, _) => method == nameof(IApiService.GetVodAuthInfo)
            ? new TwitchVideoAuthInfo("token", "signature", false, true)
            : null);
        var service = new QuickDownloadService(api, new AuthService(api, events, null), null, null, null);
        events.GetEvent<SubOnlyAuthChangedEvent>().Publish(subOnlyEnabled);

        Assert.Null(service.CreateDownloadParams(TestData.Video(), out string problem));
        Assert.Contains(expected, problem);
    }
}
