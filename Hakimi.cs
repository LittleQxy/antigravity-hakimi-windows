using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8")]
[assembly: System.Reflection.AssemblyTitle("哈基米")]
[assembly: System.Reflection.AssemblyProduct("Hakimi Desktop")]
[assembly: System.Reflection.AssemblyVersion("0.4.0.0")]

namespace HakimiDesktop
{
    internal static class Program
    {
        internal static readonly string InstallDir = AppDomain.CurrentDomain.BaseDirectory;
        internal static readonly string PluginDir = Path.Combine(InstallDir, "plugin");

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);
        [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();

        [STAThread]
        private static int Main(string[] args)
        {
            SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            SetCurrentProcessExplicitAppUserModelID("Hakimi.Desktop");
            try {
                if (NativeSetup.IsSetupInvocation(args)) return NativeSetup.Run(args);
                if (args.Length == 1 && args[0] == "--sign-in") {
                    OpenSignIn();
                } else if (args.Length == 1 && args[0] == "--dashboard") {
                    Application.Run(new UsageWindow());
                } else if (args.Length == 1 && args[0] == "--maintenance") {
                    Application.Run(new MaintenanceWindow());
                } else if (args.Length == 0) {
                    using (Process host = LaunchWhenReady()) {
                        bool first;
                        using (var singleTray = new System.Threading.Mutex(false, @"Local\HakimiDesktop.UsageTray", out first)) {
                            if (host != null && first) {
                                using (var tray = new ClientTray(host)) Application.Run(tray);
                            }
                        }
                    }
                } else {
                    throw new ArgumentException("直接启动可进入聊天窗口。用量和维护入口分别为 --dashboard 和 --maintenance。");
                }
                return 0;
            } catch (Exception error) {
                MessageBox.Show(error.Message, "哈基米", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }

        internal static ProcessStartInfo DesktopStartInfo(string hostDirectory, string profile)
        {
            // Google receives shell callbacks directly. An explicit profile is only used for a private chat launch.
            var start = new ProcessStartInfo(Path.Combine(hostDirectory, "Antigravity.exe"));
            start.UseShellExecute = false;
            start.WorkingDirectory = hostDirectory;
            if (profile != null) start.Arguments = "\"--user-data-dir=" + profile + "\"";
            return start;
        }

        private static Process LaunchWhenReady()
        {
            Process request;
            using (NativeHost.MutationLock()) {
                if (!NativeHost.Layout(NativeHost.Host)) throw new FileNotFoundException("桌面副本不完整，请重新运行 HakimiSetup.exe。");
                Directory.CreateDirectory(NativeHost.Profile);
                request = Process.Start(DesktopStartInfo(NativeHost.Host, NativeHost.Profile));
                if (request == null) throw new IOException("桌面程序未启动。");
                // Process.Start has created the process before the writer lock is released.
            }
            bool retained = false;
            try {
                var clock = Stopwatch.StartNew();
                long lastLookup = -2000;
                while (clock.ElapsedMilliseconds < 60000) {
                    request.Refresh();
                    if (!request.HasExited && request.MainWindowHandle != IntPtr.Zero) { retained = true; return request; }
                    if (clock.ElapsedMilliseconds - lastLookup >= 1500) {
                        var existing = FindPrivateWindow();
                        if (existing != null) return existing;
                        lastLookup = clock.ElapsedMilliseconds;
                        if (request.HasExited && !NativeHost.AnyRunning(NativeHost.Host) && clock.ElapsedMilliseconds > 3500) break;
                    }
                    System.Threading.Thread.Sleep(180);
                }
                throw new IOException("未发现使用哈基米资料目录的聊天窗口。请先打开隐藏的桌面窗口，或从开始菜单检查版本与诊断。");
            } finally { if (!retained) request.Dispose(); }
        }

        internal static int[] PrivateProfilePids()
        {
            // Select only ProcessId. Never read or persist a command line or a shell callback URL.
            string profile = NativeHost.Profile.Replace(@"\", @"\\").Replace("'", @"\'").Replace("[", "[[]").Replace("%", "[%]").Replace("_", "[_]");
            string query = "SELECT ProcessId FROM Win32_Process WHERE Name='Antigravity.exe' AND CommandLine LIKE '%--user-data-dir=" +
                profile + "\"%' AND NOT (CommandLine LIKE '%--type=%')";
            var ids = new List<int>();
            using (var lookup = new System.Management.ManagementObjectSearcher(query))
            using (var rows = lookup.Get())
                foreach (System.Management.ManagementObject row in rows) using (row) ids.Add(Convert.ToInt32(row["ProcessId"]));
            return ids.ToArray();
        }

        private static Process FindPrivateWindow()
        {
            string image = Path.Combine(NativeHost.Host, "Antigravity.exe");
            try {
                foreach (int pid in PrivateProfilePids()) {
                    Process candidate = null;
                    try {
                        candidate = Process.GetProcessById(pid);
                        if (candidate.MainWindowHandle == IntPtr.Zero || !String.Equals(candidate.MainModule.FileName, image,
                            StringComparison.OrdinalIgnoreCase)) continue;
                        var result = candidate; candidate = null; return result;
                    } catch (ArgumentException) { } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
                    finally { if (candidate != null) candidate.Dispose(); }
                }
            } catch (System.Management.ManagementException) { } catch (UnauthorizedAccessException) { }
            return null;
        }

        internal static string SignInHost(string origin)
        {
            try {
                if (!String.IsNullOrWhiteSpace(origin) && !String.Equals(Path.GetFullPath(origin).TrimEnd('\\'),
                    OfficialSource.CachedHost.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) {
                    NativeHost.LocalSource(origin);
                    NativeHost.VerifyHost(origin, true); return origin;
                }
            } catch (IOException) { } catch (UnauthorizedAccessException) { } catch (ArgumentException) { } catch (NotSupportedException) { }
            NativeHost.VerifyHost(NativeHost.Host, false);
            return NativeHost.Host;
        }

        internal static void OpenSignIn()
        {
            if (MessageBox.Show("在 Google 的默认资料窗口完成登录，再回到独立哈基米窗口。浏览器回跳会直接交给 Google。继续吗？",
                "哈基米 · 官方登录", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK) return;
            using (NativeHost.MutationLock()) {
                string origin = null;
                try { origin = NativeHost.ReadOrigin(); }
                catch (IOException) { } catch (UnauthorizedAccessException) { } catch (ArgumentException) { }
                catch (InvalidOperationException) { } catch (FormatException) { }
                using (Process child = Process.Start(DesktopStartInfo(SignInHost(origin), null))) { }
            }
        }

        internal static string FindNode()
        {
            foreach (string directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)) {
                string root = directory.Trim().Trim('"');
                if (!Path.IsPathRooted(root)) continue;
                string executable = Path.Combine(root, "node.exe");
                if (File.Exists(executable)) return executable;
            }
            throw new FileNotFoundException("用量看板需要 Node.js 22 或更高版本。安装后重新打开看板即可。");
        }

        internal static void OpenTool(string arguments)
        {
            try {
                using (Process child = Process.Start(new ProcessStartInfo(Application.ExecutablePath, arguments) {
                    UseShellExecute = false, WorkingDirectory = InstallDir
                })) { }
            } catch (Exception error) {
                MessageBox.Show(error.Message, "哈基米", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
    }

    internal sealed class ClientTray : ApplicationContext
    {
        private readonly NotifyIcon icon = new NotifyIcon();
        private readonly ContextMenuStrip menu = new ContextMenuStrip();
        private readonly Timer hostLifetime = new Timer();
        private readonly Timer updates = new Timer();
        private readonly DesktopControls controls;
        private readonly ToolStripMenuItem maintenance = new ToolStripMenuItem("版本与诊断");
        private Icon currentIcon;
        private bool checking, stopping;
        private string notifiedVersion;
        private bool checkingClient;
        private Version notifiedClientVersion;
        private UsageWindow dashboard;

        internal ClientTray(Process host)
        {
            currentIcon = Appearance.LoadIcon();
            icon.Text = "哈基米";
            icon.Icon = currentIcon;
            icon.ContextMenuStrip = menu;
            icon.DoubleClick += delegate { ShowUsage(); };
            icon.Visible = true;
            controls = new DesktopControls(host.Id, Notify);
            var hints = new ToolStripMenuItem("控件中文提示") { Checked = controls.HintsEnabled };
            hints.Click += delegate {
                try { controls.SetHints(!controls.HintsEnabled); hints.Checked = controls.HintsEnabled; }
                catch (Exception error) { Notify(error.Message); }
            };
            menu.Items.Add("在官方窗口登录…", null, delegate { Program.OpenTool("--sign-in"); });
            menu.Items.Add("复制 /compact 命令", null, delegate {
                try { Clipboard.SetText("/compact"); Notify("已复制 /compact，可在所需对话的输入框粘贴并发送。"); }
                catch (Exception error) { Notify(error.Message); }
            });
            menu.Items.Add("打开用量看板", null, delegate { ShowUsage(); });
            menu.Items.Add("模型与 Fork 快捷键…", null, delegate { controls.EditKeys(); });
            menu.Items.Add(hints);
            var appearance = new ToolStripMenuItem("图标");
            appearance.DropDownItems.Add("选择并预览…", null, delegate { ChangeIcon(false); });
            appearance.DropDownItems.Add("还原默认图标…", null, delegate { ChangeIcon(true); });
            menu.Items.Add(appearance);
            maintenance.Click += delegate { Program.OpenTool("--maintenance"); };
            menu.Items.Add(maintenance);
            menu.Items.Add("退出哈基米托盘", null, delegate { ExitThread(); });
            hostLifetime.Interval = 2500;
            hostLifetime.Tick += delegate { if (host.HasExited) ExitThread(); };
            hostLifetime.Start();
            updates.Interval = 15000;
            updates.Tick += delegate { updates.Interval = 3600000; CheckForUpdate(); CheckClientUpdate(); };
            updates.Start();
        }

        private void Notify(string message)
        {
            if (!stopping) icon.ShowBalloonTip(3000, "哈基米", message, ToolTipIcon.Info);
        }

        private void ChangeIcon(bool reset)
        {
            try {
                if (!(reset ? Appearance.Restore(null) : Appearance.Choose(null))) return;
                Icon previous = currentIcon;
                currentIcon = Appearance.LoadIcon();
                icon.Icon = currentIcon;
                if (dashboard != null && !dashboard.IsDisposed) dashboard.ReloadIcon();
                previous.Dispose();
            } catch (Exception error) { MessageBox.Show(error.Message, "哈基米 · 图标"); }
        }

        private async void CheckClientUpdate()
        {
            if (checkingClient || stopping) return;
            checkingClient = true;
            try {
                ClientRelease release = await ClientRelease.FromInstallation().CheckAsync();
                if (!stopping && release.HasUpdate && !Object.Equals(notifiedClientVersion, release.Latest)) {
                    notifiedClientVersion = release.Latest;
                    Notify("哈基米 " + release.Latest.ToString(3) + " 已发布，可从「版本与诊断」打开发行页。");
                }
            } finally { checkingClient = false; }
        }

        private async void CheckForUpdate()
        {
            if (checking || stopping) return;
            checking = true;
            try {
                ReleaseState state = await MaintenanceWindow.ReadState("Status");
                if (stopping) return;
                if (state.state == "updateAvailable") {
                    maintenance.Text = "可同步桌面副本 " + state.sourceVersion;
                    if (notifiedVersion != state.sourceVersion) {
                        notifiedVersion = state.sourceVersion;
                        Notify("本机官方 App 已更新，可从「版本与诊断」同步至 " + state.sourceVersion + "。");
                    }
                } else {
                    maintenance.Text = "版本与诊断";
                }
            } catch (Exception) {
                // Manual maintenance reports the actual error, without interrupting chat.
            } finally { checking = false; }
        }

        private void ShowUsage()
        {
            if (dashboard == null || dashboard.IsDisposed) dashboard = new UsageWindow();
            dashboard.Show();
            if (dashboard.WindowState == FormWindowState.Minimized) dashboard.WindowState = FormWindowState.Normal;
            dashboard.Activate();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) {
                stopping = true;
                updates.Dispose(); controls.Dispose();
                hostLifetime.Dispose();
                icon.Visible = false;
                icon.Dispose();
                currentIcon.Dispose();
                menu.Dispose();
                if (dashboard != null && !dashboard.IsDisposed) dashboard.Close();
            }
            base.Dispose(disposing);
        }
    }

    public class Counters
    {
        public long input { get; set; }
        public long output { get; set; }
        public long cache { get; set; }
    }

    public class Usage : Counters
    {
        public bool archive { get; set; }
        public bool unknownCalls { get; set; }
        public Dictionary<string, bool> partial { get; set; }
        public string date { get; set; }
        public long total { get; set; }
        public long calls { get; set; }
        public Counters known { get; set; }
        public bool? available { get; set; }
        public int files { get; set; }
    }

    public class Sample
    {
        public string model { get; set; }
        public string effort { get; set; }
        public string at { get; set; }
        public string source { get; set; }
        public double? tps { get; set; }
    }

    public class Snapshot
    {
        public int days { get; set; }
        public Usage totals { get; set; }
        public List<Usage> daily { get; set; }
        public Dictionary<string, Usage> sources { get; set; }
        public Sample latest { get; set; }
        public List<string> warnings { get; set; }
        public CacheSummary cache { get; set; }
        public List<SpeedGroup> speedGroups { get; set; }
        public CliStatusSnapshot cliStatus { get; set; }
        public DesktopCacheObservation desktopCache { get; set; }
    }

    internal sealed class UsageWindow : Form
    {
        private readonly Color ink = Color.FromArgb(28, 45, 41);
        private readonly Color accent = Color.FromArgb(24, 85, 68);
        private readonly ComboBox period = new ComboBox();
        private readonly Button refresh = new Button();
        private readonly Label summary = new Label();
        private readonly Label latest = new Label();
        private readonly Label status = new Label();
        private readonly ListView ledger = new ListView();
        private readonly UsageCharts charts;
        private Icon customIcon;
        private Process reader;

        internal UsageWindow()
        {
            Text = "哈基米 · 用量";
            ReloadIcon();
            Font = new Font("Microsoft YaHei UI", 9.5f);
            ForeColor = ink;
            BackColor = Color.FromArgb(248, 250, 247);
            ClientSize = new Size(860, 585);
            MinimumSize = new Size(710, 480);
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.Dpi;
            KeyPreview = true;

            TableLayoutPanel page = new TableLayoutPanel();
            page.Dock = DockStyle.Fill;
            page.Padding = new Padding(22, 14, 22, 14);
            page.ColumnCount = 1;
            page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            foreach (int height in new int[] { 50, 42, 34, 30 })
                page.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
            page.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            page.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            page.RowCount = page.RowStyles.Count;
            Controls.Add(page);

            Label title = new Label();
            title.Text = "哈基米  /  用量";
            title.Font = new Font(Font.FontFamily, 20, FontStyle.Bold);
            title.TextAlign = ContentAlignment.MiddleLeft;
            title.Dock = DockStyle.Fill;
            page.Controls.Add(title, 0, 0);

            FlowLayoutPanel bar = new FlowLayoutPanel();
            bar.Dock = DockStyle.Fill;
            bar.WrapContents = false;
            period.DropDownStyle = ComboBoxStyle.DropDownList;
            period.Width = 160;
            period.Items.AddRange(new object[] { "今天", "最近 7 天", "最近 30 天", "最近 90 天", "最近 365 天", "累计（图表近365天）" });
            period.SelectedIndex = 1;
            bar.Controls.Add(period);
            ButtonStyle(refresh, "刷新", false);
            refresh.Click += delegate { RefreshUsage(); };
            bar.Controls.Add(refresh);
            Button chat = new Button();
            ButtonStyle(chat, "打开聊天", true);
            chat.Click += delegate { TryOpenChat(); };
            bar.Controls.Add(chat);
            Button plugin = new Button();
            ButtonStyle(plugin, "侧栏插件位置", false);
            plugin.Click += delegate {
                try {
                    Process.Start(new ProcessStartInfo(Program.PluginDir) { UseShellExecute = true });
                    status.Text = "在 App 的插件管理中选择从本地目录安装，再从侧面板的 + 菜单打开「哈基米用量」。";
                } catch (Exception error) { status.Text = error.Message; }
            };
            bar.Controls.Add(plugin);
            Button maintenance = new Button();
            ButtonStyle(maintenance, "版本与诊断", false);
            maintenance.Click += delegate { Program.OpenTool("--maintenance"); };
            bar.Controls.Add(maintenance);
            page.Controls.Add(bar, 0, 1);

            summary.Font = new Font(Font.FontFamily, 13, FontStyle.Bold);
            summary.Dock = latest.Dock = DockStyle.Fill;
            summary.TextAlign = latest.TextAlign = ContentAlignment.MiddleLeft;
            page.Controls.Add(summary, 0, 2);
            latest.AutoEllipsis = true;
            page.Controls.Add(latest, 0, 3);

            ledger.View = View.Details;
            ledger.Dock = DockStyle.Fill;
            ledger.FullRowSelect = true;
            ledger.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            foreach (string name in new string[] { "日期", "已记录调用", "未缓存输入", "输出 Token", "缓存读取" })
                ledger.Columns.Add(name, name == "日期" ? 135 : 120,
                    name == "日期" ? HorizontalAlignment.Left : HorizontalAlignment.Right);
            charts = new UsageCharts(ledger);
            charts.HistoryChanged += delegate { RefreshUsage(); };
            page.Controls.Add(charts, 0, 4);
            status.AutoSize = true;
            status.Dock = DockStyle.Fill;
            status.Padding = new Padding(0, 8, 0, 0);
            status.ForeColor = Color.FromArgb(68, 85, 78);
            page.Controls.Add(status, 0, 5);
            period.SelectedIndexChanged += delegate { RefreshUsage(); };
            Shown += delegate { RefreshUsage(); };
            FormClosing += delegate { StopReader(); };
            FormClosed += delegate { if (customIcon != null) customIcon.Dispose(); };
        }

        internal void ReloadIcon()
        {
            var previous = customIcon;
            customIcon = Appearance.LoadIcon();
            Icon = customIcon;
            if (previous != null) previous.Dispose();
        }

        private void ButtonStyle(Button button, string text, bool primary)
        {
            button.Text = text;
            button.AutoSize = true;
            button.Height = 29;
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderColor = primary ? accent : Color.FromArgb(195, 204, 198);
            button.BackColor = primary ? accent : Color.White;
            button.ForeColor = primary ? Color.White : ink;
        }

        private void TryOpenChat()
        {
            Program.OpenTool("");
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys key)
        {
            if (key == (Keys.Control | Keys.R)) { RefreshUsage(); return true; }
            return base.ProcessCmdKey(ref msg, key);
        }

        private void StopReader()
        {
            if (reader == null) return;
            try { if (!reader.HasExited) reader.Kill(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }

        private async void RefreshUsage()
        {
            if (!refresh.Enabled) return;
            int days = (new int[] { 1, 7, 30, 90, 365, 0 })[period.SelectedIndex];
            refresh.Enabled = period.Enabled = false;
            ledger.Items.Clear();
            charts.ClearSnapshot();
            summary.Text = "正在读取本地会话…";
            latest.Text = status.Text = "";
            try {
                string entry = Path.Combine(Program.PluginDir, "snapshot.cjs");
                if (!File.Exists(entry)) throw new FileNotFoundException("用量组件缺失。请重新运行安装器。");
                ProcessStartInfo start = new ProcessStartInfo(Program.FindNode(),
                    "\"" + entry + "\" " + days.ToString(CultureInfo.InvariantCulture));
                start.WorkingDirectory = Program.PluginDir;
                start.UseShellExecute = false;
                start.CreateNoWindow = true;
                start.RedirectStandardOutput = start.RedirectStandardError = true;
                start.StandardOutputEncoding = start.StandardErrorEncoding = Encoding.UTF8;
                using (Process child = Process.Start(start)) {
                    reader = child;
                    Task<string> stdout = child.StandardOutput.ReadToEndAsync();
                    Task<string> stderr = child.StandardError.ReadToEndAsync();
                    await Task.WhenAll(stdout, stderr);
                    await Task.Run((Action)child.WaitForExit);
                    if (IsDisposed || Disposing) return;
                    if (child.ExitCode != 0) throw new InvalidOperationException("读取失败。 " + stderr.Result.Trim());
                    Snapshot result = new JavaScriptSerializer().Deserialize<Snapshot>(stdout.Result);
                    if (result == null || result.totals == null || result.daily == null || result.sources == null)
                        throw new InvalidDataException("用量组件返回的数据不完整。");
                    ShowSnapshot(result);
                }
            } catch (Exception error) {
                if (!IsDisposed && !Disposing) {
                    summary.Text = "用量暂不可用";
                    status.Text = error.Message;
                }
            } finally {
                reader = null;
                if (!IsDisposed && !Disposing) refresh.Enabled = period.Enabled = true;
            }
        }

        private static string Metric(Usage row, string field, long value, long known)
        {
            if (known == 0 && value == 0) return "—";
            bool partial;
            bool limited = (row.partial != null && row.partial.TryGetValue(field, out partial)) ? partial : known < row.calls;
            return (limited ? "≥ " : "") + value.ToString("N0");
        }

        private static string DisplayCalls(Usage row)
        {
            return row.unknownCalls ? (row.calls == 0 ? "未知" : "≥ " + row.calls.ToString("N0")) : row.calls.ToString("N0");
        }

        private static string SourceStatus(Usage source)
        {
            if (source.available == false) return "未找到目录";
            if (source.available != true) return "目录不可读";
            return source.files.ToString("N0") + " 个可读归档";
        }

        private void ShowSnapshot(Snapshot data)
        {
            summary.Text = data.totals.calls == 0 && data.totals.total == 0 ? "所选时段没有可统计的调用" :
                "已记录 " + data.totals.total.ToString("N0") + " Token     ·     " + DisplayCalls(data.totals) + " 次调用";
            if (data.latest != null) {
                DateTimeOffset at;
                string time = DateTimeOffset.TryParse(data.latest.at, out at) ? at.ToLocalTime().ToString("MM-dd HH:mm") : "";
                string speed = data.latest.tps.HasValue ? "    " + data.latest.tps.Value.ToString("0.#") + " tok/s" : "";
                latest.Text = "最近记录    " + time + "    " + (data.latest.source == "cli" ? "CLI" : "桌面") +
                    "    " + (data.latest.model ?? "模型未记录") + speed;
            }
            ledger.BeginUpdate();
            try {
                for (int i = data.daily.Count - 1; i >= 0; i--) {
                    Usage day = data.daily[i];
                    ledger.Items.Add(new ListViewItem(new string[] { day.date, DisplayCalls(day),
                        Metric(day, "input", day.input, day.known.input), Metric(day, "output", day.output, day.known.output),
                        Metric(day, "cache", day.cache, day.known.cache) }));
                }
            } finally { ledger.EndUpdate(); }
            charts.ShowSnapshot(data);
            status.Text = "桌面 · " + SourceStatus(data.sources["desktop"]) + "     CLI · " + SourceStatus(data.sources["cli"]);
            if (data.warnings != null && data.warnings.Count > 0) status.Text += Environment.NewLine + String.Join("  ", data.warnings);
        }
    }
}
