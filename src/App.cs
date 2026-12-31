using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;

namespace LineTimer {
    internal sealed partial class MainScreen {
        [DllImport("kernel32.dll")]
        private static extern uint SetThreadExecutionState(uint flags);
        private sealed class Row {
            internal Chat Chat;
            internal CheckBox Box;
            internal TextBlock Detail;
            internal string Custom;
            internal bool Selected { get { return Box.IsChecked == true; } }
            internal bool Closed;
            internal string ModeBeforeClose { get { return (Chat.IsOpen ? "表示中" : "未表示") + (Custom == null ? "" : "・個別"); } }
            internal string Mode { get { return Closed ? "閉じています" + (Custom==null ? "" : "・個別") : ModeBeforeClose; } }
            public override string ToString() { return Chat.Name + "（個別）"; }
        }
        private readonly List<Row> rows = new List<Row>();
        private readonly Window win;
        private readonly DispatcherTimer clock = new DispatcherTimer();
        private readonly Brush accent, muted, warn = Brushes.Black;
        private readonly TextBox target, body;
        private readonly ComboBox recipient;
        private string common = String.Empty;
        private string phase = "";
        private bool editing, busy, syncing, refreshed, reviewing, sleepFailed;
        private DateTime due;
        private Plan[] pending;
        private CancellationTokenSource cancel;
        private Row SelectedRow { get { return recipient.SelectedItem as Row; } }
        private T Get<T>(string name) where T:FrameworkElement { return (T)win.FindName(name); }
        private Button Btn(string name) { return Get<Button>(name); }
        private TextBlock Label(string name) { return Get<TextBlock>(name); }
        private void Visible(string name, bool on) { Get<FrameworkElement>(name).Visibility = on ? Visibility.Visible : Visibility.Collapsed; }
        private void Later(Action action) { win.Dispatcher.BeginInvoke(action); }

