using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace HakimiDesktop
{
    internal static class OfficialSource
    {
        private const string Feed = "https://antigravity-hub-auto-updater-974169037036.us-central1.run.app/manifest/";
        private const long MaxInstaller = 1500L * 1024 * 1024;
        private static readonly string Root = Path.Combine(NativeHost.Local, "HakimiDesktop", "OfficialCache");
        private static readonly string Current = Path.Combine(Root, "current");
        internal static readonly string CachedHost = Path.Combine(Current, "host");

        public class Manifest
        {
            public string version { get; set; }
            public string url { get; set; }
            public string sha512 { get; set; }
            public long size { get; set; }
        }

        private static string Architecture()
        {
            string arch = Environment.GetEnvironmentVariable("PROCESSOR_ARCHITEW6432") ??
                Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE");
            if (String.Equals(arch, "ARM64", StringComparison.OrdinalIgnoreCase)) return "arm64";
            if (String.Equals(arch, "AMD64", StringComparison.OrdinalIgnoreCase)) return "x64";
            throw new PlatformNotSupportedException("官方桌面底包需要 x64 或 ARM64 Windows。");
        }

        private static HttpWebRequest Request(string url, int timeout)
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.AllowAutoRedirect = false;
            req.UseDefaultCredentials = false;
            req.UserAgent = "HakimiDesktop/" + typeof(Program).Assembly.GetName().Version.ToString(3);
            req.Timeout = req.ReadWriteTimeout = timeout;
            return req;
        }

        private static void Validate(Manifest item)
        {
            if (item == null || item.version == null || !Regex.IsMatch(item.version, @"^\d+\.\d+\.\d+$") ||
                item.size < 1024 * 1024 || item.size > MaxInstaller || item.sha512 == null ||
                !Regex.IsMatch(item.sha512, @"^[A-Za-z0-9+/]{86}==$")) throw new InvalidDataException("官方底包清单不完整。");
            string arch = Architecture();
            string folder = arch == "arm64" ? "windows-arm" : "windows-x64";
            string pattern = @"\Ahttps://storage\.googleapis\.com/antigravity-public/antigravity-hub/" +
                Regex.Escape(item.version) + @"-[0-9]+/" + folder + "/Antigravity-" + arch + @"\.exe\z";
            if (item.url == null || !Regex.IsMatch(item.url, pattern, RegexOptions.CultureInvariant))
                throw new InvalidDataException("清单地址未匹配当前架构的 Google 官方桌面包。");
        }

        private static Manifest FetchManifest()
        {
            var req = Request(Feed + "latest-" + Architecture() + "-win.yml", 10000);
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var input = resp.GetResponseStream())
            using (var bytes = new MemoryStream()) {
                if (resp.StatusCode != HttpStatusCode.OK) throw new IOException("官方清单未返回成功状态。");
                var buffer = new byte[4096];
                int n;
                while ((n = input.Read(buffer, 0, buffer.Length)) != 0) {
                    if (bytes.Length + n > 65536) throw new InvalidDataException("官方清单超出长度限制。");
                    bytes.Write(buffer, 0, n);
                }
                string yaml = Encoding.UTF8.GetString(bytes.ToArray());
                // Only the one current-architecture installer in electron-builder's files array is supported.
                var entry = Regex.Match(yaml, @"(?m)^files:[ \t]*\r?\n[ \t]+-[ \t]+url:[ \t]*(?<u>\S+)[ \t]*\r?\n[ \t]+sha512:[ \t]*(?<h>\S+)[ \t]*\r?\n[ \t]+size:[ \t]*(?<n>\d+)[ \t]*\r?$");
                var version = Regex.Match(yaml, @"(?m)^version:[ \t]*(\d+\.\d+\.\d+)[ \t]*\r?$");
                long length;
                if (!entry.Success || !version.Success || !Int64.TryParse(entry.Groups["n"].Value, out length))
                    throw new InvalidDataException("无法识别 Google Windows 更新清单。");
                var m = new Manifest { version = version.Groups[1].Value, url = entry.Groups["u"].Value,
                    sha512 = entry.Groups["h"].Value, size = length };
                Validate(m);
                return m;
            }
        }

        internal static Version LatestVersion()
        {
            return new Version(FetchManifest().version + ".0");
        }

        private static Manifest ReadCached()
        {
            NativeHost.Owned(Current);
            string file = Path.Combine(Current, "manifest.json");
            NativeHost.Plain(file);
            if (!File.Exists(file) || new FileInfo(file).Length > 65536) throw new InvalidDataException("没有可用的离线底包。");
            var m = new JavaScriptSerializer().Deserialize<Manifest>(File.ReadAllText(file));
            Validate(m);
            return m;
        }

        private static void CheckInstaller(string path, Manifest m)
        {
            NativeHost.Plain(path);
            using (var stream = File.OpenRead(path))
            using (var sha = SHA512.Create()) {
                if (stream.Length != m.size || Convert.ToBase64String(sha.ComputeHash(stream)) != m.sha512)
                    throw new InvalidDataException("Google 安装包大小或 SHA-512 校验失败。");
                NativeHost.VerifyGoogle(path);
            }
        }

        private static void Download(string path, Manifest m, CancellationToken cancel, Action<string> notify)
        {
            var req = Request(m.url, 45000);
            using (cancel.Register(req.Abort))
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var input = resp.GetResponseStream())
            using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                if (resp.StatusCode != HttpStatusCode.OK || (resp.ContentLength >= 0 && resp.ContentLength != m.size))
                    throw new InvalidDataException("官方底包响应长度与清单不符。");
                var buffer = new byte[128 * 1024];
                long nextNotice = 0;
                int n;
                while ((n = input.Read(buffer, 0, buffer.Length)) != 0) {
                    cancel.ThrowIfCancellationRequested();
                    if (output.Length + n > m.size) throw new InvalidDataException("底包超出清单大小。");
                    output.Write(buffer, 0, n);
                    if (output.Length >= nextNotice) {
                        notify("正在下载 Google Antigravity " + m.version + " · " + output.Length * 100 / m.size + "%");
                        nextNotice = output.Length + 4 * 1024 * 1024;
                    }
                }
                output.Flush(true);
            }
        }

        private static uint Crc(byte[] data, int offset, int count)
        {
            uint value = UInt32.MaxValue;
            for (int i = offset; i < offset + count; i++) {
                value ^= data[i];
                for (int bit = 0; bit < 8; bit++) value = (value >> 1) ^ ((value & 1) == 0 ? 0U : 0xedb88320U);
            }
            return ~value;
        }

        private static void ReadExactly(Stream s, byte[] data, int count)
        {
            int done = 0;
            while (done < count) {
                int n = s.Read(data, done, count - done);
                if (n == 0) throw new EndOfStreamException();
                done += n;
            }
        }

        // The signed NSIS distribution stores the Electron desktop as an uncompressed 7z file.
        // Require a unique complete container and verify both 7z header CRCs before copying it.
        private static void ExtractEmbeddedArchive(string exe, string archive, CancellationToken cancel)
        {
            byte[] magic = { 0x37, 0x7a, 0xbc, 0xaf, 0x27, 0x1c };
            var buffer = new byte[256 * 1024 + 31];
            long found = -1, length = 0;
            using (var input = File.OpenRead(exe)) {
                for (long at = 0; at + 32 <= input.Length; at += buffer.Length - 31) {
                    cancel.ThrowIfCancellationRequested();
                    input.Position = at;
                    int size = (int)Math.Min(buffer.Length, input.Length - at);
                    ReadExactly(input, buffer, size);
                    for (int i = 0; i + 31 < size; i++) {
                        if (buffer[i] != magic[0] || buffer[i+1] != magic[1] || buffer[i+2] != magic[2] ||
                            buffer[i+3] != magic[3] || buffer[i+4] != magic[4] || buffer[i+5] != magic[5] || buffer[i+6] != 0) continue;
                        if (Crc(buffer, i+12, 20) != BitConverter.ToUInt32(buffer, i+8)) continue;
                        ulong offset = BitConverter.ToUInt64(buffer, i+12), tail = BitConverter.ToUInt64(buffer, i+20);
                        long start = at + i;
                        if (offset < 1024 * 1024 || offset > (ulong)input.Length || tail == 0 || tail > 16 * 1024 * 1024 ||
                            offset + tail > (ulong)(input.Length - start - 32)) continue;
                        input.Position = start + 32 + (long)offset;
                        var header = new byte[(int)tail];
                        ReadExactly(input, header, header.Length);
                        if (Crc(header, 0, header.Length) != BitConverter.ToUInt32(buffer, i+28)) continue;
                        if (found >= 0) throw new InvalidDataException("安装包包含多个桌面归档，无法确定正确载荷。");
                        found = start; length = 32 + (long)offset + (long)tail;
                    }
                }
                if (found < 0) throw new InvalidDataException("不支持这个官方底包的归档布局，请选择本机的官方 App 目录。");
                input.Position = found;
                using (var output = new FileStream(archive, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                    while (length > 0) {
                        cancel.ThrowIfCancellationRequested();
                        int n = (int)Math.Min(length, buffer.Length);
                        ReadExactly(input, buffer, n);
                        output.Write(buffer, 0, n); length -= n;
                    }
                }
            }
        }

        private static void Unpack(string archive, string target, CancellationToken cancel)
        {
            string tar = Path.Combine(Environment.SystemDirectory, "tar.exe");
            string seven = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"7-Zip\7z.exe");
            foreach (string tool in new[] { tar, seven }) {
                if (!File.Exists(tool)) continue;
                NativeHost.FreshOwned(target);
                try {
                    string args = (tool == tar ? "-xf " : "x -y -bd ") + "\"" + archive + "\"";
                    RunExtractor(tool, args, target, cancel);
                    File.Delete(Path.Combine(target, NativeHost.Marker));
                    return;
                } catch (IOException) {
                    NativeHost.RemoveOwned(target);
                    if (tool != tar || !File.Exists(seven)) throw;
                }
            }
            throw new IOException("缺少可解开 7z 归档的 Windows tar.exe 或 7-Zip，请选择本机官方 App 目录。");
        }

        private static void RunExtractor(string tool, string arguments, string target, CancellationToken cancel)
        {
            var start = new ProcessStartInfo(tool, arguments) { UseShellExecute = false, CreateNoWindow = true,
                WorkingDirectory = target, RedirectStandardOutput = true, RedirectStandardError = true };
            using (var child = Process.Start(start)) {
                var output = child.StandardOutput.ReadToEndAsync();
                var errors = child.StandardError.ReadToEndAsync();
                try {
                    while (!child.WaitForExit(250)) cancel.ThrowIfCancellationRequested();
                } catch (OperationCanceledException) {
                    if (!child.HasExited) child.Kill(); child.WaitForExit(); throw;
                }
                Task.WaitAll(output, errors);
                if (child.ExitCode != 0) throw new IOException("解包失败。 " + errors.Result.Trim());
            }
        }

        private static readonly object EvidenceGate = new object();
        private static readonly Dictionary<string,IDictionary<string,string>> Catalogs =
            new Dictionary<string,IDictionary<string,string>>(StringComparer.OrdinalIgnoreCase);

        internal static string CarrierPath(Version version)
        {
            if (version == null || version.Build < 0) throw new InvalidDataException("底包版本无效。");
            return Path.Combine(Root, "carriers", Architecture() + "-" + version.ToString(3), "google-setup.exe");
        }

        private static IDictionary<string,string> CatalogFromPristine(string host, Version version)
        {
            if (NativeHost.HostVersion(host) != version || !File.Exists(Path.Combine(host, "resources", "app-update.yml")))
                throw new InvalidDataException("已签名 Google 安装包中的应用版本或资源布局不匹配。");
            var set = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            string prefix = Path.GetFullPath(host).TrimEnd('\\') + "\\";
            foreach (string file in NativeHost.Entries(host))
                if (File.Exists(file)) set.Add(file.Substring(prefix.Length).Replace('/', '\\'), NativeHost.Digest(file));
            if (!set.ContainsKey("Antigravity.exe") || !set.ContainsKey(@"resources\app.asar")) throw new InvalidDataException("底包文件目录不完整。");
            return new ReadOnlyDictionary<string,string>(set);
        }

        private static void SaveCarrier(Manifest m, string installer, string host)
        {
            var version = new Version(m.version + ".0");
            string path = CarrierPath(version), dir = Path.GetDirectoryName(path);
            NativeHost.Plain(dir);
            // Never overwrite or dispose of the evidence for an existing installed version.
            if (Directory.Exists(dir)) {
                NativeHost.Owned(dir);
                CheckInstaller(path, m);
            } else {
                Directory.CreateDirectory(Path.GetDirectoryName(dir));
                string candidate = dir + ".new-" + Guid.NewGuid().ToString("N");
                NativeHost.FreshOwned(candidate);
                try {
                    string copy = Path.Combine(candidate, "google-setup.exe");
                    File.Copy(installer, copy); CheckInstaller(copy, m);
                    NativeHost.WriteNew(Path.Combine(candidate, "manifest.json"), new JavaScriptSerializer().Serialize(m));
                    Directory.Move(candidate, dir);
                } finally { if (Directory.Exists(candidate)) NativeHost.RemoveOwned(candidate); }
            }
            var catalog = CatalogFromPristine(host, version);
            lock (EvidenceGate) Catalogs[version.ToString(3)] = catalog;
        }

        internal static void EnsureEvidenceForLocal(Version version)
        {
            string stored = CarrierPath(version);
            if (File.Exists(stored)) return;
            Manifest current = FetchManifest();
            if (current.version != version.ToString(3))
                throw new IOException("该本机版本缺少同版的 Google 签名底包。请选择官方下载来源或已验证的同版离线缓存。");
            Acquire(false, null);
            if (!File.Exists(stored)) throw new IOException("获取的签名底包和本机版本不一致。");
        }

        internal static IDictionary<string,string> GetPayloadCatalog(Version version)
        {
            lock (EvidenceGate) {
                IDictionary<string,string> known;
                string key = version.ToString(3);
                if (Catalogs.TryGetValue(key, out known)) return known;
                string installer = CarrierPath(version), dir = Path.GetDirectoryName(installer);
                if (!Directory.Exists(dir) || !File.Exists(installer)) throw new FileNotFoundException("缺少该版本的 Google 签名底包校验依据，请用原生安装器修复。", installer);
                NativeHost.Owned(dir);
                string metadata = Path.Combine(dir, "manifest.json");
                NativeHost.Plain(metadata);
                if (!File.Exists(metadata) || new FileInfo(metadata).Length > 65536) throw new InvalidDataException("签名底包清单无效。");
                var m = new JavaScriptSerializer().Deserialize<Manifest>(File.ReadAllText(metadata));
                Validate(m); if (m.version != key) throw new InvalidDataException("底包来源版本不匹配。");
                string temp = Path.Combine(Path.GetTempPath(), "hakimi-verify-" + Guid.NewGuid().ToString("N"));
                NativeHost.FreshOwned(temp);
                try {
                    string archive = Path.Combine(temp, "desktop.7z"), host = Path.Combine(temp, "app");
                    // Keep the exact signed carrier locked for both signature verification and extraction.
                    using (var hold = new FileStream(installer, FileMode.Open, FileAccess.Read, FileShare.Read)) {
                        CheckInstaller(installer,m); ExtractEmbeddedArchive(installer,archive,CancellationToken.None);
                    }
                    Unpack(archive,host,CancellationToken.None);
                    known = CatalogFromPristine(host,version); Catalogs[key] = known;
                    return known;
                } finally { NativeHost.RemoveOwned(temp); }
            }
        }

        private static void PruneCarriers(Version previous, Version current)
        {
            // Keep rollback and installed versions even if separately launched tools still use them.
            string root = Path.GetDirectoryName(Path.GetDirectoryName(CarrierPath(current)));
            var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { current.ToString(3) };
            if (previous != null) keep.Add(previous.ToString(3));
            try { if (NativeHost.Layout(NativeHost.Host)) keep.Add(NativeHost.HostVersion(NativeHost.Host).ToString(3)); }
            catch (IOException) { return; }
            foreach (string dir in Directory.GetDirectories(root, Architecture() + "-*")) {
                string name = Path.GetFileName(dir).Substring(Architecture().Length + 1);
                if (!Regex.IsMatch(name, @"^\d+\.\d+\.\d+$") || keep.Contains(name)) continue;
                try { NativeHost.RemoveOwned(dir); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        internal static string Acquire(bool offline, Action<string> progress)
        {
            return Prepare(offline, progress ?? delegate { }, CancellationToken.None);
        }

        private static string Prepare(bool offline, Action<string> progress, CancellationToken cancel)
        {
            string sid;
            using (var id = WindowsIdentity.GetCurrent()) sid = id.User.Value;
            using (var cacheLock = new Mutex(false, @"Global\Hakimi.OfficialCache." + sid)) {
                bool held;
                try { held = cacheLock.WaitOne(0); } catch (AbandonedMutexException) { held = true; }
                if (!held) throw new IOException("另一项底包操作正在进行。");
                try {
                    NativeHost.Plain(Root); Directory.CreateDirectory(Root);
                    string stage = Path.Combine(Root, "pending"), old = Path.Combine(Root, "previous");
                    if (!NativeHost.Exists(Current) && Directory.Exists(old)) { NativeHost.Owned(old); Directory.Move(old, Current); }
                    if (NativeHost.Exists(Current)) NativeHost.Owned(Current);
                    if (NativeHost.Exists(old)) NativeHost.RemoveOwned(old);
                    if (NativeHost.Exists(stage)) NativeHost.RemoveOwned(stage);
                    Manifest cached = null;
                    if (Directory.Exists(Current)) {
                        try { cached = ReadCached(); }
                        catch (Exception error) {
                            if (offline || !(error is IOException || error is InvalidDataException || error is ArgumentException ||
                                error is InvalidOperationException)) throw;
                            progress("本地缓存清单无效，重新获取官方底包。");
                        }
                    }
                    Manifest m = null;
                    if (!offline) {
                        try { m = FetchManifest(); } catch (WebException) { if (cached == null) throw; progress("官方源暂不可达，使用已缓存底包。"); }
                    }
                    if (m == null || (cached != null && new Version(cached.version) > new Version(m.version))) m = cached;
                    if (m == null) throw new IOException("尚无已校验的离线底包。");
                    NativeHost.FreshOwned(stage);
                    try {
                        string installer = Path.Combine(stage, "google-setup.exe");
                        string previousInstaller = Path.Combine(Current, "google-setup.exe");
                        bool reuse = cached != null && cached.sha512 == m.sha512 && File.Exists(previousInstaller);
                        if (reuse) {
                            progress("正在检查缓存的官方安装包…");
                            NativeHost.Plain(previousInstaller);
                            File.Copy(previousInstaller, installer);
                            try { CheckInstaller(installer, m); }
                            catch (Exception) {
                                if (offline) throw;
                                File.Delete(installer); reuse = false;
                            }
                        }
                        if (!reuse) { if (offline) throw new IOException("缓存缺少官方安装包。"); Download(installer, m, cancel, progress); CheckInstaller(installer, m); }
                        cancel.ThrowIfCancellationRequested();
                        progress("正在解开并验证 Google 签名的桌面程序…");
                        string payload = Path.Combine(stage, "desktop.7z"), host = Path.Combine(stage, "host");
                        using (var hold = new FileStream(installer, FileMode.Open, FileAccess.Read, FileShare.Read)) {
                            CheckInstaller(installer,m); ExtractEmbeddedArchive(installer, payload, cancel);
                        }
                        Unpack(payload, host, cancel);
                        SaveCarrier(m, installer, host);
                        File.Delete(payload);
                        NativeHost.WriteNew(Path.Combine(stage, "manifest.json"), new JavaScriptSerializer().Serialize(m));
                        cancel.ThrowIfCancellationRequested();
                        if (Directory.Exists(Current)) Directory.Move(Current, old);
                        try { Directory.Move(stage, Current); }
                        catch { if (!Directory.Exists(Current) && Directory.Exists(old)) Directory.Move(old, Current); throw; }
                        if (Directory.Exists(old)) NativeHost.RemoveOwned(old);
                        PruneCarriers(cached == null ? null : new Version(cached.version), new Version(m.version));
                        return CachedHost;
                    } finally { if (Directory.Exists(stage)) NativeHost.RemoveOwned(stage); }
                } finally { cacheLock.ReleaseMutex(); }
            }
        }

        internal static string PickOrDownload(IWin32Window owner)
        {
            bool preparedCache;
            return PickOrDownload(owner, out preparedCache);
        }

        internal static string PickOrDownload(IWin32Window owner, out bool preparedCache)
        {
            preparedCache = false;
            using (var form = new Form { Text = "哈基米 · 选择官方桌面来源", Width = 560, Height = 192,
                StartPosition = FormStartPosition.CenterScreen, MinimizeBox = false, MaximizeBox = false,
                FormBorderStyle = FormBorderStyle.FixedDialog, AutoScaleMode = AutoScaleMode.Dpi }) {
                var text = new Label { Dock = DockStyle.Fill, Padding = new Padding(15), Text =
                    "可直接从 Google 下载桌面底包，也可使用离线缓存或本机已安装的 Antigravity App。" };
                var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 59, Padding = new Padding(9) };
                form.Controls.Add(text); form.Controls.Add(buttons);
                var download = new Button { Text = "从 Google 下载", AutoSize = true };
                var cached = new Button { Text = "使用离线缓存", AutoSize = true, Enabled = File.Exists(Path.Combine(Current, "manifest.json")) };
                var local = new Button { Text = "选择本机目录…", AutoSize = true };
                buttons.Controls.AddRange(new Control[] { download, cached, local });
                string selected = null; bool prepared = false;
                using (var cancellation = new CancellationTokenSource()) {
                    bool working = false;
                    Action<bool> start = async delegate(bool offline) {
                        working = true; buttons.Enabled = false;
                        var reporter = new Progress<string>(s => text.Text = s);
                        try {
                            selected = await Task.Run(() => Prepare(offline, ((IProgress<string>)reporter).Report, cancellation.Token));
                            prepared = true; working = false; form.DialogResult = DialogResult.OK;
                        } catch (Exception error) {
                            working = false;
                            if (cancellation.IsCancellationRequested) form.DialogResult = DialogResult.Cancel;
                            else { text.Text = error.Message; buttons.Enabled = true; }
                        }
                    };
                    download.Click += delegate { start(false); }; cached.Click += delegate { start(true); };
                    local.Click += delegate {
                        using (var picker = new FolderBrowserDialog { Description = "选择含 Antigravity.exe 的官方 App 文件夹", ShowNewFolderButton = false }) {
                            if (picker.ShowDialog(form) == DialogResult.OK) { selected = picker.SelectedPath; form.DialogResult = DialogResult.OK; }
                        }
                    };
                    form.FormClosing += delegate(object ignored, FormClosingEventArgs e) {
                        if (working) { e.Cancel = true; cancellation.Cancel(); text.Text = "正在结束底包操作…"; }
                    };
                    if (form.ShowDialog(owner) != DialogResult.OK) throw new OperationCanceledException("已取消选择桌面底包。");
                    preparedCache = prepared;
                    return selected;
                }
            }
        }
    }
}
