using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using TwitchLeecher.Core.Enums;
using TwitchLeecher.Core.Events;
using TwitchLeecher.Core.Languages;
using TwitchLeecher.Core.Models;
using TwitchLeecher.Services.Interfaces;
using TwitchLeecher.Shared.Events;
using TwitchLeecher.Shared.Extensions;
using TwitchLeecher.Shared.IO;
using TwitchLeecher.Shared.Notification;
using TwitchLeecher.Shared.Reflection;

namespace TwitchLeecher.Services.Services
{
    internal class DownloadService : BindableBase, IDownloadService, IDisposable
    {
        #region Constants

        // milliseconds; was 2ms, which kept a core busy polling the queue even when idle
        private const int TIMER_INTERVALL = 1000;
        private const int DOWNLOAD_RETRIES = 3;
        private const double MIN_START_CHUNK_SECONDS = 0.2;
        private const int DOWNLOAD_RETRY_TIME = 5;

        private const string QUEUE_FILE = "downloads.json";
        private const int QUEUE_SAVE_DELAY = 1000;

        // one shared client so segment downloads reuse connections instead of a new TLS handshake per chunk
        // 10 minutes: the default 100 s is too short for a 1080p60 chunk on a slow line
        private static readonly HttpClient _httpClient = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };

        // shared, so the limit in Settings covers all downloads together
        private static readonly SpeedLimiter _speedLimiter = new SpeedLimiter();

        #endregion Constants

        #region Fields

        private bool disposedValue = false;

        private readonly IApiService _apiService;
        private readonly IPreferencesService _preferencesService;
        private readonly IProcessingService _processingService;
        private readonly IEventAggregator _eventAggregator;
        private readonly IFolderService _folderService;

        private readonly Timer _downloadTimer;
        private readonly Timer _saveQueueTimer;

        // the queue is only written once Restore() has read the file, so the command line tool (which
        // never restores) cannot overwrite the app's saved queue
        private volatile bool _persistQueue;

        private ObservableCollection<TwitchVideoDownload> _downloads;

        private ConcurrentDictionary<string, DownloadTask> _downloadTasks;

        private readonly object _changeDownloadLockObject;

        private volatile bool _paused;

        // running or waiting when the app closed; by the time the queue is saved they are parked as paused
        private readonly HashSet<string> _stoppedForExit = new HashSet<string>();

        // one video is joined, converted and compressed at a time, while the next one may already download
        private readonly SemaphoreSlim _processingGate = new SemaphoreSlim(1);

        #endregion Fields

        #region Constructors

        public DownloadService(
            IApiService apiService,
            IPreferencesService preferencesService,
            IProcessingService processingService,
            IEventAggregator eventAggregator,
            IFolderService folderService)
        {
            _apiService = apiService;
            _preferencesService = preferencesService;
            _processingService = processingService;
            _eventAggregator = eventAggregator;
            _folderService = folderService;

            _downloads = new ObservableCollection<TwitchVideoDownload>();
            _downloads.CollectionChanged += Downloads_CollectionChanged;

            _downloadTasks = new ConcurrentDictionary<string, DownloadTask>();

            _changeDownloadLockObject = new object();

            _downloadTimer = new Timer(DownloadTimerCallback, null, 0, TIMER_INTERVALL);
            _saveQueueTimer = new Timer(_ => WriteQueue(), null, Timeout.Infinite, Timeout.Infinite);

            _eventAggregator.GetEvent<RemoveDownloadEvent>().Subscribe(Remove, ThreadOption.UIThread);
        }

        #endregion Constructors

        #region Properties

        public ObservableCollection<TwitchVideoDownload> Downloads
        {
            get { return _downloads; }
            private set
            {
                if (_downloads != null)
                {
                    _downloads.CollectionChanged -= Downloads_CollectionChanged;
                }

                SetProperty(ref _downloads, value, nameof(Downloads));

                if (_downloads != null)
                {
                    _downloads.CollectionChanged += Downloads_CollectionChanged;
                }

                FireDownloadsCountChanged();
            }
        }

        #endregion Properties

        #region Methods

        public void Enqueue(DownloadParameters downloadParams)
        {
            Enqueue(downloadParams, false);
        }

        public void Enqueue(DownloadParameters downloadParams, bool startPaused)
        {
            // Queue even while the service is paused; the timer picks it up on resume.
            lock (_changeDownloadLockObject)
            {
                TwitchVideoDownload download = new TwitchVideoDownload(downloadParams);

                if (startPaused)
                {
                    download.SetDownloadState(DownloadState.Paused);
                }

                _downloads.Add(download);
            }
        }

        private void DownloadTimerCallback(object state)
        {
            if (_paused)
            {
                return;
            }

            StartQueuedDownloadIfExists();
        }

