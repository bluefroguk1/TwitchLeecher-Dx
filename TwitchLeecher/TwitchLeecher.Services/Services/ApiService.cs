using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using TwitchLeecher.Core.Constants;
using TwitchLeecher.Core.Enums;
using TwitchLeecher.Core.Models;
using TwitchLeecher.Services.Interfaces;
using TwitchLeecher.Shared.Events;
using TwitchLeecher.Shared.Extensions;

namespace TwitchLeecher.Services.Services
{
    internal class ApiService : IApiService
    {
        #region Constants

        private const string GQL_URL = "https://gql.twitch.tv/gql";

        // persisted query the Twitch web player uses to page through VOD chat
        private const string CHAT_OPERATION = "VideoCommentsByOffsetOrCursor";
        // persisted query the Twitch web player uses for a video's chapters (its game changes)
        private const string CHAPTERS_OPERATION = "VideoPlayer_ChapterSelectButtonVideo";
        private const string CHAPTERS_QUERY_HASH = "71835d5ef425e154bf282453a926d99b328cdc5e32f36d3a209d0f4778b41203";
        private const string CHAT_QUERY_HASH = "b70a3591ff0f4e0313d126c6a1502d79a1c02baebb288227c582044aa76adf6a";
        private const string AUTH_URL = "https://id.twitch.tv/oauth2/validate";
        private const string REVOKE_URL = "https://id.twitch.tv/oauth2/revoke";
        private const string USERS_URL = "https://api.twitch.tv/helix/users";
        private const string STREAMS_URL = "https://api.twitch.tv/helix/streams";
        private const string VIDEOS_URL = "https://api.twitch.tv/helix/videos";
        private const string CLIPS_URL = "https://api.twitch.tv/helix/clips";
        // v2 + supported_codecs is what the Twitch web player uses; v1 never lists HEVC/AV1 renditions (#48)
        private const string PLAYLISTS_URL = "https://usher.ttvnw.net/vod/v2/{0}.m3u8";

        private const string PROCESSING_THUMBNAIL =
            "https://vod-secure.twitch.tv/_404/404_processing_320x180.png";

        private const int TWITCH_MAX_LOAD_LIMIT = 100;

        #endregion Constants

        #region Fields

        private readonly IRuntimeDataService _runtimeDataService;

        private readonly Regex _rxGroup = new Regex("GROUP-ID\\=\"(?<group>.*?)\\\"");
        private readonly Regex _rxName = new Regex("NAME\\=\"(?<name>.*?)\\\"");
        private readonly Regex _rxResolution = new Regex("RESOLUTION\\=(?<resolution>.*?),");
        private readonly Regex _rxVariantId = new Regex("STABLE-VARIANT-ID\\=\"(?<id>.*?)\"");
        private readonly Regex _rxIvsName = new Regex("IVS-NAME\\=\"(?<name>.*?)\"");
        private readonly Regex _rxCodecs = new Regex("CODECS\\=\"(?<codecs>.*?)\"");
        private readonly Regex _rxBandwidth = new Regex("(?<![A-Z-])BANDWIDTH\\=(?<bandwidth>\\d+)");
        private IPreferencesService _preferencesService;
        private readonly ILogService _logService;
        // set by the hourly check, until the user signs in again
        private volatile string _rejectedSubOnlyToken;

        private readonly object _nextRequestLock = new object();
        private DateTime? _nextRequest;
        private readonly IEventAggregator _eventAggregator;

        #endregion Fields

        #region Constructors

        public ApiService(
            IRuntimeDataService runtimeDataService,
            IPreferencesService preferencesService,
            ILogService logService,
            IEventAggregator eventAggregator
        )
        {
            _runtimeDataService = runtimeDataService;
            _preferencesService = preferencesService;
            _logService = logService;
            _eventAggregator = eventAggregator;
        }

        #endregion Constructors

        #region Methods

        private HttpRequestClient CreateWebClientWithEncoding()
        {
            return new HttpRequestClient();
        }

        private HttpRequestClient CreateApiWebClient()
        {
            HttpRequestClient wc = CreateWebClientWithEncoding();
            wc.AddHeader("Client-ID", Constants.ClientId);
            wc.AddHeader(
                "Authorization",
                $"Bearer {_runtimeDataService.RuntimeData.AuthInfo.AccessToken}"
            );

            return wc;
        }

        private HttpRequestClient CreateGqlWebClient()
        {
            HttpRequestClient wc = CreateWebClientWithEncoding();
            wc.AddHeader("Client-ID", Constants.ClientIdWeb);

            string accessTokenSubOnly = _runtimeDataService.RuntimeData.AuthInfo.AccessTokenSubOnly;

            // Twitch refuses the whole request when the token is dead; without one, public videos still work
            if (!string.IsNullOrWhiteSpace(accessTokenSubOnly) && accessTokenSubOnly != _rejectedSubOnlyToken)
            {
                wc.AddHeader("Authorization", $"OAuth {accessTokenSubOnly}");
            }

            return wc;
        }

        // Twitch sometimes answers the first request after a start with status 200 and an empty "data" object, without
        // an error. The same request works a moment later. (A video that doesn't exist gives a field with null.)
        private static string QueryGql(HttpRequestClient wc, string request)
        {
            const int maxTries = 4;

            for (int attempt = 1; ; attempt++)
            {
                string reply = wc.UploadString(GQL_URL, request);

                if (attempt == maxTries || !IsEmptyGqlReply(reply))
                {
                    return reply;
                }

                Thread.Sleep(500 * attempt);
            }
        }

        private static bool IsEmptyGqlReply(string reply)
        {
            JsonObject json = JsonNodeExtensions.ParseObject(reply);
            return json["data"] is JsonObject { Count: 0 } && json["errors"] is null;
        }

        private void SetNextRequestTime(HttpRequestClient wc)
        {
            string remainingStr = wc.GetResponseHeader("Ratelimit-Remaining");
            string resetStr = wc.GetResponseHeader("Ratelimit-Reset");

            // Only block further requests once the bucket is empty. While requests remain,
            // _nextRequest is left untouched (a stale or concurrent response must not
            // overwrite a pending wait).
            if (
                long.TryParse(remainingStr, out long remaining)
                && remaining <= 0
                && long.TryParse(resetStr, out long reset)
            )
            {
                DateTime next = DateTimeOffset.FromUnixTimeSeconds(reset).UtcDateTime;

                lock (_nextRequestLock)
                {
                    if (_nextRequest == null || next > _nextRequest.Value)
                    {
                        _nextRequest = next;
                    }
                }
            }
        }

        private void WaitForNextRequest()
        {
            DateTime? next;

            lock (_nextRequestLock)
            {
                next = _nextRequest;
            }

            if (next == null)
            {
                return;
            }

            DateTime utcNow = DateTime.UtcNow;

            if (utcNow < next.Value)
            {
                Thread.Sleep((int)Math.Ceiling((next.Value - utcNow).TotalMilliseconds));
            }
        }

