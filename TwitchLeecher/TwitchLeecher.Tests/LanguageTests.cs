using System.Collections;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using TwitchLeecher.Core.Enums;
using TwitchLeecher.Core.Languages;
using TwitchLeecher.Core.Models;
using TwitchLeecher.Services.Interfaces;
using TwitchLeecher.Services.Services;
using TwitchLeecher.Shared.Events;

namespace TwitchLeecher.Tests;

public class LanguageTests
{
    private static Dictionary<string, string> Texts(string culture) =>
        Strings.ResourceManager.GetResourceSet(new CultureInfo(culture), true, false)
            .Cast<DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string)e.Value);

    private static string Placeholders(string text) =>
        string.Join(" ", Regex.Matches(text, @"\{\d+").Select(m => m.Value).Distinct().Order());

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
        Assert.Equal("Connect with Twitch", Strings.ResourceManager.GetString("Auth_Title", new CultureInfo("fr")));
    }

    [Fact]
    public void German_HasTheSameTextsAndPlaceholdersAsEnglish()
    {
        Dictionary<string, string> english = Texts("");
        Dictionary<string, string> german = Texts("de");

        Assert.Equal(english.Keys.Order(), german.Keys.Order());
        Assert.All(english, text => Assert.Equal(Placeholders(text.Value), Placeholders(german[text.Key])));
    }

    [Theory]
    [InlineData("de", "de")]
    [InlineData("", "")]
    [InlineData("xx", "")]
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
