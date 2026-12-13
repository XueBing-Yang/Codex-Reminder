using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace CodexReminder
{
    internal sealed class ChannelException : Exception
    {
        public ChannelException(string message) : base(message) { }
    }

    internal static class ChannelHttp
    {
        private static readonly HttpClient Local = Create(false);
        private static readonly HttpClient Internet = Create(true);

        private static HttpClient Create(bool useProxy) => new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = useProxy
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = 2 * 1024 * 1024
        };

        public static async Task<Dictionary<string, object>> Request(HttpRequestMessage request, bool local,
            int timeoutSeconds, CancellationToken cancellation)
        {
            using (request)
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
                try
                {
                    using (var response = await (local ? Local : Internet).SendAsync(request, timeout.Token))
                    {
                        if (!response.IsSuccessStatusCode)
                            throw new ChannelException("接口返回 HTTP " + (int)response.StatusCode + "。");
                        try { return Json.Object(await response.Content.ReadAsStringAsync()); }
                        catch (ArgumentException) { throw new ChannelException("接口没有返回有效 JSON。"); }
                        catch (InvalidOperationException) { throw new ChannelException("接口没有返回有效 JSON。"); }
                    }
                }
                catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
                {
                    throw new ChannelException("连接超时。");
                }
                catch (HttpRequestException)
                {
                    throw new ChannelException(local ? "无法连接本机 OneBot，请检查服务和端口。" : "无法连接微信 iLink。");
                }
            }
        }

        public static HttpRequestMessage Post(string url, object payload) => new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(Json.Encode(payload), Storage.Utf8, "application/json")
        };
    }

    internal static class OneBot
    {
        public static bool IsRecipient(string value) =>
            value != null && Regex.IsMatch(value, @"\A[1-9][0-9]{4,14}\z");

        public static bool IsEndpoint(string value) =>
            Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttp &&
            (uri.Host == "127.0.0.1" || uri.Host == "localhost" || uri.Host == "[::1]") &&
            uri.UserInfo.Length == 0 && uri.AbsolutePath == "/" && uri.Query.Length == 0 && uri.Fragment.Length == 0;

        public static async Task Send(Settings settings, string text, CancellationToken cancellation)
        {
            if (!IsEndpoint(settings.QqUrl) || !IsRecipient(settings.QqRecipient))
                throw new ChannelException("请配置本机 OneBot 地址和接收 QQ 号。");

            var request = ChannelHttp.Post(settings.QqUrl.TrimEnd('/') + "/send_private_msg", new
            {
                user_id = long.Parse(settings.QqRecipient, CultureInfo.InvariantCulture),
                message = new object[] { new { type = "text", data = new { text } } }
            });
            var token = Storage.Reveal(settings.QqToken);
            if (token.Length > 0)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var result = await ChannelHttp.Request(request, true, 12, cancellation);

            if (Json.Integer(result, "retcode") != 0 || Json.String(result, "status") != "ok" ||
                !result.TryGetValue("data", out var data) || !(data is Dictionary<string, object> resultData) ||
                !resultData.TryGetValue("message_id", out var id) ||
                (!(id is int) && !(id is long) && (!(id is string value) || value.Length == 0)))
                throw new ChannelException("OneBot 未确认发送（返回码 " + (Json.Integer(result, "retcode")?.ToString() ?? "未知") + "）。");
        }
    }

    internal sealed class WeChatQr
    {
        public string Id { get; set; }
        public string Content { get; set; }
        public string Api { get; set; }
    }

    internal static class WeChat
    {
        private const string DefaultApi = "https://ilinkai.weixin.qq.com";
        private const string PathPrefix = "/ilink/bot/";
        private const string Version = "3.0.1";
        private const string ClientVersion = "196609";

        private static string Api(string value)
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
                (!(uri.Host.EndsWith(".weixin.qq.com", StringComparison.OrdinalIgnoreCase)) && uri.Host != "weixin.qq.com") ||
                !uri.IsDefaultPort || uri.UserInfo.Length > 0 || uri.AbsolutePath != "/" ||
                uri.Query.Length > 0 || uri.Fragment.Length > 0)
                throw new ChannelException("微信返回了无效的 iLink 地址。");
            return uri.GetLeftPart(UriPartial.Authority);
        }

        private static HttpRequestMessage Headers(HttpRequestMessage request, string token = null)
        {
            request.Headers.Add("iLink-App-Id", "bot");
            request.Headers.Add("iLink-App-ClientVersion", ClientVersion);
            if (request.Method == HttpMethod.Post)
            {
                var random = new byte[4];
                using (var generator = RandomNumberGenerator.Create()) generator.GetBytes(random);
                var decimalValue = BitConverter.ToUInt32(random, 0).ToString(CultureInfo.InvariantCulture);
                request.Headers.Add("X-WECHAT-UIN", Convert.ToBase64String(Storage.Utf8.GetBytes(decimalValue)));
                request.Headers.Add("AuthorizationType", "ilink_bot_token");
            }
            if (token != null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Storage.Reveal(token));
            return request;
        }

        private static object BaseInfo() => new { channel_version = Version, bot_agent = "CodexReminder/1.0" };

        private static void Check(Dictionary<string, object> result, string operation)
        {
            var ret = ReturnCode(result, "ret");
            var error = ReturnCode(result, "errcode");
            if (ret == -14 || error == -14)
                throw new ChannelException("微信会话暂不可用，请检查手机端绑定，必要时重新扫码。");
            var failure = error != 0 ? error : ret;
            if (failure != 0)
                throw new ChannelException("微信" + operation + "失败（iLink 返回码 " + failure + "）。");
        }

        private static int ReturnCode(Dictionary<string, object> result, string field)
        {
            // iLink treats missing return-code fields as success, including on getupdates.
            if (!result.ContainsKey(field)) return 0;
            return Json.Integer(result, field) ?? throw new ChannelException("微信 iLink 返回了无效的 " + field + " 字段。");
        }

        public static async Task<WeChatQr> GetQr(WeChatSession previous, CancellationToken cancellation)
        {
            var tokens = previous == null ? new string[0] : new[] { Storage.Reveal(previous.Token) };
            var request = ChannelHttp.Post(DefaultApi + PathPrefix + "get_bot_qrcode?bot_type=3", new { local_token_list = tokens });
            var result = await ChannelHttp.Request(Headers(request), false, 15, cancellation);
            Check(result, "获取二维码");
            var qr = new WeChatQr
            {
                Id = Json.String(result, "qrcode"),
                Content = Json.String(result, "qrcode_img_content"),
                Api = DefaultApi
            };
            if (qr.Id.Length == 0 || qr.Content.Length == 0)
                throw new ChannelException("微信未返回绑定二维码。");
            return qr;
        }

        public static async Task<Dictionary<string, object>> PollQr(WeChatQr qr, string pin, CancellationToken cancellation)
        {
            var url = Api(qr.Api) + PathPrefix + "get_qrcode_status?qrcode=" + Uri.EscapeDataString(qr.Id);
            if (!string.IsNullOrEmpty(pin)) url += "&verify_code=" + Uri.EscapeDataString(pin);
            var request = Headers(new HttpRequestMessage(HttpMethod.Get, url));
            var result = await ChannelHttp.Request(request, false, 40, cancellation);
            if (Json.String(result, "status") == "scaned_but_redirect")
                qr.Api = Api("https://" + Json.String(result, "redirect_host"));
            return result;
        }

        public static WeChatSession Confirm(Dictionary<string, object> result, WeChatQr qr)
        {
            var token = Json.String(result, "bot_token");
            var bot = Json.String(result, "ilink_bot_id");
            var user = Json.String(result, "ilink_user_id");
            var api = Json.String(result, "baseurl");
            if (token.Length == 0 || bot.Length == 0 || user.Length == 0)
                throw new ChannelException("绑定响应缺少机器人或收件账号。");
            return new WeChatSession { Api = Api(api.Length == 0 ? qr.Api : api), BotId = bot, UserId = user,
                Token = Storage.Protect(token) };
        }

        public static async Task<bool> UpdateContext(WeChatSession session, CancellationToken cancellation)
        {
            var request = ChannelHttp.Post(Api(session.Api) + PathPrefix + "getupdates", new
            {
                get_updates_buf = Storage.Reveal(session.Cursor),
                base_info = BaseInfo()
            });
            var result = await ChannelHttp.Request(Headers(request, session.Token), false, 50, cancellation);
            Check(result, "消息同步");
            var cursor = Json.String(result, "get_updates_buf");
            var token = Json.Array(result, "msgs").OfType<Dictionary<string, object>>()
                .Where(msg => Json.String(msg, "from_user_id") == session.UserId &&
                    (!msg.ContainsKey("message_type") || Json.Integer(msg, "message_type") == 1))
                .Select(msg => Json.String(msg, "context_token")).LastOrDefault(value => value.Length > 0);
            var cursorChanged = cursor.Length > 0 && cursor != Storage.Reveal(session.Cursor);
            var contextChanged = token != null && token != Storage.Reveal(session.Context);
            if (cursorChanged) session.Cursor = Storage.Protect(cursor);
            if (contextChanged) session.Context = Storage.Protect(token);
            return cursorChanged || contextChanged;
        }

        public static async Task Send(WeChatSession session, string text, string id, CancellationToken cancellation)
        {
            if (session == null || string.IsNullOrEmpty(session.Context))
                throw new ChannelException("请先用收件微信向绑定的机器人发送一条消息。");
            var request = ChannelHttp.Post(Api(session.Api) + PathPrefix + "sendmessage", new
            {
                msg = new
                {
                    from_user_id = "",
                    to_user_id = session.UserId,
                    client_id = "codex-reminder-" + id.Substring(0, 32),
                    message_type = 2,
                    message_state = 2,
                    context_token = Storage.Reveal(session.Context),
                    item_list = new object[] { new { type = 1, text_item = new { text } } }
                },
                base_info = BaseInfo()
            });
            Check(await ChannelHttp.Request(Headers(request, session.Token), false, 15, cancellation), "发送消息");
        }
    }

    internal static class Delivery
    {
        private static readonly int[] RetrySeconds = { 30, 120, 300, 900 };

        public static Task Send(Settings settings, WeChatSession wechat, string text, string id, CancellationToken cancellation)
        {
            if (settings.Channel == "qq") return OneBot.Send(settings, text, cancellation);
            if (settings.Channel == "wechat") return WeChat.Send(wechat, text, id, cancellation);
            throw new ChannelException("请先选择要发送的渠道。");
        }

        public static async Task Drain(Storage store, CancellationToken cancellation)
        {
            var notices = store.ReadNotices();
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            foreach (var notice in notices.Where(n => n.Status == "pending" && n.NextAttempt <= now).OrderBy(n => n.Created).Take(20))
            {
                cancellation.ThrowIfCancellationRequested();
                var settings = store.LoadSettings();
                var wechat = settings.Channel == "wechat" ? store.LoadWeChat() : null;
                if (notice.Created < now - 86400)
                {
                    notice.Status = "failed";
                    notice.Error = "消息已超过一天。";
                }
                else if (string.IsNullOrEmpty(settings.Channel))
                    continue;
                else if (notice.Target != settings.Target(wechat))
                {
                    notice.Status = "failed";
                    notice.Error = "发送渠道或收件人已更改。";
                }
                else if (notice.Channel == "wechat" && string.IsNullOrEmpty(wechat.Context))
                {
                    notice.Error = "等待收件微信向机器人发送一条消息。";
                    notice.NextAttempt = now + 30;
                }
                else
                {
                    try
                    {
                        await Send(settings, wechat, notice.Text, notice.Id, cancellation);
                        notice.Status = "sent";
                        notice.Error = "";
                    }
                    catch (Exception error) when (error is ChannelException || error is CryptographicException ||
                        error is FormatException || error is InvalidDataException)
                    {
                        notice.Error = error is ChannelException ? error.Message : "无法读取渠道凭证，请重新配置。";
                        if (++notice.Failures > RetrySeconds.Length) notice.Status = "failed";
                        else notice.NextAttempt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + RetrySeconds[notice.Failures - 1];
                    }
                }
                store.SaveNotice(notice);
            }
            store.Prune(notices);
        }
    }
}
