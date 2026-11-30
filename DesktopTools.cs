using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Principal;
using System.Threading;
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
        private string repository, assetDigest;
        private Uri asset;
        private long assetSize;
        internal bool CanInstall { get { return HasUpdate && asset != null; } }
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
                        string filename = "Hakimi-Windows-" + parsed.ToString(3) + ".zip";
                        string expectedUrl = "https://github.com/" + repository + "/releases/download/" + label + "/" + filename;
                        object assets;
                        if (metadata.TryGetValue("assets", out assets) && assets is IEnumerable) {
                            foreach (object entry in (IEnumerable)assets) {
                                var row = entry as Dictionary<string, object>;
                                object name, digest, url, size;
                                long n;
                                if (row == null || !row.TryGetValue("name", out name) || !Object.Equals(name, filename) ||
                                    !row.TryGetValue("digest", out digest) || !(digest is string) ||
                                    !Regex.IsMatch((string)digest, @"^sha256:[0-9a-f]{64}$") ||
                                    !row.TryGetValue("size", out size) || !Int64.TryParse(Convert.ToString(size), out n) ||
                                    n <= 0 || n > 64L * 1024 * 1024 || !row.TryGetValue("browser_download_url", out url) ||
                                    !String.Equals(url as string, expectedUrl, StringComparison.OrdinalIgnoreCase)) continue;
                                asset = new Uri(expectedUrl); assetDigest = ((string)digest).Substring(7); assetSize = n; break;
                            }
                        }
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
        internal string PrepareInstaller()
        {
            if (!CanInstall) throw new InvalidOperationException("未找到具有 GitHub SHA-256 摘要的新版包。");
            var cache = Path.Combine(NativeHost.Local, "HakimiDesktop", "ClientUpdates");
            NativeHost.Plain(cache);
            Directory.CreateDirectory(cache);
            string sid;
            using (var id = WindowsIdentity.GetCurrent()) sid = id.User.Value;
            using (var gate = new Mutex(false, @"Global\Hakimi.ClientUpdate." + sid)) {
                bool held;
                try { held = gate.WaitOne(0); } catch (AbandonedMutexException) { held = true; }
                if (!held) throw new IOException("另一个窗口正在下载更新。");
                try {
                    string pending = Path.Combine(cache, "pending");
                    if (NativeHost.Exists(pending)) NativeHost.RemoveOwned(pending);
                    NativeHost.FreshOwned(pending);
                    try {
                        var zip = Path.Combine(pending, "package.zip");
                        DownloadAsset(zip);
                        if (NativeHost.Digest(zip) != assetDigest) throw new InvalidDataException("发布包 SHA-256 与 GitHub 不符。");
                        using (var bundle = ZipFile.OpenRead(zip)) {
                            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            long total = 0;
                            foreach (var entry in bundle.Entries) {
                                if (entry.FullName.EndsWith("/", StringComparison.Ordinal)) continue;
                                string dest = NativeHost.Child(pending, entry.FullName);
                                if (entry.FullName == NativeHost.Marker || !seen.Add(dest) || entry.Length > 64L * 1024 * 1024 ||
                                    (total += entry.Length) > 128L * 1024 * 1024) throw new InvalidDataException("发布包内容无效。");
                                Directory.CreateDirectory(Path.GetDirectoryName(dest));
                                using (var source = entry.Open()) using (var output = new FileStream(dest, FileMode.CreateNew))
                                    source.CopyTo(output);
                            }
                        }
                        File.Delete(zip);
                        if (File.ReadAllText(Path.Combine(pending, "VERSION")).Trim() != Latest.ToString(3) ||
                            !String.Equals(File.ReadAllText(Path.Combine(pending, "release-repository.txt")).Trim(), repository, StringComparison.OrdinalIgnoreCase) ||
                            AssemblyName.GetAssemblyName(Path.Combine(pending, "HakimiSetup.exe")).Version != Latest)
                            throw new InvalidDataException("下载的安装器与发布仓库、版本不匹配。");
                        string target = Path.Combine(cache, "v" + Latest.ToString(3));
                        // Release caches never contain profiles. Preserve a running installer.
                        foreach (string dir in Directory.GetDirectories(cache, "v*")) {
                            if (!Regex.IsMatch(Path.GetFileName(dir), @"^v\d+\.\d+\.\d+$")) continue;
                            if (NativeHost.AnyRunning(dir)) {
                                if (dir.Equals(target, StringComparison.OrdinalIgnoreCase)) throw new IOException("该版本的安装器已经打开。");
                                continue;
                            }
                            NativeHost.RemoveOwned(dir);
                        }
                        Directory.Move(pending, target);
                        return Path.Combine(target, "HakimiSetup.exe");
                    } finally { if (Directory.Exists(pending)) NativeHost.RemoveOwned(pending); }
                } finally { gate.ReleaseMutex(); }
            }
        }

        private void DownloadAsset(string output)
        {
            Uri next = asset;
            for (int redirect = 0; redirect <= 4; redirect++) {
                var request = (HttpWebRequest)WebRequest.Create(next);
                request.AllowAutoRedirect = false; request.UseDefaultCredentials = false;
                request.Timeout = request.ReadWriteTimeout = 30000; request.UserAgent = "HakimiDesktop/" + Installed.ToString(3);
                using (var response = (HttpWebResponse)request.GetResponse()) {
                    if ((int)response.StatusCode >= 300 && (int)response.StatusCode < 400) {
                        Uri redirected;
                        if (!Uri.TryCreate(next, response.Headers["Location"], out redirected) ||
                            redirected.Scheme != Uri.UriSchemeHttps || !redirected.IsDefaultPort || redirected.UserInfo.Length != 0 ||
                            !(redirected.Host == "release-assets.githubusercontent.com" || redirected.Host == "objects.githubusercontent.com"))
                            throw new IOException("GitHub 发行包重定向不受支持。");
                        next = redirected; continue;
                    }
                    if (response.StatusCode != HttpStatusCode.OK || (response.ContentLength >= 0 && response.ContentLength != assetSize))
                        throw new IOException("下载的文件大小与发布信息不符。");
                    byte[] buffer = new byte[65536];
                    using (var input = response.GetResponseStream()) using (var target = new FileStream(output, FileMode.CreateNew)) {
                        int n;
                        while ((n = input.Read(buffer, 0, buffer.Length)) > 0) {
                            if (target.Length + n > assetSize) throw new InvalidDataException("下载文件超过预期大小。");
                            target.Write(buffer, 0, n);
                        }
                        if (target.Length != assetSize) throw new EndOfStreamException();
                    }
                    return;
                }
            }
            throw new IOException("发布包重定向次数过多。");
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
        private ClientRelease latestClient;
        private readonly Button installClient = new Button();
        private bool downloading;
        private bool checking, refreshing, waiting;

        internal static Task<ReleaseState> ReadState(string operation)
        {
            return Task.Run(() => NativeMaintenance.Read(operation));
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
            installClient.Text = "下载并安装新版"; installClient.AutoSize = true; installClient.Enabled = false;
            installClient.Click += delegate { InstallClientUpdate(); };
            clientButtons.Controls.Add(clientCheck); clientButtons.Controls.Add(installClient); clientButtons.Controls.Add(releasePage);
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
                if (refreshing || downloading) { e.Cancel = true; return; }
                waiting = false;
            };
        }

        private async void InspectClient()
        {
            if (!clientCheck.Enabled) return;
            clientCheck.Enabled = false;
            installClient.Enabled = false;
            ClientRelease release = ClientRelease.FromInstallation();
            string prefix = "哈基米 " + ClientRelease.Installed.ToString(3) + "    ";
            clientVersion.Text = prefix + release.Status;
            clientPage = release.Page;
            releasePage.Enabled = clientPage != null;
            await release.CheckAsync();
            if (IsDisposed || Disposing) return;
            clientPage = release.Page;
            clientVersion.Text = prefix + release.Status;
            latestClient = release; installClient.Enabled = !waiting && !refreshing && release.CanInstall;
            clientCheck.Enabled = true;
        }

        private async void InstallClientUpdate()
        {
            ClientRelease release = latestClient;
            if (downloading || waiting || refreshing || release == null || !release.CanInstall) return;
            if (MessageBox.Show(this, "下载、校验并启动哈基米 " + release.Latest.ToString(3) +
                " 安装器？请保存工作并退出旧的哈基米窗口。", Text, MessageBoxButtons.OKCancel) != DialogResult.OK) return;
            downloading = true; clientCheck.Enabled = installClient.Enabled = update.Enabled = false;
            clientVersion.Text = "正在从 GitHub 下载并校验安装包…";
            try {
                string setup = await Task.Run((Func<string>)release.PrepareInstaller);
                using (Process started = Process.Start(new ProcessStartInfo(setup, "--wait-for-exit") {
                    UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(setup) })) { }
                downloading = false; Close();
            } catch (Exception error) {
                downloading = false; clientCheck.Enabled = true; installClient.Enabled = release.CanInstall;
                clientVersion.Text = error.Message; Inspect();
            }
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
                    string[,] lines = { {"hostPath","副本程序"}, {"hostSigner","副本 EXE 签名"}, {"sourceSigner","来源 EXE 签名"},
                        {"hostCarrierSigner","副本官方安装包签名"}, {"sourceCarrierSigner","来源官方安装包签名"},
                        {"hostCarrierPath","副本认证底包"}, {"sourceCarrierPath","来源认证底包"},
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
                waiting = true;
                update.Text = "取消等待";
                versions.Text = "等待哈基米聊天窗口和后台进程退出…";
                details.Text = "保存工作后，退出哈基米聊天窗口及其后台进程。维护窗口会在退出后开始同步。";
                while (waiting && await Task.Run((Func<bool>)NativeMaintenance.PrivateHostRunning)) await Task.Delay(750);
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
