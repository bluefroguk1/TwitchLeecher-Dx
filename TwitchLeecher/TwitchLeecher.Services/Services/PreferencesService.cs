using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;
using TwitchLeecher.Core.Enums;
using TwitchLeecher.Core.Events;
using TwitchLeecher.Core.Models;
using TwitchLeecher.Services.Interfaces;
using TwitchLeecher.Shared.Events;
using TwitchLeecher.Shared.Extensions;
using TwitchLeecher.Shared.Helpers;
using TwitchLeecher.Shared.IO;
using TwitchLeecher.Shared.Reflection;

namespace TwitchLeecher.Services.Services
{
    internal class PreferencesService : IPreferencesService
    {
        #region Constants

        private const string CONFIG_FILE = "config.xml";

        private const string PREFERENCES_EL = "Preferences";
        private const string PREFERENCES_VERSION_ATTR = "Version";

        private const string APP_EL = "Application";

        private const string APP_THEME = "Theme";
        private const string APP_LANGUAGE_EL = "Language";
        private const string APP_CHECKFORUPDATES_EL = "CheckForUpdates";
        private const string APP_SHOWDONATIONBUTTON_EL = "ShowDonationButton";
        private const string APP_MINIMISETOTRAY_EL = "MinimiseToTray";
        private const string APP_TRAYPROMPTSHOWN_EL = "TrayPromptShown";
        private const string APP_STARTWITHOS_EL = "StartWithOs";
        private const string APP_STARTMINIMISED_EL = "StartMinimised";
        private const string APP_RESUMEONSTARTUP_EL = "ResumeOnStartup";

        private const string SEARCH_EL = "Search";
        private const string SEARCH_FAVCHANNELS_EL = "FavChannels";
        private const string SEARCH_CHANNELNAME_EL = "ChannelName";
        private const string SEARCH_VIDEOTYPE_EL = "VideoType";
        private const string SEARCH_LOADLIMITTYPE_EL = "LoadLimitType";
        private const string SEARCH_LOADLASTDAYS_EL = "LoadLastDays";
        private const string SEARCH_LOADLASTVODS_EL = "LoadLastVods";
        private const string SEARCH_SEARCHONSTARTUP_EL = "SearchOnStartup";
        private const string SEARCH_DEFAULTFAVOURITES_EL = "DefaultFavourites";

        private const string DOWNLOAD_EL = "Download";
        private const string DOWNLOAD_TEMPFOLDER_EL = "TempFolder";
        private const string DOWNLOAD_FOLDER_EL = "Folder";
        private const string DOWNLOAD_FILENAME_EL = "FileName";
        private const string DOWNLOAD_DEFAULTQUALITY_EL = "DefaultQuality";
        private const string DOWNLOAD_SUBFOLDERSFORFAV_EL = "SubfoldersForFav";
        private const string DOWNLOAD_REMOVECOMPLETED_EL = "RemoveCompleted";
        private const string DOWNLOAD_KEEPTSONFAILURE_EL = "KeepTsOnFailure";
        private const string DOWNLOAD_CHATREALTIME_EL = "ChatRealTime";
        private const string DOWNLOAD_CHATBADGES_EL = "ChatBadges";
        private const string DOWNLOAD_CHATHIGHRES_EL = "ChatHighResEmotes";
        private const string DOWNLOAD_MAXSPEED_EL = "MaxSpeed";
        private const string DOWNLOAD_DISABLECONVERSION_EL = "DisableConversion";
        private const string DOWNLOAD_QUICKDOWNLOAD_EL = "QuickDownload";
        private const string DOWNLOAD_COMPRESS_EL = "Compress";
        private const string DOWNLOAD_COMPRESSLEVEL_EL = "CompressLevel";

        private const string AUTODOWNLOAD_EL = "AutoDownload";
        private const string AUTODOWNLOAD_ENABLED_EL = "Enabled";
        private const string AUTODOWNLOAD_INTERVAL_EL = "Interval";
        private const string AUTODOWNLOAD_CHANNELS_EL = "Channels";
        private const string AUTODOWNLOAD_CLIPS_EL = "Clips";
        private const string AUTODOWNLOAD_CLIPMINVIEWS_EL = "ClipMinViews";

