using TwitchLeecher.Core.Languages;

namespace TwitchLeecher.Core.Enums
{
    public static class EnumExtentions
    {
        public static string GetText(this DownloadState state) => state switch
        {
            DownloadState.Queued => Strings.State_Queued,
            DownloadState.Paused => Strings.State_Paused,
            DownloadState.Downloading => Strings.State_Downloading,
            DownloadState.CompletedWithWarning => Strings.State_CompletedWithWarning,
            DownloadState.Canceled => Strings.State_Canceled,
            DownloadState.Error => Strings.State_Error,
            DownloadState.Done => Strings.State_Done,
            _ => state.ToString()
        };

        public static string GetText(this VideoType type) => type switch
        {
            VideoType.Highlight => Strings.VideoType_Highlights,
            VideoType.Upload => Strings.VideoType_Uploads,
            VideoType.Clip => Strings.VideoType_Clips,
            _ => Strings.VideoType_Broadcasts
        };
    }
}
