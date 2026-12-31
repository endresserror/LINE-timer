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
        private const string AppName = "LINE";
        private static bool Allowed(int pid) {
            return pid > 0;
        }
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
        private Chat[] NativeWindows() {
            var list = new List<Chat>();
            Running = false; Unrecognized = 0;
            var owners = new Dictionary<int,long>();
            foreach (var p in Process.GetProcessesByName(AppName)) using (p) {
                try {
                    if (!Allowed(p.Id)) continue;
                    Running = true;
                    owners[p.Id] = p.StartTime.ToUniversalTime().Ticks;
                } catch { /* An inaccessible or exiting process is never a target. */ }
            }
            if (owners.Count == 0) return list.ToArray();
            EnumWindows(delegate(IntPtr h,IntPtr _) {
                int id; GetWindowThreadProcessId(h,out id);
                if (!owners.ContainsKey(id) || !IsWindowVisible(h)) return true;
                var title = Caption(h);
                if (!String.IsNullOrWhiteSpace(title)) list.Add(new Chat(h,id,owners[id],title));
                return true;
            },IntPtr.Zero);
            return list.OrderBy(c=>c.Name,StringComparer.CurrentCulture).ToArray();
        }

        private sealed class Editor {
            internal AutomationElement Area;
            internal ValuePattern Value;
            internal bool KeyUpFailed;
            internal string Read() {
                string text = Value.Current.Value;
                if (text == null) throw new InvalidOperationException("本文を確認できません。");
                return Plan.Normalize(text);
            }
        }
        private readonly Dictionary<Plan,Editor> prepared = new Dictionary<Plan,Editor>();

        private static void CheckWindow(Chat c) {
            int id;
            if (!Allowed(c.Pid) || GetWindowThreadProcessId(c.Handle,out id) == 0 || id != c.Pid ||
                Caption(c.Handle) != c.Name || !IsWindowVisible(c.Handle) || !IsWindowEnabled(c.Handle))
                throw new InvalidOperationException("トークが閉じられたか、表示名やウィンドウの状態が変わりました。");
            if (IsIconic(c.Handle)) throw new InvalidOperationException("最小化したトークのウィンドウを元に戻してください。");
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

        public void Draft(Plan p, CancellationToken token) {
            var field = GetEditor(p.Chat);
            CheckDraft(field,p);
            token.ThrowIfCancellationRequested();
            field.Area.SetFocus();
            token.ThrowIfCancellationRequested();
            CheckWindow(p.Chat);
            CheckDraft(field,p);
            if (field.Read().Length == 0) field.Value.SetValue(p.Text);
            if (token.WaitHandle.WaitOne(300)) token.ThrowIfCancellationRequested();
            CheckWindow(p.Chat);
            if (field.Read() != p.Text) throw new InvalidOperationException("LINEの下書きが予約した内容と一致しません。");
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
            if (!field.Area.Current.IsEnabled || field.Read() != p.Text)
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