        private const string MISC_EL = "Misc";
        private const string MISC_USEEXTERNALPLAYER_EL = "UseExternalPlayer";
        private const string MISC_EXTERNALPLAYER_EL = "ExternalPlayer";

        private const string MAX_CONNECTIONS_EL = "MaxConnections";

        #endregion Constants

        #region Fields

        private readonly IFolderService _folderService;
        private readonly IEventAggregator _eventAggregator;

        private Preferences _currentPreferences;
        private readonly Version _tlVersion;

        private readonly object _commandLockObject;

        #endregion Fields

        #region Constructors

        public PreferencesService(IFolderService folderService, IEventAggregator eventAggregator)
        {
            _folderService = folderService;
            _eventAggregator = eventAggregator;

            _tlVersion = AssemblyUtil.Get.GetAssemblyVersion().Trim();
            _commandLockObject = new object();
        }

        #endregion Constructors

        #region Properties

        public Preferences CurrentPreferences
        {
            get
            {
                if (_currentPreferences == null)
                {
                    _currentPreferences = Load();
                }

                return _currentPreferences;
            }
        }

        public IEnumerable<string> AvailableThemes => new[] { "Original", "New", "Coyote" };

        // one per Languages/Strings.<code>.resx, plus English
        public IEnumerable<string> AvailableLanguages => new[] { "en", "de", "es", "fr", "pt-BR" };

        #endregion Properties

        #region Methods

