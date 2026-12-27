using System.Collections;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using TwitchLeecher.Core.Enums;
using TwitchLeecher.Core.Languages;
using TwitchLeecher.Core.Models;
using TwitchLeecher.Services.Interfaces;
using TwitchLeecher.Services.Services;
using TwitchLeecher.Shared.Events;

namespace TwitchLeecher.Tests;

// some tests change the language, which is one setting for the whole app: they run after all other tests
[CollectionDefinition("Languages", DisableParallelization = true)]
public class LanguagesCollection;

[Collection("Languages")]
public class LanguageTests
{
    public static TheoryData<string> Languages
    {
        get
        {
            var folders = new TestFolders();

            try
            {
                var languages = new TheoryData<string>();

                foreach (string language in new PreferencesService(folders, new EventAggregator()).AvailableLanguages)
                {
                    languages.Add(language);
                }

                return languages;
            }
            finally
            {
                Directory.Delete(folders.GetAppDataFolder(), true);
            }
        }
    }

    private static T In<T>(string language, Func<T> action)
    {
        CultureInfo before = Strings.Culture;
        Strings.Culture = new CultureInfo(language);

        try
        {
            return action();
        }
        finally
        {
            Strings.Culture = before;
        }
    }

    private static Dictionary<string, string> Texts(string culture) =>
        Strings.ResourceManager.GetResourceSet(new CultureInfo(culture == "en" ? "" : culture), true, false)
            .Cast<DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string)e.Value);

    private static string Placeholders(string text) =>
        string.Join(" ", Regex.Matches(text, @"\{\d+").Select(m => m.Value).Distinct().Order());

    [Fact]
    public void MonthNames_FollowTheAppLanguage()
    {
        CultureInfo before = Strings.Culture;
        Strings.Culture = new CultureInfo("de");

        try
        {
            Assert.Equal("5 März", DateText.Format(new DateTime(2026, 3, 5), "d MMMM"));
        }
        finally
        {
            Strings.Culture = before;
        }
    }

    // other tests compare English texts, whatever language the computer has
    [ModuleInitializer]
    internal static void UseEnglish() => Strings.Culture = CultureInfo.InvariantCulture;

    // names, addresses and samples that are the same in every language
    private static readonly string[] SameInEveryLanguage =
    [
        "Twitch Leecher", "Twitch Leecher DX", "Dominik \"Franiac\" Rebitzer", "Manuel \"Brainy\" Schneider",
        "tl download <video link> --quality 1080p60", "somestreamer", "Speedrun practice", "1920x1080", "PM"
    ];

    private static IEnumerable<string> SourceFiles(string pattern)
    {
        DirectoryInfo folder = new DirectoryInfo(AppContext.BaseDirectory);

        while (!Directory.Exists(Path.Combine(folder.FullName, "TwitchLeecher.Gui")))
        {
            folder = folder.Parent;
        }

        return Directory.EnumerateFiles(folder.FullName, pattern, SearchOption.AllDirectories)
            .Where(f => !Regex.IsMatch(f, @"[\\/](obj|bin)[\\/]"));
    }

    [Fact]
    public void Pages_HaveNoFixedText()
    {
        string[] names = ["Text", "Content", "Header", "Watermark", "ToolTip.Tip", "Title", "AutomationProperties.Name", "OnContent", "OffContent"];

        string[] found = SourceFiles("*.axaml").Where(f => f.Contains("Views"))
            .Where(f => Path.GetFileName(f) != "WhatsNewWindow.axaml") // the release news is only in English
            .SelectMany(f => XDocument.Load(f).Descendants().Attributes()
                .Where(a => names.Contains(a.Name.LocalName) && a.Name.Namespace == XNamespace.None)
                .Where(a => Regex.IsMatch(a.Value, "[A-Za-z]{2}") && !a.Value.StartsWith('{') && !a.Value.StartsWith("https://"))
                .Where(a => !SameInEveryLanguage.Contains(a.Value))
                .Select(a => Path.GetFileName(f) + ": " + a.Value)).ToArray();

        Assert.Empty(found);
    }

    [Fact]
    public void Messages_HaveNoFixedText()
    {
        Regex fixedText = new Regex(@"(AddError\([^;""{]*|ShowMessageBox\([^;""]*|new MenuCommand\([^;""]*?, |etStatus\()""[A-Za-z][^""]*""");

        string[] found = SourceFiles("*.cs").Where(f => !f.Contains("TwitchLeecher.Tests"))
            .SelectMany(f => fixedText.Matches(File.ReadAllText(f)).Select(m => Path.GetFileName(f) + ": " + m.Value))
            .Where(m => !m.Contains("\"fa-")).ToArray();

        Assert.Empty(found);
    }

    // an icon that is not in IconData shows as an empty space
    [Fact]
    public void EveryIcon_IsInIconData()
    {
        string[] Icons(IEnumerable<string> files) => files
            .SelectMany(f => Regex.Matches(File.ReadAllText(f), "\"(fa-[a-z]+ fa-[a-z-]+)\"").Select(m => m.Groups[1].Value)).Distinct().ToArray();

        string[] used = Icons(SourceFiles("*.axaml").Concat(SourceFiles("*.cs")).Where(f => Path.GetFileName(f) != "IconData.cs"));

        Assert.NotEmpty(used);
        Assert.Empty(used.Except(Icons(SourceFiles("IconData.cs"))));
    }

    [Fact]
    public void DefaultQualities_FollowTheLanguage()
    {
        Assert.Equal("Source", Preferences.DefaultQualities[0].DisplayString);
        Assert.Equal("Audio Only", Preferences.DefaultQualities[^1].DisplayString);
    }

    [Fact]
    public void German_IsLoaded()
    {
        Assert.Equal("Mit Twitch verbinden", Strings.ResourceManager.GetString("Auth_Title", new CultureInfo("de-AT")));
    }

    [Fact]
    public void UntranslatedLanguage_FallsBackToEnglish()
    {
        Assert.Equal("Connect with Twitch", Strings.ResourceManager.GetString("Auth_Title", new CultureInfo("ja")));
    }

    [Fact]
    public void EveryTranslation_IsOfferedInSettings()
    {
        IEnumerable<string> files = SourceFiles("Strings.*.resx").Select(f => Path.GetFileName(f).Split('.')[1]);

        Assert.Equal(files.Append("en").Order(), ((IEnumerable<object[]>)Languages).Select(row => (string)row[0]).Order());
    }

    [Theory]
    [MemberData(nameof(Languages))]
    public void EveryLanguage_HasTheSameTextsAndPlaceholdersAsEnglish(string language)
    {
        Dictionary<string, string> english = Texts("en");
        Dictionary<string, string> translated = Texts(language);

        Assert.Equal(english.Keys.Order(), translated.Keys.Order());
        Assert.All(translated, text =>
        {
            Assert.False(string.IsNullOrWhiteSpace(text.Value));
            Assert.Equal(Placeholders(english[text.Key]), Placeholders(text.Value));

            if (text.Value.Contains('{'))
            {
                string.Format(text.Value, 1, 2, 3); // throws when the braces are wrong
            }
        });
    }

    // everything that is saved, or that names a file, must not change with the language
    [Theory]
    [MemberData(nameof(Languages))]
    public void SavedData_IsTheSameInEveryLanguage(string language)
    {
        var folders = new TestFolders();

        string[] Saved()
        {
            var service = new PreferencesService(folders, new EventAggregator());
            var saved = new List<string>();

            foreach (DefaultQuality quality in Preferences.DefaultQualities)
            {
                Preferences preferences = service.CreateDefault();
                preferences.DownloadDefaultQuality = quality;
                service.Save(preferences.Clone());
                saved.AddRange(Directory.GetFiles(folders.GetAppDataFolder(), "config.xml").Select(File.ReadAllText));
                Assert.Same(quality, new PreferencesService(folders, new EventAggregator()).CurrentPreferences.DownloadDefaultQuality);
            }

            foreach (TwitchVideoQuality quality in new[] { TestData.Quality(), new TwitchVideoQuality("audio_only", "Audio Only") })
            {
                var parameters = new DownloadParameters(TestData.Video(), [quality], quality, "out", "video.mp4", false);
                var download = new TwitchVideoDownload(parameters, new string('a', 32));
                download.SetFailureReason(DownloadService.GetFailureReason(DownloadStage.Chunks, null));
                var queue = new SavedDownloadQueue { Downloads = [SavedDownload.From(download)] };
                saved.Add(JsonSerializer.Serialize(queue, SavedDownloadQueueJson.Default.SavedDownloadQueue));
                saved.Add(new FilenameService().SubstituteWildcards("{channel}-{title}-{res}-{apm}", TestData.Video(), quality));
            }

            foreach (VideoType type in Enum.GetValues<VideoType>())
            {
                var search = new WatchedSearch { Channel = "shroud", VideoType = type };
                saved.Add(JsonSerializer.Serialize(search) + search.Key + search.LogName);
            }

            return saved.ToArray();
        }

        try
        {
            string[] english = In("en", Saved);

            Assert.Equal(Preferences.DefaultQualities.Count + 2 * 2 + Enum.GetValues<VideoType>().Length, english.Length);
            Assert.Equal(english, In(language, Saved));
        }
        finally
        {
            Directory.Delete(folders.GetAppDataFolder(), true);
        }
    }

    [Theory]
    [MemberData(nameof(Languages))]
    public void EveryState_HasItsOwnText(string language)
    {
        In(language, () =>
        {
            foreach (string[] texts in new[]
                     {
                         Enum.GetValues<DownloadState>().Select(s => s.GetText()).ToArray(),
                         Enum.GetValues<VideoType>().Select(t => t.GetText()).ToArray(),
                         Enum.GetValues<DownloadStage>().Select(s => DownloadService.GetFailureReason(s, null)).ToArray()
                     })
            {
                Assert.Equal(texts.Length, texts.Distinct().Count());
            }

            return true;
        });
    }

    // the settings file of a version from before there was a language
    [Fact]
    public void OldSettingsFile_IsInEnglishAndKeepsItsSettings()
    {
        var folders = new TestFolders();

        try
        {
            File.WriteAllText(Path.Combine(folders.GetAppDataFolder(), "config.xml"),
                "<Preferences Version=\"4.0.0\"><Search><ChannelName>shroud</ChannelName></Search></Preferences>");
            Preferences preferences = new PreferencesService(folders, new EventAggregator()).CurrentPreferences;

            Assert.Equal("en", preferences.Language);
            Assert.Equal("shroud", preferences.SearchChannelName);
        }
        finally
        {
            Directory.Delete(folders.GetAppDataFolder(), true);
        }
    }

    [Theory]
    [InlineData("de", "de")]
    [InlineData("pt-BR", "pt-BR")]
    [InlineData("", "")]
    [InlineData("xx", "en")]
    public void Language_IsSavedAndLoaded(string saved, string loaded)
    {
        var folders = new TestFolders();

        try
        {
            var service = new PreferencesService(folders, new EventAggregator());
            Preferences preferences = service.CreateDefault();
            preferences.Language = saved;
            service.Save(preferences.Clone());

            Assert.Equal(loaded, new PreferencesService(folders, new EventAggregator()).CurrentPreferences.Language);
        }
        finally
        {
            Directory.Delete(folders.GetAppDataFolder(), true);
        }
    }

    // these names are in the log files of earlier versions
    [Theory]
    [InlineData(VideoType.Broadcast, "shroud · Broadcasts")]
    [InlineData(VideoType.Highlight, "shroud · Highlights")]
    [InlineData(VideoType.Upload, "shroud · Uploads")]
    [InlineData(VideoType.Clip, "shroud · Clips")]
    public void WatchedSearch_LogName_MatchesSavedHistory(VideoType type, string name)
    {
        Assert.Equal(name, new WatchedSearch { Channel = "shroud", VideoType = type }.LogName);
    }

    private class TestFolders : IFolderService
    {
        private readonly string _folder = Directory.CreateTempSubdirectory("tl-tests-").FullName;

        public string GetAppDataFolder() => _folder;
        public string GetTempFolder() => _folder;
        public string GetDownloadFolder() => _folder;
    }
}
