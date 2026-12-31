using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Threading;

namespace LineTimer {
    internal sealed partial class LineWindow : IReservationMonitor {
        internal Chat[] ScannedWindows { get; private set; }

        // Compare native identities before doing a more expensive UI Automation scan.
        // A different z-order alone is not a change.
        internal bool WindowsChanged(LineWindow previous) {
            var windows = NativeWindows();
            return previous == null || Running != previous.Running ||
                windows.Length != previous.ScannedWindows.Length ||
                windows.Any(c => !previous.ScannedWindows.Any(c.Same));
        }

        internal sealed class InputState {
            internal string Description;
            internal bool Warning;
            internal int[] EditorId;
            internal int DraftHash;

            internal string ChangeSince(InputState previous) {
                if (previous == null || EditorId == null) return "";
                if (previous.EditorId == null) return "入力欄を再検出";
                if (!EditorId.SequenceEqual(previous.EditorId)) return "入力欄変更";
                return DraftHash != previous.DraftHash ? "下書き変更" : "";
            }
        }
        internal static InputState ReadInput(Plan plan) {
            try {
                var editor = GetEditor(plan.Chat);
                string draft = editor.Read();
                bool other = draft.Length > 0 && draft != plan.Text;
                return new InputState {
                    EditorId = editor.Area.GetRuntimeId(),
                    // For change notifications only. Sending always compares the full text.
                    DraftHash = draft.GetHashCode(),
                    Description = draft.Length == 0 ? "入力欄は空です" : other ? "別の下書きあり" : "本文と一致",
                    Warning = other
                };
            } catch (Exception e) {
                DiagnosticLog.Record(LogStep.Input,e);
                return new InputState { Description = InputProblem(plan.Chat), Warning = true };
            }
        }
        public string CheckReservation(Plan p) {
            // Resolve the editor again for comparison only. Never replace the
            // original editor or follow a reopened chat during a reservation.
            var original = prepared[p];
            try {
                Editor current = GetEditor(p.Chat);
                original.Recheck = !Automation.Compare(original.Area, current.Area);
                if (original.Recheck) return "入力欄が変わりました";
                string draft = current.Read();
                if (draft.Length == 0) return "下書きが空です";
                return draft == p.Text ? null : "下書きが変わりました";
            } catch (Exception e) {
                DiagnosticLog.Record(LogStep.Reservation,e);
                original.Recheck = true;
                return InputProblem(p.Chat);
            }
        }
        private static string InputProblem(Chat chat) {
            switch (Probe(chat)) {
                case State.Missing: return "トークが閉じています";
                case State.Changed: return "トーク名が変わりました";
                case State.Minimized: return "最小化されています";
                case State.Blocked: return "ダイアログを閉じてください";
                default: return "入力欄を確認できません";
            }
        }
    }

    internal sealed partial class MainScreen {
        private const int FullScanInterval = 12;
        private readonly DispatcherTimer watch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        private LineWindow lastScan;
        private string diagnosticDetails = "まだ一覧を更新していません。";
        private bool polling;
        private int watchRevision, inputCursor, ticksSinceScan;

