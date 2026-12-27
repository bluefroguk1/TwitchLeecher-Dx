using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using TwitchLeecher.Core.Constants;
using TwitchLeecher.Core.Events;
using TwitchLeecher.Core.Languages;
using TwitchLeecher.Gui.Modules;
using TwitchLeecher.Gui.ViewModels;
using TwitchLeecher.Gui.Views;
using TwitchLeecher.Services.Interfaces;
using TwitchLeecher.Services.Modules;
using TwitchLeecher.Services.Services;
using TwitchLeecher.Shared.Communication;
using TwitchLeecher.Shared.Events;

namespace TwitchLeecher;

public partial class App : Application
{
    private readonly Mutex _singletonMutex;

    private IServiceProvider _services;
    private Dictionary<string, ResourceDictionary> _themes;
    private ResourceDictionary _sharedResources;

    public App()
    {
        _themes = new Dictionary<string, ResourceDictionary>();
        // on Linux a plain name only counts inside one terminal session: a start from another one would open a second window
        bool isOnlyInstance;
        _singletonMutex = OperatingSystem.IsWindows()
            ? new Mutex(true, "TwitchLeecher", out isOnlyInstance)
            : new Mutex(true, "TwitchLeecher", new NamedWaitHandleOptions { CurrentSessionOnly = false }, out isOnlyInstance);

        if (!isOnlyInstance)
        {
            new NamedPipeManager(Constants.PipeName).Write("Activate");

            Environment.Exit(0);
        }
    }

    private void OnExit(object? sender,
        ControlledApplicationLifetimeExitEventArgs controlledApplicationLifetimeExitEventArgs)
    {
        // before the mutex goes, so a new start can't read the queue too early
        _services?.GetRequiredService<TwitchLeecher.Services.Interfaces.IDownloadService>().StopForExit();

        if (_singletonMutex != null)
        {
            _singletonMutex.Dispose();
        }
    }

    public override void Initialize()
    {
        // Avalonia 12 only resolves avares:// assets from assemblies that are already loaded, and App.axaml
        // (tray icon) reads one from the Gui assembly before anything else touches it
        _ = typeof(GuiModule).Assembly;

        AvaloniaXamlLoader.Load(this);
    }

    private IServiceProvider CreateServices()
    {
        var services = new ServiceCollection();

        RegisterTypes(services);
        LoadModules(services);

        // ValidateOnBuild: a missing registration fails at start-up, not when a page first opens
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
    }

    private void RegisterTypes(IServiceCollection services)
    {
        services.AddSingleton<MainWindow>();
        services.AddSingleton<MainWindowVM>();
        services.AddSingleton<IEventAggregator, EventAggregator>();
    }

    private void LoadModules(IServiceCollection services)
    {
        GuiModule.Load(services);
        ServiceModule.Load(services);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        _services = CreateServices();

        _sharedResources = (ResourceDictionary)Resources["Shared"];
        _themes.Add("New", (ResourceDictionary)Resources["New"]);
        _themes.Add("Original", (ResourceDictionary)Resources["Original"]);
        _themes.Add("Coyote", (ResourceDictionary)Resources["Coyote"]);
        var themeService = _services.GetRequiredService<IThemeService>();
        themeService.StyleChanged += (sender, args) => { SetTheme(themeService.GetTheme()); };
        var preferencesService = _services.GetRequiredService<IPreferencesService>();

        // before the first window: pages read their texts once, when they are built. Month names follow it too (DateText); numbers keep the system's format.
        if (!string.IsNullOrEmpty(preferencesService.CurrentPreferences.Language))
        {
            Strings.Culture = new CultureInfo(preferencesService.CurrentPreferences.Language);
        }

        // here and not in App.axaml, which is loaded before the language is known
        IList<NativeMenuItemBase> trayMenu = TrayIcon.GetIcons(this)[0].Menu.Items;
        ((NativeMenuItem)trayMenu[0]).Header = Strings.Tray_Open;
        ((NativeMenuItem)trayMenu[1]).Header = Strings.Tray_Exit;

        SetTheme(string.IsNullOrEmpty(preferencesService.CurrentPreferences.Theme)
            ? "New"
            : preferencesService.CurrentPreferences.Theme);

        // re-sync at start-up in case the exe moved
        SyncAutoStart(preferencesService);
        _services.GetRequiredService<IEventAggregator>().GetEvent<PreferencesSavedEvent>()
            .Subscribe(() => SyncAutoStart(preferencesService), true);

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.Exit += OnExit;
            MainWindow mainWindow = _services.GetRequiredService<MainWindow>();

            if (Array.Exists(desktop.Args ?? [], arg => arg == AutoStart.MinimizedArg))
            {
                // the lifetime shows MainWindow when it starts; assigning it afterwards keeps it hidden in the tray
                Dispatcher.UIThread.Post(() =>
                {
                    desktop.MainWindow = mainWindow;
                    mainWindow.Start();
                });
            }
            else
            {
                desktop.MainWindow = mainWindow;
            }
        }