        public void Save(Preferences preferences)
        {
            lock (_commandLockObject)
            {
                XDocument doc = new XDocument(new XDeclaration("1.0", "UTF-8", null));

                XElement preferencesEl = new XElement(PREFERENCES_EL);
                preferencesEl.Add(new XAttribute(PREFERENCES_VERSION_ATTR, _tlVersion));
                doc.Add(preferencesEl);

                XElement appEl = new XElement(APP_EL);
                preferencesEl.Add(appEl);

                XElement searchEl = new XElement(SEARCH_EL);
                preferencesEl.Add(searchEl);

                XElement downloadEl = new XElement(DOWNLOAD_EL);
                preferencesEl.Add(downloadEl);

                XElement miscEl = new XElement(MISC_EL);
                preferencesEl.Add(miscEl);

                XElement autoDownloadEl = new XElement(AUTODOWNLOAD_EL);
                preferencesEl.Add(autoDownloadEl);

                // Application
                XElement appCheckForUpdatesEl = new XElement(APP_CHECKFORUPDATES_EL);
                appCheckForUpdatesEl.SetValue(preferences.AppCheckForUpdates);
                appEl.Add(appCheckForUpdatesEl);

                XElement themeEl = new XElement(APP_THEME);
                themeEl.SetValue(preferences.Theme);
                appEl.Add(themeEl);

                // empty = the system's language; saved too, because without the element it is English
                appEl.Add(new XElement(APP_LANGUAGE_EL, preferences.Language));

                XElement appShowDonationButtonEl = new XElement(APP_SHOWDONATIONBUTTON_EL);
                appShowDonationButtonEl.SetValue(preferences.AppShowDonationButton);
                appEl.Add(appShowDonationButtonEl);

                XElement appMinimiseToTrayEl = new XElement(APP_MINIMISETOTRAY_EL);
                appMinimiseToTrayEl.SetValue(preferences.AppMinimiseToTray);
                appEl.Add(appMinimiseToTrayEl);

                XElement appTrayPromptShownEl = new XElement(APP_TRAYPROMPTSHOWN_EL);
                appTrayPromptShownEl.SetValue(preferences.AppTrayPromptShown);
                appEl.Add(appTrayPromptShownEl);

                XElement appStartWithOsEl = new XElement(APP_STARTWITHOS_EL);
                appStartWithOsEl.SetValue(preferences.AppStartWithOs);
                appEl.Add(appStartWithOsEl);

                XElement appStartMinimisedEl = new XElement(APP_STARTMINIMISED_EL);
                appStartMinimisedEl.SetValue(preferences.AppStartMinimised);
                appEl.Add(appStartMinimisedEl);

                XElement appResumeOnStartupEl = new XElement(APP_RESUMEONSTARTUP_EL);
                appResumeOnStartupEl.SetValue(preferences.AppResumeOnStartup);
                appEl.Add(appResumeOnStartupEl);

                // Search
                RangeObservableCollection<string> favChannels = preferences.SearchFavouriteChannels;

                if (favChannels != null && favChannels.Count > 0)
                {
                    XElement favChannelsEl = new XElement(SEARCH_FAVCHANNELS_EL);
                    favChannelsEl.SetValue(string.Join(";", preferences.SearchFavouriteChannels));
                    searchEl.Add(favChannelsEl);
                }

                if (!string.IsNullOrWhiteSpace(preferences.SearchChannelName))
                {
                    XElement searchChannelNameEl = new XElement(SEARCH_CHANNELNAME_EL);
                    searchChannelNameEl.SetValue(preferences.SearchChannelName);
                    searchEl.Add(searchChannelNameEl);
                }

                XElement searchVideoTypeEl = new XElement(SEARCH_VIDEOTYPE_EL);
                searchVideoTypeEl.SetValue(preferences.SearchVideoType);
                searchEl.Add(searchVideoTypeEl);

                XElement searchLoadLimitTypeEl = new XElement(SEARCH_LOADLIMITTYPE_EL);
                searchLoadLimitTypeEl.SetValue(preferences.SearchLoadLimitType);
                searchEl.Add(searchLoadLimitTypeEl);

                XElement searchLoadLastDaysEl = new XElement(SEARCH_LOADLASTDAYS_EL);
                searchLoadLastDaysEl.SetValue(preferences.SearchLoadLastDays);
                searchEl.Add(searchLoadLastDaysEl);

                XElement searchLoadLastVodsEl = new XElement(SEARCH_LOADLASTVODS_EL);
                searchLoadLastVodsEl.SetValue(preferences.SearchLoadLastVods);
                searchEl.Add(searchLoadLastVodsEl);

                XElement searchOnStartupEl = new XElement(SEARCH_SEARCHONSTARTUP_EL);
                searchOnStartupEl.SetValue(preferences.SearchOnStartup);
                searchEl.Add(searchOnStartupEl);

                XElement searchDefaultFavouritesEl = new XElement(SEARCH_DEFAULTFAVOURITES_EL);
                searchDefaultFavouritesEl.SetValue(preferences.SearchDefaultFavourites);
                searchEl.Add(searchDefaultFavouritesEl);

                // Download
                if (!string.IsNullOrWhiteSpace(preferences.DownloadTempFolder))
                {
                    XElement downloadTempFolderEl = new XElement(DOWNLOAD_TEMPFOLDER_EL);
                    downloadTempFolderEl.SetValue(preferences.DownloadTempFolder);
                    downloadEl.Add(downloadTempFolderEl);
                }

                if (!string.IsNullOrWhiteSpace(preferences.DownloadFolder))
                {
                    XElement downloadFolderEl = new XElement(DOWNLOAD_FOLDER_EL);
                    downloadFolderEl.SetValue(preferences.DownloadFolder);
                    downloadEl.Add(downloadFolderEl);
                }

                if (!string.IsNullOrWhiteSpace(preferences.DownloadFileName))
                {
                    XElement downloadFileNameEl = new XElement(DOWNLOAD_FILENAME_EL);
                    downloadFileNameEl.SetValue(preferences.DownloadFileName);
                    downloadEl.Add(downloadFileNameEl);
                }

                XElement downloadDefaultQualityEl = new XElement(DOWNLOAD_DEFAULTQUALITY_EL);
                downloadDefaultQualityEl.SetValue(preferences.DownloadDefaultQuality.VerticalResolution);
                downloadEl.Add(downloadDefaultQualityEl);

                XElement downloadSubfoldersForChannelsEl = new XElement(DOWNLOAD_SUBFOLDERSFORFAV_EL);
                downloadSubfoldersForChannelsEl.SetValue(preferences.DownloadSubfoldersForChannels);
                downloadEl.Add(downloadSubfoldersForChannelsEl);

                XElement downloadRemoveCompletedEl = new XElement(DOWNLOAD_REMOVECOMPLETED_EL);
                downloadRemoveCompletedEl.SetValue(preferences.DownloadRemoveCompleted);
                downloadEl.Add(downloadRemoveCompletedEl);

                XElement downloadKeepTsOnFailureEl = new XElement(DOWNLOAD_KEEPTSONFAILURE_EL);
                downloadKeepTsOnFailureEl.SetValue(preferences.DownloadKeepTsOnFailure);
                downloadEl.Add(downloadKeepTsOnFailureEl);

                XElement downloadChatRealTimeEl = new XElement(DOWNLOAD_CHATREALTIME_EL);
                downloadChatRealTimeEl.SetValue(preferences.DownloadChatRealTime);
                downloadEl.Add(downloadChatRealTimeEl);

                XElement downloadChatBadgesEl = new XElement(DOWNLOAD_CHATBADGES_EL);
                downloadChatBadgesEl.SetValue(preferences.DownloadChatBadges);
                downloadEl.Add(downloadChatBadgesEl);

                XElement downloadChatHighResEl = new XElement(DOWNLOAD_CHATHIGHRES_EL);
                downloadChatHighResEl.SetValue(preferences.DownloadChatHighResEmotes);
                downloadEl.Add(downloadChatHighResEl);

                XElement downloadMaxSpeedEl = new XElement(DOWNLOAD_MAXSPEED_EL);
                downloadMaxSpeedEl.SetValue(preferences.DownloadMaxSpeed);
                downloadEl.Add(downloadMaxSpeedEl);

                XElement downloadDisableConversionEl = new XElement(DOWNLOAD_DISABLECONVERSION_EL);
                downloadDisableConversionEl.SetValue(preferences.DownloadDisableConversion);
                downloadEl.Add(downloadDisableConversionEl);

                XElement downloadQuickDownloadEl = new XElement(DOWNLOAD_QUICKDOWNLOAD_EL);
                downloadQuickDownloadEl.SetValue(preferences.DownloadQuickDownload);
                downloadEl.Add(downloadQuickDownloadEl);

                downloadEl.Add(new XElement("ScheduleEnabled", preferences.ScheduleEnabled));
                downloadEl.Add(new XElement("ScheduleStartHour", preferences.ScheduleStartHour));
                downloadEl.Add(new XElement("ScheduleEndHour", preferences.ScheduleEndHour));
                downloadEl.Add(new XElement("ScheduleIncludePaused", preferences.ScheduleIncludePaused));
                downloadEl.Add(new XElement("SchedulePauseAtEnd", preferences.SchedulePauseAtEnd));

                // Auto download
                autoDownloadEl.Add(new XElement(AUTODOWNLOAD_ENABLED_EL, preferences.AutoDownloadEnabled));
                autoDownloadEl.Add(new XElement(AUTODOWNLOAD_INTERVAL_EL, preferences.AutoDownloadInterval));
                autoDownloadEl.Add(new XElement(AUTODOWNLOAD_CHANNELS_EL, preferences.AutoDownloadChannels ?? string.Empty));
                autoDownloadEl.Add(new XElement(AUTODOWNLOAD_CLIPS_EL, preferences.AutoDownloadClips));
                autoDownloadEl.Add(new XElement(AUTODOWNLOAD_CLIPMINVIEWS_EL, preferences.AutoDownloadClipMinViews));

                XElement downloadCompressEl = new XElement(DOWNLOAD_COMPRESS_EL);
                downloadCompressEl.SetValue(preferences.DownloadCompress);
                downloadEl.Add(downloadCompressEl);

                XElement downloadCompressLevelEl = new XElement(DOWNLOAD_COMPRESSLEVEL_EL);
                downloadCompressLevelEl.SetValue(preferences.DownloadCompressLevel);
                downloadEl.Add(downloadCompressLevelEl);

                downloadEl.Add(new XElement("CompressEncoder", preferences.DownloadCompressEncoder));

                // Miscellanious
                XElement miscUseExternalPlayerEl = new XElement(MISC_USEEXTERNALPLAYER_EL);
                miscUseExternalPlayerEl.SetValue(preferences.MiscUseExternalPlayer);
                miscEl.Add(miscUseExternalPlayerEl);

                if (!string.IsNullOrWhiteSpace(preferences.MiscExternalPlayer))
                {
                    XElement miscExternalPlayerEl = new XElement(MISC_EXTERNALPLAYER_EL);
                    miscExternalPlayerEl.SetValue(preferences.MiscExternalPlayer);
                    miscEl.Add(miscExternalPlayerEl);
                }

                var maxConnectionEl = new XElement(MAX_CONNECTIONS_EL);
                maxConnectionEl.SetValue(preferences.MaxConnectionCount);
                preferencesEl.Add(maxConnectionEl);

                string appDataFolder = _folderService.GetAppDataFolder();

                FileSystem.CreateDirectory(appDataFolder);

                string configFile = Path.Combine(appDataFolder, CONFIG_FILE);

                FileSystem.WriteFile(configFile, doc.Save);

                _currentPreferences = preferences;

                _eventAggregator.GetEvent<PreferencesSavedEvent>().Publish();
            }
        }

