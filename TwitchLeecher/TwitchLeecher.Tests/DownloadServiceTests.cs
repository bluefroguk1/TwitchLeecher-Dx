using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using TwitchLeecher.Core.Enums;
using TwitchLeecher.Core.Models;
using TwitchLeecher.Services.Interfaces;
using TwitchLeecher.Services.Services;
using TwitchLeecher.Shared.Events;

namespace TwitchLeecher.Tests;

public class DownloadServiceTests
{
    [Theory]
    [InlineData(0, true, false, 100, 0)] // the finished file takes the place of the chunks
    [InlineData(30, true, false, 70, 0)] // resumed
    [InlineData(0, true, true, 100, 100)] // cropped start: joined file and finished file at the same time
    [InlineData(0, false, false, 100, 100)] // two drives
    [InlineData(120, true, false, 0, 0)]
    public void SpaceNeeded(long kept, bool sameDrive, bool convertsJoinedFile, long temp, long output) =>
        Assert.Equal((temp, output), DownloadService.SpaceNeeded(100, kept, sameDrive, convertsJoinedFile));

    // the video is far bigger than any drive, so the free-space check always fails
    [Theory]
    [InlineData(true, DownloadState.Paused)]
    [InlineData(false, DownloadState.Error)]
    public void NotEnoughSpace_KeepsTheChunksOfAResumedDownload(bool resumed, DownloadState expected)
    {
        var folders = new TestFolders();
        SynchronizationContext before = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
        using var twitch = new HttpListener();
        string address = "http://127.0.0.1:" + FreePort() + "/";
        twitch.Prefixes.Add(address);
        twitch.Start();
        _ = AnswerWithAPlaylist(twitch);

        try
        {
            var quality = new TwitchVideoQuality("chunked", "1080p60", "1920x1080", null, 1_000_000_000_000_000);
            IApiService api = ApiStub.Create(method => method switch
            {
                nameof(IApiService.GetVodAuthInfo) => new TwitchVideoAuthInfo("token", "signature", true, false),
                nameof(IApiService.GetPlaylistInfo) =>
                    new Dictionary<TwitchVideoQuality, string> { [quality] = address + "index.m3u8" },
                _ => null
            });
            var events = new EventAggregator();
            var preferences = new PreferencesService(folders, events);
            using var service = new DownloadService(api, preferences, DispatchProxy.Create<IProcessingService, NoProcessing>(), events);

            service.Enqueue(new DownloadParameters(TestData.Video(), [quality], quality, folders.GetDownloadFolder(), "video.mp4", false), true);
            TwitchVideoDownload download = service.Downloads.Single();
            string tempDir = Path.Combine(preferences.CurrentPreferences.DownloadTempFolder, download.Id);
            string chunk = Path.Combine(tempDir, "0.ts");

            if (resumed)
            {
                Directory.CreateDirectory(tempDir);
                File.WriteAllText(chunk, "downloaded before the pause");
            }

            service.Resume(download.Id);
            Assert.True(SpinWait.SpinUntil(() => download.FailureReason != null && download.DownloadState != DownloadState.Downloading,
                TimeSpan.FromSeconds(30)), "the download did not stop");

            Assert.Equal("Not enough disk space", download.FailureReason);
            Assert.Equal(expected, download.DownloadState);
            Assert.Equal(resumed, File.Exists(chunk));
            Assert.Contains("Not enough disk space", download.DetailLine);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(before);
            Directory.Delete(folders.GetAppDataFolder(), true);
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task AnswerWithAPlaylist(HttpListener twitch)
    {
        HttpListenerContext request = await twitch.GetContextAsync();
        request.Response.Close(Encoding.UTF8.GetBytes("#EXTM3U\n#EXT-X-VERSION:3\n#EXTINF:10.000,\n0.ts\n#EXT-X-ENDLIST\n"), true);
    }

    public class NoProcessing : DispatchProxy
    {
        protected override object Invoke(MethodInfo method, object[] args) => null;
    }
}
