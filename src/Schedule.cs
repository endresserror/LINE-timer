using System;
using System.Globalization;
using System.Linq;
using System.Threading;

// All calendar values in this program are Japanese wall time (UTC+09:00).
namespace LineTimer {
    internal static class Clock {
        internal static DateTime Jst(DateTime utc) {
            return DateTime.SpecifyKind(utc.AddHours(9), DateTimeKind.Unspecified);
        }
        internal static DateTime Now { get { return Jst(TimeSource.UtcNow); } }
        internal static DateTime InitialTarget(DateTime now) { return now.AddMinutes(10); }
        internal const string Format = "yyyy/MM/dd HH:mm:ss";
        internal static string Show(DateTime d) { return d.ToString(Format, CultureInfo.InvariantCulture); }
        internal static bool TryParse(string s, out DateTime d) {
            return DateTime.TryParseExact(s.Trim(), Format, CultureInfo.InvariantCulture, DateTimeStyles.None, out d);
        }
        internal static DateTime Parse(string s) {
            DateTime d;
            if (!TryParse(s, out d))
                throw new ArgumentException("送信日時は「年/月/日 時:分:秒」の形式で入力してください（例 2028/04/15 18:30:00）。");
            return d;
        }
        internal static string Remaining(TimeSpan time) {
            time = TimeSpan.FromSeconds(Math.Max(0, Math.Ceiling(time.TotalSeconds)));
            return (time.Days > 0 ? time.Days + "日 " : "") + time.ToString(@"hh\:mm\:ss");
        }
    }

    internal sealed class Plan {
        internal readonly Chat Chat;
        internal readonly string Text;
        internal Plan(Chat chat, string text) {
            Chat = chat;
            Text = Normalize(text);
        }
        internal static string Normalize(string text) {
            return text.Replace("\r\n", "\n").Replace('\r','\n');
        }
        internal static void Validate(Plan[] jobs, DateTime target, DateTime now) {
            if (jobs.Length == 0) throw new ArgumentException("送信先を1件以上選んでください。");
            if (jobs.Any(p=>!p.Chat.IsOpen)) throw new ArgumentException("「トークを開く」を押して、選択したトークを開いてください。");
            if (target <= now) throw new ArgumentException("送信日時には、現在より後の日時を指定してください。");
            if (jobs.Select(x => x.Chat.Handle).Distinct().Count() != jobs.Length ||
                jobs.Select(x => x.Chat.Name).Distinct(StringComparer.Ordinal).Count() != jobs.Length)
                throw new ArgumentException("同じ名前のトークが複数あります。LINEで表示名を変更してから、一覧を更新してください。");
            foreach (Plan p in jobs) {
                if (String.IsNullOrWhiteSpace(p.Text))
                    throw new ArgumentException("「" + p.Chat.Name + "」に送るメッセージを入力してください。");
                if (p.Text.Length > 5000 || p.Text.Contains('\0'))
                    throw new ArgumentException("「" + p.Chat.Name + "」のメッセージは5,000文字以内で入力してください。使用できない文字が含まれていないかも確認してください。");
            }
        }
    }
    internal interface IDispatchWarmup {
        void WarmUp(Plan p);
    }
    internal interface IChat {
        void Inspect(Plan p);
        void Draft(Plan p, CancellationToken token);
        void Post(Plan p, Action gate);
        bool IsEmpty(Plan p);
    }
    internal sealed class Outcome {
        internal int Requested, Cleared, Skipped, Uncertain;
        internal bool Ready, Cancelled, Past;
        internal string Failure;
        internal void Fail(Plan p, string reason) {
            if (Failure==null) Failure="「"+p.Chat.Name+"」"+reason;
        }
        internal string Summary(bool test) {
            if (!Cancelled && !Ready && Failure!=null)
                return (test ? "確認できません。" : "予約できません。") + Failure;
            if (test) return Ready ? "すべての入力欄を確認しました。まだ予約していません。予約するには「予約内容を確認」を押してください。" :
                "入力欄を確認できないトークがあります。送信先一覧の「状態」をご確認ください。";
            string totals = "送信操作済み " + Cleared + "件、要確認 " + Uncertain + "件、未送信 " + Skipped + "件";
            if (Cancelled) return "処理を中止しました。" + totals + "。作成した下書きはLINEに残ります。";
            if (Past) return "準備中に送信時刻を過ぎたため、予約できませんでした。LINEに残った下書きを確認してください。";
            if (!Ready) return "予約できませんでした。送信先一覧の「状態」と、LINEに残った下書きを確認してください。";
            return totals + "。各トークで送信できたか、LINEで確認してください。";
        }
    }

    // A single-use, in-memory batch. No persisted or automatic retry path.
    internal sealed class Batch {
        private readonly IChat app;
        private readonly Func<DateTime> now;
        private readonly Action<Plan,string> report;
        private readonly Action<string> stage;
        private int started;
        internal Batch(IChat app, Func<DateTime> now, Action<Plan,string> report, Action<string> stage) {
            this.app = app; this.now = now; this.report = report; this.stage = stage;
        }
        internal static string Explain(Exception e) {
            if (e is InvalidOperationException || e is ArgumentException) return e.Message;
            return "入力欄を確認できません。トークを開き直してから、一覧を更新してください。";
        }
        internal static void Gate(DateTime target, DateTime current, CancellationToken token) {
            token.ThrowIfCancellationRequested();
            if (current < target || (current - target).TotalSeconds > 10)
                throw new InvalidOperationException("送信時刻の前か、指定時刻から10秒を超えています。");
        }

