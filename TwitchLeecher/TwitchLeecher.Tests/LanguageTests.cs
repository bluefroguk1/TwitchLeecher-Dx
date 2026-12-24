using System.Collections;
using System.Globalization;
using System.Text.RegularExpressions;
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
