using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using TwitchLeecher.Core.Enums;
using TwitchLeecher.Core.Languages;
using TwitchLeecher.Shared.Extensions;
using TwitchLeecher.Shared.IO;
using TwitchLeecher.Shared.Notification;

namespace TwitchLeecher.Core.Models
{
    public class DownloadParameters : BindableBase
    {
        private static readonly ImmutableHashSet<string> SupportedConversionFormats = ImmutableHashSet.Create(".mp4", ".mkv");

        // without conversion the file is Twitch's own stream: .ts for older VODs, fragmented MP4 for newer ones
        private static readonly ImmutableHashSet<string> SupportedNoConversionFormats = ImmutableHashSet.Create(StringComparer.OrdinalIgnoreCase, ".ts", ".mp4");

        #region Fields

        private readonly TwitchVideo _video;
        private readonly List<TwitchVideoQuality> _qualities;

        private TwitchVideoQuality _selectedQuality;

        private string _folder;
        private string _filename;

        private bool _cropStart;
        private bool _cropEnd;
        private bool _disableConversion;
        private bool _downloadChat;
        private bool _chatOnly;
        private bool? _compress;
        private bool _saveVodInfo;
        private bool _saveSubtitles;
        private ChatFormat _chatFormat;

        private TimeSpan _cropStartTime;
        private TimeSpan _cropEndTime;

        #endregion Fields

        #region Constructors

        public DownloadParameters(TwitchVideo video, List<TwitchVideoQuality> qualities, TwitchVideoQuality selectedQuality, string folder, string filename, bool disableConversion)
        {
            if (string.IsNullOrWhiteSpace(folder))
            {
                throw new ArgumentNullException(nameof(folder));
            }

            if (string.IsNullOrWhiteSpace(filename))
            {
                throw new ArgumentNullException(nameof(filename));
            }

            _video = video ?? throw new ArgumentNullException(nameof(video));
            _qualities = qualities ?? throw new ArgumentNullException(nameof(qualities));
            _selectedQuality = selectedQuality ?? throw new ArgumentNullException(nameof(selectedQuality));

            _folder = folder;
            _filename = filename;
            _disableConversion = disableConversion;

            _cropEndTime = video.Length;
        }

        #endregion Constructors

        #region Properties

        public TwitchVideo Video
        {
            get
            {
                return _video;
            }
        }

        public List<TwitchVideoQuality> Qualities
        {
            get
            {
                return _qualities;
            }
        }

        public TwitchVideoQuality SelectedQuality
        {
            get
            {
                return _selectedQuality;
            }
            set
            {
                SetProperty(ref _selectedQuality, value, nameof(SelectedQuality));
                FirePropertyChanged(nameof(CanCompress));
                FirePropertyChanged(nameof(CanSaveSubtitles));
                FirePropertyChanged(nameof(EstimatedSizeStr));
            }
        }

        public string Folder
        {
            get
            {
                return _folder;
            }
            set
            {
                SetProperty(ref _folder, value, nameof(Folder));
                FirePropertyChanged(nameof(FullPath));
            }
        }

        public string Filename
        {
            get
            {
                return _filename;
            }
            set
            {
                SetProperty(ref _filename, value, nameof(Filename));
                FirePropertyChanged(nameof(FullPath));
            }
        }

        public string FullPath
        {
            get
            {
                return Path.Combine(_folder, _filename);
            }
        }

        // the chat file is named after the video file
        public string ChatFile => Path.ChangeExtension(FullPath,
            _chatFormat == ChatFormat.Json ? ".chat.json" : _chatFormat == ChatFormat.Text ? ".chat.txt" : ".chat.html");

        // the file the download is for: the video, or the chat when the video is skipped
        public string OutputPath => _chatOnly ? ChatFile : FullPath;

        // save the chat without downloading the video
        public bool ChatOnly
        {
            get { return _chatOnly; }
            set
            {
                SetProperty(ref _chatOnly, value, nameof(ChatOnly));
                FirePropertyChanged(nameof(DownloadVideo));
                FirePropertyChanged(nameof(DownloadChat));
                FirePropertyChanged(nameof(CanCrop));
                FirePropertyChanged(nameof(CanCompress));
                FirePropertyChanged(nameof(CanSaveSubtitles));
                FirePropertyChanged(nameof(EstimatedSizeStr));
            }
        }