        public bool? CheckToken(string accessToken, bool subOnly)
        {
            if (string.IsNullOrWhiteSpace(accessToken))
            {
                return false;
            }

            using (HttpRequestClient webClient = CreateWebClientWithEncoding())
            {
                webClient.AddHeader("Authorization", $"Bearer {accessToken}");

                try
                {
                    JsonObject json = JsonNodeExtensions.ParseObject(webClient.DownloadString(AUTH_URL));
                    string clientId = json.Value<string>("client_id");
                    string expected = subOnly ? Constants.ClientIdWeb : Constants.ClientId;

                    return !string.IsNullOrWhiteSpace(json.Value<string>("user_id")) &&
                           string.Equals(clientId, expected, StringComparison.OrdinalIgnoreCase);
                }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
                {
                    if (subOnly)
                    {
                        _rejectedSubOnlyToken = accessToken;
                    }

                    return false;
                }
                catch (Exception)
                {
                    // network or Twitch trouble: don't tell the user their login is broken
                    return null;
                }
            }
        }

        public string SignedInLogin { get; private set; }

        public bool? ValidateAuthentication(string accessToken, bool subOnly)
        {
            if (string.IsNullOrWhiteSpace(accessToken))
            {
                return false;
            }

            using (HttpRequestClient webClient = CreateWebClientWithEncoding())
            {
                webClient.AddHeader("Authorization", $"Bearer {accessToken}");

                string jsonStr = null;

                try
                {
                    jsonStr = webClient.DownloadString(AUTH_URL);
                }
                catch (HttpRequestException ex)
                {
                    // only 401 means the token is bad; anything else is network or Twitch trouble
                    return ex.StatusCode == HttpStatusCode.Unauthorized ? false : null;
                }

                JsonObject json;

                try
                {
                    json = JsonNodeExtensions.ParseObject(jsonStr);
                }
                catch (JsonException)
                {
                    // empty or not from Twitch, e.g. the login page of a public Wi-Fi
                    return null;
                }

                if (json != null)
                {
                    string login = json.Value<string>("login");
                    string userId = json.Value<string>("user_id");
                    string clientId = json.Value<string>("client_id");

                    string checkClientId = subOnly ? Constants.ClientIdWeb : Constants.ClientId;

                    if (
                        !string.IsNullOrWhiteSpace(login)
                        && !string.IsNullOrWhiteSpace(userId)
                        && !string.IsNullOrWhiteSpace(clientId)
                        && clientId.Equals(checkClientId, StringComparison.OrdinalIgnoreCase)
                    )
                    {
                        if (!subOnly)
                        {
                            SignedInLogin = login;
                        }

                        return true;
                    }
                }
            }

            return false;
        }

        public void RevokeAuthentication(string accessToken, bool subOnly)
        {
            if (string.IsNullOrWhiteSpace(accessToken))
            {
                return;
            }

            using (HttpRequestClient webClient = CreateWebClientWithEncoding())
            {
                webClient.AddQuery(
                    "client_id",
                    subOnly ? Constants.ClientIdWeb : Constants.ClientId
                );
                webClient.AddQuery("token", accessToken);

                try
                {
                    _ = webClient.UploadString(REVOKE_URL, string.Empty);
                }
                catch (HttpRequestException)
                {
                    // Ignore potentionally failed revoke requests
                }
            }
        }

        public bool ChannelExists(string channel)
        {
            if (string.IsNullOrWhiteSpace(channel))
            {
                throw new ArgumentNullException(nameof(channel));
            }

            return GetChannelIdByName(channel) != null;
        }

        public DateTime? GetLiveStreamStart(string channel)
        {
            if (string.IsNullOrWhiteSpace(channel))
            {
                throw new ArgumentNullException(nameof(channel));
            }

            using (HttpRequestClient webClient = CreateApiWebClient())
            {
                webClient.AddQuery("user_login", channel);

                WaitForNextRequest();

                string result = webClient.DownloadString(STREAMS_URL);

                SetNextRequestTime(webClient);

                JsonArray streams = JsonNodeExtensions.ParseObject(result).Value<JsonArray>("data");
                JsonNode stream = streams?.FirstOrDefault(s => s.Value<string>("type") == "live");
                string startedAt = stream?.Value<string>("started_at");

                if (string.IsNullOrWhiteSpace(startedAt))
                {
                    return null;
                }

                return DateTime.Parse(startedAt, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
            }
        }

        public string GetChannelIdByName(string channel)
        {
            if (string.IsNullOrWhiteSpace(channel))
            {
                throw new ArgumentNullException(nameof(channel));
            }

            using (HttpRequestClient webClient = CreateApiWebClient())
            {
                webClient.AddQuery("login", channel);

                string result = null;

                try
                {
                    WaitForNextRequest();

                    result = webClient.DownloadString(USERS_URL);

                    SetNextRequestTime(webClient);
                }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.BadRequest)
                {
                    // not a possible channel name; any other error says nothing about the channel, so callers get it
                    return null;
                }

                if (!string.IsNullOrWhiteSpace(result))
                {
                    JsonObject searchResultJson = JsonNodeExtensions.ParseObject(result);

                    JsonArray usersJson = searchResultJson.Value<JsonArray>("data");

                    if (usersJson != null && usersJson.HasValues())
                    {
                        JsonNode userJson = usersJson.FirstOrDefault();

                        if (userJson != null)
                        {
                            string id = userJson.Value<string>("id");

                            if (!string.IsNullOrWhiteSpace(id))
                            {
                                return id;
                            }
                        }
                    }
                }

                return null;
            }
        }

        public (string DisplayName, string ProfileImageUrl)? GetChannelInfo(string channel)
        {
            if (string.IsNullOrWhiteSpace(channel))
            {
                throw new ArgumentNullException(nameof(channel));
            }

            using (HttpRequestClient webClient = CreateApiWebClient())
            {
                webClient.AddQuery("login", channel);

                string result;

                try
                {
                    WaitForNextRequest();

                    result = webClient.DownloadString(USERS_URL);

                    SetNextRequestTime(webClient);
                }
                catch (HttpRequestException)
                {
                    return null;
                }

                JsonNode userJson = string.IsNullOrWhiteSpace(result)
                    ? null
                    : JsonNodeExtensions.ParseObject(result).Value<JsonArray>("data")?.FirstOrDefault();

                if (userJson == null)
                {
                    return null;
                }

                return (userJson.Value<string>("display_name"), userJson.Value<string>("profile_image_url"));
            }
        }

        public ObservableCollection<TwitchVideo> Search(SearchParameters searchParams)
        {
            if (searchParams == null)
            {
                throw new ArgumentNullException(nameof(searchParams));
            }

            Debug.Assert(searchParams.SearchType != null, "searchParams.SearchType != null");
            SearchType searchType = searchParams.SearchType.Value;

            if (searchType == SearchType.Channel)
            {
                return SearchChannel(
                    GetChannelIdByName(searchParams.Channel),
                    searchParams.VideoType,
                    searchParams.LoadLimitType,
                    searchParams.LoadFrom.Value,
                    searchParams.LoadTo.Value,
                    searchParams.LoadLastVods
                );
            }
            else if (searchType == SearchType.Urls)
            {
                return SearchUrls(searchParams.Urls);
            }
            else if (searchType == SearchType.Favorites)
            {
                return SearchFavorites(
                    searchParams.VideoType,
                    searchParams.LoadFrom.Value,
                    searchParams.LoadTo.Value
                );
            }
            else
            {
                return SearchIds(searchParams.Ids);
            }
        }

