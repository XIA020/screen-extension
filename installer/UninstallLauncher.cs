using System;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;

internal static class UninstallLauncher
{
    private const string Title = "屏幕扩展卸载程序 " + AppVersion.Tag;

    [STAThread]
    private static int Main(string[] arguments)
    {
        bool silent = false;
        for (int i = 0; i < arguments.Length; i++)
        {
            string arg = arguments[i];
            if (string.Equals(arg, "--quiet", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(arg, "-Quiet", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(arg, "/quiet", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(arg, "/q", StringComparison.OrdinalIgnoreCase))
            {
                silent = true;
            }
            else if (string.Equals(arg, "--uninstall", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(arg, "-Uninstall", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(arg, "--purge", StringComparison.OrdinalIgnoreCase))
            {
                // 兼容既有参数；独立卸载程序默认进入彻底卸载流程。
            }
            else
            {
                return 2;
            }
        }

        string baseDir = AppDomain.CurrentDomain.BaseDirectory;
        string setupExe = Path.Combine(baseDir, "TabletDisplay-Setup.exe");
        if (!File.Exists(setupExe))
        {
            if (!silent)
            {
                MessageBox.Show(
                    "未在当前安装目录找到 TabletDisplay-Setup.exe，无法启动卸载。\n请使用同版本安装包或通过 Windows「设置 → 应用」重新运行卸载。",
                    Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            return 2;
        }

        try
        {
            var start = new ProcessStartInfo
            {
                FileName = setupExe,
                Arguments = "--purge" + (silent ? " --quiet" : ""),
                WorkingDirectory = Path.GetTempPath(),
                UseShellExecute = false
            };
            Process.Start(start);
            return 0;
        }
        catch (Exception error)
        {
            if (!silent)
            {
                MessageBox.Show("[TD_UNINSTALL_START] 无法启动卸载程序：" + error.Message,
                    Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            return 1;
        }
    }
}
