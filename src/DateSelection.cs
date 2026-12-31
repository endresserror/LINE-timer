using System;
using System.Windows;
using System.Windows.Controls;

namespace LineTimer {
    internal sealed partial class MainScreen {
        private bool pickingDate;

        private void InstallDateSelection() {
            Btn("PickDate").Click += delegate { OpenDateSelection(); };
            Btn("CancelDate").Click += delegate { CloseDateSelection(); };
            Btn("ApplyDate").Click += delegate {
                DateTime value;
                if (!pickingDate || !ReadDateSelection(out value)) return;
                target.Text = Clock.Show(value);
                CloseDateSelection();
                UpdateTime();
            };
            foreach (string id in new[] { "Hour", "Minute", "Second" }) {
                var field = Get<ComboBox>(id);
                int limit = id == "Hour" ? 24 : 60;
                for (int i=0; i<limit; i++) field.Items.Add(i.ToString("00",System.Globalization.CultureInfo.InvariantCulture));
                field.SelectionChanged += delegate { UpdateDateSelection(); };
            }
            Get<Calendar>("Day").SelectedDatesChanged += delegate { UpdateDateSelection(); };
        }

        private void OpenDateSelection() {
            if (busy || reviewing || pickingDate) return;
            var now = Clock.Now;
            DateTime value;
            if (!Clock.TryParse(target.Text,out value)) value = Clock.InitialTarget(now);
            var day = Get<Calendar>("Day");
            day.SelectedDate = null;
            day.DisplayDateStart = now.Date;
            day.IsTodayHighlighted = DateTime.Today == now.Date;
            day.DisplayMode = CalendarMode.Month;
            day.DisplayDate = value.Date < now.Date ? now.Date : value.Date;
            day.SelectedDate = day.DisplayDate;
            Get<ComboBox>("Hour").SelectedIndex = value.Hour;
            Get<ComboBox>("Minute").SelectedIndex = value.Minute;
            Get<ComboBox>("Second").SelectedIndex = value.Second;
            watchRevision++;
            pickingDate = true;
            Get<DockPanel>("Home").IsEnabled = false;
            Visible("DatePanel",true);
            UpdateDateSelection();
            day.Focus();
        }
        private bool ReadDateSelection(out DateTime value) {
            DateTime? date = Get<Calendar>("Day").SelectedDate;
            int hour = Get<ComboBox>("Hour").SelectedIndex;
            int minute = Get<ComboBox>("Minute").SelectedIndex;
            int second = Get<ComboBox>("Second").SelectedIndex;
            value = DateTime.MinValue;
            if (date == null || hour < 0 || minute < 0 || second < 0) return false;
            value = date.Value.Date.Add(new TimeSpan(hour,minute,second));
            return value > Clock.Now;
        }
        private void UpdateDateSelection() {
            if (!pickingDate) return;
            DateTime value;
            bool valid = ReadDateSelection(out value);
            Label("DatePreview").Text = valid ? Clock.Show(value) :
                value == DateTime.MinValue ? "日付と時刻を選んでください。" : "現在より後の日時を選んでください。";
            Btn("ApplyDate").IsEnabled = valid;
        }
        private void CloseDateSelection() {
            pickingDate = false;
            Visible("DatePanel",false);
            Get<DockPanel>("Home").IsEnabled = true;
            Btn("PickDate").Focus();
        }
    }
}