        private ObservableCollection<TwitchVideo> SearchFavorites(
            VideoType videoType,
            DateTime loadFrom,
            DateTime loadTo
        )
        {
            string[] favoriteChannels =
                _preferencesService.CurrentPreferences.SearchFavouriteChannels.ToArray();
            Dictionary<string, string> channelIds = GetChannelIdsByName(favoriteChannels);
            var videos = new IEnumerable<TwitchVideo>[favoriteChannels.Length];

            try
            {
                // shortcut: 4 at once, raise it if long favourites lists are still slow and Twitch allows more
                Parallel.For(0, favoriteChannels.Length, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i =>
                {
                    videos[i] = channelIds.TryGetValue(favoriteChannels[i], out string channelId)
                        ? SearchChannel(channelId, videoType, LoadLimitType.Timespan, loadFrom, loadTo, 0)
                        : Enumerable.Empty<TwitchVideo>();
                });
            }
            catch (AggregateException ex)
            {
                // the first real error, as when the channels were searched one after the other
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerExceptions[0]).Throw();
            }

            foreach (string channel in favoriteChannels.Where(c => !channelIds.ContainsKey(c)))
            {
                _eventAggregator.GetEvent<LogEvent>().PublishOnUiThread($"Can't load videos from channel '{channel}'");
            }

            return new ObservableCollection<TwitchVideo>(
                videos.SelectMany(v => v).OrderByDescending(video => video.RecordedDate)
            );
        }

        // Twitch looks up to 100 channels up in one request; channels it doesn't know are left out
        private Dictionary<string, string> GetChannelIdsByName(string[] channels)
        {
            var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (string[] names in channels.Where(c => !string.IsNullOrWhiteSpace(c)).Chunk(100))
            {
                try
                {
                    using (HttpRequestClient webClient = CreateApiWebClient())
                    {
                        WaitForNextRequest();

                        string result = webClient.DownloadString(
                            USERS_URL + "?" + string.Join("&", names.Select(n => "login=" + Uri.EscapeDataString(n)))
                        );

                        SetNextRequestTime(webClient);

                        foreach (JsonNode user in JsonNodeExtensions.ParseObject(result).Value<JsonArray>("data"))
                        {
                            ids[user.Value<string>("login")] = user.Value<string>("id");
                        }
                    }
                }
                catch (HttpRequestException)
                {
                    // one name Twitch doesn't accept fails the whole request: look these up one by one
                    foreach (string name in names)
                    {
                        string id = GetChannelIdByName(name);

                        if (id != null)
                        {
                            ids[name] = id;
                        }
                    }
                }
            }

            return ids;
        }

        private ObservableCollection<TwitchVideo> SearchChannel(
            string channelId,
            VideoType videoType,
            LoadLimitType loadLimit,
            DateTime loadFrom,
            DateTime loadTo,
            int loadLastVods
        )
        {
            if (videoType == VideoType.Clip)
            {
                return SearchChannelClips(channelId, loadLimit, loadFrom, loadTo, loadLastVods);
            }

            ObservableCollection<TwitchVideo> videos = new ObservableCollection<TwitchVideo>();

            string broadcastTypeParam;

            if (videoType == VideoType.Broadcast)
            {
                broadcastTypeParam = "archive";
            }
            else if (videoType == VideoType.Highlight)
            {
                broadcastTypeParam = "highlight";
            }
            else if (videoType == VideoType.Upload)
            {
                broadcastTypeParam = "upload";
            }
            else
            {
                throw new ApplicationException(
                    "Unsupported video type '" + videoType.ToString() + "'"
                );
            }

            DateTime fromDate = DateTime.Now;
            DateTime toDate = DateTime.Now;

            if (loadLimit == LoadLimitType.Timespan)
            {
                fromDate = loadFrom;
                toDate = loadTo;
            }

            int sum = 0;
            bool stop = false;
            string cursor = null;

            do
            {
                using (HttpRequestClient webClient = CreateApiWebClient())
                {
                    webClient.AddQuery("user_id", channelId);
                    webClient.AddQuery("type", broadcastTypeParam);
                    webClient.AddQuery("first", TWITCH_MAX_LOAD_LIMIT.ToString());

                    if (!string.IsNullOrWhiteSpace(cursor))
                    {
                        webClient.AddQuery("after", cursor);
                    }

                    WaitForNextRequest();

                    string result = webClient.DownloadString(VIDEOS_URL);

                    SetNextRequestTime(webClient);

                    JsonObject videosResponseJson = JsonNodeExtensions.ParseObject(result);

                    if (videosResponseJson != null)
                    {
                        JsonArray videosJson = videosResponseJson.Value<JsonArray>("data");

                        if (videosJson.Count == 0)
                        {
                            stop = true;
                        }
                        else
                        {
                            JsonObject paginationJson = videosResponseJson.Value<JsonObject>(
                                "pagination"
                            );

                            // no cursor = last page; asking again would return the first page
                            cursor = paginationJson?.Value<string>("cursor");
                            stop = string.IsNullOrWhiteSpace(cursor);

                            foreach (JsonObject videoJson in videosJson)
                            {
                                sum++;

                                TwitchVideo video = ParseVideo(videoJson);

                                if (loadLimit == LoadLimitType.LastVods)
                                {
                                    videos.Add(video);

                                    if (sum >= loadLastVods)
                                    {
                                        stop = true;
                                        break;
                                    }
                                }
                                else
                                {
                                    DateTime recordedDate = video.RecordedDate;

                                    if (
                                        recordedDate.Date >= fromDate.Date
                                        && recordedDate.Date <= toDate.Date
                                    )
                                    {
                                        videos.Add(video);
                                    }

                                    if (recordedDate.Date < fromDate.Date)
                                    {
                                        stop = true;
                                        break;
                                    }
                                }
                            }
                        }
                    }
                }
            } while (!stop);

            return videos;
        }

