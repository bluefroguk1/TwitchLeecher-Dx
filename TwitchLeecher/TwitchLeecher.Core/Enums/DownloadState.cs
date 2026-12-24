namespace TwitchLeecher.Core.Enums
{
    public enum DownloadState
    {
        Queued,
        Paused,
        Downloading,
        CompletedWithWarning,
        Canceled,
        Error,
        Done
    }
}