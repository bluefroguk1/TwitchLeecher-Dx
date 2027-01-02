using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TwitchLeecher.Core.Enums;
using TwitchLeecher.Core.Languages;
using TwitchLeecher.Shared.Notification;

namespace TwitchLeecher.Core.Models
{
    public class TwitchVideoDownload : BindableBase
    {
        // messages that DetailLine and tl also look for in the log
        public const string NO_CAPTIONS = "This video has no captions, so no subtitles were saved";
        public const string SUBTITLES_FAILED = "Subtitles could not be saved";

        #region Fields

        private const int LogNotifyIntervalMs = 200;

        private DownloadState _downloadState;
        private readonly object _downloadStateLockObject;

        private readonly StringBuilder _log;
        private readonly object _logLockObject;
        private int _logNotifyPending;

        private double _progress;
        private readonly object _progressLockObject;

        private string _status;
        private readonly object _statusLockObject;

        private bool _isIndeterminate;
        private readonly object _isIndeterminateLockObject;

        private long _bytesDownloaded;
        private double _transferFraction;
        private long _fileSize;
        private volatile bool _isTransferring;
        private long _lastSampleBytes;
        private DateTime _lastSampleTime;
        private double _bytesPerSecond;
        private const double StallSeconds = 30;

        private string _failureReason;
        private volatile bool _chunksDone;
        private volatile bool _pauseRequested;
        private volatile bool _cancelRequested;

        #endregion Fields

        #region Constructors

        // id: only a restored download passes one, so it finds the chunks it left in its temp folder
        public TwitchVideoDownload(DownloadParameters downloadParams, string id = null)
        {
            Id = id ?? Guid.NewGuid().ToString("N");
            DownloadParams = downloadParams ?? throw new ArgumentNullException(nameof(downloadParams));

            _log = new StringBuilder();

            _downloadStateLockObject = new object();
            _logLockObject = new object();
            _progressLockObject = new object();
            _statusLockObject = new object();
            _isIndeterminateLockObject = new object();
        }

        #endregion Constructors

        #region Properties

        public string Id { get; }

        public DownloadParameters DownloadParams { get; }

        public DownloadState DownloadState
        {
            get
            {
                return _downloadState;
            }
            private set
            {
                SetProperty(ref _downloadState, value);

                FirePropertyChanged(nameof(IsDone));
                FirePropertyChanged(nameof(CanPlay));
                FirePropertyChanged(nameof(CanRetry));
                FirePropertyChanged(nameof(Status));
                FirePropertyChanged(nameof(IsDownloading));
                FirePropertyChanged(nameof(CanPause));
                FirePropertyChanged(nameof(IsQueued));
                FirePropertyChanged(nameof(IsPaused));
                FirePropertyChanged(nameof(IsFailed));
                FirePropertyChanged(nameof(HasWarnings));
                FirePropertyChanged(nameof(ShowsLog));
                FirePropertyChanged(nameof(StatusChip));
                FirePropertyChanged(nameof(MetaLine));
                FirePropertyChanged(nameof(DetailLine));
            }
        }

        public bool CanRetry
        {
            get
            {
                return DownloadState == DownloadState.Canceled || DownloadState == DownloadState.Error;
            }
        }

        public string Log
        {
            get
            {
                lock (_logLockObject)
                {
                    return _log.ToString();
                }
            }
        }

        public double Progress
        {
            get
            {
                return _progress;
            }
            private set
            {
                SetProperty(ref _progress, value);
            }
        }

        public string Status
        {
            get
            {
                if (_downloadState != DownloadState.Downloading)
                {
                    return _downloadState.GetText();
                }

                return _status;
            }
            private set
            {
                SetProperty(ref _status, value);
            }
        }

        public bool IsIndeterminate
        {
            get
            {
                return _isIndeterminate;
            }
            private set
            {
                SetProperty(ref _isIndeterminate, value);
            }
        }

        public bool IsDone => DownloadState == DownloadState.Done || DownloadState == DownloadState.CompletedWithWarning;

        // a chat-only download has no video to play
        public bool CanPlay => IsDone && !DownloadParams.ChatOnly;

        public bool HasWarnings => DownloadState == DownloadState.CompletedWithWarning;

        public bool IsDownloading => DownloadState == DownloadState.Downloading;

        /// <summary>False once the chunks are being joined or converted: that step can only finish or be canceled.</summary>
        public bool CanPause => IsDownloading && !_chunksDone;

        public bool IsQueued => DownloadState == DownloadState.Queued;

        public bool IsPaused => DownloadState == DownloadState.Paused;

        public bool IsFailed => CanRetry;

        /// <summary>The card says "see log" or why it failed, so it offers the log.</summary>
        public bool ShowsLog => IsFailed || HasWarnings || (IsPaused && FailureReason != null);

