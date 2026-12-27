using System.Collections.ObjectModel;
using TwitchLeecher.Core.Enums;
using TwitchLeecher.Core.Languages;
using TwitchLeecher.Core.Models;

namespace TwitchLeecher.Gui.Interfaces
{
    // One line of the watched searches log. Kind: STARTED, PAUSED, SCHEDULED, WAITING, SKIPPED, FIRST RUN or ERROR.
    public record WatchedActivity(DateTime Time, string Kind, string Search, string Message)
    {
        public string TimeText => Time.Date == DateTime.Today ? Time.ToString("HH:mm") : DateText.Format(Time, "d MMM");

        public const string ALL_SEARCHES = "All searches";

        public string Text => SearchText + " · " + Message;

        // the log has the English name, see WatchedSearch.LogName
        private string SearchText
        {
            get
            {
                if (Search == ALL_SEARCHES)
                {
                    return Strings.Watched_AllSearches;
                }

                string[] parts = Search.Split(" · ");

                return parts.Length == 2 && Enum.TryParse(parts[1].TrimEnd('s'), out VideoType type)
                    ? parts[0] + " · " + type.GetText()
                    : Search;
            }
        }

        public string KindText => Kind switch
        {
            "STARTED" => Strings.Watched_KindStarted,
            "PAUSED" => Strings.Watched_KindPaused,
            "SCHEDULED" => Strings.Watched_KindScheduled,
            "WAITING" => Strings.Watched_KindWaiting,
            "SKIPPED" => Strings.Watched_KindSkipped,
            "FIRST RUN" => Strings.Watched_KindFirstRun,
            "ERROR" => Strings.Watched_KindError,
            _ => Kind
        };

        public bool IsSuccess => Kind == "STARTED";

        public bool IsWarning => Kind is "WAITING" or "SKIPPED";

        public bool IsError => Kind == "ERROR";
    }

    // Watched searches (code name: auto download). Settings and searches are saved to their own file
    // as soon as they change, so they are not part of the Settings page's Save/Undo.
    public interface IAutoDownloadService
    {
        // Edit on the UI thread only; every change is saved straight away.
        ObservableCollection<WatchedSearch> Searches { get; }

        bool Enabled { get; set; }

        // Minutes between checks.
        int Interval { get; set; }

        DateTime? LastCheck { get; }

        // Raised on the UI thread after a check and after Enabled, Interval or the searches change.
        event EventHandler Changed;

        // Starts the background check loop. Safe to call more than once.
        void Start();

        // Runs every active search now, even while watched searches are switched off.
        void CheckNow();

        // Adds an active search with default settings. Returns the existing one if this channel and type are already watched.
        WatchedSearch Add(string channel, VideoType videoType);

        // Newest first.
        List<WatchedActivity> ReadActivity(int max);
    }
}
