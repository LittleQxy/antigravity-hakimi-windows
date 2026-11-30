using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace HakimiDesktop
{
    public class CacheSummary
    {
        public double? hitRate { get; set; }
        public long coveredCalls { get; set; }
        public long uncachedTokens { get; set; }
        public long cachedTokens { get; set; }
        public long totalInputTokens { get; set; }
    }

    public class SpeedGroup
    {
        public string model { get; set; }
        public string modelId { get; set; }
        public string effort { get; set; }
        public double medianTps { get; set; }
        public double? medianTtft { get; set; }
        public double? medianDuration { get; set; }
        public int ttftCount { get; set; }
        public int count { get; set; }
        public int desktop { get; set; }
        public int cli { get; set; }
    }

    public class DesktopCacheObservation
    {
        public string at { get; set; }
        public string model { get; set; }
        public string level { get; set; }
        public string label { get; set; }
        public double? hitRate { get; set; }
        public long? uncachedTokens { get; set; }
        public long? cachedTokens { get; set; }
        public long? estimatedContext { get; set; }
        public long? contextLimit { get; set; }
    }

    public class CliStatusSnapshot
    {
        public string updatedAt { get; set; }
        public string expiresAt { get; set; }
        public string model { get; set; }
        public string effort { get; set; }
        public double? usedPercent { get; set; }
        public double? remainingPercent { get; set; }
        public long? windowSize { get; set; }
        public List<CliQuotaBucket> quota { get; set; }
    }

    public class CliQuotaBucket
    {
        public string bucket { get; set; }
        public double? remainingFraction { get; set; }
        public double? remainingAmount { get; set; }
        public string resetAt { get; set; }
        public bool? disabled { get; set; }
    }

    internal sealed class UsageCharts : TabControl
    {
        private readonly Label cache = new Label();
        private readonly Label speedNote = new Label();
        private readonly Label cli = new Label();
        private readonly DailyHeatmap heat = new DailyHeatmap();
        private readonly ListView speeds = new ListView();
        private readonly ListView quota = new ListView();
        private readonly Timer expiry = new Timer();
        private readonly Timer cliPoll = new Timer { Interval = 12000 };
        private readonly Timer historyPoll = new Timer { Interval = 12000 };
        private readonly Dictionary<string, FileSystemWatcher> watchers = new Dictionary<string, FileSystemWatcher>(StringComparer.OrdinalIgnoreCase);
        private int historyDirty, watchFailed;
        private bool historyLoaded;
        internal event EventHandler HistoryChanged;
        private Form owner;
        private Process reader;
        private int cliEpoch;
        private bool polling;

        internal UsageCharts(ListView ledger)
        {
            Dock = DockStyle.Fill;
            TabPages.Add(new TabPage("每日明细") { Controls = { ledger } });
            AddPage("热力图与缓存", cache, heat);
            AddPage("模型速度", speedNote, speeds);
            AddPage("CLI 状态与额度", cli, quota);
            SetupTable(speeds, new string[] { "模型", "档位", "中位数 tok/s", "首 Token 秒（样本）", "耗时中位秒数", "桌面样本", "CLI 样本" },
                new int[] { 170, 82, 95, 148, 110, 82, 82 });
            SetupTable(quota, new string[] { "CLI 额度池", "剩余", "重置时间", "状态" },
                new int[] { 210, 150, 175, 100 });
            expiry.Tick += delegate { ShowCli(null); };
            cliPoll.Tick += delegate { ReadCliStatus(); };
            historyPoll.Tick += delegate { CheckHistoryChanges(); };
            SelectedIndexChanged += delegate { SyncCliPolling(); };
            VisibleChanged += delegate { SyncCliPolling(); };
            ClearSnapshot();
        }

        private void AddPage(string name, Label note, Control content)
        {
            var page = new TabPage(name);
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Padding = new Padding(6) };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            note.AutoSize = true;
            note.Dock = DockStyle.Fill;
            note.UseMnemonic = false;
            note.Margin = new Padding(2, 5, 2, 8);
            content.Dock = DockStyle.Fill;
            layout.Controls.Add(note, 0, 0);
            layout.Controls.Add(content, 0, 1);
            page.Controls.Add(layout);
            TabPages.Add(page);
        }

        private static void SetupTable(ListView table, string[] columns, int[] widths)
        {
            table.View = View.Details;
            table.FullRowSelect = true;
            table.HideSelection = false;
            table.ShowItemToolTips = true;
            table.HeaderStyle = ColumnHeaderStyle.Nonclickable;
            for (int i = 0; i < columns.Length; i++) table.Columns.Add(columns[i], widths[i]);
        }

        internal void ClearSnapshot()
        {
            // A tiny filesystem callback only marks dirty. The actual reader, and only
            // the reader, acknowledges changes when it starts the next snapshot.
            System.Threading.Interlocked.Exchange(ref historyDirty, 0);
            heat.SetDays(null);
            speeds.Items.Clear();
            cache.Text = speedNote.Text = "等待本地用量记录。";
            ShowCli(null);
        }

        internal void ShowSnapshot(Snapshot data)
        {
            historyLoaded = true;
            heat.SetDays(data.daily);
            CacheSummary stats = data.cache;
            if (stats == null || !stats.hitRate.HasValue) {
                cache.Text = "缓存命中率未知。该时段缺少同时记录未缓存输入与缓存读取的有效样本。";
            } else {
                cache.Text = String.Format("缓存命中率 {0:0.#}%   ·   命中 {1:N0} / {2:N0} 输入 Token   ·   覆盖 {3:N0} / {4} 次调用",
                    stats.hitRate.Value, stats.cachedTokens, stats.totalInputTokens, stats.coveredCalls, DailyHeatmap.FormatCalls(data.totals));
            }
            DesktopCacheObservation last = data.desktopCache;
            if (last == null) cache.Text += "\n最近桌面调用　所选时段没有已记录的桌面调用。";
            else {
                string level = last.level == "warn" || last.level == "low" ? "低命中提醒" : "缓存记录";
                cache.Text += String.Format("\n最近桌面调用 · {0}　{1}　{2}　命中 {3}\n{4}　未缓存输入 {5}，缓存读取 {6}。",
                    level, FormatTime(last.at), last.model ?? "模型未知", Percent(last.hitRate), last.label,
                    last.uncachedTokens.HasValue ? last.uncachedTokens.Value.ToString("N0") : "未知",
                    last.cachedTokens.HasValue ? last.cachedTokens.Value.ToString("N0") : "未知");
                if (last.estimatedContext.HasValue) cache.Text += "　当次启动时估算上下文 " + last.estimatedContext.Value.ToString("N0") +
                    (last.contextLimit.HasValue ? " / " + last.contextLimit.Value.ToString("N0") : "") + " Token";
            }
            speeds.BeginUpdate();
            try {
                speeds.Items.Clear();
                if (data.speedGroups != null) foreach (var group in data.speedGroups) {
                    var item = new ListViewItem(new string[] {
                        group.model, group.effort ?? "未记录", group.medianTps.ToString("0.#"),
                        group.medianTtft.HasValue ? group.medianTtft.Value.ToString("0.##") + " (" + group.ttftCount + ")" : "—",
                        group.medianDuration.HasValue ? group.medianDuration.Value.ToString("0.##") : "—",
                        group.desktop.ToString("N0"), group.cli.ToString("N0")
                    });
                    item.ToolTipText = group.modelId;
                    speeds.Items.Add(item);
                }
            } finally { speeds.EndUpdate(); }
            speedNote.Text = speeds.Items.Count == 0 ? "该时段没有同时记录模型、输出与完整耗时的速度样本。" :
                "每个模型与档位取最近至多 200 个完整样本，按输出 Token/秒的中位数排列。";
            if (!polling) ShowCli(data.cliStatus);
            else ReadCliStatus();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            owner = FindForm();
            if (owner == null) return;
            owner.Activated += OwnerChanged;
            owner.Deactivate += OwnerDeactivated;
            owner.Resize += OwnerChanged;
            SyncCliPolling();
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            if (owner != null) {
                owner.Activated -= OwnerChanged;
                owner.Deactivate -= OwnerDeactivated;
                owner.Resize -= OwnerChanged;
                owner = null;
            }
            StopCliPolling();
            historyPoll.Stop();
            CloseWatchers();
            base.OnHandleDestroyed(e);
        }

        private void OwnerChanged(object sender, EventArgs e) { SyncCliPolling(); }
        private void OwnerDeactivated(object sender, EventArgs e) { StopCliPolling(); }

        private bool CanPollCli()
        {
            return IsHandleCreated && !Disposing && !IsDisposed && Visible && SelectedIndex == 3 && owner != null
                && owner.Visible && owner.WindowState != FormWindowState.Minimized && owner == Form.ActiveForm;
        }

        private void SyncCliPolling()
        {
            SyncHistoryPolling();
            if (!CanPollCli()) { StopCliPolling(); return; }
            if (polling) return;
            polling = true;
            cliPoll.Start();
            ReadCliStatus();
        }

        private void Track(string directory, string filter, bool recursive)
        {
            string key = directory + "|" + filter;
            if (watchers.ContainsKey(key) || !Directory.Exists(directory)) return;
            FileSystemWatcher watcher = null;
            try {
                watcher = new FileSystemWatcher(directory, filter) { IncludeSubdirectories = recursive,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size };
                FileSystemEventHandler mark = delegate { System.Threading.Interlocked.Exchange(ref historyDirty, 1); };
                watcher.Created += mark; watcher.Changed += mark; watcher.Deleted += mark;
                watcher.Renamed += delegate { System.Threading.Interlocked.Exchange(ref historyDirty, 1); };
                watcher.Error += delegate { System.Threading.Interlocked.Exchange(ref watchFailed, 1); };
                watcher.EnableRaisingEvents = true;
                watchers.Add(key, watcher);
                if (historyLoaded) System.Threading.Interlocked.Exchange(ref historyDirty, 1);
            } catch (Exception error) {
                if (watcher != null) watcher.Dispose();
                if (!(error is IOException || error is UnauthorizedAccessException || error is ArgumentException ||
                      error is System.ComponentModel.Win32Exception)) throw;
            }
        }

        private void CloseWatchers()
        {
            foreach (var watcher in watchers.Values) watcher.Dispose();
            watchers.Clear();
        }

        private void CheckHistoryChanges()
        {
            if (owner == null || !Visible || !owner.Visible || owner.WindowState == FormWindowState.Minimized || SelectedIndex == 3) return;
            if (System.Threading.Interlocked.Exchange(ref watchFailed, 0) != 0) {
                CloseWatchers(); System.Threading.Interlocked.Exchange(ref historyDirty, 1);
            }
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string desktop = Environment.GetEnvironmentVariable("AG_DIR");
            string cliRoot = Environment.GetEnvironmentVariable("AG_CLI_DIR");
            if (String.IsNullOrWhiteSpace(desktop)) desktop = Path.Combine(home, ".gemini", "antigravity");
            if (String.IsNullOrWhiteSpace(cliRoot)) cliRoot = Path.Combine(home, ".gemini", "antigravity-cli");
            Track(Path.Combine(desktop, "brain"), "transcript.jsonl", true);
            Track(Path.Combine(cliRoot, "brain"), "transcript.jsonl", true);
            Track(desktop, "token_usage_archive_v*.json", false);
            var handler = HistoryChanged;
            if (historyLoaded && System.Threading.Volatile.Read(ref historyDirty) != 0 && handler != null)
                handler(this, EventArgs.Empty);
        }

        private void SyncHistoryPolling()
        {
            bool visible = owner != null && IsHandleCreated && !Disposing && !IsDisposed && Visible &&
                owner.Visible && owner.WindowState != FormWindowState.Minimized && SelectedIndex != 3;
            if (!visible) historyPoll.Stop();
            else if (!historyPoll.Enabled) {
                historyPoll.Start();
                CheckHistoryChanges();
            }
        }

        private static void StopProcess(Process child)
        {
            if (child == null) return;
            try { if (!child.HasExited) child.Kill(); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }

        private void StopCliPolling()
        {
            if (!polling) return;
            polling = false;
            cliEpoch++;
            cliPoll.Stop();
            StopProcess(reader);
        }

        private async void ReadCliStatus()
        {
            if (!CanPollCli()) { StopCliPolling(); return; }
            if (reader != null) return;
            int epoch = cliEpoch;
            Process child = null;
            try {
                string entry = Path.Combine(Program.PluginDir, "snapshot.cjs");
                var start = new ProcessStartInfo(Program.FindNode(), "\"" + entry + "\" --cli-status") {
                    WorkingDirectory = Program.PluginDir, UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
                };
                child = Process.Start(start);
                if (child == null) throw new InvalidOperationException("CLI 状态读取未启动。");
                reader = child;
                var stdout = child.StandardOutput.ReadToEndAsync();
                var stderr = child.StandardError.ReadToEndAsync();
                var complete = Task.WhenAll(stdout, stderr, Task.Run((Action)child.WaitForExit));
                if (await Task.WhenAny(complete, Task.Delay(5000)) != complete) {
                    StopProcess(child);
                    throw new TimeoutException("CLI 状态读取超时。");
                }
                await complete;
                if (epoch != cliEpoch || !CanPollCli()) return;
                if (child.ExitCode != 0) throw new InvalidOperationException("CLI 状态读取失败。");
                string json = stdout.Result.Trim();
                ShowCli(json == "null" ? null : new JavaScriptSerializer().Deserialize<CliStatusSnapshot>(json));
            } catch (Exception error) {
                if (epoch == cliEpoch && CanPollCli()) {
                    ShowCli(null);
                    cli.Text = error.Message;
                }
            } finally {
                if (reader == child) reader = null;
                if (child != null) child.Dispose();
            }
        }

        private static string FormatTime(string value)
        {
            DateTimeOffset stamp;
            return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out stamp)
                ? stamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") : "未知";
        }

        private static string Percent(double? value)
        {
            return value.HasValue ? value.Value.ToString("0.##") + "%" : "未知";
        }

        private void ShowCli(CliStatusSnapshot info)
        {
            expiry.Stop();
            quota.Items.Clear();
            DateTimeOffset deadline;
            if (info == null || !DateTimeOffset.TryParse(info.expiresAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out deadline)
                || deadline <= DateTimeOffset.Now) {
                cli.Text = "暂无近 5 分钟的 CLI 状态。可按安装说明启用 CLI 状态栏采样。";
                return;
            }
            string model = (info.model ?? "模型未知") + (info.effort == null ? "" : " / " + info.effort);
            cli.Text = String.Format("最近 CLI 上报    {0}    已用 {1}    剩余 {2}    窗口 {3} Token\n采样于 {4}    有效至 {5}",
                model, Percent(info.usedPercent), Percent(info.remainingPercent),
                info.windowSize.HasValue ? info.windowSize.Value.ToString("N0") : "未知",
                FormatTime(info.updatedAt), FormatTime(info.expiresAt));
            if (info.quota == null || info.quota.Count == 0) cli.Text += "\nCLI 未上报额度池。";
            else foreach (var row in info.quota) {
                string balance = row.remainingFraction.HasValue ? Percent(row.remainingFraction.Value * 100)
                    : row.remainingAmount.HasValue ? row.remainingAmount.Value.ToString("N2") : "未知";
                quota.Items.Add(new ListViewItem(new string[] { row.bucket, balance, FormatTime(row.resetAt),
                    row.disabled == true ? "已停用" : row.disabled == false ? "已启用" : "未上报" }));
            }
            expiry.Interval = Math.Max(1, (int)Math.Min(300000, Math.Ceiling((deadline - DateTimeOffset.Now).TotalMilliseconds)));
            expiry.Start();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) {
                StopCliPolling();
                historyPoll.Stop();
                CloseWatchers();
                historyPoll.Dispose();
                cliPoll.Dispose();
                expiry.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class DailyHeatmap : ScrollableControl
    {
        private readonly ToolTip tip = new ToolTip();
        private readonly Color[] shades = { Color.FromArgb(226, 233, 228), Color.FromArgb(174, 219, 190),
            Color.FromArgb(116, 192, 148), Color.FromArgb(59, 149, 100), Color.FromArgb(21, 102, 66) };
        private List<Usage> days;
        private int offset, selected, hovered = -1;
        private long peak;
        private int Pitch { get { return Math.Max(14, Font.Height + 2); } }

        internal DailyHeatmap()
        {
            DoubleBuffered = true;
            SetStyle(ControlStyles.Selectable | ControlStyles.ResizeRedraw, true);
            AutoScroll = true;
            BackColor = SystemColors.Window;
            ForeColor = SystemColors.WindowText;
            AccessibleName = "每日 Token 热力图";
            TabStop = true;
        }

        internal void SetDays(List<Usage> values)
        {
            days = values;
            offset = 0;
            peak = 0;
            DateTime first;
            if (days != null && days.Count > 0 && DateTime.TryParseExact(days[0].date, "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out first)) offset = ((int)first.DayOfWeek + 6) % 7;
            if (days != null) foreach (Usage day in days) peak = Math.Max(peak, day.total);
            selected = days == null ? -1 : days.Count - 1;
            AccessibleDescription = selected < 0 ? "等待本地用量" : Description(selected);
            hovered = -1;
            tip.SetToolTip(this, null);
            int weeks = days == null ? 0 : (days.Count + offset + 6) / 7;
            AutoScrollMinSize = new Size((3 + weeks) * Pitch, 12 * Pitch);
            ScrollToSelection();
            Invalidate();
        }

        private void ScrollToSelection()
        {
            if (selected < 0 || ClientSize.Width <= 0) return;
            int left = (3 + (selected + offset) / 7) * Pitch;
            int viewport = -AutoScrollPosition.X;
            int target = left < viewport ? left : Math.Max(viewport, left + Pitch - ClientSize.Width);
            if (target != viewport) AutoScrollPosition = new Point(target, -AutoScrollPosition.Y);
        }

        internal static string FormatCalls(Usage day)
        {
            if (day.unknownCalls && day.calls == 0) return "未知";
            return (day.unknownCalls ? "≥ " : "") + day.calls.ToString("N0");
        }

        private string Description(int index)
        {
            Usage day = days[index];
            return day.date + (day.total > 0 ? String.Format("    {0:N0} Token    {1} 次调用", day.total, FormatCalls(day)) : "    没有已记录的调用");
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (days == null || days.Count == 0) return;
            int pitch = Pitch;
            int left = AutoScrollPosition.X, top = AutoScrollPosition.Y;
            int header = 2 * pitch, gutter = 3 * pitch;
            using (var fill = new SolidBrush(ForeColor))
            using (var edge = new Pen(ForeColor)) {
                for (int i = 0; i < days.Count; i++) {
                    int n = offset + i, x = left + gutter + n / 7 * pitch, y = top + header + n % 7 * pitch;
                    if (x + pitch < 0 || x > ClientSize.Width) continue;
                    Usage day = days[i];
                    if (day.date != null && day.date.Length == 10 && (i == 0 || day.date.EndsWith("-01", StringComparison.Ordinal))) {
                        if (i == 0 || n / 7 >= 2) {
                            fill.Color = ForeColor;
                            e.Graphics.DrawString(day.date.Substring(5, 2) + "月", Font, fill, x, top + 2);
                        }
                    }
                    int level = peak == 0 || day.total <= 0 ? 0 :
                        (int)Math.Ceiling(4 * Math.Log(1 + (double)day.total) / Math.Log(1 + (double)peak));
                    fill.Color = SystemInformation.HighContrast ? (level == 0 ? SystemColors.Control : SystemColors.Highlight) : shades[Math.Min(4, level)];
                    e.Graphics.FillRectangle(fill, x, y, pitch - 3, pitch - 3);
                    if (i == selected) e.Graphics.DrawRectangle(edge, x - 1, y - 1, pitch - 2, pitch - 2);
                }
                fill.Color = ForeColor;
                if (left == 0) {
                    e.Graphics.DrawString("一", Font, fill, 2, top + header);
                    e.Graphics.DrawString("四", Font, fill, 2, top + header + 3 * pitch);
                    e.Graphics.DrawString("日", Font, fill, 2, top + header + 6 * pitch);
                }
                if (selected >= 0) e.Graphics.DrawString(Description(selected), Font, fill, 2, top + 10 * pitch);
            }
        }

        private int Hit(Point p)
        {
            int x = p.X - AutoScrollPosition.X - 3 * Pitch, y = p.Y - AutoScrollPosition.Y - 2 * Pitch;
            if (days == null || x < 0 || y < 0 || y >= 7 * Pitch) return -1;
            int index = x / Pitch * 7 + y / Pitch - offset;
            return index >= 0 && index < days.Count ? index : -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int index = Hit(e.Location);
            if (index == hovered) return;
            hovered = index;
            tip.SetToolTip(this, index >= 0 ? Description(index) : null);
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            int index = Hit(e.Location);
            if (index < 0) return;
            Focus();
            SelectDay(index);
        }

        private void SelectDay(int index)
        {
            selected = index;
            AccessibleDescription = Description(index);
            ScrollToSelection();
            Invalidate();
        }

        protected override bool IsInputKey(Keys keyData)
        {
            Keys key = keyData & Keys.KeyCode;
            return key == Keys.Left || key == Keys.Right || key == Keys.Up || key == Keys.Down || base.IsInputKey(keyData);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (days == null || days.Count == 0) return;
            int delta;
            switch (e.KeyCode) {
                case Keys.Left: delta = -7; break;
                case Keys.Right: delta = 7; break;
                case Keys.Up: delta = -1; break;
                case Keys.Down: delta = 1; break;
                default: return;
            }
            SelectDay(Math.Max(0, Math.Min(days.Count - 1, selected + delta)));
            e.Handled = true;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) tip.Dispose();
            base.Dispose(disposing);
        }
    }
}
