using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace HakimiDesktop
{
    internal static class NativeMaintenance
    {
        private static readonly string Work = Path.Combine(NativeHost.Root, ".host-refresh");
        private static readonly string Old = Path.Combine(Work, "previous");
        private static readonly string Candidate = Path.Combine(Work, "candidate");

        internal static bool PrivateHostRunning() { return NativeHost.AnyRunning(NativeHost.Host, Work); }

        internal static ReleaseState Read(string action) { return Read(action, null); }

        internal static ReleaseState Read(string action, string sourceOverride)
        {
            var r = new ReleaseState { state = "error" };
            try {
                switch (action) {
                    case "Status": case "Doctor": Inspect(r, action == "Doctor", sourceOverride, true); break;
                    case "Refresh":
                        using (NativeHost.MutationLock()) {
                            NativeHost.Owned(NativeHost.Root);
                            RecoverIfNeeded();
                            string configured = sourceOverride ?? NativeHost.ReadOrigin();
                            if (IsCache(configured)) OfficialSource.Acquire(false, delegate(string note) { });
                            else if (!String.IsNullOrWhiteSpace(configured)) NativeHost.EnsureSourceEvidence(configured);
                            Inspect(r, false, sourceOverride);
                            if (r.state == "updateAvailable") {
                                RefreshVerified(r.sourceDir, Version.Parse(r.sourceVersion));
                                r.installedVersion = r.sourceVersion; r.ok = true; r.state = "updated"; r.message = "已更新桌面副本。";
                            }
                            if (sourceOverride != null && r.ok && r.state == "upToDate")
                                WriteOrigin(NativeHost.Root, r.sourceDir);
                        }
                        break;
                    default: throw new ArgumentException("未知维护操作。");
                }
            } catch (Exception error) { r.ok = false; r.state = "error"; r.message = error.Message; }
            return r;
        }

        internal static bool IsCache(string path)
        {
            if (String.IsNullOrEmpty(path)) return false;
            NativeHost.LocalSource(path);
            if (String.Equals(Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetFullPath(OfficialSource.CachedHost).TrimEnd(Path.DirectorySeparatorChar),StringComparison.OrdinalIgnoreCase)) return true;
            return Directory.Exists(path) && Directory.Exists(OfficialSource.CachedHost) &&
                String.Equals(NativeHost.Canonical(path),NativeHost.Canonical(OfficialSource.CachedHost),StringComparison.OrdinalIgnoreCase);
        }

        internal static void WriteOrigin(string root, string source)
        {
            var payload = new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(new { schema = 1, sourceDir = source });
            string path = Path.Combine(root, NativeHost.Origin);
            string temp = path + "." + Guid.NewGuid().ToString("N");
            NativeHost.Plain(path);
            try {
                NativeHost.WriteNew(temp, payload);
                if (File.Exists(path)) File.Replace(temp, path, null); else File.Move(temp, path);
            } finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        private static void Inspect(ReleaseState r, bool doctor, string sourceOverride, bool checkOnline = false)
        {
            NativeHost.Owned(NativeHost.Root);
            NativeHost.Plain(Work);
            string bundled = Path.Combine(NativeHost.Root, "plugin");
            if (doctor) {
                string installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini","config","plugins","hakimi-usage","plugin.json");
                r.doctor = new Dictionary<string, object> {
                    {"hostPath", Path.Combine(NativeHost.Host,"Antigravity.exe")}, {"hostSigner",null}, {"sourceSigner",null},
                    {"originFile",Path.Combine(NativeHost.Root,NativeHost.Origin)}, {"profilePath",NativeHost.Profile},
                    {"privateVendorUpdateManifestPresent", File.Exists(Path.Combine(NativeHost.Host,"resources","app-update.yml"))},
                    {"bundledPluginPath",bundled}, {"dashboardPresent",File.Exists(Path.Combine(bundled,"snapshot.cjs"))},
                    {"bundledPluginPresent",File.Exists(Path.Combine(bundled,"plugin.json"))}, {"installedPluginManifest",installed},
                    {"installedPluginManifestPresent",File.Exists(installed)},
                    {"archives", new[]{"antigravity","antigravity-cli"}.Select(name => {
                        string p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),".gemini",name,"brain");
                        return new { path = p, exists = Directory.Exists(p) };
                    }).ToArray()}
                };
            }
            // Read-only probes never acquire the install lock, including when OS signing validation is slow.
            if (NativeHost.Exists(Work)) {
                r.state = "recoveryPending"; r.message = "正在同步，或上次同步尚未完成。"; return;
            }
            var hostProof=NativeHost.InspectEvidence(NativeHost.Host,false,doctor);
            Version running=hostProof.Version;
            r.installedVersion = running.ToString();
            if (doctor) ReportTrust(r,"host",hostProof);
            string source = sourceOverride ?? NativeHost.ReadOrigin();
            r.sourceDir = source;
            if (!String.IsNullOrWhiteSpace(source)) NativeHost.LocalSource(source);
            if (String.IsNullOrWhiteSpace(source) || !Directory.Exists(source)) {
                if (checkOnline && IsCache(source)) {
                    try {
                        Version remote=OfficialSource.LatestVersion();
                        if (remote!=null && remote>=running) {
                            r.sourceVersion=remote.ToString(); r.ok=true; r.state="updateAvailable";
                            r.message="本地底包缓存已清理，可从官方源重新获取。"; return;
                        }
                    } catch (Exception e) { if (doctor) r.doctor["officialFeedStatus"]=e.Message; }
                }
                r.state = "sourceMissing"; r.message = "原官方程序目录不存在。"; return;
            }
            NativeHost.Disjoint(source, NativeHost.Root);
            NativeHost.HostEvidence sourceProof;
            try { sourceProof=NativeHost.InspectEvidence(source,true,doctor); }
            catch (NativeHost.MissingPayloadEvidence) {
                Version candidate=NativeHost.HostVersion(source);
                if (!checkOnline || candidate<=running) throw;
                r.sourceVersion=candidate.ToString(); r.state="updateAvailable"; r.ok=true;
                r.message="候选版本尚需获取对应的 Google 签名安装包，完整验证后才会同步。";
                if (doctor) r.doctor["sourceTrust"]="awaitingSignedInstaller";
                return;
            }
            Version next=sourceProof.Version;
            if (checkOnline && IsCache(source)) {
                try {
                    Version remote=OfficialSource.LatestVersion();
                    if (remote!=null && remote>next) next=remote;
                } catch (Exception e) {
                    if (doctor) r.doctor["officialFeedStatus"] = e.Message;
                }
            }
            if (doctor) ReportTrust(r,"source",sourceProof);
            r.sourceVersion = next.ToString(); r.ok = true;
            r.state = next > running ? "updateAvailable" : next < running ? "localAhead" : "upToDate";
            r.message = next > running ? "可同步官方桌面程序。" : next < running ? "副本版本较高。" : "版本一致。";
        }

        private static void ReportTrust(ReleaseState r,string prefix,NativeHost.HostEvidence proof)
        {
            r.doctor[prefix+"Signer"]=proof.FromSignedPayload?null:"Google LLC";
            r.doctor[prefix+"Trust"]=proof.FromSignedPayload?"googleSignedInstallerPayload":"googleSignedExecutable";
            r.doctor[prefix+"CarrierSigner"]=proof.FromSignedPayload?"Google LLC":null;
            r.doctor[prefix+"CarrierPath"]=proof.Carrier;
        }

        private static void RequireClosed()
        {
            if (PrivateHostRunning()) throw new IOException("请退出哈基米的桌面程序及后台服务，再尝试同步。");
        }

        internal static void RecoverIfNeeded() { if (NativeHost.Exists(Work)) RecoverHost(); }

        private static void RecoverHost()
        {
            NativeHost.Owned(Work); RequireClosed();
            NativeHost.Plain(Old); NativeHost.Plain(NativeHost.Host);
            if (File.Exists(Path.Combine(Work,"switching")) && !File.Exists(Path.Combine(Work,"completed"))) {
                // This marker is written only after the original source metadata is backed up.
                // Repeatable rollback covers a crash between activating the host and updating its origin.
                if (Directory.Exists(Old)) {
                    NativeHost.VerifyHost(Old,false);
                    if (Directory.Exists(NativeHost.Host))
                        Directory.Move(NativeHost.Host,Path.Combine(Work,"discarded"));
                    Directory.Move(Old,NativeHost.Host);
                }
                string previous=Path.Combine(Work,"origin-before");
                string origin=Path.Combine(NativeHost.Root,NativeHost.Origin);
                NativeHost.Plain(previous); NativeHost.Plain(origin);
                if (File.Exists(previous)) {
                    if (!File.Exists(origin) || NativeHost.Digest(origin)!=NativeHost.Digest(previous)) {
                        string tmp=Path.Combine(Work,"restore-"+Guid.NewGuid().ToString("N"));
                        File.Copy(previous,tmp);
                        if (File.Exists(origin)) File.Replace(tmp,origin,null); else File.Move(tmp,origin);
                    }
                } else if (File.Exists(origin)) File.Delete(origin);
            } else if (!Directory.Exists(NativeHost.Host)) {
                NativeHost.VerifyHost(Old, false); Directory.Move(Old, NativeHost.Host);
            }
            NativeHost.VerifyHost(NativeHost.Host, false);
            NativeHost.RemoveOwned(Work);
        }

        internal static void RefreshVerified(string source, Version expected)
        {
            RequireClosed();
            NativeHost.FreshOwned(Work);
            try {
                NativeHost.CopyHost(source, Candidate);
                if (NativeHost.HostVersion(Candidate) != expected) throw new IOException("来源版本发生变化，请重试。");
                RequireClosed();
                string origin=Path.Combine(NativeHost.Root,NativeHost.Origin);
                NativeHost.Plain(origin);
                if (File.Exists(origin)) File.Copy(origin,Path.Combine(Work,"origin-before"));
                NativeHost.WriteNew(Path.Combine(Work,"switching"),"1");
                Directory.Move(NativeHost.Host, Old);
                Directory.Move(Candidate, NativeHost.Host);
                WriteOrigin(NativeHost.Root,source);
                NativeHost.WriteNew(Path.Combine(Work,"completed"),"1");
            } catch { RecoverHost(); throw; }
            NativeHost.RemoveOwned(Work);
        }
    }
}
