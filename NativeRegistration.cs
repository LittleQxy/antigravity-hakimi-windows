using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using Microsoft.Win32;
using System.Web.Script.Serialization;

namespace HakimiDesktop
{
    internal static class NativeRegistration
    {
        private const string RegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + NativeHost.Owner;
        private const string Description = "Hakimi Desktop launcher";
        private static readonly string Launcher = Path.Combine(NativeHost.Root, "Hakimi.exe");
        private static readonly string Icon = Path.Combine(NativeHost.Appearance, "launcher.ico");
        private static readonly string[] Values = { "HakimiOwner", "DisplayName", "DisplayVersion", "DisplayIcon", "InstallLocation", "UninstallString" };

        [ComImport, Guid("00021401-0000-0000-C000-000000000046")] private class LinkClass { }
        [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface ShellLink {
            void GetPath([Out,MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int count, IntPtr data, int flags);
            void GetIDList(out IntPtr id); void SetIDList(IntPtr id);
            void GetDescription([Out,MarshalAs(UnmanagedType.LPWStr)] StringBuilder s, int n); void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string s);
            void GetWorkingDirectory([Out,MarshalAs(UnmanagedType.LPWStr)] StringBuilder s, int n); void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string s);
            void GetArguments([Out,MarshalAs(UnmanagedType.LPWStr)] StringBuilder s, int n); void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string s);
            void GetHotkey(out short key); void SetHotkey(short key); void GetShowCmd(out int mode); void SetShowCmd(int mode);
            void GetIconLocation([Out,MarshalAs(UnmanagedType.LPWStr)] StringBuilder s, int n, out int index);
            void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string s, int index);
            void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string s, int reserved); void Resolve(IntPtr hwnd, int flags);
            void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
        }

        public sealed class ShellState
        {
            public bool HadRoot {get;set;}
            public bool HadKey {get;set;}
            public Dictionary<string,RegValue> Reg {get;set;}
            public List<string> Links {get;set;}
            public string Mode {get;set;}
            public bool HadIcon {get;set;}
            public bool HadAppearance {get;set;}
        }

        public sealed class RegValue
        {
            public RegistryValueKind Kind {get;set;}
            public string[] Data {get;set;}
            internal static RegValue Capture(RegistryKey key,string name)
            {
                var k=key.GetValueKind(name);
                var value=key.GetValue(name,null,RegistryValueOptions.DoNotExpandEnvironmentNames);
                string[] data;
                switch(k) {
                    case RegistryValueKind.Binary: case RegistryValueKind.None: data=new[]{Convert.ToBase64String((byte[])value)}; break;
                    case RegistryValueKind.MultiString: data=(string[])value; break;
                    case RegistryValueKind.QWord: case RegistryValueKind.DWord:
                    case RegistryValueKind.String: case RegistryValueKind.ExpandString: data=new[]{Convert.ToString(value,CultureInfo.InvariantCulture)}; break;
                    default: throw new IOException("不识别的卸载登记值类型：" + name);
                }
                return new RegValue { Kind=k,Data=data };
            }
            internal object AsValue()
            {
                switch(Kind) {
                    case RegistryValueKind.Binary: case RegistryValueKind.None: return Convert.FromBase64String(Data[0]);
                    case RegistryValueKind.MultiString: return Data;
                    case RegistryValueKind.DWord: return Int32.Parse(Data[0],CultureInfo.InvariantCulture);
                    case RegistryValueKind.QWord: return Int64.Parse(Data[0],CultureInfo.InvariantCulture);
                    default: return Data[0];
                }
            }
        }

        private static IEnumerable<KeyValuePair<string,string>> Links(bool skipMissing)
        {
            foreach (var location in new[] { Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.Programs }) {
                string dir = Environment.GetFolderPath(location,skipMissing ? Environment.SpecialFolderOption.DoNotVerify : Environment.SpecialFolderOption.Create);
                if (String.IsNullOrEmpty(dir) || !Directory.Exists(dir)) {
                    if (skipMissing) continue;
                    throw new IOException("找不到桌面或开始菜单目录。");
                }
                yield return new KeyValuePair<string,string>(Path.Combine(dir,"哈基米.lnk"), "");
                if (location == Environment.SpecialFolder.Programs) {
                    yield return new KeyValuePair<string,string>(Path.Combine(dir,"哈基米用量.lnk"), "--dashboard");
                    yield return new KeyValuePair<string,string>(Path.Combine(dir,"哈基米维护.lnk"), "--maintenance");
                    yield return new KeyValuePair<string,string>(Path.Combine(dir,"哈基米登录.lnk"), "--sign-in");
                }
            }
        }

        private static void OwnedLink(string path, string arguments)
        {
            if (!NativeHost.Exists(path)) return;
            var attr = File.GetAttributes(path);
            if ((attr & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) throw new IOException("快捷方式路径被其他文件占用：" + path);
            var link = (ShellLink)new LinkClass();
            try {
                ((IPersistFile)link).Load(path, 0);
                var p = new StringBuilder(32768); var desc = new StringBuilder(1024); var args = new StringBuilder(1024);
                link.GetPath(p,p.Capacity,IntPtr.Zero,4); link.GetDescription(desc,desc.Capacity); link.GetArguments(args,args.Capacity);
                string target=Environment.ExpandEnvironmentVariables(p.ToString());
                if (!Path.IsPathRooted(target) || !String.Equals(Path.GetFullPath(target), Launcher, StringComparison.OrdinalIgnoreCase) ||
                    desc.ToString() != Description || args.ToString() != arguments)
                    throw new IOException("同名快捷方式不属于哈基米：" + path);
            } finally { Marshal.FinalReleaseComObject(link); }
        }

        private static bool IsOurLink(string path,string args)
        {
            if (!File.Exists(path)) return false;
            try { OwnedLink(path,args); return true; }
            catch (IOException) { return false; } catch (COMException) { return false; }
        }

        private static void SetLink(string path, string args)
        {
            OwnedLink(path, args);
            string tmp = Path.Combine(Path.GetDirectoryName(path), ".hakimi-" + Guid.NewGuid().ToString("N") + ".lnk");
            try {
                var link = (ShellLink)new LinkClass();
                try {
                    link.SetPath(Launcher); link.SetDescription(Description); link.SetArguments(args);
                    link.SetWorkingDirectory(NativeHost.Root); link.SetIconLocation(Icon,0);
                    ((IPersistFile)link).Save(tmp, true);
                } finally { Marshal.FinalReleaseComObject(link); }
                OwnedLink(path,args);
                if (File.Exists(path)) File.Replace(tmp,path,null); else File.Move(tmp,path);
            } finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }

        private static void OwnedKey(RegistryKey key)
        {
            if (key != null && !Object.Equals(key.GetValue("HakimiOwner"),NativeHost.Owner))
                throw new IOException("卸载登记属于其他产品。");
        }

        internal static ShellState Capture(string work, bool remove)
        {
            var state = new ShellState { HadRoot = NativeHost.Exists(NativeHost.Root), Mode=remove?"uninstall":"install",
                Links = new List<string>(), Reg = new Dictionary<string,RegValue>(StringComparer.OrdinalIgnoreCase) };
            state.HadAppearance = NativeHost.Exists(NativeHost.Appearance);
            if (state.HadAppearance) NativeHost.Owned(NativeHost.Appearance);
            NativeHost.Plain(Icon); state.HadIcon = File.Exists(Icon);
            foreach (var spec in Links(remove)) {
                if (remove && !IsOurLink(spec.Key,spec.Value)) continue;
                OwnedLink(spec.Key,spec.Value);
                if (File.Exists(spec.Key)) {
                    File.Copy(spec.Key,Path.Combine(work,"link-" + state.Links.Count));
                    state.Links.Add(spec.Key);
                }
            }
            using (var key = Registry.CurrentUser.OpenSubKey(RegistryPath)) {
                OwnedKey(key); state.HadKey = key != null;
                if (key != null) {
                    if (remove && key.SubKeyCount != 0) throw new IOException("卸载登记含有其他子项。");
                    foreach (string name in key.GetValueNames()) state.Reg.Add(name,RegValue.Capture(key,name));
                }
            }
            return state;
        }

        internal static void Apply(bool remove, Version version, Action linksDone)
        {
            if (!remove) {
                if (!NativeHost.Exists(NativeHost.Appearance)) NativeHost.FreshOwned(NativeHost.Appearance);
                NativeHost.Owned(NativeHost.Appearance); NativeHost.Plain(Icon);
                if (!File.Exists(Icon)) File.Copy(Path.Combine(NativeHost.Root,"hakimi.ico"), Icon);
            }
            foreach (var spec in Links(remove)) {
                if (remove) { if (IsOurLink(spec.Key,spec.Value)) File.Delete(spec.Key); }
                else SetLink(spec.Key,spec.Value);
            }
            linksDone();
            using (var prior = Registry.CurrentUser.OpenSubKey(RegistryPath)) OwnedKey(prior);
            if (remove) { RemoveRegistration(); return; }
            using (var key = Registry.CurrentUser.CreateSubKey(RegistryPath)) {
                key.SetValue("HakimiOwner",NativeHost.Owner);
                key.SetValue("DisplayName","Hakimi Desktop"); key.SetValue("DisplayVersion",version.ToString(3));
                key.SetValue("DisplayIcon",Launcher); key.SetValue("InstallLocation",NativeHost.Root);
                key.SetValue("UninstallString","\"" + Path.Combine(NativeHost.Root,"HakimiSetup.exe") + "\" --uninstall");
                key.Flush();
            }
        }

        private static void RemoveRegistration()
        {
            using (var key = Registry.CurrentUser.OpenSubKey(RegistryPath,true)) {
                if (key == null) return;
                OwnedKey(key);
                // Delete exactly the application key. Additional OS values remain recoverable on rollback.
                if (key.SubKeyCount != 0) throw new IOException("卸载登记下存在其他程序创建的子项。");

            }
            Registry.CurrentUser.DeleteSubKey(RegistryPath,false);
        }

        internal static void Restore(string work, ShellState state)
        {
            foreach (var spec in Links(state.Mode == "uninstall")) {
                int index = state.Links.FindIndex(p => String.Equals(p,spec.Key,StringComparison.OrdinalIgnoreCase));
                if (state.Mode == "uninstall" && index < 0) continue;
                OwnedLink(spec.Key,spec.Value);
                if (index < 0) { if (File.Exists(spec.Key)) File.Delete(spec.Key); }
                else {
                    string backup = Path.Combine(work,"link-" + index);
                    if (File.Exists(spec.Key) && NativeHost.Digest(spec.Key) == NativeHost.Digest(backup)) continue;
                    string temp = spec.Key + "." + Guid.NewGuid().ToString("N") + ".lnk";
                    try {
                        File.Copy(backup,temp);
                        if (File.Exists(spec.Key)) File.Replace(temp,spec.Key,null); else File.Move(temp,spec.Key);
                    } finally { if (File.Exists(temp)) File.Delete(temp); }
                }
            }
            using (var current=Registry.CurrentUser.OpenSubKey(RegistryPath)) {
                // A crash immediately after CreateSubKey can leave an empty key before its owner is set.
                if (current != null && !state.HadKey && current.ValueCount==0 && current.SubKeyCount==0) { }
                else OwnedKey(current);
            }
            if (!state.HadKey) Registry.CurrentUser.DeleteSubKey(RegistryPath,false);
            else {
                using (var key = Registry.CurrentUser.CreateSubKey(RegistryPath)) {
                    foreach (string name in Values) if (!state.Reg.ContainsKey(name)) key.DeleteValue(name,false);
                    foreach (var backup in state.Reg)
                        key.SetValue(backup.Key,backup.Value.AsValue(),backup.Value.Kind);
                    key.Flush();
                }
            }
            if (state.Mode == "install" && !state.HadIcon && NativeHost.Exists(NativeHost.Appearance)) {
                NativeHost.Owned(NativeHost.Appearance); NativeHost.Plain(Icon);
                if (File.Exists(Icon)) File.Delete(Icon);
                if (!state.HadAppearance && Directory.GetFileSystemEntries(NativeHost.Appearance).Length == 1)
                    NativeHost.RemoveOwned(NativeHost.Appearance);
            }
        }
    }
}
