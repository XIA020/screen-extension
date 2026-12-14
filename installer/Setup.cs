using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

internal static class Setup
{
    private const string InstallTitle = "屏幕扩展安装程序 " + AppVersion.Tag;
    private const string UninstallTitle = "屏幕扩展卸载程序 " + AppVersion.Tag;
    private const string MutexName = @"Global\TabletDisplay-Setup-SingleInstance";
    private const string FallbackMutexName = @"Local\TabletDisplay-Setup-SingleInstance";
    private const string UninstallRegPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\TabletDisplay";
    private const int ExitAlreadyRunning = 1618;
    private const int SwRestore = 9;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int cmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    internal sealed class PreflightSnapshot
    {
        public string SummaryText;
        public string DefaultInstallDir;
        public string ExistingInstallDir;
        public string Support;
        public List<string> Problems = new List<string>();
    }

    internal static bool ValidateInstallDirectory(string path, out string error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(path))
        {
            error = "安装目录不能为空。";
            return false;
        }
        string trimmed = path.Trim();
        if (trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            error = "安装目录包含无效字符。";
            return false;
        }
        string full;
        try
        {
            if (!Path.IsPathRooted(trimmed))
            {
                error = "安装目录必须为本地绝对路径（例如 C:\\Program Files\\TabletDisplay）。";
                return false;
            }
            full = Path.GetFullPath(trimmed).TrimEnd('\\');
        }
        catch (Exception)
        {
            error = "安装目录格式无效。";
            return false;
        }

