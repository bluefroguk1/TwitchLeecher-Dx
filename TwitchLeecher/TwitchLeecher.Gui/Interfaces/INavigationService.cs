using TwitchLeecher.Core.Models;

namespace TwitchLeecher.Gui.Interfaces
{
    public interface INavigationService
    {
        void ShowAuth();

        void ShowSearch();

        void ShowDownload(DownloadParameters downloadParams);

        void ShowDownloads();

        void ShowPreferences();

        // Settings, scrolled to the Watched searches section.
        void ShowWatchedSearches();

        void ShowInfo();

        void ShowLog(TwitchVideoDownload download);

        void NavigateBack();
        void ShowAuthSubOnly();
    }
}