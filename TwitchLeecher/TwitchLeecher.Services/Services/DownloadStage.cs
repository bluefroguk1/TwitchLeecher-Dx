namespace TwitchLeecher.Services.Services
{
    // The step a download is in, so a failure can say what went wrong and whether Resume can carry on
    internal enum DownloadStage
    {
        Start,
        VodAccess,
        TempFolder,
        Playlist,
        DiskSpace,
        Chunks,
        OutputFolder,
        Conversion,
        ConversionKeptTs,
        Joining,
        Finishing,
        Chat
    }
}