        private void MonitorNotice(string message) {
            var note = Label("MonitorNotice");
            note.Text = message;
            note.ToolTip = message;
            Visible("MonitorNotice",message.Length > 0);
        }
        private void ApplyScan(LineWindow app, Chat[] chats, bool automatic) {
            ticksSinceScan = 0;
            diagnosticDetails = "最終確認　" + Clock.Show(Clock.Now) + "（日本時間）" +
                Environment.NewLine + Environment.NewLine + app.DiagnosticDetails;
            Label("Diagnostics").Text = app.Diagnostics;
            if (app.ScanFailed) {
                lastScan = null;
                MonitorNotice("一覧を取得できませんでした。前回の一覧を表示しています。「LINEの診断」を確認してください。");
                return;
            }
            bool recovering = lastScan == null;
            lastScan = app;
            // Do not lose a selected window merely because its composer is temporarily unavailable.
            var retained = rows.Where(r => (r.Selected || r.Custom != null) && r.Chat.IsOpen &&
                app.ScannedWindows.Any(r.Chat.Same) && !chats.Any(r.Chat.Same)).Select(r => r.Chat);
            chats = chats.Concat(retained).ToArray();
            if (automatic && !recovering && chats.Length != 0 && chats.Length == rows.Count) {
                var byName = rows.ToLookup(r => r.Chat.Name,StringComparer.Ordinal);
                if (chats.All(c => byName[c.Name].Any(r => !r.Closed && r.Chat.Same(c) &&
                    (c.RowId == null ? r.Chat.RowId == null : r.Chat.SameRow(c))))) return;
            }

            int before = rows.Count(r => r.Selected), saved = detached.Count;
            string notice = (from row in rows
                             from chat in chats
                             where chat.Name != row.Chat.Name && chat.SameLocation(row.Chat)
                             select "トーク名が「" + row.Chat.Name + "」から「" + chat.Name + "」に変わりました。")
                             .FirstOrDefault() ?? "";
            bool emptyChanged = (rows.Count == 0) != (chats.Length == 0);
            Populate(chats,app.Running,app.Unrecognized,automatic);
            if (!automatic || (emptyChanged && Label("State").Text == "未予約") || Label("State").Text == "一覧を取得できません")
                Status("未予約",chats.Length==0 ? "LINEで「トーク」タブを開いてください。開いているトークは「送信先を追加」からも選べます。" :
                    "送信先を選んで「トークを開く」を押してください。初めて使うときは、自分の「Keepメモ」でお試しください。");
            int removed = before - rows.Count(r => r.Selected);
            if (removed > 0) notice += "選択を" + removed + "件解除しました。";
            if (saved < detached.Count) notice += "本文は「編集対象」に退避しました。";
            MonitorNotice(notice);
        }

        // Only one idle poll at a time. Locking, reviewing and closing invalidate
        // outstanding results, even if the operation ends before the poll returns.
        private async Task WatchWindows() {
            if (polling || busy || reviewing || pickingDate) return;
            polling = true;
            int revision = watchRevision;
            try {
                var app = new LineWindow();
                var previous = lastScan;
                bool changed = await Task.Run(() => app.WindowsChanged(previous));
                if (revision != watchRevision) return;
                // Periodically re-read list-only titles and late-loading controls, too.
                if (changed || (app.Running && ++ticksSinceScan >= FullScanInterval)) {
                    var chats = await Task.Run(() => app.Scan());
                    if (revision != watchRevision) return;
                    ApplyScan(app,chats,true);
                    if (changed && app.Unrecognized > 0) ticksSinceScan = FullScanInterval - 1;
                }
                var selected = rows.Where(r => r.Selected && r.Chat.IsOpen && !r.Closed).ToArray();
                for (int i=0; i<Math.Min(3,selected.Length); i++) {
                    inputCursor %= selected.Length;
                    Row r = selected[inputCursor++];
                    if (!r.Selected) continue;
                    var plan = new Plan(r.Chat,r.Custom ?? common);
                    var state = await Task.Run(() => LineWindow.ReadInput(plan));
                    if (revision != watchRevision) return;
                    if (!r.Selected || Plan.Normalize(r.Custom ?? common) != plan.Text) continue;
                    string change = state.ChangeSince(r.Input);
                    r.Input = state;
                    r.Hint.Visibility = Visibility.Visible;
                    r.Hint.Text = change.Length > 0 ? change + "・" + state.Description : state.Description;
                    r.Hint.FontWeight = state.Warning ? FontWeights.Bold : FontWeights.Normal;
                    if ((change.Length > 0 || state.Warning) && r.Detail.Text == "確認済み") SetRowStatus(r,r.Mode);
                }
            } catch (Exception e) {
                if (revision == watchRevision) {
                    DiagnosticLog.Record(LogStep.Watch,e);
                    lastScan = null;
                    MonitorNotice("LINEの状態を確認できません。一覧を更新してください。");
                }
            } finally { polling = false; }
        }
    }
}
