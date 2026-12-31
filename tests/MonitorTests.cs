#if !LINE_TIMER_TESTS
#error Build with tests\run.cmd so no real LINE windows are accessed.
#endif
using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace LineTimer {
    internal sealed partial class LineWindow {
        // Capture the editor without calling Draft, setting focus, or sending keys.
        internal void PrepareMock(Plan p) { prepared[p] = GetEditor(p.Chat); }
    }

    internal sealed partial class MainScreen {
        [STAThread]
        public static int Main() {
            var app = new Application { ShutdownMode=ShutdownMode.OnExplicitShutdown };
            app.Startup += async delegate {
                try {
                    var screen = new MainScreen(CreateWindow(),false);
                    Check(System.IO.File.ReadLines("はじめに.txt").First()=="LINE送信タイマー "+AppVersion,
                        "documentation and application versions agree");
                    screen.TestDateSelection();
                    await screen.TestMonitor();
                    screen.TestDiagnostics();
                    app.Shutdown(0);
                } catch (Exception e) { Console.WriteLine(e); app.Shutdown(1); }
            };
            return app.Run();
        }
        private static void Check(bool ok, string description) {
            if (!ok) throw new Exception("FAILED: "+description);
            Console.WriteLine("PASS "+description);
        }
        private static TextBox Editor(string value) {
            var box = new TextBox { Height=30, Text=value, VerticalAlignment=VerticalAlignment.Bottom };
            AutomationProperties.SetName(box,"メッセージを入力");
            return box;
        }
        private static Window Mock(string title, UIElement content) {
            var w = new Window { Title=title, Width=340, Height=240, Left=-6000, Top=0,
                ShowActivated=false, ShowInTaskbar=false, Content=content };
            w.Show();
            return w;
        }
        private async Task TestMonitor() {
            var box = Editor("");
            var a = Mock("Test A",box);
            await WatchWindows();
            Check(rows.Count==1 && rows[0].Chat.Name=="Test A","window added");
            Check(diagnosticDetails.Contains(typeof(MainScreen).Assembly.GetName().Version.ToString()),"file version");
            var row = rows[0];
            row.Box.IsChecked=true;
            recipient.SelectedIndex=1;
            body.Text="personal";
            var b = Mock("Test B",Editor(""));
            await WatchWindows();
            Check(rows.Count==2 && row.Selected && SelectedRow==row && body.Text=="personal","preserve selection and editor");
            Check(row.Hint.Text.Contains("空"),"empty editor");
            box.Text="personal";
            await WatchWindows();
            Check(row.Hint.Text.Contains("下書き変更") && row.Hint.Text.Contains("一致"),"draft changed and matches");
            var line = new LineWindow();
            var plan = new Plan(row.Chat,body.Text);
            await Task.Run(()=>line.PrepareMock(plan));
            var status = "";
            var monitor = new ReservationMonitor(line,new[]{plan},(p,s)=>status=s);
            box.Text="other";
            await WatchWindows();
            Check(row.Input.Warning && row.Hint.Text.Contains("別の下書き"),"conflicting draft");
            for (int i=0; i<100 && status==""; i++) { monitor.Tick(20000); await Task.Delay(20); }
            Check(status=="下書きが変わりました" && box.Text=="other","read-only reservation warning");
            box.Text="personal";
            for (int i=0; i<100 && status!="送信待ち"; i++) { monitor.Tick(17000); await Task.Delay(20); }
            Check(status=="送信待ち","reservation recovered");
            a.Content=Editor("personal");
            a.UpdateLayout();
            await WatchWindows();
            Check(row.Hint.Text.Contains("入力欄変更"),"replaced editor");
            Check(await Task.Run(()=>line.CheckReservation(plan))!=null,"do not follow a replacement editor");
            a.Content=null;
            await WatchWindows();
            Check(row.Input.Warning && row.Hint.Text.Contains("確認できません"),"missing editor");
            a.Content=Editor("personal");
            a.UpdateLayout();
            await WatchWindows();
            Check(!row.Input.Warning && row.Hint.Text.Contains("再検出"),"editor restored");
            Lock(true);
            a.Title="Renamed";
            await WatchWindows();
            Check(row.Chat.Name=="Test A" && row.Selected,"freeze while busy");
            Check(await Task.Run(()=>line.CheckReservation(plan))=="トーク名が変わりました","reservation rename");
            Lock(false);
            await WatchWindows();
            Check(Label("MonitorNotice").Text.Contains("トーク名") && rows.All(r=>!r.Selected),"rename clears selection");
            Check(SelectedRow.Detached && body.Text=="personal" && rows.All(r=>r.Custom==null),"separate unmatched draft");
            a.Close();
            await WatchWindows();
            Check(rows.Count==1 && rows[0].Chat.Name=="Test B","window closed");
            rows[0].Box.IsChecked=true;
            recipient.SelectedIndex=1;
            body.Text="private";
            var duplicate = Mock("Test B",Editor(""));
            await WatchWindows();
            Check(rows.All(r=>!r.Selected && !r.Box.IsEnabled) && SelectedRow.Detached && body.Text=="private","duplicate isolation");
            duplicate.Close();
            var missing = Mock("Not a chat",null);
            var panel = new StackPanel { VerticalAlignment=VerticalAlignment.Bottom };
            panel.Children.Add(Editor("private"));
            panel.Children.Add(Editor(""));
            var ambiguous = Mock("Ambiguous",panel);
            await WatchWindows();
            Check(diagnosticDetails.Contains("候補が複数") && diagnosticDetails.Contains("入力欄が見つからない"),"diagnose recognition failures");
            Check(!diagnosticDetails.Contains("Test B") && !diagnosticDetails.Contains("Ambiguous") && !diagnosticDetails.Contains("private"),"diagnostics privacy");
            missing.Close(); ambiguous.Close(); b.Close();
            await WatchWindows();
            Check(rows.Count==0,"all closed");
        }
    }
}