        // Helix filters clips by any date range server-side, so no need to page past old ones like VODs.
        private ObservableCollection<TwitchVideo> SearchChannelClips(
            string channelId,
            LoadLimitType loadLimit,
            DateTime loadFrom,
            DateTime loadTo,
            int loadLastClips
        )
        {
            ObservableCollection<TwitchVideo> clips = new ObservableCollection<TwitchVideo>();
            string cursor = null;

            do
            {
                using (HttpRequestClient webClient = CreateApiWebClient())
                {
                    webClient.AddQuery("broadcaster_id", channelId);
                    webClient.AddQuery("first", TWITCH_MAX_LOAD_LIMIT.ToString());

                    if (loadLimit == LoadLimitType.Timespan)
                    {
                        webClient.AddQuery("started_at", loadFrom.Date.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
                        webClient.AddQuery("ended_at", loadTo.Date.AddDays(1).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
                    }

                    if (!string.IsNullOrWhiteSpace(cursor))
                    {
                        webClient.AddQuery("after", cursor);
                    }

                    WaitForNextRequest();

                    string result = webClient.DownloadString(CLIPS_URL);

                    SetNextRequestTime(webClient);

                    JsonObject clipsResponseJson = JsonNodeExtensions.ParseObject(result);
                    JsonArray clipsJson = clipsResponseJson.Value<JsonArray>("data");
                    cursor = clipsResponseJson.Value<JsonObject>("pagination")?.Value<string>("cursor");

                    foreach (JsonObject clipJson in clipsJson)
                    {
                        clips.Add(ParseClip(clipJson));

                        if (loadLimit == LoadLimitType.LastVods && clips.Count >= loadLastClips)
                        {
                            return clips;
                        }
                    }

                    if (clipsJson.Count == 0)
                    {
                        cursor = null;
                    }
                }
            } while (!string.IsNullOrWhiteSpace(cursor));

            return clips;
        }

        private TwitchVideo GetTwitchClipFromSlug(string slug)
        {
            using (HttpRequestClient webClient = CreateApiWebClient())
            {
                webClient.AddQuery("id", slug);

                JsonArray clipsJson = JsonNodeExtensions.ParseObject(webClient.DownloadString(CLIPS_URL)).Value<JsonArray>("data");
                JsonNode clipJson = clipsJson?.FirstOrDefault();

                return clipJson == null ? null : ParseClip(clipJson);
            }
        }

        private TwitchVideo ParseClip(JsonNode clipJson)
        {
            DateTime createdDate = DateTime.Parse(
                clipJson.Value<string>("created_at"),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal
            );

            return new TwitchVideo(
                clipJson.Value<string>("broadcaster_name"),
                clipJson.Value<string>("title"),
                clipJson.Value<string>("id"),
                clipJson.Value<int>("view_count"),
                TimeSpan.FromSeconds(clipJson.Value<double>("duration")),
                createdDate,
                new Uri(clipJson.Value<string>("thumbnail_url")),
                new Uri(clipJson.Value<string>("url")),
                true,
                false,
                false
            )
            {
                IsClip = true,
                ClipCreator = clipJson.Value<string>("creator_name")
            };
        }

        public Dictionary<TwitchVideoQuality, string> GetClipQualities(string slug)
        {
            using (HttpRequestClient webClient = CreateGqlWebClient())
            {
                // persisted query the Twitch web player uses to get signed clip URLs
                string request = "{\"operationName\":\"VideoAccessToken_Clip\",\"variables\":{\"slug\":\"" + slug +
                                 "\"},\"extensions\":{\"persistedQuery\":{\"version\":1,\"sha256Hash\":\"36b89d2507fce29e5ca551df756d27c1cfe079e2609642b4390aa4c35796eb11\"}}}";

                JsonNode clipJson = JsonNodeExtensions.ParseObject(QueryGql(webClient, request)).SelectToken("$.data.clip");

                if (clipJson == null || !clipJson.HasValues())
                {
                    throw new ApplicationException("Clip '" + slug + "' was not found!");
                }

                JsonNode tokenJson = clipJson["playbackAccessToken"];
                string auth = "?sig=" + tokenJson.Value<string>("signature") + "&token=" +
                              Uri.EscapeDataString(tokenJson.Value<string>("value"));

                Dictionary<TwitchVideoQuality, string> qualities = new Dictionary<TwitchVideoQuality, string>();

                foreach (JsonNode qualityJson in clipJson["videoQualities"].AsArray())
                {
                    int height = int.Parse(qualityJson.Value<string>("quality"), CultureInfo.InvariantCulture);
                    int fps = (int)Math.Round(qualityJson.Value<double>("frameRate"));
                    string name = height + "p" + fps;
                    // shortcut: Twitch only gives the height; assumes 16:9 (clip renditions are served from /landscape/)
                    string resolution = (int)Math.Round(height * 16 / 9.0 / 2) * 2 + "x" + height;

                    qualities.TryAdd(new TwitchVideoQuality(name, name, resolution),
                        qualityJson.Value<string>("sourceURL") + auth);
                }

                return qualities;
            }
        }

        private ObservableCollection<TwitchVideo> SearchUrls(string urls)
        {
            if (string.IsNullOrWhiteSpace(urls))
            {
                throw new ArgumentNullException(nameof(urls));
            }

            ObservableCollection<TwitchVideo> videos = new ObservableCollection<TwitchVideo>();

            string[] urlArr = urls.Split(
                new string[] { Environment.NewLine },
                StringSplitOptions.RemoveEmptyEntries
            );

            if (urlArr.Length > 0)
            {
                HashSet<string> addedIds = new HashSet<string>();

                foreach (string url in urlArr)
                {
                    string clipSlug = GetClipSlugFromUrl(url);

                    if (clipSlug != null)
                    {
                        if (addedIds.Add(clipSlug))
                        {
                            TwitchVideo clip = GetTwitchClipFromSlug(clipSlug);

                            if (clip != null)
                            {
                                videos.Add(clip);
                            }
                        }

                        continue;
                    }

                    string id = GetVideoIdFromUrl(url);

                    if (!string.IsNullOrWhiteSpace(id) && !addedIds.Contains(id))
                    {
                        TwitchVideo video = GetTwitchVideoFromId(id);

                        if (video != null)
                        {
                            TimeSpan? startTime = GetStartTimeFromUrl(url);

                            if (startTime.HasValue)
                            {
                                video.StartTime = startTime;
                            }

                            videos.Add(video);
                            addedIds.Add(id);
                        }
                    }
                }
            }

            return videos;
        }

        private ObservableCollection<TwitchVideo> SearchIds(string ids)
        {
            if (string.IsNullOrWhiteSpace(ids))
            {
                throw new ArgumentNullException(nameof(ids));
            }

            ObservableCollection<TwitchVideo> videos = new ObservableCollection<TwitchVideo>();

            string[] idsArr = ids.Split(
                new string[] { Environment.NewLine },
                StringSplitOptions.RemoveEmptyEntries
            );

            if (idsArr.Length > 0)
            {
                HashSet<string> addedIds = new HashSet<string>();

                foreach (string id in idsArr)
                {
                    if (!string.IsNullOrWhiteSpace(id) && !addedIds.Contains(id))
                    {
                        TwitchVideo video = GetTwitchVideoFromId(id);

                        if (video != null)
                        {
                            videos.Add(video);
                            addedIds.Add(id);
                        }
                    }
                }
            }

            return videos;
        }

        // shortcut: 4 checks at a time and an in-memory cache per sign-in state; fine for a result page, upgrade if Twitch starts rate limiting the token call
        private static readonly SemaphoreSlim _lockedCheckGate = new SemaphoreSlim(4);
        private static readonly ConcurrentDictionary<string, bool> _lockedCache = new ConcurrentDictionary<string, bool>();

        // Locked = Twitch holds back qualities for this login. The token a download needs anyway says so
        // (restricted_bitrates), and it is empty when the signed-in user may watch it. Any failure answers false.
        private async Task<bool> IsVodLockedAsync(string id)
        {
            string key = id + "|" + !string.IsNullOrWhiteSpace(_runtimeDataService.RuntimeData.AuthInfo?.AccessTokenSubOnly);

            if (_lockedCache.TryGetValue(key, out bool cached))
            {
                return cached;
            }

            await _lockedCheckGate.WaitAsync();

            try
            {
                TwitchVideoAuthInfo info = await Task.Run(() => GetVodAuthInfo(id));

                // privileged (own channel, moderator) is reported as SubOnly too, but nothing is held back
                bool locked = info.SubOnly && !info.Privileged;
                _lockedCache[key] = locked;
                return locked;
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                _lockedCheckGate.Release();
            }
        }

        public TwitchVideoAuthInfo GetVodAuthInfo(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
            {
                throw new ArgumentNullException(nameof(id));
            }

            using (HttpRequestClient webClient = CreateGqlWebClient())
            {
                var gqlPlaybackAccessToken = CreateGqlPlaybackAccessToken(id);
                string accessTokenStr = QueryGql(webClient, gqlPlaybackAccessToken);

                JsonObject accessTokenJson = JsonNodeExtensions.ParseObject(accessTokenStr);

                JsonNode vpaToken = accessTokenJson.SelectToken(
                    "$.data.videoPlaybackAccessToken",
                    false
                );

                if (vpaToken == null)
                {
                    throw new ApplicationException("The video playback access token is null!");
                }

                string token = Uri.EscapeDataString(vpaToken.Value<string>("value"));
                string signature = vpaToken.Value<string>("signature");

                if (string.IsNullOrWhiteSpace(token))
                {
                    throw new ApplicationException("VOD access token is null!");
                }

                if (string.IsNullOrWhiteSpace(signature))
                {
                    throw new ApplicationException("VOD signature is null!");
                }

                bool privileged = false;
                bool subOnly = false;

                JsonObject tokenJson = JsonNodeExtensions.ParseObject(HttpUtility.UrlDecode(token));

                if (tokenJson == null)
                {
                    throw new ApplicationException("Decoded VOD access token is null!");
                }

                privileged = tokenJson.Value<bool>("privileged");

                if (privileged)
                {
                    subOnly = true;
                }
                else
                {
                    JsonObject chansubJson = tokenJson.Value<JsonObject>("chansub");

                    if (chansubJson == null)
                    {
                        throw new ApplicationException("Token property 'chansub' is null!");
                    }

                    JsonArray restrictedQualitiesJson = chansubJson.Value<JsonArray>(
                        "restricted_bitrates"
                    );

                    if (restrictedQualitiesJson == null)
                    {
                        throw new ApplicationException(
                            "Token property 'chansub -> restricted_bitrates' is null!"
                        );
                    }

                    if (restrictedQualitiesJson.Count > 0)
                    {
                        subOnly = true;
                    }
                }

                return new TwitchVideoAuthInfo(token, signature, privileged, subOnly);
            }
        }

        private string CreateGqlPlaybackAccessToken(string id)
        {
            //{
            //  "operationName": "PlaybackAccessToken_Template",
            //  "query": "query PlaybackAccessToken_Template($login: String!, $isLive: Boolean!, $vodID: ID!, $isVod: Boolean!, $playerType: String!) {  streamPlaybackAccessToken(channelName: $login, params: {platform: \"web\", playerBackend: \"mediaplayer\", playerType: $playerType}) @include(if: $isLive) {    value    signature    __typename  }  videoPlaybackAccessToken(id: $vodID, params: {platform: \"web\", playerBackend: \"mediaplayer\", playerType: $playerType}) @include(if: $isVod) {    value    signature    __typename  }}",
            //  "variables": {
            //    "isLive": false,
            //    "login": "",
            //    "isVod": true,
            //    "vodID": "1058435233",
            //    "playerType": "site"
            //  }
            //}

            return
                "{\"operationName\": \"PlaybackAccessToken_Template\", \"query\": \"query PlaybackAccessToken_Template($login: String!, $isLive: Boolean!, $vodID: ID!, $isVod: Boolean!, $playerType: String!) { streamPlaybackAccessToken(channelName: $login, params: {platform: \\\"web\\\", playerBackend: \\\"mediaplayer\\\", playerType: $playerType}) @include(if: $isLive) {    value    signature    __typename  }  videoPlaybackAccessToken(id: $vodID, params: {platform: \\\"web\\\", playerBackend: \\\"mediaplayer\\\", playerType: $playerType}) @include(if: $isVod) {    value    signature    __typename  }}\", \"variables\": { \"isLive\": false, \"login\": \"\", \"isVod\": true, \"vodID\": \""
                + id
                + "\", \"playerType\": \"site\" }}";
        }

        public Dictionary<TwitchVideoQuality, string> GetPlaylistInfo(
            string vodId,
            TwitchVideoAuthInfo vodAuthInfo
        )
        {
            using (HttpRequestClient webClient = CreateWebClientWithEncoding())
            {
                webClient.AddHeader("Accept", "*/*");

                webClient.AddQuery("allow_source", "true");
                webClient.AddQuery("allow_audio_only", "true");
                webClient.AddQuery("platform", "web");
                webClient.AddQuery("player_backend", "mediaplayer");
                webClient.AddQuery("playlist_include_framerate", "true");
                webClient.AddQuery("supported_codecs", "av1,h265,h264");
                // the token is stored URL-escaped; AddQuery escapes every value itself, so hand it over unescaped once
                webClient.AddQuery("token", Uri.UnescapeDataString(vodAuthInfo.Token));
                webClient.AddQuery("sig", vodAuthInfo.Signature);

                string playlist = webClient.DownloadString(string.Format(PLAYLISTS_URL, vodId));

                List<string> lines = playlist
                    .Split(new string[] { "\n" }, StringSplitOptions.RemoveEmptyEntries)
                    .ToList();

                Dictionary<TwitchVideoQuality, string> playlistInfo =
                    new Dictionary<TwitchVideoQuality, string>();

                for (int i = 0; i < lines.Count; i++)
                {
                    string line = lines[i];

                    if (!line.StartsWith("#"))
                    {
                        string streamInfo = lines[i - 1];

                        string id;
                        string name;

                        Match variantMatch = _rxVariantId.Match(streamInfo);

                        if (variantMatch.Success)
                        {
                            // v2 playlist: everything is on the EXT-X-STREAM-INF line
                            id = variantMatch.Groups["id"].Value;
                            name = _rxIvsName.Match(streamInfo).Groups["name"].Value;
                        }
                        else
                        {
                            // v1 playlist: id and name are on the preceding EXT-X-MEDIA line
                            string mediaInfo = lines[i - 2];
                            id = _rxGroup.Match(mediaInfo).Groups["group"].Value;
                            name = _rxName.Match(mediaInfo).Groups["name"].Value;
                        }

                        string codecs = _rxCodecs.Match(streamInfo).Groups["codecs"].Value;

                        string resolution = null;

                        Match resolutionMatch = _rxResolution.Match(streamInfo);

                        if (resolutionMatch.Success)
                        {
                            resolution = resolutionMatch.Groups["resolution"].Value;
                        }

                        long bandwidth = 0;

                        Match bandwidthMatch = _rxBandwidth.Match(streamInfo);

                        if (bandwidthMatch.Success)
                        {
                            long.TryParse(bandwidthMatch.Groups["bandwidth"].Value, out bandwidth);
                        }

                        TwitchVideoQuality quality = new TwitchVideoQuality(id, name, resolution, codecs, bandwidth);

                        // first listed variant wins if Twitch ever repeats an id
                        playlistInfo.TryAdd(quality, line);
                    }
                }

                return playlistInfo;
            }
        }

        // Video.seekPreviewsURL points to a JSON array of storyboards ("low" 160x90, "high" 220x124), each
        // {count, width, height, cols, rows, interval, quality, images:[file names relative to the JSON]}.
        // Returns null when the VOD has none.
        public TwitchStoryboard GetStoryboard(string vodId)
        {
            if (string.IsNullOrEmpty(vodId) || !vodId.All(char.IsAsciiDigit))
            {
                return null;
            }

            string infoUrl;

            using (HttpRequestClient webClient = CreateGqlWebClient())
            {
                string request = "{\"query\":\"query{video(id:\\\"" + vodId + "\\\"){seekPreviewsURL}}\"}";
                infoUrl = JsonNodeExtensions.ParseObject(QueryGql(webClient, request))
                    .SelectToken("$.data.video.seekPreviewsURL")?.Value<string>();
            }

            if (string.IsNullOrWhiteSpace(infoUrl))
            {
                return null;
            }

            // plain client: the CDN must not receive the Twitch OAuth header
            using (HttpRequestClient webClient = new HttpRequestClient())
            {
                JsonNode board = JsonNodeExtensions.ParseArray(webClient.DownloadString(infoUrl))
                    .FirstOrDefault(b => b.Value<string>("quality") == "high");

                if (board == null)
                {
                    return null;
                }

                Uri baseUri = new Uri(infoUrl);

                return new TwitchStoryboard(
                    board["images"].AsArray().Select(image => new Uri(baseUri, image.Value<string>())).ToList(),
                    board.Value<int>("interval"),
                    board.Value<int>("cols"),
                    board.Value<int>("rows"),
                    board.Value<int>("width"),
                    board.Value<int>("height"),
                    board.Value<int>("count"));
            }
        }

        // Pages through VOD chat with the persisted query the Twitch web player uses; anonymous access is enough.
        // Pages by time offset only: Twitch rejects cursor paging without a browser integrity token.
        // Chat pages come one at a time per position, so a long VOD means thousands of requests in a row.
        // Split the range into parallel segments (whole seconds, no overlap) and merge them in order.
        public List<(TimeSpan Start, string Game)> GetChapters(string vodId)
        {
            var chapters = new List<(TimeSpan Start, string Game)>();

            if (string.IsNullOrEmpty(vodId) || !vodId.All(char.IsAsciiDigit))
            {
                return chapters;
            }

            using (HttpRequestClient webClient = CreateGqlWebClient())
            {
                string request = new JsonObject
                {
                    ["operationName"] = CHAPTERS_OPERATION,
                    ["variables"] = new JsonObject { ["videoID"] = vodId },
                    ["extensions"] = new JsonObject
                    {
                        ["persistedQuery"] = new JsonObject { ["version"] = 1, ["sha256Hash"] = CHAPTERS_QUERY_HASH }
                    }
                }.ToJsonString();

                JsonArray edges = JsonNodeExtensions.ParseObject(QueryGql(webClient, request))
                    .SelectToken("$.data.video.moments.edges") as JsonArray;

                foreach (JsonNode edge in edges ?? new JsonArray())
                {
                    JsonNode node = edge?["node"];
                    string game = node.SelectToken("$.details.game.displayName")?.Value<string>() ?? node.Value<string>("description");
                    chapters.Add((TimeSpan.FromMilliseconds(node.Value<double>("positionMilliseconds")), game ?? "Chapter"));
                }
            }

            return chapters;
        }

        // BTTV's few overlay ("zero-width") emotes aren't marked in its data; chat apps keep this list
        private static readonly HashSet<string> BttvOverlays = new HashSet<string>(StringComparer.Ordinal)
        {
            "SoSnowy", "IceCold", "SantaHat", "TopHat", "ReinDeer", "CandyCane", "cvMask", "cvHazmat"
        };

        // Global lists first, then the channel's own, which win on a clash. Every list is optional: one that fails,
        // or a channel a provider doesn't know (404), is simply skipped.
        public ChatExtras GetChatExtras(string vodId, bool highRes)
        {
            ChatExtras extras = new ChatExtras();
            string channelId = null;

            void Put(string code, string url, bool overlay)
            {
                if (!string.IsNullOrEmpty(code) && !string.IsNullOrEmpty(url))
                {
                    extras.Emotes[code] = new ChatImage(url.StartsWith("//") ? "https:" + url : url, overlay);
                }
            }

            void Bttv(JsonNode list)
            {
                foreach (JsonNode e in list as JsonArray ?? new JsonArray())
                {
                    // "modifier" entries (c!, h!, ...) are typed commands, not pictures
                    if (!e.Value<bool>("modifier"))
                    {
                        string code = e.Value<string>("code");
                        Put(code, "https://cdn.betterttv.net/emote/" + e.Value<string>("id") + (highRes ? "/3x" : "/2x"),
                            BttvOverlays.Contains(code ?? ""));
                    }
                }
            }

            void Ffz(JsonNode sets, JsonNode only)
            {
                HashSet<string> wanted = only is JsonArray ids ? ids.Select(i => i.Value<string>()).ToHashSet() : null;
                string size = highRes ? "4" : "2";

                foreach (KeyValuePair<string, JsonNode> set in sets as JsonObject ?? new JsonObject())
                {
                    if (wanted != null && !wanted.Contains(set.Key))
                    {
                        continue;
                    }

                    foreach (JsonNode e in set.Value?["emoticons"] as JsonArray ?? new JsonArray())
                    {
                        // animated emotes list their moving images separately; fall back to smaller sizes
                        JsonNode urls = e["animated"] as JsonObject ?? e["urls"];
                        string url = urls?.Value<string>(size) ?? urls?.Value<string>("2") ?? urls?.Value<string>("1");
                        Put(e.Value<string>("name"), url, e.Value<bool>("modifier"));
                    }
                }
            }

            void SevenTv(JsonNode list)
            {
                foreach (JsonNode e in list as JsonArray ?? new JsonArray())
                {
                    string host = e.SelectToken("$.data.host.url")?.Value<string>();
                    // flag 1 on the set's entry marks a zero-width emote
                    Put(e.Value<string>("name"), host == null ? null : host + (highRes ? "/4x.webp" : "/2x.webp"),
                        (e.Value<int>("flags") & 1) != 0);
                }
            }

            void Badges(JsonNode list)
            {
                foreach (JsonNode badge in list as JsonArray ?? new JsonArray())
                {
                    string url = badge.Value<string>("imageURL");

                    if (!string.IsNullOrEmpty(url))
                    {
                        extras.Badges[badge.Value<string>("setID") + "/" + badge.Value<string>("version")] =
                            new ChatImage(url, Title: badge.Value<string>("title"));
                    }
                }
            }

            void Cheers(JsonNode groups, JsonNode colors)
            {
                List<(int Bits, string Color)> palette = (colors as JsonArray ?? new JsonArray())
                    .Select(c => (c.Value<int>("bits"), c.Value<string>("color"))).OrderBy(c => c.Item1).ToList();

                foreach (JsonNode group in groups as JsonArray ?? new JsonArray())
                {
                    string template = group.Value<string>("templateURL");

                    foreach (JsonNode node in group["nodes"] as JsonArray ?? new JsonArray())
                    {
                        string prefix = node.Value<string>("prefix");

                        if (string.IsNullOrEmpty(template) || string.IsNullOrEmpty(prefix))
                        {
                            continue;
                        }

                        extras.Cheermotes[prefix] = (node["tiers"] as JsonArray ?? new JsonArray())
                            .Select(t => t.Value<int>("bits"))
                            .OrderBy(bits => bits)
                            .Select(bits => new CheerTier(bits,
                                template.Replace("PREFIX", prefix.ToLowerInvariant()).Replace("BACKGROUND", "dark")
                                    .Replace("ANIMATION", "animated").Replace("TIER", bits.ToString(CultureInfo.InvariantCulture))
                                    .Replace("SCALE", highRes ? "4" : "2").Replace("EXTENSION", "gif"),
                                palette.LastOrDefault(c => c.Bits <= bits).Color))
                            .ToList();
                    }
                }
            }

            void Read(string url, Action<JsonNode> read)
            {
                try
                {
                    using (HttpRequestClient client = new HttpRequestClient())
                    {
                        read(JsonNodeExtensions.Parse(client.DownloadString(url)));
                    }
                }
                catch (Exception)
                {
                    // optional extras: a missing or broken list just means fewer images
                }
            }

            void ReadGql(string query, Action<JsonNode> read)
            {
                try
                {
                    using (HttpRequestClient client = CreateGqlWebClient())
                    {
                        string request = new JsonObject { ["query"] = query }.ToJsonString();
                        read(JsonNodeExtensions.ParseObject(QueryGql(client, request))["data"]);
                    }
                }
                catch (Exception)
                {
                    // as above
                }
            }

            string badgeSize = highRes ? "QUADRUPLE" : "DOUBLE";

            Read("https://api.frankerfacez.com/v1/set/global", d => Ffz(d["sets"], d["default_sets"]));
            Read("https://api.betterttv.net/3/cached/emotes/global", Bttv);
            Read("https://7tv.io/v3/emote-sets/global", d => SevenTv(d["emotes"]));
            ReadGql("query{badges{setID version title imageURL(size:" + badgeSize + ")}}", d => Badges(d["badges"]));
            ReadGql("query{cheerConfig{displayConfig{colors{bits color}} groups{templateURL nodes{prefix tiers{bits}}}}}",
                d => Cheers(d.SelectToken("$.cheerConfig.groups"), d.SelectToken("$.cheerConfig.displayConfig.colors")));

            // the VOD's owner id: display names can't be looked up as logins (e.g. Japanese or Korean names)
            if (!string.IsNullOrEmpty(vodId) && vodId.All(char.IsAsciiDigit))
            {
                ReadGql("query{video(id:\"" + vodId + "\"){owner{id}}}", d => channelId = d.SelectToken("$.video.owner.id")?.Value<string>());
            }

            if (!string.IsNullOrEmpty(channelId) && channelId.All(char.IsAsciiDigit))
            {
                Read("https://api.frankerfacez.com/v1/room/id/" + channelId, d => Ffz(d["sets"], null));
                Read("https://api.betterttv.net/3/cached/users/twitch/" + channelId, d =>
                {
                    Bttv(d["channelEmotes"]);
                    Bttv(d["sharedEmotes"]);
                });
                Read("https://7tv.io/v3/users/twitch/" + channelId, d => SevenTv(d.SelectToken("$.emote_set.emotes")));
                ReadGql("query{user(id:\"" + channelId + "\"){broadcastBadges{setID version title imageURL(size:" + badgeSize + ")}}}",
                    d => Badges(d.SelectToken("$.user.broadcastBadges")));
                ReadGql("query{cheerConfig{displayConfig{colors{bits color}}} user(id:\"" + channelId + "\"){cheer{cheerGroups{templateURL nodes{prefix tiers{bits}}}}}}",
                    d => Cheers(d.SelectToken("$.user.cheer.cheerGroups"), d.SelectToken("$.cheerConfig.displayConfig.colors")));
            }

            return extras;
        }

        public List<TwitchChatMessage> GetChatMessages(string vodId, TimeSpan from, TimeSpan to,
            Action<TimeSpan> onPage)
        {
            // shortcut: fixed 10-minute segments, at most 4 at once; raise if Twitch allows more without throttling
            const int maxParallel = 4;
            TimeSpan segmentLength = TimeSpan.FromMinutes(10);

            int start = (int)Math.Floor(from.TotalSeconds);
            int end = (int)Math.Ceiling(to.TotalSeconds);
            int count = Math.Clamp((int)Math.Ceiling((end - start) / segmentLength.TotalSeconds), 1, 1000);

            if (count == 1)
            {
                return GetChatSegment(vodId, from, to, onPage);
            }

            int size = (int)Math.Ceiling((end - start) / (double)count);
            List<(TimeSpan From, TimeSpan To)> segments = Enumerable.Range(0, count)
                .Select(i => (TimeSpan.FromSeconds(start + i * size),
                    // non-last segments stop one second before the next one starts, so no message is fetched twice
                    i == count - 1 ? to : TimeSpan.FromSeconds(Math.Min(end, start + (i + 1) * size) - 1)))
                .Where(seg => seg.Item1 <= seg.Item2)
                .ToList();

            List<TwitchChatMessage>[] results = new List<TwitchChatMessage>[segments.Count];
            double[] covered = new double[segments.Count];
            object progressLock = new object();

            try
            {
                Parallel.For(0, segments.Count, new ParallelOptions { MaxDegreeOfParallelism = maxParallel }, i =>
                {
                    (TimeSpan segFrom, TimeSpan segTo) = segments[i];

                    results[i] = GetChatSegment(vodId, segFrom, segTo, position =>
                    {
                        // report overall progress as if one fetch had covered the same number of seconds
                        lock (progressLock)
                        {
                            covered[i] = Math.Max(0, (position - segFrom).TotalSeconds);
                            onPage(from + TimeSpan.FromSeconds(covered.Sum()));
                        }
                    });
                });
            }
            catch (AggregateException ex) when (ex.InnerExceptions.Count > 0)
            {
                // keep cancellation (and the first real error) as the caller expects
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(
                    ex.InnerExceptions.FirstOrDefault(e => e is OperationCanceledException) ?? ex.InnerExceptions[0]).Throw();
                throw;
            }

            // segments are in time order and each is in order, so concatenating keeps the chat order
            return results.Where(r => r != null).SelectMany(r => r).ToList();
        }

        private List<TwitchChatMessage> GetChatSegment(string vodId, TimeSpan from, TimeSpan to,
            Action<TimeSpan> onPage)
        {
            List<TwitchChatMessage> messages = new List<TwitchChatMessage>();
            HashSet<string> seenIds = new HashSet<string>();
            int position = (int)from.TotalSeconds;

            using (HttpRequestClient webClient = CreateGqlWebClient())
            {
                while (true)
                {
                    string request = new JsonObject
                    {
                        ["operationName"] = CHAT_OPERATION,
                        ["variables"] = new JsonObject
                        {
                            ["videoID"] = vodId,
                            ["contentOffsetSeconds"] = position
                        },
                        ["extensions"] = new JsonObject
                        {
                            ["persistedQuery"] = new JsonObject
                            {
                                ["version"] = 1,
                                ["sha256Hash"] = CHAT_QUERY_HASH
                            }
                        }
                    }.ToJsonString();

                    JsonNode comments = GetChatPage(webClient, request, () => onPage(TimeSpan.FromSeconds(position)));

                    JsonArray edges = comments is JsonObject ? comments.Value<JsonArray>("edges") : null;

                    if (edges == null || edges.Count == 0)
                    {
                        return messages;
                    }

                    int lastOffset = position;
                    int added = 0;

                    foreach (JsonNode edge in edges)
                    {
                        JsonNode node = edge["node"];
                        int offsetSeconds = node.Value<int>("contentOffsetSeconds");
                        lastOffset = Math.Max(lastOffset, offsetSeconds);
                        TimeSpan offset = TimeSpan.FromSeconds(offsetSeconds);

                        if (offset > to)
                        {
                            return messages;
                        }

                        // each page restarts at the last second seen, so skip messages we already have
                        if (offset < from || !seenIds.Add(node.Value<string>("id")))
                        {
                            continue;
                        }

                        // commenter is null for deleted accounts
                        string name = node["commenter"] is JsonObject commenter
                            ? commenter.Value<string>("displayName")
                            : "(deleted user)";

                        List<TwitchChatFragment> fragments = node["message"]["fragments"].AsArray()
                            .Select(f => new TwitchChatFragment(f.Value<string>("text"),
                                f["emote"] is JsonObject emote ? emote.Value<string>("emoteID") : null))
                            .ToList();

                        string text = string.Concat(fragments.Select(f => f.Text));
                        string color = node["message"].Value<string>("userColor");
                        List<string> badges = (node["message"]["userBadges"] as JsonArray ?? new JsonArray())
                            .Select(badge => badge.Value<string>("setID") + "/" + badge.Value<string>("version"))
                            .ToList();

                        messages.Add(new TwitchChatMessage(offset, name, text, color, fragments, badges));
                        added++;
                    }

                    onPage(TimeSpan.FromSeconds(lastOffset));

                    if (!comments["pageInfo"].Value<bool>("hasNextPage"))
                    {
                        return messages;
                    }

                    // shortcut: a single second with more messages than one page loses the overflow; move on so we never loop
                    position = added > 0 ? lastOffset : lastOffset + 1;
                }
            }
        }

        // A failed page must not pass for the end of the chat, or the saved chat stops short without a word.
        // checkCanceled throws when the download was canceled.
        private static JsonNode GetChatPage(HttpRequestClient webClient, string request, Action checkCanceled)
        {
            const int attempts = 3;

            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    JsonObject reply = JsonNodeExtensions.ParseObject(QueryGql(webClient, request));
                    JsonNode comments = reply.SelectToken("$.data.video.comments");

                    if (comments is not JsonObject && reply["errors"] is JsonArray { Count: > 0 } errors)
                    {
                        throw new HttpRequestException("Twitch could not load the chat: " + errors[0]?["message"]);
                    }

                    return comments;
                }
                catch (HttpRequestException) when (attempt < attempts)
                {
                    checkCanceled();
                    Thread.Sleep(TimeSpan.FromSeconds(2 * attempt));
                }
            }
        }

