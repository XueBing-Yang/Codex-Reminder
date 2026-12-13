using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using QRCoder;

namespace CodexReminder
{
    internal sealed class WeChatBindForm : Form
    {
        private readonly WeChatSession previous;
        private readonly CancellationTokenSource cancel = new CancellationTokenSource();
        private readonly Label status = new Label { Dock = DockStyle.Top, Height = 77, Padding = new Padding(0, 8, 0, 0) };
        private readonly PictureBox picture = new PictureBox { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.CenterImage };
        private readonly TextBox pin = new TextBox { Width = 140, MaxLength = 12 };
        private TaskCompletionSource<string> waitingForPin;
        public WeChatSession Session { get; private set; }

        public WeChatBindForm(WeChatSession previous)
        {
            this.previous = previous;
            Text = "绑定收件微信";
            StartPosition = FormStartPosition.CenterParent;
            Font = new Font("Microsoft YaHei UI", 10F);
            ClientSize = new Size(425, 445);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = false;
            MaximizeBox = false;
            ShowInTaskbar = false;
            BackColor = Color.White;
            Padding = new Padding(16);
            var footer = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 42 };
            var pinButton = new Button { Text = "确认验证码", AutoSize = true };
            var close = new Button { Text = "关闭", DialogResult = DialogResult.Cancel };
            footer.Controls.AddRange(new Control[] { pin, pinButton, close });
            Controls.Add(picture);
            Controls.Add(footer);
            Controls.Add(status);
            CancelButton = close;
            pin.Hide();
            pinButton.Hide();
            pinButton.Click += (_, e) =>
            {
                if (Regex.IsMatch(pin.Text.Trim(), @"\A[0-9]{4,12}\z"))
                    waitingForPin?.TrySetResult(pin.Text.Trim());
                else status.Text = "请输入手机微信显示的数字验证码。";
            };
            FormClosed += (_, e) =>
            {
                cancel.Cancel();
                waitingForPin?.TrySetCanceled();
                picture.Image?.Dispose();
            };
            Shown += async (_, e) => await Bind(pinButton);
        }

        private async Task Bind(Button pinButton)
        {
            try
            {
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    status.Text = "正在获取微信 iLink 绑定二维码…";
                    var qr = await WeChat.GetQr(previous, cancel.Token);
                    if (cancel.IsCancellationRequested) return;
                    var old = picture.Image;
                    picture.Image = MakeQr(qr.Content);
                    old?.Dispose();
                    status.Text = "请用收件人的手机微信扫一扫，并在手机上确认绑定。";
                    var expires = DateTime.UtcNow.AddMinutes(3);
                    string code = null;
                    while (DateTime.UtcNow < expires)
                    {
                        Dictionary<string, object> result;
                        try { result = await WeChat.PollQr(qr, code, cancel.Token); }
                        catch (ChannelException error) when (error.Message == "连接超时。") { continue; }

                        if (cancel.IsCancellationRequested) return;
                        var state = Json.String(result, "status");
                        if (state == "confirmed")
                        {
                            Session = WeChat.Confirm(result, qr);
                            DialogResult = DialogResult.OK;
                            Close();
                            return;
                        }
                        if (state == "expired" || state == "verify_code_blocked") break;
                        if (state == "binded_redirect")
                            throw new ChannelException("该机器人已绑定，请在手机端解除旧绑定后再试。");
                        if (state.Contains("need_verifycode"))
                        {
                            status.Text = "请输入手机微信显示的数字验证码。";
                            waitingForPin = new TaskCompletionSource<string>();
                            pin.Clear();
                            pin.Show();
                            pinButton.Show();
                            AcceptButton = pinButton;
                            pin.Focus();
                            code = await waitingForPin.Task;
                            pin.Hide();
                            pinButton.Hide();
                            AcceptButton = null;
                        }
                        else if (state == "scaned" || state == "scaned_but_redirect")
                        {
                            code = null;
                            status.Text = "已扫码，请在手机微信上确认。";
                        }
                        else if (state != "wait")
                            throw new ChannelException("微信未返回可识别的绑定状态。");
                        await Task.Delay(550, cancel.Token);
                    }
                }
                status.Text = "二维码已过期，请关闭窗口后重新打开扫码。";
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (!cancel.IsCancellationRequested)
                    status.Text = "微信绑定失败。 " + ReminderForm.Explain(error);
            }
        }

        internal static Bitmap MakeQr(string content)
        {
            if (content.StartsWith("data:image/png;base64,", StringComparison.Ordinal))
            {
                using (var buffer = new MemoryStream(Convert.FromBase64String(content.Substring(22))))
                using (var image = Image.FromStream(buffer)) return new Bitmap(image);
            }

            using (var qr = QRCodeGenerator.CreateQrCode(content, QRCodeGenerator.ECCLevel.M))
            {
                var matrix = qr.ModuleMatrix;
                var cell = Math.Max(2, 306 / matrix.Count);
                var size = matrix.Count * cell;
                var bitmap = new Bitmap(size, size);
                using (var graphics = Graphics.FromImage(bitmap))
                {
                    graphics.Clear(Color.White);
                    for (var y = 0; y < matrix.Count; y++)
                        for (var x = 0; x < matrix[y].Count; x++)
                            if (matrix[y][x]) graphics.FillRectangle(Brushes.Black, x * cell, y * cell, cell, cell);
                }
                return bitmap;
            }
        }
    }
}
