using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace HakimiDesktop
{
    internal sealed class DesktopControls : NativeWindow, IDisposable
    {
        private delegate void ForegroundEvent(IntPtr hook, uint kind, IntPtr window, int obj, int child, uint thread, uint time);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
        [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);
        [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr window, int id);
        [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module,
            ForegroundEvent handler, uint proc, uint thread, uint flags);
        [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hook);

        private static readonly string[] labels = {
            "选择收藏 1", "选择收藏 2", "选择收藏 3", "保存到收藏 1", "保存到收藏 2", "保存到收藏 3", "派生当前回复",
            "切至下一个模型", "切至上一个模型", "跳过或恢复指向的模型", "打开桌面模型额度"
        };
        private static readonly Keys[] defaults = {
            Keys.Control | Keys.Alt | Keys.D1, Keys.Control | Keys.Alt | Keys.D2, Keys.Control | Keys.Alt | Keys.D3,
            Keys.Control | Keys.Alt | Keys.Shift | Keys.D1, Keys.Control | Keys.Alt | Keys.Shift | Keys.D2,
            Keys.Control | Keys.Alt | Keys.Shift | Keys.D3, Keys.Control | Keys.Alt | Keys.F,
            Keys.Control | Keys.Alt | Keys.N, Keys.Control | Keys.Alt | Keys.P,
            Keys.Control | Keys.Alt | Keys.H, Keys.Control | Keys.Alt | Keys.U
        };
        private static readonly string[] actions = { "select", "select", "select", "remember", "remember", "remember",
            "fork", "next", "prev", "skip", "usage" };
        private static readonly string preferenceFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HakimiDesktop", "controls.json");
        private readonly int hostPid;
        private readonly Action<string> notify;
        private readonly ForegroundEvent handler;
        private readonly IntPtr eventHook;
        private readonly bool[] registered = new bool[labels.Length];
        private readonly HashSet<int> conflicts = new HashSet<int>();
        private readonly ChineseHints hints;
        private readonly Timer fallback = new Timer();
        private Keys[] keys = (Keys[])defaults.Clone();
        private bool active, busy, disposed, wantsHints;

        public class Preferences
        {
            public Keys[] keys { get; set; }
            public bool chineseHints { get; set; }
        }

        internal DesktopControls(int pid, Action<string> notification)
        {
            hostPid = pid;
            notify = notification;
            hints = new ChineseHints(pid);
            try {
                if (File.Exists(preferenceFile) && new FileInfo(preferenceFile).Length < 8192) {
                    var p = new JavaScriptSerializer().Deserialize<Preferences>(File.ReadAllText(preferenceFile));
                    if (p != null) {
                        if (ValidKeys(p.keys)) keys = p.keys;
                        wantsHints = p.chineseHints;
                    }
                }
            } catch (Exception e) {
                if (!(e is IOException || e is UnauthorizedAccessException || e is ArgumentException || e is InvalidOperationException)) throw;
            }
            CreateHandle(new CreateParams { Parent = new IntPtr(-3), Caption = "Hakimi.Desktop.Shortcuts" });
            handler = delegate { SyncForeground(); };
            eventHook = SetWinEventHook(3, 3, IntPtr.Zero, handler, 0, 0, 0); // EVENT_SYSTEM_FOREGROUND
            if (eventHook == IntPtr.Zero) {
                fallback.Interval = 200;
                fallback.Tick += delegate { SyncForeground(); };
                fallback.Start();
            }
            SyncForeground();
        }

        internal bool HintsEnabled { get { return wantsHints; } }
        internal void SetHints(bool enabled)
        {
            Save(keys, enabled);
            wantsHints = enabled;
            hints.Enabled = enabled && active;
        }

        private static bool ValidKey(Keys key)
        {
            if (key == Keys.None) return true;
            int code = (int)(key & Keys.KeyCode);
            bool supported = (code >= (int)Keys.A && code <= (int)Keys.Z) ||
                (code >= (int)Keys.D0 && code <= (int)Keys.D9) || (code >= (int)Keys.F1 && code <= (int)Keys.F24);
            return supported && (key & (Keys.Control | Keys.Alt)) != 0 &&
                (key & ~(Keys.Control | Keys.Shift | Keys.Alt | Keys.KeyCode)) == 0;
        }

        private static bool ValidKeys(Keys[] values)
        {
            if (values == null || values.Length != labels.Length) return false;
            var seen = new HashSet<Keys>();
            foreach (Keys key in values)
                if (!ValidKey(key) || (key != Keys.None && !seen.Add(key))) return false;
            return true;
        }

        private static void Save(Keys[] values, bool chinese)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(preferenceFile));
            string tmp = preferenceFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try {
                File.WriteAllText(tmp, new JavaScriptSerializer().Serialize(new Preferences { keys = values, chineseHints = chinese }));
                if (File.Exists(preferenceFile)) File.Replace(tmp, preferenceFile, null);
                else File.Move(tmp, preferenceFile);
            } finally { if (File.Exists(tmp)) File.Delete(tmp); }
        }

        private IntPtr Target()
        {
            IntPtr window = GetForegroundWindow();
            uint pid;
            return window != IntPtr.Zero && GetWindowThreadProcessId(window, out pid) != 0 && pid == hostPid
                ? window : IntPtr.Zero;
        }

        private void ReleaseKeys()
        {
            for (int i = 0; i < registered.Length; i++) {
                if (registered[i]) UnregisterHotKey(Handle, i + 1);
                registered[i] = false;
            }
        }

        private void SyncForeground()
        {
            if (disposed) return;
            bool next = Target() != IntPtr.Zero;
            if (active == next) return;
            active = next;
            hints.Enabled = active && wantsHints;
            ReleaseKeys();
            if (!active) return;
            var failed = new List<string>();
            for (int i = 0; i < keys.Length; i++) {
                Keys key = keys[i];
                if (key == Keys.None) continue;
                uint modifiers = 0x4000; // MOD_NOREPEAT
                if ((key & Keys.Alt) != 0) modifiers |= 1;
                if ((key & Keys.Control) != 0) modifiers |= 2;
                if ((key & Keys.Shift) != 0) modifiers |= 4;
                registered[i] = RegisterHotKey(Handle, i + 1, modifiers, (uint)(key & Keys.KeyCode));
                if (!registered[i] && conflicts.Add(i)) failed.Add(labels[i]);
                if (registered[i]) conflicts.Remove(i);
            }
            if (failed.Count != 0) notify("以下快捷键已被占用，可在托盘修改：" + String.Join("、", failed));
        }

        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x0312) {
                int index = message.WParam.ToInt32() - 1;
                IntPtr window = Target();
                if (window != IntPtr.Zero && index >= 0 && index < registered.Length && registered[index] && !busy)
                    RunAction(window, index);
                return;
            }
            base.WndProc(ref message);
        }

        private async void RunAction(IntPtr window, int index)
        {
            busy = true;
            try {
                string result = await Task.Run(() => ModelActions.Execute(window, actions[index], index < 6 ? index % 3 + 1 : 0));
                if (!disposed && !String.IsNullOrEmpty(result)) notify(result);
            } catch (Exception error) { if (!disposed) notify(error.Message); }
            finally { busy = false; }
        }

        internal void EditKeys()
        {
            Keys[] edited = (Keys[])keys.Clone();
            using (Form dialog = new Form { Text = "哈基米 · 快捷键", Width = 550, Height = 505,
                FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
                StartPosition = FormStartPosition.CenterScreen, AutoScaleMode = AutoScaleMode.Dpi }) {
                var grid = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(14), ColumnCount = 2, RowCount = labels.Length + 2 };
                grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 51));
                grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 49));
                dialog.Controls.Add(grid);
                var help = new Label { AutoSize = true, Text = "点选右栏后按组合键，按 Delete 清除。收藏与选择需先展开模型菜单。" };
                grid.Controls.Add(help, 0, 0); grid.SetColumnSpan(help, 2);
                for (int i = 0; i < labels.Length; i++) {
                    int row = i;
                    string saved = i < 3 ? ModelActions.GetSlotLabel(i + 1) : null;
                    var label = new Label { Dock = DockStyle.Fill, AutoEllipsis = true,
                        Text = labels[i] + (String.IsNullOrEmpty(saved) ? "" : " · " + saved) };
                    var box = new TextBox { Dock = DockStyle.Fill, ReadOnly = true, ShortcutsEnabled = false, Text = DisplayKey(keys[i]) };
                    box.KeyDown += delegate(object sender, KeyEventArgs e) {
                        if (e.KeyCode == Keys.Tab || e.KeyCode == Keys.Escape) return;
                        e.SuppressKeyPress = true;
                        var captured = e.KeyData == Keys.Delete ? Keys.None : e.KeyData;
                        if (ValidKey(captured)) { edited[row] = captured; box.Text = DisplayKey(captured); }
                    };
                    grid.Controls.Add(label, 0, i + 1);
                    grid.Controls.Add(box, 1, i + 1);
                }
                var save = new Button { Text = "保存", AutoSize = true, Anchor = AnchorStyles.Right };
                save.Click += delegate {
                    if (!ValidKeys(edited)) { MessageBox.Show(dialog, "每项操作需要不同的快捷键。"); return; }
                    try { Save(edited, wantsHints); }
                    catch (Exception error) { MessageBox.Show(dialog, error.Message); return; }
                    ReleaseKeys();
                    active = false; keys = edited; conflicts.Clear(); SyncForeground(); dialog.Close();
                };
                grid.Controls.Add(save, 1, labels.Length + 1);
                dialog.ShowDialog();
            }
        }

        private static string DisplayKey(Keys key)
        {
            return key == Keys.None ? "未设置" : new KeysConverter().ConvertToString(key);
        }

        public void Dispose()
        {
            disposed = true;
            if (eventHook != IntPtr.Zero) UnhookWinEvent(eventHook);
            fallback.Dispose(); hints.Dispose(); ReleaseKeys(); DestroyHandle();
        }
    }
}
