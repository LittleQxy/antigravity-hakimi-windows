using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace HakimiDesktop
{
    internal enum SetupStep { CopyHost, SwitchFiles, Shortcuts, Registered, Done }

    internal static class NativeSetup
    {
        internal static readonly string Work = NativeHost.Root + ".setup-transaction";
        private static readonly string Candidate = Path.Combine(Work,"candidate");
        private static readonly string Old = Path.Combine(Work,"previous");
        private static readonly string Snapshot = Path.Combine(Work,"before.json");
        private static readonly string Started = Path.Combine(Work,"mutating");
        private static readonly string Committed = Path.Combine(Work,"committed");
        internal static readonly Version Version = Assembly.GetExecutingAssembly().GetName().Version;

        internal static bool IsSetupInvocation(string[] args)
        {
            return String.Equals(Path.GetFileName(Application.ExecutablePath),"HakimiSetup.exe",StringComparison.OrdinalIgnoreCase);
        }

        internal static bool PrivateInstallRunning()
        {
            return NativeHost.AnyRunning(NativeHost.Root, NativeHost.Root + ".previous", Work);
        }

        internal static void Recover()
        {
            if (!NativeHost.Exists(Work)) return;
            NativeHost.Owned(Work);
            if (File.Exists(Started) && !File.Exists(Committed)) {
                if (PrivateInstallRunning()) throw new IOException("请退出所有哈基米窗口后恢复安装。");
                NativeHost.Plain(Snapshot);
                var state = new JavaScriptSerializer().Deserialize<NativeRegistration.ShellState>(File.ReadAllText(Snapshot));
                if (state == null || (state.Mode != "install" && state.Mode != "uninstall") || state.Reg == null || state.Links == null)
                    throw new IOException("安装恢复记录不完整，已保留原文件。");
                NativeRegistration.Restore(Work,state);
                if (Directory.Exists(Old)) {
                    NativeHost.Owned(Old);
                    NativeHost.RemoveOwned(NativeHost.Root);
                    Directory.Move(Old,NativeHost.Root);
                } else if (!state.HadRoot) NativeHost.RemoveOwned(NativeHost.Root);
            }
            NativeHost.RemoveOwned(Work);
        }

        private static void RecoverLegacy()
        {
            string previous = NativeHost.Root + ".previous";
            string pending = NativeHost.Root + ".pending";
            if (NativeHost.Exists(previous)) {
                NativeHost.Owned(previous);
                if (!NativeHost.Exists(NativeHost.Root)) Directory.Move(previous, NativeHost.Root);
                else { NativeHost.Owned(NativeHost.Root); NativeHost.RemoveOwned(previous); }
            }
            NativeHost.RemoveOwned(pending);
        }

        internal static void CheckVersions(Version incomingClient, Version installedClient, Version incomingHost, Version installedHost)
        {
            if (installedClient != null && incomingClient < installedClient)
                throw new IOException("已安装的哈基米版本更高，已取消降级。");
            if (installedHost != null && incomingHost < installedHost)
                throw new IOException("已安装的桌面副本版本更高，请先升级官方来源。");
        }

        private static string RequirePackage(string package)
        {
            string versionFile = NativeHost.Child(package,"VERSION");
            NativeHost.Plain(versionFile);
            Version v;
            if (!System.Version.TryParse(File.ReadAllText(versionFile).Trim(),out v) || v.ToString(3) != Version.ToString(3))
                throw new IOException("安装器与安装包版本不匹配。请完整解压同一版本。");
            return package;
        }

        private static void StageRuntime(string package)
        {
            string list = NativeHost.Child(package,"runtime-files.txt");
            NativeHost.Plain(list);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string entry in File.ReadAllLines(list)) {
                string name = entry.Trim();
                if (name.Length == 0) continue;
                if (!names.Add(name) || !(name.StartsWith("plugin/",StringComparison.Ordinal) ||
                    name.StartsWith("localization/",StringComparison.Ordinal) || name == "hakimi.ico" ||
                    name == "Uninstall.cmd" || name == "Uninstall.ps1" || name == "Maintenance.ps1"))
                    throw new IOException("运行时文件清单无效：" + name);
            }
            foreach (string required in new[]{"hakimi.ico","localization/zh-CN.json","localization/NOTICE.txt",
                "plugin/plugin.json","plugin/snapshot.cjs","plugin/server.cjs","plugin/data.cjs","plugin/dashboard.html",
                "plugin/cli-status.cjs","plugin/mcp_config.json","Uninstall.cmd","Uninstall.ps1","Maintenance.ps1"})
                if (!names.Contains(required)) throw new IOException("安装包缺少所需文件：" + required);
            names.Add("Hakimi.exe"); names.Add("HakimiSetup.exe"); names.Add("VERSION");
            if (File.Exists(Path.Combine(package,"release-repository.txt"))) names.Add("release-repository.txt");
            foreach (var name in names) {
                string from = NativeHost.Child(package,name); NativeHost.Plain(from);
                string dest = NativeHost.Child(Candidate,name);
                Directory.CreateDirectory(Path.GetDirectoryName(dest));
                File.Copy(from,dest);
                if (NativeHost.Digest(from) != NativeHost.Digest(dest)) throw new IOException("安装文件复制未通过校验：" + name);
            }
            string launcher = Path.Combine(Candidate,"Hakimi.exe");
            if (AssemblyName.GetAssemblyName(launcher).Version != Version ||
                NativeHost.Digest(launcher) != NativeHost.Digest(Path.Combine(Candidate,"HakimiSetup.exe")))
                throw new IOException("安装器与启动器版本或内容不一致。");
        }

        internal static void Install(string package, string source, Action<SetupStep> progress)
        {
            RequirePackage(package); NativeHost.LocalSource(source);
            NativeHost.Plain(NativeHost.Root);
            Directory.CreateDirectory(Path.GetDirectoryName(NativeHost.Root));
            NativeHost.Disjoint(source,NativeHost.Root); NativeHost.Disjoint(source,Work);
            NativeHost.Disjoint(package,NativeHost.Root); NativeHost.Disjoint(package,Work);
            using (NativeHost.MutationLock()) {
                if (PrivateInstallRunning()) throw new IOException("请先退出哈基米聊天、托盘及维护窗口。");
                Recover(); RecoverLegacy();
                if (NativeHost.Exists(NativeHost.Root)) {
                    NativeHost.Owned(NativeHost.Root);
                    NativeMaintenance.RecoverIfNeeded();
                }
                NativeHost.EnsureSourceEvidence(source);
                Version desk = NativeHost.InspectEvidence(source,true,false).Version;
                string current = Path.Combine(NativeHost.Root,"Hakimi.exe");
                NativeHost.Plain(current);
                Version installedClient = File.Exists(current) ? AssemblyName.GetAssemblyName(current).Version : null;
                Version installedDesk = NativeHost.Layout(NativeHost.Host) ? NativeHost.HostVersion(NativeHost.Host) : null;
                CheckVersions(Version,installedClient,desk,installedDesk);
                NativeHost.FreshOwned(Work);
                try {
                    NativeHost.FreshOwned(Candidate);
                    progress(SetupStep.CopyHost);
                    NativeHost.CopyHost(source,Path.Combine(Candidate,"host"));
                    if (NativeHost.HostVersion(Path.Combine(Candidate,"host")) != desk) throw new IOException("来源版本已变化，请重试。");
                    StageRuntime(package);
                    NativeMaintenance.WriteOrigin(Candidate, Path.GetFullPath(source));
                    Activate(false,progress);
                } catch { Recover(); throw; }
                Recover(); progress(SetupStep.Done);
            }
        }

        internal static void Uninstall(Action<SetupStep> progress)
        {
            using (NativeHost.MutationLock()) {
                if (PrivateInstallRunning()) throw new IOException("请先退出哈基米聊天、托盘及维护窗口。");
                Recover(); RecoverLegacy();
                if (!NativeHost.Exists(NativeHost.Root)) return;
                NativeHost.Owned(NativeHost.Root); NativeHost.FreshOwned(Work);
                try { Activate(true,progress); }
                catch { Recover(); throw; }
                Recover(); progress(SetupStep.Done);
            }
        }

        // The write-ahead snapshot remains live until filesystem, shortcuts and ARP all commit.
        // A later run can repeat Restore after interruption, even halfway through rollback.
        internal static void Activate(bool remove, Action<SetupStep> progress)
        {
            var state = NativeRegistration.Capture(Work,remove);
            NativeHost.WriteNew(Snapshot,new JavaScriptSerializer().Serialize(state));
            if (PrivateInstallRunning()) throw new IOException("哈基米已重新启动，请退出后重试。");
            NativeHost.WriteNew(Started,"1");
            if (state.HadRoot) Directory.Move(NativeHost.Root,Old);
            if (!remove) Directory.Move(Candidate,NativeHost.Root);
            progress(SetupStep.SwitchFiles);
            NativeRegistration.Apply(remove,Version,delegate { progress(SetupStep.Shortcuts); });
            progress(SetupStep.Registered);
            NativeHost.WriteNew(Committed,"1");
        }

        private static string FindSource()
        {
            try { string saved=NativeHost.ReadOrigin(); if (!String.IsNullOrEmpty(saved)) { NativeHost.LocalSource(saved); if (NativeHost.Layout(saved)) return saved; } } catch(IOException) { }
            foreach (var folder in new[]{Path.Combine(NativeHost.Local,"Programs"),Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)}) {
                if (String.IsNullOrEmpty(folder)) continue;
                foreach (var name in new[]{"Antigravity","Google Antigravity", @"Google\Antigravity"}) {
                    var path=Path.Combine(folder,name);
                    if (NativeHost.Layout(path)) return path;
                }
            }
            const string uninstall=@"Software\Microsoft\Windows\CurrentVersion\Uninstall";
            foreach (RegistryHive hive in new[]{RegistryHive.CurrentUser,RegistryHive.LocalMachine}) {
                foreach (RegistryView view in new[]{RegistryView.Registry64,RegistryView.Registry32}) {
                    try {
                        using (var baseKey=RegistryKey.OpenBaseKey(hive,view))
                        using (var apps=baseKey.OpenSubKey(uninstall)) {
                            if (apps==null) continue;
                            foreach (string subkey in apps.GetSubKeyNames()) {
                                using (var app=apps.OpenSubKey(subkey)) {
                                    if (app==null) continue;
                                    string name=app.GetValue("DisplayName") as string;
                                    if (name!="Antigravity" && name!="Google Antigravity" && name!="Antigravity Desktop") continue;
                                    string p=app.GetValue("InstallLocation") as string;
                                    if (String.IsNullOrWhiteSpace(p)) continue;
                                    try { NativeHost.LocalSource(p); if (NativeHost.Layout(p)) return p; } catch(IOException) { }
                                }
                            }
                        }
                    } catch (UnauthorizedAccessException) { } catch (System.Security.SecurityException) { }
                }
            }
            return null;
        }

        internal static int Run(string[] args)
        {
            bool quiet=false, remove=false, worker=false, fetch=false, offline=false, wait=false, relaunch=false;
            int parentPid=0; long parentStart=0; bool preparedCache=false;
            string source=null, operation=null;
            foreach (string a in args) if (a=="--quiet") quiet=true;
            if (quiet) {
                Console.SetOut(new StreamWriter(Console.OpenStandardOutput(),new UTF8Encoding(false)){AutoFlush=true});
                Console.SetError(new StreamWriter(Console.OpenStandardError(),new UTF8Encoding(false)){AutoFlush=true});
            }
            try {
                for (int i=0;i<args.Length;i++) {
                    switch(args[i]) {
                        case "--quiet": break;
                        case "--wait-for-exit": wait=true; break;
                        case "--relaunch": relaunch=true; break;
                        case "--parent-pid": if (++i==args.Length || !Int32.TryParse(args[i],out parentPid)) throw new ArgumentException("无效的父进程。"); break;
                        case "--parent-start": if (++i==args.Length || !Int64.TryParse(args[i],out parentStart)) throw new ArgumentException("无效的父进程时间。"); break;
                        case "--source-dir": if (++i==args.Length) throw new ArgumentException("缺少官方安装目录。"); source=args[i]; break;
                        case "--uninstall": remove=true; break;
                        case "--uninstall-worker": worker=remove=true; break;
                        case "--fetch-official": fetch=true; break;
                        case "--offline": offline=true; break;
                        case "--status": operation="Status"; break;
                        case "--doctor": operation="Doctor"; break;
                        case "--refresh": operation="Refresh"; break;
                        default: throw new ArgumentException("未知安装参数：" + args[i]);
                    }
                }
                if ((offline && (fetch || source!=null)) || (fetch && source!=null) || ((offline || fetch) && (remove || operation!=null)))
                    throw new ArgumentException("--offline、--fetch-official 和 --source-dir 是互斥的安装来源选项。");
                if (operation!=null) {
                    ReleaseState state=NativeMaintenance.Read(operation,source);
                    using(var stdout=new StreamWriter(Console.OpenStandardOutput(),new UTF8Encoding(false))) stdout.WriteLine(new JavaScriptSerializer().Serialize(state));
                    return state.state=="error" ? 1 : 0;
                }
                if (worker && !IsTempWorker()) throw new IOException("无效的临时卸载进程。");
                if (remove && !quiet && !worker && MessageBox.Show("卸载哈基米桌面程序？账号、聊天历史和个人设置将保留。",
                    "卸载哈基米",MessageBoxButtons.OKCancel,MessageBoxIcon.Question)!=DialogResult.OK) return 2;
                string installedSetup=Path.Combine(NativeHost.Root,"HakimiSetup.exe");
                if (remove && !worker && String.Equals(Application.ExecutablePath,installedSetup,StringComparison.OrdinalIgnoreCase))
                    return StartUninstallWorker(quiet);
                if (worker) WaitForInstalledBootstrap(parentPid,parentStart);
                if (wait && !remove && !WaitForExitWindow(quiet)) return 2;
                if (!remove && !fetch && !offline && source==null) {
                    source=FindSource();
                    if (!quiet && !wait && source!=null) {
                        var choose=MessageBox.Show("从以下官方安装创建独立副本？\n\n"+source+"\n\n选择“否”可指定其他来源。",
                            "安装哈基米",MessageBoxButtons.YesNoCancel,MessageBoxIcon.Question);
                        if (choose==DialogResult.Cancel) return 2;
                        if (choose==DialogResult.No) source=null;
                    }
                    if (source==null && !quiet) source=OfficialSource.PickOrDownload(null,out preparedCache);
                    if (source==null) { if (quiet) throw new IOException("缺少本机来源，请指定 --source-dir 或 --fetch-official。"); return 2; }
                }
                Action<Action<SetupStep>> work=delegate(Action<SetupStep> progress) {
                    if (remove) Uninstall(progress);
                    else {
                        if (offline || fetch || (!preparedCache && NativeMaintenance.IsCache(source))) source=OfficialSource.Acquire(offline,delegate(string note){ Console.WriteLine(note); });
                        Install(AppDomain.CurrentDomain.BaseDirectory,source,progress);
                    }
                };
                if (quiet) work(delegate(SetupStep s){ Console.WriteLine(s); });
                else RunWithProgress(work,remove);
                if (relaunch && !remove) {
                    using(var launch=Process.Start(new ProcessStartInfo(Path.Combine(NativeHost.Root,"Hakimi.exe")){
                        UseShellExecute=false, WorkingDirectory=NativeHost.Root })) { }
                } else if (!quiet) MessageBox.Show(remove?"卸载完成，个人数据已保留。":"安装完成，可从桌面或开始菜单打开哈基米。","哈基米");
                return 0;
            } catch(Exception error) {
                if (quiet) Console.Error.WriteLine(error.Message); else MessageBox.Show(error.Message,"哈基米",MessageBoxButtons.OK,MessageBoxIcon.Error);
                return 1;
            } finally { if (worker && IsTempWorker()) CleanWorker(); }
        }

        private static void RunWithProgress(Action<Action<SetupStep>> work, bool remove)
        {
            Exception failure=null;
            using(var form=new Form { Text=remove?"卸载哈基米":"安装哈基米", ClientSize=new Size(430,105),
                StartPosition=FormStartPosition.CenterScreen, FormBorderStyle=FormBorderStyle.FixedDialog, ControlBox=false }) {
                var label=new Label { Text="准备中…",Location=new Point(16,15),Width=398 };
                form.Controls.Add(label); form.Controls.Add(new ProgressBar { Style=ProgressBarStyle.Marquee,Location=new Point(16,52),Size=new Size(398,19) });
                form.Shown+=delegate {
                    var thread=new Thread(delegate() {
                        try { work(delegate(SetupStep s) { form.BeginInvoke((Action)delegate{
                            label.Text=s==SetupStep.CopyHost?"正在校验并复制官方程序…":s==SetupStep.Done?"已完成":"正在更新哈基米和 Windows 注册信息…"; }); }); }
                        catch(Exception e){ failure=e; }
                        finally { form.BeginInvoke((Action)delegate{form.Close();}); }
                    }); thread.SetApartmentState(ApartmentState.STA); thread.Start();
                };
                form.ShowDialog();
            }
            if (failure!=null) throw new IOException(failure.Message,failure);
        }

        private static bool IsTempWorker()
        {
            string dir=Path.GetDirectoryName(Application.ExecutablePath);
            return String.Equals(Path.GetDirectoryName(dir),Path.GetTempPath().TrimEnd('\\'),StringComparison.OrdinalIgnoreCase)
                && System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(dir),@"^Hakimi-remove-[a-f0-9]{32}$");
        }
        private static int StartUninstallWorker(bool quiet)
        {
            string dir=Path.Combine(Path.GetTempPath(),"Hakimi-remove-"+Guid.NewGuid().ToString("N"));
            NativeHost.Plain(dir); Directory.CreateDirectory(dir); string image=Path.Combine(dir,"HakimiSetup.exe");
            try {
                File.Copy(Application.ExecutablePath,image);
                string who;
                using(var parent=Process.GetCurrentProcess())
                    who=" --parent-pid "+parent.Id+" --parent-start "+parent.StartTime.ToUniversalTime().Ticks;
                var start=new ProcessStartInfo(image,"--uninstall-worker"+who+(quiet?" --quiet":"")) { UseShellExecute=false,WorkingDirectory=dir };
                using(var child=Process.Start(start)) { }
            } catch { if(File.Exists(image)) File.Delete(image); Directory.Delete(dir); throw; }
            return 0;
        }
        private static void WaitForInstalledBootstrap(int pid,long start)
        {
            if (pid<=0 || start<=0) throw new IOException("临时卸载进程缺少有效父进程。");
            Process parent;
            try { parent=Process.GetProcessById(pid); } catch(ArgumentException) { return; }
            using(parent) {
                try {
                    if (parent.HasExited || parent.StartTime.ToUniversalTime().Ticks!=start) return;
                    if (!String.Equals(parent.MainModule.FileName,Path.Combine(NativeHost.Root,"HakimiSetup.exe"),StringComparison.OrdinalIgnoreCase))
                        throw new IOException("临时卸载进程来源无效。");
                    if (!parent.WaitForExit(30000)) throw new IOException("原生卸载入口尚未退出。");
                } catch(InvalidOperationException) { if (!parent.HasExited) throw; }
            }
        }

        private static bool WaitForExitWindow(bool quiet)
        {
            if (!PrivateInstallRunning()) return true;
            if (quiet) {
                DateTime deadline=DateTime.UtcNow.AddMinutes(3);
                while (DateTime.UtcNow<deadline && PrivateInstallRunning()) Thread.Sleep(700);
                return !PrivateInstallRunning();
            }
            bool ready=false;
            using(var window=new Form { Text="哈基米 · 等待更新", ClientSize=new Size(440,125),
                StartPosition=FormStartPosition.CenterScreen, FormBorderStyle=FormBorderStyle.FixedDialog,
                MinimizeBox=false,MaximizeBox=false })
            using(var timer=new System.Windows.Forms.Timer { Interval=700 }) {
                window.Controls.Add(new Label { Text="请保存工作并退出旧版哈基米窗口、面板及后台进程。退出后会继续安装。",Location=new Point(16,14),Size=new Size(407,53) });
                var cancel=new Button { Text="取消更新",Location=new Point(317,78),Size=new Size(105,29),DialogResult=DialogResult.Cancel };
                window.Controls.Add(cancel); window.CancelButton=cancel;
                bool probing=false;
                timer.Tick+=async delegate {
                    if (probing || window.IsDisposed) return;
                    probing=true;
                    try {
                        bool busy=await System.Threading.Tasks.Task.Run((Func<bool>)PrivateInstallRunning);
                        if (!busy && !window.IsDisposed) { ready=true; timer.Stop(); window.Close(); }
                    } catch(Exception error) {
                        if (!window.IsDisposed) { timer.Stop(); MessageBox.Show(window,error.Message); window.Close(); }
                    } finally { probing=false; }
                };
                window.Shown+=delegate{timer.Start();};
                window.ShowDialog(); timer.Stop();
            }
            return ready;
        }
        private static void CleanWorker()
        {
            var start=new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,"cmd.exe"),
                "/d /v:off /c for /L %i in (1,1,15) do @(del /q \"%HAKIMI_REMOVE_IMAGE%\" 2>nul & if not exist \"%HAKIMI_REMOVE_IMAGE%\" (rd \"%HAKIMI_REMOVE_DIR%\" & exit /b 0) & \"%SystemRoot%\\System32\\ping.exe\" -n 2 127.0.0.1 >nul)") {
                UseShellExecute=false, CreateNoWindow=true, WorkingDirectory=Environment.SystemDirectory };
            start.EnvironmentVariables["HAKIMI_REMOVE_IMAGE"]=Application.ExecutablePath;
            start.EnvironmentVariables["HAKIMI_REMOVE_DIR"]=Path.GetDirectoryName(Application.ExecutablePath);
            try { using(var cleaner=Process.Start(start)) { } } catch(System.ComponentModel.Win32Exception) { }
        }
    }
}
