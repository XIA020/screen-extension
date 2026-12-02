using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Windows.Forms;

internal static class Setup
{
    [STAThread]
    private static int Main(string[] arguments)
    {
        string temporary = null;
        try
        {
            if (arguments.Length == 2 && arguments[0] == "--extract")
            {
                Extract(Path.GetFullPath(arguments[1]));
                return 0;
            }

            bool preflightOnly = false;
            bool experimentalWin10 = false;
            bool releaseUpdate = false;
            bool secondary = false;
            bool uninstall = false;
            bool silent = false;
            bool stagedUninstall = false;
            bool migrateIndependent = false;
            bool rollbackIndependent = false;
            bool rollbackManaged = false;

            for (int i = 0; i < arguments.Length; i++)
            {
                string arg = arguments[i];
                if (arg == "--allow-experimental-win10") experimentalWin10 = true;
                else if (arg == "--preflight-only") preflightOnly = true;
                else if (string.Equals(arg, "--release-update", StringComparison.OrdinalIgnoreCase))
                {
                    releaseUpdate = true;
                }
                else if (string.Equals(arg, "--prepare-second-display", StringComparison.OrdinalIgnoreCase))
                {
                    secondary = true;
                }
                else if (string.Equals(arg, "--migrate-independent-sunshine", StringComparison.OrdinalIgnoreCase))
                {
                    migrateIndependent = true;
                }
                else if (string.Equals(arg, "--rollback-independent-sunshine", StringComparison.OrdinalIgnoreCase))
                {
                    rollbackIndependent = true;
                }
                else if (string.Equals(arg, "--rollback-managed-host", StringComparison.OrdinalIgnoreCase))
                {
                    rollbackManaged = true;
                }
                else if (string.Equals(arg, "--uninstall", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(arg, "-Uninstall", StringComparison.OrdinalIgnoreCase))
                {
                    uninstall = true;
                }
                else if (string.Equals(arg, "--staged-uninstall", StringComparison.OrdinalIgnoreCase))
                {
                    stagedUninstall = true;
                }
                else if (string.Equals(arg, "--quiet", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(arg, "-Quiet", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(arg, "/quiet", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(arg, "/q", StringComparison.OrdinalIgnoreCase))
                {
                    silent = true;
                }
                else
                {
                    return 2;
                }
            }

            if (preflightOnly && (releaseUpdate || secondary || uninstall || migrateIndependent || rollbackIndependent || rollbackManaged)) return 2;
            if (releaseUpdate && (secondary || uninstall || migrateIndependent || rollbackIndependent || rollbackManaged))
                return 2;
            if ((secondary && uninstall) ||
                ((rollbackIndependent || rollbackManaged) && (uninstall || migrateIndependent || secondary)))
                return 2;

            string currentExe = Process.GetCurrentProcess().MainModule.FileName;
            string tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

            // 当从持久安装目录调用卸载时，将自身复制到临时目录并由临时副本执行卸载，以释放安装目录中的文件占用
            if (uninstall && !stagedUninstall && !currentExe.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase))
            {
                string stageDir = Path.Combine(Path.GetTempPath(), "TabletDisplay-Uninstall-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(stageDir);
                string stageExe = Path.Combine(stageDir, "TabletDisplay-Setup.exe");
                File.Copy(currentExe, stageExe, true);
                var stageStart = new ProcessStartInfo
                {
                    FileName = stageExe,
                    Arguments = "--uninstall --staged-uninstall" + (silent ? " --quiet" : ""),
                    UseShellExecute = false
                };
                Process.Start(stageStart);
                return 0;
            }

            temporary = Path.Combine(Path.GetTempPath(), "TabletDisplay-" + Guid.NewGuid().ToString("N"));
            Extract(temporary);

            string scriptArgs = "& " + PowerShellProcess.Quote(Path.Combine(temporary, "Install.ps1"));
            if (preflightOnly) scriptArgs += " -PreflightOnly";
            if (experimentalWin10) scriptArgs += " -AllowExperimentalWin10";
            if (!silent && !uninstall && !rollbackIndependent && !rollbackManaged)
                scriptArgs += " -ShowPreflightWindow";
            if (releaseUpdate) scriptArgs += " -ReleaseUpdate";
            if (secondary) scriptArgs += " -PrepareSecondDisplay";
            if (migrateIndependent) scriptArgs += " -MigrateIndependentSunshine";
            if (rollbackIndependent) scriptArgs += " -RollbackIndependentSunshine";
            if (rollbackManaged) scriptArgs += " -RollbackManagedHost";
            if (uninstall) scriptArgs += " -Uninstall";
            if (!uninstall && !secondary && !rollbackIndependent && !rollbackManaged && !string.IsNullOrEmpty(currentExe) && File.Exists(currentExe))
            {
                scriptArgs += " -InstallerSource " + PowerShellProcess.Quote(currentExe);
            }

            var start = PowerShellProcess.StartInfo("try { " + scriptArgs +
                "; exit $LASTEXITCODE } catch { [Console]::Error.WriteLine($_.Exception.Message); exit 1 }");

            using (var process = Process.Start(start))
            {
                var output = process.StandardOutput.ReadToEndAsync();
                var errorOutput = process.StandardError.ReadToEndAsync();
                process.WaitForExit();
                // A long-lived child can inherit a pipe from the installer.
                System.Threading.Tasks.Task.WaitAll(new System.Threading.Tasks.Task[] { output, errorOutput }, 1000);
                string errors = errorOutput.IsCompleted ? errorOutput.Result.Trim() : "";
                if (preflightOnly || process.ExitCode == 1223 || !silent && process.ExitCode == 3)
                    return process.ExitCode;
                if (errors.Length == 0)
                    errors = "安装程序退出（退出码 " + process.ExitCode + "）。";
                bool success = uninstall ? (process.ExitCode == 0) : (process.ExitCode == 0 || process.ExitCode == 10 || process.ExitCode == 11);
                if (!silent)
                {
                    string completed = uninstall ? "屏幕扩展已卸载。配对凭据、配置文件和第三方组件已保留。" :
                        process.ExitCode == 11 ? "更新完成。请从桌面重新打开「屏幕扩展控制台」。" :
                        secondary || process.ExitCode == 10 ? "第二块扩展屏的组件已安装。请返回屏幕扩展控制台连接设备。" :
                        "安装完成。请在手机或平板打开「屏幕扩展」，再从电脑的「屏幕扩展控制台」扫描设备。";
                    switch (process.ExitCode)
                    {
                        case 12: errors = "控制台已就绪。当前账户或默认音频角色不满足保护条件，已跳过虚拟声卡安装。"; break;
                        case 20: errors = "控制台已就绪。虚拟声卡未安装，本次驱动变更已清理。可重新运行安装程序。"; break;
                        case 21: errors = "控制台已就绪。虚拟声卡事务尚待处理，请使用原桌面账户提权重新运行安装程序。"; break;
                        case 3010: errors = "请重启 Windows，用同一桌面账户登录并以管理员身份重新运行安装程序，完成虚拟声卡验证。"; break;
                    }
                    MessageBox.Show(success ? completed : errors,
                        "屏幕扩展安装程序", MessageBoxButtons.OK, success ? MessageBoxIcon.Information : MessageBoxIcon.Error);
                }
                return success ? 0 : process.ExitCode;
            }
        }
        catch (Exception error)
        {
            MessageBox.Show(error.Message, "屏幕扩展安装程序", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
        finally
        {
            if (temporary != null && Directory.Exists(temporary))
            {
                string root = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                try
                {
                    if (Path.GetFullPath(temporary).StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
                        Path.GetFileName(temporary).StartsWith("TabletDisplay-", StringComparison.Ordinal))
                        Directory.Delete(temporary, true);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    private static void Extract(string destination)
    {
        if (Directory.Exists(destination) || File.Exists(destination))
            throw new IOException("输出目录已存在。请选择一个新目录。");
        using (var payload = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip"))
        using (var archive = new ZipArchive(payload, ZipArchiveMode.Read))
            archive.ExtractToDirectory(destination);
    }
}