        StartTrayTooltip();

        base.OnFrameworkInitializationCompleted();
    }

    // The tray icon's tooltip says what is going on: % done on current downloads, else how many are paused,
    // else how many watched searches there are.
    private void StartTrayTooltip()
    {
        var timer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += (_, _) => UpdateTrayTooltip();
        timer.Start();
        UpdateTrayTooltip();
    }

    private void UpdateTrayTooltip()
    {
        try
        {
            TrayIcon icon = TrayIcon.GetIcons(this)?.FirstOrDefault();

            if (icon == null || _services == null)
            {
                return;
            }

            var downloads = _services.GetRequiredService<TwitchLeecher.Services.Interfaces.IDownloadService>().Downloads.ToList();
            var active = downloads.Where(d => d.IsDownloading).ToList();
            int paused = downloads.Count(d => d.IsPaused);
            var watched = _services.GetRequiredService<TwitchLeecher.Gui.Interfaces.IAutoDownloadService>();
            int searches = watched.Enabled ? watched.Searches.Count(w => w.Active) : 0;

            string detail;

            if (active.Count > 0)
            {
                double done = active.Average(d => d.Progress);
                detail = string.Format(active.Count == 1 ? Strings.Tray_Downloading_One : Strings.Tray_Downloading_Many, active.Count) + " · " +
                         string.Format(Strings.Tray_PercentDone, done.ToString("0"));
            }
            else if (paused > 0)
            {
                detail = string.Format(paused == 1 ? Strings.Tray_Paused_One : Strings.Tray_Paused_Many, paused);
            }
            else if (searches > 0)
            {
                detail = string.Format(searches == 1 ? Strings.Watched_Count_One : Strings.Watched_Count_Many, searches);
            }
            else
            {
                detail = null;
            }

            icon.ToolTipText = detail == null ? "Twitch Leecher DX" : "Twitch Leecher DX · " + detail;
        }
        catch
        {
            // the tooltip is cosmetic
        }
    }

    private void TrayIcon_OnClicked(object sender, EventArgs e) => _services.GetRequiredService<MainWindow>().BringToFront();

    private void TrayOpen_OnClick(object sender, EventArgs e) => _services.GetRequiredService<MainWindow>().BringToFront();

    private void SyncAutoStart(IPreferencesService preferencesService)
    {
        try
        {
            AutoStart.Apply(preferencesService.CurrentPreferences);
        }
        catch (Exception ex)
        {
            _services.GetRequiredService<ILogService>().LogException(ex);
        }
    }

    private async void TrayExit_OnClick(object sender, EventArgs e)
    {
        // started with --minimized and never opened: no window to close
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { Windows.Count: 0 } hidden)
        {
            if (await _services.GetRequiredService<MainWindow>().ConfirmExit())
            {
                hidden.Shutdown();
            }

            return;
        }

        // same path as the close button: saves window state, then the app exits with its last window
        (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow?.Close();
    }

    private void SetTheme(string name)
    {
        Resources.Clear();

        foreach (var sharedResouce in _sharedResources)
        {
            Resources.Add(sharedResouce);
        }

        foreach (var themeResource in _themes[name])
        {
            Resources.Add(themeResource);
        }
    }
}