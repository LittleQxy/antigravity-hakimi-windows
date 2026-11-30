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

        internal sealed class HostEvidence
        {
            internal Version Version;
            internal IDictionary<string,string> Catalog;
            internal string Carrier;
            internal bool FromSignedPayload { get { return Catalog!=null; } }
        }

        internal sealed class MissingPayloadEvidence : IOException
        {
            internal MissingPayloadEvidence(Exception e):base("缺少该桌面版本的 Google 签名安装包，请在安装或同步时获取。",e) { }
        }

        internal static void EnsureSourceEvidence(string root)
        {
            LocalSource(root);
            string exe=Path.Combine(root,"Antigravity.exe"); Plain(exe);
            Version version=HostVersion(root);
            if (!VerifyGoogleTrust(exe,true)) OfficialSource.EnsureEvidenceForLocal(version);
        }

        internal static Version VerifyHost(string root,bool official)
        {
            return InspectEvidence(root,official,true).Version;
        }

        internal static HostEvidence InspectEvidence(string root,bool official,bool wholeTree)
        {
            if (official) LocalSource(root);
            string exe=Path.Combine(root,"Antigravity.exe"), asar=Path.Combine(root,"resources","app.asar");
            Plain(exe); Plain(asar);
            if (official) {
                string manifest=Path.Combine(root,"resources","app-update.yml"); Plain(manifest);
                if (!File.Exists(manifest)) throw new IOException("无法识别官方更新布局（缺少 app-update.yml）。");
            }
            var evidence=new HostEvidence { Version=HostVersion(root) };
            if (VerifyGoogleTrust(exe,true)) return evidence;
            // No embedded signature is permitted only with a complete authenticated Google carrier catalog.
            try { evidence.Catalog=OfficialSource.GetPayloadCatalog(evidence.Version); }
            catch (FileNotFoundException e) { throw new MissingPayloadEvidence(e); }
            evidence.Carrier=OfficialSource.CarrierPath(evidence.Version);
            if (evidence.Catalog==null || evidence.Catalog.Count==0 || String.IsNullOrEmpty(evidence.Carrier))
                throw new IOException("缺少与桌面版本匹配的已签名官方安装包。");
            MatchMember(evidence,"Antigravity.exe",Digest(exe));
            MatchMember(evidence,@"resources\app.asar",Digest(asar));
            if (wholeTree) VerifyContents(root,official,evidence,null);
            return evidence;
        }

        private static void MatchMember(HostEvidence evidence,string relative,string digest)
        {
            string trusted;
            if (!evidence.Catalog.TryGetValue(relative,out trusted) || !String.Equals(digest,trusted,StringComparison.OrdinalIgnoreCase))
                throw new IOException("桌面文件与 Google 签名安装包不一致："+relative);
        }

        // Source-only installer helpers can sit beside an installed Google app. They never enter the
        // private working tree. Everything copied must exactly match the authenticated archive inventory.
        private static void VerifyContents(string root,bool official,HostEvidence evidence,Dictionary<string,string> copied)
        {
            string prefix=Canonical(root);
            var remaining=evidence.FromSignedPayload ? new HashSet<string>(evidence.Catalog.Keys,StringComparer.OrdinalIgnoreCase) : null;
            if (remaining!=null) remaining.RemoveWhere(Excluded);
            foreach (string file in Entries(prefix)) {
                string relative=file.Substring(prefix.Length);
                if (Directory.Exists(file)) continue;
                if (Excluded(relative)) {
                    if (!official) throw new IOException("副本包含仅限官方安装的文件："+relative);
                    // Verify the source update manifest against the signed payload whenever it is present there.
                    if (evidence.FromSignedPayload && evidence.Catalog.ContainsKey(relative)) MatchMember(evidence,relative,Digest(file));
                    continue;
                }
                string digest=Digest(file);
                if (remaining!=null) {
                    MatchMember(evidence,relative,digest);
                    if (!remaining.Remove(relative)) throw new IOException("桌面文件重复："+relative);
                }
                if (copied!=null) {
                    string expected;
                    if (!copied.TryGetValue(relative,out expected) || expected!=digest)
                        throw new IOException("复制期间官方目录发生变化："+relative);
                    copied.Remove(relative);
                }
            }
            if ((remaining!=null && remaining.Count!=0) || (copied!=null && copied.Count!=0))
                throw new IOException("桌面文件不完整，已取消安装或同步。");
        }

        private static bool Excluded(string name)
        {
            return String.Equals(name, @"resources\app-update.yml", StringComparison.OrdinalIgnoreCase) ||
                System.Text.RegularExpressions.Regex.IsMatch(name, @"^(?:Uninstall(?: (?:Google )?Antigravity(?: Desktop)?)?|unins\d+|uninst)\.exe$",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        }

        internal static void CopyHost(string source, string destination)
        {
            string prefix=Canonical(source);
            var evidence=InspectEvidence(source,true,false);
            Directory.CreateDirectory(destination);
            var hashes=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            foreach (string p in Entries(prefix)) {
                string rel=p.Substring(prefix.Length);
                string dest=Child(destination,rel);
                if (Directory.Exists(p)) { Directory.CreateDirectory(dest); continue; }
                if (Excluded(rel)) continue;
                using (var input=new FileStream(p,FileMode.Open,FileAccess.Read,FileShare.Read))
                using (var output=new FileStream(dest,FileMode.CreateNew,FileAccess.Write,FileShare.None)) input.CopyTo(output);
                string digest=Digest(dest);
                if (evidence.FromSignedPayload) MatchMember(evidence,rel,digest);
                hashes.Add(rel,digest);
            }
            VerifyContents(source,true,evidence,hashes);
            var result=InspectEvidence(destination,false,evidence.FromSignedPayload);
            if (result.Version!=evidence.Version || result.FromSignedPayload!=evidence.FromSignedPayload)
                throw new IOException("复制期间桌面版本或签名证据发生变化。");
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

        internal static void VerifyGoogle(string path) { VerifyGoogleTrust(path,false); }

        private static bool NoEmbeddedCertificate(FileStream file)
        {
            using (var read=new BinaryReader(file,Encoding.UTF8,true)) {
                file.Position=0;
                if (file.Length<64 || read.ReadUInt16()!=0x5a4d) throw new InvalidDataException("桌面程序缺少有效 PE 文件头。");
                file.Position=0x3c; long pe=read.ReadUInt32();
                if (pe>file.Length-24) throw new InvalidDataException("桌面程序 PE 文件头超出范围。");
                file.Position=pe; if (read.ReadUInt32()!=0x4550) throw new InvalidDataException("桌面程序 PE 签名无效。");
                file.Position=pe+20; int bytes=read.ReadUInt16(); long header=pe+24;
                if (bytes<96 || header+bytes>file.Length) throw new InvalidDataException("桌面程序可选头损坏。");
                file.Position=header; int magic=read.ReadUInt16();
                int directory=magic==0x20b?112:magic==0x10b?96:0;
                if (directory==0 || bytes<directory) throw new InvalidDataException("无法读取 PE 数据目录。");
                file.Position=header+directory-4;
                if (read.ReadUInt32()<=4) return true;
                if (bytes<directory+40) throw new InvalidDataException("PE 证书目录不完整。");
                file.Position=header+directory+32;
                return read.ReadUInt32()==0 && read.ReadUInt32()==0;
            }
        }

        private static bool VerifyGoogleTrust(string path,bool allowProvenUnsigned)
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
                    if (allowProvenUnsigned && status==unchecked((int)0x800B0100) && NoEmbeddedCertificate(input)) return false;
                    if (status != 0) throw new IOException("Windows 无法验证官方桌面程序签名（0x" + status.ToString("X8") + "）。");
                    IntPtr provider = WTHelperProvDataFromStateData(data.state);
                    IntPtr signer = provider == IntPtr.Zero ? IntPtr.Zero : WTHelperGetProvSignerFromChain(provider, 0, false, 0);
                    IntPtr cert = signer == IntPtr.Zero ? IntPtr.Zero : WTHelperGetProvCertFromChain(signer, 0);
                    if (cert == IntPtr.Zero) throw new IOException("无法识别有效签名的发布者。");
                    var prefix = (ProviderCertificatePrefix)Marshal.PtrToStructure(cert, typeof(ProviderCertificatePrefix));
                    using (var publisher = new X509Certificate2(prefix.cert))
                        if (publisher.GetNameInfo(X509NameType.SimpleName, false) != "Google LLC") throw new IOException("桌面程序发布者不是 Google LLC。");
                    return true;
                } finally {
                    if (data.state != IntPtr.Zero) { data.action = 2; WinVerifyTrust(new IntPtr(-1), ref action, ref data); }
                    Marshal.DestroyStructure(ptr, typeof(TrustFile)); Marshal.FreeHGlobal(ptr);
                }
            }
        }
    }
}
