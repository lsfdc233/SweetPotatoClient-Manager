// Standalone .NET Framework helper. It must run even when the new WinUI build cannot start.
using System;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;

class Recovery
{
    [STAThread]
    static int Main(string[] args)
    {
        try
        {
            var dir = AppDomain.CurrentDomain.BaseDirectory;
            var root = Directory.GetParent(dir.TrimEnd('\\')).FullName;
            var active = Path.Combine(root, "current");
            var previous = Path.Combine(dir, "previous");
            const string exe = "SweetPotato Manager.exe";
            if (args.Length == 1 && args[0] == "--watch")
            {
                for (int i = 0; i < 120; ++i)
                {
                    if (!File.Exists(Path.Combine(dir, "pending"))) return 0;
                    System.Threading.Thread.Sleep(1000);
                }
            }
            if (!File.Exists(Path.Combine(previous, exe)) || !File.Exists(Path.Combine(root, "Update.exe")))
                throw new IOException("未找到上一版本或更新助手。");
            if (MessageBox.Show("请先关闭管理器。恢复上一版本？当前程序将另存，用户数据不会被替换。",
                "神秘红薯管理器 · 版本恢复", MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button2) != DialogResult.Yes) return 0;
            var failed = Path.Combine(dir, "failed-" + Guid.NewGuid().ToString("N"));
            if (Directory.Exists(active)) Directory.Move(active, failed);
            try { Directory.Move(previous, active); }
            catch { if (Directory.Exists(failed)) Directory.Move(failed, active); throw; }
            File.Delete(Path.Combine(dir, "pending"));
            File.WriteAllText(Path.Combine(dir, "paused"), "1");
            Process.Start(Path.Combine(active, exe));
            return 0;
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "恢复失败"); return 1; }
    }
}
