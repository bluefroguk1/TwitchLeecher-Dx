using TwitchLeecher.Core.Models;
using TwitchLeecher.Shared.Extensions;
using TwitchLeecher.Shared.Notification;

namespace TwitchLeecher.Gui.ViewModels
{
    // a chapter in the bar under the download dialog's filmstrip
    public class ChapterItem : BindableBase
    {
        private bool _isSelected;

        public ChapterItem(TwitchChapter chapter)
        {
            Chapter = chapter;
        }

        public TwitchChapter Chapter { get; }

        public double StartSeconds => Chapter.Start.TotalSeconds;

        public double EndSeconds => Chapter.End.TotalSeconds;

        // "Just Chatting · 00:00:00 – 01:32:10"
        public string Label => Chapter.Game + " · " + Chapter.Start.ToDaylessString() + " – " + Chapter.End.ToDaylessString();

        // the From/to range is exactly this chapter
        public bool IsSelected
        {
            get { return _isSelected; }
            set { SetProperty(ref _isSelected, value, nameof(IsSelected)); }
        }
    }
}