        internal Outcome Run(Plan[] jobs, DateTime target, bool test, CancellationToken token) {
            if (Interlocked.Exchange(ref started, 1) != 0) throw new InvalidOperationException("実行済みです。");
            Plan.Validate(jobs, target, now());
            var result = new Outcome { Skipped = jobs.Length };
            ReservationMonitor monitor = null;
            bool ok = true;
            try {
                stage("入力欄を確認中");
                foreach (var p in jobs) {
                    token.ThrowIfCancellationRequested();
                    try {
                        app.Inspect(p);
                        report(p,"確認済み");
                    } catch (Exception e) {
                        DiagnosticLog.Record(LogStep.Input,e);
                        ok = false;
                        result.Fail(p,Explain(e));
                        report(p,Explain(e));
                    }
                }
                if (test || !ok) { result.Ready = ok; return result; }
                stage("下書きを準備中");
                foreach (var p in jobs) {
                    token.ThrowIfCancellationRequested();
                    if (target <= now()) { result.Past = true; return result; }
                    try {
                        app.Draft(p,token);
                        report(p,"下書き作成済み");
                    } catch (OperationCanceledException) { throw; }
                    catch (Exception e) {
                        DiagnosticLog.Record(LogStep.Draft,e);
                        result.Fail(p,Explain(e)); report(p,Explain(e)); return result;
                    }
                }
                token.ThrowIfCancellationRequested();
                if (target <= now()) { result.Past = true; return result; }
                result.Ready = true;
                stage("予約中");
                foreach (var p in jobs) report(p,"送信待ち");
                // Allocate the batch log and prepare the gate before the deadline.
                var elapsed = new long?[jobs.Length];
                var errors = new Exception[jobs.Length];
                var posted = new string[jobs.Length];
                Action guard = () => Gate(target,now(),token);
                System.Runtime.CompilerServices.RuntimeHelpers.PrepareDelegate(guard);
                System.Runtime.CompilerServices.RuntimeHelpers.PrepareMethod(
                    typeof(Batch).GetMethod("Gate", System.Reflection.BindingFlags.NonPublic |
                        System.Reflection.BindingFlags.Static).MethodHandle);
                var warm = app as IDispatchWarmup;
                var source = app as IReservationMonitor;
                if (source != null) monitor = new ReservationMonitor(source,jobs,report);
                bool warmed = false;
                while (true) {
                    token.ThrowIfCancellationRequested();
                    double ms = (target - now()).TotalMilliseconds;
                    if (ms <= 0) break;
                    if (ms > 4500 && monitor != null) monitor.Tick(ms);
                    if (!warmed && ms <= 4500 && ms > 1200) {
                        warmed = true;
                        // Wake up the cached accessibility providers before the deadline.
                        for (int i=0; i<jobs.Length; i++) {
                            if ((target - now()).TotalMilliseconds < 1000) break;
                            token.ThrowIfCancellationRequested();
                            string warning = null;
                            try {
                                if (warm != null) warm.WarmUp(jobs[i]);
                                else app.IsEmpty(jobs[i]);
                            } catch (Exception e) {
                                DiagnosticLog.Record(LogStep.WarmUp,e);
                                warning = Explain(e);
                            }
                            if (monitor != null) monitor.Update(i,warning);
                        }
                        continue;
                    }
                    // Let the OS schedule other work until the final timer quantum.
                    if (ms > 22) token.WaitHandle.WaitOne((int)Math.Min(250, ms - 20));
                    else Thread.SpinWait(80);
                }
                // No UI dispatches, formatting, or logging between recipients.
                // The timestamp is taken after the key pair, as in earlier builds.
                monitor = null; // The dispatch loop now owns all final row statuses.
                try {
                    for (int i=0; i<jobs.Length; i++) {
                        token.ThrowIfCancellationRequested();
                        try {
                            guard();
                            app.Post(jobs[i],guard);
                            elapsed[i] = (now()-target).Ticks;
                            result.Requested++;
                            result.Skipped--;
                        } catch (OperationCanceledException) { throw; }
                        catch (Exception e) { errors[i] = e; }
                    }
                } finally {
                    stage("送信処理中");
                    // Interrupted requests stay uncertain, never marked unsent.
                    for (int i=0; i<jobs.Length; i++) {
                        if (elapsed[i].HasValue) {
                            double ms = elapsed[i].Value / (double)TimeSpan.TicksPerMillisecond;
                            posted[i] = " +" + ms.ToString("0.00",CultureInfo.InvariantCulture) + " ms";
                            report(jobs[i],"要確認\n" + posted[i]);
                        } else if (errors[i]!=null) {
                            DiagnosticLog.Record(LogStep.Post,errors[i]);
                            report(jobs[i],"未送信　" + Explain(errors[i]));
                        }
                        else report(jobs[i],"未送信");
                    }
                }
                for (int k=0; k<jobs.Length; k++) {
                    if (posted[k] == null) continue;
                    var p = jobs[k];
                    // An empty editor only indicates that LINE cleared its local draft.
                    bool empty = false;
                    try {
                        for (int i = 0; i < 6; i++) {
                            if (token.WaitHandle.WaitOne(100)) break;
                            if (app.IsEmpty(p)) { empty = true; break; }
                        }
                    } catch (Exception e) {
                        // Unknown after Enter: never post again.
                        DiagnosticLog.Record(LogStep.Verify,e);
                    }
                    if (empty) { result.Cleared++; report(p,"送信操作済み\n" + posted[k]); }
                    else { result.Uncertain++; report(p,"要確認\n" + posted[k]); }
                }
                result.Cancelled = token.IsCancellationRequested;
            } catch (OperationCanceledException) {
                result.Cancelled = true;
                result.Uncertain = result.Requested - result.Cleared;
            } finally {
                if (monitor != null) monitor.ClearWarnings();
            }
            return result;
        }
    }
}