        string root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root) || root.Length != 3 || root[1] != ':' || root[2] != '\\')
        {
            error = "安装目录必须位于本地磁盘分区下。";
            return false;
        }

        string fullSlash = full + "\\";
        var forbidden = new List<string>
        {
            root,
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Path.GetTempPath()
        };

        for (int i = 0; i < forbidden.Count; i++)
        {
            string item = forbidden[i];
            if (string.IsNullOrWhiteSpace(item)) continue;
            string norm = Path.GetFullPath(item).TrimEnd('\\') + "\\";
            if (string.Equals(fullSlash, norm, StringComparison.OrdinalIgnoreCase))
            {
                error = "禁止直接安装到磁盘根目录或系统受保护目录，请选择独立子文件夹。";
                return false;
            }
        }

        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrWhiteSpace(winDir))
        {
            string winPrefix = Path.GetFullPath(winDir).TrimEnd('\\') + "\\";
            if (fullSlash.StartsWith(winPrefix, StringComparison.OrdinalIgnoreCase))
            {
                error = "禁止安装到 Windows 系统目录内。";
                return false;
            }
        }

        return true;
    }

    private sealed class SetupProgressForm : Form
    {
        private readonly Label headingLabel;
        private readonly Label statusLabel;
        private readonly Label percentLabel;
        private readonly Label hintLabel;
        private readonly ProgressBar progressBar;
        private bool allowClose;

        public SetupProgressForm(string title, string heading, string initialStatus, Icon windowIcon)
        {
            SuspendLayout();
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96f, 96f);
            Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular, GraphicsUnit.Point);
            Text = title;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterScreen;
            MaximizeBox = false;
            MinimizeBox = true;
            ShowInTaskbar = true;
            BackColor = Color.White;
            if (windowIcon != null) Icon = windowIcon;

            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(22, 18, 22, 18),
                ColumnCount = 2,
                RowCount = 4,
                BackColor = Color.White
            };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 32f));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            headingLabel = new Label
            {
                Text = heading,
                Font = new Font("Microsoft YaHei UI", 11.5f, FontStyle.Bold, GraphicsUnit.Point),
                ForeColor = Color.FromArgb(24, 28, 36),
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoEllipsis = true,
                Margin = new Padding(0, 0, 0, 12)
            };

            statusLabel = new Label
            {
                Text = initialStatus,
                ForeColor = Color.FromArgb(56, 66, 82),
                Dock = DockStyle.Fill,
                AutoSize = true,
                AutoEllipsis = true,
                Margin = new Padding(0, 0, 10, 8)
            };

            percentLabel = new Label
            {
                Text = "0%",
                ForeColor = Color.FromArgb(32, 92, 184),
                Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold, GraphicsUnit.Point),
                Dock = DockStyle.Fill,
                AutoSize = true,
                MinimumSize = new Size(48, 0),
                TextAlign = ContentAlignment.MiddleRight,
                Margin = new Padding(0, 0, 0, 8)
            };

            progressBar = new ProgressBar
            {
                Dock = DockStyle.Fill,
                Height = 22,
                Minimum = 0,
                Maximum = 100,
                Value = 0,
                Style = ProgressBarStyle.Continuous,
                Margin = new Padding(0, 2, 0, 10)
            };

            hintLabel = new Label
            {
                Text = "操作进行中，请勿关闭窗口。",
                ForeColor = Color.FromArgb(110, 120, 136),
                Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Regular, GraphicsUnit.Point),
                Dock = DockStyle.Fill,
                AutoSize = true,
                Margin = new Padding(0, 2, 0, 0)
            };

            layout.Controls.Add(headingLabel, 0, 0);
            layout.SetColumnSpan(headingLabel, 2);
            layout.Controls.Add(statusLabel, 0, 1);
            layout.Controls.Add(percentLabel, 1, 1);
            layout.Controls.Add(progressBar, 0, 2);
            layout.SetColumnSpan(progressBar, 2);
            layout.Controls.Add(hintLabel, 0, 3);
            layout.SetColumnSpan(hintLabel, 2);

            Controls.Add(layout);
            ClientSize = new Size(460, 162);
            ResumeLayout(true);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!allowClose)
            {
                e.Cancel = true;
                return;
            }
            base.OnFormClosing(e);
        }

        public void UpdateProgress(int percent, string message)
        {
            if (percent < 0) percent = 0;
            if (percent > 100) percent = 100;
            Action apply = () =>
            {
                if (IsDisposed) return;
                progressBar.Value = percent;
                percentLabel.Text = percent + "%";
                if (!string.IsNullOrEmpty(message)) statusLabel.Text = message;
            };
            if (InvokeRequired)
            {
                if (!IsDisposed && IsHandleCreated)
                {
                    try { BeginInvoke(apply); }
                    catch (ObjectDisposedException) { }
                    catch (InvalidOperationException) { }
                }
            }
            else
            {
                apply();
            }
        }

        public void SetWindowVisible(bool visible)
        {
            Action apply = () =>
            {
                if (IsDisposed) return;
                if (visible)
                {
                    if (!Visible) Show();
                    if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
                    Activate();
                }
                else if (Visible)
                {
                    Hide();
                }
            };
            if (InvokeRequired)
            {
                if (!IsDisposed && IsHandleCreated)
                {
                    try { BeginInvoke(apply); }
                    catch (ObjectDisposedException) { }
                    catch (InvalidOperationException) { }
                }
            }
            else
            {
                apply();
            }
        }

        public void FinishAndClose()
        {
            Action apply = () =>
            {
                if (IsDisposed) return;
                allowClose = true;
                Close();
            };
            if (InvokeRequired)
            {
                if (!IsDisposed && IsHandleCreated)
                {
                    try { BeginInvoke(apply); }
                    catch (ObjectDisposedException) { }
                    catch (InvalidOperationException) { }
                }
            }
            else
            {
                apply();
            }
        }
    }

    private sealed class InstallWizardForm : Form
    {
        private readonly TextBox pathBox;
        private readonly Button browseButton;
        private readonly Label pathHintLabel;
        private readonly Button installButton;
        private readonly bool lockedExisting;
        private readonly bool hasProblems;

        public string SelectedInstallDir { get; private set; }

        public InstallWizardForm(string title, PreflightSnapshot preflight, string initialInstallDir, bool releaseUpdate, Icon windowIcon)
        {
            lockedExisting = !string.IsNullOrWhiteSpace(preflight.ExistingInstallDir);
            hasProblems = preflight.Problems != null && preflight.Problems.Count > 0;
            string effectiveDir = lockedExisting
                ? preflight.ExistingInstallDir
                : (!string.IsNullOrWhiteSpace(initialInstallDir) ? initialInstallDir : preflight.DefaultInstallDir);

            SuspendLayout();
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96f, 96f);
            Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular, GraphicsUnit.Point);
            Text = title;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterScreen;
            MaximizeBox = false;
            MinimizeBox = true;
            ShowInTaskbar = true;
            BackColor = Color.White;
            if (windowIcon != null) Icon = windowIcon;

            var root = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                Padding = new Padding(22, 18, 22, 18),
                ColumnCount = 1,
                RowCount = 6,
                BackColor = Color.White
            };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            root.RowStyles.Add(new RowStyle(SizeType.AutoSize));

            var heading = new Label
            {
                Text = (lockedExisting || releaseUpdate) ? "升级屏幕扩展 " + AppVersion.Tag : "安装屏幕扩展 " + AppVersion.Tag,
                Font = new Font("Microsoft YaHei UI", 12f, FontStyle.Bold, GraphicsUnit.Point),
                ForeColor = Color.FromArgb(24, 28, 36),
                Dock = DockStyle.Fill,
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 6)
            };

            var subtitle = new Label
            {
                Text = hasProblems
                    ? "当前环境未通过安装前检查，请先处理下方提示的问题后再重试。"
                    : "将部署独立串流服务、MttVDD 虚拟显示驱动、桌面控制台与独立卸载程序（完整模式含 VB-CABLE 虚拟声卡）。",
                ForeColor = hasProblems ? Color.FromArgb(180, 35, 24) : Color.FromArgb(72, 82, 98),
                Dock = DockStyle.Fill,
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 10)
            };

            var detailsBox = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                Dock = DockStyle.Fill,
                BackColor = Color.FromArgb(248, 250, 252),
                ForeColor = Color.FromArgb(36, 44, 56),
                BorderStyle = BorderStyle.FixedSingle,
                TabStop = false,
                Text = string.IsNullOrWhiteSpace(preflight.SummaryText) ? "环境体检已完成。" : preflight.SummaryText,
                Margin = new Padding(0, 0, 0, 14)
            };

            var pathPanel = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 3,
                RowCount = 1,
                AutoSize = true,
                Margin = new Padding(0, 0, 0, 4)
            };
            pathPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            pathPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            pathPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            var pathLabel = new Label
            {
                Text = "安装位置：",
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                ForeColor = Color.FromArgb(36, 44, 56),
                Margin = new Padding(0, 6, 8, 0)
            };

            pathBox = new TextBox
            {
                Text = effectiveDir ?? "",
                ReadOnly = lockedExisting,
                Dock = DockStyle.Fill,
                Margin = new Padding(0, 2, 8, 2)
            };

            browseButton = new Button
            {
                Text = "浏览…",
                Enabled = !lockedExisting && !hasProblems,
                AutoSize = true,
                MinimumSize = new Size(76, 28),
                Padding = new Padding(8, 2, 8, 2),
                Margin = new Padding(0)
            };
            browseButton.Click += (sender, e) => ChooseDirectory();

            pathPanel.Controls.Add(pathLabel, 0, 0);
            pathPanel.Controls.Add(pathBox, 1, 0);
            pathPanel.Controls.Add(browseButton, 2, 0);

            pathHintLabel = new Label
            {
                Text = lockedExisting
                    ? "检测到已有受管安装，将原地覆盖升级以保留现有配置与配对信息。"
                    : "默认安装到 Program Files\\TabletDisplay，可点击「浏览…」自定义本地目录。",
                ForeColor = Color.FromArgb(100, 112, 128),
                Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Regular, GraphicsUnit.Point),
                Dock = DockStyle.Fill,
                AutoSize = true,
                Margin = new Padding(0, 2, 0, 14)
            };

            var buttonRow = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.RightToLeft,
                AutoSize = true,
                WrapContents = false,
                Margin = new Padding(0)
            };

            var cancelButton = new Button
            {
                Text = hasProblems ? "关闭" : "取消",
                DialogResult = DialogResult.Cancel,
                AutoSize = true,
                MinimumSize = new Size(88, 32),
                Padding = new Padding(10, 3, 10, 3),
                Margin = new Padding(8, 0, 0, 0)
            };

            installButton = new Button
            {
                Text = (lockedExisting || releaseUpdate) ? "同意并开始升级" : "同意并开始安装",
                Enabled = !hasProblems,
                AutoSize = true,
                MinimumSize = new Size(132, 32),
                Padding = new Padding(12, 3, 12, 3),
                Margin = new Padding(0)
            };
            installButton.Click += (sender, e) => ConfirmInstall();

            buttonRow.Controls.Add(cancelButton);
            buttonRow.Controls.Add(installButton);

            root.Controls.Add(heading, 0, 0);
            root.Controls.Add(subtitle, 0, 1);
            root.Controls.Add(detailsBox, 0, 2);
            root.Controls.Add(pathPanel, 0, 3);
            root.Controls.Add(pathHintLabel, 0, 4);
            root.Controls.Add(buttonRow, 0, 5);

            Controls.Add(root);
            CancelButton = cancelButton;
            if (!hasProblems) AcceptButton = installButton;

            pathBox.TextChanged += (sender, e) => RefreshValidation();
            RefreshValidation();

            ClientSize = new Size(560, 430);
            ResumeLayout(true);
        }

        private void ChooseDirectory()
        {
            using (var dialog = new FolderBrowserDialog())
            {
                dialog.Description = "选择屏幕扩展的安装目录";
                dialog.ShowNewFolderButton = true;
                try
                {
                    string current = pathBox.Text.Trim();
                    if (!string.IsNullOrEmpty(current) && Directory.Exists(current))
                        dialog.SelectedPath = current;
                }
                catch { }
                if (dialog.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(dialog.SelectedPath))
                {
                    string picked = dialog.SelectedPath.Trim().TrimEnd('\\');
                    string leaf = Path.GetFileName(picked);
                    if (!string.Equals(leaf, "TabletDisplay", StringComparison.OrdinalIgnoreCase))
                    {
                        bool hasEntries = false;
                        try
                        {
                            using (var enumerator = Directory.EnumerateFileSystemEntries(picked).GetEnumerator())
                                hasEntries = enumerator.MoveNext();
                        }
                        catch { hasEntries = true; }
                        if (hasEntries || picked.Length <= 3)
                            picked = Path.Combine(picked, "TabletDisplay");
                    }
                    pathBox.Text = picked;
                }
            }
        }

        private void RefreshValidation()
        {
            if (hasProblems)
            {
                installButton.Enabled = false;
                return;
            }
            if (lockedExisting)
            {
                installButton.Enabled = true;
                return;
            }
            string error;
            if (ValidateInstallDirectory(pathBox.Text, out error))
            {
                pathHintLabel.ForeColor = Color.FromArgb(100, 112, 128);
                pathHintLabel.Text = "将安装至：" + Path.GetFullPath(pathBox.Text.Trim()).TrimEnd('\\');
                installButton.Enabled = true;
            }
            else
            {
                pathHintLabel.ForeColor = Color.FromArgb(180, 35, 24);
                pathHintLabel.Text = error;
                installButton.Enabled = false;
            }
        }

        private void ConfirmInstall()
        {
            if (hasProblems) return;
            if (!lockedExisting)
            {
                string error;
                if (!ValidateInstallDirectory(pathBox.Text, out error))
                {
                    RefreshValidation();
                    return;
                }
                SelectedInstallDir = Path.GetFullPath(pathBox.Text.Trim()).TrimEnd('\\');
            }
            else
            {
                SelectedInstallDir = pathBox.Text.Trim().TrimEnd('\\');
            }
            DialogResult = DialogResult.OK;
            Close();
        }
    }

    private sealed class ScriptExecutionResult
    {
        public int ExitCode;
        public string StdOut;
        public string StdErr;
        public Exception Error;
    }

    internal static bool ParseProgressLine(string line, out int percent, out string message)
    {
        percent = 0;
        message = null;
        if (string.IsNullOrEmpty(line) || !line.StartsWith("TD_PROGRESS:", StringComparison.Ordinal))
            return false;
        string rest = line.Substring(12);
        int sep = rest.IndexOf(':');
        if (sep <= 0) return false;
        int parsed;
        if (!int.TryParse(rest.Substring(0, sep).Trim(), out parsed)) return false;
        if (parsed < 0) parsed = 0;
        if (parsed > 100) parsed = 100;
        percent = parsed;
        message = rest.Substring(sep + 1).Trim();
        return true;
    }

    internal static PreflightSnapshot ParsePreflightJson(string stdout, string fallbackInstallDir)
    {
        var snapshot = new PreflightSnapshot
        {
            DefaultInstallDir = fallbackInstallDir,
            SummaryText = ""
        };
        if (string.IsNullOrWhiteSpace(stdout)) return snapshot;
        int start = stdout.IndexOf('{');
        int end = stdout.LastIndexOf('}');
        if (start < 0 || end <= start) return snapshot;
        string json = stdout.Substring(start, end - start + 1);
        try
        {
            var serializer = new JavaScriptSerializer();
            var map = serializer.DeserializeObject(json) as Dictionary<string, object>;
            if (map == null) return snapshot;
            object val;
            if (map.TryGetValue("SummaryText", out val) && val != null)
                snapshot.SummaryText = Convert.ToString(val);
            if (map.TryGetValue("DefaultInstallDir", out val) && val != null && !string.IsNullOrWhiteSpace(Convert.ToString(val)))
                snapshot.DefaultInstallDir = Convert.ToString(val);
            if (map.TryGetValue("ExistingInstallDir", out val) && val != null && !string.IsNullOrWhiteSpace(Convert.ToString(val)))
                snapshot.ExistingInstallDir = Convert.ToString(val);
            if (map.TryGetValue("Support", out val) && val != null)
                snapshot.Support = Convert.ToString(val);
            if (map.TryGetValue("Problems", out val) && val != null)
            {
                var enumerable = val as IEnumerable;
                if (enumerable != null && !(val is string))
                {
                    foreach (object item in enumerable)
                    {
                        string text = Convert.ToString(item);
                        if (!string.IsNullOrWhiteSpace(text)) snapshot.Problems.Add(text);
                    }
                }
                else if (val is string && !string.IsNullOrWhiteSpace((string)val))
                {
                    snapshot.Problems.Add((string)val);
                }
            }
        }
        catch { }
        return snapshot;
    }

    private static string ReadRegisteredInstallLocation()
    {
        try
        {
            using (var key = Registry.LocalMachine.OpenSubKey(UninstallRegPath))
            {
                if (key == null) return null;
                string location = key.GetValue("InstallLocation") as string;
                if (string.IsNullOrWhiteSpace(location)) return null;
                return Path.GetFullPath(location.Trim()).TrimEnd('\\');
            }
        }
        catch { return null; }
    }

    private static bool ShouldStageUninstall(string currentExe, string tempRoot, out string detectedInstallDir)
    {
        detectedInstallDir = null;
        if (string.IsNullOrEmpty(currentExe)) return false;
        if (currentExe.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase)) return false;
        string currentDir = Path.GetDirectoryName(Path.GetFullPath(currentExe));
        if (string.IsNullOrEmpty(currentDir)) return false;
        currentDir = currentDir.TrimEnd('\\');

        string defaultDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "TabletDisplay").TrimEnd('\\');
        string registeredDir = ReadRegisteredInstallLocation();
        if (string.Equals(currentDir, defaultDir, StringComparison.OrdinalIgnoreCase) ||
            (!string.IsNullOrEmpty(registeredDir) && string.Equals(currentDir, registeredDir, StringComparison.OrdinalIgnoreCase)) ||
            File.Exists(Path.Combine(currentDir, "managed.json")) ||
            File.Exists(Path.Combine(currentDir, "CameraPreview.exe")) ||
            File.Exists(Path.Combine(currentDir, "卸载屏幕扩展.exe")))
        {
            detectedInstallDir = currentDir;
            return true;
        }
        return false;
    }

    private static bool TryAcquireInstanceMutex(bool waitForHandoff, out Mutex mutex)
    {
        mutex = null;
        Mutex created;
        try { created = new Mutex(false, MutexName); }
        catch (UnauthorizedAccessException) { created = new Mutex(false, FallbackMutexName); }

        bool acquired = false;
        try
        {
            acquired = created.WaitOne(waitForHandoff ? 5000 : 0, false);
        }
        catch (AbandonedMutexException)
        {
            acquired = true;
        }

        if (acquired)
        {
            mutex = created;
            return true;
        }

        created.Dispose();
        return false;
    }

    private static void ReleaseInstanceMutex(ref Mutex mutex)
    {
        if (mutex == null) return;
        try { mutex.ReleaseMutex(); }
        catch (ApplicationException) { }
        catch (ObjectDisposedException) { }
        mutex.Dispose();
        mutex = null;
    }

    private static void ActivateExistingInstallerWindow()
    {
        uint selfPid = (uint)Process.GetCurrentProcess().Id;
        EnumWindows((hWnd, lParam) =>
        {
            if (!IsWindowVisible(hWnd)) return true;
            uint pid;
            GetWindowThreadProcessId(hWnd, out pid);
            if (pid == selfPid) return true;
            var title = new StringBuilder(256);
            if (GetWindowText(hWnd, title, title.Capacity) <= 0) return true;
            string text = title.ToString();
            if (text.StartsWith("屏幕扩展安装程序", StringComparison.Ordinal) ||
                text.StartsWith("屏幕扩展卸载程序", StringComparison.Ordinal) ||
                text.StartsWith("屏幕扩展安装前体检", StringComparison.Ordinal) ||
                text.StartsWith("屏幕扩展安装向导", StringComparison.Ordinal))
            {
                ShowWindow(hWnd, SwRestore);
                SetForegroundWindow(hWnd);
                return false;
            }
            return true;
        }, IntPtr.Zero);
    }

    private static ScriptExecutionResult ExecuteScript(
        string temporary,
        string scriptArgs,
        Action<int, string> onProgress,
        Action<bool> onVisibilityChange,
        bool skipExtract)
    {
        var result = new ScriptExecutionResult { ExitCode = 1, StdOut = "", StdErr = "" };
        try
        {
            if (!skipExtract)
            {
                if (onProgress != null) onProgress(2, "正在解压安装包组件…");
                Extract(temporary);
            }
            if (onProgress != null) onProgress(5, "正在启动安装脚本…");

            var start = PowerShellProcess.StartInfo("try { " + scriptArgs +
                "; exit $LASTEXITCODE } catch { [Console]::Error.WriteLine($_.Exception.Message); exit 1 }");
            start.WorkingDirectory = Path.GetTempPath();

            var outBuffer = new StringBuilder();
            var errBuffer = new StringBuilder();
            object outLock = new object();
            object errLock = new object();
            using (var outDone = new ManualResetEventSlim(false))
            using (var errDone = new ManualResetEventSlim(false))
            using (var process = Process.Start(start))
            {
                process.OutputDataReceived += (sender, e) =>
                {
                    if (e.Data == null)
                    {
                        outDone.Set();
                        return;
                    }
                    lock (outLock)
                    {
                        outBuffer.AppendLine(e.Data);
                    }
                    if (string.Equals(e.Data, "TD_PROGRESS_HIDE", StringComparison.Ordinal))
                    {
                        if (onVisibilityChange != null) onVisibilityChange(false);
                        return;
                    }
                    int pct;
                    string msg;
                    if (ParseProgressLine(e.Data, out pct, out msg))
                    {
                        if (onVisibilityChange != null) onVisibilityChange(true);
                        if (onProgress != null) onProgress(pct, msg);
                    }
                };
                process.ErrorDataReceived += (sender, e) =>
                {
                    if (e.Data == null)
                    {
                        errDone.Set();
                        return;
                    }
                    lock (errLock)
                    {
                        errBuffer.AppendLine(e.Data);
                    }
                };
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                process.WaitForExit();
                // A long-lived child can inherit a pipe from the installer.
                outDone.Wait(1000);
                errDone.Wait(1000);
                result.ExitCode = process.ExitCode;
                lock (outLock) { result.StdOut = outBuffer.ToString(); }
                lock (errLock) { result.StdErr = errBuffer.ToString().Trim(); }
            }
        }
        catch (Exception error)
        {
            result.Error = error;
        }
        return result;
    }

    private static void ScheduleStagedSelfDelete(string currentExe, string tempRoot, string installDirToTry)
    {
        try
        {
            string stageDir = Path.GetDirectoryName(Path.GetFullPath(currentExe));
            if (string.IsNullOrEmpty(stageDir)) return;
            string fullStage = Path.GetFullPath(stageDir);
            if (!fullStage.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFileName(fullStage).StartsWith("TabletDisplay-Uninstall-", StringComparison.Ordinal))
                return;

            string extraRemove = "";
            if (!string.IsNullOrWhiteSpace(installDirToTry))
            {
                string err;
                if (ValidateInstallDirectory(installDirToTry, out err))
                {
                    string norm = Path.GetFullPath(installDirToTry).TrimEnd('\\');
                    extraRemove = " & rmdir \"" + norm + "\" 2>nul";
                }
            }

            var cleanup = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                Arguments = "/d /c ping 127.0.0.1 -n 3 >nul" + extraRemove + " & rmdir /s /q \"" + fullStage + "\"",
                WorkingDirectory = Path.GetTempPath(),
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            Process.Start(cleanup);
        }
        catch { }
    }

    [STAThread]
    private static int Main(string[] arguments)
    {
        string temporary = null;
        bool silent = false;
        bool stagedUninstall = false;
        string currentExe = Process.GetCurrentProcess().MainModule.FileName;
        string tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string dialogTitle = InstallTitle;
        string installDirArg = null;
        Mutex instanceMutex = null;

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
            bool migrateIndependent = false;
            bool rollbackIndependent = false;
            bool rollbackManaged = false;

            string exeName = Path.GetFileNameWithoutExtension(currentExe) ?? "";
            if (exeName.IndexOf("卸载", StringComparison.Ordinal) >= 0 ||
                exeName.IndexOf("Uninstall", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                uninstall = true;
                purge = true;
            }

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
                    purge = true;
                }
                else if (string.Equals(arg, "--staged-uninstall", StringComparison.OrdinalIgnoreCase))
                {
                    stagedUninstall = true;
                }
                else if (string.Equals(arg, "--install-dir", StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 >= arguments.Length) return 2;
                    installDirArg = arguments[++i];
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

            // 卸载流程统一收口为默认彻底卸载（仍保留第三方既有软件与未知文件安全保护）。
            if (uninstall) purge = true;
            dialogTitle = uninstall ? UninstallTitle : InstallTitle;

            if (uninstall && (migrateIndependent || experimentalWin10)) return 2;
            if (preflightOnly && (releaseUpdate || secondary || uninstall || migrateIndependent || rollbackIndependent || rollbackManaged)) return 2;
            if (releaseUpdate && (secondary || uninstall || migrateIndependent || rollbackIndependent || rollbackManaged))
                return 2;
            if ((secondary && uninstall) ||
                ((rollbackIndependent || rollbackManaged) && (uninstall || migrateIndependent || secondary)))
                return 2;

            if (!string.IsNullOrWhiteSpace(installDirArg))
            {
                string dirError;
                if (!ValidateInstallDirectory(installDirArg, out dirError))
                {
                    if (!silent) MessageBox.Show("[TD_SETUP_2] " + dirError, dialogTitle, MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return 2;
                }
                installDirArg = Path.GetFullPath(installDirArg.Trim()).TrimEnd('\\');
            }

            if (!preflightOnly)
            {
                if (!TryAcquireInstanceMutex(stagedUninstall, out instanceMutex))
                {
                    if (!silent)
                    {
                        ActivateExistingInstallerWindow();
                        MessageBox.Show(
                            "已有屏幕扩展安装或卸载程序正在运行，请等待当前操作完成后再试。",
                            dialogTitle, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                    return ExitAlreadyRunning;
                }
            }

            // 当从持久安装目录（默认或自定义路径）调用卸载时，将自身复制到临时目录并由临时副本执行卸载，以释放安装目录中的文件占用
            string detectedInstallDir;
            if (uninstall && !stagedUninstall && ShouldStageUninstall(currentExe, tempRoot, out detectedInstallDir))
            {
                string stageDir = Path.Combine(Path.GetTempPath(), "TabletDisplay-Uninstall-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(stageDir);
                string stageExe = Path.Combine(stageDir, "TabletDisplay-Setup.exe");
                File.Copy(currentExe, stageExe, true);
                string stageArgs = "--purge --staged-uninstall";
                if (silent) stageArgs += " --quiet";
                string forwardDir = installDirArg ?? detectedInstallDir;
                if (!string.IsNullOrWhiteSpace(forwardDir))
                    stageArgs += " --install-dir \"" + forwardDir.Replace("\"", "") + "\"";
                var stageStart = new ProcessStartInfo
                {
                    FileName = stageExe,
                    Arguments = stageArgs,
                    WorkingDirectory = stageDir,
                    UseShellExecute = false
                };
                ReleaseInstanceMutex(ref instanceMutex);
                Process.Start(stageStart);
                return 0;
            }

            if (uninstall && !silent)
            {
                if (MessageBox.Show(
                    "确认卸载屏幕扩展？\n\n" +
                    "将彻底清理本软件的程序文件、后台服务、配置、日志、缓存、配对信息，以及可确认由本软件独占安装的虚拟显示与虚拟声卡驱动。\n\n" +
                    "若电脑原本独立安装过第三方软件（如独立 Sunshine、独立 VB-CABLE）或安装目录存在未知文件，将自动保留并在结束时提示。请先断开串流后继续。",
                    dialogTitle, MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK)
                    return 1223;
            }

            temporary = Path.Combine(Path.GetTempPath(), "TabletDisplay-" + Guid.NewGuid().ToString("N"));

            bool useInteractiveWizard = !silent && !preflightOnly && !uninstall && !secondary && !rollbackIndependent && !rollbackManaged;
            bool preExtracted = false;
            Icon appIcon = null;
            if (!silent && !preflightOnly)
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                try { appIcon = Icon.ExtractAssociatedIcon(currentExe); } catch { }
            }

            try
            {
                if (useInteractiveWizard)
                {
                    Extract(temporary);
                    preExtracted = true;
                    string preflightArgs = "& " + PowerShellProcess.Quote(Path.Combine(temporary, "Install.ps1")) + " -PreflightOnly";
                    if (experimentalWin10) preflightArgs += " -AllowExperimentalWin10";
                    if (!string.IsNullOrWhiteSpace(installDirArg))
                        preflightArgs += " -InstallDir " + PowerShellProcess.Quote(installDirArg);

                    var preflightResult = ExecuteScript(temporary, preflightArgs, null, null, true);
                    if (preflightResult.Error != null) throw preflightResult.Error;

                    string defaultDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "TabletDisplay");
                    var snapshot = ParsePreflightJson(preflightResult.StdOut, defaultDir);
                    if (string.IsNullOrWhiteSpace(snapshot.SummaryText) && !string.IsNullOrWhiteSpace(preflightResult.StdErr))
                    {
                        snapshot.Problems.Add(preflightResult.StdErr);
                        snapshot.SummaryText = preflightResult.StdErr;
                    }

                    using (var wizard = new InstallWizardForm(dialogTitle, snapshot, installDirArg, releaseUpdate, appIcon))
                    {
                        DialogResult answer = wizard.ShowDialog();
                        if (snapshot.Problems.Count > 0) return 3;
                        if (answer != DialogResult.OK) return 1223;
                        if (!string.IsNullOrWhiteSpace(wizard.SelectedInstallDir))
                            installDirArg = wizard.SelectedInstallDir;
                    }
                }

                string scriptArgs = "& " + PowerShellProcess.Quote(Path.Combine(temporary, "Install.ps1"));
                if (preflightOnly) scriptArgs += " -PreflightOnly";
                if (experimentalWin10) scriptArgs += " -AllowExperimentalWin10";
                if (releaseUpdate) scriptArgs += " -ReleaseUpdate";
                if (secondary) scriptArgs += " -PrepareSecondDisplay";
                if (migrateIndependent) scriptArgs += " -MigrateIndependentSunshine";
                if (rollbackIndependent) scriptArgs += " -RollbackIndependentSunshine";
                if (rollbackManaged) scriptArgs += " -RollbackManagedHost";
                if (uninstall) scriptArgs += " -Uninstall -Purge -ConfirmPurge";
                if (!string.IsNullOrWhiteSpace(installDirArg))
                    scriptArgs += " -InstallDir " + PowerShellProcess.Quote(installDirArg);
                if (!uninstall && !secondary && !rollbackIndependent && !rollbackManaged && !string.IsNullOrEmpty(currentExe) && File.Exists(currentExe))
                {
                    scriptArgs += " -InstallerSource " + PowerShellProcess.Quote(currentExe);
                }

                ScriptExecutionResult execResult;
                if (!silent && !preflightOnly)
                {
                    string heading = uninstall ? "正在彻底卸载屏幕扩展…" :
                        releaseUpdate ? "正在更新屏幕扩展…" :
                        secondary ? "正在配置第二块扩展屏…" : "正在安装屏幕扩展…";
                    string initialStatus = uninstall ? "正在准备卸载环境…" :
                        preExtracted ? "正在启动安装脚本…" : "正在解压安装包组件…";
                    ScriptExecutionResult captured = null;
                    using (var form = new SetupProgressForm(dialogTitle, heading, initialStatus, appIcon))
                    {
                        form.Shown += (sender, args) =>
                        {
                            Task.Factory.StartNew(() =>
                            {
                                try
                                {
                                    captured = ExecuteScript(
                                        temporary,
                                        scriptArgs,
                                        (pct, msg) => form.UpdateProgress(pct, msg),
                                        vis => form.SetWindowVisible(vis),
                                        preExtracted);
                                }
                                finally
                                {
                                    form.FinishAndClose();
                                }
                            });
                        };
                        Application.Run(form);
                    }
                    execResult = captured ?? new ScriptExecutionResult { ExitCode = 1, StdErr = "安装任务未返回执行结果。" };
                }
                else
                {
                    execResult = ExecuteScript(temporary, scriptArgs, null, null, preExtracted);
                }

                if (execResult.Error != null) throw execResult.Error;

                int exitCode = execResult.ExitCode;
                string details = execResult.StdOut ?? "";
                string errors = (execResult.StdErr ?? "").Trim();

                if (preflightOnly || exitCode == 1223 || (!silent && exitCode == 3))
                    return exitCode;
                if (errors.Length == 0)
                    errors = (uninstall ? "卸载程序退出" : "安装程序退出") + "（退出码 " + exitCode + "）。";
                bool success = uninstall ? (exitCode == 0) : (exitCode == 0 || exitCode == 10 || exitCode == 11);
                bool audioSkipped = !silent && !uninstall && exitCode == 12;
                if (!silent)
                {
                    string completed = uninstall ? "彻底卸载已完成。其他 Windows 账户的本地数据请在对应账户中核对。" :
                        exitCode == 11 ? "更新完成。请从桌面重新打开「屏幕扩展控制台」。" :
                        secondary || exitCode == 10 ? "第二块扩展屏的组件已安装。请返回屏幕扩展控制台连接设备。" :
                        "安装完成。请在手机或平板打开「屏幕扩展」，再从电脑的「屏幕扩展控制台」扫描设备。";
                    switch (exitCode)
                    {
                        case 12:
                            string reason = details.Contains("TD_AUDIO_SKIP_ACCOUNT")
                                ? "无法确认安装程序与 Windows 桌面使用同一账户。请用当前桌面账户提权后重试。"
                                : details.Contains("TD_AUDIO_SKIP_DEFAULTS")
                                    ? "至少一个 Windows 音频角色缺少默认播放或录音设备。若需要声音跟随，可启用并设置所需默认设备，再重跑安装包。"
                                    : "未能确认当前账户的默认音频设备可安全还原。请核对 Windows 声音设置，并以当前桌面账户重新运行安装包。";
                            errors = "控制台已就绪，可连接副屏。为保留默认音频设置，本次未自动安装虚拟声卡，依赖它的声音跟随可能不可用。\n\n" + reason;
                            break;
                        case 13:
                            errors = "已执行清理。以下内容已保留：\n";
                            foreach (string line in details.Split('\n'))
                                if (line.StartsWith("TD_RETAINED:", StringComparison.Ordinal)) errors += line.Substring(12).Trim() + "\n";
                            break;
                        case 20: errors = "控制台已就绪。虚拟声卡未安装，本次驱动变更已清理。可重新运行安装程序。"; break;
                        case 21: errors = "控制台已就绪。虚拟声卡事务尚待处理，请使用原桌面账户提权重新运行安装程序。"; break;
                        case 3010: errors = details.Contains("TD_MTT_RESTART") ? "虚拟显示驱动要求重启。请重启 Windows 后再次运行安装包。" : uninstall ? "请重启 Windows 后再次运行卸载程序以完成清理。" : "请重启 Windows，用同一桌面账户登录并以管理员身份重新运行安装程序，完成虚拟声卡验证。"; break;
                    }
                    if (uninstall && !success && exitCode != 13 && exitCode != 3010)
                        errors += "\n清理未完成。关闭占用程序或重启后，用同一安装包重试彻底卸载。";
                    MessageBox.Show(success ? completed : "[TD_" + (purge ? "PURGE_" : uninstall ? "UNINSTALL_" : "SETUP_") + exitCode + "] " + errors,
                        dialogTitle, MessageBoxButtons.OK,
                        success || audioSkipped ? MessageBoxIcon.Information :
                        exitCode == 3010 || exitCode == 13 ? MessageBoxIcon.Warning : MessageBoxIcon.Error);
                }
                return success || audioSkipped ? 0 : exitCode;
            }
            finally
            {
                if (appIcon != null) appIcon.Dispose();
            }
        }
        catch (Exception error)
        {
            if (!silent) MessageBox.Show("[TD_SETUP_START] " + error.Message, dialogTitle, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }
        finally
        {
            ReleaseInstanceMutex(ref instanceMutex);
            if (temporary != null && Directory.Exists(temporary))
            {
                try
                {
                    if (Path.GetFullPath(temporary).StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase) &&
                        Path.GetFileName(temporary).StartsWith("TabletDisplay-", StringComparison.Ordinal))
                        Directory.Delete(temporary, true);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            if (stagedUninstall)
            {
                ScheduleStagedSelfDelete(currentExe, tempRoot, installDirArg);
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