        private Preferences Load()
        {
            lock (_commandLockObject)
            {
                string configFile = Path.Combine(_folderService.GetAppDataFolder(), CONFIG_FILE);

                Preferences preferences = CreateDefault();

                if (!File.Exists(configFile))
                {
                    return preferences;
                }

                XElement preferencesEl;

                try
                {
                    preferencesEl = XDocument.Load(configFile).Root;
                }
                catch (XmlException)
                {
                    // damaged: start with the defaults, and keep the file because the next save would replace it
                    File.Copy(configFile, configFile + ".bak", true);
                    return preferences;
                }

                preferences.Version = Version.TryParse(preferencesEl.Attribute(PREFERENCES_VERSION_ATTR)?.Value, out Version prefVersion)
                    ? prefVersion
                    : new Version(1, 0);

                Read(preferencesEl, MAX_CONNECTIONS_EL, el => preferences.MaxConnectionCount = el.GetValueAsInt());

                XElement appEl = preferencesEl.Element(APP_EL);
                Read(appEl, APP_CHECKFORUPDATES_EL, el => preferences.AppCheckForUpdates = el.GetValueAsBool());
                Read(appEl, APP_SHOWDONATIONBUTTON_EL, el => preferences.AppShowDonationButton = el.GetValueAsBool());
                Read(appEl, APP_MINIMISETOTRAY_EL, el => preferences.AppMinimiseToTray = el.GetValueAsBool());
                Read(appEl, APP_TRAYPROMPTSHOWN_EL, el => preferences.AppTrayPromptShown = el.GetValueAsBool());
                Read(appEl, APP_STARTWITHOS_EL, el => preferences.AppStartWithOs = el.GetValueAsBool());
                Read(appEl, APP_STARTMINIMISED_EL, el => preferences.AppStartMinimised = el.GetValueAsBool());
                Read(appEl, APP_RESUMEONSTARTUP_EL, el => preferences.AppResumeOnStartup = el.GetValueAsBool());
                Read(appEl, APP_THEME, el =>
                {
                    string theme = el.GetValueAsString();

                    if (AvailableThemes.Contains(theme))
                    {
                        preferences.Theme = theme;
                    }
                });
                Read(appEl, APP_LANGUAGE_EL, el =>
                {
                    string language = el.Value;

                    if (language.Length == 0 || AvailableLanguages.Contains(language))
                    {
                        preferences.Language = language;
                    }
                });

                XElement searchEl = preferencesEl.Element(SEARCH_EL);
                Read(searchEl, SEARCH_FAVCHANNELS_EL, el => preferences.SearchFavouriteChannels.AddRange(
                    el.GetValueAsString().Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)));
                Read(searchEl, SEARCH_CHANNELNAME_EL, el => preferences.SearchChannelName = el.GetValueAsString());
                Read(searchEl, SEARCH_VIDEOTYPE_EL, el => preferences.SearchVideoType = el.GetValueAsEnum<VideoType>());
                Read(searchEl, SEARCH_LOADLIMITTYPE_EL, el => preferences.SearchLoadLimitType = el.GetValueAsEnum<LoadLimitType>());
                Read(searchEl, SEARCH_LOADLASTDAYS_EL, el => preferences.SearchLoadLastDays = el.GetValueAsInt());
                Read(searchEl, SEARCH_LOADLASTVODS_EL, el => preferences.SearchLoadLastVods = el.GetValueAsInt());
                Read(searchEl, SEARCH_SEARCHONSTARTUP_EL, el => preferences.SearchOnStartup = el.GetValueAsBool());
                Read(searchEl, SEARCH_DEFAULTFAVOURITES_EL, el => preferences.SearchDefaultFavourites = el.GetValueAsBool());

                XElement downloadEl = preferencesEl.Element(DOWNLOAD_EL);
                Read(downloadEl, DOWNLOAD_FILENAME_EL, el =>
                {
                    // older versions used other wildcards
                    if (preferences.Version.Pad() >= new Version(2, 0, 0, 0))
                    {
                        preferences.DownloadFileName = el.GetValueAsString();
                    }
                });
                Read(downloadEl, DOWNLOAD_DEFAULTQUALITY_EL, el => preferences.DownloadDefaultQuality =
                    Preferences.DefaultQualities.First(q => q.VerticalResolution == el.GetValueAsInt()));
                Read(downloadEl, DOWNLOAD_TEMPFOLDER_EL, el => preferences.DownloadTempFolder = el.GetValueAsString());
                Read(downloadEl, DOWNLOAD_FOLDER_EL, el => preferences.DownloadFolder = el.GetValueAsString());
                Read(downloadEl, DOWNLOAD_SUBFOLDERSFORFAV_EL, el => preferences.DownloadSubfoldersForChannels = el.GetValueAsBool());
                Read(downloadEl, DOWNLOAD_KEEPTSONFAILURE_EL, el => preferences.DownloadKeepTsOnFailure = el.GetValueAsBool());
                Read(downloadEl, DOWNLOAD_CHATREALTIME_EL, el => preferences.DownloadChatRealTime = el.GetValueAsBool());
                Read(downloadEl, DOWNLOAD_CHATBADGES_EL, el => preferences.DownloadChatBadges = el.GetValueAsBool());
                Read(downloadEl, DOWNLOAD_CHATHIGHRES_EL, el => preferences.DownloadChatHighResEmotes = el.GetValueAsBool());
                Read(downloadEl, DOWNLOAD_MAXSPEED_EL, el => preferences.DownloadMaxSpeed = Math.Max(0, el.GetValueAsInt()));
                Read(downloadEl, DOWNLOAD_REMOVECOMPLETED_EL, el => preferences.DownloadRemoveCompleted = el.GetValueAsBool());
                Read(downloadEl, DOWNLOAD_DISABLECONVERSION_EL, el => preferences.DownloadDisableConversion = el.GetValueAsBool());
                Read(downloadEl, "ScheduleEnabled", el => preferences.ScheduleEnabled = el.GetValueAsBool());
                Read(downloadEl, "ScheduleStartHour", el => preferences.ScheduleStartHour = el.GetValueAsInt());
                Read(downloadEl, "ScheduleEndHour", el => preferences.ScheduleEndHour = el.GetValueAsInt());
                Read(downloadEl, "ScheduleIncludePaused", el => preferences.ScheduleIncludePaused = el.GetValueAsBool());
                Read(downloadEl, "SchedulePauseAtEnd", el => preferences.SchedulePauseAtEnd = el.GetValueAsBool());
                Read(downloadEl, DOWNLOAD_QUICKDOWNLOAD_EL, el => preferences.DownloadQuickDownload = el.GetValueAsBool());
                Read(downloadEl, DOWNLOAD_COMPRESS_EL, el => preferences.DownloadCompress = el.GetValueAsBool());
                Read(downloadEl, "CompressEncoder", el => preferences.DownloadCompressEncoder = el.GetValueAsEnum<CompressionEncoder>());
                Read(downloadEl, DOWNLOAD_COMPRESSLEVEL_EL, el => preferences.DownloadCompressLevel = el.GetValueAsEnum<CompressionLevel>());

                XElement autoDownloadEl = preferencesEl.Element(AUTODOWNLOAD_EL);
                Read(autoDownloadEl, AUTODOWNLOAD_ENABLED_EL, el => preferences.AutoDownloadEnabled = el.GetValueAsBool());
                Read(autoDownloadEl, AUTODOWNLOAD_INTERVAL_EL, el => preferences.AutoDownloadInterval = el.GetValueAsInt());
                Read(autoDownloadEl, AUTODOWNLOAD_CHANNELS_EL, el => preferences.AutoDownloadChannels = el.GetValueAsString());
                Read(autoDownloadEl, AUTODOWNLOAD_CLIPS_EL, el => preferences.AutoDownloadClips = el.GetValueAsBool());
                Read(autoDownloadEl, AUTODOWNLOAD_CLIPMINVIEWS_EL, el => preferences.AutoDownloadClipMinViews = el.GetValueAsInt());

                XElement miscEl = preferencesEl.Element(MISC_EL);
                Read(miscEl, MISC_USEEXTERNALPLAYER_EL, el => preferences.MiscUseExternalPlayer = el.GetValueAsBool());
                Read(miscEl, MISC_EXTERNALPLAYER_EL, el => preferences.MiscExternalPlayer = el.GetValueAsString());

                return preferences;
            }
        }

