using System;
using System.Linq;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Automation;

namespace LineTimer {
    internal sealed partial class LineWindow {
        [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
        private static Condition ByType(ControlType type) {
            return new PropertyCondition(AutomationElement.ControlTypeProperty,type);
        }
        private static Condition ByName(string name) {
            return new PropertyCondition(AutomationElement.NameProperty,name);
        }
        private static Condition ByClass(string type) {
            return new PropertyCondition(AutomationElement.ClassNameProperty,type);
        }
        private static bool IsMain(Chat c, AutomationElement root) {
            if (c.Name.Equals("LINE",StringComparison.OrdinalIgnoreCase) || CorrectClass(root,"AllInOneWindow")) return true;
            if (CorrectClass(root,"ChatWindow")) return false;
            return root.FindFirst(TreeScope.Descendants,
                new OrCondition(ByClass("MainChatPanel"),ByClass("AllInOneWindow"),ByClass("MainFriendPanel"),
                    ByName("トークルームとメッセージ検索"))) != null;
        }

        private static AutomationElement FindComposer(AutomationElement root, int pid) {
            // Prefer Qt's named message editor. A fallback editor must be unique,
            // in the bottom of this separate window and neither search nor password.
            var known = root.FindAll(TreeScope.Descendants,ByClass("AutoSuggestTextArea"));
            if (known.Count == 1) return known[0];
            if (known.Count > 1) return null;
            var box = root.Current.BoundingRectangle;
            if (box.IsEmpty || box.Height < 80) return null;
            AutomationElement match = null;
            foreach (AutomationElement e in root.FindAll(TreeScope.Descendants,ByType(ControlType.Edit))) {
                var r = e.Current.BoundingRectangle;
                if (e.Current.ProcessId != pid || !e.Current.IsEnabled || e.Current.IsPassword ||
                    r.IsEmpty || r.Height < 8 || r.Width < 40 || r.Bottom < box.Top + box.Height * .65 ||
                    r.Bottom > box.Bottom + 3 || r.Top < box.Top) continue;
                string label = (e.Current.Name ?? "").ToLowerInvariant();
                if (label.Contains("検索") || label.Contains("search") || label.Contains("パスワード")) continue;
                if (!CorrectClass(root,"ChatWindow") && label != "メッセージを入力" &&
                    label != "enter a message" && label != "type a message") continue;
                object obj;
                if (!e.TryGetCurrentPattern(ValuePattern.Pattern,out obj) || ((ValuePattern)obj).Current.IsReadOnly) continue;
                if (match != null) return null;
                match = e;
            }
            return match;
        }

        private sealed class Item {
            internal Chat Chat;
            internal AutomationElement Button;
        }
        private static List<Item> ListItems(Chat main) {
            var root = AutomationElement.FromHandle(main.Handle);
            if (root == null || root.Current.ProcessId != main.Pid || !IsMain(main,root)) return new List<Item>();
            // Do not treat a chat history, search results, or a list of contacts as chat rows.
            var panels = root.FindAll(TreeScope.Descendants,ByClass("MainChatPanel"));
            AutomationElement list = null;
            if (panels.Count == 1) {
                var candidates = panels[0].FindAll(TreeScope.Children, ByType(ControlType.List));
                if (candidates.Count == 1) list = candidates[0];
            }
            if (list == null) {
                // Same structure with native accessibility class names elided.
                var search = root.FindFirst(TreeScope.Descendants,new AndCondition(
                    ByType(ControlType.Edit),ByName("トークルームとメッセージ検索")));
                var node = search;
                for (int i=0;node!=null && i<4 && !Automation.Compare(node,root);i++) {
                    node = TreeWalker.ControlViewWalker.GetParent(node);
                    if (node == null) break;
                    var candidates = node.FindAll(TreeScope.Children,ByType(ControlType.List));
                    if (candidates.Count==1 && node.FindFirst(TreeScope.Descendants,ByName("トークを並べ替える"))!=null) {
                        list=candidates[0]; break;
                    }
                }
            }
            var result = new List<Item>();
            if (list == null) return result;
            foreach (AutomationElement button in list.FindAll(TreeScope.Children,ByType(ControlType.Button))) {
                try {
                    if (button.Current.ProcessId!=main.Pid || !button.Current.IsEnabled) continue;
                    // Qt exposes one accessible label including the snippet. Keep only its title.
                    var label = button.Current.Name ?? "";
                    int stop = label.IndexOf(", ",StringComparison.Ordinal);
                    string title = (stop<0 ? label : label.Substring(0,stop)).Trim();
                    if (title.Length==0 || title.Length>250 || title.Any(Char.IsControl)) continue;
                    var chat = new Chat(IntPtr.Zero,main.Pid,main.Started,title);
                    chat.Source = main.Handle;
                    chat.RowId = button.GetRuntimeId();
                    result.Add(new Item { Chat=chat, Button=button });
                } catch (ElementNotAvailableException) { }
            }
            return result;
        }

        internal int WindowsSeen, RowCount, SeparateCount;
        internal string Diagnostics {
            get {
                return Running ? "LINEのトーク一覧に" + RowCount + "件、別のウィンドウに" + SeparateCount + "件表示されています。" +
                    (Unrecognized>0 ? " トークとして確認できないウィンドウが" + Unrecognized + "件あります。" : "") : "Windows版LINEが見つかりません。";
            }
        }
        internal Chat[] Scan() {
            var windows = NativeWindows();
            WindowsSeen=windows.Length;
            var separate = new List<Chat>();
            var entries = new List<Chat>();
            foreach (var c in windows) {
                try {
                    var root = AutomationElement.FromHandle(c.Handle);
                    if (root == null || root.Current.ProcessId != c.Pid) { Unrecognized++; continue; }
                    if (IsMain(c,root)) {
                        entries.AddRange(ListItems(c).Select(i=>i.Chat));
                    } else if (CorrectClass(root,"ChatWindow") || FindComposer(root,c.Pid)!=null) {
                        separate.Add(c);
                    } else Unrecognized++;
                } catch { Unrecognized++; }
            }
            SeparateCount=separate.Count;
            RowCount=entries.Count;
            // No merging across different LINE processes. An opened chat takes
            // precedence over its list entry. Ambiguous duplicate rows stay disabled.
            var result = new List<Chat>(separate);
            foreach (var c in entries) {
                var hits=separate.Where(s=>s.Pid==c.Pid && s.Name==c.Name).ToArray();
                if (hits.Length==1 && entries.Count(s=>s.Pid==c.Pid && s.Name==c.Name)==1) hits[0].Link(c);
                else result.Add(c);
            }
            return result.ToArray();
        }
        internal Chat Capture(IntPtr foreground) {
            var c = NativeWindows().SingleOrDefault(w=>w.Handle==foreground);
            if (c==null) throw new InvalidOperationException("追加したいトークのウィンドウをクリックしてから、F8キーを押してください。");
            CheckWindow(c);
            var root=AutomationElement.FromHandle(c.Handle);
            if (root==null || IsMain(c,root))
                throw new InvalidOperationException("LINEのメイン画面が選ばれています。トーク画面上部で「別のウィンドウで開く」を選んでください。");
            // The actual editable field is still validated again before scheduling.
            GetEditor(c);
            return c;
        }
        private static void Invoke(AutomationElement e) {
            object action;
            if (!e.Current.IsEnabled || !e.TryGetCurrentPattern(InvokePattern.Pattern,out action))
                throw new InvalidOperationException("このトークを自動で開けませんでした。LINEで「別のウィンドウで開く」を選び、タイマーでF5キーを押してください。");
            ((InvokePattern)action).Invoke();
        }
        private Chat OpenMatch(Chat c) {
            var matches=NativeWindows().Where(w=>w.Pid==c.Pid && w.Started==c.Started &&
                w.Handle!=c.Source && w.Name==c.Name).ToArray();
            if (matches.Length>1) throw new InvalidOperationException("同名のトークが複数あります。");
            if (matches.Length==0) return null;
            var root=ChatRoot(matches[0].Handle,c.Pid);
            if (root==null || IsMain(matches[0],root)) return null;
            if (!CorrectClass(root,"ChatWindow") && FindComposer(root,c.Pid)==null) return null;
            return matches[0].Link(c);
        }
        // Only before review, after the user has agreed to reopen the named chat.
        internal static Chat ResolveClosed(Chat old, Chat[] current) {
            var matches=current.Where(x=>x.Name==old.Name).ToArray();
            if (matches.Length!=1 || matches[0].Pid!=old.Pid || matches[0].Started!=old.Started ||
                (old.RowId!=null && !old.SameRow(matches[0])))
                throw new InvalidOperationException("元のトークを特定できません。一覧を更新し、送信先を選び直してください。");
            return matches[0];
        }
        internal Chat Open(Chat c) {
            if (c.IsOpen) { CheckWindow(c); return c; }
            var main=NativeWindows().SingleOrDefault(w=>w.Handle==c.Source && w.Pid==c.Pid && w.Started==c.Started);
            if (main==null) throw new InvalidOperationException("LINEの画面が変わりました。一覧を更新してください。");
            CheckWindow(main);
            var rows=ListItems(main).Where(r=>r.Chat.Name==c.Name).ToArray();
            if (rows.Length!=1 || !c.Same(rows[0].Chat))
                throw new InvalidOperationException("トーク一覧が変わりました。更新して相手を確認してください。");
            var already=OpenMatch(c);
            if (already!=null) return already;
            Invoke(rows[0].Button);
            bool invoked=false;
            var sw=Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds<4000) {
                Thread.Sleep(120);
                var hit=OpenMatch(c);
                if (hit!=null) return hit;
                if (invoked || sw.ElapsedMilliseconds<300) continue;
                var root=AutomationElement.FromHandle(main.Handle);
                if (root==null || root.Current.ProcessId!=c.Pid) break;
                var buttons=root.FindAll(TreeScope.Descendants,
                    new AndCondition(ByType(ControlType.Button),ByName("別のウィンドウで開く")));
                if (buttons.Count!=1) continue;
                var bar=TreeWalker.ControlViewWalker.GetParent(buttons[0]);
                if (bar==null || bar.Current.ProcessId!=c.Pid) continue;
                var names=bar.FindAll(TreeScope.Children,new AndCondition(ByType(ControlType.Button),ByName(c.Name)));
                if (names.Count!=1) continue;
                Invoke(buttons[0]); invoked=true;
            }
            throw new InvalidOperationException("開いたトークの名前を確認できません。LINEで「別のウィンドウで開く」を選び、タイマーでF5キーを押してください。");
        }
    }
}