        public bool IsFinished => IsDone || IsFailed;

        /// <summary>Set by the download service: the active task stops after its in-flight chunks and keeps them.</summary>
        public bool PauseRequested
        {
            get { return _pauseRequested; }
            set { _pauseRequested = value; }
        }

        /// <summary>Set by the download service while a cancel is stopping transfers and cleaning up.</summary>
        public bool CancelRequested
        {
            get { return _cancelRequested; }
            set
            {
                _cancelRequested = value;
                FirePropertyChanged(nameof(DetailLine));
            }
        }

        public string FailureReason
        {
            get { return _failureReason; }
            private set
            {
                SetProperty(ref _failureReason, value);
                FirePropertyChanged(nameof(DetailLine));
            }
        }

        public long BytesDownloaded => Interlocked.Read(ref _bytesDownloaded);

        /// <summary>Bytes of chunks downloaded divided by the share of chunks done; 0 until the first chunk lands.</summary>
        public long EstimatedTotalBytes
        {
            get
            {
                double fraction = Volatile.Read(ref _transferFraction);
                return fraction > 0 ? (long)(BytesDownloaded / fraction) : 0;
            }
        }

        public double BytesPerSecond => _bytesPerSecond;

        public TimeSpan? TimeLeft
        {
            get
            {
                long total = EstimatedTotalBytes;

                if (!_isTransferring || _bytesPerSecond <= 0 || total <= 0)
                {
                    return null;
                }

                return TimeSpan.FromSeconds(Math.Max(0, total - BytesDownloaded) / _bytesPerSecond);
            }
        }

        public string StatusChip
        {
            get
            {
                string chip;

                switch (DownloadState)
                {
                    case DownloadState.CompletedWithWarning: chip = Strings.Downloads_ChipWarnings; break;
                    case DownloadState.Error: chip = Strings.Downloads_ChipFailed; break;
                    default: chip = DownloadState.GetText().ToUpperInvariant(); break;
                }

                if (DownloadState == DownloadState.Paused && DownloadParams.WaitForSchedule)
                {
                    chip = Strings.Downloads_ChipScheduled;
                }

                return DownloadParams.FromWatchedSearch ? chip + " · " + Strings.Downloads_ChipWatched : chip;
            }
        }

        public string MetaLine
        {
            get
            {
                long total = IsDone && _fileSize > 0 ? _fileSize : EstimatedTotalBytes;
                string size = total <= 0
                    ? DownloadParams.CroppedLengthStr
                    : (IsDone ? "" : "~") + FormatBytes(total);

                return DownloadParams.Video.Channel + " · " + size;
            }
        }

        public string DetailLine
        {
            get
            {
                switch (DownloadState)
                {
                    case DownloadState.Downloading:
                        if (_cancelRequested)
                        {
                            return Strings.Downloads_Cancelling;
                        }

                        if (_pauseRequested)
                        {
                            return Strings.Downloads_Pausing;
                        }

                        if (!_isTransferring)
                        {
                            return IsIndeterminate ? Status : Status + " · " + Progress.ToString("0") + "%";
                        }

                        string line = Progress.ToString("0") + "%";

                        if (_bytesPerSecond > 0)
                        {
                            line += " · " + FormatBytes((long)_bytesPerSecond) + "/s";
                        }

                        TimeSpan? left = TimeLeft;

                        if (left.HasValue)
                        {
                            line += " · " + string.Format(Strings.Downloads_TimeLeft, FormatTimeLeft(left.Value));
                        }

                        return line;

                    case DownloadState.Queued:
                        return string.Empty;

                    case DownloadState.Paused:
                        if (DownloadParams.WaitForSchedule)
                        {
                            return Strings.Downloads_WaitsForSchedule;
                        }

                        if (FailureReason != null)
                        {
                            // after a restart the progress isn't known until the first chunk: "0%" would look like a lost download
                            return Progress >= 1
                                ? string.Format(Strings.Downloads_ReasonPausedAt, FailureReason, Progress.ToString("0"))
                                : FailureReason;
                        }

                        return BytesDownloaded > 0 ? string.Format(Strings.Downloads_PausedAt, Progress.ToString("0")) : Strings.State_Paused;

                    case DownloadState.Done:
                        // subtitles were asked for, but the video has none: no warning, but worth saying
                        return string.Format(Log.Contains(NO_CAPTIONS) ? Strings.Downloads_SavedToNoCaptions : Strings.Downloads_SavedTo,
                            DownloadParams.Folder);

                    case DownloadState.CompletedWithWarning:
                        return string.Format(Strings.Downloads_SavedToWithWarnings, DownloadParams.Folder);

                    case DownloadState.Error:
                        return FailureReason ?? Strings.Downloads_Failed;

                    default:
                        return Strings.State_Canceled;
                }
            }
        }

