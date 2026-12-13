using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace CodexReminder
{
    internal sealed class ReminderForm : Form
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValue = "CodexReminder";
        private static readonly Color Ink = Color.FromArgb(22, 37, 52);
        private static readonly Color Accent = Color.FromArgb(0, 107, 100);

        private readonly Storage store;
        private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 3000 };
        private readonly NotifyIcon tray;
        private readonly ComboBox channel = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 180 };
        private readonly TextBox qqUrl = new TextBox { Width = 270 };
        private readonly TextBox qqRecipient = new TextBox { Width = 180, MaxLength = 15 };
        private readonly TextBox qqToken = new TextBox { Width = 270, UseSystemPasswordChar = true };
        private readonly CheckBox excerpt = new CheckBox { Text = "附带任务摘要（可能包含任务内容）", AutoSize = true };
        private readonly CheckBox startAtLogin = new CheckBox { Text = "Windows 登录后启动", AutoSize = true };
        private readonly Label status = LabelFor("", 655, 51);
        private readonly Label wechatState = LabelFor("", 610, 58);
        private readonly ListView activity = new ListView { View = View.Details, FullRowSelect = true, Dock = DockStyle.Fill };
        private readonly FlowLayoutPanel qqPanel = Stack();
        private readonly FlowLayoutPanel wechatPanel = Stack();
        private Settings saved;
        private WeChatSession wechat;
        private bool draining;
        private Task wechatPoll = Task.CompletedTask;
        private WeChatSession pollingSession;
        private bool exiting;
        private bool sawTrayHint;
        private string startupCommand;
        private DateTime nextPoll;
        private string pollError = "";

        public ReminderForm(Storage store, bool startHidden)
        {
            this.store = store;
            saved = store.LoadSettings();
            wechat = store.LoadWeChat();

            Text = "Codex Reminder";
            Icon = SystemIcons.Information;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(770, 728);
            MinimumSize = new Size(745, 620);
            Font = new Font("Microsoft YaHei UI", 10F);
            ForeColor = Ink;
            BackColor = Color.FromArgb(242, 246, 248);
            AutoScaleMode = AutoScaleMode.Dpi;

            var menu = new ContextMenuStrip();
            menu.Items.Add("打开 Codex Reminder", null, (_, e) => ShowWindow());
            menu.Items.Add("退出", null, (_, e) => { exiting = true; Close(); });
            tray = new NotifyIcon { Text = "Codex Reminder", Icon = Icon, ContextMenuStrip = menu, Visible = true };
            tray.DoubleClick += (_, e) => ShowWindow();

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1, Margin = Padding.Empty };
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            var header = new Panel { Dock = DockStyle.Fill, BackColor = Ink, Margin = Padding.Empty };
            header.Controls.Add(new Label
            {
                Text = "Codex Reminder", Location = new Point(24, 15), AutoSize = true,
                Font = new Font("Segoe UI", 23F, FontStyle.Bold), ForeColor = Color.White
            });
            header.Controls.Add(new Label
            {
                Text = "任务结束后，发送到你的 QQ 或微信", Location = new Point(27, 62),
                AutoSize = true, ForeColor = Color.FromArgb(192, 214, 226)
            });
            layout.Controls.Add(header, 0, 0);

            var tabs = new TabControl { Dock = DockStyle.Fill, Padding = new Point(15, 7), Margin = new Padding(18, 15, 18, 16) };
            var configTab = new TabPage("发送设置") { BackColor = Color.White, Padding = new Padding(15, 12, 12, 8) };
            var activityTab = new TabPage("消息记录") { BackColor = Color.White, Padding = new Padding(10) };
            tabs.TabPages.Add(configTab);
            tabs.TabPages.Add(activityTab);
            layout.Controls.Add(tabs, 0, 1);
            Controls.Add(layout);

            var form = Stack();
            form.AutoSize = false;
            form.AutoScroll = true;
            form.Dock = DockStyle.Fill;
            configTab.Controls.Add(form);

            form.Controls.Add(Title("任务来源"));
            form.Controls.Add(Row(
                ButtonFor("安装 Codex Hook", () => ConfigureHook("codex", true)),
                ButtonFor("安装 Antigravity Hook", () => ConfigureHook("antigravity", true)),
                ButtonFor("移除 Codex", () => ConfigureHook("codex", false)),
                ButtonFor("移除 Antigravity", () => ConfigureHook("antigravity", false))));
            form.Controls.Add(LabelFor("安装后重开对应应用。Codex 如提示审核，请信任新安装的 Hook。", 675, 33));

            form.Controls.Add(Title("收件渠道"));
            channel.Items.AddRange(new object[] { "暂停发送", "QQ（OneBot）", "个人微信（扫码）" });
            channel.SelectedIndex = saved.Channel == "qq" ? 1 : saved.Channel == "wechat" ? 2 : 0;
            channel.SelectedIndexChanged += (_, e) => ShowChannel();
            form.Controls.Add(Row(channel));

            qqUrl.Text = saved.QqUrl;
            qqRecipient.Text = saved.QqRecipient;
            try { qqToken.Text = Storage.Reveal(saved.QqToken); }
            catch (Exception) when (!string.IsNullOrEmpty(saved.QqToken)) { status.Text = "无法读取 QQ Token，请重新输入。"; }
            qqPanel.Controls.Add(Row(Field("OneBot 地址"), qqUrl));
            qqPanel.Controls.Add(Row(Field("收件 QQ 号"), qqRecipient));
            qqPanel.Controls.Add(Row(Field("Access Token"), qqToken));
            qqPanel.Controls.Add(LabelFor("使用已登录的 NapCatQQ 或其他本机 OneBot 11 服务。", 625, 26));
            form.Controls.Add(qqPanel);

            wechatPanel.Controls.Add(Row(ButtonFor("扫码绑定微信", BindWeChat), ButtonFor("解除本地绑定", ForgetWeChat)));
            wechatPanel.Controls.Add(wechatState);
            form.Controls.Add(wechatPanel);

            excerpt.Checked = saved.IncludeExcerpt;
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
                    startupCommand = key?.GetValue(RunValue) as string;
                startAtLogin.Checked = startupCommand != null;
            }
            catch (Exception error) when (error is SecurityException || error is UnauthorizedAccessException)
            {
                startAtLogin.Enabled = false;
                startAtLogin.Text = "Windows 登录启动不可用";
            }
            form.Controls.Add(Row(excerpt, startAtLogin));
            var test = ButtonFor("测试发送");
            test.Click += async (_, e) =>
            {
                test.Enabled = false;
                try { await TestDelivery(); }
                finally { test.Enabled = true; }
            };
            form.Controls.Add(Row(ButtonFor("保存设置", () => RunAction(Save), primary: true), test,
                ButtonFor("打开数据目录", () => RunAction(OpenData))));
            status.ForeColor = Accent;
            form.Controls.Add(status);
            ShowChannel();

            activity.Columns.Add("时间", 140);
            activity.Columns.Add("来源", 120);
            activity.Columns.Add("状态", 115);
            activity.Columns.Add("详情", 315);
            activityTab.Controls.Add(activity);

            timer.Tick += async (_, e) => await Tick();
            Shown += async (_, e) =>
            {
                if (startHidden) HideToTray(false);
                timer.Start();
                await Tick();
            };
            FormClosing += (_, e) =>
            {
                if (!exiting && e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    HideToTray(true);
                }
                else
                {
                    timer.Dispose();
                    lifetime.Cancel();
                    tray.Visible = false;
                    tray.Dispose();
                }
            };
        }

        private void ShowChannel()
        {
            qqPanel.Visible = channel.SelectedIndex == 1;
            wechatPanel.Visible = channel.SelectedIndex == 2;
            ShowWeChat();
        }

        private void ShowWeChat()
        {
            wechatState.Text = wechat == null ? "使用收件人的手机微信扫码并确认绑定。" :
                string.IsNullOrEmpty(wechat.Context) ? "已绑定，等待同步收件账号发给微信ClawBot的消息。" :
                "已同步收件账号的会话，可以发送通知。";
            if (pollError.Length > 0) wechatState.Text += "\n" + pollError;
        }

        private void Save()
        {
            var settings = new Settings
            {
                Channel = channel.SelectedIndex == 1 ? "qq" : channel.SelectedIndex == 2 ? "wechat" : "",
                IncludeExcerpt = excerpt.Checked,
                QqUrl = qqUrl.Text.Trim().TrimEnd('/'),
                QqRecipient = qqRecipient.Text.Trim(),
                QqToken = Storage.Protect(qqToken.Text.Trim())
            };
            if (settings.Channel == "qq" && (!OneBot.IsEndpoint(settings.QqUrl) || !OneBot.IsRecipient(settings.QqRecipient)))
                throw new ChannelException("请填写本机 OneBot HTTP 地址和有效的收件 QQ 号。");
            if (settings.Channel == "wechat" && wechat == null)
                throw new ChannelException("请先扫码绑定收件微信。");

            store.SaveSettings(settings);
            saved = settings;
            status.Text = settings.Channel.Length == 0 ? "已保存，当前暂停发送。" : "设置已保存，可以测试发送。";
            var command = startAtLogin.Checked ? "\"" + Application.ExecutablePath + "\" --tray" : null;
            if (!startAtLogin.Enabled || startupCommand == command) return;
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (command != null) key.SetValue(RunValue, command);
                    else key.DeleteValue(RunValue, false);
                }
                startupCommand = command;
            }
            catch (Exception error) when (error is SecurityException || error is UnauthorizedAccessException)
            {
                status.Text = "通知设置已保存。Windows 拒绝修改开机启动项。";
            }
        }

        private async Task TestDelivery()
        {
            try
            {
                if (saved.Channel != (channel.SelectedIndex == 1 ? "qq" : channel.SelectedIndex == 2 ? "wechat" : ""))
                    throw new ChannelException("请先保存当前收件渠道，再测试。");
                if (saved.Channel == "qq" && (qqRecipient.Text.Trim() != saved.QqRecipient ||
                    qqUrl.Text.Trim().TrimEnd('/') != saved.QqUrl || qqToken.Text.Trim() != Storage.Reveal(saved.QqToken)))
                    throw new ChannelException("请先保存新的 QQ 配置，再测试。");

                var session = wechat;
                if (saved.Channel == "wechat" && session != null && string.IsNullOrEmpty(session.Context))
                {
                    status.Text = "正在等待微信同步收件账号发来的消息…";
                    await PollWeChat();
                    lifetime.Token.ThrowIfCancellationRequested();
                    if (session != wechat || saved.Channel != "wechat" || channel.SelectedIndex != 2)
                        throw new ChannelException("收件设置已更改，请确认后重新测试。");
                    if (string.IsNullOrEmpty(session.Context))
                        throw new ChannelException(pollError.Length == 0
                            ? "微信已连接，暂未同步到收件账号发来的消息。"
                            : pollError);
                }

                status.Text = "正在向已保存的收件账号发送测试消息…";
                await Delivery.Send(saved, session, "【Codex Reminder】这是一条任务通知测试消息。",
                    Guid.NewGuid().ToString("N"), lifetime.Token);
                status.Text = "测试消息已获渠道接口确认，请检查手机聊天。";
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (Exception error) { status.Text = "测试失败。 " + Explain(error); }
        }

        private void ConfigureHook(string source, bool install) => RunAction(() =>
        {
            var path = Hooks.ConfigPath(source);
            var command = install ? Hooks.Command(source, Application.ExecutablePath, store.Root) : "";
            var changed = Hooks.Configure(source, path, command, install);
            status.Text = (changed ? (install ? "已安装，重开应用后生效。" : "已移除，重开应用后生效。") :
                (install ? "此 Hook 已安装。" : "此 Hook 尚未安装。")) + "\n" + path;
        });

        private void BindWeChat()
        {
            using (var dialog = new WeChatBindForm(wechat))
            {
                if (dialog.ShowDialog(this) != DialogResult.OK) return;
                RunAction(() =>
                {
                    store.SaveWeChat(dialog.Session);
                    wechat = dialog.Session;
                    pollError = "";
                    nextPoll = DateTime.MinValue;
                    ShowWeChat();
                    _ = PollWeChat();
                });
            }
        }

        private void ForgetWeChat()
        {
            if (wechat == null || MessageBox.Show(this, "解除本机的微信绑定？再次发送时需要重新扫码。",
                Text, MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
            RunAction(() =>
            {
                store.ForgetWeChat();
                wechat = null;
                pollError = "";
                ShowWeChat();
                status.Text = "本地微信凭证已清除。";
            });
        }

        private async Task Tick()
        {
            if (channel.SelectedIndex == 2 || saved.Channel == "wechat")
                _ = PollWeChat();
            if (draining) return;
            draining = true;
            try
            {
                // Refresh before contacting the provider so the pending message is visible during a slow request.
                RefreshActivity();
                await Delivery.Drain(store, lifetime.Token);
                if (!exiting) RefreshActivity();
            }
            catch (OperationCanceledException) when (exiting) { }
            catch (Exception error)
            {
                if (!exiting) status.Text = "读取消息队列失败。 " + Explain(error);
            }
            finally { draining = false; }
        }

        private Task PollWeChat()
        {
            var session = wechat;
            if (session == null || lifetime.IsCancellationRequested) return Task.CompletedTask;
            if (!wechatPoll.IsCompleted && pollingSession == session) return wechatPoll;
            if (DateTime.UtcNow < nextPoll) return Task.CompletedTask;
            pollingSession = session;
            return wechatPoll = SyncWeChat(session);
        }

        private async Task SyncWeChat(WeChatSession session)
        {
            var cursor = session.Cursor;
            var context = session.Context;
            try
            {
                var changed = await WeChat.UpdateContext(session, lifetime.Token);
                if (wechat != session || lifetime.IsCancellationRequested) return;
                if (changed) store.SaveWeChat(session);
                pollError = "";
                ShowWeChat();
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (wechat != session || lifetime.IsCancellationRequested) return;
                session.Cursor = cursor;
                session.Context = context;
                if (error is ChannelException && error.Message == "连接超时。") return;
                nextPoll = DateTime.UtcNow.AddMinutes(1);
                pollError = Explain(error);
                ShowWeChat();
            }
        }

        private void RefreshActivity()
        {
            var notices = store.ReadNotices().OrderByDescending(n => n.Created).Take(100);
            activity.BeginUpdate();
            try
            {
                activity.Items.Clear();
                foreach (var notice in notices)
                {
                    var time = DateTimeOffset.FromUnixTimeSeconds(notice.Created).ToLocalTime().ToString("MM-dd HH:mm:ss",
                        CultureInfo.InvariantCulture);
                    var state = notice.Status == "sent" ? "已发送" : notice.Status == "failed" ? "发送失败" : "等待发送";
                    var provider = notice.Channel == "qq" ? "QQ" : "微信";
                    activity.Items.Add(new ListViewItem(new[] { time, notice.Source, state + " · " + provider, notice.Error }));
                }
            }
            finally { activity.EndUpdate(); }
        }

        private void OpenData()
        {
            Directory.CreateDirectory(store.Root);
            Process.Start(new ProcessStartInfo(store.Root) { UseShellExecute = true });
        }

        private void RunAction(Action action)
        {
            try { action(); }
            catch (Exception error) { status.Text = Explain(error); }
        }

        internal static string Explain(Exception error) => error is ChannelException ? error.Message :
            error is UnauthorizedAccessException ? "Windows 拒绝访问配置目录或文件。" :
            error is System.Security.Cryptography.CryptographicException ? "无法解密保存的凭证，请重新配置。" :
            error is IOException || error is ArgumentException ? error.Message :
            "操作失败（" + error.GetType().Name + "）。";

        private void HideToTray(bool hint)
        {
            Hide();
            ShowInTaskbar = false;
            if (hint && !sawTrayHint)
            {
                tray.ShowBalloonTip(2500, Text, "程序仍在通知区域运行。", ToolTipIcon.Info);
                sawTrayHint = true;
            }
        }

        private void ShowWindow()
        {
            ShowInTaskbar = true;
            Show();
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
        }

        private static FlowLayoutPanel Stack() => new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink, Margin = Padding.Empty
        };

        private static FlowLayoutPanel Row(params Control[] controls)
        {
            var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 0, 0, 4) };
            row.Controls.AddRange(controls);
            return row;
        }

        private static Label LabelFor(string text, int width, int height) =>
            new Label { Text = text, Size = new Size(width, height), Margin = new Padding(2, 3, 0, 3) };

        private static Label Field(string text) => new Label
            { Text = text, Width = 114, Height = 25, TextAlign = ContentAlignment.MiddleLeft };

        private static Label Title(string text) => new Label
        {
            Text = text, AutoSize = true, Margin = new Padding(2, 10, 0, 7),
            Font = new Font("Microsoft YaHei UI", 12F, FontStyle.Bold)
        };

        private static Button ButtonFor(string title, Action action = null, bool primary = false)
        {
            var button = new Button
            {
                Text = title, AutoSize = true, Height = 36, Padding = new Padding(9, 2, 9, 2),
                FlatStyle = FlatStyle.Flat, BackColor = primary ? Accent : Color.FromArgb(241, 246, 248),
                ForeColor = primary ? Color.White : Ink
            };
            button.FlatAppearance.BorderColor = primary ? Accent : Color.FromArgb(208, 222, 229);
            if (action != null) button.Click += (_, e) => action();
            return button;
        }
    }
}