        private string GetVideoIdFromUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                return null;
            }

            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri validUrl))
            {
                return null;
            }

            string[] segments = validUrl.Segments;

            if (segments.Length < 2)
            {
                return null;
            }

            for (int i = 0; i < segments.Length; i++)
            {
                if (
                    segments[i].Equals("video/", StringComparison.OrdinalIgnoreCase)
                    || segments[i].Equals("videos/", StringComparison.OrdinalIgnoreCase)
                )
                {
                    if (segments.Length > (i + 1))
                    {
                        string idStr = segments[i + 1];

                        if (!string.IsNullOrWhiteSpace(idStr))
                        {
                            idStr = idStr.Trim(new char[] { '/' });

                            if (!string.IsNullOrWhiteSpace(idStr))
                            {
                                return idStr;
                            }
                        }
                    }

                    break;
                }
            }

            return null;
        }

        // twitch.tv/<channel>/clip/<slug> or clips.twitch.tv/<slug>
        private string GetClipSlugFromUrl(string url)
        {
            if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out Uri validUrl))
            {
                return null;
            }

            string[] segments = validUrl.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);

            if (validUrl.Host.Equals("clips.twitch.tv", StringComparison.OrdinalIgnoreCase))
            {
                return segments.FirstOrDefault();
            }

            int clipIndex = Array.FindIndex(segments, s => s.Equals("clip", StringComparison.OrdinalIgnoreCase));

            return clipIndex >= 0 && clipIndex + 1 < segments.Length ? segments[clipIndex + 1] : null;
        }

        private TimeSpan? GetStartTimeFromUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                return null;
            }

            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri validUrl))
            {
                return null;
            }

            string query = validUrl.Query;

            if (!string.IsNullOrWhiteSpace(query))
            {
                var queryParams = HttpUtility.ParseQueryString(validUrl.Query);

                if (queryParams.ContainsKey("t"))
                {
                    string durationStr = queryParams["t"];

                    if (
                        !string.IsNullOrWhiteSpace(durationStr)
                        && TimeSpanExtensions.TryParseTwitchFormat(
                            durationStr,
                            out TimeSpan startTime
                        )
                    )
                    {
                        return startTime;
                    }
                }
            }

            return null;
        }

        private TwitchVideo GetTwitchVideoFromId(string id)
        {
            using (HttpRequestClient webClient = CreateApiWebClient())
            {
                try
                {
                    webClient.AddQuery("id", id);

                    string result = webClient.DownloadString(VIDEOS_URL);

                    JsonObject videosResponseJson = JsonNodeExtensions.ParseObject(result);

                    if (videosResponseJson != null)
                    {
                        JsonArray videosJson = videosResponseJson.Value<JsonArray>("data");

                        if (videosJson != null)
                        {
                            JsonNode videoJson = videosJson.FirstOrDefault();

                            if (videoJson != null)
                            {
                                return ParseVideo(videoJson);
                            }
                        }
                    }
                }
                catch (HttpRequestException ex)
                {
                    if (ex.StatusCode == HttpStatusCode.NotFound)
                    {
                        return null;
                    }
                    else
                    {
                        throw;
                    }
                }
            }

            return null;
        }

        public TwitchVideo ParseVideo(JsonNode videoJson)
        {
            string id = videoJson.Value<string>("id");
            string title = videoJson.Value<string>("title");
            string channel = videoJson.Value<string>("user_name");
            int views = videoJson.Value<int>("view_count");
            bool viewable = videoJson
                .Value<string>("viewable")
                .Equals("public", StringComparison.OrdinalIgnoreCase);
            string url = videoJson.Value<string>("url");
            string thumbnail = videoJson.Value<string>("thumbnail_url");
            TimeSpan length = TimeSpanExtensions.ParseTwitchFormat(
                videoJson.Value<string>("duration")
            );
            JsonArray mutedSegments = videoJson.Value<JsonArray>("muted_segments");

            string recorded = videoJson.Value<string>("published_at");

            if (string.IsNullOrWhiteSpace(recorded))
            {
                recorded = videoJson.Value<string>("created_at");
            }

            DateTime recordedDate = DateTime.Parse(
                recorded,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal
            );

            bool muted = mutedSegments != null && mutedSegments.Count > 0;
            bool live = false;

            // a VOD still being recorded has no thumbnail, or Twitch's "processing" placeholder
            if (string.IsNullOrWhiteSpace(thumbnail) || thumbnail.Contains("processing", StringComparison.OrdinalIgnoreCase))
            {
                thumbnail = PROCESSING_THUMBNAIL;
                live = true;
            }
            else
            {
                thumbnail = thumbnail.Replace("%{width}", "320").Replace("%{height}", "180");
            }

            return new TwitchVideo(
                channel,
                title,
                id,
                views,
                length,
                recordedDate,
                new Uri(thumbnail),
                new Uri(url),
                viewable,
                muted,
                live
            )
            {
                // a VOD still being recorded has nothing to check yet
                LockedCheck = live ? null : () => IsVodLockedAsync(id)
            };
        }

        #endregion Methods
    }
}