        private void StartQueuedDownloadIfExists()
        {
            if (_paused)
            {
                return;
            }

            if (Monitor.TryEnter(_changeDownloadLockObject))
            {
                try
                {
                    // One download at a time, but it needn't wait for the one before to be converted. At most two at once,
                    // so fetched chunks don't pile up on the drive behind a slow compression.
                    if (!_downloads.Any(d => d.CanPause) && _downloads.Count(d => d.IsDownloading) < 2)
                    {
                        TwitchVideoDownload download = _downloads.Where(d => d.DownloadState == DownloadState.Queued)
                            .FirstOrDefault();

                        if (download == null)
                        {
                            return;
                        }

                        DownloadParameters downloadParams = download.DownloadParams;

                        CancellationTokenSource cancellationTokenSource = new CancellationTokenSource();
                        CancellationToken cancellationToken = cancellationTokenSource.Token;

                        string downloadId = download.Id;
                        string vodId = downloadParams.Video.Id;
                        string tempDir = GetTempDir(downloadId);
                        string ffmpegFile = _processingService.FFMPEGExe;
                        string concatFile = Path.Combine(tempDir,
                            Path.GetFileNameWithoutExtension(downloadParams.FullPath) + ".ts");
                        string outputFile = downloadParams.FullPath;

                        bool disableConversion = downloadParams.DisableConversion;
                        bool keepTsOnFailure = _preferencesService.CurrentPreferences.DownloadKeepTsOnFailure;
                        bool cropStart = downloadParams.CropStart;
                        bool cropEnd = downloadParams.CropEnd;

                        TimeSpan cropStartTime = downloadParams.CropStartTime;
                        TimeSpan cropEndTime = downloadParams.CropEndTime;

                        TwitchVideoQuality quality = downloadParams.SelectedQuality;

                        Action<DownloadState> setDownloadState = download.SetDownloadState;
                        Action<string> log = text => download.AppendLog(HideUserFolder(text));
                        Action<string> setStatus = download.SetStatus;
                        Action<double> setProgress = download.SetProgress;
                        Action<bool> setIsIndeterminate = download.SetIsIndeterminate;

                        // set while this download holds _processingGate
                        bool processing = false;

                        // Names the step that is running, so a failure can say what went wrong.
                        DownloadStage stage = DownloadStage.Start;

                        // a resumed download that hasn't reached its chunks yet
                        bool chunksUntouched = false;

                        download.PauseRequested = false;
                        download.ResetTransfer();

                        Task<IEnumerable<string>> downloadVideoTask = new Task<IEnumerable<string>>(() =>
                        {
                            setStatus(Strings.Status_Initializing);

                            // A paused download keeps its temp folder with the chunks already fetched.
                            bool resuming = Directory.Exists(tempDir);

                            // the log still ends with the pause message, unless the app was restarted since
                            log((download.Log.Length > 0 ? Environment.NewLine + Environment.NewLine : "") +
                                (resuming ? "Download task has been resumed!" : "Download task has been started!"));

                            WriteDownloadInfo(log, downloadParams, ffmpegFile, tempDir);

                            cancellationToken.ThrowIfCancellationRequested();

                            if (downloadParams.ChatOnly)
                            {
                                // chat can't be carried on from where it stopped, so there is no Pause
                                download.SetChunksDone();

                                stage = DownloadStage.OutputFolder;
                                CheckOutputDirectory(log, Path.GetDirectoryName(outputFile));

                                cancellationToken.ThrowIfCancellationRequested();

                                stage = DownloadStage.Chat;
                                List<string> chatWarnings = new List<string>();
                                SaveChat(log, setStatus, setProgress, setIsIndeterminate, downloadParams, outputFile,
                                    chatWarnings, cancellationToken);

                                if (downloadParams.SaveVodInfo)
                                {
                                    SaveVodInfo(log, downloadParams, outputFile, chatWarnings);
                                }

                                return chatWarnings;
                            }

                            if (downloadParams.Video.IsClip)
                            {
                                DownloadClip(log, setStatus, setIsIndeterminate, downloadParams, outputFile, cancellationToken);

                                cancellationToken.ThrowIfCancellationRequested();

                                List<string> clipWarnings = new List<string>();

                                if (downloadParams.SaveVodInfo)
                                {
                                    SaveVodInfo(log, downloadParams, outputFile, clipWarnings);
                                }

                                return clipWarnings;
                            }

                            chunksUntouched = resuming;
                            stage = DownloadStage.VodAccess;
                            log(Environment.NewLine + Environment.NewLine + "Retrieving VOD access information...");
                            TwitchVideoAuthInfo vodAuthInfo = _apiService.GetVodAuthInfo(vodId);
                            log(" done!");

                            cancellationToken.ThrowIfCancellationRequested();

                            WriteVodAuthInfo(log, vodAuthInfo);

                            cancellationToken.ThrowIfCancellationRequested();

                            stage = DownloadStage.TempFolder;
                            CheckTempDirectory(log, tempDir, resuming);

                            cancellationToken.ThrowIfCancellationRequested();

                            stage = DownloadStage.Playlist;
                            log(Environment.NewLine + Environment.NewLine +
                                "Retrieving playlist information for all VOD qualities...");
                            Dictionary<TwitchVideoQuality, string> playlistInfo =
                                _apiService.GetPlaylistInfo(vodId, vodAuthInfo);
                            log(" done!");

                            cancellationToken.ThrowIfCancellationRequested();

                            WritePlaylistInfo(log, playlistInfo);

                            cancellationToken.ThrowIfCancellationRequested();

                            TwitchPlaylist vodPlaylist = GetVodPlaylist(log, tempDir, playlistInfo, quality);

                            cancellationToken.ThrowIfCancellationRequested();

                            CropInfo cropInfo = CropVodPlaylist(vodPlaylist, cropStart, cropEnd, cropStartTime,
                                cropEndTime);

                            cancellationToken.ThrowIfCancellationRequested();

                            stage = DownloadStage.DiskSpace;
                            CheckFreeSpace(log, setStatus, downloadId, downloadParams, tempDir, outputFile, cancellationToken);

                            stage = DownloadStage.Chunks;
                            var downloadWarnings = DownloadParts(log, setStatus, setProgress, download, vodPlaylist,
                                cancellationToken);

                            cancellationToken.ThrowIfCancellationRequested();

                            // joining uses up the chunks, so from here on it is finish or cancel
                            download.SetChunksDone();

                            if (!_processingGate.Wait(0))
                            {
                                setStatus(Strings.Status_WaitingForVideo);
                                setIsIndeterminate(true);
                                _processingGate.Wait(cancellationToken);
                            }

                            processing = true;
                            setIsIndeterminate(false);

                            stage = DownloadStage.OutputFolder;
                            CheckOutputDirectory(log, Path.GetDirectoryName(outputFile));

                            cancellationToken.ThrowIfCancellationRequested();

                            // A pause after an earlier join leaves a half-written join file behind.
                            FileSystem.DeleteFile(concatFile);

                            IEnumerable<string> processingWarnings;

                            string metadataFile = disableConversion ? null : WriteMetadata(log, downloadParams, tempDir);

                            // shortcut: a cropped start with MP4 chunks still needs the merged temp file, because ffmpeg
                            // seeks badly in a playlist of those; revisit if a newer ffmpeg does better
                            if (!disableConversion && (!cropInfo.CropStart || vodPlaylist.InitSegment == null))
                            {
                                stage = DownloadStage.Conversion;
                                try
                                {
                                    processingWarnings = _processingService.ConvertParts(log, setStatus, setProgress,
                                        setIsIndeterminate, vodPlaylist, outputFile, cropInfo, cancellationToken, metadataFile, keepTsOnFailure, quality.Codecs);
                                }
                                catch (Exception ex) when (ex is not OperationCanceledException && keepTsOnFailure)
                                {
                                    // the temp folder is wiped afterwards; keep the unconverted video instead of losing the download (#49)
                                    string fallbackFile = Path.ChangeExtension(outputFile, ".ts");
                                    _processingService.ConcatParts(log, setStatus, setProgress, vodPlaylist, fallbackFile, cancellationToken);
                                    log(Environment.NewLine + Environment.NewLine + "Conversion failed, kept unconverted video as '" + fallbackFile + "'");
                                    stage = DownloadStage.ConversionKeptTs;
                                    throw;
                                }
                            }
                            else
                            {
                                stage = DownloadStage.Joining;
                                processingWarnings = _processingService.ConcatParts(log, setStatus, setProgress,
                                    vodPlaylist, disableConversion ? outputFile : concatFile, cancellationToken);

                                if (!disableConversion)
                                {
                                    cancellationToken.ThrowIfCancellationRequested();
                                    stage = DownloadStage.Conversion;
                                    try
                                    {
                                        _processingService.ConvertVideo(log, setStatus, setProgress, setIsIndeterminate,
                                            concatFile, outputFile, cropInfo, cancellationToken, metadataFile, quality.Codecs);
                                    }
                                    catch (Exception ex) when (ex is not OperationCanceledException && keepTsOnFailure && File.Exists(concatFile))
                                    {
                                        // the temp folder is wiped afterwards; keep the merged video instead of losing the download (#49)
                                        string fallbackFile = Path.ChangeExtension(outputFile, ".ts");
                                        File.Move(concatFile, fallbackFile, true);
                                        log(Environment.NewLine + Environment.NewLine + "Conversion failed, kept unconverted video as '" + fallbackFile + "'");
                                        stage = DownloadStage.ConversionKeptTs;
                                        throw;
                                    }
                                }
                            }

                            stage = DownloadStage.Finishing;

                            List<string> warnings = new List<string>();
                            warnings.AddRange(downloadWarnings);
                            warnings.AddRange(processingWarnings);

                            // before compressing, which drops most captions
                            if (downloadParams.SaveSubtitles && !quality.IsAudioOnly)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                SaveSubtitles(log, setStatus, setIsIndeterminate, downloadParams, outputFile, tempDir, warnings,
                                    cancellationToken);
                            }

                            bool compress = downloadParams.Compress ??
                                            _preferencesService.CurrentPreferences.DownloadCompress;

                            if (compress && downloadParams.CanCompress)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                string compressWarning = _processingService.CompressVideo(log, setStatus, setProgress,
                                    setIsIndeterminate, outputFile, downloadParams.CroppedLength,
                                    _preferencesService.CurrentPreferences.DownloadCompressLevel,
                                    _preferencesService.CurrentPreferences.DownloadCompressEncoder, cancellationToken);
                                download.SetFileSize(new FileInfo(outputFile).Length);

                                if (compressWarning != null)
                                {
                                    warnings.Add(compressWarning);
                                }
                            }

                            if (downloadParams.DownloadChat)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                SaveChat(log, setStatus, setProgress, setIsIndeterminate, downloadParams, outputFile,
                                    warnings, cancellationToken);
                            }

                            if (downloadParams.SaveVodInfo)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                SaveVodInfo(log, downloadParams, outputFile, warnings);
                            }

                            return warnings;
                        }, cancellationToken);