        // One value on its own, so a missing or bad one keeps its default and the others still load.
        private static void Read(XElement parent, string name, Action<XElement> set)
        {
            XElement el = parent?.Element(name);

            if (el == null)
            {
                return;
            }

            try
            {
                set(el);
            }
            catch
            {
                // bad value in the config file, keep the default
            }
        }

        public Preferences CreateDefault()
        {
            Preferences preferences = new Preferences()
            {
                Version = _tlVersion,
                AppCheckForUpdates = true,
                AppShowDonationButton = true,
                AppMinimiseToTray = false,
                AppTrayPromptShown = false,
                AppStartWithOs = false,
                AppStartMinimised = false,
                AppResumeOnStartup = false,
                SearchChannelName = null,
                SearchVideoType = VideoType.Broadcast,
                SearchLoadLimitType = LoadLimitType.Timespan,
                SearchLoadLastDays = 10,
                SearchLoadLastVods = 10,
                SearchOnStartup = false,
                SearchDefaultFavourites = false,
                DownloadTempFolder = _folderService.GetTempFolder(),
                DownloadFolder = _folderService.GetDownloadFolder(),
                DownloadFileName = FilenameWildcards.YEAR + FilenameWildcards.MONTH + FilenameWildcards.DAY + "_" +
                                   FilenameWildcards.CHANNEL + "_" + FilenameWildcards.ID,
                DownloadDefaultQuality = Preferences.DefaultQualities.First(),
                DownloadRemoveCompleted = false,
                DownloadKeepTsOnFailure = true,
                DownloadChatBadges = true,
                DownloadChatHighResEmotes = false,
                DownloadDisableConversion = false,
                DownloadQuickDownload = false,
                ScheduleEnabled = false,
                ScheduleStartHour = 1,
                ScheduleEndHour = 7,
                ScheduleIncludePaused = true,
                SchedulePauseAtEnd = true,
                AutoDownloadEnabled = false,
                AutoDownloadInterval = 15,
                AutoDownloadChannels = null,
                AutoDownloadClips = false,
                AutoDownloadClipMinViews = 100,
                DownloadCompress = false,
                DownloadCompressLevel = CompressionLevel.Balanced,
                DownloadCompressEncoder = CompressionEncoder.Auto,
                MiscUseExternalPlayer = false,
                MiscExternalPlayer = null,
                MaxConnectionCount = 10,
                Theme = "New"
            };

            return preferences;
        }

        #endregion Methods
    }
}