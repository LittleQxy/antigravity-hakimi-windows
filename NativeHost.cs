using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace HakimiDesktop
{
    internal static class NativeHost
    {
        internal const string Owner = "HakimiDesktop-Windows-30d5f05e-1a73-48d0-9e9d-aa8e400ec99e";
        internal const string Marker = ".hakimi-desktop-owner";
        internal static readonly string Local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        internal static readonly string Root = Path.Combine(Local, "Programs", "HakimiDesktop");
        internal static readonly string Host = Path.Combine(Root, "host");
        internal static readonly string Profile = Path.Combine(Local, "HakimiDesktop", "Profile");
        internal static readonly string Appearance = Path.Combine(Local, "HakimiDesktop", "Appearance");
        internal static readonly string Origin = ".hakimi-origin.json";

        internal static string Child(string root, string relative)
        {
            if (String.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) || relative.Contains(":"))
                throw new IOException("安装包包含无效的相对路径。");
            foreach (string part in relative.Replace('/', '\\').Split('\\'))
                if (part.Length == 0 || part == "." || part == ".." || part.TrimEnd(' ', '.') != part)
                    throw new IOException("安装包包含无效的路径段。");
            return Path.Combine(root, relative.Replace('/', '\\'));
        }

        internal static void Plain(string path)
        {
            for (string p = Path.GetFullPath(path); p != null; p = Path.GetDirectoryName(p)) {
                try {
                    if ((File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0) throw new IOException("不支持链接或联接目录：" + p);
                } catch (FileNotFoundException) { } catch (DirectoryNotFoundException) { }
            }
        }

        internal static bool Exists(string p)
        {
            try { File.GetAttributes(p); return true; }
            catch (FileNotFoundException) { return false; } catch (DirectoryNotFoundException) { return false; }
        }

        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
        private static extern uint GetLongPathName(string path, StringBuilder buffer, uint length);

        internal static string Canonical(string existing)
        {
            string p = Path.GetFullPath(existing);
            Plain(p);
            var buffer = new StringBuilder(32768);
            uint n = GetLongPathName(p, buffer, (uint)buffer.Capacity);
            if (n == 0 || n >= buffer.Capacity) throw new IOException("无法解析实际目录：" + p);
            return buffer.ToString().TrimEnd('\\') + "\\";
        }

        internal static void Disjoint(string source, string destination)
        {
            string a = Canonical(source);
            string b = Exists(destination) ? Canonical(destination) :
                Path.Combine(Canonical(Path.GetDirectoryName(destination)), Path.GetFileName(destination)) + "\\";
            if (a.StartsWith(b, StringComparison.OrdinalIgnoreCase) || b.StartsWith(a, StringComparison.OrdinalIgnoreCase))
                throw new IOException("官方安装目录和哈基米目录重叠。");
        }

        internal static void Owned(string root)
        {
            string marker = Path.Combine(root, Marker);
            Plain(marker);
            if (!File.Exists(marker) || new FileInfo(marker).Length > 160 || File.ReadAllText(marker) != Owner)
                throw new IOException("目录未通过哈基米所有权检查：" + root);
        }

        internal static void FreshOwned(string root)
        {
            Plain(root);
            if (Exists(root)) throw new IOException("目录已存在：" + root);
            string staging = root + ".new-" + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(staging);
            try {
                WriteNew(Path.Combine(staging, Marker), Owner);
                Directory.Move(staging, root);
            } finally { if (Directory.Exists(staging)) RemoveOwned(staging); }
        }

        internal static void WriteNew(string path, string value)
        {
            Plain(path);
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
                byte[] data = Encoding.UTF8.GetBytes(value);
                file.Write(data, 0, data.Length);
                file.Flush(true);
            }
        }

        internal static IEnumerable<string> Entries(string folder)
        {
            foreach (string p in Directory.EnumerateFileSystemEntries(folder)) {
                var attributes = File.GetAttributes(p);
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("不支持链接：" + p);
                yield return p;
                if ((attributes & FileAttributes.Directory) != 0)
                    foreach (string child in Entries(p)) yield return child;
            }
        }

        internal static void RemoveOwned(string root)
        {
            if (!Exists(root)) return;
            Owned(root);
            // Validate every descendant before recursive removal. Preserve the marker on a failed retry.
            foreach (string p in Entries(root)) { }
            foreach (string p in Directory.GetFileSystemEntries(root)) {
                if (Path.GetFileName(p) == Marker) continue;
                DeletePlain(p);
            }
            string marker = Path.Combine(root, Marker);
            File.Delete(marker);
            try { Directory.Delete(root); }
            catch { if (Directory.Exists(root) && !File.Exists(marker)) WriteNew(marker, Owner); throw; }
        }

        private static void DeletePlain(string p)
        {
            var a=File.GetAttributes(p);
            if ((a & FileAttributes.ReparsePoint)!=0) throw new IOException("目录变为链接：" + p);
            if ((a & FileAttributes.ReadOnly)!=0) File.SetAttributes(p,a & ~FileAttributes.ReadOnly);
            if ((a & FileAttributes.Directory)==0) File.Delete(p);
            else {
                foreach (string child in Directory.GetFileSystemEntries(p)) DeletePlain(child);
                Directory.Delete(p);
            }
        }

        internal static IDisposable MutationLock()
        {
            string sid;
            using (var identity = WindowsIdentity.GetCurrent()) sid = identity.User.Value;
            var mutex = new Mutex(false, @"Global\" + Owner + "-" + sid);
            try {
                try { if (!mutex.WaitOne(0)) throw new IOException("另一项哈基米安装、启动或更新正在进行。请稍后重试。"); }
                catch (AbandonedMutexException) { }
                return new Held(mutex);
            } catch { mutex.Dispose(); throw; }
        }

        private sealed class Held : IDisposable
        {
            private readonly Mutex mutex;
            internal Held(Mutex m) { mutex = m; }
            public void Dispose() { mutex.ReleaseMutex(); mutex.Dispose(); }
        }

        [DllImport("kernel32.dll", SetLastError=true)] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
        private static extern bool QueryFullProcessImageName(IntPtr handle, int flags, StringBuilder path, ref int size);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);

        internal static bool AnyRunning(params string[] roots)
        {
            foreach (Process proc in Process.GetProcesses()) {
                using (proc) {
                    IntPtr handle = OpenProcess(0x1000, false, (uint)proc.Id);
                    if (handle == IntPtr.Zero) continue;
                    try {
                        var path = new StringBuilder(32768);
                        int count = path.Capacity;
                        if (!QueryFullProcessImageName(handle, 0, path, ref count)) continue;
                        string exe = path.ToString();
                        foreach (string root in roots)
                            if (exe.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) return true;
                    } finally { CloseHandle(handle); }
                }
            }
            return false;
        }

        internal static string Digest(string file)
        {
            using (var input = File.OpenRead(file))
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(input)).Replace("-", "").ToLowerInvariant();
        }

        internal static bool Layout(string root)
        {
            return File.Exists(Path.Combine(root, "Antigravity.exe")) && File.Exists(Path.Combine(root, "resources", "app.asar"));
        }

        internal static Version HostVersion(string root)
        {
            if (!Layout(root)) throw new IOException("目录中缺少 Antigravity App 或 resources\\app.asar：" + root);
            var meta = FileVersionInfo.GetVersionInfo(Path.Combine(root, "Antigravity.exe"));
            string name = meta.ProductName ?? "";
            if (name.IndexOf("Antigravity", StringComparison.OrdinalIgnoreCase) < 0 || name.IndexOf("IDE", StringComparison.OrdinalIgnoreCase) >= 0)
                throw new IOException("请选择 Google Antigravity App 安装目录。");
            Version version;
            if (!Version.TryParse((meta.ProductVersion ?? "").Trim(), out version) || version.Build < 0)
                throw new IOException("无法识别官方桌面版本。");
            return new Version(version.Major, version.Minor, version.Build, Math.Max(0, version.Revision));
        }

        internal static void LocalSource(string root)
        {
            if (String.IsNullOrWhiteSpace(root) || root.Length<3 || !Char.IsLetter(root[0]) || root[1]!=':' ||
                (root[2]!='\\' && root[2]!='/')) throw new IOException("请选择本机上的绝对路径。");
            var drive=new DriveInfo(Path.GetPathRoot(root));
            if (drive.DriveType != DriveType.Fixed && drive.DriveType != DriveType.Removable)
                throw new IOException("请选择本机磁盘上的官方桌面程序。");
        }

        internal static Version VerifyHost(string root, bool official)
        {
            if (official) LocalSource(root);
            string exe = Path.Combine(root, "Antigravity.exe");
            Plain(exe); Plain(Path.Combine(root, "resources", "app.asar"));
            if (official) {
                string manifest = Path.Combine(root, "resources", "app-update.yml");
                Plain(manifest);
                if (!File.Exists(manifest)) throw new IOException("无法识别官方更新布局（缺少 app-update.yml）。");
            }
            var version = HostVersion(root);
            VerifyGoogle(exe);
            return version;
        }

        private static bool Excluded(string name)
        {
            return String.Equals(name, @"resources\app-update.yml", StringComparison.OrdinalIgnoreCase) ||
                System.Text.RegularExpressions.Regex.IsMatch(name, @"^(?:Uninstall(?: (?:Google )?Antigravity(?: Desktop)?)?|unins\d+|uninst)\.exe$",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        }

        internal static void CopyHost(string source, string destination)
        {
            string prefix = Canonical(source);
            var expected = VerifyHost(source, true);
            Directory.CreateDirectory(destination);
            var hashes = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            foreach (string p in Entries(prefix)) {
                string rel = p.Substring(prefix.Length);
                string dest = Child(destination, rel);
                if (Directory.Exists(p)) { Directory.CreateDirectory(dest); continue; }
                if (Excluded(rel)) continue;
                using (var src = new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var output = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    src.CopyTo(output);
                hashes.Add(rel, Digest(dest));
            }
            // Verify the complete final source set, including changed or newly added sidecars.
            foreach (string p in Entries(prefix)) {
                string rel = p.Substring(prefix.Length);
                if (Directory.Exists(p) || Excluded(rel)) continue;
                string hash;
                if (!hashes.TryGetValue(rel, out hash) || Digest(p) != hash)
                    throw new IOException("复制期间官方安装发生变化，请在官方更新结束后重试。");
                hashes.Remove(rel);
            }
            if (hashes.Count != 0 || VerifyHost(destination, false) != expected)
                throw new IOException("副本校验失败，请重试。");
        }

        internal static string ReadOrigin()
        {
            string file = Path.Combine(Root, Origin);
            Plain(file);
            if (!File.Exists(file)) return null;
            var meta = new JavaScriptSerializer().Deserialize<Dictionary<string,object>>(File.ReadAllText(file));
            if (meta == null || !meta.ContainsKey("schema") || Convert.ToInt32(meta["schema"], CultureInfo.InvariantCulture) != 1 ||
                !meta.ContainsKey("sourceDir") || !(meta["sourceDir"] is string)) throw new IOException("来源记录无效。");
            return (string)meta["sourceDir"];
        }

        [StructLayout(LayoutKind.Sequential, CharSet=CharSet.Unicode)]
        private struct TrustFile { public uint size; [MarshalAs(UnmanagedType.LPWStr)] public string name; public IntPtr handle, subject; }
        [StructLayout(LayoutKind.Sequential)]
        private struct TrustData {
            public uint size; public IntPtr policy, sip; public uint ui, revocation, choice;
            public IntPtr file; public uint action; public IntPtr state, url; public uint flags, context; public IntPtr signatureSettings;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct ProviderCertificatePrefix { public uint size; public IntPtr cert; }
        [DllImport("wintrust.dll", ExactSpelling=true)]
        private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);
        [DllImport("wintrust.dll", ExactSpelling=true)] private static extern IntPtr WTHelperProvDataFromStateData(IntPtr state);
        [DllImport("wintrust.dll", ExactSpelling=true)] private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr data, uint index, bool counterSigner, uint counterIndex);
        [DllImport("wintrust.dll", ExactSpelling=true)] private static extern IntPtr WTHelperGetProvCertFromChain(IntPtr signer, uint index);

        internal static void VerifyGoogle(string path)
        {
            Guid action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
            using (var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) {
                var file = new TrustFile { size = (uint)Marshal.SizeOf(typeof(TrustFile)), name = path, handle = input.SafeFileHandle.DangerousGetHandle() };
                IntPtr ptr = Marshal.AllocHGlobal((int)file.size);
                Marshal.StructureToPtr(file, ptr, false);
                var data = new TrustData { size = (uint)Marshal.SizeOf(typeof(TrustData)), ui = 2, choice = 1, file = ptr, action = 1,
                    flags = 0x80 }; // WTD_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT
                try {
                    int status = WinVerifyTrust(new IntPtr(-1), ref action, ref data);
                    if (status != 0) throw new IOException("Windows 无法验证官方桌面程序签名（0x" + status.ToString("X8") + "）。");
                    IntPtr provider = WTHelperProvDataFromStateData(data.state);
                    IntPtr signer = provider == IntPtr.Zero ? IntPtr.Zero : WTHelperGetProvSignerFromChain(provider, 0, false, 0);
                    IntPtr cert = signer == IntPtr.Zero ? IntPtr.Zero : WTHelperGetProvCertFromChain(signer, 0);
                    if (cert == IntPtr.Zero) throw new IOException("无法识别有效签名的发布者。");
                    var prefix = (ProviderCertificatePrefix)Marshal.PtrToStructure(cert, typeof(ProviderCertificatePrefix));
                    using (var publisher = new X509Certificate2(prefix.cert))
                        if (publisher.GetNameInfo(X509NameType.SimpleName, false) != "Google LLC") throw new IOException("桌面程序发布者不是 Google LLC。");
                } finally {
                    if (data.state != IntPtr.Zero) { data.action = 2; WinVerifyTrust(new IntPtr(-1), ref action, ref data); }
                    Marshal.DestroyStructure(ptr, typeof(TrustFile)); Marshal.FreeHGlobal(ptr);
                }
            }
        }
    }
}
