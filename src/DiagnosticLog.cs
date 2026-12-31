using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace LineTimer {
    // Only these fixed labels can enter the log. A window title, an error
    // message and even an exception's stack trace can contain private text.
    internal sealed class LogStep {
        internal readonly string Label;
        private LogStep(string label) { Label = label; }

        internal static readonly LogStep
            ProcessList = new LogStep("プロセス一覧"),
            ProcessInfo = new LogStep("プロセス情報"),
            Windows = new LogStep("ウィンドウ一覧"),
            ChatList = new LogStep("トーク一覧"),
            Version = new LogStep("バージョン取得"),
            InspectWindow = new LogStep("ウィンドウ確認"),
            Open = new LogStep("トークを開く"),
            Capture = new LogStep("送信先の追加"),
            Watch = new LogStep("自動更新"),
            Input = new LogStep("入力欄の確認"),
            Draft = new LogStep("下書きの準備"),
            Reservation = new LogStep("予約中の確認"),
            WarmUp = new LogStep("送信直前の確認"),
            Post = new LogStep("送信操作"),
            Verify = new LogStep("送信結果の確認"),
            Batch = new LogStep("予約処理"),
            SyncTime = new LogStep("時刻同期"),
            Save = new LogStep("診断の保存");
    }

    internal static class DiagnosticLog {
        internal const int Capacity = 100;
        private struct Entry {
            internal DateTime When;
            internal LogStep Step;
            internal string Kind;
            internal int Code, Count;
        }
        private static readonly List<Entry> entries = new List<Entry>(Capacity);

        internal static void Record(LogStep step, Exception error = null) {
            if (error is OperationCanceledException) return;
            // Keep values only. Do not retain the exception, its Data or its message.
            var entry = new Entry {
                Step = step, When = Clock.Jst(DateTime.UtcNow), Count = 1,
                Kind = error == null ? null : error.GetType().Name,
                Code = error == null ? 0 : error.HResult
            };
            lock (entries) {
                // Collapse repeated polling failures, including alternating failures.
                for (int i=entries.Count-1; i>=0; i--) {
                    var last = entries[i];
                    if ((entry.When-last.When).TotalSeconds >= 60) break;
                    if (entry.Step!=last.Step || entry.Kind!=last.Kind || entry.Code!=last.Code) continue;
                    entry.Count += last.Count;
                    entries.RemoveAt(i);
                    break;
                }
                if (entries.Count == Capacity) entries.RemoveAt(0);
                entries.Add(entry);
            }
        }
        internal static string Snapshot() {
            Entry[] copy;
            lock (entries) copy = entries.ToArray();
            if (copy.Length == 0) return "記録されたエラーはありません。";
            var output = new StringBuilder();
            for (int i=copy.Length-1; i>=0; i--) {
                var e = copy[i];
                if (output.Length > 0) output.AppendLine();
                output.Append(Clock.Show(e.When)).Append("　").Append(e.Step.Label).Append("　");
                if (e.Kind == null) output.Append("取得失敗");
                else output.Append(e.Kind).Append(" (0x").Append(e.Code.ToString("X8",CultureInfo.InvariantCulture)).Append(")");
                if (e.Count > 1) output.Append("　").Append(e.Count).Append("回");
            }
            return output.ToString();
        }
    }

    internal sealed partial class MainScreen {
        private Window diagnosticsWindow;

        private string DiagnosticReport() {
            return "LINE送信タイマー " + AppVersion + "\r\n" + diagnosticDetails +
                "\r\n\r\n診断ログ（PCの時計・日本時間・新しい順）\r\n" + DiagnosticLog.Snapshot();
        }
        private void RefreshReport(Window window) {
            var panel = (FrameworkElement)window.Content;
            var report = (TextBox)panel.FindName("Report");
            report.Text = DiagnosticReport();
            report.ScrollToHome();
        }
        private void ShowDiagnostics() {
            if (diagnosticsWindow != null) {
                if (diagnosticsWindow.WindowState == WindowState.Minimized) diagnosticsWindow.WindowState = WindowState.Normal;
                RefreshReport(diagnosticsWindow);
                diagnosticsWindow.Activate();
                return;
            }
            var panel = (FrameworkElement)((DataTemplate)win.Resources["DiagnosticView"]).LoadContent();
            var window = new Window {
                Owner = win, Title="LINEの診断", Content=panel, ShowInTaskbar=false,
                WindowStartupLocation=WindowStartupLocation.CenterOwner, Width=635, Height=455,
                MinWidth=395, MinHeight=280, FontFamily=win.FontFamily, FontSize=win.FontSize
            };
            window.Resources.MergedDictionaries.Add(win.Resources);
            RefreshReport(window);
            ((Button)panel.FindName("UpdateReport")).Click += delegate { RefreshReport(window); };
            ((Button)panel.FindName("CloseReport")).Click += delegate { window.Close(); };
            ((Button)panel.FindName("SaveReport")).Click += delegate {
                try {
                    string snapshot = ((TextBox)panel.FindName("Report")).Text;
                    var file = new SaveFileDialog {
                        Title="表示中の診断結果を保存", FileName="LineTimer.txt",
                        DefaultExt=".txt", Filter="テキスト ファイル (*.txt)|*.txt"
                    };
                    if (file.ShowDialog(window) == true)
                        File.WriteAllText(file.FileName,snapshot,Encoding.UTF8);
                } catch (Exception e) {
                    DiagnosticLog.Record(LogStep.Save,e);
                    MessageBox.Show(window,"保存できませんでした。保存先とファイル名を確認してください。","LINEの診断");
                }
            };
            window.Closed += delegate { diagnosticsWindow = null; };
            diagnosticsWindow = window;
            window.Show();
        }
    }
}
