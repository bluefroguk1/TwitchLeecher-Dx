using System.ComponentModel;
using System.Diagnostics;
using System;
using Microsoft.Extensions.DependencyInjection;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Controls;
using Avalonia.Threading;
using TwitchLeecher.Core.Models;
using TwitchLeecher.Gui.Interfaces;
using TwitchLeecher.Gui.Types;
using TwitchLeecher.Gui.ViewModels;
using TwitchLeecher.Gui.Views;
using TwitchLeecher.Services.Interfaces;
using TwitchLeecher.Shared.Extensions;
using TwitchLeecher.Shared.Reflection;
using TwitchLeecher.Core.Languages;

namespace TwitchLeecher.Gui.Services
{
    internal class DialogService : IDialogService
    {
        #region Fields

        private readonly IServiceProvider _services;
        private readonly ILogService _logService;

        private bool _busy;
        private bool _errorOpen;

        #endregion Fields

        #region Constructor

        public DialogService(IServiceProvider services, ILogService logService)
        {
            _services = services;
            _logService = logService;
        }

        #endregion Constructor

        #region Methods

        public async Task<MessageBoxResult> ShowMessageBox(string message, string caption, MessageBoxButton buttons,
            MessageBoxImage icon)
        {
            MessageBoxWindow msg = new MessageBoxWindow();
            var vm = new MessageBoxViewModel(res => msg.Close(res))
            {
                Caption = caption,
                Message = message
            };
            vm.SetIcon(icon);
            vm.SetButtons(buttons);
            msg.DataContext = vm;
            var result =
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    MainWindow owner = _services.GetRequiredService<MainWindow>();

                    // a dialog can't open on a window hidden in the tray, so bring that back first
                    if (!owner.IsVisible)
                    {
                        owner.Show();
                    }

                    // centre over the main window; when it is minimised, centre on its screen instead
                    if (owner.WindowState == WindowState.Minimized)
                    {
                        msg.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                    }

                    return msg.ShowDialog<MessageBoxResult>(owner);
                });

            return result;
        }

        public void OpenInBrowser(string url)
        {
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true, Verb = "open" });
            }
            catch (Win32Exception) when (!OperatingSystem.IsWindows())
            {
                // .NET opens links with xdg-open; when it's missing it tries to run the link itself
                _ = ShowMessageBox(Strings.Dialog_NoBrowser + Environment.NewLine + url,
                    Strings.Dialog_OpenLink, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        public void ShowAndLogException(Exception ex)
        {
            if (ex == null)
            {
                return;
            }

            string logFile = _logService.LogException(ex);

            Dispatcher.UIThread.Post(async () =>
            {
                // one at a time: a fault that repeats must not stack up windows
                if (_errorOpen)
                {
                    return;
                }

                _errorOpen = true;

                try
                {
                    await ShowMessageBox(string.Format(Strings.Dialog_SomethingWentWrong, ex.GetBaseException().Message) +
                        (logFile == null ? "" : Environment.NewLine + Environment.NewLine + string.Format(Strings.Dialog_DetailsAreIn, logFile)), Strings.Common_Error, MessageBoxButton.OK, MessageBoxImage.Error);
                }
                catch (Exception boxError)
                {
                    // e.g. the main window is already closed
                    _logService.LogException(boxError);
                }
                finally
                {
                    _errorOpen = false;
                }
            });
        }

        public async void ShowFolderBrowserDialog(string folder, Action<bool, string> dialogCompleteCallback)
        {
            var window = _services.GetRequiredService<MainWindow>();
            var picker = await window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                AllowMultiple = false
            });
            if (picker.Any())
            {
                var uri = picker.First().Path;
                var rawPath = uri.OriginalString;
                var decodedPath = Uri.UnescapeDataString(rawPath);

                if (decodedPath.StartsWith("file://"))
                {
                    decodedPath = decodedPath.Substring(7); // Besser als Replace
                }

                if (OperatingSystem.IsWindows())
                {
                    decodedPath = decodedPath.Replace("/", "\\");

                    if (decodedPath.Length >= 2 && decodedPath[1] == ':')
                    {
                        if (decodedPath[2] != '\\')
                        {
                            decodedPath = decodedPath.Substring(0, 2) + '\\' + decodedPath.Substring(3);
                        }
                    }
                }

                dialogCompleteCallback(false, decodedPath);
                return;
            }

            dialogCompleteCallback(true, null);
        }

        public async void ShowFileBrowserDialog(CommonFileDialogFilter filter, string folder,
            Action<bool, string> dialogCompleteCallback)
        {
            var window = _services.GetRequiredService<MainWindow>();
            var result = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                AllowMultiple = false,
                SuggestedStartLocation =
                    await window.StorageProvider.TryGetFolderFromPathAsync(folder),
                FileTypeFilter = new[]
                {
                    // does this also work on supported windows versions?
                    new FilePickerFileType(filter.Name) { MimeTypes = new[] { "application/x-executable" } }
                }
            });
            if (result.Any())
            {
                dialogCompleteCallback(false, result.First().Path.LocalPath);
                return;
            }

            dialogCompleteCallback(true, null);
        }

        public void ShowUpdateInfoDialog(UpdateInfo updateInfo)
        {
            UpdateInfoViewModel model = _services.GetRequiredService<UpdateInfoViewModel>();
            var mainWindow = _services.GetRequiredService<MainWindow>();
            model.UpdateInfo = updateInfo;

            UpdateInfoView view = new UpdateInfoView
            {
                DataContext = model
            };

            view.ShowDialog(mainWindow);
        }

        public void ShowWhatsNewIfUpgraded(Version lastRunVersion)
        {
            Version running = AssemblyUtil.Get.GetAssemblyVersion().Trim();

            if (WhatsNewWindow.ShouldShow(lastRunVersion, running))
            {
                new WhatsNewWindow(running).ShowDialog(_services.GetRequiredService<MainWindow>());
            }
        }

        public bool CanSignInInApp => TwitchSignInWindow.IsWebViewAvailable();

        public async Task<TwitchSignInResult> ShowTwitchSignIn(bool signIn, bool subOnly)
        {
            if (!CanSignInInApp)
            {
                return null;
            }

            var window = new TwitchSignInWindow(signIn, subOnly, _services.GetRequiredService<IFolderService>().GetAppDataFolder());
            await window.ShowDialog(_services.GetRequiredService<MainWindow>());
            return window.Result;
        }

        public void SetBusy()
        {
            SetBusy(true);
        }

        private void SetBusy(bool busy)
        {
            if (_busy != busy)
            {
                _busy = busy;

                var window = _services.GetRequiredService<MainWindow>();
                window.Cursor = busy ? new Cursor(StandardCursorType.Wait) : Cursor.Default;
                if (_busy)
                {
                    new DispatcherTimer(TimeSpan.FromSeconds(0), DispatcherPriority.ApplicationIdle,
                        DispatcherTimer_Tick);
                }
            }
        }

        private void DispatcherTimer_Tick(object? sender, EventArgs e)
        {
            if (sender is DispatcherTimer dispatcherTimer)
            {
                SetBusy(false);
                dispatcherTimer.Stop();
            }
        }

        #endregion Methods
    }
}