using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

[assembly: System.Reflection.AssemblyTitle("LINE送信タイマー")]
[assembly: System.Reflection.AssemblyProduct("LINE送信タイマー")]
[assembly: System.Reflection.AssemblyVersion("2.5.0.0")]

namespace LineTimer {
    internal sealed partial class MainScreen {
        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr window,int id,uint flags,uint code);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr window,int id);
        internal static readonly string AppVersion = typeof(MainScreen).Assembly.GetName().Version.ToString(2);
        const int CaptureKey=708;
        private readonly DispatcherTimer timeout=new DispatcherTimer{Interval=TimeSpan.FromSeconds(30)};
        private HwndSource source;
        private bool capturing;
        private void Press(string name) {
            var b=Btn(name);
            if (b.IsEnabled && b.Visibility==Visibility.Visible)
                b.RaiseEvent(new RoutedEventArgs(Button.ClickEvent,b));
        }
        private void InstallActions() {
            foreach (string id in new[]{"Open","Capture","Clear","Check","Review","Stop","Help"})
                Get<MenuItem>(id+"Menu").Click += delegate { Press(id); };
            Get<MenuItem>("QuitMenu").Click += delegate { win.Close(); };
            Get<MenuItem>("RefreshMenu").Click += delegate { Press("Reload"); };
            Btn("ShowDiagnostics").Click += delegate { ShowDiagnostics(); };
            Get<MenuItem>("DiagnosticsMenu").Click += delegate { ShowDiagnostics(); };
            Get<MenuItem>("AboutMenu").Click += delegate {
                MessageBox.Show(win,"LINE送信タイマー  " + AppVersion + "\r\nWindows版LINE用の非公式アプリです。\r\n\r\n" + diagnosticDetails,
                    "バージョン情報",MessageBoxButton.OK,MessageBoxImage.None);
            };
            Get<TextBox>("Filter").TextChanged += delegate { FilterRows(); };
            Btn("Help").Click += delegate {
                MessageBox.Show(win,
                    "1. LINEで「トーク」タブを開きます。送信先は自動で更新されます（手動更新はF5）。\r\n" +
                    "2. 送信先を選び、「トークを開く」を押します。\r\n" +
                    "3. 本文を入力し、送信日時を手入力かカレンダーで指定して、「入力欄を確認」を押します。\r\n" +
                    "4. LINEの送信方法を「Enter」に設定し、「予約内容を確認」を押します。\r\n5. 送信先と本文を確認し、「この内容で予約する」を押します。\r\n\r\n" +
                    "一覧に相手がいない場合は、LINEのトーク画面で「別のウィンドウで開く」を選びます。\r\nタイマーで「送信先を追加」を押し、相手のトークの入力欄をクリックしてF8キーを押します。\r\n\r\n" +
                    "「LINEの診断」でバージョンや一覧を取得できない理由を確認できます。\r\n予約を確定すると、各トークに下書きが入ります。取り消しても下書きは残ります。\r\n送信が終わるまで、トークを開いたままにして、PCをロックしないでください。\r\n初めて使うときは、自分の「Keepメモ」でお試しください。",
                    "LINE送信タイマーの使い方",MessageBoxButton.OK,MessageBoxImage.None);
            };
            Btn("Clear").Click += delegate {
                foreach (var row in rows.ToArray()) row.Box.IsChecked=false;
                Get<TextBox>("Filter").Clear();
            };
            Btn("Open").Click += async delegate {
                if (!rows.Any(r=>r.Selected)) { Status("未予約","開きたいトークを左の一覧から選んでください。",true);return; }
                if (await ConnectSelected()) Status("未予約","選択したトークはすべて開いています。本文と送信日時を入力してください。");
            };
            win.PreviewKeyDown += (s,e) => {
                if (pickingDate) {
                    if (e.Key == Key.Escape && !new[] { "Hour", "Minute", "Second" }.Any(id=>Get<ComboBox>(id).IsDropDownOpen)) {
                        e.Handled = true;
                        CloseDateSelection();
                    }
                    return;
                }
                if (e.Key==Key.Escape) {
                    if (reviewing) EndReview();
                    else if (capturing) CancelCapture();
                    return;
                }
                if (reviewing) return;
                if (e.Key==Key.F5 && !busy) { e.Handled=true; Press("Reload"); }
                if (e.Key==Key.F1 && !busy) { e.Handled=true; Press("Help"); }
            };
            Btn("Capture").Click += delegate { StartCapture(); };
            Btn("Stop").Click += delegate { if(capturing) CancelCapture(); };
            timeout.Tick += delegate { CancelCapture(); };
            win.Closed += delegate { ReleaseCapture(); };
        }
        private string WindowSummary() {
            return "トーク"+rows.Count+"件のうち、"+rows.Count(r=>r.Chat.IsOpen && !r.Closed)+"件を別のウィンドウで表示中";
        }
        private void FilterRows() {
            string word=Get<TextBox>("Filter").Text.Trim();
            int hidden=0, visible=0;
            foreach(var row in rows) {
                var host = row.Box.Parent as Border;
                if (host==null) continue;
                bool show = row.Chat.Name.IndexOf(word,StringComparison.CurrentCultureIgnoreCase)>=0;
                host.Visibility=show ? Visibility.Visible : Visibility.Collapsed;
                host.Background=Brushes.White;
                row.Box.FontWeight=row.Selected ? FontWeights.Bold : FontWeights.Normal;
                if (show) visible++;
                else if (row.Selected) hidden++;
            }
            var note=Label("Hidden");
            note.Text=hidden>0 ? "絞り込みで非表示になった"+hidden+"件も送信先に含まれます。" : "一致するトークはありません。";
            note.Visibility=hidden>0 || (rows.Count>0 && visible==0) ? Visibility.Visible : Visibility.Collapsed;
        }
        private async Task<bool> ConnectSelected() {
            if (busy || reviewing) return false;
            var chosen=rows.Where(r=>r.Selected).ToArray();
            foreach (var r in chosen.Where(x=>x.Chat.IsOpen)) {
                if (r.Closed || LineWindow.Probe(r.Chat)==LineWindow.State.Missing) {
                    r.Closed=true;
                    SetRowStatus(r,r.Mode,true);
                    continue;
                }
                try { LineWindow.CheckWindow(r.Chat); }
                catch (Exception e) {
                    DiagnosticLog.Record(LogStep.InspectWindow,e);
                    SetRowStatus(r,Batch.Explain(e),true);
                    Status("未予約","「"+r.Chat.Name+"」"+Batch.Explain(e),true); return false;
                }
            }
            var missing=chosen.Where(r=>r.Closed || !r.Chat.IsOpen).ToArray();
            if (missing.Length==0) {
                foreach (var r in chosen) SetRowStatus(r,r.Mode);
                return true;
            }
            Label("Diagnostics").Text=WindowSummary();
            bool reconnect=missing.Any(r=>r.Closed);
            string intro=reconnect ? "閉じたトークがあるため、送信先を再確認します。\r\n" : "";
            string people=String.Join("\r\n",missing.Take(8).Select(r=>"・"+r.Chat.Name+(r.Closed?"（再確認）":"")));
            if (missing.Length>8) people+="\r\nほか "+(missing.Length-8)+"件";
            Lock(true);
            int errors=0;
            string firstFailure=null;
            try {
                if (MessageBox.Show(win,intro+"次の"+missing.Length+"件のトークを、それぞれ別のウィンドウで開きますか？\r\n\r\n"+people+
                    "\r\n\r\n未読のメッセージが既読になることがあります。この時点では、下書きの作成や送信は行いません。",
                    "トークを開く",MessageBoxButton.OKCancel,MessageBoxImage.None,MessageBoxResult.Cancel)!=MessageBoxResult.OK)
                    return false;
                foreach(var r in missing) {
                    try {
                        SetRowStatus(r,"開いています");
                        var old=r.Chat;
                        bool reopen=r.Closed;
                        var open=await Task.Run(()=>{
                            var line=new LineWindow();
                            var candidate=reopen ? LineWindow.ResolveClosed(old,line.Scan()) : old;
                            var resolved=line.Open(candidate);
                            LineWindow.CheckWindow(resolved);
                            return resolved;
                        });
                        if (open.Name!=r.Chat.Name || !open.IsOpen || open.Pid!=r.Chat.Pid)
                            throw new InvalidOperationException("選択した相手と開いたトークの名前が一致しません。");
                        r.Chat=open; r.Closed=false; SetRowStatus(r,r.Mode);
                    } catch (Exception e) {
                        DiagnosticLog.Record(LogStep.Open,e);
                        errors++;
                        if (firstFailure==null) firstFailure="「"+r.Chat.Name+"」"+Batch.Explain(e);
                        SetRowStatus(r,Batch.Explain(e),true);
                    }
                }
                if (errors>0) Status("未予約",firstFailure,true);
                Label("Diagnostics").Text=WindowSummary();
                return errors==0;
            } finally { Lock(false); win.Activate(); }
        }
        private void StartCapture() {
            if (busy || reviewing) return;
            if (source==null) {
                source=(HwndSource)PresentationSource.FromVisual(win);
                if (source==null) return;
            }
            if (!RegisterHotKey(source.Handle,CaptureKey,0x4000,0x77)) {
                Status("未予約","他のアプリがF8キーを使用しています。LINEでトークを別のウィンドウで開き、「一覧を更新」を押してください。",true);
                return;
            }
            source.AddHook(Hook); capturing=true;
            Lock(true);
            Visible("Stop",true); Btn("Stop").Content="追加を中止";
            Status("送信先を追加中","LINEで追加したい相手のトークを別のウィンドウで開き、メッセージの入力欄をクリックして、30秒以内にF8キーを押してください。");
            timeout.Start();
        }
        private void ReleaseCapture() {
            timeout.Stop();
            if (!capturing) return;
            capturing=false;
            if (source!=null && !source.IsDisposed) {
                UnregisterHotKey(source.Handle,CaptureKey); source.RemoveHook(Hook);
            }
        }
        private void CancelCapture() {
            ReleaseCapture(); Lock(false); Status("未予約","送信先の追加を中止しました。");
        }
        private IntPtr Hook(IntPtr h,int message,IntPtr id,IntPtr param,ref bool handled) {
            if (capturing && message==0x312 && id.ToInt32()==CaptureKey) {
                handled=true;
                IntPtr foreground=LineWindow.GetForegroundWindow();
                Later(()=>ChooseWindow(foreground));
            }
            return IntPtr.Zero;
        }
        private async void ChooseWindow(IntPtr foreground) {
            if (!capturing) return;
            ReleaseCapture();
            Visible("Stop",false);
            try {
                var selected=await Task.Run(()=>new LineWindow().Capture(foreground));
                Attach(selected);
            } catch (Exception e) {
                DiagnosticLog.Record(LogStep.Capture,e);
                Status("追加できません",Batch.Explain(e),true);
            }
            finally { Lock(false); win.Activate(); }
        }
        internal void Attach(Chat selected) {
            if (!selected.IsOpen) throw new InvalidOperationException("追加するトークを別のウィンドウで開いてください。");
            var same=rows.Where(r=>r.Chat.Name==selected.Name).ToList();
            if (same.Count>1 || (same.Count==1 && same[0].Chat.IsOpen && !same[0].Chat.Same(selected)))
                throw new InvalidOperationException("同じ名前のトークがあります。LINEで表示名を変更し、一覧を更新してください。");
            if (same.Count==0) Populate(rows.Select(r=>r.Chat).Concat(new[]{selected}).ToArray(),true,0);
            var bound=rows.Single(r=>r.Chat.Name==selected.Name);
            if (bound.Chat.Same(selected)) selected.Link(bound.Chat);
            bound.Chat=selected; bound.Closed=false;
            Get<TextBox>("Filter").Clear();
            bound.Box.IsChecked=true; SetRowStatus(bound,bound.Mode);
            bound.Box.BringIntoView();
            Label("Diagnostics").Text=WindowSummary();
            Status("未予約","トークを送信先に追加しました。左の一覧で相手の名前を確認してください。");
        }
    }
}
