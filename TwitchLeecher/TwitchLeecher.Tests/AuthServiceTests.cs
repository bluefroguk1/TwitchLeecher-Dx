using System.Reflection;
using TwitchLeecher.Core.Models;
using TwitchLeecher.Services.Interfaces;
using TwitchLeecher.Services.Services;
using TwitchLeecher.Shared.Events;

namespace TwitchLeecher.Tests;

public class AuthServiceTests
{
    private readonly FakeRuntimeData _data = new() { RuntimeData = new RuntimeData { AuthInfo = new AuthInfo { AccessToken = "saved" } } };

    private AuthService CreateService(bool? answer)
    {
        IApiService api = DispatchProxy.Create<IApiService, FakeApi>();
        ((FakeApi)(object)api).Answer = answer;
        return new AuthService(api, new EventAggregator(), _data);
    }

    [Fact]
    public async Task TwitchUnreachable_KeepsTheSavedToken()
    {
        Assert.Null(await CreateService(null).ValidateAuthentication("saved", false));
        Assert.Equal("saved", _data.RuntimeData.AuthInfo.AccessToken);
    }

    [Fact]
    public async Task TwitchUnreachable_DoesNotStoreANewToken()
    {
        Assert.Null(await CreateService(null).ValidateAuthentication("new", false));
        Assert.Equal("saved", _data.RuntimeData.AuthInfo.AccessToken);
    }

    [Fact]
    public async Task RejectedToken_IsDropped()
    {
        Assert.False(await CreateService(false).ValidateAuthentication("saved", false));
        Assert.Null(_data.RuntimeData.AuthInfo);
    }

    [Fact]
    public void RevokeSubOnly_KeepsTheLogin()
    {
        _data.RuntimeData.AuthInfo.AccessTokenSubOnly = "sub";
        CreateService(null).RevokeAuthenticationSubOnly();
        Assert.Equal("saved", _data.RuntimeData.AuthInfo.AccessToken);
        Assert.Null(_data.RuntimeData.AuthInfo.AccessTokenSubOnly);
    }

    private class FakeRuntimeData : IRuntimeDataService
    {
        public RuntimeData RuntimeData { get; set; }
        public void Save() { }
    }

    // answers only ValidateAuthentication
    public class FakeApi : DispatchProxy
    {
        public bool? Answer { get; set; }

        protected override object Invoke(MethodInfo method, object[] args) =>
            method.Name == nameof(IApiService.ValidateAuthentication) ? Answer : null;
    }
}