        public bool DownloadVideo
        {
            get { return !_chatOnly; }
            set { ChatOnly = !value; }
        }

        public bool DisableConversion
        {
            get
            {
                return _disableConversion;
            }
            set
            {
                SetProperty(ref _disableConversion, value, nameof(DisableConversion));
                FirePropertyChanged(nameof(CanCrop));
                FirePropertyChanged(nameof(CanCompress));
            }
        }

        // set when a watched search queued it; Downloads tags these items WATCHED
        public bool FromWatchedSearch { get; set; }

        // waiting (paused) for the off-peak schedule window; cleared when it starts
        public bool WaitForSchedule { get; set; }

        // the off-peak schedule started it, so it is paused again when the window closes
        public bool StartedBySchedule { get; set; }

        // cropping needs the ffmpeg conversion step, which clips don't use
        public bool CanCrop => (_chatOnly || !_disableConversion) && !_video.IsClip;

        // re-encode after download to save space; null = use Settings > Download > Compress
        public bool? Compress
        {
            get { return _compress; }
            set { SetProperty(ref _compress, value, nameof(Compress)); }
        }

        // compressing needs the mp4 conversion and makes no sense for audio only
        public bool CanCompress => !_chatOnly && !_disableConversion && !(_selectedQuality?.IsAudioOnly ?? false);

        // also save the chat as <video>.chat.txt (#71)
        public bool DownloadChat
        {
            get { return _downloadChat || _chatOnly; }
            set { SetProperty(ref _downloadChat, value, nameof(DownloadChat)); }
        }

        // also save the VOD details as <video>.info.json (#50)
        public bool SaveVodInfo
        {
            get { return _saveVodInfo; }
            set { SetProperty(ref _saveVodInfo, value, nameof(SaveVodInfo)); }
        }

        // also save the streamer's closed captions as <video>.srt
        public bool SaveSubtitles
        {
            get { return _saveSubtitles; }
            set { SetProperty(ref _saveSubtitles, value, nameof(SaveSubtitles)); }
        }

        // clips carry no captions, audio has no picture to carry them
        public bool CanSaveSubtitles => !_chatOnly && !_video.IsClip && !(_selectedQuality?.IsAudioOnly ?? false);

        // Text keeps the .chat.txt output; the HTML formats write .chat.html with emotes
        public ChatFormat ChatFormat
        {
            get { return _chatFormat; }
            set { SetProperty(ref _chatFormat, value, nameof(ChatFormat)); }
        }

        public bool CropStart
        {
            get
            {
                return _cropStart;
            }
            set
            {
                SetProperty(ref _cropStart, value, nameof(CropStart));
                FirePropertyChanged(nameof(CroppedLength));
                FirePropertyChanged(nameof(EstimatedSizeStr));
            }
        }

        public TimeSpan CropStartTime
        {
            get
            {
                return _cropStartTime;
            }
            set
            {
                SetProperty(ref _cropStartTime, value, nameof(CropStartTime));
                FirePropertyChanged(nameof(CroppedLength));
                FirePropertyChanged(nameof(EstimatedSizeStr));
            }
        }

        public bool CropEnd
        {
            get
            {
                return _cropEnd;
            }
            set
            {
                SetProperty(ref _cropEnd, value, nameof(CropEnd));
                FirePropertyChanged(nameof(CroppedLength));
                FirePropertyChanged(nameof(EstimatedSizeStr));
            }
        }

        public TimeSpan CropEndTime
        {
            get
            {
                return _cropEndTime;
            }
            set
            {
                SetProperty(ref _cropEndTime, value, nameof(CropEndTime));
                FirePropertyChanged(nameof(CroppedLength));
                FirePropertyChanged(nameof(EstimatedSizeStr));
            }
        }

        public TimeSpan CroppedLength
        {
            get
            {
                if (!_cropStart && !_cropEnd)
                {
                    return _video.Length;
                }
                else if (!_cropStart && _cropEnd)
                {
                    return _cropEndTime;
                }
                else if (_cropStart && !_cropEnd)
                {
                    return _video.Length - _cropStartTime;
                }
                else
                {
                    return _cropEndTime - _cropStartTime;
                }
            }
        }