                        Task continueTask = downloadVideoTask.ContinueWith((Task<IEnumerable<string>> task) =>
                        {
                            if (processing)
                            {
                                _processingGate.Release();
                            }

                            download.SetTransferring(false);
                            setIsIndeterminate(false);

                            bool pausing = task.IsCanceled && download.PauseRequested;
                            // the finished chunks are worth keeping: Resume carries on from them once the network is back
                            bool interrupted = task.IsFaulted && !download.CancelRequested &&
                                               KeepsChunks(stage, chunksUntouched);
                            download.PauseRequested = false;
                            download.CancelRequested = false;

                            string failureReason = null;

                            if (task.IsFaulted)
                            {
                                failureReason = GetFailureReason(stage, task.Exception);
                            }

                            if (!pausing && !interrupted)
                            {
                                log(Environment.NewLine + Environment.NewLine +
                                    "Starting temporary download folder cleanup!");
                                CleanUp(tempDir, log);

                                setProgress(100);
                            }

                            if (pausing)
                            {
                                setDownloadState(DownloadState.Paused);
                                log(Environment.NewLine + Environment.NewLine +
                                    "Download task was paused! Finished chunks are kept in '" + tempDir + "'.");
                            }
                            else if (interrupted)
                            {
                                download.SetFailureReason(failureReason);
                                setDownloadState(DownloadState.Paused);
                                log(Environment.NewLine + Environment.NewLine + "Download task was interrupted! (" +
                                    failureReason + ") Finished chunks are kept in '" + tempDir + "'.");
                                log(Environment.NewLine + Environment.NewLine + task.Exception);
                            }
                            else if (task.IsFaulted)
                            {
                                download.SetFailureReason(failureReason);
                                setDownloadState(DownloadState.Error);
                                log(Environment.NewLine + Environment.NewLine + "Download task ended with an error! (" +
                                    failureReason + ")");

                                if (task.Exception != null)
                                {
                                    log(Environment.NewLine + Environment.NewLine + task.Exception.ToString());
                                }
                            }
                            else if (task.IsCanceled)
                            {
                                setDownloadState(DownloadState.Canceled);
                                log(Environment.NewLine + Environment.NewLine + "Download task was canceled!");
                            }
                            else
                            {
                                var warnings = task.Result.ToArray();
                                if (warnings.Any())
                                {
                                    var warningsString = string.Join("\n", warnings.Distinct());
                                    setDownloadState(DownloadState.CompletedWithWarning);
                                    log(Environment.NewLine + Environment.NewLine +
                                        $"Download completed with warnings:\n{warningsString}");
                                }
                                else
                                {
                                    setDownloadState(DownloadState.Done);
                                    log(Environment.NewLine + Environment.NewLine +
                                        "Download task ended successfully!");
                                }
                            }

                            if (!_downloadTasks.TryRemove(downloadId, out DownloadTask downloadTask))
                            {
                                throw new ApplicationException("Could not remove download task with ID '" + downloadId +
                                                               "' from download task collection!");
                            }

                            // one with warnings stays, so they can be read
                            if (download.DownloadState == DownloadState.Done && _preferencesService.CurrentPreferences.DownloadRemoveCompleted)
                            {
                                _eventAggregator.GetEvent<RemoveDownloadEvent>().Publish(downloadId);
                            }

                            // the item may have just left the queue (done, failed, canceled)
                            SaveQueue();
                        });

