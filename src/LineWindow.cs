using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;

namespace LineTimer {
    internal sealed class Chat {
        internal readonly IntPtr Handle;
        internal readonly int Pid;
        internal readonly long Started;
        internal readonly string Name;
        internal IntPtr Source;
        internal int[] RowId;
        internal bool IsOpen { get { return Handle != IntPtr.Zero; } }
        internal Chat(IntPtr handle, int pid, long started, string name) {
            Handle = handle; Pid = pid; Started = started; Name = name;
        }
        internal bool SameRow(Chat other) {
            return Name==other.Name && SameListItem(other);
        }
        private bool SameListItem(Chat other) {
            return Pid==other.Pid && Started==other.Started && Source!=IntPtr.Zero && Source==other.Source &&
                RowId!=null && other.RowId!=null && RowId.SequenceEqual(other.RowId);
        }
        // A rename is a notification only, never permission to transfer a selection.
        internal bool SameLocation(Chat other) {
            return (IsOpen && Handle==other.Handle && Pid==other.Pid && Started==other.Started) || SameListItem(other);
        }
        internal Chat Link(Chat row) {
            if (Pid==row.Pid && Started==row.Started && Name==row.Name && row.RowId!=null) {
                Source=row.Source; RowId=(int[])row.RowId.Clone();
            }
            return this;
        }
        internal bool Same(Chat other) {
            return Handle == other.Handle && Pid == other.Pid && Started == other.Started && Name == other.Name &&
                (IsOpen || (Source == other.Source && RowId != null && other.RowId != null && RowId.SequenceEqual(other.RowId)));
        }
    }

