using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using TwitchLeecher.Core.Models;
using TwitchLeecher.Gui.ViewModels;

namespace TwitchLeecher.Gui.Views
{
    public partial class SearchResultView : UserControl
    {
        #region Constructors

        public SearchResultView() {
            InitializeComponent();
            ScrollPositionRestorer.Attach(this, Scroller);

            // The toolbar stays on one row and shrinks in stages as the pane narrows.
            SizeChanged += (_, e) =>
            {
                ToolbarGrid.Classes.Set("tight", e.NewSize.Width < 820);
                ToolbarGrid.Classes.Set("tiny", e.NewSize.Width < 620);

                // the first size is applied without animation; later resizes animate
                if (ToolbarGrid.Classes.Contains("settling"))
                {
                    Dispatcher.UIThread.Post(() => ToolbarGrid.Classes.Set("settling", false),
                        DispatcherPriority.Background);
                }
            };
        }

        #endregion Constructors

        #region Methods

        private void Thumb_PointerMoved(object sender, PointerEventArgs e)
        {
            Grid thumb = (Grid)sender;

            // a pressed button keeps getting moves after the mouse has left it
            if (thumb.IsPointerOver && thumb.DataContext is TwitchVideo video && DataContext is SearchResultViewModel results)
            {
                _ = results.ShowPreviewAsync(video, e.GetPosition(thumb).X / thumb.Bounds.Width);
            }
        }

        private void Thumb_PointerExited(object sender, PointerEventArgs e) => EndPreview();

        // the card can go while the mouse is on it, e.g. after a new search
        private void Thumb_Detached(object sender, VisualTreeAttachmentEventArgs e) => EndPreview();

        private void EndPreview() => (DataContext as SearchResultViewModel)?.EndPreview();

        #endregion Methods
    }
}