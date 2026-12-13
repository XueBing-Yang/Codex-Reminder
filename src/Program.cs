using System;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace CodexReminder
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length == 3 && args[0] == "--hook" &&
                (args[1] == "codex" || args[1] == "antigravity"))
            {
                var result = args[1] == "codex" ? "{}" : "{\"decision\":\"allow\"}";
                try { Hooks.Receive(args[1], new Storage(args[2])); }
                catch (Exception error)
                {
                    Storage.AppendDiagnostic(args[2], args[1] + " Hook 读取失败 (" + error.GetType().Name + ")");
                    if (args[1] == "codex")
                        result = Json.Encode(new { systemMessage = "Codex Reminder 无法处理完成事件，请查看本机 diagnostics.log。" });
                }
                using (var output = new StreamWriter(Console.OpenStandardOutput(), Storage.Utf8))
                    output.WriteLine(result);
                return 0;
            }

            if (args.Length != 0 && !(args.Length == 1 && args[0] == "--tray"))
                return 2;

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (var mutex = new Mutex(true, @"Local\CodexReminder-" + Storage.Hash(Storage.DefaultRoot), out var first))
            {
                if (!first)
                {
                    if (args.Length == 0)
                        MessageBox.Show("Codex Reminder 已运行，请从 Windows 通知区域打开。", "Codex Reminder");
                    return 0;
                }

                try { Application.Run(new ReminderForm(new Storage(Storage.DefaultRoot), args.Length == 1)); }
                catch (Exception error)
                {
                    MessageBox.Show(error.Message, "Codex Reminder", MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return 1;
                }
                finally { mutex.ReleaseMutex(); }
            }
            return 0;
        }
    }
}
