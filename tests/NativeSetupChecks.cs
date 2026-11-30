// CI-only transaction and lifecycle fixtures. This entry point never enters a release asset.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace HakimiDesktop
{
    internal static class NativeSetupChecks
    {
        private static void Check(bool ok,string message) { if (!ok) throw new Exception(message); }
        private static string RegistryPath { get { return @"Software\Microsoft\Windows\CurrentVersion\Uninstall\"+NativeHost.Owner; } }
        private static string Saved { get { return Path.Combine(Environment.GetEnvironmentVariable("RUNNER_TEMP"),"hakimi-smoke-before.json"); } }
        private static string Snapshot()
        {
            var state=new SortedDictionary<string,string>();
            foreach(var path in new[]{
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),"哈基米.lnk"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs),"哈基米.lnk"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs),"哈基米用量.lnk"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs),"哈基米维护.lnk"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs),"哈基米登录.lnk"),
                Path.Combine(NativeHost.Root,"Hakimi.exe"), Path.Combine(NativeHost.Root,"HakimiSetup.exe"),
                Path.Combine(NativeHost.Root,NativeHost.Origin), Path.Combine(NativeHost.Host,"Antigravity.exe"),
                Path.Combine(NativeHost.Appearance,"launcher.ico")})
                state.Add(path,File.Exists(path)?NativeHost.Digest(path):null);
            using(var key=Registry.CurrentUser.OpenSubKey(RegistryPath)) if(key!=null)
                foreach(string name in key.GetValueNames()) state.Add("ARP:"+name,Convert.ToString(key.GetValue(name)));
            return new JavaScriptSerializer().Serialize(state);
        }
        private static void PrepareShellFixture(string package)
        {
            NativeHost.FreshOwned(NativeSetup.Work);
            string candidate=Path.Combine(NativeSetup.Work,"candidate");
            NativeHost.FreshOwned(candidate); File.Copy(Path.Combine(package,"hakimi.ico"), Path.Combine(candidate,"hakimi.ico"));
            File.Copy(Path.Combine(package,"Hakimi.exe"), Path.Combine(candidate,"Hakimi.exe"));
            NativeHost.WriteNew(Path.Combine(candidate,"fixture"),"transaction-only shell fixture");
        }
        private static void FailAt(string package,SetupStep step,bool stop)
        {
            string before=Snapshot(); File.WriteAllText(Saved,before);
            using(NativeHost.MutationLock()) {
                PrepareShellFixture(package);
                bool injected=false;
                try {
                    NativeSetup.Activate(false,delegate(SetupStep observed) {
                        if (observed!=step) return;
                        if (stop) Environment.Exit(73);
                        injected=true; throw new InvalidOperationException("deliberate shell transaction interruption");
                    });
                    throw new Exception("Checkpoint was missed.");
                } catch(InvalidOperationException) { if (!injected) throw; NativeSetup.Recover(); }
                Check(before==Snapshot() && !Directory.Exists(NativeSetup.Work),"Filesystem/shortcuts/ARP mismatch after rollback at "+step);
            }
        }
        private static void Integrity()
        {
            var evidence=NativeHost.InspectEvidence(NativeHost.Host,false,true);
            // An embedded Google signature is enforced directly by WinVerifyTrust on releases that include one.
            string unrelated=Path.Combine(Environment.GetEnvironmentVariable("RUNNER_TEMP"),"unrelated-hakimi-source-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(unrelated,"resources"));
            try {
                File.Copy(Assembly.GetExecutingAssembly().Location,Path.Combine(unrelated,"Antigravity.exe"));
                File.WriteAllText(Path.Combine(unrelated,"resources","app.asar"),"unrelated installer test");
                File.WriteAllText(Path.Combine(unrelated,"resources","app-update.yml"),"unrelated installer test");
                bool rejected=false;
                try { NativeHost.VerifyHost(unrelated,true); } catch(IOException) { rejected=true; }
                Check(rejected,"An unrelated unsigned local executable was accepted as Google Desktop.");
            } finally { Directory.Delete(unrelated,true); }
            if (!evidence.FromSignedPayload) return;
            string extra=Path.Combine(NativeHost.Host,"hakimi-smoke-unexpected.txt");
            Action mustReject=delegate {
                bool rejected=false;
                try { NativeHost.VerifyHost(NativeHost.Host,false); } catch(IOException) { rejected=true; }
                Check(rejected,"Unsigned payload accepted changed or incomplete contents.");
            };
            File.WriteAllText(extra,"unexpected integrity fixture");
            try { mustReject(); } finally { File.Delete(extra); }
            string asar=Path.Combine(NativeHost.Host,"resources","app.asar");
            byte original;
            using (var f=new FileStream(asar,FileMode.Open,FileAccess.ReadWrite,FileShare.None)) {
                original=(byte)f.ReadByte(); f.Position=0; f.WriteByte((byte)(original^1)); f.Flush(true);
            }
            try { mustReject(); } finally {
                using (var f=new FileStream(asar,FileMode.Open,FileAccess.Write,FileShare.None)) { f.WriteByte(original); f.Flush(true); }
            }
            string sidecar=null;
            foreach (string name in evidence.Catalog.Keys) {
                if (name.EndsWith(".pak",StringComparison.OrdinalIgnoreCase) &&
                    File.Exists(NativeHost.Child(NativeHost.Host,name))) { sidecar=NativeHost.Child(NativeHost.Host,name); break; }
            }
            Check(sidecar!=null,"No real resource for missing-member fixture.");
            string backup=Path.Combine(NativeHost.Root,"smoke-missing-"+Guid.NewGuid().ToString("N"));
            File.Move(sidecar,backup);
            try { mustReject(); } finally { File.Move(backup,sidecar); }
            Check(NativeHost.InspectEvidence(NativeHost.Host,false,true).FromSignedPayload,"Payload did not re-verify after restoration.");
        }
        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length==1 && args[0]=="hold") { Thread.Sleep(60000); return 0; }
            try {
                Check(Environment.GetEnvironmentVariable("GITHUB_ACTIONS")=="true" && !String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("RUNNER_TEMP")),
                    "This destructive fixture runs only on the disposable CI account.");
                string op=args[0], package=args[1];
                if (op=="fresh") {
                    Check(!Directory.Exists(NativeHost.Root) && !Directory.Exists(NativeSetup.Work),"Dirty runner installation.");
                    Directory.CreateDirectory(Path.GetDirectoryName(NativeHost.Root));
                    FailAt(package,SetupStep.Shortcuts,false); FailAt(package,SetupStep.Registered,false);
                } else if (op=="upgrade") {
                    NativeHost.Owned(NativeHost.Root);
                    using(var key=Registry.CurrentUser.OpenSubKey(RegistryPath,true)) key.SetValue("DisplayVersion","0.3.99");
                    FailAt(package,SetupStep.SwitchFiles,false); FailAt(package,SetupStep.Registered,false);
                } else if (op=="crash") {
                    FailAt(package,SetupStep.Shortcuts,true);
                } else if (op=="recover") {
                    using(NativeHost.MutationLock()) NativeSetup.Recover();
                    Check(File.ReadAllText(Saved)==Snapshot() && !Directory.Exists(NativeSetup.Work),"Crash recovery mismatch.");
                } else if (op=="integrity") {
                    using(NativeHost.MutationLock()) Integrity();
                } else if (op=="lifecycle") {
                    bool clientRejected=false,hostRejected=false;
                    try { NativeSetup.CheckVersions(new Version(0,3),new Version(0,4),new Version(3,0),new Version(2,0)); }
                    catch(IOException){clientRejected=true;}
                    try { NativeSetup.CheckVersions(new Version(0,4),new Version(0,3),new Version(2,0),new Version(3,0)); }
                    catch(IOException){hostRejected=true;}
                    Check(clientRejected && hostRejected,"A downgrade was accepted.");
                    string helper=Path.Combine(NativeHost.Host,"hakimi-smoke-sidecar.exe");
                    File.Copy(Assembly.GetExecutingAssembly().Location,helper);
                    try {
                        using(var child=Process.Start(new ProcessStartInfo(helper,"hold"){UseShellExecute=false,CreateNoWindow=true})) {
                            try {
                                Check(NativeMaintenance.PrivateHostRunning(),"Nested sidecar ignored.");
                            } finally { if(!child.HasExited) child.Kill(); child.WaitForExit(); }
                        }
                    } finally { if(File.Exists(helper)) File.Delete(helper); }
                    Check(!NativeMaintenance.PrivateHostRunning(),"Process wait did not release.");
                    // A healthy, unmodified private host must pass even while a different thread owns the installer write lock.
                    using(NativeHost.MutationLock()) {
                        var probe=System.Threading.Tasks.Task.Run(()=>NativeMaintenance.Read("Doctor"));
                        Check(probe.Wait(180000) && probe.Result.ok,"Read-only doctor serialized with writers or failed a clean integrity audit.");
                    }
                    var src=NativeHost.ReadOrigin(); var version=NativeHost.VerifyHost(src,true);
                    using(NativeHost.MutationLock()) NativeMaintenance.RefreshVerified(src,version);
                    Check(NativeHost.VerifyHost(NativeHost.Host,false)==version,"Host refresh failed.");
                } else throw new ArgumentException("Unknown fixture.");
                Console.WriteLine(op+" OK"); return 0;
            } catch(Exception e){ Console.Error.WriteLine(e); return 1; }
        }
    }
}