        internal static Window CreateWindow() {
            // Draw selected text over its highlight, including on older WPF compatibility defaults.
            AppContext.SetSwitch("Switch.System.Windows.Controls.Text.UseAdornerForTextboxSelectionRendering",false);
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("Main.xaml"))
                return (Window)XamlReader.Load(s);
        }
        internal MainScreen(Window window, bool startup) {
            win = window;
            win.Width = Math.Min(win.Width,SystemParameters.WorkArea.Width);
            win.Height = Math.Min(win.Height,SystemParameters.WorkArea.Height);
            accent = (Brush)win.Resources["brand"]; muted = (Brush)win.Resources["muted"];
            target = Get<TextBox>("Target"); body = Get<TextBox>("Body"); recipient = Get<ComboBox>("Recipient");
            InstallActions();
            target.Text = Clock.Show(Clock.InitialTarget(Clock.Now));
            Btn("Soon").Click += delegate { target.Text = Clock.Show(Clock.Now.AddMinutes(2)); };
            Btn("Reload").Click += async delegate { await Scan(); };
            Btn("Sync").Click += async delegate { await SyncClock(); };
            Btn("Check").Click += async delegate { if (await ConnectSelected() && Snapshot()) await Run(true); };
            Btn("Review").Click += async delegate { if (await ConnectSelected() && Snapshot()) Review(); };
            Btn("Back").Click += delegate { EndReview(); };
            Btn("Arm").Click += async delegate {
                if (!reviewing || Get<CheckBox>("Agree").IsChecked != true) return;
                EndReview();
                await Run(false);
            };
            Btn("Stop").Click += delegate {
                if (cancel == null) return;
                Btn("Stop").IsEnabled = false;
                cancel.Cancel();
                Status("停止中","送信したメッセージはこのアプリから取り消せません。");
            };
            Btn("Reset").Click += delegate {
                if (SelectedRow == null) return;
                SelectedRow.Custom = null;
                SetRowStatus(SelectedRow,SelectedRow.Mode);
                LoadMessage();
            };
            recipient.SelectionChanged += delegate { if (!editing) LoadMessage(); };
            body.TextChanged += delegate {
                if (editing) return;
                if (!busy && Label("State").Text == "入力内容を確認")
                    Status("未予約","入力が終わったら「予約内容を確認」を押してください。");
                if (SelectedRow == null) common = body.Text;
                else { SelectedRow.Custom = body.Text; SetRowStatus(SelectedRow,SelectedRow.Mode); }
                MessageCaption();
            };
            Selection();
            UpdateTime();
            clock.Interval = TimeSpan.FromMilliseconds(150);
            clock.Tick += delegate { UpdateTime(); };
            win.Closing += (s,e) => {
                if (cancel != null) {
                    e.Cancel = true;
                    Status("処理中","「" + Btn("Stop").Content + "」を押してから、このウィンドウを閉じてください。",true);
                }
            };
            win.Closed += delegate { clock.Stop(); };
            if (startup) win.Loaded += async delegate {
                clock.Start();
                var ntp = SyncClock();
                await Scan();
                await ntp;
            };
        }
        private void Status(string title, string info, bool warning=false) {
            Label("State").Text = title;
            Label("State").FontWeight = warning ? FontWeights.Bold : FontWeights.Normal;
            Label("State").Foreground = warning ? warn : accent;
            Label("Info").Text = info;
        }
        private async Task SyncClock() {
            if (syncing) return;
            syncing = true; Btn("Sync").IsEnabled = false;
            try { await Task.Run((Action)TimeSource.Sync); }
            finally { syncing = false; Btn("Sync").IsEnabled = !busy; }
            UpdateTime();
        }
        private void UpdateTime() {
            DateTime now = Clock.Now;
            Label("Now").Text = Clock.Show(now);
            CheckVisibleRows(now);
            Label("TimeStatus").Text = syncing ? "日本標準時と同期中…" : TimeSource.Status;
            Label("TimeStatus").FontWeight = TimeSource.Synced ? FontWeights.Normal : FontWeights.Bold;
            if (reviewing) Label("ReviewClock").Text = TimeSource.Status +
                (TimeSource.Synced ? "。通信状況によっては、届くまでに時間がかかります。" : "。Windowsの時刻が正しいことを確認してください。");
            DateTime d;
            try { d = busy && cancel != null ? due : Clock.Parse(target.Text); }
            catch { Label("Countdown").Text = "--:--:--"; return; }
            TimeSpan left = d - now;
            Label("Countdown").Text = Clock.Remaining(left);
            if (phase == "予約中" && !refreshed && left.TotalSeconds <= 45 && left.TotalSeconds >= 18) {
                refreshed = true;
                AutoSync();
            }
        }
        private async void AutoSync() { await SyncClock(); }
        private void Lock(bool locked, bool checking=false) {
            busy = locked;
            foreach (string s in new[]{"Soon","Target","Chats","Reload","Body","Recipient","Check","Review",
                "Open","Capture","Clear","Filter","OpenMenu","CaptureMenu","ClearMenu","ReviewMenu","CheckMenu","RefreshMenu"})
                Get<FrameworkElement>(s).IsEnabled = !locked;
            Get<MenuItem>("StopMenu").IsEnabled = locked && cancel != null;
            Btn("Reset").IsEnabled = !locked && SelectedRow != null && SelectedRow.Custom != null;
            Btn("Sync").IsEnabled = !locked && !syncing;
            Visible("Review",!locked);
            Visible("Stop",locked && cancel != null);
            Btn("Stop").IsEnabled = true;
            Btn("Stop").Content = checking ? "確認を中止" : "予約を取り消す";
        }
        private async Task Scan() {
            if (busy) return;
            Lock(true); Status("一覧を更新中","LINEのトーク一覧と、別のウィンドウで開いているトークを確認しています。");
            var app = new LineWindow();
            try {
                var chats = await Task.Run(() => app.Scan());
                Populate(chats,app.Running,app.Unrecognized);
                Label("Diagnostics").Text = app.Diagnostics;
                Status("未予約",chats.Length==0 ? "LINEで「トーク」タブを開き、タイマーでF5キーを押してください。開いているトークは「送信先を追加」からも選べます。" :
                    "送信先を選んで「トークを開く」を押してください。初めて使うときは、自分の「Keepメモ」でお試しください。");
            } catch (Exception) {
                Populate(new Chat[0],true,1);
                Status("一覧を取得できません","LINEとタイマーを終了し、どちらも管理者権限を使わずに起動してください。",true);
            } finally { Lock(false); }
        }
        internal void Populate(Chat[] chats, bool running, int unknown) {
            var old = rows.ToArray(); rows.Clear();
            var panel = Get<StackPanel>("Chats"); panel.Children.Clear();
            Visible("Empty",chats.Length == 0);
            Label("EmptyTitle").Text = !running ? "Windows版LINEが見つかりません" :
                unknown > 0 ? "一覧を取得できません" : "トークが見つかりません";
            Label("EmptyText").Text = !running ? "LINEにログインし、「一覧を更新」を押してください。" :
                "LINEのトーク画面上部で「別のウィンドウで開く」を選び、タイマーで「一覧を更新」を押してください。";
            foreach (Chat chat in chats) {
                bool duplicate = chats.Count(c => c.Name == chat.Name) > 1;
                Row prev = old.FirstOrDefault(x => x.Chat.Same(chat));
                if (prev==null && !duplicate && old.Count(x=>x.Chat.Name==chat.Name)==1)
                    prev=old.FirstOrDefault(x=>x.Chat.SameRow(chat));
                var row = new Row { Chat = chat, Custom = prev == null ? null : prev.Custom };
                var label = new TextBlock { Text = chat.Name, FontSize = 13, VerticalAlignment=VerticalAlignment.Center,
                    TextTrimming=TextTrimming.CharacterEllipsis, ToolTip = chat.Name };
                row.Detail = new TextBlock { Foreground = muted, FontSize=12, TextWrapping=TextWrapping.Wrap,
                    Width=94,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(4,0,0,0) };
                var stack = new DockPanel { Margin=new Thickness(5,0,0,0) };
                DockPanel.SetDock(row.Detail,Dock.Right);
                stack.Children.Add(row.Detail); stack.Children.Add(label);
                row.Box = new CheckBox { Content=stack, IsEnabled=!duplicate,
                    IsChecked=!duplicate && prev != null && prev.Selected, HorizontalContentAlignment=HorizontalAlignment.Stretch,
                    VerticalContentAlignment=VerticalAlignment.Center, Padding=new Thickness(2,5,0,5), Margin=new Thickness(6,0,0,0) };
                System.Windows.Automation.AutomationProperties.SetName(row.Box, chat.Name);
                row.Box.Checked += delegate { Selection(); };
                row.Box.Unchecked += delegate { Selection(); };
                rows.Add(row);
                SetRowStatus(row, duplicate ? "同名のため選択できません" : row.Mode, duplicate);
                panel.Children.Add(new Border { BorderThickness = new Thickness(0,0,0,1), BorderBrush = Brushes.White, Child = row.Box });
            }
            Selection();
        }
        private void SetRowStatus(Row r,string detail,bool warning=false) {
            r.Detail.Text = detail;
            r.Detail.FontWeight = warning ? FontWeights.Bold : FontWeights.Normal;
            r.Detail.Foreground = warning ? warn : r.Selected ? accent : muted;
        }
        private void Selection() {
            if (!busy && Label("State").Text == "入力内容を確認")
                Status("未予約","LINEの送信方法を「Enter」に設定してください。");
            var selected = rows.Where(r => r.Selected).ToArray();
            Label("Count").Text = rows.Count + "件中" + selected.Length + "件を選択";
            FilterRows();
            var keep = SelectedRow;
            editing = true;
            recipient.Items.Clear(); recipient.Items.Add("共通のメッセージ");
            foreach (var r in selected) recipient.Items.Add(r);
            recipient.SelectedIndex = Math.Max(0,Array.IndexOf(selected,keep)+1);
            editing = false;
            LoadMessage();
        }
        private void LoadMessage() {
            editing = true;
            body.Text = SelectedRow == null ? common : SelectedRow.Custom ?? common;
            editing = false;
            MessageCaption();
        }
        private void MessageCaption() {
            Label("Length").Text = Plan.Normalize(body.Text).Length + " / 5,000";
            bool personal = SelectedRow != null && SelectedRow.Custom != null;
            Btn("Reset").IsEnabled = personal && !busy;
            Label("Mode").Text = SelectedRow == null ? "個別に編集した相手を除き、全員にこの内容を送ります。" :
                                personal ? "この相手だけに送るメッセージです。" : "ここで編集した内容は、この相手だけに送ります。";
        }
        private bool Snapshot() {
            if (busy || reviewing) return false;
            try {
                due = Clock.Parse(target.Text);
                pending = rows.Where(r => r.Selected).Select(r=>new Plan(r.Chat,r.Custom ?? common)).ToArray();
                Plan.Validate(pending,due,Clock.Now);
                return true;
            } catch (Exception e) { Status("入力内容を確認",Batch.Explain(e),true); return false; }
        }
        private void EndReview() {
            reviewing = false; Visible("Confirmation",false); Get<DockPanel>("Home").IsEnabled = true;
        }
        private void Review() {
            var preview = Get<StackPanel>("Preview");
            preview.Children.Clear();
            foreach (var p in pending) {
                var content = new StackPanel();
                content.Children.Add(new TextBlock { Text=p.Chat.Name, FontWeight=FontWeights.Bold, Foreground=accent,
                    TextWrapping=TextWrapping.Wrap, FontSize=13 });
                content.Children.Add(new TextBlock { Text=p.Text, TextWrapping=TextWrapping.Wrap, Margin=new Thickness(0,5,0,0) });
                preview.Children.Add(new Border { Child=content, BorderBrush=Brushes.Black,
                    BorderThickness=new Thickness(0,0,0,1), Padding=new Thickness(8) });
            }
            Label("Summary").Text = Clock.Show(due) + "（日本時間）　送信先 " + pending.Length + "件";
            Get<CheckBox>("Agree").IsChecked = false;
            reviewing = true; Get<DockPanel>("Home").IsEnabled = false; Visible("Confirmation",true);
            Get<ScrollViewer>("ReviewScroll").ScrollToTop(); UpdateTime(); Btn("Back").Focus();
        }
        private void Stage(string text) {
            phase = text;
            if (text == "予約中") {
                win.Activate();
                if (sleepFailed) { Status(text,"自動スリープを防止できませんでした。送信が終わるまでPCをスリープさせないでください。",true); return; }
            }
            Status(text, text == "予約中" ? "送信が終わるまで、LINEのトークを操作しないでください。" +
                ((due - Clock.Now).TotalSeconds >= 45 ? "送信の約45秒前に、もう一度時刻を同期します。" : "") :
                text == "送信処理中" ? "LINEの送信処理が終わるまでお待ちください。" : "LINEの入力欄を操作せずにお待ちください。");
        }
        private async Task Run(bool test) {
            if (busy) return;
            var jobs = pending;
            refreshed = false; sleepFailed = false;
            bool keepAwake = !test && Get<CheckBox>("Awake").IsChecked == true;
            cancel = new CancellationTokenSource();
            var token = cancel.Token;
            Lock(true,test);
            var map = rows.Where(r=>r.Selected).ToDictionary(r=>r.Chat);
            foreach (var row in map.Values) SetRowStatus(row,"確認待ち");
            try {
                if (syncing) Status("時刻を確認中","NICTの応答を待っています。");
                while (syncing) await Task.Delay(50);
                var batch = new Batch(new LineWindow(), () => Clock.Now,
                    (p,s)=>Later(()=>SetRowStatus(map[p.Chat],s,!(s=="確認済み" || s=="送信待ち" || s=="下書き作成済み" || s.StartsWith("送信操作済み")))),
                    s=>Later(()=>Stage(s)));
                var result = await Task.Factory.StartNew(() => {
                    // Thread-local idle sleep request. No change to lock or power policy.
                    if (keepAwake) sleepFailed = SetThreadExecutionState(0x80000001u) == 0;
                    try { return batch.Run(jobs,due,test,token); }
                    finally { if (keepAwake && !sleepFailed) SetThreadExecutionState(0x80000000u); }
                },
                    CancellationToken.None,TaskCreationOptions.LongRunning,TaskScheduler.Default);
                foreach (var r in map.Values)
                    if (new[]{"確認待ち","下書き作成済み","送信待ち"}.Contains(r.Detail.Text))
                        SetRowStatus(r,"未送信",true);
                bool warnResult = !result.Ready || result.Cancelled || (!test && (result.Skipped > 0 || result.Uncertain > 0));
                string title = result.Cancelled ? "取り消しました" : test ? "確認終了（未予約）" : result.Ready ? "処理終了" : "未予約";
                Status(title, result.Cancelled && test ? "送信も下書きの変更もしていません。" : result.Summary(test),warnResult);
                if (result.Requested > 0) {
                    foreach (var r in map.Values) r.Box.IsChecked = false;
                }
            } catch (Exception e) {
                Status("処理を停止しました",Batch.Explain(e) + " LINEの状態を確認してください。",true);
            } finally {
                phase = ""; cancel.Dispose(); cancel = null;
                Lock(false);
                if (!test) win.Activate();
            }
        }
    }

    internal static class Program {
        [STAThread]
        static void Main() {
            bool isFirst;
            using (var single = new Mutex(true,@"Local\AkeomeTimer_2027_Desktop",out isFirst)) {
                if (!isFirst) { MessageBox.Show("LINE送信タイマーはすでに起動しています。旧版をお使いの場合は、先に終了してください。"); return; }
                var app = new Application();
                var window = MainScreen.CreateWindow();
                new MainScreen(window,true);
                app.Run(window);
            }
        }
    }
}
