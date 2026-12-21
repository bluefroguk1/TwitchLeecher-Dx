using System.Reflection;
using TwitchLeecher.Core.Models;
using TwitchLeecher.Services.Interfaces;
using TwitchLeecher.Services.Services;
using TwitchLeecher.Shared.Events;

namespace TwitchLeecher.Tests;

public sealed class PreferencesServiceTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory().FullName;

    private string ConfigFile => Path.Combine(_folder, "config.xml");

    private PreferencesService CreateService() => new(new TempFolder(_folder), new EventAggregator());

    public void Dispose() => Directory.Delete(_folder, true);

    // finds a setting that is saved but not read back
    [Fact]
    public void EveryOnOffSetting_SurvivesARestart()
    {
        PreferencesService service = CreateService();
        Preferences preferences = service.CreateDefault();
        PropertyInfo[] switches = typeof(Preferences).GetProperties()
            .Where(p => p.PropertyType == typeof(bool) && p.CanWrite).ToArray();
        Dictionary<string, bool> expected = switches.ToDictionary(p => p.Name, p => !(bool)p.GetValue(preferences));

        foreach (PropertyInfo property in switches)
        {
            property.SetValue(preferences, expected[property.Name]);
        }

        service.Save(preferences);

        Preferences loaded = CreateService().CurrentPreferences;
        Assert.Equal(expected, switches.ToDictionary(p => p.Name, p => (bool)p.GetValue(loaded)));
    }

    [Fact]
    public void BadValue_OnlyThatSettingGetsItsDefault()
    {
        PreferencesService service = CreateService();
        Preferences preferences = service.CreateDefault();
        int defaultDays = preferences.SearchLoadLastDays;
        preferences.SearchLoadLastDays = 77;
        preferences.SearchChannelName = "somechannel";
        service.Save(preferences);
        File.WriteAllText(ConfigFile, File.ReadAllText(ConfigFile).Replace(">77<", ">abc<"));

        Preferences loaded = CreateService().CurrentPreferences;
        Assert.Equal(defaultDays, loaded.SearchLoadLastDays);
        Assert.Equal("somechannel", loaded.SearchChannelName);
    }

    [Fact]
    public void DamagedFile_GivesDefaultsAndKeepsACopy()
    {
        File.WriteAllText(ConfigFile, "<Preferences><Sea");

        Assert.NotNull(CreateService().CurrentPreferences);
        Assert.Equal("<Preferences><Sea", File.ReadAllText(ConfigFile + ".bak"));
    }

    private class TempFolder(string folder) : IFolderService
    {
        public string GetAppDataFolder() => folder;
        public string GetTempFolder() => folder;
        public string GetDownloadFolder() => folder;
    }
}
