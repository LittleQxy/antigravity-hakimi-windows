using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace HakimiDesktop
{
    internal sealed class ClientRelease
    {
        internal static readonly Version Installed = typeof(Program).Assembly.GetName().Version;
        private static readonly Regex RepositoryName = new Regex(@"\A[A-Za-z0-9][A-Za-z0-9-]{0,38}/[A-Za-z0-9_.-]{1,100}\z");
        private static readonly Regex StableTag = new Regex(@"\Av?(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\z");
        private string repository;
        internal Uri Page { get; private set; }
        internal Version Latest { get; private set; }
        internal string Status { get; private set; }
        internal bool HasUpdate { get { return Latest != null && Latest.CompareTo(Installed) > 0; } }

        internal static ClientRelease FromInstallation()
        {
            var release = new ClientRelease();
            try {
                var file = new FileInfo(Path.Combine(Program.InstallDir, "release-repository.txt"));
                if (!file.Exists) {
                    release.Status = "此安装包没有配置 GitHub 发布仓库。";
                    return release;
                }
                string name = file.Length > 256 ? "" : File.ReadAllText(file.FullName).Trim();
                if (!RepositoryName.IsMatch(name) || name.EndsWith("/.", StringComparison.Ordinal) || name.EndsWith("/..", StringComparison.Ordinal)) {
                    release.Status = "此安装包的发布仓库配置无效。";
                    return release;
                }
                release.repository = name;
                release.Page = new Uri("https://github.com/" + name + "/releases");
                release.Status = "正在检查客户端更新…";
            } catch (IOException) { release.Status = "发布仓库配置不可读。"; }
            catch (UnauthorizedAccessException) { release.Status = "没有读取发布仓库配置的权限。"; }
            return release;
        }

        private static byte[] ReadManifest(HttpWebResponse response)
        {
            const int limit = 1024 * 1024;
            if (response.ContentLength > limit) throw new InvalidDataException();
            byte[] buffer = new byte[8192];
            using (Stream input = response.GetResponseStream())
            using (var output = new MemoryStream()) {
                int count;
                while ((count = input.Read(buffer, 0, buffer.Length)) > 0) {
                    if (output.Length + count > limit) throw new InvalidDataException();
                    output.Write(buffer, 0, count);
                }
                return output.ToArray();
            }
        }

        internal Task<ClientRelease> CheckAsync()
        {
            if (repository == null) return Task.FromResult(this);
            return Task.Run(() => {
                try {
                    // Older Framework launch configurations can otherwise negotiate TLS 1.0 only.
                    if (ServicePointManager.SecurityProtocol != (SecurityProtocolType)0)
                        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                    var request = (HttpWebRequest)WebRequest.Create("https://api.github.com/repos/" + repository + "/releases/latest");
                    request.Method = "GET";
                    request.Accept = "application/vnd.github+json";
                    request.UserAgent = "Hakimi-Desktop/" + Installed.ToString(3);
                    request.AllowAutoRedirect = false;
                    request.UseDefaultCredentials = false;
                    request.Timeout = request.ReadWriteTimeout = 8000;
                    request.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
                    using (var response = (HttpWebResponse)request.GetResponse()) {
                        if (response.StatusCode != HttpStatusCode.OK) throw new InvalidDataException();
                        var metadata = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(
                            Encoding.UTF8.GetString(ReadManifest(response)));
                        object tag, draft, prerelease;
                        if (metadata == null || !metadata.TryGetValue("tag_name", out tag) || !(tag is string) ||
                            !metadata.TryGetValue("draft", out draft) || !Object.Equals(draft, false) ||
                            !metadata.TryGetValue("prerelease", out prerelease) || !Object.Equals(prerelease, false))
                            throw new InvalidDataException();
                        string label = (string)tag;
                        Match match = StableTag.Match(label);
                        Version parsed;
                        if (!match.Success || !Version.TryParse(label.TrimStart('v') + ".0", out parsed)) {
                            Status = "发布标签不是可比较的稳定版本，请查看发布页。";
                            return this;
                        }
                        Latest = parsed;
                        Page = new Uri("https://github.com/" + repository + "/releases/tag/" + Uri.EscapeDataString(label));
                        int compared = parsed.CompareTo(Installed);
                        Status = compared > 0 ? "有新版本 " + label : (compared == 0 ? "已是最新稳定版" : "本机版本高于最新稳定版 " + label);
                    }
                } catch (WebException error) {
                    using (var response = error.Response as HttpWebResponse) {
                        int code = response == null ? 0 : (int)response.StatusCode;
                        if (code == 404 || code == 401)
                            Status = "没有公开可读的稳定版，或仓库需要登录。请打开发布页核对。";
                        else if (code == 403 || code == 429)
                            Status = "GitHub 限制了匿名查询。可在浏览器中打开发布页。";
                        else Status = "暂时无法连接 GitHub 发布接口。可打开发布页核对。";
                    }
                } catch (Exception) { Status = "无法解析稳定版信息。请打开发布页核对。"; }
                return this;
            });
        }
    }

    public class ReleaseState
    {
        public bool ok { get; set; }
        public string state { get; set; }
        public string message { get; set; }
        public string sourceDir { get; set; }
        public string installedVersion { get; set; }
        public string sourceVersion { get; set; }
        public Dictionary<string, object> doctor { get; set; }
    }

    internal sealed class MaintenanceWindow : Form
    {
        private readonly Label versions = new Label();
        private readonly TextBox details = new TextBox();
        private readonly Button check = new Button();
        private readonly Button update = new Button();
        private readonly Label clientVersion = new Label();
        private readonly Button clientCheck = new Button();
        private readonly Button releasePage = new Button();
        private Uri clientPage;
        private bool checking, refreshing, waiting;

        internal static async Task<ReleaseState> ReadState(string operation)
        {
            if (operation != "Refresh" && operation != "Status" && operation != "Doctor")
                throw new ArgumentException("未知维护操作。");
            string shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            string script = Path.Combine(Program.InstallDir, "Maintenance.ps1");
            if (!File.Exists(script)) throw new FileNotFoundException("找不到维护脚本。请重新运行本版本安装器。");
            var start = new ProcessStartInfo(shell, "-NoProfile -NonInteractive -File \"" + script + "\" -Action " + operation);
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            start.WorkingDirectory = Path.GetTempPath();
            start.RedirectStandardOutput = start.RedirectStandardError = true;
            start.StandardOutputEncoding = start.StandardErrorEncoding = Encoding.UTF8;
            using (Process child = Process.Start(start)) {
                var output = child.StandardOutput.ReadToEndAsync();
                var errors = child.StandardError.ReadToEndAsync();
                Task done = Task.WhenAll(output, errors);
                if (operation != "Refresh" && await Task.WhenAny(done, Task.Delay(45000)) != done) {
                    try { child.Kill(); } catch (InvalidOperationException) { }
                    throw new TimeoutException("版本或签名检查超时，可稍后重试。");
                }
                await done;
                await Task.Run((Action)child.WaitForExit);
                string raw = output.Result.Trim();
                if (raw.Length == 0) throw new InvalidOperationException("维护脚本未返回结果。" + errors.Result.Trim());
                ReleaseState result = new JavaScriptSerializer().Deserialize<ReleaseState>(raw);
                if (result == null || String.IsNullOrEmpty(result.state)) throw new InvalidDataException("维护脚本返回了未知结果。");
                return result;
            }
        }

        internal MaintenanceWindow()
        {
            Text = "哈基米 · 版本与诊断";
            Icon = Appearance.LoadIcon();
            Font = new Font("Microsoft YaHei UI", 10);
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(700, 480);
            MinimumSize = new Size(565, 435);
            AutoScaleMode = AutoScaleMode.Dpi;
            var page = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(18), RowCount = 5, ColumnCount = 1 };
            page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            page.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            page.RowStyles.Add(new RowStyle(SizeType.Absolute, 43));
            page.RowStyles.Add(new RowStyle(SizeType.Absolute, 45));
            page.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            page.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
            Controls.Add(page);
            versions.Font = new Font(Font.FontFamily, 14, FontStyle.Bold);
            versions.TextAlign = ContentAlignment.MiddleLeft;
            versions.Dock = DockStyle.Fill;
            clientVersion.AutoSize = true;
            clientVersion.Dock = DockStyle.Fill;
            clientVersion.Padding = new Padding(0, 3, 0, 4);
            page.Controls.Add(clientVersion, 0, 0);
            var clientButtons = new FlowLayoutPanel { Dock = DockStyle.Fill };
            clientCheck.Text = "检查哈基米更新"; clientCheck.AutoSize = true;
            releasePage.Text = "打开 GitHub 发布页"; releasePage.AutoSize = true; releasePage.Enabled = false;
            clientCheck.Click += delegate { InspectClient(); };
            releasePage.Click += delegate {
                if (clientPage == null) return;
                try { using (Process browser = Process.Start(new ProcessStartInfo(clientPage.AbsoluteUri) { UseShellExecute = true })) { } }
                catch (Exception error) { MessageBox.Show(this, clientPage.AbsoluteUri + Environment.NewLine + error.Message, Text); }
            };
            clientButtons.Controls.Add(clientCheck); clientButtons.Controls.Add(releasePage);
            page.Controls.Add(clientButtons, 0, 1);
            page.Controls.Add(versions, 0, 2);
            details.Multiline = details.ReadOnly = true;
            details.ScrollBars = ScrollBars.Vertical;
            details.BackColor = Color.White;
            details.Dock = DockStyle.Fill;
            page.Controls.Add(details, 0, 3);
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(0, 6, 0, 0) };
            check.Text = "重新检查"; check.AutoSize = true;
            update.Text = "同步桌面副本"; update.AutoSize = true; update.Enabled = false;
            check.Click += delegate { Inspect(); };
            update.Click += delegate {
                if (waiting) { waiting = false; update.Enabled = false; }
                else { Synchronize(); }
            };
            buttons.Controls.Add(check); buttons.Controls.Add(update); page.Controls.Add(buttons, 0, 4);
            Shown += delegate { Inspect(); InspectClient(); };
            FormClosing += delegate(object sender, FormClosingEventArgs e) {
                if (refreshing) { e.Cancel = true; return; }
                waiting = false;
            };
        }

        private async void InspectClient()
        {
            if (!clientCheck.Enabled) return;
            clientCheck.Enabled = false;
            ClientRelease release = ClientRelease.FromInstallation();
            string prefix = "哈基米 " + ClientRelease.Installed.ToString(3) + "    ";
            clientVersion.Text = prefix + release.Status;
            clientPage = release.Page;
            releasePage.Enabled = clientPage != null;
            await release.CheckAsync();
            if (IsDisposed || Disposing) return;
            clientPage = release.Page;
            clientVersion.Text = prefix + release.Status;
            clientCheck.Enabled = true;
        }

        private async void Inspect()
        {
            if (checking || waiting || refreshing) return;
            checking = true;
            check.Enabled = update.Enabled = false;
            versions.Text = "正在核对版本与签名…";
            try {
                ReleaseState data = await ReadState("Doctor");
                if (IsDisposed || Disposing) return;
                versions.Text = "Google 桌面副本 " + (data.installedVersion ?? "—") + "    官方安装 " + (data.sourceVersion ?? "—");
                var report = new List<string>();
                switch (data.state) {
                    case "upToDate": report.Add("副本与本机官方安装的版本一致。"); break;
                    case "localAhead": report.Add("副本版本较高，已保留当前版本。"); break;
                    case "sourceMissing": report.Add("找不到已记录的官方 App，请重新选择来源目录运行安装器。"); break;
                    case "updateAvailable": report.Add("本机官方 App 有较新版本，可以同步。"); break;
                    case "recoveryPending": report.Add("上次同步中断，点击同步可恢复。"); break;
                    default: report.Add(data.message ?? "无法完成检查。"); break;
                }
                report.Add("官方安装目录    " + (data.sourceDir ?? "—"));
                if (data.doctor != null) {
                    string[,] lines = { {"hostPath","副本程序"}, {"hostSigner","副本签名"}, {"sourceSigner","来源签名"},
                        {"profilePath","窗口资料"}, {"dashboardPresent","本地看板"}, {"bundledPluginPresent","随包侧栏插件"},
                        {"installedPluginManifestPresent","用户已安装侧栏插件"}, {"privateVendorUpdateManifestPresent","副本含厂商更新清单"} };
                    for (int i = 0; i < lines.GetLength(0); i++) {
                        object value;
                        if (data.doctor.TryGetValue(lines[i, 0], out value)) {
                            string text = value is bool ? ((bool)value ? "是" : "否") : Convert.ToString(value);
                            report.Add(lines[i, 1] + "    " + (String.IsNullOrEmpty(text) ? "—" : text));
                        }
                    }
                }
                details.Lines = report.ToArray();
                update.Enabled = data.state == "updateAvailable" || data.state == "recoveryPending";
            } catch (Exception error) {
                if (!IsDisposed && !Disposing) { versions.Text = "检查未完成"; details.Text = error.Message; }
            } finally {
                checking = false;
                if (!IsDisposed && !Disposing) check.Enabled = true;
            }
        }

        private async void Synchronize()
        {
            if (checking || refreshing || waiting) return;
            check.Enabled = false;
            try {
                string host = Path.Combine(Program.InstallDir, "host", "Antigravity.exe");
                waiting = true;
                update.Text = "取消等待";
                versions.Text = "等待哈基米聊天窗口和后台进程退出…";
                details.Text = "保存工作后，退出哈基米聊天窗口及其后台进程。维护窗口会在退出后开始同步。";
                while (waiting && await Task.Run(() => Program.PrivateHostRunning(host))) await Task.Delay(750);
                if (!waiting || IsDisposed || Disposing) return;
                waiting = false; refreshing = true;
                update.Enabled = false;
                versions.Text = "正在校验并同步副本…";
                details.Clear();
                ReleaseState result = await ReadState("Refresh");
                if (!result.ok) throw new InvalidOperationException(result.message ?? "同步失败。");
                MessageBox.Show(this, result.state == "updated" ? "已同步到 " + result.installedVersion + "。" :
                    "已完成检查，当前副本 " + result.installedVersion + "。", Text);
            } catch (Exception error) {
                if (!IsDisposed && !Disposing) MessageBox.Show(this, error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            } finally {
                waiting = refreshing = false;
                if (!IsDisposed && !Disposing) { update.Text = "同步桌面副本"; Inspect(); }
            }
        }
    }
}