        #endregion Properties

        #region Methods

        public void SetDownloadState(DownloadState downloadState)
        {
            lock (_downloadStateLockObject)
            {
                DownloadState = downloadState;
            }
        }

        public void AppendLog(string text)
        {
            lock (_logLockObject)
            {
                _log.Append(text);
            }

            // Every notification makes the bound log view re-read and re-render the whole
            // text (Log.ToString + TextBox update), so many small appends are coalesced
            // into at most one notification per interval; the last append is always flushed.
            // shortcut: full-text rebind per notification, switch to an incremental line
            // collection if logs reach many MB.
            if (Interlocked.Exchange(ref _logNotifyPending, 1) == 0)
            {
                Task.Delay(LogNotifyIntervalMs).ContinueWith(_ =>
                {
                    Volatile.Write(ref _logNotifyPending, 0);
                    FirePropertyChanged(nameof(Log));
                });
            }
        }

        public void ResetLog()
        {
            lock (_logLockObject)
            {
                _log.Clear();
                FirePropertyChanged(nameof(Log));
            }
        }

        public void SetProgress(double progress)
        {
            lock (_progressLockObject)
            {
                Progress = progress;
            }
        }

        public void SetStatus(string status)
        {
            lock (_statusLockObject)
            {
                Status = status;
            }
        }

        public void SetFailureReason(string reason)
        {
            FailureReason = reason;
        }

        /// <summary>Called from download threads for each finished chunk; fraction is chunks done / chunks total.</summary>
        public void AddDownloadedBytes(long bytes, double fraction)
        {
            Interlocked.Add(ref _bytesDownloaded, bytes);
            Volatile.Write(ref _transferFraction, fraction);
        }

        /// <summary>Size of the finished file, when compressing made it differ from what was downloaded.</summary>
        public void SetFileSize(long bytes)
        {
            _fileSize = bytes;
        }

        public void SetTransferring(bool isTransferring)
        {
            _isTransferring = isTransferring;
            _lastSampleBytes = BytesDownloaded;
            _lastSampleTime = DateTime.UtcNow;
            _bytesPerSecond = 0;
        }

        public void SetChunksDone()
        {
            _chunksDone = true;
            FirePropertyChanged(nameof(CanPause));
        }

        /// <summary>Clears byte counters, e.g. before a retry that starts from scratch.</summary>
        public void ResetTransfer()
        {
            Interlocked.Exchange(ref _bytesDownloaded, 0);
            Volatile.Write(ref _transferFraction, 0);
            _fileSize = 0;
            SetTransferring(false);
            _chunksDone = false;
            FailureReason = null;
        }

        /// <summary>Call about once a second: updates the smoothed speed and refreshes the text lines.</summary>
        public void SampleSpeed()
        {
            SampleSpeed(DateTime.UtcNow);
        }

        public void SampleSpeed(DateTime now)
        {
            if (_isTransferring)
            {
                double seconds = (now - _lastSampleTime).TotalSeconds;
                long bytes = BytesDownloaded;

                if (seconds >= 0.5 && bytes != _lastSampleBytes)
                {
                    double current = (bytes - _lastSampleBytes) / seconds;

                    // Chunks land in bursts, so smooth hard: 30% new sample, 70% history.
                    _bytesPerSecond = _bytesPerSecond <= 0 ? current : 0.3 * current + 0.7 * _bytesPerSecond;
                    _lastSampleBytes = bytes;
                    _lastSampleTime = now;
                }
                else if (seconds >= StallSeconds)
                {
                    // nothing arrives: a speed that only shrinks would count the time left up without end
                    _bytesPerSecond = 0;
                    _lastSampleTime = now;
                }
            }

            FirePropertyChanged(nameof(MetaLine));
            FirePropertyChanged(nameof(DetailLine));
        }

        public static string FormatBytes(long bytes)
        {
            const double kb = 1024, mb = kb * 1024, gb = mb * 1024;

            if (bytes >= gb) return (bytes / gb).ToString("0.##") + " GB";
            if (bytes >= mb) return (bytes / mb).ToString(bytes >= 10 * mb ? "0" : "0.#") + " MB";
            return Math.Max(1, (long)Math.Round(bytes / kb)) + " KB";
        }

        public static string FormatTimeLeft(TimeSpan left)
        {
            if (left.TotalMinutes < 1) return Strings.Downloads_UnderAMinute;
            if (left.TotalHours < 1) return Math.Ceiling(left.TotalMinutes) + " min";
            return (int)left.TotalHours + " h " + left.Minutes + " min";
        }

        public void SetIsIndeterminate(bool isIndeterminate)
        {
            lock (_isIndeterminateLockObject)
            {
                IsIndeterminate = isIndeterminate;
            }
        }

        #endregion Methods
    }
}