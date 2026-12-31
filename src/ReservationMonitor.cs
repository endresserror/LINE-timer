using System;
using System.Threading.Tasks;

namespace LineTimer {
    internal interface IReservationMonitor {
        // Read only. A null result means the prepared draft still matches.
        string CheckReservation(Plan p);
    }
    internal sealed class ReservationMonitor {
        private readonly IReservationMonitor source;
        private readonly Plan[] jobs;
        private readonly Action<Plan,string> report;
        private readonly string[] warnings;
        private readonly double interval;
        private int index;
        private double next = Double.MaxValue;
        private Task<string> pending;

        internal ReservationMonitor(IReservationMonitor source, Plan[] jobs, Action<Plan,string> report) {
            this.source = source; this.jobs = jobs; this.report = report;
            warnings = new string[jobs.Length];
            // Aim for a three-second round, at most four UIA queries per second.
            interval = Math.Max(250, 3000.0 / jobs.Length);
        }
        private string Read(Plan p) {
            try { return source.CheckReservation(p); }
            catch (Exception e) {
                DiagnosticLog.Record(LogStep.Reservation,e);
                return "入力欄を確認できません";
            }
        }
        internal void Tick(double remainingMs) {
            // Only the batch thread reports results. A slow provider cannot block
            // dispatch or overwrite final statuses after cancellation.
            if (pending != null) {
                if (!pending.IsCompleted) return;
                string warning = pending.Result;
                pending = null;
                Update(index,warning);
                index = (index + 1) % jobs.Length;
            }
            if (remainingMs <= 8000 || remainingMs > next) return;
            next = remainingMs - interval;
            Plan plan = jobs[index];
            pending = Task.Run(() => Read(plan));
        }
        internal void Update(int i, string warning) {
            if (warnings[i] == warning) return;
            warnings[i] = warning;
            report(jobs[i],warning ?? "送信待ち");
        }
        internal void ClearWarnings() {
            for (int i=0; i<jobs.Length; i++)
                if (warnings[i]!=null) report(jobs[i],"未送信");
        }
    }
}
