using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading.Tasks;
using TwitchLeecher.Core.Constants;
using TwitchLeecher.Core.Events;
using TwitchLeecher.Core.Languages;
using TwitchLeecher.Services.Interfaces;
using TwitchLeecher.Shared.Events;
using TwitchLeecher.Shared.Extensions;

namespace TwitchLeecher.Services.Services
{
    internal class AuthListener : IAuthListener
    {
        private readonly IAuthService _authService;
        private readonly IEventAggregator _eventAggregator;

        private HttpListener _httpListener;

        public AuthListener(IAuthService authService, IEventAggregator eventAggregator)
        {
            _authService = authService;
            _eventAggregator = eventAggregator;
        }

        public string StartListenForToken()
        {
            // Only one listener can own the port; a new request replaces the old one and its code.
            _httpListener?.Close();

            string code = Constants.NewOneTimeCode();
            var httpListener = new HttpListener();
            httpListener.Prefixes.Add(Constants.RedirectUrl + "/");
            httpListener.Start();
            _httpListener = httpListener;

            _ = Listen(httpListener, code);

            return code;
        }

        private async Task Listen(HttpListener httpListener, string code)
        {
            try
            {
                while (true)
                {
                    var context = await httpListener.GetContextAsync();
                    try
                    {
                        var query = context.Request.QueryString;

                        if (query.ContainsKey("access_token") || query.ContainsKey("sub_token"))
                        {
                            // Any page in the user's browser can call localhost, so only accept the token with our one-time code.
                            string receivedCode = query.ContainsKey("access_token") ? query["state"] : query["code"];

                            if (!string.Equals(receivedCode, code, StringComparison.Ordinal))
                            {
                                await Respond(context, 403, Strings.Auth_LinkExpired);
                                continue;
                            }

                            bool subOnly = !query.ContainsKey("access_token");

                            if (!await IsAccepted(query[subOnly ? "sub_token" : "access_token"], subOnly))
                            {
                                // keep listening, so the same link or script can be tried again
                                await Respond(context, 400, Page(Strings.Auth_Failed, Strings.Auth_NotConfirmed),
                                    "text/html; charset=utf-8");
                                continue;
                            }

                            try
                            {
                                // window.close() is usually blocked for tabs the app opened, so the page must read fine when it stays open
                                await Respond(context, 200, Page(subOnly ? Strings.Auth_SubOnlyOn : Strings.Auth_SignedIn, Strings.Auth_CloseTab + "<script>window.close()</script>"),
                                    "text/html; charset=utf-8");
                            }
                            catch (Exception)
                            {
                                // the browser went away; the sign-in itself worked
                            }

                            // stopping cuts open connections: give the browser time to receive the page
                            await Task.Delay(500);
                            httpListener.Stop();

                            if (!subOnly)
                            {
                                _eventAggregator.GetEvent<AuthResultEvent>().Publish(true);
                            }

                            return;
                        }

                        // Twitch puts the token in the URL fragment, which the browser never sends; turn it into a query.
                        await Respond(context, 200,
                            "<script>let url = window.location.href.split(\"#\");window.location.href=url[0] + \"?\" + url[1]</script>", "text/html; charset=utf-8");
                    }
                    catch (Exception) when (httpListener.IsListening)
                    {
                        // a dropped connection must not end the listener: the sign-in redirect is still to come
                        context.Response.Abort();
                    }
                }
            }
            catch (Exception) when (!httpListener.IsListening)
            {
                // Listener was stopped or replaced by a newer sign-in.
            }
        }

        // Validates and stores the token; for sub-only it also publishes SubOnlyAuthChangedEvent.
        private async Task<bool> IsAccepted(string token, bool subOnly)
        {
            try
            {
                // an empty token (the script ran while signed out of twitch.tv) must not wipe a saved one
                return !string.IsNullOrWhiteSpace(token) &&
                       await _authService.ValidateAuthentication(token, subOnly) == true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static string Page(string title, string text) =>
            "<!doctype html><html lang=\"" + Strings.Common_LanguageCode + "\"><head><meta charset=\"utf-8\"><title>Twitch Leecher DX</title>" +
            "<style>body{margin:0;height:100vh;display:flex;align-items:center;justify-content:center;" +
            "font-family:system-ui,-apple-system,'Segoe UI',sans-serif;background:#18181b;color:#efeff1}" +
            ".card{text-align:center;padding:40px 48px;border-radius:12px;background:#1f1f23;border-top:4px solid #9146FF}" +
            "img{display:block;margin:0 auto 16px}h1{margin:0 0 8px;font-size:24px;color:#bf94ff}p{margin:0;color:#adadb8}</style></head>" +
            "<body><div class=\"card\"><img alt=\"\" width=\"72\" height=\"72\" src=\"data:image/png;base64," + Logo() + "\"><h1>" + title + "</h1><p>" + text + "</p></div></body></html>";

        private static string Logo()
        {
            using Stream logo = typeof(AuthListener).Assembly.GetManifestResourceStream("TL_Icon.png");
            using var bytes = new MemoryStream();
            logo.CopyTo(bytes);
            return Convert.ToBase64String(bytes.GetBuffer(), 0, (int)bytes.Length);
        }

        private static async Task Respond(HttpListenerContext context, int statusCode, string body,
            string contentType = "text/plain; charset=utf-8")
        {
            context.Response.StatusCode = statusCode;
            context.Response.ContentType = contentType;
            var buffer = Encoding.UTF8.GetBytes(body);
            await context.Response.OutputStream.WriteAsync(buffer, 0, buffer.Length);
            context.Response.Close();
        }
    }
}
