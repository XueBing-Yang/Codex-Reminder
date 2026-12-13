using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace CodexReminder
{
    internal static class Json
    {
        private static JavaScriptSerializer Serializer() => new JavaScriptSerializer
        {
            MaxJsonLength = 2 * 1024 * 1024,
            RecursionLimit = 96
        };

        public static string Encode(object value) => Serializer().Serialize(value);
        public static T Decode<T>(string text) => Serializer().Deserialize<T>(text);
        public static Dictionary<string, object> Object(string text) =>
            Decode<Dictionary<string, object>>(text) ?? throw new InvalidDataException("需要 JSON 对象。");

        public static string String(Dictionary<string, object> value, string field) =>
            value.TryGetValue(field, out var result) && result is string str ? str : "";

        public static int? Integer(Dictionary<string, object> value, string field) =>
            value.TryGetValue(field, out var result) && result is int number ? number : (int?)null;

        public static object[] Array(Dictionary<string, object> value, string field) =>
            value.TryGetValue(field, out var result) && result is IList list ? list.Cast<object>().ToArray() : new object[0];
    }

    internal sealed class Settings
    {
        public string Channel { get; set; } = "";
        public string QqUrl { get; set; } = "http://127.0.0.1:3000";
        public string QqRecipient { get; set; } = "";
        public string QqToken { get; set; } = "";
        public bool IncludeExcerpt { get; set; }

        public string Target(WeChatSession wechat)
        {
            if (Channel == "qq" && OneBot.IsRecipient(QqRecipient) && OneBot.IsEndpoint(QqUrl))
                return Storage.Hash("qq\n" + QqUrl + "\n" + QqRecipient);
            if (Channel == "wechat" && wechat != null)
                return Storage.Hash("wechat\n" + wechat.BotId + "\n" + wechat.UserId);
            return "";
        }
    }

    internal sealed class WeChatSession
    {
        public string Api { get; set; }
        public string BotId { get; set; }
        public string UserId { get; set; }
        public string Token { get; set; }
        public string Cursor { get; set; } = "";
        public string Context { get; set; } = "";
    }

    internal sealed class Notice
    {
        public string Id { get; set; }
        public string Source { get; set; }
        public string Channel { get; set; }
        public string Target { get; set; }
        public string Text { get; set; }
        public long Created { get; set; }
        public long NextAttempt { get; set; }
        public int Failures { get; set; }
        public string Status { get; set; } = "pending";
        public string Error { get; set; } = "";
    }

    internal sealed class Storage
    {
        public static readonly string DefaultRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Codex-Reminder");
        public static readonly UTF8Encoding Utf8 = new UTF8Encoding(false);

        public string Root { get; }
        private string Outbox => Path.Combine(Root, "outbox");

        public Storage(string root) { Root = Path.GetFullPath(root); }

        public Settings LoadSettings() => Read<Settings>(Path.Combine(Root, "settings.json")) ?? new Settings();
        public void SaveSettings(Settings settings) => Write(Path.Combine(Root, "settings.json"), settings);
        public WeChatSession LoadWeChat() => Read<WeChatSession>(Path.Combine(Root, "wechat.json"));
        public void SaveWeChat(WeChatSession wechat) => Write(Path.Combine(Root, "wechat.json"), wechat);
        public void ForgetWeChat() => File.Delete(Path.Combine(Root, "wechat.json"));

        public void Enqueue(Notice notice)
        {
            var path = NoticePath(notice.Id);
            try { Write(path, notice, createOnly: true); }
            catch (IOException) when (File.Exists(path)) { }
        }

        public void SaveNotice(Notice notice)
        {
            // Retain the ID for deduplication, but remove notification text once settled.
            if (notice.Status != "pending")
                notice.Text = "";
            Write(NoticePath(notice.Id), notice);
        }

        public List<Notice> ReadNotices()
        {
            var result = new List<Notice>();
            if (!Directory.Exists(Outbox))
                return result;

            foreach (var path in Directory.EnumerateFiles(Outbox, "*.json"))
            {
                try
                {
                    var notice = Read<Notice>(path);
                    if (notice != null && Path.GetFileNameWithoutExtension(path) == notice.Id &&
                        Regex.IsMatch(notice.Id, "^[a-f0-9]{64}$"))
                        result.Add(notice);
                }
                catch (IOException) { }
                catch (ArgumentException) { }
                catch (InvalidOperationException) { }
            }
            return result;
        }

        public void Prune(IEnumerable<Notice> notices)
        {
            var cutoff = DateTimeOffset.UtcNow.AddDays(-7).ToUnixTimeSeconds();
            foreach (var notice in notices.Where(n => n.Status != "pending" && n.Created < cutoff))
                File.Delete(NoticePath(notice.Id));
        }

        private string NoticePath(string id) => Path.Combine(Outbox, id + ".json");

        public static T Read<T>(string path) where T : class
        {
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream, Utf8))
                    return Json.Decode<T>(reader.ReadToEnd());
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        public static void Write(string path, object value, bool createOnly = false)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, Json.Encode(value) + Environment.NewLine, Utf8);
                if (!createOnly && File.Exists(path))
                    File.Replace(temp, path, null);
                else
                    File.Move(temp, path);
            }
            finally { File.Delete(temp); }
        }

        public static string Hash(string value)
        {
            using (var hash = SHA256.Create())
                return BitConverter.ToString(hash.ComputeHash(Utf8.GetBytes(value))).Replace("-", "").ToLowerInvariant();
        }

        public static string Protect(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            return Convert.ToBase64String(ProtectedData.Protect(Utf8.GetBytes(value), null, DataProtectionScope.CurrentUser));
        }

        public static string Reveal(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            return Utf8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(value), null, DataProtectionScope.CurrentUser));
        }

        public static void AppendDiagnostic(string root, string message)
        {
            try
            {
                Directory.CreateDirectory(root);
                var path = Path.Combine(root, "diagnostics.log");
                if (File.Exists(path) && new FileInfo(path).Length > 64 * 1024)
                    File.WriteAllText(path, "", Utf8);
                File.AppendAllText(path, DateTimeOffset.Now.ToString("s", CultureInfo.InvariantCulture) +
                    " " + message + Environment.NewLine, Utf8);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
