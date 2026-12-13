using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Windows.Forms;

internal static class Setup
{
    private const string Title = "屏幕扩展安装程序 " + AppVersion.Tag;

    [STAThread]
    private static int Main(string[] arguments)
    {
        string temporary = null;
        bool silent = false;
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
            bool purge = false;
            bool stagedUninstall = false;
            bool migrateIndependent = false;
            bool rollbackIndependent = false;
            bool rollbackManaged = false;

            for (int i = 0; i < arguments.Length; i++)
            {
                string arg = arguments[i];
                if (arg == "--allow-experimental-win10") experimentalWin10 = true;
                else if (arg == "--purge") { purge = true; uninstall = true; }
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

            if (purge && (silent || migrateIndependent || experimentalWin10)) return 2;
            if (preflightOnly && (releaseUpdate || secondary || uninstall || migrateIndependent || rollbackIndependent || rollbackManaged)) return 2;
            if (releaseUpdate && (secondary || uninstall || migrateIndependent || rollbackIndependent || rollbackManaged))
                return 2;
            if ((secondary && uninstall) ||
                ((rollbackIndependent || rollbackManaged) && (uninstall || migrateIndependent || secondary)))
                return 2;

            string currentExe = Process.GetCurrentProcess().MainModule.FileName;
            string tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

            // 当从持久安装目录调用卸载时，将自身复制到临时目录并由临时副本执行卸载，以释放安装目录中的文件占用
            if (uninstall && !stagedUninstall && !currentExe.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Path.GetDirectoryName(currentExe), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "TabletDisplay"), StringComparison.OrdinalIgnoreCase))
            {
                string stageDir = Path.Combine(Path.GetTempPath(), "TabletDisplay-Uninstall-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(stageDir);
                string stageExe = Path.Combine(stageDir, "TabletDisplay-Setup.exe");
                File.Copy(currentExe, stageExe, true);
                var stageStart = new ProcessStartInfo
                {
                    FileName = stageExe,
                    Arguments = (purge ? "--purge" : "--uninstall") + " --staged-uninstall" + (silent ? " --quiet" : ""),
                    UseShellExecute = false
                };
                Process.Start(stageStart);
                return 0;
            }

            if (uninstall && !silent)
            {
                if (!purge)
                {
                    var mode = MessageBox.Show("是：普通卸载，保留配对和配置。\n否：进入彻底卸载确认。\n取消：不做更改。",
                        Title, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button3);
                    if (mode == DialogResult.Cancel) return 1223;
                    purge = mode == DialogResult.No;
                }
                if (purge && MessageBox.Show("彻底卸载将永久删除本产品的受控程序文件、配对、当前用户设置、产品日志、下载缓存、插件及可确认独占的设备和驱动包。其他账户数据、旧原型目录、未知文件及归属不明的内容将保留并报告。请先备份并断开串流。\n\n确认彻底卸载？",
                    Title, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK) return 1223;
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
            if (uninstall) scriptArgs += purge ? " -Uninstall -Purge -ConfirmPurge" : " -Uninstall";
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
                bool audioSkipped = !silent && !uninstall && process.ExitCode == 12;
                if (!silent)
                {
                    string completed = purge ? "彻底卸载已完成。其他 Windows 账户的本地数据请在对应账户中核对。" : uninstall ? "屏幕扩展已卸载。配对凭据、配置文件和第三方组件已保留。" :
                        process.ExitCode == 11 ? "更新完成。请从桌面重新打开「屏幕扩展控制台」。" :
                        secondary || process.ExitCode == 10 ? "第二块扩展屏的组件已安装。请返回屏幕扩展控制台连接设备。" :
                        "安装完成。请在手机或平板打开「屏幕扩展」，再从电脑的「屏幕扩展控制台」扫描设备。";
                    switch (process.ExitCode)
                    {
                        case 12:
                            string details = output.IsCompleted ? output.Result : "";
                            string reason = details.Contains("TD_AUDIO_SKIP_ACCOUNT")
                                ? "无法确认安装程序与 Windows 桌面使用同一账户。请用当前桌面账户提权后重试。"
                                : details.Contains("TD_AUDIO_SKIP_DEFAULTS")
                                    ? "至少一个 Windows 音频角色缺少默认播放或录音设备。若需要声音跟随，可启用并设置所需默认设备，再重跑安装包。"
                                    : "未能确认当前账户的默认音频设备可安全还原。请核对 Windows 声音设置，并以当前桌面账户重新运行安装包。";
                            errors = "控制台已就绪，可连接副屏。为保留默认音频设置，本次未自动安装虚拟声卡，依赖它的声音跟随可能不可用。\n\n" + reason;
                            break;
                        case 13:
                            errors = "已执行清理。以下内容已保留：\n";
                            if (output.IsCompleted)
                                foreach (string line in output.Result.Split('\n'))
                                    if (line.StartsWith("TD_RETAINED:")) errors += line.Substring(12).Trim() + "\n";
                            break;
                        case 20: errors = "控制台已就绪。虚拟声卡未安装，本次驱动变更已清理。可重新运行安装程序。"; break;
                        case 21: errors = "控制台已就绪。虚拟声卡事务尚待处理，请使用原桌面账户提权重新运行安装程序。"; break;
                        case 3010: errors = output.IsCompleted && output.Result.Contains("TD_MTT_RESTART") ? "虚拟显示驱动要求重启。请重启 Windows 后再次运行安装包。" : purge ? "请重启 Windows 后再次运行安装包并选择彻底卸载。" : "请重启 Windows，用同一桌面账户登录并以管理员身份重新运行安装程序，完成虚拟声卡验证。"; break;
                    }
                    if (purge && !success && process.ExitCode != 13 && process.ExitCode != 3010) errors += "\n清理未完成。关闭占用程序或重启后，用同一安装包重试彻底卸载。";
                    MessageBox.Show(success ? completed : "[TD_" + (purge ? "PURGE_" : uninstall ? "UNINSTALL_" : "SETUP_") + process.ExitCode + "] " + errors,
                        Title, MessageBoxButtons.OK,
                        success || audioSkipped ? MessageBoxIcon.Information :
                        process.ExitCode == 3010 || process.ExitCode == 13 ? MessageBoxIcon.Warning : MessageBoxIcon.Error);
                }
                return success || audioSkipped ? 0 : process.ExitCode;
            }
        }
        catch (Exception error)
        {
            if (!silent) MessageBox.Show("[TD_SETUP_START] " + error.Message, Title, MessageBoxButtons.OK, MessageBoxIcon.Error);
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
