using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace CodexReminder
{
    internal static class Hooks
    {
        private const string CodexMarker = "Codex Reminder";
        private const string AntigravityKey = "codex-reminder";
        private const string ScriptHeader = "# Codex Reminder Windows Hook\r\n";

        public static void Receive(string source, Storage store)
        {
            using (var input = new StreamReader(Console.OpenStandardInput(), Storage.Utf8))
            {
                var buffer = new char[2 * 1024 * 1024 + 1];
                var count = input.ReadBlock(buffer, 0, buffer.Length);
                if (count == 0 || count == buffer.Length)
                    throw new InvalidDataException("没有收到可解析的 Hook JSON。");
                var payload = Json.Object(new string(buffer, 0, count));
                var settings = store.LoadSettings();
                var wechat = settings.Channel == "wechat" ? store.LoadWeChat() : null;
                var target = settings.Target(wechat);
                if (target.Length == 0) return;

                var notice = Create(source, payload, settings, target);
                if (notice != null) store.Enqueue(notice);
            }
        }

        private static Notice Create(string source, Dictionary<string, object> payload, Settings settings, string target)
        {
            string id;
            string excerpt;
            var workspace = Json.String(payload, "cwd");
            if (source == "codex")
            {
                if (Json.String(payload, "hook_event_name") != "Stop") return null;
                var turn = Json.String(payload, "turn_id");
                id = turn.Length > 0 ? Json.String(payload, "session_id") + "\n" + turn : Guid.NewGuid().ToString("N");
                excerpt = Json.String(payload, "last_assistant_message");
            }
            else
            {
                var reason = Json.String(payload, "terminationReason");
                if (Json.String(payload, "hookEventName") != "Stop" ||
                    !payload.TryGetValue("fullyIdle", out var idle) || !Equals(idle, true) ||
                    (reason != "NO_TOOL_CALL" && reason != "TERMINAL_STEP_TYPE"))
                    return null;

                var conversation = Json.String(payload, "conversationId");
                var root = Json.String(payload, "rootConversationId");
                if (root.Length > 0 && root != conversation) return null;
                if (workspace.Length == 0)
                    workspace = Json.Array(payload, "workspacePaths").OfType<string>().FirstOrDefault() ?? "";
                excerpt = Json.String(payload, "lastUserInput");
                // Antigravity does not publish a turn ID in this event.
                id = Guid.NewGuid().ToString("N");
            }

            var name = source == "codex" ? "Codex" : "Antigravity";
            var folder = workspace.TrimEnd('\\', '/').Split('\\', '/').Last();
            var text = new StringBuilder("【" + name + "】本轮执行已结束");
            if (folder.Length > 0) text.Append("\n项目 " + Compact(folder, 100));
            text.Append("\n时间 " + DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture));
            if (settings.IncludeExcerpt && !string.IsNullOrWhiteSpace(excerpt))
                text.Append((source == "codex" ? "\n回复摘要 " : "\n任务摘要 ") + Compact(excerpt, 480));

            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return new Notice
            {
                Id = Storage.Hash(source + "\n" + id),
                Source = name,
                Channel = settings.Channel,
                Target = target,
                Created = now,
                NextAttempt = now,
                Text = text.ToString()
            };
        }

        private static string Compact(string text, int length)
        {
            var compact = Regex.Replace(text.Trim(), @"[\s\p{Cc}]+", " ");
            if (compact.Length <= length) return compact;
            var end = char.IsHighSurrogate(compact[length - 1]) ? length - 1 : length;
            return compact.Substring(0, end) + "…";
        }

        public static string ConfigPath(string source)
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (source == "codex")
            {
                var home = Environment.GetEnvironmentVariable("CODEX_HOME");
                return Path.Combine(string.IsNullOrWhiteSpace(home) ? Path.Combine(profile, ".codex") : home, "hooks.json");
            }
            return Path.Combine(profile, ".gemini", "config", "hooks.json");
        }

        public static string Command(string source, string exe, string root)
        {
            // The command has no shell quoting requirements, even when the EXE path contains spaces.
            var script = ScriptHeader + "$p = [System.Diagnostics.ProcessStartInfo]::new(); " +
                "$p.FileName = '" + exe.Replace("'", "''") + "'; " +
                "$p.Arguments = '--hook " + source + " \"" + root.Replace("'", "''") + "\"'; " +
                "$p.UseShellExecute = $false; $p.CreateNoWindow = $true; " +
                "$p.RedirectStandardInput = $true; $p.RedirectStandardOutput = $true; " +
                "$child = [System.Diagnostics.Process]::Start($p); " +
                "[Console]::OpenStandardInput().CopyTo($child.StandardInput.BaseStream); " +
                "$child.StandardInput.Close(); " +
                "$child.StandardOutput.BaseStream.CopyTo([Console]::OpenStandardOutput()); " +
                "$child.WaitForExit(); exit $child.ExitCode";
            var powershell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            return powershell + " -NoProfile -NonInteractive -EncodedCommand " +
                Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        }

        public static bool Configure(string source, string path, string command, bool enable)
        {
            var root = Storage.Read<Dictionary<string, object>>(path) ?? new Dictionary<string, object>();
            var original = Json.Encode(root);
            if (source == "codex")
            {
                if (!root.ContainsKey("hooks") && !enable) return false;
                if (!root.ContainsKey("hooks")) root["hooks"] = new Dictionary<string, object>();
                if (!(root["hooks"] is Dictionary<string, object> hooks))
                    throw new InvalidDataException("Codex hooks.json 的 hooks 必须是对象。");

                var groups = Json.Array(hooks, "Stop").ToList();
                if (hooks.ContainsKey("Stop") && !(hooks["Stop"] is IList))
                    throw new InvalidDataException("Codex hooks.json 的 Stop 必须是数组。");
                groups.RemoveAll(group => group is Dictionary<string, object> entry &&
                    Json.Array(entry, "hooks").Length == 1 &&
                    Json.Array(entry, "hooks")[0] is Dictionary<string, object> handler &&
                    Json.String(handler, "statusMessage") == CodexMarker && IsOwnCommand(handler, source));
                if (enable)
                    groups.Add(new { hooks = new object[] { new { type = "command", command, timeout = 10, statusMessage = CodexMarker } } });
                if (groups.Count == 0) hooks.Remove("Stop");
                else hooks["Stop"] = groups.ToArray();
            }
            else
            {
                if (root.TryGetValue(AntigravityKey, out var existing) &&
                    (!(existing is Dictionary<string, object> definition) || definition.Count != 1 ||
                    Json.Array(definition, "Stop").Length != 1 ||
                    !(Json.Array(definition, "Stop")[0] is Dictionary<string, object> handler) || !IsOwnCommand(handler, source)))
                    throw new InvalidDataException("Antigravity 已有同名 Hook，请检查配置文件中的 codex-reminder 条目。");
                if (enable) root[AntigravityKey] = new { Stop = new object[] { new { type = "command", command, timeout = 10 } } };
                else root.Remove(AntigravityKey);
            }

            if (Json.Encode(root) == original) return false;
            if (File.Exists(path))
                File.Copy(path, path + ".codex-reminder-" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture) + ".bak");
            Storage.Write(path, root);
            return true;
        }

        private static bool IsOwnCommand(Dictionary<string, object> handler, string source)
        {
            var command = Json.String(handler, "command");
            const string argument = " -EncodedCommand ";
            var index = command.IndexOf(argument, StringComparison.Ordinal);
            if (index < 0) return false;
            try
            {
                var script = Encoding.Unicode.GetString(Convert.FromBase64String(command.Substring(index + argument.Length)));
                return script.StartsWith(ScriptHeader, StringComparison.Ordinal) && script.Contains("--hook " + source + " ");
            }
            catch (FormatException) { return false; }
        }
    }
}
