using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Serialization.Json;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Forms;

namespace HakimiDesktop
{
    internal sealed class ChineseHints : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Position { public int X, Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public int Flags; }

        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool GetPhysicalCursorPos(out Position point);
        [DllImport("user32.dll")] private static extern IntPtr WindowFromPhysicalPoint(Position point);
        [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flag);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(Position point, uint flag);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
        [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
        [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int kind, out uint x, out uint y);

        private static readonly Lazy<Dictionary<string, string>> Terms = new Lazy<Dictionary<string, string>>(LoadTerms);
        private readonly int hostPid;
        private readonly Timer timer = new Timer();
        private readonly Stopwatch dwell = new Stopwatch();
        private HintWindow tip;
        private IntPtr source;
        private Position cursor;
        private int generation, queryGeneration;
        private bool attempted, disposed;
        private Task<string> pending;
        private System.Threading.CancellationTokenSource queryCancellation;

        internal ChineseHints(int hostPid)
        {
            this.hostPid = hostPid;
            timer.Interval = 90;
            timer.Tick += Tick;
        }

        internal bool Enabled
        {
            get { return timer.Enabled; }
            set {
                if (disposed || timer.Enabled == value) return;
                Reset();
                timer.Enabled = value;
            }
        }

        private static Dictionary<string, string> LoadTerms()
        {
            string file = Path.Combine(Program.InstallDir, "localization", "zh-CN.json");
            var parser = new DataContractJsonSerializer(typeof(Dictionary<string, string>),
                new DataContractJsonSerializerSettings { UseSimpleDictionaryFormat = true, MaxItemsInObjectGraph = 50000 });
            using (Stream input = File.OpenRead(file)) return (Dictionary<string, string>)parser.ReadObject(input);
        }

        private void Reset()
        {
            generation++;
            if (queryCancellation != null) queryCancellation.Cancel();
            source = IntPtr.Zero;
            attempted = false;
            dwell.Reset();
            if (tip != null && tip.Visible) tip.Hide();
        }

        private IntPtr TargetAt(out Position point)
        {
            point = new Position();
            IntPtr hwnd = GetForegroundWindow();
            uint pid;
            if (hwnd == IntPtr.Zero || GetWindowThreadProcessId(hwnd, out pid) == 0 || pid != hostPid ||
                !GetPhysicalCursorPos(out point)) return IntPtr.Zero;
            return GetAncestor(WindowFromPhysicalPoint(point), 2) == hwnd ? hwnd : IntPtr.Zero;
        }

        private void Tick(object sender, EventArgs args)
        {
            Position point;
            IntPtr hwnd = TargetAt(out point);
            if (hwnd == IntPtr.Zero) {
                if (source != IntPtr.Zero) Reset();
            } else if (hwnd != source || point.X != cursor.X || point.Y != cursor.Y) {
                Reset();
                source = hwnd;
                cursor = point;
                dwell.Restart();
            }

            if (pending != null && pending.IsCompleted) {
                string translation = pending.Result;
                pending = null;
                queryCancellation.Dispose();
                queryCancellation = null;
                if (translation != null && source != IntPtr.Zero && queryGeneration == generation) ShowHint(translation);
            }
            if (source == IntPtr.Zero || pending != null || attempted || dwell.ElapsedMilliseconds < 500) return;
            attempted = true;
            queryGeneration = generation;
            queryCancellation = new System.Threading.CancellationTokenSource();
            var token = queryCancellation.Token;
            int pid = hostPid;
            pending = Task.Run(() => TranslateAt(hwnd, pid, point, token));
        }

        private static bool IsLabelledControl(ControlType type)
        {
            return type == ControlType.Button || type == ControlType.TabItem || type == ControlType.MenuItem ||
                type == ControlType.CheckBox || type == ControlType.RadioButton || type == ControlType.SplitButton;
        }

        private static string TranslateAt(IntPtr hwnd, int hostPid, Position point, System.Threading.CancellationToken token)
        {
            try {
                if (token.IsCancellationRequested || GetForegroundWindow() != hwnd) return null;
                using (Process process = Process.GetProcessById(hostPid)) {
                    if (!String.Equals(process.MainModule.FileName, Path.Combine(Program.InstallDir, "host", "Antigravity.exe"),
                        StringComparison.OrdinalIgnoreCase)) return null;
                }
                AutomationElement window = AutomationElement.FromHandle(hwnd);
                AutomationElement el = AutomationElement.FromPoint(new System.Windows.Point(point.X, point.Y));
                AutomationElement candidate = null;
                int documents = 0;
                for (int level = 0; level < 64 && el != null; level++, el = TreeWalker.ControlViewWalker.GetParent(el)) {
                    if (token.IsCancellationRequested) return null;
                    if (Automation.Compare(el, window)) {
                        if (candidate == null || candidate.Current.IsOffscreen || GetForegroundWindow() != hwnd) return null;
                        // Read the accessible label only. Never request a value, text range or document content.
                        string label = candidate.Current.Name;
                        string zh;
                        return !String.IsNullOrWhiteSpace(label) && label.Length <= 200 && Terms.Value.TryGetValue(label, out zh) &&
                            !String.IsNullOrWhiteSpace(zh) && zh.Length <= 200 && zh != label ? zh : null;
                    }
                    ControlType type = el.Current.ControlType;
                    if (type == ControlType.Edit || el.Current.IsPassword) return null;
                    if (type == ControlType.Document && ++documents > 1) return null;
                    if (candidate == null) {
                        if (IsLabelledControl(type)) candidate = el;
                        else if (level >= 4 || (type != ControlType.Text && type != ControlType.Image &&
                            type != ControlType.Custom && type != ControlType.Group)) return null;
                    }
                }
            } catch (Exception) {
                // A renderer can replace its accessible element while a query is in flight.
            }
            return null;
        }

        private void ShowHint(string text)
        {
            IntPtr previous;
            try {
                previous = SetThreadDpiAwarenessContext(new IntPtr(-4));
                if (previous == IntPtr.Zero) previous = SetThreadDpiAwarenessContext(new IntPtr(-3));
            }
            catch (EntryPointNotFoundException) { return; }
            if (previous == IntPtr.Zero) return;
            try {
                Position point;
                if (TargetAt(out point) != source || cursor.X != point.X || cursor.Y != point.Y) return;
                IntPtr monitor = MonitorFromPoint(point, 2);
                var bounds = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
                if (!GetMonitorInfo(monitor, ref bounds)) return;
                uint dpi, dpiY;
                if (GetDpiForMonitor(monitor, 0, out dpi, out dpiY) != 0 || dpi < 72) dpi = 96;
                if (tip == null) tip = new HintWindow();
                tip.ShowAt(text, point, bounds.Work, dpi);
            } finally { SetThreadDpiAwarenessContext(previous); }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            timer.Stop();
            timer.Dispose();
            Reset();
            if (queryCancellation != null) {
                queryCancellation.Dispose();
                queryCancellation = null;
            }
            if (tip != null) tip.Dispose();
        }

        private sealed class HintWindow : Form
        {
            private const TextFormatFlags Format = TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding;
            private string message;
            private int padding;
            private Font displayFont;

            internal HintWindow()
            {
                FormBorderStyle = FormBorderStyle.None;
                ShowInTaskbar = false;
                TopMost = true;
                AutoScaleMode = AutoScaleMode.None;
                BackColor = Color.FromArgb(34, 45, 42);
                ForeColor = Color.White;
                DoubleBuffered = true;
            }

            protected override bool ShowWithoutActivation { get { return true; } }
            protected override CreateParams CreateParams
            {
                get {
                    CreateParams cp = base.CreateParams;
                    cp.ExStyle |= 0x08000000 | 0x80 | 0x20;  // NOACTIVATE | TOOLWINDOW | TRANSPARENT
                    return cp;
                }
            }

            internal void ShowAt(string value, Position point, NativeRect work, uint dpi)
            {
                float scale = dpi / 96f;
                padding = Math.Max(5, (int)Math.Round(7 * scale));
                int maxWidth = Math.Max(1, Math.Min((int)(340 * scale), work.Right - work.Left - 2 * padding));
                if (displayFont != null) displayFont.Dispose();
                displayFont = new Font("Microsoft YaHei UI", 13f * scale, GraphicsUnit.Pixel);
                message = value;
                Size size = TextRenderer.MeasureText(value, displayFont, new Size(maxWidth, Int32.MaxValue), Format);
                int width = Math.Min(work.Right - work.Left, size.Width + 2 * padding);
                int height = Math.Min(work.Bottom - work.Top, size.Height + 2 * padding);
                int gap = Math.Max(12, (int)(18 * scale));
                int x = Math.Max(work.Left, Math.Min(point.X + gap, work.Right - width));
                int y = point.Y + gap;
                if (y + height > work.Bottom) y = Math.Max(work.Top, point.Y - height - gap);
                Rectangle area = new Rectangle(x, y, width, height);
                if (area.Contains(point.X, point.Y)) return;
                StartPosition = FormStartPosition.Manual;
                Bounds = area;
                if (!Visible) Show();
                Invalidate();
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                base.OnPaint(e);
                if (message == null || displayFont == null) return;
                Rectangle area = ClientRectangle;
                area.Inflate(-padding, -padding);
                TextRenderer.DrawText(e.Graphics, message, displayFont, area, ForeColor, Format);
            }

            protected override void WndProc(ref Message m)
            {
                if (m.Msg == 0x84) { m.Result = new IntPtr(-1); return; } // HTTRANSPARENT
                if (m.Msg == 0x21) { m.Result = new IntPtr(3); return; }  // MA_NOACTIVATE
                base.WndProc(ref m);
            }

            protected override void Dispose(bool disposing)
            {
                if (disposing && displayFont != null) displayFont.Dispose();
                base.Dispose(disposing);
            }
        }
    }
}
