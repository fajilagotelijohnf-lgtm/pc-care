// The battery: what it holds, how that changed, and a calibration that helps it measure itself again.
// Everything here only reads. The one thing it asks of Windows is not to fall asleep while a calibration uses up the battery,
// and that request ends with the step, with a stop, and with the app. No power or charging setting is ever changed.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace LaptopCare
{
    public static class Battery
    {
        public static void Register()
        {
            Rpc.On("battery.get", (a, c) => Get());
            Rpc.On("battery.history", (a, c) => History());
            Rpc.On("battery.calibration.start", (a, c) => Calibration.Start(c));
            Rpc.On("battery.calibration.stop", (a, c) => Calibration.Stop(c));
            Rpc.On("battery.calibration.state", (a, c) => Calibration.State(c));
        }

        static object Get()
        {
            CalibrationResult last; bool running = Calibration.Running(out last);
            // Windows needs 1 to 8 seconds for the report, so this never waits for it: the very first answer comes without it (reportPending).
            return BatteryAdvice.Answer(BatteryDevice.Read(), BatteryReport.Latest(0), running, last, AcerSense.Installed(), Time.NowMs);
        }

        static object History()
        {
            var d = BatteryReport.Latest(25000); var r = BatteryDevice.Read(); long? design = r.DesignMwh ?? d?.DesignMwh;
            var points = new List<object>();
            // Windows keeps one average per week, and per day for the last days: it belongs to the middle of that time.
            if (d != null) foreach (var x in d.Points) points.Add(Point((x.From + x.To) / 2, x.Full, x.Design));
            if (r.FullMwh > 0 && design > 0) points.Add(Point(Time.NowMs, r.FullMwh.Value, design.Value));
            return new { points, source = d == null ? "Battery" : "Windows Battery Report" };
        }

        static object Point(long at, long full, long design) { return new { at, fullChargeMwh = full, designMwh = design, healthPercent = BatteryReading.Health(full, design) }; }
    }

    // One look at the battery. Null means that the battery or Windows did not say.
    public sealed class BatteryReading
    {
        public bool Present, PluggedIn, Charging;
        public int? Percent, RateMw, CycleCount, MinutesLeft;   // Percent is the number in the taskbar. RateMw: plus while charging, minus while the battery is used
        public long? RemainingMwh, FullMwh, DesignMwh;
        public double? Volts;
        public string Chemistry, Maker;

        public static int? Health(long? full, long? design) { return full > 0 && design > 0 ? Math.Min(100, (int)Math.Round(100.0 * full.Value / design.Value)) : (int?)null; }
    }

    // Asks the battery driver itself. The handle is opened for reading only, so nothing here could change how the battery charges.
    public static class BatteryDevice
    {
        [StructLayout(LayoutKind.Sequential)] struct PowerStatus { public byte Ac, Flags, Percent, Saver; public int SecondsLeft, SecondsFull; }
        [StructLayout(LayoutKind.Sequential)] struct InterfaceData { public int Size; public Guid Class; public int Flags; public IntPtr Reserved; }
        [DllImport("kernel32.dll")] static extern bool GetSystemPowerStatus(out PowerStatus status);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] input, int inputSize, byte[] output, int outputSize, out int got, IntPtr overlapped);
        [DllImport("setupapi.dll", SetLastError = true)] static extern IntPtr SetupDiGetClassDevsW(ref Guid c, IntPtr enumerator, IntPtr parent, uint flags);
        [DllImport("setupapi.dll", SetLastError = true)] static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr device, ref Guid c, int index, ref InterfaceData data);
        [DllImport("setupapi.dll", SetLastError = true)] static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr set, ref InterfaceData data, IntPtr detail, int size, out int needed, IntPtr device);
        [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

        const uint QueryTag = 0x294040, QueryInformation = 0x294044, QueryStatus = 0x29404C;
        const uint Unknown = 0xFFFFFFFF;
        static bool _logged;

        public static BatteryReading Read()
        {
            var r = new BatteryReading(); bool found = false; uint state = 0;
            try { foreach (var path in Paths()) if (ReadOne(path, r, ref state)) found = true; }
            catch (Exception e) { if (!_logged) { _logged = true; Log.Error("battery driver", e); } }   // asked every 5 seconds during a calibration: one line is enough

            PowerStatus w; bool known = GetSystemPowerStatus(out w);
            r.Present = found || (known && w.Flags != 255 && (w.Flags & 128) == 0);
            r.PluggedIn = known && w.Ac != 255 ? w.Ac == 1 : (state & 1) != 0;
            if (!r.Present) return r;
            r.Charging = found ? (state & 4) != 0 || (r.PluggedIn && r.RateMw > 0) : (w.Flags & 8) != 0;
            // Windows rounds this for the taskbar and for its own low battery actions, so the app uses the same number.
            if (known && w.Percent <= 100) r.Percent = w.Percent;
            else if (r.RemainingMwh != null && r.FullMwh > 0) r.Percent = Math.Min(100, (int)Math.Round(100.0 * r.RemainingMwh.Value / r.FullMwh.Value));
            if (!r.PluggedIn)
            {
                if (known && w.SecondsLeft > 0) r.MinutesLeft = w.SecondsLeft / 60;
                else if (r.RateMw < 0 && r.RemainingMwh != null) r.MinutesLeft = (int)Math.Min(24 * 60, r.RemainingMwh.Value * 60 / -r.RateMw.Value);
            }
            return r;
        }

        static List<string> Paths()
        {
            var list = new List<string>(); var battery = new Guid("72631e54-78a4-11d0-bcf7-00aa00b7b32a");
            var set = SetupDiGetClassDevsW(ref battery, IntPtr.Zero, IntPtr.Zero, 0x2 | 0x10);   // present devices, by interface
            if (set == new IntPtr(-1)) return list;
            try
            {
                var data = new InterfaceData { Size = Marshal.SizeOf(typeof(InterfaceData)) };
                for (int i = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref battery, i, ref data); i++)
                {
                    int size; SetupDiGetDeviceInterfaceDetailW(set, ref data, IntPtr.Zero, 0, out size, IntPtr.Zero);
                    if (size <= 4) continue;
                    var detail = Marshal.AllocHGlobal(size);
                    try
                    {
                        Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);   // the size Windows expects of the fixed part; the path starts at byte 4
                        if (SetupDiGetDeviceInterfaceDetailW(set, ref data, detail, size, out size, IntPtr.Zero)) list.Add(Marshal.PtrToStringUni(new IntPtr(detail.ToInt64() + 4)));
                    }
                    finally { Marshal.FreeHGlobal(detail); }
                }
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
            return list;
        }

        // Adds one battery to the reading. False when the bay is empty or it is not the PC's own battery.
        static bool ReadOne(string path, BatteryReading r, ref uint state)
        {
            using (var h = Native.CreateFileW(path, 0x80000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))   // read access, no write access
            {
                if (h.IsInvalid) return false;
                var tag = Ask(h, QueryTag, new byte[4], 4);
                if (tag == null || BitConverter.ToUInt32(tag, 0) == 0) return false;
                var info = Ask(h, QueryInformation, Question(tag, 0, 12), 36);
                if (info == null) return false;
                uint abilities = BitConverter.ToUInt32(info, 0);
                if ((abilities & 0x80000000) == 0 || (abilities & 0x20000000) != 0) return false;   // a UPS on USB also shows up as a battery
                bool inMwh = (abilities & 0x40000000) == 0;
                if (inMwh) { Add(ref r.DesignMwh, info, 12); Add(ref r.FullMwh, info, 16); }
                uint cycles = BitConverter.ToUInt32(info, 32);
                if (cycles > 0 && cycles < 100000) r.CycleCount = (int)cycles;                     // 0 means that the battery does not count
                r.Chemistry = Chemistry(Encoding.ASCII.GetString(info, 8, 4));
                int got; var name = new byte[512];
                if (DeviceIoControl(h, QueryInformation, Question(tag, 6, 12), 12, name, name.Length, out got, IntPtr.Zero)) r.Maker = Maker(Encoding.Unicode.GetString(name, 0, got));

                var s = Ask(h, QueryStatus, Question(tag, 0, 20), 16);                             // no waiting: the time-out is zero
                if (s != null)
                {
                    uint now = BitConverter.ToUInt32(s, 0), volts = BitConverter.ToUInt32(s, 8); int rate = BitConverter.ToInt32(s, 12);
                    state |= now;
                    if (inMwh) Add(ref r.RemainingMwh, s, 4);
                    if (volts > 0 && volts != Unknown) r.Volts = Math.Round(volts / 1000.0, 2);
                    if (inMwh && rate != int.MinValue) r.RateMw = (r.RateMw ?? 0) + ((now & 2) != 0 ? -Math.Abs(rate) : rate);
                }
                return true;
            }
        }

        static byte[] Question(byte[] tag, int level, int size) { var q = new byte[size]; tag.CopyTo(q, 0); BitConverter.GetBytes(level).CopyTo(q, 4); return q; }
        static byte[] Ask(SafeFileHandle h, uint code, byte[] question, int size) { int got; var answer = new byte[size]; return DeviceIoControl(h, code, question, question.Length, answer, size, out got, IntPtr.Zero) && got == size ? answer : null; }
        static void Add(ref long? sum, byte[] from, int at) { uint v = BitConverter.ToUInt32(from, at); if (v > 0 && v != Unknown) sum = (sum ?? 0) + v; }

        internal static string Chemistry(string code)
        {
            code = (code ?? "").Trim('\0', ' ');
            switch (code.ToUpperInvariant()) { case "": return null; case "LION": case "LI-I": case "LIIO": return "Lithium-Ion"; case "LIP": case "LIPO": case "LI-P": return "Lithium Polymer"; default: return code; }
        }

        // Some batteries carry a filler word instead of a maker. Showing it as a name would only confuse.
        internal static string Maker(string name)
        {
            name = (name ?? "").Trim('\0', ' ');
            return name.Length == 0 || new[] { "Notebook", "Battery", "OEM", "Default", "Unknown", "Standard" }.Contains(name, StringComparer.OrdinalIgnoreCase) ? null : name;
        }
    }

    // When Windows acts by itself on a low battery. Only read, so that a calibration asks for the charger well before that.
    public sealed class BatteryLimits
    {
        [DllImport("powrprof.dll")] static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr scheme);
        [DllImport("powrprof.dll")] static extern uint PowerReadDCValueIndex(IntPtr root, ref Guid scheme, ref Guid group, ref Guid setting, out uint value);
        [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr p);

        public int? CriticalAt, CriticalAction, LowAt, LowAction;   // actions: 0 nothing, 1 sleep, 2 hibernate, 3 shut down

        public static BatteryLimits Read()
        {
            var l = new BatteryLimits(); IntPtr p;
            try
            {
                if (PowerGetActiveScheme(IntPtr.Zero, out p) != 0) return l;
                var scheme = (Guid)Marshal.PtrToStructure(p, typeof(Guid)); LocalFree(p);
                l.CriticalAt = Value(scheme, "9a66d8d7-4ff7-4ef9-b5a2-5a326ca2a469"); l.CriticalAction = Value(scheme, "637ea02f-bbcb-4015-8e2c-a1c7b9c0b546");
                l.LowAt = Value(scheme, "8183ba9a-e910-48da-8769-14ae6dc1170a"); l.LowAction = Value(scheme, "d8742dcb-3e6a-4b3c-b3fe-374623cdcf06");
            }
            catch (Exception e) { Log.Error("battery levels", e); }
            return l;
        }

        static int? Value(Guid scheme, string setting)
        {
            Guid group = new Guid("e73a048d-bf27-4f12-9731-8b2076e8891f"), id = new Guid(setting); uint v;
            return PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref group, ref id, out v) == 0 && v <= 100 ? (int?)v : null;
        }

        // The highest level at which Windows does something, and what it does. Both null when Windows did not say.
        public void First(out int? at, out int? action)
        {
            at = null; action = null;
            if (CriticalAt == null || CriticalAction == null) return;
            at = CriticalAction > 0 ? CriticalAt : 0; action = CriticalAction;
            if (LowAction > 0 && LowAt > at) { at = LowAt; action = LowAction; }
        }
    }

    // Acer's Smart Charging switch is in its AcerSense app. This only looks whether that app is here, so the directions fit this PC.
    static class AcerSense
    {
        static readonly Lazy<bool> Acer = new Lazy<bool>(() => {
            try { return Convert.ToString(Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\BIOS", "SystemManufacturer", "")).IndexOf("Acer", StringComparison.OrdinalIgnoreCase) >= 0; }
            catch { return false; }
        });
        internal static bool IsAcer { get { return Acer.Value; } }
        static readonly object Gate = new object(); static bool _here; static long _at;

        public static bool Installed()
        {
            lock (Gate)
            {
                if (_at == 0 || Math.Abs(Time.NowMs - _at) > 5 * 60000) { _here = Look(); _at = Time.NowMs; }
                return _here;
            }
        }

        static bool Look()
        {
            try
            {
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages"))
                    if (k != null && k.GetSubKeyNames().Any(Named)) return true;
                foreach (var path in new[] { @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall" })
                    using (var k = Registry.LocalMachine.OpenSubKey(path))
                        if (k != null) foreach (var n in k.GetSubKeyNames()) using (var s = k.OpenSubKey(n)) if (s != null && Named(s.GetValue("DisplayName") as string)) return true;
                return false;
            }
            catch (Exception e) { Log.Error("acersense", e); return true; }   // when it cannot be checked, do not claim that it is missing
        }

        static bool Named(string name) { return name != null && name.IndexOf("AcerSense", StringComparison.OrdinalIgnoreCase) >= 0; }
    }

    public sealed class CapacityPoint { public long From, To, Full, Design; }

    // The few numbers the app needs from Windows' battery report. The report itself holds serial numbers and is not kept.
    public sealed class BatteryReportData { public long MadeAt, ChangedAt; public long? FullMwh, DesignMwh; public int? DrainMw; public List<CapacityPoint> Points = new List<CapacityPoint>(); }

    // "powercfg /batteryreport", made in the background and kept for 30 minutes. A small copy on disk answers right after the app starts,
    // while a new report is being made.
    public static class BatteryReport
    {
        const long MaxAge = 30 * 60000, SavedMaxAge = 7 * 24 * 3600000L, Month = 30 * 24 * 3600000L;
        static readonly object Gate = new object(); static BatteryReportData _data; static Task _making; static long _triedAt;
        static string SavedPath { get { return Path.Combine(AppInfo.DataDir, "battery-report.json"); } }

        // The newest report there is, or null. Waits at most waitMs, and only when there is none at all.
        public static BatteryReportData Latest(int waitMs)
        {
            Task making; long now = Time.NowMs;
            lock (Gate)
            {
                if (_data == null) _data = Saved(now);
                bool old = _data == null || Math.Abs(now - _data.MadeAt) > MaxAge;
                if (old && (_making == null || _making.IsCompleted) && Math.Abs(now - _triedAt) > 60000) { _triedAt = now; _making = Task.Run(() => { var d = Make(); if (d != null) lock (Gate) _data = d; }); }
                making = _data == null ? _making : null;
            }
            if (making != null) making.Wait(waitMs);
            lock (Gate) return _data;
        }

        internal static void Forget() { Task t; lock (Gate) t = _making; if (t != null) t.Wait(); lock (Gate) { _data = null; _triedAt = 0; } }   // for tests: what a restart does

        static BatteryReportData Saved(long now)
        {
            try
            {
                var d = File.Exists(SavedPath) ? new JavaScriptSerializer().Deserialize<BatteryReportData>(File.ReadAllText(SavedPath, Encoding.UTF8)) : null;
                return d != null && d.Points != null && Math.Abs(now - d.MadeAt) < SavedMaxAge ? d : null;
            }
            catch (Exception e) { Log.Error("saved battery report", e); return null; }
        }

        static BatteryReportData Make()
        {
            var file = Path.Combine(AppInfo.DataDir, "battery-report.xml"); Process p = null;
            // The app may be closed in these few seconds. Then powercfg ends with it, because it would still write the file.
            EventHandler closing = (o, e) => { try { p?.Kill(); p?.WaitForExit(1000); } catch (Exception) { } Drop(file); };
            AppDomain.CurrentDomain.ProcessExit += closing;
            try
            {
                // One day of detail is enough: the capacity history is complete either way, and the report is ready sooner.
                var start = new ProcessStartInfo(Path.Combine(Known.Windows, @"System32\powercfg.exe"), "/batteryreport /xml /duration 1 /output \"" + file + "\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                using (p = Process.Start(start))
                {
                    p.BeginOutputReadLine(); p.BeginErrorReadLine();
                    if (!p.WaitForExit(20000)) { p.Kill(); p.WaitForExit(2000); throw new TimeoutException("powercfg took longer than 20 seconds"); }
                    if (p.ExitCode != 0) throw new IOException("powercfg ended with " + p.ExitCode);
                }
                BatteryReportData d; using (var f = File.OpenRead(file)) d = Parse(f, Time.NowMs);
                Json.Save(SavedPath, d);
                return d;
            }
            catch (Exception e) { Log.Error("battery report", e); return null; }
            finally { AppDomain.CurrentDomain.ProcessExit -= closing; Drop(file); }
        }

        // The report names the computer and the battery's serial number, so it never stays.
        static void Drop(string file) { try { File.Delete(file); } catch (Exception e) { Log.Error("battery report", e); } }

        internal static BatteryReportData Parse(Stream xml, long now)
        {
            XElement root; using (var x = XmlReader.Create(xml, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null })) root = XDocument.Load(x).Root;
            var d = new BatteryReportData { MadeAt = now };
            foreach (var b in All(root, "Battery")) { d.FullMwh = Sum(d.FullMwh, Number(Child(b, "FullChargeCapacity"))); d.DesignMwh = Sum(d.DesignMwh, Number(Child(b, "DesignCapacity"))); }

            double energy = 0, hours = 0;   // what the last 30 days on battery used, as Windows measured it
            foreach (var h in All(root, "HistoryEntry"))
            {
                long? from = Moment(h, "StartDate"), to = Moment(h, "EndDate"), full = Number((string)h.Attribute("FullChargeCapacity")), design = Number((string)h.Attribute("DesignCapacity"));
                if (from == null || to == null || to < from || !(full > 0) || !(design > 0)) continue;
                d.Points.Add(new CapacityPoint { From = from.Value, To = to.Value, Full = full.Value, Design = design.Value });
                if ((string)h.Attribute("BatteryChanged") == "1") d.ChangedAt = Math.Max(d.ChangedAt, from.Value);
                if (to < now - Month) continue;
                energy += Number((string)h.Attribute("ActiveDcEnergy")) ?? 0; hours += Hours((string)h.Attribute("ActiveDcTime"));
            }
            d.Points.Sort((a, b) => a.From.CompareTo(b.From));
            if (hours < 1)                  // hardly on battery lately: Windows' average since it was installed is better than nothing
            {
                var e = All(root, "RuntimeEstimates").Elements().FirstOrDefault(x => x.Name.LocalName == "FullChargeCapacity");
                energy = e == null ? 0 : Number(Child(e, "Capacity")) ?? 0; hours = e == null ? 0 : Hours(Child(e, "ActiveRuntime"));
            }
            double drain = hours > 0 ? energy / hours : 0;
            if (drain >= 1000 && drain <= 200000) d.DrainMw = (int)Math.Round(drain);
            return d;
        }

        static IEnumerable<XElement> All(XElement root, string name) { return root.Descendants().Where(e => e.Name.LocalName == name); }
        static string Child(XElement e, string name) { var c = e.Elements().FirstOrDefault(x => x.Name.LocalName == name); return c == null ? null : c.Value; }
        static long? Sum(long? a, long? b) { return b > 0 ? (a ?? 0) + b : a; }
        static long? Number(string s) { long v; return long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out v) ? v : (long?)null; }
        static long? Moment(XElement e, string name) { DateTime t; return DateTime.TryParse((string)e.Attribute(name), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out t) ? Time.Ms(t) : (long?)null; }
        static double Hours(string s) { try { return string.IsNullOrEmpty(s) ? 0 : XmlConvert.ToTimeSpan(s).TotalHours; } catch (FormatException) { return 0; } }
    }

    // Turns the numbers into plain words. No hardware, files or clock in here, so every case can be tested.
    public static class BatteryAdvice
    {
        const long Day = 24 * 3600000L;

        public static object Answer(BatteryReading r, BatteryReportData d, bool running, CalibrationResult last, bool acerSense, long now)
        {
            long? full = r.FullMwh ?? d?.FullMwh, design = r.DesignMwh ?? d?.DesignMwh;   // the battery itself first, Windows' report second
            int? health = r.Present ? BatteryReading.Health(full, design) : null, lasts = null; int low, high;
            if (r.Present && full > 0 && d?.DrainMw > 0) lasts = (int)Math.Round(full.Value * 60.0 / d.DrainMw.Value);
            bool? steady = Steady(r.Present ? d : null, full, design, last, now, out low, out high);

            string status, headline, detail; var tips = new List<object>();
            if (!r.Present) { status = "info"; headline = "No Battery Found"; detail = "Windows does not see a battery in this PC right now."; }
            else if (health == null) { status = "info"; headline = "Battery Capacity Is Unknown"; detail = "The battery does not say how much it can hold."; }
            else
            {
                status = health >= 80 ? "good" : health >= 60 ? "warning" : health >= 40 ? "serious" : "critical";
                if (steady == false && status == "good") status = "warning";
                headline = "Battery Holds " + health + "% Of Its Original Charge";
                detail = (lasts == null ? "" : "A full charge lasts about " + Duration(lasts.Value) + " at your usual use. ")
                    + (steady == false ? "This number is not steady. In the last 30 days it moved between " + low + "% and " + high + "%, so the battery is not measuring itself well."
                    : health >= 80 ? "The battery is in good shape."
                    : health >= 60 ? "That is normal wear for a PC battery."
                    : health >= 40 ? "It has lost about half of what it could hold when it was new."
                    : "It is worn out and holds only a small part of what it did when it was new.");
                Tips(tips, r, health.Value, lasts, steady, low, high, last, acerSense, now);
            }
            var why = running ? "A calibration is already running." : WhyNoCalibration(r);
            return new
            {
                present = r.Present, percent = r.Percent, pluggedIn = r.PluggedIn, charging = r.Charging, fullChargeMwh = r.Present ? full : null, designMwh = r.Present ? design : null, healthPercent = health,
                cycleCount = r.CycleCount, chemistry = r.Chemistry, maker = r.Maker, voltage = r.Volts, rateMw = r.RateMw, minutesLeft = r.MinutesLeft, estimateFullMinutes = lasts,
                status, headline, detail, tips, canCalibrate = why == null, calibrateBlockedReason = why,
                calibrateNote = why == null && Stopped(r) ? "Charging stops at " + r.Percent + "% right now. A calibration needs 100%, so it will wait until the battery charges again." : null,
                lastCalibration = last == null ? null : new { finishedAt = last.FinishedAt, beforeMwh = last.BeforeMwh, afterMwh = last.AfterMwh },
                remainingMwh = r.RemainingMwh, chargingStopped = Stopped(r), calibrating = running, reportPending = d == null && r.Present,
                reading = steady == null ? null : new { steady = steady.Value, lowPercent = low, highPercent = high, days = 30 }
            };
        }

        public static string WhyNoCalibration(BatteryReading r)
        {
            return !r.Present ? "There is no battery to calibrate." : r.Percent == null || !(r.FullMwh > 0) ? "This battery does not say how much it holds, so a calibration could not be checked." : null;
        }

        // The charger is in and the battery takes nothing. From 90% up that is normal: many laptops wait until there is room again.
        static bool Stopped(BatteryReading r) { return r.PluggedIn && !r.Charging && r.Percent < 90; }

        static void Tips(List<object> tips, BatteryReading r, int health, int? lasts, bool? steady, int low, int high, CalibrationResult last, bool acerSense, long now)
        {
            if (Stopped(r))
                tips.Add(!AcerSense.IsAcer
                    ? Tip("Charging Paused", "Check the charger and the battery limit in the manufacturer's utility. PC Care cannot change that limit.")
                    : r.Percent >= 75
                    ? Tip("Charging Stops At " + r.Percent + "%", "The charger is in, but the battery is not filling up. This usually means that Acer's Smart Charging is on. That is good for everyday use, because it slows down wear. Switch it off in the AcerSense app only when you need a full battery, for example before a calibration." + (acerSense ? "" : " " + NoAcerSense))
                    : Tip("Not Charging Right Now", "The charger is in, but the battery is not filling up. Check that the charger is pushed in all the way, and let the PC cool down if it is hot."));
            if (steady == false && last != null && now - last.FinishedAt < 90 * Day)
                tips.Add(Tip("Have The Battery Checked", "The reading still jumps after a calibration. One part of the battery may be weak. A service center can test it."));
            else if (steady == false)
                tips.Add(Tip("Calibrate Before You Buy A New One", (high - health >= 5 ? "The battery may hold more than it says now, because it said " + high + "% within the last 30 days." : "Within the last 30 days the battery also said " + low + "%, so its number cannot be trusted yet.") + " A calibration helps it measure again. Choose a day without an event."));
            if (lasts != null)
                tips.Add(Tip("At Live Events, Stay Plugged In", "On battery, a full charge lasts about " + Duration(lasts.Value) + " at your usual use, and less while you stream, record or export."));
            if (health < 60)
                tips.Add(Tip("Watch For Swelling", "An old battery can swell. If the touchpad or the bottom cover starts to lift, stop charging and have the battery checked."));
            tips.Add(Tip("Keep It Cool", "Heat wears a battery down. Keep the air vents free, above all when you edit or stream with the charger in."));
        }

        internal const string NoAcerSense = "AcerSense is not installed on this PC right now. It is Acer's own app, and it has to be installed before that switch can be used.";
        static object Tip(string title, string detail) { return new { title, detail }; }

        // A battery loses a few percent in a month. When its own number moves by 15 or more, it has lost track of itself.
        // False = not steady, null = too little to say. A finished calibration starts this count again.
        static bool? Steady(BatteryReportData d, long? full, long? design, CalibrationResult last, long now, out int low, out int high)
        {
            low = high = 0; if (d == null || !(design > 0)) return null;
            long since = Math.Max(Math.Max(now - 30 * Day, d.ChangedAt), last == null ? 0 : last.FinishedAt);
            var seen = d.Points.Where(x => x.From >= since).Select(x => x.Full).ToList(); if (full > 0) seen.Add(full.Value);
            if (seen.Count < 3) return null;
            low = BatteryReading.Health(seen.Min(), design) ?? 0; high = BatteryReading.Health(seen.Max(), design) ?? 0;
            return high - low < 15;
        }

        public static string Duration(int minutes)
        {
            if (minutes >= 30) minutes = (int)Math.Round(minutes / 5.0) * 5;
            int h = minutes / 60, m = minutes % 60; string hours = h + (h == 1 ? " hour" : " hours"), rest = m + (m == 1 ? " minute" : " minutes");
            return h == 0 ? rest : m == 0 ? hours : hours + " " + rest;
        }
    }

    public sealed class CalibrationResult { public long FinishedAt; public long? BeforeMwh, AfterMwh; }

    // Everything a calibration has to remember. It is saved as a file, so a closed app, sleep or a restart continues where it was.
    public sealed class CalibrationState
    {
        public string Step = "idle"; public int StepIndex;
        public long StartedAt, StepAt, SeenAt;                 // SeenAt: the last good reading
        public int? Percent; public bool PluggedIn;
        public long? FullMwh, DesignMwh, BeforeMwh, AfterMwh;
        public double RateMw; public int? TypicalMw;           // how fast the battery fills or empties now, and how fast it usually empties
        public long StillSince, IdleSince;                     // with the charger in: since when the percentage has not gone up, and since when nothing is charging
        public long RestUntil, RestLeft;                       // RestLeft is what remains of the rest while the charger is out
        public string Hold;                                    // why the battery is not filling up: limit, near-full or weak
        public bool RunDown, WentDown, Draining, Abandoned;    // RunDown: it has to be used a little first; WentDown: that was asked for in this step already
        public int Top;                                        // where charging ended: 100, or lower for a battery that does not get there
        public int DrainTo = 10; public int? WindowsAt, WindowsDoes;
        public CalibrationResult Last;

        public bool IsActive() { return Step == "charge" || Step == "rest" || Step == "drain" || Step == "recharge"; }
        public int LetGoAt() { return DrainTo - 3; }
        public CalibrationState Copy() { return (CalibrationState)MemberwiseClone(); }
    }

    // The steps of a calibration: charge, rest, drain, recharge. No hardware, files or clock in here: the same input gives the same answer.
    public static class CalibrationMachine
    {
        public const long Minute = 60000;
        const long Rest = 60 * Minute, Gap = 3 * Minute, TooLong = 3 * 24 * 60 * Minute;
        const int RunDownTo = 85;
        static readonly string[] Order = { "charge", "rest", "drain", "recharge", "done" };

        public static bool Knows(string step) { return step == "idle" || step == "stopped" || Order.Contains(step); }

        public static CalibrationState Start(BatteryReading r, BatteryLimits limits, int? typicalMw, CalibrationResult last, long now)
        {
            var n = new CalibrationState { StartedAt = now, SeenAt = now, Percent = r.Percent, PluggedIn = r.PluggedIn, FullMwh = r.FullMwh, DesignMwh = r.DesignMwh, BeforeMwh = r.FullMwh, TypicalMw = typicalMw, Last = last };
            SetLimits(n, limits); Go(n, "charge", now);
            return n;
        }

        // Ask for the charger 5% before Windows acts by itself, and never below 10%. Earlier still when Windows does not say when it acts.
        public static void SetLimits(CalibrationState n, BatteryLimits limits)
        {
            int? at, action; limits.First(out at, out action);
            if (at != null || n.WindowsAt == null) { n.WindowsAt = at; n.WindowsDoes = action; }
            n.DrainTo = n.WindowsAt == null ? 15 : Math.Max(10, n.WindowsAt.Value + 5);
        }

        public static CalibrationState Stop(CalibrationState s, long now)
        {
            if (!s.IsActive()) return s;
            var n = s.Copy(); int index = s.StepIndex; Go(n, "stopped", now); n.StepIndex = index;
            return n;
        }

        static void Go(CalibrationState n, string step, long now)
        {
            n.Step = step; n.StepIndex = Array.IndexOf(Order, step); n.StepAt = now;
            n.RestUntil = step == "rest" ? now + Rest : 0; n.RestLeft = 0; n.Hold = null; n.RunDown = n.WentDown = n.Draining = false; if (step == "charge") n.Top = 0;
        }

        // One look at the battery moves the calibration on, at most one step at a time.
        public static CalibrationState Next(CalibrationState s, BatteryReading r, long now)
        {
            if (!s.IsActive()) return s;
            if (now - s.SeenAt > TooLong) { var left = Stop(s, now); left.Abandoned = true; return left; }   // too long ago to be one calibration
            if (!r.Present || r.Percent == null) return s;                                                 // the battery can be missing for a moment after waking up
            var n = s.Copy(); int p = r.Percent.Value, was = s.Percent ?? p;
            bool gap = now - s.SeenAt > Gap || now < s.SeenAt;                                             // sleep, a closed app, a restart, or a changed clock
            n.SeenAt = now; n.Percent = p; n.PluggedIn = r.PluggedIn; n.FullMwh = r.FullMwh ?? s.FullMwh; n.DesignMwh = s.DesignMwh ?? r.DesignMwh;

            // A calm average for the time estimates: the real rate jumps with every app that wakes up.
            double rate = Math.Abs(r.RateMw ?? 0);
            n.RateMw = gap || s.PluggedIn != r.PluggedIn || s.RateMw < 1 ? rate : s.RateMw + (rate - s.RateMw) * 0.05;

            // What happened during a gap is unknown, so both counts start again after one.
            if (!r.PluggedIn) n.StillSince = n.IdleSince = 0;
            else
            {
                if (gap || !s.PluggedIn || s.StillSince == 0 || p > was) n.StillSince = now;
                if (r.Charging) n.IdleSince = 0; else if (gap || !s.PluggedIn || s.IdleSince == 0) n.IdleSince = now;
            }
            long still = r.PluggedIn ? now - n.StillSince : 0, idle = n.IdleSince > 0 ? now - n.IdleSince : 0;

            switch (n.Step)
            {
                case "charge":
                    Holding(n, r, p, still, idle);
                    if (Full(n, r, p, still, idle, Minute)) { n.Top = p; Go(n, "rest", now); }
                    break;

                case "rest":
                    int low = n.Top > 0 ? Math.Min(90, n.Top - 5) : 90;
                    if (p < low && was < low) Go(n, "charge", now);                                        // it was used on battery for a while: fill it up again
                    else if (n.RestLeft > 0) { if (r.PluggedIn) { n.RestUntil = now + n.RestLeft; n.RestLeft = 0; } }
                    else if (now >= n.RestUntil) Go(n, "drain", now);                                      // resting goes on while the PC sleeps or the app is closed
                    else if (!r.PluggedIn) { n.RestLeft = n.RestUntil - now; n.RestUntil = 0; }
                    else if (n.RestUntil - now > Rest) n.RestUntil = now + Rest;                           // the clock was set back
                    break;

                case "drain":
                    if (!r.PluggedIn) n.Draining = true;
                    // Two readings in a row, so one wrong number after waking up cannot end the step. A charger that comes a little early is fine.
                    if ((p <= n.DrainTo && was <= n.DrainTo) || (n.Draining && r.PluggedIn && s.PluggedIn && p <= n.DrainTo + 5)) Go(n, "recharge", now);
                    break;

                case "recharge":
                    Holding(n, r, p, still, idle);
                    if (Full(n, r, p, still, idle, 10 * Minute))                                              // the battery settles its new number in the first minutes
                    {
                        n.AfterMwh = r.FullMwh; n.Last = new CalibrationResult { FinishedAt = now, BeforeMwh = n.BeforeMwh, AfterMwh = n.AfterMwh };
                        Go(n, "done", now);
                    }
                    break;
            }
            return n;
        }

        // Full is when charging has ended at 100%. An old battery may end a little lower or never report the end, so a long standstill counts too.
        // One that stops between 90% and 95% again, after it was used a little, does not get any fuller.
        static bool Full(CalibrationState n, BatteryReading r, int p, long still, long idle, long settle)
        {
            return r.PluggedIn && (p >= 95 || (p >= 90 && n.WentDown && !n.RunDown && n.Hold != "weak")) && ((p >= 100 && idle >= settle) || (still >= 15 * Minute && idle >= 5 * Minute) || still >= 40 * Minute);
        }

        // The charger is in, but the battery is not getting fuller.
        static void Holding(CalibrationState n, BatteryReading r, int p, long still, long idle)
        {
            bool held = r.PluggedIn && p < 95 && (idle >= 3 * Minute || still >= 20 * Minute);
            n.Hold = !held ? null : r.RateMw < -500 ? "weak" : p >= 90 ? "near-full" : "limit";
            // Between 90% and 95% many laptops do not start charging at all. Going down a little first gets it moving.
            if (n.Hold == "near-full" && !n.WentDown) n.RunDown = n.WentDown = true;
            if (p <= RunDownTo || p >= 95 || r.Charging) n.RunDown = false;
        }

        // Only while the battery is being used up, and for the last few percent in which the app asks for the charger. Below that Windows decides as always.
        public static bool KeepAwake(CalibrationState s)
        {
            return !s.PluggedIn && s.Percent > s.LetGoAt() && (s.Step == "drain" || (s.Step == "recharge" && s.Percent <= s.DrainTo));
        }

        // What the window shows. "live" is the newest reading and may be newer than the state.
        public static object View(CalibrationState s, BatteryReading live, bool acerSense, long now)
        {
            bool seen = live != null && live.Percent != null; int? percent = seen ? live.Percent : s.IsActive() ? s.Percent : null;
            int p = percent ?? 0; bool plugged = seen ? live.PluggedIn : s.PluggedIn, charging = seen && live.Charging;
            string title, message, needs = "none"; var warnings = new List<string>(); int? eta = null;
            switch (s.Step)
            {
                case "charge": case "recharge":
                    bool first = s.Step == "charge", low = !first && p <= s.DrainTo;
                    if (s.RunDown && plugged) { needs = "unplug"; title = "Unplug For A Short While"; message = "The battery stays at " + p + "%, because this PC does not start charging so close to full. Unplug the charger, use the PC until it shows " + RunDownTo + "%, then plug it in again."; }
                    else if (s.RunDown) { needs = "wait"; title = "Use The Battery For A While"; message = "Keep using the PC until it shows " + RunDownTo + "%. Then plug the charger in again."; }
                    else if (!plugged && low) { needs = "plug"; title = "Plug In The Charger Now"; message = "The battery is at " + p + "%. Plug in the charger and leave it in until the battery is full. " + Acts(s); }
                    else if (!plugged) { needs = "plug"; title = "Plug In The Charger"; message = first ? "The battery has to reach 100% first. It is at " + p + "% now." : "The battery is at " + p + "%. Leave the charger in until it reaches 100%."; }
                    else if (s.Hold == "weak") { title = "The Charger Cannot Keep Up"; message = "The PC uses more power than the charger gives, so the battery is not filling up. Close heavy apps for a while, and use the charger that came with the PC."; }
                    else if (s.Hold == "limit")
                    {
                        title = "Charging Stopped At " + p + "%";
                        message = !AcerSense.IsAcer
                            ? "Charging has paused. Check the charger and the charge limit in the manufacturer's utility. Calibration needs a full charge."
                            : p >= 75
                            ? "The charger is in, but the battery stays at " + p + "%. This usually means that Acer's Smart Charging is on. Switch it off in the AcerSense app, and the calibration goes on by itself. You can switch it on again afterwards."
                            : "The charger is in, but the battery stays at " + p + "%. Check that the charger is pushed in all the way, and let the PC cool down if it is hot. If that does not help, look for Smart Charging in the AcerSense app and switch it off.";
                        if (AcerSense.IsAcer && !acerSense) warnings.Add(BatteryAdvice.NoAcerSense);
                    }
                    else if (s.Hold == "near-full") { needs = "wait"; title = "As Full As It Gets"; message = "The battery stops at " + p + "%, also after it was used a little. The next step starts by itself in a while. Leave the charger in."; }
                    else if (p < 95 && !charging) { needs = "wait"; title = "Waiting For Charging To Start"; message = "The charger is in, but the battery is not charging yet. This can take a few minutes."; }
                    else
                    {
                        needs = "wait"; eta = ChargeMinutes(s, p, charging, now);
                        title = first ? "Charging To 100%" : p >= 100 && !charging ? "Checking The New Reading" : "Charging Back To 100%";
                        message = first ? "Leave the charger in. You can keep working. The next step starts by itself." : "Leave the charger in until the app says it is finished. You can keep working.";
                    }
                    break;

                case "rest":
                    long left = Math.Max(0, s.RestLeft > 0 ? s.RestLeft : s.RestUntil - now); int minutes = (int)Math.Ceiling(left / (double)Minute); eta = minutes;
                    if (plugged) { needs = "wait"; title = "Letting The Battery Rest"; message = "The battery is full. Leave the charger in for one hour, so the battery can settle. You can keep working."; }
                    else { needs = "plug"; title = "Plug The Charger Back In"; message = "The battery still has to rest for " + BatteryAdvice.Duration(Math.Max(1, minutes)) + " with the charger in."; }
                    break;

                case "drain":
                    var early = s.WindowsAt == null ? " That is earlier than usual, because Windows did not say at which level it acts by itself." : s.DrainTo > 10 ? " That is earlier than usual, because Windows itself acts at " + s.WindowsAt + "% on this PC." : "";
                    eta = DrainMinutes(s, p, plugged);
                    if (plugged && s.Draining) { needs = "unplug"; title = "Unplug The Charger"; message = "With the charger in, the battery does not go down. Unplug it to go on. The app asks for it again at " + s.DrainTo + "%." + early; }
                    else if (plugged) { needs = "unplug"; title = "Unplug The Charger"; message = "Save your work first. Then unplug the charger and keep using the PC. It stays awake by itself, and the app asks for the charger again at " + s.DrainTo + "%." + early; }
                    else if (p <= s.DrainTo + 5) { needs = "wait"; title = "Get The Charger Ready"; message = "The battery is at " + p + "%. Save your work now. The app asks for the charger at " + s.DrainTo + "%." + early; }
                    else { needs = "wait"; title = "Using Up The Battery"; message = "Leave the charger out until the app asks for it at " + s.DrainTo + "%. You can keep working. The PC stays awake by itself." + early; }
                    warnings.Add("Save your work often. An old battery can run out earlier than it says.");
                    warnings.Add("Keep the lid open. Closing it puts the PC to sleep, and then the battery hardly goes down.");
                    break;

                case "done": title = "Calibration Finished"; message = Result(s); break;
                case "stopped": title = "Calibration Stopped"; message = (s.Abandoned ? "It was left alone for more than 3 days. " : "") + "Nothing was changed on the PC. You can start again any time."; break;
                default:
                    title = "Calibrate The Battery"; message = "A calibration helps the battery measure itself again, so its percentage can be trusted. It cannot bring back lost capacity. It takes about 5 to 7 hours, mostly waiting, and you can keep working.";
                    warnings.Add("Choose a day without an event. The battery goes down to " + s.DrainTo + "% on the way.");
                    break;
            }
            if (s.IsActive() && !seen) warnings.Add("The battery cannot be read right now. The calibration waits until it can.");
            return new
            {
                active = s.IsActive(), step = s.Step, stepIndex = s.StepIndex, startedAt = Stamp(s.StartedAt), stepStartedAt = Stamp(s.StepAt), percent, pluggedIn = plugged, needs, title, message,
                restUntil = Stamp(s.RestUntil), etaMinutes = eta, before = Capacity(s.BeforeMwh, s.DesignMwh), after = Capacity(s.AfterMwh, s.DesignMwh), warnings,
                drainTo = s.DrainTo, stayingAwake = seen && KeepAwake(s)
            };
        }

        static long? Stamp(long ms) { return ms > 0 ? ms : (long?)null; }
        static object Capacity(long? full, long? design) { return full == null ? null : new { fullChargeMwh = full, healthPercent = BatteryReading.Health(full, design) }; }

        static string Acts(CalibrationState s)
        {
            switch (s.WindowsAt > 0 ? s.WindowsDoes : null)
            {
                case 1: return "At " + s.WindowsAt + "% Windows puts the PC to sleep by itself.";
                case 2: return "At " + s.WindowsAt + "% Windows saves everything and turns the PC off by itself.";
                case 3: return "At " + s.WindowsAt + "% Windows shuts the PC down by itself, so save your work now.";
                default: return "Save your work now, because the PC switches off when the battery is empty.";
            }
        }

        // Read again weeks later the number may be another one, so this says when it was.
        static string Result(CalibrationState s)
        {
            var at = Time.FromMs(s.StepAt > 0 ? s.StepAt : Time.NowMs).ToLocalTime(); var end = "When it finished on " + at.ToString(at.Year == DateTime.Now.Year ? "MMM d" : "MMM d, yyyy", CultureInfo.InvariantCulture) + ", the battery ";
            int? after = BatteryReading.Health(s.AfterMwh, s.DesignMwh), before = BatteryReading.Health(s.BeforeMwh, s.DesignMwh);
            if (after == null) return "All steps are done, but the battery did not say how much it holds now.";
            if (before == null) return end + "said it holds " + after + "% of its original charge.";
            if (Math.Abs(after.Value - before.Value) < 3) return end + "still said it holds about " + after + "% of its original charge. Its percentage was already close, or it did not take a new measurement.";
            return end + "said it holds " + after + "% of its original charge. Before, it said " + before + "%. Nothing was repaired or lost: the battery measured itself again.";
        }

        // Time left in this step. Null when there is nothing real to work it out from.
        static int? DrainMinutes(CalibrationState s, int p, bool plugged)
        {
            double rate = !plugged && s.RateMw > 1000 ? s.RateMw : s.TypicalMw ?? 0;
            return rate > 0 && s.FullMwh > 0 ? Calm(s.FullMwh.Value * Math.Max(0, p - s.DrainTo) / 100.0 / rate * 60) : (int?)null;
        }

        static int? ChargeMinutes(CalibrationState s, int p, bool charging, long now)
        {
            if (p >= 100 && !charging) return s.IdleSince > 0 ? (int?)Math.Max(0, (int)Math.Ceiling(((s.Step == "charge" ? 1 : 10) * Minute - (now - s.IdleSince)) / (double)Minute)) : null;
            if (!charging || s.RateMw < 1000 || !(s.FullMwh > 0)) return null;
            double fast = Math.Max(0, 80 - p), slow = 100 - Math.Max(80, p);   // the last fifth fills up about half as fast
            return Calm(s.FullMwh.Value * (fast + 2 * slow) / 100.0 / s.RateMw * 60);
        }

        static int Calm(double minutes) { return minutes > 30 ? (int)Math.Round(minutes / 5) * 5 : (int)Math.Ceiling(minutes); }
    }

    // Runs the calibration on one thread of its own, because a request to stay awake belongs to the thread that made it.
    public static class Calibration
    {
        // Tests put a made-up battery, clock and awake switch here.
        internal static Func<BatteryReading> Read = BatteryDevice.Read;
        internal static Func<BatteryLimits> Limits = BatteryLimits.Read;
        internal static Func<long> Now = () => Time.NowMs;
        internal static Action<bool> StayAwake = SetAwake;
        internal static int PollMs = 5000;

        static readonly object Gate = new object();
        static readonly AutoResetEvent Hurry = new AutoResetEvent(false);
        static readonly Action<string, object> Silent = new RpcContext().Emit;
        static volatile Action<string, object> _emit = Silent;
        static CalibrationState _state; static Thread _runner; static string _shown;
        static string FilePath { get { return Path.Combine(AppInfo.DataDir, "calibration.json"); } }

        [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);
        // "Do not fall asleep" for the calling thread, or the end of that. The screen may still switch off. Windows also drops it when the thread or the app ends.
        internal static void SetAwake(bool on) { if (SetThreadExecutionState(on ? 0x80000001 : 0x80000000) == 0) Log.Write("battery", "Windows refused the request to stay awake"); }

        public static object State(RpcContext ctx)
        {
            Listen(ctx); var r = Read();
            lock (Gate)
            {
                var s = Current();
                if (!s.IsActive()) { s = s.Copy(); if (s.Step == "idle") CalibrationMachine.SetLimits(s, Limits()); }   // tells beforehand how far down it will go
                return View(s, r);
            }
        }

        public static object Start(RpcContext ctx)
        {
            Listen(ctx); var r = Read(); var report = BatteryReport.Latest(0);
            lock (Gate)
            {
                if (!Current().IsActive())      // pressing Start twice shows the one that is running
                {
                    var why = BatteryAdvice.WhyNoCalibration(r); if (why != null) throw new UserError(why);
                    _state = CalibrationMachine.Start(r, Limits(), report?.DrainMw, _state.Last, Now()); _shown = null;
                    Save(); Current();
                    Log.Write("battery", "calibration started at " + r.Percent + "%, full charge " + r.FullMwh + " mWh, drain to " + _state.DrainTo + "%");
                }
                return View(_state, r);
            }
        }

        public static object Stop(RpcContext ctx)
        {
            Listen(ctx); bool was; Thread runner;
            lock (Gate)
            {
                was = Current().IsActive(); runner = _runner;
                if (was) { _state = CalibrationMachine.Stop(_state, Now()); Save(); Log.Write("battery", "calibration stopped by the user"); }
            }
            if (runner != null) { Hurry.Set(); runner.Join(5000); }    // the PC may sleep again before the window hears "stopped"
            var view = State(ctx); if (was) Tell(view);
            return view;
        }

        // For battery.get, which the health page asks at every start: this also picks up a calibration that was running when the app closed.
        public static bool Running(out CalibrationResult last) { lock (Gate) { var s = Current(); last = s.Last; return s.IsActive(); } }

        // For tests: what closing the app does. The file stays as it is.
        internal static void Forget()
        {
            Thread runner; lock (Gate) { _state = new CalibrationState(); runner = _runner; }
            if (runner != null) { Hurry.Set(); runner.Join(); }
            lock (Gate) { _state = null; _shown = null; }
        }

        // Events go to whoever asked last. A request from another module brings the silent default along; that must not replace the window.
        static void Listen(RpcContext ctx) { if (ctx != null && ctx.Emit != null && ctx.Emit != Silent) _emit = ctx.Emit; }
        static void Tell(object view) { try { _emit("battery.calibration", view); } catch (Exception e) { Log.Error("calibration event", e); } }
        static object View(CalibrationState s, BatteryReading r) { return CalibrationMachine.View(s, r, AcerSense.Installed(), Now()); }

        // Call inside the lock. Reads the file once, and makes sure that an active calibration has its thread.
        static CalibrationState Current()
        {
            if (_state == null)
            {
                _state = new CalibrationState();
                try
                {
                    var s = File.Exists(FilePath) ? new JavaScriptSerializer().Deserialize<CalibrationState>(File.ReadAllText(FilePath, Encoding.UTF8)) : null;
                    if (s != null && CalibrationMachine.Knows(s.Step) && (s.Percent != null || !s.IsActive())) _state = s;
                }
                catch (Exception e) { Log.Error("calibration file", e); }
                if (_state.IsActive()) CalibrationMachine.SetLimits(_state, Limits());
            }
            if (_state.IsActive() && (_runner == null || !_runner.IsAlive)) { _runner = new Thread(Run) { IsBackground = true, Name = "Battery calibration" }; _runner.Start(); }
            return _state;
        }

        static void Save() { try { Json.Save(FilePath, _state); } catch (Exception e) { Log.Error("calibration file", e); } }

        static void Run()
        {
            bool awake = false;
            try
            {
                while (true)
                {
                    var r = Read(); bool want; object view;
                    lock (Gate)
                    {
                        if (!_state.IsActive()) { _runner = null; return; }
                        _state = CalibrationMachine.Next(_state, r, Now());
                        want = r.Percent != null && CalibrationMachine.KeepAwake(_state);   // never hold the PC awake without knowing how empty the battery is
                        view = View(_state, r); var text = Json.Write(view);
                        if (text == _shown) view = null; else { _shown = text; Save(); }
                        if (_state.Step == "done") Finished(_state);
                    }
                    if (want != awake) { StayAwake(want); awake = want; }
                    if (view != null) Tell(view);
                    Hurry.WaitOne(PollMs);
                }
            }
            catch (Exception e) { Log.Error("calibration", e); }
            finally { if (awake) StayAwake(false); }
        }

        static void Finished(CalibrationState s)
        {
            try { Journal.Add("battery", "Battery Calibration Finished", "Full charge before: " + Amount(s.BeforeMwh, s.DesignMwh) + ". After: " + Amount(s.AfterMwh, s.DesignMwh) + "."); }
            catch (Exception e) { Log.Error("calibration journal", e); }
        }

        static string Amount(long? mwh, long? design)
        {
            if (mwh == null) return "unknown";
            var health = BatteryReading.Health(mwh, design);
            return mwh.Value.ToString("N0", CultureInfo.InvariantCulture) + " mWh" + (health == null ? "" : " (" + health + "% of new)");
        }
    }
}