                        if (_downloadTasks.TryAdd(downloadId,
                                new DownloadTask(downloadVideoTask, continueTask, cancellationTokenSource)))
                        {
                            // the state first: a download that fails at once must not be set back to "Downloading"
                            setDownloadState(DownloadState.Downloading);
                            downloadVideoTask.Start();
                        }
                    }
                }
                finally
                {
                    Monitor.Exit(_changeDownloadLockObject);
                }
            }
        }

        private void WriteDownloadInfo(Action<string> log, DownloadParameters downloadParams, string ffmpegFile,
            string tempDir)
        {
            log(Environment.NewLine + Environment.NewLine + "TWITCH LEECHER INFO");
            log(Environment.NewLine +
                "--------------------------------------------------------------------------------------------");
            log(Environment.NewLine + "Version: " + AssemblyUtil.Get.GetAssemblyVersion().Trim());

            log(Environment.NewLine + Environment.NewLine + "VOD INFO");
            log(Environment.NewLine +
                "--------------------------------------------------------------------------------------------");
            log(Environment.NewLine + "VOD ID: " + downloadParams.Video.Id);
            log(Environment.NewLine + "Selected Quality: " + downloadParams.SelectedQuality.DisplayString);
            log(Environment.NewLine + "Download Url: " + downloadParams.Video.Url);
            log(Environment.NewLine + "Crop Start: " + (downloadParams.CropStart
                ? "Yes (" + downloadParams.CropStartTime.ToDaylessString() + ")"
                : "No"));
            log(Environment.NewLine + "Crop End: " + (downloadParams.CropEnd
                ? "Yes (" + downloadParams.CropEndTime.ToDaylessString() + ")"
                : "No"));

            log(Environment.NewLine + Environment.NewLine + "OUTPUT INFO");
            log(Environment.NewLine +
                "--------------------------------------------------------------------------------------------");
            log(Environment.NewLine + "Disable Conversion: " + (downloadParams.DisableConversion ? "Yes" : "No"));
            log(Environment.NewLine + "Chat Only: " + (downloadParams.ChatOnly ? "Yes" : "No"));
            log(Environment.NewLine + "Output File: " + downloadParams.OutputPath);
            log(Environment.NewLine + "FFMPEG Path: " + ffmpegFile);
            log(Environment.NewLine + "Temporary Download Folder: " + tempDir);
        }

        private void WriteVodAuthInfo(Action<string> log, TwitchVideoAuthInfo vodAuthInfo)
        {
            log(Environment.NewLine + Environment.NewLine + "ACCESS INFO");
            log(Environment.NewLine +
                "--------------------------------------------------------------------------------------------");
            // the token holds the signed-in user's Twitch id, and people post this log in bug reports
            log(Environment.NewLine + "Token: " + (string.IsNullOrEmpty(vodAuthInfo.Token) ? "missing" : "received (hidden)"));
            log(Environment.NewLine + "Signature: " + (string.IsNullOrEmpty(vodAuthInfo.Signature) ? "missing" : "received (hidden)"));
            log(Environment.NewLine + "Sub-Only: " + (vodAuthInfo.SubOnly ? "Yes" : "No"));
            log(Environment.NewLine + "Privileged: " + (vodAuthInfo.Privileged ? "Yes" : "No"));
        }

        private void WritePlaylistInfo(Action<string> log, Dictionary<TwitchVideoQuality, string> playlistInfo)
        {
            log(Environment.NewLine + Environment.NewLine + "PLAYLIST INFO");
            log(Environment.NewLine +
                "--------------------------------------------------------------------------------------------");

            foreach (var entry in playlistInfo)
            {
                log(Environment.NewLine + "Playlist for quality '" + entry.Key.Name + "' is '" + entry.Value + "'");
            }
        }

        private string GetTempDir(string downloadId)
        {
            return Path.Combine(_preferencesService.CurrentPreferences.DownloadTempFolder, downloadId);
        }

        // Keeps the user name out of logs that users paste into bug reports.
        private static string HideUserFolder(string text)
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(home))
            {
                return text;
            }

            bool windows = OperatingSystem.IsWindows();

            return text.Replace(home, windows ? "%USERPROFILE%" : "~",
                windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }

        // Whether Resume can carry on from the finished chunks after this step failed.
        internal static bool KeepsChunks(DownloadStage stage, bool chunksUntouched)
        {
            return stage == DownloadStage.Chunks ||
                   (chunksUntouched && stage is DownloadStage.VodAccess or DownloadStage.Playlist or DownloadStage.DiskSpace);
        }

        private static string GetFailureText(DownloadStage stage)
        {
            switch (stage)
            {
                case DownloadStage.VodAccess: return Strings.Failure_VodAccess;
                case DownloadStage.TempFolder: return Strings.Failure_TempFolder;
                case DownloadStage.Playlist: return Strings.Failure_Playlist;
                case DownloadStage.DiskSpace: return Strings.Failure_DiskSpace;
                case DownloadStage.Chunks: return Strings.Failure_Network;
                case DownloadStage.OutputFolder: return Strings.Failure_OutputFolder;
                case DownloadStage.Conversion: return Strings.Failure_Conversion;
                case DownloadStage.ConversionKeptTs: return Strings.Failure_ConversionKeptTs;
                case DownloadStage.Joining: return Strings.Failure_Joining;
                case DownloadStage.Finishing: return Strings.Failure_Finishing;
                case DownloadStage.Chat: return Strings.Failure_Chat;
                default: return Strings.Failure_Start;
            }
        }

        internal static string GetFailureReason(DownloadStage stage, AggregateException exception)
        {
            Exception inner = exception?.Flatten().InnerException;

            if (inner is IOException && !(inner is FileNotFoundException))
            {
                return string.Format(Strings.Failure_Disk, inner.Message);
            }

            if (inner is HttpRequestException && stage != DownloadStage.Chunks)
            {
                return string.Format(Strings.Failure_WithNetwork, GetFailureText(stage));
            }

            return GetFailureText(stage);
        }

        // Title, channel, date and game chapters for the video file. It is only a nicety, so any failure just leaves it out.
        private string WriteMetadata(Action<string> log, DownloadParameters downloadParams, string tempDir)
        {
            try
            {
                TimeSpan from = downloadParams.CropStart ? downloadParams.CropStartTime : TimeSpan.Zero;
                TimeSpan to = downloadParams.CropEnd ? downloadParams.CropEndTime : downloadParams.Video.Length;
                List<(TimeSpan Start, string Game)> chapters = _apiService.GetChapters(downloadParams.Video.Id);

                string metadataFile = Path.Combine(tempDir, "metadata.txt");
                File.WriteAllText(metadataFile, VideoMetadata.Build(downloadParams.Video, chapters, from, to));

                log(Environment.NewLine + Environment.NewLine + "Video details prepared (" + chapters.Count + " game chapters on Twitch)");
                return metadataFile;
            }
            catch (Exception ex)
            {
                log(Environment.NewLine + Environment.NewLine + "Video details left out: " + ex.Message);
                return null;
            }
        }

        private void CheckTempDirectory(Action<string> log, string tempDir, bool resuming)
        {
            if (!Directory.Exists(tempDir))
            {
                log(Environment.NewLine + Environment.NewLine + "Creating temporary download directory '" + tempDir +
                    "'...");
                FileSystem.CreateDirectory(tempDir);
                log(" done!");
            }

            if (!resuming && Directory.EnumerateFileSystemEntries(tempDir).Any())
            {
                throw new ApplicationException("Temporary download directory '" + tempDir + "' is not empty!");
            }
        }

        private void CheckOutputDirectory(Action<string> log, string outputDir)
        {
            if (!Directory.Exists(outputDir))
            {
                log(Environment.NewLine + Environment.NewLine + "Creating output directory '" + outputDir + "'...");
                FileSystem.CreateDirectory(outputDir);
                log(" done!");
            }
        }

        private TwitchPlaylist GetVodPlaylist(Action<string> log, string tempDir,
            Dictionary<TwitchVideoQuality, string> playlistInfo, TwitchVideoQuality selectedQuality)
        {
            TwitchVideoQuality quality = playlistInfo.Keys.First(q => q.Equals(selectedQuality));

            string playlistUrl = playlistInfo[quality];

            log(Environment.NewLine + Environment.NewLine + "Playlist url for selected quality '" +
                quality.DisplayString + "' is '" + playlistUrl + "'");

            using (HttpRequestClient webClient = new HttpRequestClient())
            {
                log(Environment.NewLine + Environment.NewLine + "Retrieving playlist...");
                string playlistStr = webClient.DownloadString(playlistUrl);
                log(" done!");

                if (string.IsNullOrWhiteSpace(playlistStr))
                {
                    throw new ApplicationException("The playlist is empty!");
                }

                string urlPrefix = playlistUrl.Substring(0, playlistUrl.LastIndexOf("/") + 1);

                log(Environment.NewLine + "Parsing playlist...");
                TwitchPlaylist vodPlaylist = TwitchPlaylist.Parse(tempDir, playlistStr, urlPrefix);
                log(" done!");

                log(Environment.NewLine + "Number of video chunks: " + vodPlaylist.Count());

                return vodPlaylist;
            }
        }

        private CropInfo CropVodPlaylist(TwitchPlaylist vodPlaylist, bool cropStart, bool cropEnd,
            TimeSpan cropStartTime, TimeSpan cropEndTime)
        {
            double start = cropStartTime.TotalMilliseconds;
            double end = cropEndTime.TotalMilliseconds;
            double length = cropEndTime.TotalMilliseconds;

            if (cropStart)
            {
                length -= start;
            }

            start = Math.Round(start / 1000, 3);
            end = Math.Round(end / 1000, 3);
            length = Math.Round(length / 1000, 3);

            List<TwitchPlaylistPart> deleteStart = new List<TwitchPlaylistPart>();
            List<TwitchPlaylistPart> deleteEnd = new List<TwitchPlaylistPart>();

            if (cropStart)
            {
                double lengthSum = 0;

                foreach (TwitchPlaylistPart part in vodPlaylist)
                {
                    double partLength = part.Length;

                    // ffmpeg keeps the whole chunk when the start is at the very end of it, so that one goes too
                    if (lengthSum + partLength <= start + MIN_START_CHUNK_SECONDS)
                    {
                        lengthSum += partLength;
                        deleteStart.Add(part);
                    }
                    else
                    {
                        start = Math.Round(Math.Max(0, start - lengthSum), 3);
                        break;
                    }
                }
            }

            if (cropEnd)
            {
                double lengthSum = 0;

                foreach (TwitchPlaylistPart part in vodPlaylist)
                {
                    if (lengthSum >= end)
                    {
                        deleteEnd.Add(part);
                    }

                    lengthSum += part.Length;
                }
            }

            deleteStart.ForEach(part => { vodPlaylist.Remove(part); });

            deleteEnd.ForEach(part => { vodPlaylist.Remove(part); });

            return new CropInfo(cropStart, cropEnd, cropStart ? start : 0, length);
        }

        private IEnumerable<string> DownloadParts(Action<string> log, Action<string> setStatus,
            Action<double> setProgress,
            TwitchVideoDownload download,
            TwitchPlaylist vodPlaylist,
            CancellationToken cancellationToken)
        {
            var warnings = new ConcurrentBag<string>();
            int partsCount = vodPlaylist.Count;
            int maxConnectionCount = _preferencesService.CurrentPreferences.MaxConnectionCount;

            log(Environment.NewLine + Environment.NewLine + "Starting parallel video chunk download");
            log(Environment.NewLine + "Number of video chunks to download: " + partsCount);
            log(Environment.NewLine + "Maximum connection count: " + maxConnectionCount);

            setStatus(Strings.Status_Downloading);

            if (vodPlaylist.InitSegment != null && !File.Exists(vodPlaylist.InitSegment.LocalFile))
            {
                log(Environment.NewLine + Environment.NewLine + "Downloading VOD init segment...");
                DownloadInitSegment(vodPlaylist.InitSegment, log);
                log(" done!");
            }

            log(Environment.NewLine + Environment.NewLine + "Parallel video chunk download is running...");

            long completedPartDownloads = 0;

            // Chunks kept from before a pause count as done, but not towards the speed.
            foreach (TwitchPlaylistPart part in vodPlaylist.Where(p => File.Exists(p.LocalFile)))
            {
                completedPartDownloads++;
                download.AddDownloadedBytes(new FileInfo(part.LocalFile).Length,
                    (double)completedPartDownloads / partsCount);
            }

            if (completedPartDownloads > 0)
            {
                log(Environment.NewLine + "Chunks kept from before the pause: " + completedPartDownloads);
                setProgress((double)completedPartDownloads / partsCount * 100);
            }

            download.SetTransferring(true);

            Parallel.ForEach(vodPlaylist.Where(p => !File.Exists(p.LocalFile)).ToList(),
                new ParallelOptions()
                {
                    MaxDegreeOfParallelism = Math.Max(1, maxConnectionCount - 1),
                    CancellationToken = cancellationToken
                },
                (part, loopState) =>
                {
                    int retryCounter = 0;

                    bool success = false;

                    do
                    {
                        try
                        {
                            DateTime started = DateTime.UtcNow;
                            // Write then rename, so a chunk file on disk is always complete (resume trusts it).
                            string partFile = part.LocalFile + ".part";
                            // the token aborts requests that are in flight, so cancel and pause don't wait for them
                            long length = DownloadToFile(part.RemoteFile, partFile, cancellationToken);

                            _speedLimiter.Wait(length, _preferencesService.CurrentPreferences.DownloadMaxSpeed, started, cancellationToken);

                            File.Move(partFile, part.LocalFile, true);

                            long completed = Interlocked.Increment(ref completedPartDownloads);

                            download.AddDownloadedBytes(length, (double)completed / partsCount);
                            setProgress((double)completed / partsCount * 100);

                            success = true;
                        }
                        catch (Exception) when (cancellationToken.IsCancellationRequested)
                        {
                            // whatever a cut-off transfer throws, the loop only sees this as a cancel, not as an error
                            throw new OperationCanceledException(cancellationToken);
                        }
                        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException)
                        {
                            // 403/404/410: Twitch answers so for chunks it no longer has; other statuses (429, 5xx) are worth a retry
                            if (ex is HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone })
                            {
                                warnings.Add("Video contains missing frames");
                                log($"{Environment.NewLine}File '{part.RemoteFile}' is not available, skipping");

                                long completed = Interlocked.Increment(ref completedPartDownloads);

                                setProgress((double)completed / partsCount * 100);

                                success = true;
                                continue;
                            }

                            if (retryCounter < DOWNLOAD_RETRIES)
                            {
                                retryCounter++;
                                log(Environment.NewLine + Environment.NewLine + "Downloading file '" + part.RemoteFile +
                                    "' failed! Trying again in " + DOWNLOAD_RETRY_TIME + "s");
                                log(Environment.NewLine + ex);
                                Thread.Sleep(DOWNLOAD_RETRY_TIME * 1000);
                            }
                            else
                            {
                                // Out of retries: fail the download instead of spinning on this chunk forever.
                                throw;
                            }
                        }
                    } while (!success);

                    if (cancellationToken.IsCancellationRequested)
                    {
                        loopState.Stop();
                    }
                });

            download.SetTransferring(false);

            cancellationToken.ThrowIfCancellationRequested();

            setProgress(100);

            log(Environment.NewLine + Environment.NewLine + "Download of all video chunks complete!");
            return warnings;
        }

        // Straight to disk: holding whole chunks in memory adds up with several connections.
        private static long DownloadToFile(string url, string file, CancellationToken cancellationToken)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_httpClient.Timeout);

            using HttpResponseMessage response = _httpClient
                .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token).GetAwaiter().GetResult();
            response.EnsureSuccessStatusCode();

            using var output = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None);
            response.Content.CopyToAsync(output, timeout.Token).GetAwaiter().GetResult();
            return output.Length;
        }

        private void DownloadInitSegment(TwitchPlaylistPart initSegment, Action<string> log)
        {
            int retryCounter = 0;

            while (true)
            {
                try
                {
                    byte[] bytes = _httpClient.GetByteArrayAsync(initSegment.RemoteFile).GetAwaiter().GetResult();

                    string partFile = initSegment.LocalFile + ".part";
                    File.WriteAllBytes(partFile, bytes);
                    File.Move(partFile, initSegment.LocalFile, true);

                    return;
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
                {
                    if (retryCounter >= DOWNLOAD_RETRIES)
                    {
                        throw;
                    }

                    retryCounter++;
                    log(Environment.NewLine + Environment.NewLine + "Downloading init segment '" + initSegment.RemoteFile +
                        "' failed! Trying again in " + DOWNLOAD_RETRY_TIME + "s");
                    log(Environment.NewLine + ex);
                    Thread.Sleep(DOWNLOAD_RETRY_TIME * 1000);
                }
            }
        }

        // Clips are one small mp4: no playlist, chunks or ffmpeg step (#37)
        private void DownloadClip(Action<string> log, Action<string> setStatus, Action<bool> setIsIndeterminate,
            DownloadParameters downloadParams, string outputFile, CancellationToken cancellationToken)
        {
            setStatus(Strings.Status_Downloading);
            setIsIndeterminate(true);

            log(Environment.NewLine + Environment.NewLine + "Retrieving clip download URL...");
            // signed clip URLs expire, so get a fresh one when the download actually starts
            Dictionary<TwitchVideoQuality, string> qualities = _apiService.GetClipQualities(downloadParams.Video.Id);
            log(" done!");

            if (!qualities.TryGetValue(downloadParams.SelectedQuality, out string clipUrl))
            {
                throw new ApplicationException("Quality '" + downloadParams.SelectedQuality.DisplayString +
                                               "' is no longer available for this clip!");
            }

            CheckOutputDirectory(log, Path.GetDirectoryName(outputFile));

            string partFile = outputFile + ".part";

            log(Environment.NewLine + Environment.NewLine + "Downloading clip to '" + outputFile + "'...");

            try
            {
                using (HttpRequestClient webClient = new HttpRequestClient())
                {
                    webClient.DownloadFile(clipUrl, partFile, cancellationToken);
                }

                File.Move(partFile, outputFile, true);
            }
            catch
            {
                FileSystem.DeleteFile(partFile);
                throw;
            }

            log(" done!");
        }

        private void SaveChat(Action<string> log, Action<string> setStatus, Action<double> setProgress,
            Action<bool> setIsIndeterminate, DownloadParameters downloadParams, string outputFile,
            List<string> warnings, CancellationToken cancellationToken)
        {
            // same window as the video, so chat timestamps line up with the downloaded file
            TimeSpan from = downloadParams.CropStart ? downloadParams.CropStartTime : TimeSpan.Zero;
            TimeSpan to = downloadParams.CropEnd ? downloadParams.CropEndTime : downloadParams.Video.Length;
            ChatFormat format = downloadParams.ChatFormat;
            bool html = format == ChatFormat.Html || format == ChatFormat.HtmlEmbedded;
            string chatFile = downloadParams.ChatFile;

            setStatus(Strings.Status_SavingChat);
            setIsIndeterminate(false);
            setProgress(0);
            log(Environment.NewLine + Environment.NewLine + "Downloading chat to '" + chatFile + "'...");

            try
            {
                List<TwitchChatMessage> messages = _apiService.GetChatMessages(downloadParams.Video.Id, from, to,
                    offset =>
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        if (to > from)
                        {
                            setProgress((offset - from).TotalSeconds / (to - from).TotalSeconds * 100);
                        }
                    });

                Preferences prefs = _preferencesService.CurrentPreferences;

                if (format == ChatFormat.Json)
                {
                    File.WriteAllText(chatFile, ChatJson(downloadParams, messages, from, to, prefs.DownloadChatBadges));
                }
                else if (html)
                {
                    bool embed = downloadParams.ChatFormat == ChatFormat.HtmlEmbedded;
                    bool highRes = prefs.DownloadChatHighResEmotes;
                    Dictionary<string, string> emoteSources = embed ? DownloadEmotes(messages, log, cancellationToken, highRes) : null;
                    ChatExtras extras = GetChatExtras(downloadParams.Video.Id, messages, embed, prefs.DownloadChatBadges,
                        highRes, log, cancellationToken);

                    File.WriteAllText(chatFile,
                        ChatHtmlWriter.Write(downloadParams.Video.Title, messages, from, emoteSources, extras, highRes));
                }
                else
                {
                    // real time: the VOD's start (already local time) plus the message's offset into the VOD
                    bool realTime = _preferencesService.CurrentPreferences.DownloadChatRealTime;
                    File.WriteAllLines(chatFile, messages.Select(m =>
                        "[" + (realTime
                            ? (downloadParams.Video.RecordedDate + m.Offset).ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                            : (m.Offset - from).ToDaylessString()) + "] " + m.Name + ": " + m.Text));
                }

                log(" done! (" + messages.Count + " messages)");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (!downloadParams.ChatOnly)
            {
                // the video is already saved; losing chat should not fail the download
                warnings.Add("Chat could not be saved");
                log(Environment.NewLine + "Saving chat failed:" + Environment.NewLine + ex);
            }

            setProgress(100);
        }

        private void SaveSubtitles(Action<string> log, Action<string> setStatus, Action<bool> setIsIndeterminate,
            DownloadParameters downloadParams, string outputFile, string tempDir, List<string> warnings,
            CancellationToken cancellationToken)
        {
            string srtFile = Path.ChangeExtension(outputFile, ".srt");

            setStatus(Strings.Status_SavingSubtitles);
            setIsIndeterminate(true);
            log(Environment.NewLine + Environment.NewLine + "Saving subtitles to '" + srtFile + "'...");

            try
            {
                if (_processingService.SaveSubtitles(log, outputFile, downloadParams.SelectedQuality.Codecs, srtFile, tempDir,
                        downloadParams.CroppedLength, cancellationToken))
                {
                    log(Environment.NewLine + "Subtitles saved.");
                }
                else
                {
                    // most streams have none, so this is no warning
                    log(Environment.NewLine + TwitchVideoDownload.NO_CAPTIONS);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // the video is already saved; losing subtitles should not fail the download
                warnings.Add(TwitchVideoDownload.SUBTITLES_FAILED);
                log(Environment.NewLine + "Saving subtitles failed:" + Environment.NewLine + ex);
            }

            setIsIndeterminate(false);
        }

        private void SaveVodInfo(Action<string> log, DownloadParameters downloadParams, string outputFile,
            List<string> warnings)
        {
            string infoFile = Path.ChangeExtension(outputFile, ".info.json");

            log(Environment.NewLine + Environment.NewLine + "Saving VOD info to '" + infoFile + "'...");

            try
            {
                TwitchVideo video = downloadParams.Video;

                var info = new JsonObject
                {
                    ["title"] = video.Title,
                    ["channel"] = video.Channel,
                    ["id"] = video.Id,
                    ["url"] = video.Url?.ToString(),
                    ["recordedDate"] = video.RecordedDate.ToString("o"),
                    ["length"] = video.Length.ToString(@"hh\:mm\:ss"),
                    ["lengthSeconds"] = (int)video.Length.TotalSeconds,
                    ["views"] = video.Views,
                    ["quality"] = downloadParams.SelectedQuality.DisplayString,
                    ["cropStart"] = downloadParams.CropStart ? downloadParams.CropStartTime.ToString(@"hh\:mm\:ss") : null,
                    ["cropEnd"] = downloadParams.CropEnd ? downloadParams.CropEndTime.ToString(@"hh\:mm\:ss") : null,
                    ["downloadedLength"] = downloadParams.CroppedLength.ToString(@"hh\:mm\:ss"),
                    ["videoFile"] = Path.GetFileName(outputFile)
                };

                File.WriteAllText(infoFile, info.ToJsonString(IndentedJson));

                log(" done!");
            }
            catch (Exception ex)
            {
                // the video is already saved; losing the info file should not fail the download
                warnings.Add("VOD info could not be saved");
                log(Environment.NewLine + "Saving VOD info failed:" + Environment.NewLine + ex);
            }
        }

        // Raw chat for other tools: offsets are seconds from the start of the downloaded part, like the other formats
        private static readonly JsonSerializerOptions IndentedJson = new JsonSerializerOptions { WriteIndented = true };

        private static string ChatJson(DownloadParameters downloadParams, List<TwitchChatMessage> messages,
            TimeSpan from, TimeSpan to, bool badges)
        {
            TwitchVideo video = downloadParams.Video;

            var chat = new JsonObject
            {
                ["video"] = new JsonObject
                {
                    ["id"] = video.Id,
                    ["title"] = video.Title,
                    ["channel"] = video.Channel,
                    ["cropStart"] = from.ToDaylessString(),
                    ["cropEnd"] = to.ToDaylessString()
                },
                ["messages"] = new JsonArray(messages.Select(m => (JsonNode)new JsonObject
                {
                    ["offsetSeconds"] = Math.Round((m.Offset - from).TotalSeconds, 3),
                    ["timestamp"] = (m.Offset - from).ToDaylessString(),
                    ["name"] = m.Name,
                    ["color"] = m.Color,
                    ["text"] = m.Text,
                    ["badges"] = badges && m.Badges != null
                        ? new JsonArray(m.Badges.Select(badge => (JsonNode)badge).ToArray())
                        : null,
                    ["fragments"] = m.Fragments == null
                        ? null
                        : new JsonArray(m.Fragments.Select(f => (JsonNode)(f.EmoteId == null
                            ? new JsonObject { ["text"] = f.Text }
                            : new JsonObject { ["text"] = f.Text, ["emoteId"] = f.EmoteId })).ToArray())
                }).ToArray())
            };

            return chat.ToJsonString(IndentedJson);
        }

        // Downloads each distinct emote once as a data: URI so the HTML works offline; failed emotes are left out
        private static Dictionary<string, string> DownloadEmotes(List<TwitchChatMessage> messages, Action<string> log,
            CancellationToken cancellationToken, bool highRes)
        {
            List<string> ids = messages.SelectMany(m => m.Fragments)
                .Where(f => f.EmoteId != null).Select(f => f.EmoteId).Distinct().ToList();

            log(Environment.NewLine + "Embedding " + ids.Count + " emotes...");

            Dictionary<string, string> data = EmbedImages(ids.Select(id => ChatHtmlWriter.EmoteUrl(id, highRes)), log, cancellationToken);

            return ids.Where(id => data.ContainsKey(ChatHtmlWriter.EmoteUrl(id, highRes)))
                .ToDictionary(id => id, id => data[ChatHtmlWriter.EmoteUrl(id, highRes)]);
        }

        // Downloads images, a few at a time, as data: URIs by URL; failed ones are logged and left out
        private static Dictionary<string, string> EmbedImages(IEnumerable<string> urls, Action<string> log,
            CancellationToken cancellationToken)
        {
            ConcurrentDictionary<string, string> images = new ConcurrentDictionary<string, string>();

            Parallel.ForEach(urls.Distinct(), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = cancellationToken }, url =>
            {
                try
                {
                    using (HttpRequestClient client = new HttpRequestClient())
                    {
                        string base64 = Convert.ToBase64String(client.DownloadData(url, cancellationToken));
                        // animated emotes come back as GIF, so keep the server's type
                        string type = client.GetResponseHeader("Content-Type") ?? "image/png";
                        images[url] = "data:" + type + ";base64," + base64;
                    }
                }
                catch (Exception) when (cancellationToken.IsCancellationRequested)
                {
                    // a cancel in the middle of a reply isn't always an OperationCanceledException; reported once, below
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException)
                {
                    log(Environment.NewLine + "Image " + url + " could not be downloaded: " + ex.Message);
                }
            });

            cancellationToken.ThrowIfCancellationRequested();
            return new Dictionary<string, string>(images);
        }

        // The BTTV/FFZ/7TV emotes, badges and cheermotes this chat uses, embedded as data: URIs like the Twitch emotes
        // when asked. Extras are optional: a failed list or image just leaves those words as text, never loses the chat.
        private ChatExtras GetChatExtras(string vodId, List<TwitchChatMessage> messages, bool embed, bool badges,
            bool highRes, Action<string> log, CancellationToken cancellationToken)
        {
            ChatExtras all;

            try
            {
                all = _apiService.GetChatExtras(vodId, highRes);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // the chat matters more than its extra images
                log(Environment.NewLine + "Chat badges and BTTV/FFZ/7TV emotes left out: " + ex.Message);
                return null;
            }

            List<string> words = messages
                .SelectMany(m => m.Fragments ?? Enumerable.Empty<TwitchChatFragment>())
                .Where(f => f.EmoteId == null)
                .SelectMany(f => f.Text.Split(' '))
                .Distinct()
                .ToList();

            ChatExtras used = new ChatExtras();

            foreach (string word in words)
            {
                if (all.Emotes.TryGetValue(word, out ChatImage emote))
                {
                    used.Emotes[word] = emote;
                }
            }

            if (badges)
            {
                foreach (string badge in messages.SelectMany(m => m.Badges ?? Enumerable.Empty<string>()).Distinct())
                {
                    if (all.Badges.TryGetValue(badge, out ChatImage image))
                    {
                        used.Badges[badge] = image;
                    }
                }
            }

            foreach (KeyValuePair<string, List<CheerTier>> cheer in all.Cheermotes)
            {
                used.Cheermotes[cheer.Key] = cheer.Value;
            }

            log(Environment.NewLine + "BTTV/FFZ/7TV emotes: " + all.Emotes.Count + " for this channel, " + used.Emotes.Count +
                " used in the chat; badges shown: " + used.Badges.Count);

            if (embed)
            {
                // only the cheer tiers that appear: each word like "Cheer100" picks the highest tier at or below it
                List<(List<CheerTier> Tiers, int Index)> cheers = new List<(List<CheerTier>, int)>();

                foreach (string word in words)
                {
                    System.Text.RegularExpressions.Match cheer = System.Text.RegularExpressions.Regex.Match(word, "^([A-Za-z]+)([0-9]+)$");

                    if (cheer.Success && used.Cheermotes.TryGetValue(cheer.Groups[1].Value, out List<CheerTier> tiers) &&
                        int.TryParse(cheer.Groups[2].Value, out int bits))
                    {
                        int index = tiers.FindLastIndex(t => t.Bits <= bits);

                        if (index >= 0 && !cheers.Contains((tiers, index)))
                        {
                            cheers.Add((tiers, index));
                        }
                    }
                }

                Dictionary<string, string> data = EmbedImages(used.Emotes.Values.Concat(used.Badges.Values).Select(i => i.Src)
                    .Concat(cheers.Select(c => c.Tiers[c.Index].Src)), log, cancellationToken);

                foreach (Dictionary<string, ChatImage> images in new[] { used.Emotes, used.Badges })
                {
                    foreach (string code in images.Keys.ToList())
                    {
                        if (data.TryGetValue(images[code].Src, out string src))
                        {
                            images[code] = images[code] with { Src = src };
                        }
                        else
                        {
                            images.Remove(code);
                        }
                    }
                }

                // a cheer image that failed keeps its link
                foreach ((List<CheerTier> tiers, int index) in cheers)
                {
                    if (data.TryGetValue(tiers[index].Src, out string src))
                    {
                        tiers[index] = tiers[index] with { Src = src };
                    }
                }
            }

            return used;
        }

        // Fails early, before any chunk is downloaded, when a drive can't hold the download: the chunks on the temp
        // drive and the finished file on the output drive (twice on one drive when they share it). An unknown size passes;
        // the estimate uses the peak bitrate, so it errs on the large side.
        private void CheckFreeSpace(Action<string> log, Action<string> setStatus, string downloadId,
            DownloadParameters downloadParams, string tempDir, string outputFile, CancellationToken cancellationToken)
        {
            // a video still being converted needs room for its finished file too, and for the compressed copy
            List<TwitchVideoDownload> converting;

            lock (_changeDownloadLockObject)
            {
                converting = _downloads.Where(d => d.IsDownloading && d.Id != downloadId).ToList();
            }

            bool compress(TwitchVideoDownload d) => d.DownloadParams.Compress ?? _preferencesService.CurrentPreferences.DownloadCompress;

            string problem = FreeSpaceProblem(log, downloadParams, tempDir, outputFile,
                converting.Sum(d => d.DownloadParams.EstimatedSizeBytes * (compress(d) ? 2 : 1)));

            if (problem != null && converting.Count > 0)
            {
                log(Environment.NewLine + "Waiting until the video before it is finished and its temporary files are gone.");
                setStatus(Strings.Status_WaitingForSpace);

                Task.WaitAll(converting.Select(d => _downloadTasks.TryGetValue(d.Id, out DownloadTask t) ? t.ContinueTask : Task.CompletedTask)
                    .ToArray(), cancellationToken);

                problem = FreeSpaceProblem(log, downloadParams, tempDir, outputFile, 0);
            }

            if (problem != null)
            {
                throw new ApplicationException(problem);
            }
        }

        // null = enough space. reserved: bytes another download may still need, on whichever of the drives.
        private static string FreeSpaceProblem(Action<string> log, DownloadParameters downloadParams, string tempDir,
            string outputFile, long reserved)
        {
            long size = downloadParams.EstimatedSizeBytes;
            DriveInfo tempDrive = DriveOf(tempDir);
            DriveInfo outputDrive = DriveOf(outputFile);

            if (size <= 0 || tempDrive == null || outputDrive == null)
            {
                return null;
            }

            var needed = new Dictionary<string, (DriveInfo Drive, long Bytes)>();
            // chunks kept from before a pause are already on the drive
            long kept = Directory.Exists(tempDir)
                ? new DirectoryInfo(tempDir).EnumerateFiles().Sum(f => f.Length)
                : 0;
            needed[tempDrive.Name] = (tempDrive, Math.Max(0, size - kept));
            needed[outputDrive.Name] = (outputDrive, (needed.TryGetValue(outputDrive.Name, out var already) ? already.Bytes : 0) + size);

            foreach ((DriveInfo drive, long own) in needed.Values)
            {
                long bytes = own + reserved;
                long free = drive.AvailableFreeSpace;
                log(Environment.NewLine + Environment.NewLine + "Free space on " + drive.Name + ": about " + Gigabytes(bytes) +
                    " needed, " + Gigabytes(free) + " free");

                if (free < bytes)
                {
                    return "Not enough free space on " + drive.Name + " for this download: it needs about " +
                           Gigabytes(bytes) + ", and " + Gigabytes(free) + " is free.";
                }
            }

            return null;
        }

        // the most specific mounted drive holding the path (on Linux "/" is rarely the right answer on its own)
        private static DriveInfo DriveOf(string path)
        {
            try
            {
                string full = Path.GetFullPath(path);
                StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

                return DriveInfo.GetDrives()
                    .Where(d => d.IsReady && full.StartsWith(d.RootDirectory.FullName, comparison))
                    .OrderByDescending(d => d.RootDirectory.FullName.Length)
                    .FirstOrDefault();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // can't tell which drive: let the download go ahead rather than block it
                return null;
            }
        }

        private static string Gigabytes(long bytes)
        {
            return (bytes / 1024.0 / 1024.0 / 1024.0).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + " GB";
        }

        private void CleanUp(string directory, Action<string> log)
        {
            try
            {
                log(Environment.NewLine + "Deleting directory '" + directory + "'...");
                FileSystem.DeleteDirectory(directory);
                log(" done!");
            }
            catch
            {
            }
        }

        public void Cancel(string id)
        {
            lock (_changeDownloadLockObject)
            {
                TwitchVideoDownload download = _downloads.FirstOrDefault(d => d.Id == id);

                if (_downloadTasks.TryGetValue(id, out DownloadTask downloadTask))
                {
                    // Shown on the card while in-flight requests stop and the temp folder is cleaned up
                    if (download != null)
                    {
                        download.CancelRequested = true;
                    }

                    downloadTask.CancellationTokenSource.Cancel();
                }
                else if (download?.DownloadState == DownloadState.Queued)
                {
                    // no task to stop, but a resumed download still has its chunks
                    CleanUp(GetTempDir(id), _ => { });
                    download.SetDownloadState(DownloadState.Canceled);
                    SaveQueue();
                }
            }
        }

        public void Retry(string id)
        {
            if (_paused)
            {
                return;
            }

            lock (_changeDownloadLockObject)
            {
                if (!_downloadTasks.TryGetValue(id, out DownloadTask downloadTask))
                {
                    TwitchVideoDownload download = _downloads.Where(d => d.Id == id).FirstOrDefault();

                    if (download != null && (download.DownloadState == DownloadState.Canceled ||
                                             download.DownloadState == DownloadState.Error))
                    {
                        download.ResetLog();
                        download.ResetTransfer();
                        download.SetProgress(0);
                        download.SetDownloadState(DownloadState.Queued);
                        download.SetStatus(Strings.Status_Initializing);
                        SaveQueue();
                    }
                }
            }
        }

        public void Remove(string id)
        {
            lock (_changeDownloadLockObject)
            {
                if (!_downloadTasks.TryGetValue(id, out DownloadTask downloadTask))
                {
                    TwitchVideoDownload download = _downloads.Where(d => d.Id == id).FirstOrDefault();

                    if (download != null)
                    {
                        // paused, or resumed and waiting in the queue: the chunks fetched so far are still there
                        CleanUp(GetTempDir(id), _ => { });

                        _downloads.Remove(download);
                    }
                }
            }
        }

        public void Pause(string id)
        {
            lock (_changeDownloadLockObject)
            {
                TwitchVideoDownload download = _downloads.FirstOrDefault(d => d.Id == id);

                if (download == null)
                {
                    return;
                }

                if (download.DownloadState == DownloadState.Queued)
                {
                    download.SetDownloadState(DownloadState.Paused);
                    SaveQueue();
                }
                else if (download.CanPause &&
                         _downloadTasks.TryGetValue(id, out DownloadTask downloadTask))
                {
                    // The continuation sees PauseRequested and parks the item as Paused, keeping its chunks.
                    download.PauseRequested = true;
                    download.SetStatus(Strings.Downloads_Pausing);
                    downloadTask.CancellationTokenSource.Cancel();
                }
            }
        }

        public void Resume(string id)
        {
            lock (_changeDownloadLockObject)
            {
                TwitchVideoDownload download = _downloads.FirstOrDefault(d => d.Id == id);

                // A task still in the collection is the paused one finishing up; resume after it is gone.
                if (download != null && download.DownloadState == DownloadState.Paused &&
                    !_downloadTasks.ContainsKey(id))
                {
                    download.DownloadParams.WaitForSchedule = false;
                    download.SetDownloadState(DownloadState.Queued);
                    SaveQueue();
                }
            }
        }

        public void MoveUp(string id)
        {
            lock (_changeDownloadLockObject)
            {
                int index = _downloads.IndexOf(_downloads.FirstOrDefault(d => d.Id == id));

                // Swap with the nearest waiting item above; finished or running items don't affect queue order.
                for (int target = index - 1; target >= 0; target--)
                {
                    DownloadState state = _downloads[target].DownloadState;

                    if (state == DownloadState.Queued || state == DownloadState.Paused)
                    {
                        _downloads.Move(index, target);
                        return;
                    }
                }
            }
        }

        public void ClearFinished()
        {
            lock (_changeDownloadLockObject)
            {
                foreach (TwitchVideoDownload download in _downloads
                             .Where(d => d.IsFinished && !_downloadTasks.ContainsKey(d.Id)).ToList())
                {
                    _downloads.Remove(download);
                }
            }
        }

        public void Pause()
        {
            _paused = true;
            _downloadTimer.Change(Timeout.Infinite, Timeout.Infinite);
        }

        public void Resume()
        {
            _paused = false;
            _downloadTimer.Change(0, TIMER_INTERVALL);
        }

        public bool CanShutdown()
        {
            Monitor.Enter(_changeDownloadLockObject);

            try
            {
                return !_downloads.Where(d =>
                    d.DownloadState == DownloadState.Downloading || d.DownloadState == DownloadState.Queued ||
                    d.DownloadState == DownloadState.Paused).Any();
            }
            finally
            {
                Monitor.Exit(_changeDownloadLockObject);
            }
        }

        public void Shutdown()
        {
            Pause();

            foreach (DownloadTask downloadTask in _downloadTasks.Values)
            {
                downloadTask.CancellationTokenSource.Cancel();
            }

            List<Task> tasks = _downloadTasks.Values.Select(v => v.Task).ToList();
            tasks.AddRange(_downloadTasks.Values.Select(v => v.ContinueTask).ToList());

            try
            {
                Task.WaitAll(tasks.ToArray());
            }
            catch (Exception)
            {
                // Don't care about aborted tasks
            }

            List<string> toRemove = _downloads.Select(d => d.Id).ToList();

            foreach (string id in toRemove)
            {
                Remove(id);
            }
        }

        public void StopForExit()
        {
            Pause();

            List<Task> tasks = new List<Task>();

            lock (_changeDownloadLockObject)
            {
                _stoppedForExit.UnionWith(_downloads.Where(IsUnfinished).Select(d => d.Id));

                foreach (KeyValuePair<string, DownloadTask> entry in _downloadTasks)
                {
                    TwitchVideoDownload download = _downloads.FirstOrDefault(d => d.Id == entry.Key);

                    // parked as paused, so it keeps its chunks and its place in the saved queue
                    if (download != null && !download.CancelRequested)
                    {
                        download.PauseRequested = true;
                    }

                    entry.Value.CancellationTokenSource.Cancel();
                    tasks.Add(entry.Value.ContinueTask);
                }
            }

            // a request that ignores the cancel must not keep the closed app alive
            Task.WaitAll(tasks.ToArray(), TimeSpan.FromSeconds(10));

            if (_persistQueue)
            {
                WriteQueue();
            }
        }

        public void Restore()
        {
            if (_persistQueue)
            {
                return;
            }

            SavedDownloadQueue saved = null;
            string file = QueueFile;

            try
            {
                if (File.Exists(file))
                {
                    saved = JsonSerializer.Deserialize(ReadQueueFile(file), SavedDownloadQueueJson.Default.SavedDownloadQueue);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // still locked: the saved queue is probably fine, so don't save over it in this run
                return;
            }
            catch (JsonException)
            {
                // keep the unreadable file for inspection; the next save would overwrite it
                TryCopy(file, file + ".bak");
            }

            _persistQueue = true;

            foreach (SavedDownload item in saved?.Downloads ?? new List<SavedDownload>())
            {
                try
                {
                    if (item == null || !item.HasValidId)
                    {
                        continue;
                    }

                    TwitchVideoDownload download = item.ToDownload();

                    lock (_changeDownloadLockObject)
                    {
                        if (_downloads.Any(d => d.Id == download.Id) || IsFileNameUsed(download.DownloadParams.OutputPath))
                        {
                            continue;
                        }

                        Preferences prefs = _preferencesService.CurrentPreferences;

                        // paused unless the user chose otherwise, so nothing starts by itself (a metered link, or a start with Windows)
                        if (!prefs.AppResumeOnStartup || !item.Unfinished)
                        {
                            download.SetDownloadState(DownloadState.Paused);
                        }
                        else if (item.StartedBySchedule)
                        {
                            // the schedule's window may have closed while the app was
                            if (prefs.SchedulePauseAtEnd && !DownloadSchedule.IsOpen(prefs, DateTime.Now))
                            {
                                download.DownloadParams.WaitForSchedule = true;
                                download.SetDownloadState(DownloadState.Paused);
                            }
                            else
                            {
                                download.DownloadParams.StartedBySchedule = true;
                            }
                        }

                        _downloads.Add(download);
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or FormatException)
                {
                    // one bad entry must not lose the rest
                }
            }
        }

        // a virus scanner or backup can hold the file for a moment, above all when the app starts with the computer
        private static string ReadQueueFile(string file)
        {
            const int attempts = 5;

            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    return File.ReadAllText(file);
                }
                catch (Exception ex) when (attempt < attempts && ex is IOException or UnauthorizedAccessException)
                {
                    Thread.Sleep(200);
                }
            }
        }

        private string QueueFile => Path.Combine(_folderService.GetAppDataFolder(), QUEUE_FILE);

        // the queue is saved a second after the last change, so a burst of changes writes once
        private void SaveQueue()
        {
            if (_persistQueue)
            {
                _saveQueueTimer.Change(QUEUE_SAVE_DELAY, Timeout.Infinite);
            }
        }

        private void WriteQueue()
        {
            try
            {
                SavedDownloadQueue queue = new SavedDownloadQueue();

                lock (_changeDownloadLockObject)
                {
                    foreach (TwitchVideoDownload d in _downloads.Where(d =>
                                 d.DownloadState == DownloadState.Downloading || d.DownloadState == DownloadState.Queued ||
                                 d.DownloadState == DownloadState.Paused))
                    {
                        SavedDownload saved = SavedDownload.From(d);
                        saved.Unfinished = _stoppedForExit.Contains(d.Id) || IsUnfinished(d);
                        queue.Downloads.Add(saved);
                    }
                }

                string file = QueueFile;
                Directory.CreateDirectory(Path.GetDirectoryName(file));

                // write then move, so a crash never leaves a half-written queue
                string tempFile = file + ".tmp";
                File.WriteAllText(tempFile, JsonSerializer.Serialize(queue, SavedDownloadQueueJson.Default.SavedDownloadQueue));
                File.Move(tempFile, file, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // shortcut: a failed save is dropped silently (the queue just isn't kept), add logging if it ever matters
            }
        }

        // one the user is just pausing or canceling does not count
        private static bool IsUnfinished(TwitchVideoDownload download) =>
            !download.PauseRequested && !download.CancelRequested &&
            download.DownloadState is DownloadState.Downloading or DownloadState.Queued;

        private static void TryCopy(string source, string target)
        {
            try
            {
                File.Copy(source, target, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        public bool IsFileNameUsed(string fullPath)
        {
            IEnumerable<TwitchVideoDownload> downloads = _downloads.Where(d =>
                d.DownloadState == DownloadState.Downloading || d.DownloadState == DownloadState.Queued ||
                d.DownloadState == DownloadState.Paused);

            foreach (TwitchVideoDownload download in downloads)
            {
                if (download.DownloadParams.OutputPath.Equals(fullPath, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private void FireDownloadsCountChanged()
        {
            _eventAggregator.GetEvent<DownloadsCountChangedEvent>().Publish(_downloads != null ? _downloads.Count : 0);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (!disposedValue)
            {
                if (disposing)
                {
                    _downloadTimer.Dispose();
                    _saveQueueTimer.Dispose();
                }

                _downloads = null;
                _downloadTasks = null;

                disposedValue = true;
            }
        }

        public void Dispose()
        {
            Dispose(true);
        }

        #endregion Methods

        #region EventHandlers

        private void Downloads_CollectionChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            FireDownloadsCountChanged();
            SaveQueue();
        }

        #endregion EventHandlers
    }
}