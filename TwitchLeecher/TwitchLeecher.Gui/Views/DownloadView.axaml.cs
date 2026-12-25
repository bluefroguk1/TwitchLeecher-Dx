using Avalonia.Controls;
using System.Linq;
using Avalonia.Input;
using Avalonia.Interactivity;
using TwitchLeecher.Gui.ViewModels;

namespace TwitchLeecher.Gui.Views
{
    public partial class DownloadView : UserControl
    {
        public DownloadView()
        {
            InitializeComponent();
        }

        private void Chapter_Pointed(object sender, RoutedEventArgs e)
        {
            ((DownloadViewModel)DataContext).PointedChapter = (ChapterItem)((Control)sender).DataContext;
        }

        // also raised while the page closes, when there is no view model any more
        private void Chapter_Left(object sender, RoutedEventArgs e)
        {
            if (DataContext is DownloadViewModel viewModel)
            {
                viewModel.PointedChapter = null;
            }
        }

        // the From / To boxes take HH:MM:SS, so only digits and colons can be typed
        // shortcut: pasted text skips this filter and is checked when the field loses focus, as before
        private void TimeBox_TextInput(object sender, TextInputEventArgs e)
        {
            if (!string.IsNullOrEmpty(e.Text) && !e.Text.All(c => char.IsAsciiDigit(c) || c == ':'))
            {
                e.Handled = true;
            }
        }
    }
}