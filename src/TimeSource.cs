using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;

namespace LineTimer {
    // Only calibrates this process. No setting of the Windows clock or timer resolution.
    internal static class TimeSource {
        private const long Ms = TimeSpan.TicksPerMillisecond;
        private const long Second = TimeSpan.TicksPerSecond;
        private static readonly long Epoch = new DateTime(1900, 1, 1).Ticks;
        private static volatile Sample latest;
        private static volatile bool failed;
        private static int busy;
        private static long nextAttempt;
        private static readonly bool Precise = Environment.OSVersion.Version >= new Version(6, 2);

        [DllImport("kernel32.dll")]
        private static extern void GetSystemTimePreciseAsFileTime(out long time);

        private static DateTime SystemUtc() {
            if (!Precise) return DateTime.UtcNow;
            long time;
            GetSystemTimePreciseAsFileTime(out time);
            return DateTime.FromFileTimeUtc(time);
        }

        // Windows may adjust its own clock after the sample. Never add an old
        // offset to a newly corrected clock; extrapolate from a monotonic counter.
        private static long Ticks(long counterDelta) {
            return (long)(counterDelta * (double)Second / Stopwatch.Frequency);
        }

        internal sealed class Sample {
            internal readonly DateTime Utc;
            internal readonly long Counter, Offset, Delay;
            internal Sample(DateTime utc, long counter, long offset, long delay) {
                Utc = utc; Counter = counter; Offset = offset; Delay = delay;
            }
            internal bool Valid(long now) {
                return now >= Counter && now - Counter < 10800L * Stopwatch.Frequency;
            }
            internal DateTime At(long now) { return Utc.AddTicks(Ticks(now - Counter)); }
        }

        internal static DateTime UtcNow {
            get {
                Sample s = latest;
                long now = Stopwatch.GetTimestamp();
                return s != null && s.Valid(now) ? s.At(now) : SystemUtc();
            }
        }
        internal static bool Synced {
            get { Sample s = latest; return s != null && s.Valid(Stopwatch.GetTimestamp()); }
        }
        internal static string Status {
            get {
                Sample s = latest;
                if (s == null || !s.Valid(Stopwatch.GetTimestamp()))
                    return failed ? "同期できないためPCの時刻を使用中" : "PCの時刻を使用中";
                return String.Format("{0} 補正 {1:+0;-0;0} ms / 往復 {2:0} ms",
                    failed ? "前回の同期結果" : "NICT", s.Offset / (double)Ms, s.Delay / (double)Ms);
            }
        }

        private static uint Read(byte[] b, int i) {
            return ((uint)b[i] << 24) | ((uint)b[i + 1] << 16) | ((uint)b[i + 2] << 8) | b[i + 3];
        }
        internal static void Stamp(byte[] b, int i, DateTime t) {
            long ticks = t.Ticks - Epoch;
            ulong bits = ((ulong)(ticks / Second) << 32) | (ulong)(((ticks % Second) << 32) / Second);
            for (int k = i + 7; k >= i; k--) { b[k] = (byte)(bits & 255); bits >>= 8; }
        }
        private static long Decode(byte[] b, int i, DateTime reference) {
            // Resolve the 32-bit seconds field to the nearest era (including 2036).
            long near = (reference.Ticks - Epoch) / Second;
            long sec = near + unchecked((int)(Read(b, i) - (uint)near));
            long fraction = (Read(b, i + 4) * Second + (1L << 31)) >> 32;
            return Epoch + sec * Second + fraction;
        }
        internal static Sample Parse(byte[] request, byte[] reply, DateTime t1, long elapsed, long counter) {
            if (reply.Length < 48 || request.Length < 48 || elapsed <= 0 || elapsed > 500 * Ms) return null;
            int version = (reply[0] >> 3) & 7;
            if ((reply[0] >> 6) == 3 || (reply[0] & 7) != 4 || (version != 3 && version != 4)
                || reply[1] < 1 || reply[1] > 15) return null;
            for (int i = 0; i < 8; i++)
                if (reply[24 + i] != request[40 + i]) return null;
            if ((Read(reply, 32) | Read(reply, 36)) == 0 || (Read(reply, 40) | Read(reply, 44)) == 0) return null;

            // SNTP four-timestamp estimate. Symmetry of the two paths is an assumption.
            long t2 = Decode(reply, 32, t1), t3 = Decode(reply, 40, t1);
            long t4 = t1.Ticks + elapsed;
            long delay = elapsed - (t3 - t2);
            long offset = ((t2 - t1.Ticks) + (t3 - t4)) / 2;
            if (t3 < t2 || delay < -Ms || Math.Abs(offset) > 10 * Second) return null;
            return new Sample(new DateTime(t4 + offset, DateTimeKind.Utc), counter, offset, Math.Max(0, delay));
        }

        private static Sample Query() {
            var dns = Dns.GetHostAddressesAsync("ntp.nict.jp");
            if (!dns.Wait(1800) || dns.Result.Length == 0) return null;
            IPAddress server = Array.Find(dns.Result, a => a.AddressFamily == AddressFamily.InterNetwork)
                               ?? dns.Result[0];
            var remote = new IPEndPoint(server, 123);
            using (var udp = new UdpClient(server.AddressFamily)) {
                udp.Client.SendTimeout = 800;
                udp.Client.ReceiveTimeout = 1600;
                udp.Connect(remote);
                IPEndPoint from = null;
                var request = new byte[48];
                request[0] = 0x23; // NTPv4 client
                DateTime t1 = SystemUtc();
                long start = Stopwatch.GetTimestamp();
                Stamp(request, 40, t1);
                udp.Send(request, request.Length);
                byte[] reply = udp.Receive(ref from);
                long end = Stopwatch.GetTimestamp();
                if (!remote.Equals(from)) return null;
                return Parse(request, reply, t1, Ticks(end - start), end);
            }
        }

        // Called from a worker thread. NICT requests a polling interval of at least 16 s.
        internal static void Sync() {
            if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) return;
            try {
                if (Stopwatch.GetTimestamp() < nextAttempt) return;
                Sample s = null;
                Exception failure = null;
                try { s = Query(); }
                catch (Exception e) { failure = e; }
                nextAttempt = Stopwatch.GetTimestamp() + 17L * Stopwatch.Frequency;
                if (s != null) latest = s;
                failed = s == null;
                if (failed) DiagnosticLog.Record(LogStep.SyncTime, failure);
            } finally { Interlocked.Exchange(ref busy, 0); }
        }
    }
}