        // shortcut: BANDWIDTH is the playlist's advertised (peak) bitrate, so real files are usually somewhat smaller, and container overhead is ignored; upgrade by summing real segment sizes (HEAD requests) if accuracy matters
        public long EstimatedSizeBytes
        {
            get
            {
                long bandwidth = _selectedQuality?.Bandwidth ?? 0;
                return _chatOnly || bandwidth <= 0 ? 0 : (long)(bandwidth / 8.0 * CroppedLength.TotalSeconds);
            }
        }

        public string EstimatedSizeStr
        {
            get
            {
                if (EstimatedSizeBytes <= 0)
                {
                    return null;
                }

                double bytes = EstimatedSizeBytes;
                string[] units = { "B", "KB", "MB", "GB", "TB" };
                int unit = 0;

                while (bytes >= 1024 && unit < units.Length - 1)
                {
                    bytes /= 1024;
                    unit++;
                }

                return "~" + bytes.ToString(unit >= 3 ? "0.00" : "0.#", System.Globalization.CultureInfo.CurrentCulture) + " " + units[unit];
            }
        }

        public string CroppedLengthStr
        {
            get
            {
                return CroppedLength.ToDaylessString();
            }
        }

        #endregion Properties

        #region Methods

        public override void Validate(string propertyName = null)
        {
            base.Validate(propertyName);

            string currentProperty = nameof(SelectedQuality);

            if (string.IsNullOrWhiteSpace(propertyName) || propertyName == currentProperty)
            {
                if (_selectedQuality == null)
                {
                    AddError(currentProperty, Strings.Error_Quality);
                }
            }

            currentProperty = nameof(Folder);

            if (string.IsNullOrWhiteSpace(propertyName) || propertyName == currentProperty)
            {
                if (string.IsNullOrWhiteSpace(_folder))
                {
                    AddError(currentProperty, Strings.Error_Folder);
                }
            }

            currentProperty = nameof(Filename);

            if (string.IsNullOrWhiteSpace(propertyName) || propertyName == currentProperty)
            {
                if (string.IsNullOrWhiteSpace(_filename))
                {
                    AddError(currentProperty, Strings.Error_Filename);
                }
                else if (_disableConversion && !SupportedNoConversionFormats.Contains(Path.GetExtension(_filename)))
                {
                    AddError(currentProperty, string.Format(Strings.Error_FilenameFormat, string.Join(", ", SupportedNoConversionFormats)));
                }
                else if (!_disableConversion && !SupportedConversionFormats.Contains(Path.GetExtension(_filename)))
                {
                    AddError(currentProperty, string.Format(Strings.Error_FilenameFormat, string.Join(", ", SupportedConversionFormats)));
                }
                else if (FileSystem.FilenameContainsInvalidChars(_filename))
                {
                    AddError(currentProperty, Strings.Error_FilenameInvalid);
                }
            }

            currentProperty = nameof(CropStartTime);

            if (string.IsNullOrWhiteSpace(propertyName) || propertyName == currentProperty)
            {
                if (_cropStart)
                {
                    TimeSpan videoLength = _video.Length;

                    if (_cropStartTime < TimeSpan.Zero || _cropStartTime > videoLength)
                    {
                        AddError(currentProperty, string.Format(Strings.Error_CropBetween, TimeSpan.Zero, videoLength.ToDaylessString()));
                    }
                    else if (CroppedLength.TotalSeconds < 5)
                    {
                        AddError(currentProperty, Strings.Error_CropLength);
                    }
                }
            }

            currentProperty = nameof(CropEndTime);

            if (string.IsNullOrWhiteSpace(propertyName) || propertyName == currentProperty)
            {
                if (_cropEnd)
                {
                    TimeSpan videoLength = _video.Length;

                    if (_cropEndTime < TimeSpan.Zero || _cropEndTime > videoLength)
                    {
                        AddError(currentProperty, string.Format(Strings.Error_CropBetween, TimeSpan.Zero, videoLength.ToDaylessString()));
                    }
                    else if (_cropStart && (_cropEndTime <= _cropStartTime))
                    {
                        AddError(currentProperty, Strings.Error_CropOrder);
                    }
                    else if (CroppedLength.TotalSeconds < 5)
                    {
                        AddError(currentProperty, Strings.Error_CropLength);
                    }
                }
            }
        }

        #endregion Methods
    }
}