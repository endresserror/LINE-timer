using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace LineTimer {
    internal sealed partial class MainScreen {
        private void TestDateSelection() {
            var day = Get<Calendar>("Day");
            var hour = Get<ComboBox>("Hour");
            var minute = Get<ComboBox>("Minute");
            var second = Get<ComboBox>("Second");
            DateTime future = Clock.Now.Date.AddDays(2).Add(new TimeSpan(18,4,51));
            target.Text = Clock.Show(future);
            Press("PickDate");
            Check(pickingDate && day.SelectedDate==future.Date && Label("DatePreview").Text==target.Text,
                "calendar opens on current input, including seconds");
            day.SelectedDate = future.Date.AddDays(1);
            Check(Label("DatePreview").Text == Clock.Show(future.AddDays(1)), "date change keeps time");
            Press("CancelDate");
            Check(!pickingDate && target.Text==Clock.Show(future), "cancel keeps original value");
            Press("PickDate");
            day.SelectedDate = Clock.Now.Date;
            hour.SelectedIndex=0; minute.SelectedIndex=0; second.SelectedIndex=0;
            Check(!Btn("ApplyDate").IsEnabled, "past time cannot be applied");
            day.SelectedDate = future.Date;
            hour.SelectedIndex=23; minute.SelectedIndex=59; second.SelectedIndex=59;
            Press("ApplyDate");
            Check(!pickingDate && Clock.Parse(target.Text)==future.Date.Add(new TimeSpan(23,59,59))
                && !busy && !reviewing && cancel==null, "calendar applies 24-hour time without scheduling");
            Lock(true);
            Press("PickDate");
            Check(!pickingDate && !Btn("PickDate").IsEnabled, "date selection disabled while busy");
            Lock(false);
            string before = DiagnosticLog.Snapshot();
            target.Text="2027/0";
            UpdateTime();
            Check(Label("Countdown").Text=="--:--:--" && DiagnosticLog.Snapshot()==before,"partial input does not log errors");
            Press("PickDate");
            Check(pickingDate && Btn("ApplyDate").IsEnabled,"calendar recovers from incomplete input");
            Press("ApplyDate");
            Press("Soon");
            var offset = Clock.Parse(target.Text)-Clock.Now;
            Check(offset.TotalSeconds>115 && offset.TotalSeconds<=120,"two-minute shortcut retained");
        }

        private void TestDiagnostics() {
            Check(DiagnosticLog.Snapshot().Contains(LogStep.Input.Label),"input errors from monitor are logged");
            var error = new IOException("トーク名_テスト",new ArgumentException("本文_テスト"));
            error.Data["text"]="非公開データ";
            error.Source="非公開ソース";
            Parallel.For(0,16,i=>DiagnosticLog.Record(LogStep.Save,error));
            string text = DiagnosticReport();
            Check(text.Contains("IOException") && text.Contains("16回") && text.Contains("0x"),"coalesce concurrent errors");
            Check(!text.Contains("_テスト") && !text.Contains("非公開") && !text.Contains("Test A")
                && !text.Contains("personal"),"no titles, bodies, exception messages, source or data");
            DiagnosticLog.Record(LogStep.Batch,new OperationCanceledException());
            Check(DiagnosticReport()==text,"cancellation does not log errors");
            var panel = (FrameworkElement)((DataTemplate)win.Resources["DiagnosticView"]).LoadContent();
            Check(((TextBox)panel.FindName("Report")).IsReadOnly && panel.FindName("SaveReport")!=null,
                "diagnostic viewer is read-only and supports saving");
            for(int i=0; i<=DiagnosticLog.Capacity; i++)
                DiagnosticLog.Record(LogStep.Watch,new COMException("private",i));
            string[] lines = DiagnosticLog.Snapshot().Split('\n');
            Check(lines.Length==DiagnosticLog.Capacity && !lines.Any(l=>l.Contains("0x00000000"))
                && lines[0].Contains("0x"+DiagnosticLog.Capacity.ToString("X8")), "bounded newest-first log");
        }
    }
}