    // Only separate chat windows of the local desktop client. Never send global keys.
    internal sealed partial class LineWindow : IChat, IDispatchWarmup {
        private delegate bool Visit(IntPtr h, IntPtr arg);
        [DllImport("user32.dll")] static extern bool EnumWindows(Visit cb, IntPtr arg);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out int pid);
        [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder buf, int len);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsWindowEnabled(IntPtr h);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint msg, IntPtr key, IntPtr flags);
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
        [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr desktop);
        [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern bool GetUserObjectInformation(IntPtr h,int index, StringBuilder buf, int size,out int len);
#if LINE_TIMER_TESTS
        // The monitor tests only enumerate their own mock WPF windows.
        private static readonly string AppName = Process.GetCurrentProcess().ProcessName;
        private static bool Allowed(int pid) { return pid == Process.GetCurrentProcess().Id; }
#else
        private const string AppName = "LINE";
        private static bool Allowed(int pid) {
            return pid > 0;
        }
#endif
        private static string Caption(IntPtr h) {
            var b = new StringBuilder(1024);
            int n = GetWindowText(h,b,b.Capacity);
            return n > 0 && n < b.Capacity-1 ? b.ToString() : "";
        }
        private static bool CorrectClass(AutomationElement node, string expected) {
            string name = node.Current.ClassName ?? "";
            return name == expected || name.EndsWith("::" + expected, StringComparison.Ordinal);
        }
        private static AutomationElement ChatRoot(IntPtr handle, int pid) {
            var root = AutomationElement.FromHandle(handle);
            if (root == null || root.Current.ProcessId != pid) return null;
            if (CorrectClass(root,"ChatWindow")) return root;
            if (CorrectClass(root,"AllInOneWindow")) return null;
            // A non-client frame may wrap the actual Qt window.
            var condition = new PropertyCondition(AutomationElement.ClassNameProperty,"ChatWindow");
            var nested = root.FindFirst(TreeScope.Children,condition);
            if (nested != null && nested.Current.ProcessId == pid) return nested;
            // Native Qt frames sometimes expose the widget under a different class.
            // They must still pass the editor, ownership and main-window checks.
            return root;
        }
        internal bool Running { get; private set; }
        internal int Unrecognized { get; private set; }
        // Capture and open may poll frequently. Only Scan requests version metadata.
        private Chat[] NativeWindows() {
            return ReadNativeWindows(null);
        }
        private Chat[] ReadNativeWindows(ScanReport report) {
            var list = new List<Chat>();
            Running = false; Unrecognized = 0;
            var owners = new Dictionary<int,long>();
            Process[] processes;
            try { processes = Process.GetProcessesByName(AppName); }
            catch (Exception e) {
                DiagnosticLog.Record(LogStep.ProcessList, e);
                if (report == null) throw;
                report.ProcessListFailed = true;
                return list.ToArray();
            }
            foreach (var p in processes) using (p) {
                try {
                    if (!Allowed(p.Id)) continue;
                    Running = true;
                    owners[p.Id] = p.StartTime.ToUniversalTime().Ticks;
                } catch (Exception e) {
                    DiagnosticLog.Record(LogStep.ProcessInfo, e);
                    if (report != null) report.ProcessErrors++;
                    continue;
                }
                if (report != null) report.ReadVersion(p);
            }
            if (owners.Count == 0) return list.ToArray();
            bool completed = EnumWindows(delegate(IntPtr h,IntPtr _) {
                int id; GetWindowThreadProcessId(h,out id);
                if (!owners.ContainsKey(id) || !IsWindowVisible(h)) return true;
                var title = Caption(h);
                if (!String.IsNullOrWhiteSpace(title)) list.Add(new Chat(h,id,owners[id],title));
                return true;
            },IntPtr.Zero);
            if (!completed) {
                DiagnosticLog.Record(LogStep.Windows);
                if (report != null) report.WindowListFailed = true;
            }
            return list.OrderBy(c=>c.Name,StringComparer.CurrentCulture).ToArray();
        }

        private sealed class Editor {
            internal AutomationElement Area;
            internal ValuePattern Value;
            internal bool KeyUpFailed;
            internal volatile bool Recheck;
            internal string Read() {
                string text = Value.Current.Value;
                if (text == null) throw new InvalidOperationException("本文を確認できません。");
                return Plan.Normalize(text);
            }
        }
        private readonly Dictionary<Plan,Editor> prepared = new Dictionary<Plan,Editor>();

        internal enum State { Missing, Changed, Minimized, Blocked, Ready }
        internal static State Probe(Chat c) {
            int id;
            if (!c.IsOpen || !Allowed(c.Pid) || GetWindowThreadProcessId(c.Handle,out id)==0 ||
                id!=c.Pid || !IsWindowVisible(c.Handle)) return State.Missing;
            if (Caption(c.Handle)!=c.Name) return State.Changed;
            if (IsIconic(c.Handle)) return State.Minimized;
            if (!IsWindowEnabled(c.Handle)) return State.Blocked;
            return State.Ready;
        }
        internal static void CheckWindow(Chat c) {
            switch (Probe(c)) {
                case State.Missing: throw new InvalidOperationException("トークが閉じています。「トークを開く」で開き直してください。");
                case State.Changed: throw new InvalidOperationException("トーク名が変わりました。一覧を更新し、送信先を選び直してください。");
                case State.Minimized: throw new InvalidOperationException("最小化したトークのウィンドウを元に戻してください。");
                case State.Blocked: throw new InvalidOperationException("LINEのダイアログを閉じてください。");
            }
        }
        private static Editor GetEditor(Chat c) {
            CheckWindow(c);
            using (var p = Process.GetProcessById(c.Pid)) {
                if (!p.ProcessName.Equals(AppName,StringComparison.OrdinalIgnoreCase) ||
                    p.StartTime.ToUniversalTime().Ticks != c.Started) throw new InvalidOperationException("LINEを再起動した場合は一覧を更新してください。");
            }
            var root = ChatRoot(c.Handle,c.Pid);
            if (root == null) throw new InvalidOperationException("トークのウィンドウが見つかりません。");
            if (IsMain(c, root)) throw new InvalidOperationException("LINEのメイン画面からは送信できません。トークを別のウィンドウで開いてください。");
            var area = FindComposer(root,c.Pid);
            object value;
            if (area == null || area.Current.ProcessId != c.Pid ||
                area.Current.IsPassword || !area.Current.IsEnabled || area.Current.ControlType != ControlType.Edit ||
                !area.TryGetCurrentPattern(ValuePattern.Pattern,out value) || ((ValuePattern)value).Current.IsReadOnly)
                throw new InvalidOperationException("メッセージの入力欄が見つかりません。検索や返信を終了し、入力欄をクリックしてからもう一度お試しください。");
            return new Editor { Area = area, Value = (ValuePattern)value };
        }
        private static void CheckDraft(Editor edit, Plan p) {
            string actual = edit.Read();
            if (actual.Length != 0 && actual != p.Text)
                throw new InvalidOperationException("別の下書きが残っています。必要な内容を保存してから、入力欄を空にしてください。");
        }
        public void Inspect(Plan p) { CheckDraft(GetEditor(p.Chat),p); }

        // The Windows LINE editor can interpret a UI Automation value as formatted text.
        // Escape all user markup in that case; compare ONLY the displayed plain text.
        internal static string EditorText(string text) {
            if (text.IndexOf('<') < 0) return text;
            string literal = text.Replace("&","&amp;").Replace("<","&lt;").Replace(">","&gt;")
                                 .Replace("\n","<br>");
            return "<span style=\"white-space: pre-wrap;\">" + literal + "</span>";
        }

        public void Draft(Plan p, CancellationToken token) {
            var field = GetEditor(p.Chat);
            CheckDraft(field,p);
            token.ThrowIfCancellationRequested();
            field.Area.SetFocus();
            token.ThrowIfCancellationRequested();
            CheckWindow(p.Chat);
            CheckDraft(field,p);
            var current = field.Read();
            if (current.Length == 0) {
                token.ThrowIfCancellationRequested();
                field.Value.SetValue(EditorText(p.Text));
            } else if (current!=p.Text) {
                throw new InvalidOperationException("入力中の下書きが変わりました。内容を確認してください。");
            }
            if (token.WaitHandle.WaitOne(300)) token.ThrowIfCancellationRequested();
            CheckWindow(p.Chat);
            if (field.Read() != p.Text)
                throw new InvalidOperationException("LINEの下書きと本文が一致しません。LINEの入力欄に同じ本文を直接貼り付け、送信せずに予約し直してください。");
            prepared[p] = field;
        }
        private static void CheckDesktop() {
            IntPtr desktop = OpenInputDesktop(0,false,1);
            if (desktop == IntPtr.Zero) throw new InvalidOperationException("デスクトップにアクセスできません。画面がロックされていないか確認してください。");
            try {
                int n;
                var name = new StringBuilder(128);
                if (!GetUserObjectInformation(desktop,2,name,name.Capacity*2,out n) ||
                    !name.ToString().Equals("Default",StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("画面がロックされている可能性があります。");
            } finally { CloseDesktop(desktop); }
            foreach (int vk in new [] { 16,17,18,91,92 })
                if (GetAsyncKeyState(vk) < 0) throw new InvalidOperationException("Shift、Ctrl、Alt、Windowsキーのいずれかが押されています。");
        }
        // The warm-up has no input side effects. Do not cache its result:
        // Post must re-read the actual text even when the window was ready.
        public void WarmUp(Plan p) {
            ValidateDispatch(p);
            System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(
                typeof(LineWindow).GetMethod("Post").MethodHandle);
        }
        private Editor ValidateDispatch(Plan p) {
            Editor field = prepared[p];
            CheckWindow(p.Chat);
            CheckDesktop();
            // If the monitor lost the editor, require the original to be the
            // unique active composer again. Never redirect Enter to another one.
            if (field.Recheck && !Automation.Compare(field.Area, GetEditor(p.Chat).Area))
                throw new InvalidOperationException("入力欄が変わりました。予約をやり直してください。");
            if (!field.Area.Current.IsEnabled || field.Value.Current.IsReadOnly || field.Read() != p.Text)
                throw new InvalidOperationException("下書きが変更または削除されています。");
            CheckWindow(p.Chat);
            return field;
        }
        public void Post(Plan p, Action gate) {
            Editor field = ValidateDispatch(p);
            gate();
            if (!PostMessage(p.Chat.Handle,0x100,(IntPtr)13,(IntPtr)0x001C0001))
                throw new InvalidOperationException("LINEで送信操作ができませんでした。");
            field.KeyUpFailed = !PostMessage(p.Chat.Handle,0x101,(IntPtr)13,new IntPtr(unchecked((int)0xC01C0001)));
        }
        public bool IsEmpty(Plan p) {
            CheckWindow(p.Chat);
            return !prepared[p].KeyUpFailed && prepared[p].Read().Length == 0;
        }
    }
}
