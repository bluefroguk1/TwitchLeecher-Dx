using TwitchLeecher.Services.Services;

namespace TwitchLeecher.Tests;

public class ProcessingServiceTests
{
    // macOS shows no thumbnail for H.265 without this tag, and ffmpeg fails when another codec gets it
    [Theory]
    [InlineData("hvc1.1.6.L153.B0,mp4a.40.2", true)]
    [InlineData("hev1.1.6.L153.B0,mp4a.40.2", true)]
    [InlineData("libx265", true)]
    [InlineData("hevc_nvenc", true)]
    [InlineData("avc1.64002A,mp4a.40.2", false)]
    [InlineData("av01.0.09M.08,mp4a.40.2", false)]
    [InlineData("libx264", false)]
    [InlineData("h264_qsv", false)]
    [InlineData(null, false)]
    public void OnlyH265_GetsTheTagForMacOs(string codec, bool tagged)
    {
        Assert.Equal(tagged ? ["-tag:v", "hvc1"] : [], ProcessingService.VideoTagArgs(codec));
    }
}
