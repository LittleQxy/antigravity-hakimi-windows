using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;

namespace HakimiDesktop
{
    internal static class ModelActions
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct CursorPoint { public int X, Y; }

        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool GetPhysicalCursorPos(out CursorPoint point);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

        private static readonly TreeWalker Walker = TreeWalker.ControlViewWalker;
        private static readonly Regex ModelName = new Regex(@"^(Gemini\s|Claude\s|GPT[-\s]|Orchestrator\b)", RegexOptions.IgnoreCase);
        private static readonly Regex EffortName = new Regex(@"^(Low|Medium|High|Extra|Extra High|Max|低|中|高|极高|最高)$", RegexOptions.IgnoreCase);
        private static readonly string[] CopyNames = { "Copy", "Copied", "复制", "已复制" };
        private static readonly string[] RatingNames = { "Good response", "Bad response", "优质回答", "优质回复", "不佳回答", "较差回复" };
        private static readonly string[] ForkNames = { "Fork Conversation", "派生分支会话" };
        private static readonly string[] UsageNames = { "View Usage", "View usage", "查看用量明细" };
        private static readonly string Favorites = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "HakimiDesktop", "Favorites");

        private static string SlotPath(int slot)
        {
            if (slot < 1 || slot > 3) throw new ArgumentOutOfRangeException("slot");
            return Path.Combine(Favorites, "model-" + slot + ".txt");
        }

        private static void WritePreference(string file, IEnumerable<string> lines)
        {
            Directory.CreateDirectory(Favorites);
            string temporary = file + "." + Guid.NewGuid().ToString("N");
            try {
                File.WriteAllLines(temporary, lines);
                if (File.Exists(file)) File.Replace(temporary, file, null);
                else File.Move(temporary, file);
            } finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        private static string[] ReadSlot(int slot)
        {
            string file = SlotPath(slot);
            if (!File.Exists(file) || new FileInfo(file).Length > 4096) return null;
            string[] lines = File.ReadAllLines(file);
            return lines.Length == 2 && ValidLabel(lines[0]) && (lines[1] == "" || ValidLabel(lines[1])) ? lines : null;
        }

        internal static string GetSlotLabel(int slot)
        {
            try {
                string[] saved = ReadSlot(slot);
                return saved == null ? null : (saved[1] == "" ? saved[0] : saved[1] + " · " + saved[0]);
            } catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
        }

        private static bool ValidLabel(string name)
        {
            return !String.IsNullOrWhiteSpace(name) && name.Length <= 150 && name.IndexOfAny(new[] { '\n', '\r', '\0' }) < 0;
        }

        private static bool IsForegroundHost(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero || GetForegroundWindow() != hwnd) return false;
            uint pid;
            if (GetWindowThreadProcessId(hwnd, out pid) == 0) return false;
            using (Process host = Process.GetProcessById((int)pid)) {
                return String.Equals(host.MainModule.FileName, Path.Combine(Program.InstallDir, "host", "Antigravity.exe"),
                    StringComparison.OrdinalIgnoreCase);
            }
        }

        private static bool IsTopDocumentControl(AutomationElement control, AutomationElement window)
        {
            int documents = 0;
            for (int i = 0; i < 64 && control != null; i++, control = Walker.GetParent(control)) {
                if (Automation.Compare(control, window)) return documents == 1;
                if (control.Current.ControlType == ControlType.Document && ++documents > 1) return false;
            }
            return false;
        }

        private static bool Visible(AutomationElement element)
        {
            return !element.Current.IsOffscreen && !element.Current.BoundingRectangle.IsEmpty;
        }

        private static bool IsAction(AutomationElement element)
        {
            ControlType type = element.Current.ControlType;
            return (type == ControlType.Button || type == ControlType.MenuItem || type == ControlType.ListItem ||
                type == ControlType.RadioButton) && Visible(element) && element.Current.IsEnabled;
        }

        private static bool Named(string label, string[] aliases)
        {
            return Array.Exists(aliases, name => String.Equals(label, name, StringComparison.OrdinalIgnoreCase));
        }

        private static AutomationElementCollection Actions(AutomationElement container)
        {
            return container.FindAll(TreeScope.Descendants, new OrCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.RadioButton)));
        }

        private static bool Shows(AutomationElement container, params string[] labels)
        {
            foreach (string label in labels) {
                foreach (AutomationElement match in container.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.NameProperty, label)))
                    if (Visible(match)) return true;
            }
            return false;
        }

        private static AutomationElement PickerAt(AutomationElement pointed, AutomationElement window)
        {
            Rect host = window.Current.BoundingRectangle;
            for (AutomationElement el = pointed; el != null; el = Walker.GetParent(el)) {
                if (el.Current.ControlType == ControlType.Document || Automation.Compare(el, window)) break;
                Rect bounds = el.Current.BoundingRectangle;
                if (bounds.IsEmpty || bounds.Width < 100 || bounds.Width >= host.Width * 0.94 ||
                    bounds.Height < 55 || bounds.Height > host.Height) continue;
                // These are displayed native menu labels. DOM test ids do not map to UIA automation ids.
                if (Shows(el, "Model", "模型") && Shows(el, UsageNames)) return el;
            }
            return null;
        }

        private static string ScopeFor(AutomationElement target, AutomationElement menu)
        {
            string label = target.Current.Name.Trim();
            if (!ValidLabel(label)) return null;
            if (ModelName.IsMatch(label)) return "";
            if (!EffortName.IsMatch(label)) return null;
            // A bare "High" is ambiguous. Accept it only in a subgroup with a single visible model caption.
            for (AutomationElement group = Walker.GetParent(target); group != null && !Automation.Compare(group, menu);
                group = Walker.GetParent(group)) {
                HashSet<string> names = new HashSet<string>(StringComparer.Ordinal);
                foreach (AutomationElement text in group.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text))) {
                    if (!Visible(text)) continue;
                    string name = text.Current.Name.Trim();
                    if (ValidLabel(name) && ModelName.IsMatch(name)) names.Add(name);
                }
                if (names.Count > 1) return null;
                if (names.Count == 1) foreach (string name in names) return name;
            }
            return null;
        }

        private static string Remember(IntPtr hwnd, AutomationElement pointed, AutomationElement menu, int slot)
        {
            for (AutomationElement target = pointed; target != null && !Automation.Compare(target, menu);
                target = Walker.GetParent(target)) {
                if (!IsAction(target)) continue;
                string scope = ScopeFor(target, menu);
                if (scope == null) continue;
                string name = target.Current.Name.Trim();
                if (!IsForegroundHost(hwnd)) return "聊天窗口已切换。";
                WritePreference(SlotPath(slot), new[] { name, scope });
                return "已收藏到 " + slot + " · " + (scope == "" ? name : scope + " · " + name);
            }
            return "请把鼠标移到模型菜单内可选的模型行，或有明确模型名称的档位。";
        }

        private static string Apply(IntPtr hwnd, AutomationElement window, AutomationElement target, bool allowToggle = false)
        {
            if (!IsForegroundHost(hwnd) || !IsTopDocumentControl(target, window) || !IsAction(target))
                return "目标窗口或控件已变化，请重新打开。";
            return Activate(target, allowToggle);
        }

        private static string Activate(AutomationElement target, bool allowToggle)
        {
            object pattern;
            if (target.TryGetCurrentPattern(InvokePattern.Pattern, out pattern)) ((InvokePattern)pattern).Invoke();
            else if (target.TryGetCurrentPattern(SelectionItemPattern.Pattern, out pattern)) ((SelectionItemPattern)pattern).Select();
            else if (allowToggle && target.TryGetCurrentPattern(TogglePattern.Pattern, out pattern) &&
                ((TogglePattern)pattern).Current.ToggleState == ToggleState.Off) ((TogglePattern)pattern).Toggle();
            else return "该控件没有提供可用的辅助功能操作。";
            return null;
        }

        private static string OpenUsage(IntPtr hwnd, AutomationElement window, AutomationElement menu)
        {
            AutomationElement chosen = null;
            foreach (string name in UsageNames) {
                foreach (AutomationElement item in menu.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.NameProperty, name))) {
                    ControlType type = item.Current.ControlType;
                    if (type != ControlType.Button && type != ControlType.MenuItem &&
                        type != ControlType.Hyperlink && type != ControlType.TabItem) continue;
                    if (!Visible(item) || !item.Current.IsEnabled) continue;
                    if (chosen != null && !Automation.Compare(item, chosen)) return "菜单内存在多个用量入口，请手动选择。";
                    chosen = item;
                }
            }
            if (chosen == null) return "当前模型菜单没有提供可操作的 View Usage（查看用量明细）入口。";
            if (!IsForegroundHost(hwnd) || !IsTopDocumentControl(chosen, window) || !Visible(chosen) ||
                !chosen.Current.IsEnabled || !Array.Exists(UsageNames, name => chosen.Current.Name == name))
                return "用量入口已变化，请重新打开模型菜单。";
            return Activate(chosen, false) ?? "已触发原生桌面用量入口。";
        }

        private static string Select(IntPtr hwnd, AutomationElement window, AutomationElement menu, int slot)
        {
            string[] saved = ReadSlot(slot);
            if (saved == null) return "这个收藏位为空，请先收藏一个可选项。";
            AutomationElement chosen = null;
            foreach (AutomationElement item in Actions(menu)) {
                if (!IsAction(item) || !String.Equals(item.Current.Name.Trim(), saved[0], StringComparison.Ordinal) ||
                    !String.Equals(ScopeFor(item, menu), saved[1], StringComparison.Ordinal)) continue;
                if (chosen != null) return "发现同名选项，请在原生菜单手动选择。";
                chosen = item;
            }
            if (chosen == null) return "当前菜单没有显示收藏的选项。若是档位，请先展开对应模型。";
            return Apply(hwnd, window, chosen) ?? ("已触发原生选项 · " + saved[0]);
        }

        private static bool? Selection(AutomationElement model)
        {
            object pattern;
            bool? selected = null;
            if (model.TryGetCurrentPattern(SelectionItemPattern.Pattern, out pattern))
                selected = ((SelectionItemPattern)pattern).Current.IsSelected;
            if (model.TryGetCurrentPattern(TogglePattern.Pattern, out pattern)) {
                ToggleState state = ((TogglePattern)pattern).Current.ToggleState;
                if (state == ToggleState.Indeterminate || (selected.HasValue && selected.Value != (state == ToggleState.On)))
                    return null;
                return state == ToggleState.On;
            }
            return selected;
        }

        private static AutomationElement PointedModel(AutomationElement pointed, AutomationElement menu)
        {
            for (AutomationElement el = pointed; el != null && !Automation.Compare(el, menu); el = Walker.GetParent(el)) {
                if (!IsAction(el)) continue;
                // A nested effort button is a different control from its parent model.
                return ModelName.IsMatch(el.Current.Name.Trim()) ? el : null;
            }
            return null;
        }

        private static string Rotate(IntPtr hwnd, AutomationElement window, AutomationElement menu, AutomationElement pointed, string action)
        {
            const string unknown = "原生菜单未提供唯一、可核对的当前模型，请手动选择。";
            var models = new List<AutomationElement>();
            var labels = new List<string>();
            var distinct = new HashSet<string>(StringComparer.Ordinal);
            int current = -1;
            foreach (AutomationElement item in Actions(menu)) {
                if (!IsAction(item)) continue;
                string name = item.Current.Name.Trim();
                if (!ValidLabel(name) || !ModelName.IsMatch(name)) continue;
                if (!distinct.Add(name)) return "原生菜单存在同名模型，请手动选择。";
                bool? selected = Selection(item);
                if (!selected.HasValue) return unknown;
                if (selected.Value) {
                    if (current != -1) return unknown;
                    current = models.Count;
                }
                models.Add(item);
                labels.Add(name);
            }
            if (current == -1) return unknown;

            string file = Path.Combine(Favorites, "rotation-skipped.txt");
            var skipped = new HashSet<string>(StringComparer.Ordinal);
            if (File.Exists(file)) {
                if (new FileInfo(file).Length > 256 * 1024) return "模型轮换偏好文件过大，请检查本地设置。";
                foreach (string name in File.ReadAllLines(file)) if (ValidLabel(name)) skipped.Add(name);
            }
            if (action == "skip") {
                AutomationElement target = PointedModel(pointed, menu);
                int index = target == null ? -1 : models.FindIndex(item => Automation.Compare(item, target));
                if (index < 0) return "请将鼠标放在要跳过或恢复的模型行上。";
                string name = labels[index];
                if (!IsForegroundHost(hwnd) || !IsTopDocumentControl(target, window) || target.Current.Name.Trim() != name)
                    return "模型菜单已变化，请重试。";
                bool restore = skipped.Remove(name);
                if (!restore) {
                    if (index == current || Selection(target) != false || Selection(models[current]) != true)
                        return "无法将当前模型或选中状态不明确的模型加入跳过名单。";
                    skipped.Add(name);
                }
                WritePreference(file, skipped);
                return (restore ? "已恢复到快捷轮换 · " : "快捷轮换将跳过 · ") + name;
            }
            int delta = action == "next" ? 1 : -1;
            for (int n = 1; n < models.Count; n++) {
                int index = (current + delta * n + models.Count) % models.Count;
                if (skipped.Contains(labels[index])) continue;
                AutomationElement target = models[index];
                if (Selection(models[current]) != true || Selection(target) != false || target.Current.Name.Trim() != labels[index])
                    return "模型菜单已变化，请重试。";
                return Apply(hwnd, window, target, true) ?? ("已触发原生选项 · " + labels[index]);
            }
            return "菜单中没有其他可参与快捷轮换的可见模型。";
        }

        private static string Fork(IntPtr hwnd, AutomationElement window)
        {
            AutomationElement focus = AutomationElement.FocusedElement;
            if (focus != null && IsTopDocumentControl(focus, window) && IsAction(focus) &&
                (Named(focus.Current.Name, CopyNames) || Named(focus.Current.Name, RatingNames) || Named(focus.Current.Name, ForkNames))) {
                for (AutomationElement bar = Walker.GetParent(focus); bar != null; bar = Walker.GetParent(bar)) {
                    Rect bounds = bar.Current.BoundingRectangle;
                    if (Automation.Compare(bar, window) || bar.Current.ControlType == ControlType.Document || bounds.Height > 110) break;
                    if (bounds.IsEmpty) continue;
                    AutomationElement fork = null;
                    bool hasCopy = false, hasRating = false;
                    foreach (AutomationElement button in Actions(bar)) {
                        if (!IsAction(button) || button.Current.ControlType != ControlType.Button) continue;
                        hasCopy |= Named(button.Current.Name, CopyNames);
                        hasRating |= Named(button.Current.Name, RatingNames);
                        if (Named(button.Current.Name, ForkNames)) {
                            if (fork != null) return "这个操作栏有多个分支按钮，请手动选择。";
                            fork = button;
                        }
                    }
                    if (hasCopy && hasRating && fork != null) {
                        if (!Automation.Compare(focus, AutomationElement.FocusedElement)) return "消息焦点已变化。";
                        return Apply(hwnd, window, fork) ?? "已触发这条消息的原生分支操作。";
                    }
                }
            }
            return "请先用 Tab 聚焦目标回复的复制、评价或 Fork 按钮；该条回复必须提供原生 Fork。";
        }

        internal static string Execute(IntPtr privateHostWindow, string action, int slot)
        {
            try {
                if (!IsForegroundHost(privateHostWindow)) return "请先回到哈基米聊天窗口。";
                AutomationElement window = AutomationElement.FromHandle(privateHostWindow);
                if (action == "fork") return Fork(privateHostWindow, window);
                bool rotate = action == "next" || action == "prev" || action == "skip";
                if (!rotate && action != "usage" && ((action != "remember" && action != "select") || slot < 1 || slot > 3))
                    return "未知快捷操作。";
                CursorPoint cursor;
                if (!GetPhysicalCursorPos(out cursor)) return "无法读取鼠标位置。";
                AutomationElement pointed = AutomationElement.FromPoint(new Point(cursor.X, cursor.Y));
                AutomationElement menu = pointed != null && IsTopDocumentControl(pointed, window) ? PickerAt(pointed, window) : null;
                if (menu == null) return "请打开输入框下方的模型菜单，将鼠标留在菜单内；当前未识别到模型菜单。";
                if (action == "usage") return OpenUsage(privateHostWindow, window, menu);
                if (rotate) return Rotate(privateHostWindow, window, menu, pointed, action);
                return action == "remember" ? Remember(privateHostWindow, pointed, menu, slot) : Select(privateHostWindow, window, menu, slot);
            } catch (Exception error) {
                return "无法完成快捷操作 · " + error.Message;
            }
        }
    }
}
