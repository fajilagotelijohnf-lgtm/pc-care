// Live numbers for the dashboard: processor, memory, drive, graphics, network, battery and the busiest apps.
// The window asks every 2 seconds, so everything here is a short question to Windows itself. Nothing is written and nothing is woken up.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace LaptopCare
{
    public static class Live
    {
        static readonly object Gate = new object();
        static Sample _last; static object _answer;

        public static void Register() { Rpc.On("live.get", (a, c) => Get()); }

        // Counters that only grow. Two samples and the time between them give the rates.
        sealed class Sample
        {
            public long At, Idle, Busy;                                                // processor time of all threads together, in 100 ns
            public byte[] Drive; public Dictionary<ulong, long[]> Traffic; public Dictionary<long, Proc> Procs;
        }

        static object Get()
        {
            lock (Gate)
            {
                double age = _last == null ? double.MaxValue : Seconds(_last.At, Stopwatch.GetTimestamp());
                if (_answer != null && age < 0.5) return _answer;                       // two callers at once: a rate over a few milliseconds would be noise
                if (age > 15) { Counters.Open(); Gpu.Read(50); _last = Take(); Thread.Sleep(100); }   // first call or a hidden window: measure now, not over the gap
                var now = Take();
                _answer = Answer(_last, now); _last = now;
                return _answer;
            }
        }

        static double Seconds(long from, long to) { return (to - from) / (double)Stopwatch.Frequency; }
        static double Percent(double part, double whole) { return whole <= 0 ? 0 : Math.Round(Math.Max(0, Math.Min(100, part * 100 / whole)), 1); }

        static readonly HashSet<string> Failed = new HashSet<string>();
        // A source that does not work on this PC is noted once and left out, not reported every 2 seconds.
        static void Note(string part, Exception e) { lock (Failed) if (!Failed.Add(part)) return; Log.Error("live " + part, e); }
        static V Try<V>(string part, Func<V> read) { try { return read(); } catch (Exception e) { Note(part, e); return default(V); } }

        static Sample Take()
        {
            long idle, kernel, user; Win.GetSystemTimes(out idle, out kernel, out user);   // kernel time includes idle time
            return new Sample { At = Stopwatch.GetTimestamp(), Idle = idle, Busy = kernel + user - idle, Drive = Try("drive", ReadDrive), Traffic = Try("network", Net.Traffic), Procs = Try("processes", Processes) ?? new Dictionary<long, Proc>() };
        }

        static object Answer(Sample a, Sample b)
        {
            double seconds = Seconds(a.At, b.At), cpu = Percent(b.Busy - a.Busy, (b.Busy - a.Busy) + (b.Idle - a.Idle));
            var memory = Memory(); long used = memory.Total - memory.Available;
            var counters = Try("counters", Counters.Read) ?? new Counters.Reading();

            double? diskPercent = null; long? diskRead = null, diskWrite = null;
            if (a.Drive != null && b.Drive != null)
            {
                double clock = BitConverter.ToInt64(b.Drive, 56) - BitConverter.ToInt64(a.Drive, 56);   // the drive's own clock, in 100 ns like its idle time
                if (clock > 0) diskPercent = Percent(clock - (BitConverter.ToInt64(b.Drive, 32) - BitConverter.ToInt64(a.Drive, 32)), clock);
                diskRead = Rate(BitConverter.ToInt64(a.Drive, 0), BitConverter.ToInt64(b.Drive, 0), seconds); diskWrite = Rate(BitConverter.ToInt64(a.Drive, 8), BitConverter.ToInt64(b.Drive, 8), seconds);
            }

            long? down = null, up = null;
            if (a.Traffic != null && b.Traffic != null)
            {
                down = up = 0; long[] before;
                foreach (var n in b.Traffic) if (a.Traffic.TryGetValue(n.Key, out before)) { down += Rate(before[0], n.Value[0], seconds); up += Rate(before[1], n.Value[1], seconds); }
            }

            var cards = Try("graphics", () => Gpu.Read(40)) ?? new List<Gpu.Reading>();
            var card = cards.OrderByDescending(g => g.Card.Dedicated).FirstOrDefault();   // the real graphics card when there is one
            double cpuTime = seconds * 1e7 * Environment.ProcessorCount;
            return new
            {
                at = Time.NowMs, cpuPercent = cpu, cpuMhz = counters.SpeedPercent == null || Device.BaseMhz() == null ? (int?)null : (int)Math.Round(Device.BaseMhz().Value * counters.SpeedPercent.Value / 100), cpuTempC = counters.Celsius, cpuHeldBack = HeldBack(cpu, counters),
                memoryUsedBytes = used, memoryTotalBytes = memory.Total, memoryPercent = Percent(used, memory.Total), memoryCompressedBytes = b.Procs.Values.Where(Squeezed).Sum(p => p.Private), diskPercent, diskReadBps = diskRead, diskWriteBps = diskWrite,
                gpuPercent = card == null ? null : card.Percent, gpuTempC = card == null ? null : card.Celsius, gpuMemoryUsedBytes = card == null ? null : card.MemoryBytes, gpuName = card == null ? null : Device.Tidy(card.Card.Name), gpuAsleep = card == null ? (bool?)null : card.Asleep,
                gpus = cards.Select(g => new { name = Device.Tidy(g.Card.Name), role = g.Card.Dedicated ? "Dedicated" : "Integrated", percent = g.Percent, tempC = g.Celsius, asleep = g.Asleep }).ToList(),
                netDownBps = down, netUpBps = up, processes = b.Procs.Count, battery = Battery(),
                topMemory = Top(b.Procs.Values.Where(p => !Squeezed(p)), p => p.Private).Select(x => new { name = x.Name, bytes = (long)x.Value, count = x.Count }).ToList(),
                topCpu = Top(b.Procs.Values, p => CpuSince(a.Procs, p)).Select(x => new { name = x.Name, percent = Percent(x.Value, cpuTime), count = x.Count }).Where(x => x.percent > 0).ToList()
            };
        }

        static long Rate(long before, long after, double seconds) { return after < before || seconds <= 0 ? 0 : (long)((after - before) / seconds); }

        // True when Windows slows the processor to cool it, or when a busy processor cannot even reach its normal speed.
        // "% Performance Limit" and event 37 are no use for this: on processors with small and large cores they always report a limit.
        internal static bool? HeldBack(double cpuPercent, Counters.Reading r)
        {
            if (r.Cooling == true) return true;
            if (cpuPercent >= 60 && r.FastestPercent != null) return r.FastestPercent < 90;
            return r.Cooling;
        }

        internal struct MemoryState { public long Total, Available; }
        internal static MemoryState Memory()
        {
            var b = new byte[64]; b[0] = 64;
            return Win.GlobalMemoryStatusEx(b) ? new MemoryState { Total = BitConverter.ToInt64(b, 8), Available = BitConverter.ToInt64(b, 16) } : new MemoryState();
        }

        static object Battery()
        {
            var b = new byte[32]; var s = new byte[12]; bool ok = Win.CallNtPowerInformation(5, IntPtr.Zero, 0, b, b.Length) == 0; Win.GetSystemPowerStatus(s);
            bool present = ok && b[1] != 0, discharging = b[3] != 0; int rate = BitConverter.ToInt32(b, 16); uint left = BitConverter.ToUInt32(b, 20);
            return new
            {
                present, percent = present && s[2] <= 100 ? s[2] : (int?)null, pluggedIn = ok ? b[0] != 0 : s[0] == 1, charging = present && b[2] != 0,
                rateMw = present && rate != int.MinValue ? rate : (int?)null, minutesLeft = present && discharging && left != 0 && left != uint.MaxValue ? (int)(left / 60) : (int?)null
            };
        }

        // ---- Drive ----

        static SafeFileHandle _drive;
        static byte[] ReadDrive()
        {
            // The physical drive Windows is on, not a partition of it. This handle cannot read or change anything on the drive.
            if (_drive == null || _drive.IsInvalid) _drive = Device.OpenDrive(Device.SystemDriveNumber());
            var o = new byte[88]; int got;
            return !_drive.IsInvalid && Win.DeviceIoControl(_drive, 0x70020, null, 0, o, o.Length, out got, IntPtr.Zero) ? o : null;
        }

        // ---- Apps ----

        internal sealed class Proc { public long Id, Parent, Created, Cpu, Private; public string File; public App App; }
        // One program file. The friendly name is read from the file only when the program makes it into a list.
        internal sealed class App { public string Path, File; string _name; public string Name { get { return _name ?? (_name = FriendlyName(File, Path)); } } }
        internal sealed class Total { public string Name; public double Value; public int Count; }

        static readonly Dictionary<string, App> Apps = new Dictionary<string, App>(StringComparer.OrdinalIgnoreCase);
        static Dictionary<long, Proc> _running = new Dictionary<long, Proc>();
        static IntPtr _list; static int _listSize = 1 << 20;

        static Dictionary<long, Proc> Processes()
        {
            const int TooSmall = unchecked((int)0xC0000004); int needed, rc;
            if (_list == IntPtr.Zero) _list = Marshal.AllocHGlobal(_listSize);
            while ((rc = Win.NtQuerySystemInformation(5, _list, _listSize, out needed)) == TooSmall)
            {
                Marshal.FreeHGlobal(_list); _list = IntPtr.Zero; _listSize = Math.Max(needed, _listSize) + (256 << 10); _list = Marshal.AllocHGlobal(_listSize);
            }
            if (rc != 0) throw new InvalidOperationException("process list 0x" + rc.ToString("x"));
            var all = new Dictionary<long, Proc>(); long p = _list.ToInt64();
            while (true)
            {
                var e = new IntPtr(p); long id = Marshal.ReadInt64(e, 80);
                if (id != 0)                                                           // 0 is the idle time, not a program
                {
                    long created = Marshal.ReadInt64(e, 32); Proc known; var x = new Proc { Id = id, Created = created, Parent = Marshal.ReadInt64(e, 88), Cpu = Marshal.ReadInt64(e, 40) + Marshal.ReadInt64(e, 48), Private = Marshal.ReadInt64(e, 8) };
                    if (_running.TryGetValue(id, out known) && known.Created == created) { x.File = known.File; x.App = known.App; }
                    else { int length = Marshal.ReadInt16(e, 56); x.File = length > 0 ? Marshal.PtrToStringUni(Marshal.ReadIntPtr(e, 64), length / 2) : "Process " + id; }
                    all[id] = x;
                }
                int next = Marshal.ReadInt32(e, 0); if (next == 0) break; p += next;
            }
            foreach (var x in all.Values) if (x.App == null) x.App = AppOf(Owner(x, all));
            return _running = all;
        }

        // WebView2 is the browser engine that other apps show their windows with. Its memory belongs to the app that started it.
        internal static Proc Owner(Proc p, Dictionary<long, Proc> all)
        {
            Proc parent; var x = p;
            for (int i = 0; i < 8 && x.File.Equals("msedgewebview2.exe", StringComparison.OrdinalIgnoreCase); i++)
            {
                if (!all.TryGetValue(x.Parent, out parent) || parent.Created > x.Created) return p;   // the starter is gone and its number was given to someone else
                x = parent;
            }
            return x;
        }

        static App AppOf(Proc p)
        {
            if (p.App != null) return p.App;
            var path = ImagePath(p.Id); App app; var key = path ?? p.File;
            if (!Apps.TryGetValue(key, out app)) Apps[key] = app = new App { Path = path, File = p.File };
            return app;
        }

        // Where Windows keeps rarely used memory of all apps, made smaller. It is not an app and nobody can close it, so it is not listed as one.
        static bool Squeezed(Proc p) { return p.File == "Memory Compression"; }

        // A program that started since the last look has used all its time since then.
        internal static double CpuSince(Dictionary<long, Proc> before, Proc p)
        {
            Proc was; if (before.Count == 0) return 0;                                 // the last look failed, so there is nothing to compare with
            return before.TryGetValue(p.Id, out was) && was.Created == p.Created ? Math.Max(0, p.Cpu - was.Cpu) : p.Cpu;
        }

        // Adds processes up by program, then joins programs that share one name. Only the largest are named, because a name means opening the file.
        internal static List<Total> Top(IEnumerable<Proc> procs, Func<Proc, double> value)
        {
            return procs.GroupBy(p => p.App).Select(g => new { g.Key, Value = g.Sum(value), Count = g.Count() }).Where(x => x.Value > 0).OrderByDescending(x => x.Value).Take(24)
                .GroupBy(x => x.Key.Name).Select(g => new Total { Name = g.Key, Value = g.Sum(x => x.Value), Count = g.Sum(x => x.Count) }).OrderByDescending(x => x.Value).Take(8).ToList();
        }

        // The full path of any running program, also those of Windows itself, without opening the process.
        static string ImagePath(long id)
        {
            const int Chars = 2048; var name = Marshal.AllocHGlobal(Chars * 2); var ask = Marshal.AllocHGlobal(24);
            try
            {
                int got; Marshal.WriteInt64(ask, 0, id); Marshal.WriteInt64(ask, 8, 0); Marshal.WriteInt16(ask, 10, unchecked((short)(Chars * 2 - 2))); Marshal.WriteIntPtr(ask, 16, name);
                if (Win.NtQuerySystemInformation(88, ask, 24, out got) != 0) return null;
                int length = (ushort)Marshal.ReadInt16(ask, 8); return length == 0 ? null : DosPath(Marshal.PtrToStringUni(name, length / 2));
            }
            finally { Marshal.FreeHGlobal(name); Marshal.FreeHGlobal(ask); }
        }

        static Dictionary<string, string> _volumes;
        // \Device\HarddiskVolume3\Windows\x.exe -> C:\Windows\x.exe
        static string DosPath(string path)
        {
            if (!path.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase)) return null;
            if (_volumes == null)
            {
                _volumes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var letter in Environment.GetLogicalDrives().Select(d => d.Substring(0, 2))) { var sb = new StringBuilder(512); if (Win.QueryDosDeviceW(letter, sb, sb.Capacity) != 0) _volumes[sb.ToString()] = letter; }
            }
            int end = path.IndexOf('\\', 8); string drive;
            return end > 0 && _volumes.TryGetValue(path.Substring(0, end), out drive) ? drive + path.Substring(end) : null;
        }

        // Programs whose own description is missing or would mean nothing to the owner.
        static readonly Dictionary<string, string> PlainNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "System", "Windows" }, { "Registry", "Windows" }, { "Secure System", "Windows" }, { "Memory Compression", "Windows" }, { "svchost.exe", "Windows Services" },
            { "explorer.exe", "File Explorer And Taskbar" }, { "dwm.exe", "Windows Desktop Display" }, { "MsMpEng.exe", "Microsoft Defender Antivirus" }, { "audiodg.exe", "Windows Sound" },
            { "SearchIndexer.exe", "Windows Search" }, { "SearchHost.exe", "Windows Search" }, { "TiWorker.exe", "Windows Update" }, { "TrustedInstaller.exe", "Windows Update" }, { "WmiPrvSE.exe", "Windows System Information" },
            { "NVDisplay.Container.exe", "NVIDIA Display Driver" }
        };

        internal static string FriendlyName(string file, string path)
        {
            string name; if (PlainNames.TryGetValue(file, out name)) return name;
            if (path != null)
                try
                {
                    var v = FileVersionInfo.GetVersionInfo(path);
                    name = Device.Tidy(v.FileDescription); if (name == null || name.Length > 50) name = Device.Tidy(v.ProductName);
                }
                catch (Exception) { }                                                  // store apps may not let us read their files; the file name will do
            if (name == null || name.Length > 50) name = file;
            return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name.Substring(0, name.Length - 4) : name;
        }

        // ---- Processor speed and temperature, from Windows' own performance counters ----

        internal static class Counters
        {
            internal sealed class Reading { public double? SpeedPercent, FastestPercent, Celsius; public bool? Cooling; }
            static Task _opening; static IntPtr _query, _speed, _heat, _limit;

            // The first use of the counters can take over a second, so they open in the background and their numbers appear once ready.
            public static void Open()
            {
                if (_opening != null) return;
                _opening = Task.Run(() =>
                {
                    try
                    {
                        IntPtr q; if (Win.PdhOpenQueryW(null, IntPtr.Zero, out q) != 0) return;
                        Win.PdhAddEnglishCounterW(q, @"\Processor Information(*)\% Processor Performance", IntPtr.Zero, out _speed);
                        Win.PdhAddEnglishCounterW(q, @"\Thermal Zone Information(*)\High Precision Temperature", IntPtr.Zero, out _heat);
                        Win.PdhAddEnglishCounterW(q, @"\Thermal Zone Information(*)\% Passive Limit", IntPtr.Zero, out _limit);
                        Win.PdhCollectQueryData(q); _query = q;
                    }
                    catch (Exception e) { Note("opening counters", e); }
                });
            }

            // True once opening has finished, also on a PC where the counters turned out not to work.
            public static bool WaitOpened(int ms) { Open(); return _opening.Wait(ms); }

            public static Reading Read()
            {
                var r = new Reading(); if (_opening == null || !_opening.IsCompleted || _query == IntPtr.Zero) return r;
                if (Win.PdhCollectQueryData(_query) == 0)
                {
                    foreach (var v in Values(_speed))
                    {
                        if (v.Key == "_Total") r.SpeedPercent = v.Value;
                        else if (!v.Key.EndsWith("_Total") && (r.FastestPercent == null || v.Value > r.FastestPercent)) r.FastestPercent = v.Value;
                    }
                    r.Celsius = Believable(Values(_heat).Select(v => v.Value), Seen);
                    var limits = Values(_limit); if (limits.Count > 0) r.Cooling = limits.Any(v => v.Value < 100);
                }
                long now = Time.NowMs; r.SpeedPercent = Speed.Or(r.SpeedPercent, now); r.FastestPercent = Fastest.Or(r.FastestPercent, now); r.Celsius = Heat.Or(r.Celsius, now);
                return r;
            }

            // About one look in several hundred comes back empty. The last good value stands in for up to 10 seconds, so the window does not flicker.
            internal sealed class Steady
            {
                double? _value; long _at;
                public double? Or(double? value, long now) { if (value != null) { _value = value; _at = now; } return value ?? (now - _at <= 10000 ? _value : null); }
            }
            static readonly Steady Speed = new Steady(), Fastest = new Steady(), Heat = new Steady();

            static readonly HashSet<double> Seen = new HashSet<double>();
            // The counter is in tenths of a kelvin. Some laptops report a fixed made-up value there, so a cool reading only counts once it has been seen to move.
            internal static double? Believable(IEnumerable<double> tenthsOfKelvin, HashSet<double> seen)
            {
                var hottest = tenthsOfKelvin.Select(k => Math.Round(k / 10 - 273.15)).Where(c => c > 15 && c < 115).DefaultIfEmpty(0).Max();
                if (hottest == 0) return null;
                if (seen.Count < 2) seen.Add(hottest);
                return hottest >= 40 || seen.Count > 1 ? hottest : (double?)null;
            }

            static List<KeyValuePair<string, double>> Values(IntPtr counter)
            {
                const uint Double = 0x200, NoCap = 0x8000, MoreData = 0x800007D2; int size = 0, count; var list = new List<KeyValuePair<string, double>>();
                if (counter == IntPtr.Zero || Win.PdhGetFormattedCounterArrayW(counter, Double | NoCap, ref size, out count, IntPtr.Zero) != MoreData) return list;
                var b = Marshal.AllocHGlobal(size);
                try
                {
                    if (Win.PdhGetFormattedCounterArrayW(counter, Double | NoCap, ref size, out count, b) == 0)
                        for (int i = 0; i < count; i++)
                        {
                            var item = new IntPtr(b.ToInt64() + i * 24); int status = Marshal.ReadInt32(item, 8);
                            if (status == 0 || status == 1) list.Add(new KeyValuePair<string, double>(Marshal.PtrToStringUni(Marshal.ReadIntPtr(item)), BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item, 16))));
                        }
                }
                finally { Marshal.FreeHGlobal(b); }
                return list;
            }
        }

        // ---- Graphics, from the same kernel statistics Task Manager shows ----
        // NVIDIA's own library was tried first: it cannot see the built-in graphics, counts memory the driver keeps for itself,
        // and one question took 1.2 seconds because the card was just waking up.

        internal static class Gpu
        {
            internal sealed class Card { public string Name, DeviceId; public bool Dedicated; public long Luid; public int Engines, Segments; public uint Node; public long[] Ran; public long RanAt; }
            internal sealed class Reading { public Card Card; public bool Asleep; public double? Percent, Celsius; public long? MemoryBytes; }

            static readonly object CardsGate = new object(); static List<Card> _cards; static long _cardsAt;
            static Task _asking; static volatile List<Reading> _latest = new List<Reading>(); static long _latestAt;

            // Windows holds this answer back for up to 1.3 seconds while a sleeping card powers up. So the question runs on its own thread,
            // the caller waits only a moment, and a late answer is used the next time.
            public static List<Reading> Read(int waitMs)
            {
                if (_asking == null || _asking.IsCompleted) _asking = Task.Run(() =>
                {
                    try { _latest = Cards().Select(Ask).ToList(); Interlocked.Exchange(ref _latestAt, Time.NowMs); }
                    catch (Exception e) { lock (CardsGate) _cards = null; Note("graphics reading", e); }
                });
                _asking.Wait(waitMs);
                return Time.NowMs - Interlocked.Read(ref _latestAt) < 10000 ? _latest : new List<Reading>();
            }

            static Reading Ask(Card c)
            {
                var r = new Reading { Card = c, Asleep = PowerState(c.Node) > 1 }; long now = Stopwatch.GetTimestamp();
                if (r.Asleep) { r.Percent = 0; c.RanAt = now; return r; }               // a card without power does nothing, and must not be woken to ask
                var ran = Enumerable.Range(0, c.Engines).Select(i => Number(Statistics(c.Luid, 5, i), 24)).ToArray();
                double span = Seconds(c.RanAt, now) * 1e7;
                // The busiest engine is what Task Manager shows as the card's use: 3D, video encoding and so on each count alone.
                if (c.Ran != null && c.Ran.Length == ran.Length && ran.Length > 0) r.Percent = Percent(ran.Select((v, i) => v - c.Ran[i]).Max(), span);
                c.Ran = ran; c.RanAt = now;
                if (c.Dedicated) r.MemoryBytes = Enumerable.Range(0, c.Segments).Select(i => Statistics(c.Luid, 3, i)).Where(s => s != null && BitConverter.ToInt32(s, 24 + 40) == 0).Sum(s => Number(s, 24 + 16));
                r.Celsius = Temperature(c.Luid);
                return r;
            }

            static long Number(byte[] answer, int at) { return answer == null ? 0 : BitConverter.ToInt64(answer, at); }

            // Question 0 is about the card, 3 about one part of its memory, 5 about one engine.
            static byte[] Statistics(long luid, int question, int index)
            {
                var q = new byte[808]; BitConverter.GetBytes(question).CopyTo(q, 0); BitConverter.GetBytes(luid).CopyTo(q, 4); BitConverter.GetBytes(index).CopyTo(q, 800);
                return Win.D3DKMTQueryStatistics(q) == 0 ? q : null;
            }

            static double? Temperature(long luid)
            {
                var open = new Win.OpenCard { Luid = luid }; if (Win.D3DKMTOpenAdapterFromLuid(ref open) != 0) return null;
                try { var b = Info(open.Handle, 62, new byte[64]); double c = b == null ? 0 : BitConverter.ToUInt32(b, 56) / 10.0; return c > 10 && c < 120 ? Math.Round(c) : (double?)null; }
                finally { Win.D3DKMTCloseAdapter(ref open.Handle); }
            }

            static byte[] Info(uint card, int question, byte[] data)
            {
                var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
                try { var q = new Win.CardQuestion { Card = card, Question = question, Data = pin.AddrOfPinnedObject(), Size = data.Length }; return Win.D3DKMTQueryAdapterInfo(ref q) == 0 ? data : null; }
                finally { pin.Free(); }
            }

            // 1 is on, 2 to 4 are stages of asleep. Windows keeps this itself, so asking does not wake the card.
            static int PowerState(uint node)
            {
                var key = new Win.DeviceKey { Group = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), Id = 32 }; var b = new byte[56]; int size = b.Length; uint type;
                return node != 0 && Win.CM_Get_DevNode_PropertyW(node, ref key, out type, b, ref size, 0) == 0 ? BitConverter.ToInt32(b, 4) : 1;
            }

            // The graphics cards in this PC. Looked up again every 5 minutes, because a driver update gives them new numbers.
            public static List<Card> Cards()
            {
                lock (CardsGate)
                {
                    if (_cards != null && Time.NowMs - _cardsAt < 5 * 60000) return _cards;
                    const int Max = 32, Size = 20; var found = Marshal.AllocHGlobal(Max * Size); var list = new List<Card>();
                    try
                    {
                        var all = new Win.CardList { Count = Max, Cards = found }; if (Win.D3DKMTEnumAdapters2(ref all) != 0) return list;
                        for (int i = 0; i < all.Count; i++)
                        {
                            uint handle = (uint)Marshal.ReadInt32(found, i * Size); long luid = Marshal.ReadInt64(found, i * Size + 4);
                            try
                            {
                                var kind = Info(handle, 15, new byte[4]); int flags = kind == null ? 0 : BitConverter.ToInt32(kind, 0);
                                const int Renders = 1, Software = 4, HybridDedicated = 16, HybridBuiltIn = 32; if ((flags & Renders) == 0 || (flags & Software) != 0) continue;
                                var about = Statistics(luid, 0, 0); var texts = Info(handle, 8, new byte[2080]); var id = DeviceId(handle); uint node = 0;
                                if (id != null) Win.CM_Locate_DevNodeW(out node, id, 0);
                                bool nvidia = id != null && id.IndexOf("VEN_10DE", StringComparison.OrdinalIgnoreCase) >= 0; var was = _cards == null ? null : _cards.FirstOrDefault(x => x.Luid == luid);
                                list.Add(new Card
                                {
                                    Name = texts == null ? "Graphics" : Encoding.Unicode.GetString(texts, 0, 520).Split('\0')[0], DeviceId = id, Dedicated = (flags & HybridDedicated) != 0 || (nvidia && (flags & HybridBuiltIn) == 0),
                                    Luid = luid, Segments = about == null ? 0 : BitConverter.ToInt32(about, 24), Engines = about == null ? 0 : BitConverter.ToInt32(about, 28), Node = node, Ran = was == null ? null : was.Ran, RanAt = was == null ? 0 : was.RanAt
                                });
                            }
                            finally { Win.D3DKMTCloseAdapter(ref handle); }
                        }
                    }
                    finally { Marshal.FreeHGlobal(found); }
                    _cards = list; _cardsAt = Time.NowMs;
                    return list;
                }
            }

            // \REGISTRY\MACHINE\SYSTEM\ControlSet001\Enum\PCI\VEN_10DE...\4&b65...\Device Parameters -> PCI\VEN_10DE...\4&b65...
            static string DeviceId(uint card)
            {
                var text = Marshal.AllocHGlobal(2048); var length = Marshal.AllocHGlobal(4);
                try
                {
                    Marshal.WriteInt32(length, 1024); var q = new byte[24]; BitConverter.GetBytes(1).CopyTo(q, 4); BitConverter.GetBytes(text.ToInt64()).CopyTo(q, 8); BitConverter.GetBytes(length.ToInt64()).CopyTo(q, 16);
                    if (Info(card, 41, q) == null) return null;
                    var key = Marshal.PtrToStringUni(text); int from = key.IndexOf(@"\Enum\", StringComparison.OrdinalIgnoreCase), to = key.LastIndexOf('\\');
                    return from < 0 || to <= from + 6 ? null : key.Substring(from + 6, to - from - 6);
                }
                finally { Marshal.FreeHGlobal(text); Marshal.FreeHGlobal(length); }
            }
        }

        // ---- Network ----

        internal static class Net
        {
            internal sealed class Adapter { public ulong Luid; public Guid Id; public string Name, Description, Kind; public bool Connected; public long BitsPerSecond; }
            const int Row = 1352;

            // Real adapters only. Windows also lists a dozen virtual ones, the loopback and filter layers, which would count the same bytes again.
            public static List<Adapter> Adapters()
            {
                IntPtr table; var list = new List<Adapter>(); if (Win.GetIfTable2(out table) != 0) return list;
                try
                {
                    for (int i = 0; i < Marshal.ReadInt32(table); i++)
                    {
                        var r = new IntPtr(table.ToInt64() + 8 + (long)i * Row); const int Hardware = 1, Filter = 2;
                        if ((Marshal.ReadByte(r, 1152) & (Hardware | Filter)) != Hardware) continue;
                        int type = Marshal.ReadInt32(r, 1128), medium = Marshal.ReadInt32(r, 1140);
                        list.Add(new Adapter
                        {
                            Luid = (ulong)Marshal.ReadInt64(r), Id = (Guid)Marshal.PtrToStructure(new IntPtr(r.ToInt64() + 12), typeof(Guid)), Name = Marshal.PtrToStringUni(new IntPtr(r.ToInt64() + 28)), Description = Marshal.PtrToStringUni(new IntPtr(r.ToInt64() + 542)),
                            Kind = type == 71 ? "Wi-Fi" : medium == 10 ? "Bluetooth" : type == 6 ? "Ethernet" : "Other", Connected = Marshal.ReadInt32(r, 1156) == 1 && Marshal.ReadInt32(r, 1164) == 1, BitsPerSecond = Marshal.ReadInt64(r, 1200)
                        });
                    }
                }
                finally { Win.FreeMibTable(table); }
                return list;
            }

            static ulong[] _known; static long _knownAt; static readonly IntPtr One = Marshal.AllocHGlobal(Row);
            // Bytes received and sent so far, by adapter. The full list is slow to make, so it is only looked up again every 30 seconds.
            public static Dictionary<ulong, long[]> Traffic()
            {
                if (_known == null || Time.NowMs - _knownAt > 30000) { _known = Adapters().Select(a => a.Luid).ToArray(); _knownAt = Time.NowMs; }
                var map = new Dictionary<ulong, long[]>(); var empty = new byte[Row];
                foreach (var luid in _known)
                {
                    Marshal.Copy(empty, 0, One, Row); Marshal.WriteInt64(One, (long)luid);
                    if (Win.GetIfEntry2(One) == 0) map[luid] = new[] { Marshal.ReadInt64(One, 1208), Marshal.ReadInt64(One, 1280) };
                }
                return map;
            }
        }

        static class Win
        {
            [DllImport("kernel32.dll")] public static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
            [DllImport("kernel32.dll")] public static extern bool GlobalMemoryStatusEx([In, Out] byte[] status);
            [DllImport("kernel32.dll")] public static extern bool GetSystemPowerStatus([Out] byte[] status);
            [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern int QueryDosDeviceW(string letter, StringBuilder target, int size);
            [DllImport("kernel32.dll", SetLastError = true)] public static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] input, int inputSize, [Out] byte[] output, int outputSize, out int got, IntPtr overlapped);
            [DllImport("powrprof.dll")] public static extern uint CallNtPowerInformation(int level, IntPtr input, int inputSize, [Out] byte[] output, int outputSize);
            [DllImport("ntdll.dll")] public static extern int NtQuerySystemInformation(int what, IntPtr buffer, int size, out int needed);
            [DllImport("iphlpapi.dll")] public static extern int GetIfTable2(out IntPtr table);
            [DllImport("iphlpapi.dll")] public static extern int GetIfEntry2(IntPtr row);
            [DllImport("iphlpapi.dll")] public static extern void FreeMibTable(IntPtr table);
            [DllImport("pdh.dll", CharSet = CharSet.Unicode)] public static extern uint PdhOpenQueryW(string source, IntPtr user, out IntPtr query);
            [DllImport("pdh.dll", CharSet = CharSet.Unicode)] public static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr user, out IntPtr counter);
            [DllImport("pdh.dll")] public static extern uint PdhCollectQueryData(IntPtr query);
            [DllImport("pdh.dll", CharSet = CharSet.Unicode)] public static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint format, ref int size, out int count, IntPtr items);
            [StructLayout(LayoutKind.Sequential)] public struct CardList { public int Count; public IntPtr Cards; }
            [StructLayout(LayoutKind.Sequential)] public struct CardQuestion { public uint Card; public int Question; public IntPtr Data; public int Size; }
            [StructLayout(LayoutKind.Sequential, Pack = 4)] public struct OpenCard { public long Luid; public uint Handle; }
            [StructLayout(LayoutKind.Sequential, Pack = 4)] public struct DeviceKey { public Guid Group; public uint Id; }
            [DllImport("gdi32.dll")] public static extern int D3DKMTEnumAdapters2(ref CardList list);
            [DllImport("gdi32.dll")] public static extern int D3DKMTQueryAdapterInfo(ref CardQuestion question);
            [DllImport("gdi32.dll")] public static extern int D3DKMTQueryStatistics([In, Out] byte[] question);
            [DllImport("gdi32.dll")] public static extern int D3DKMTOpenAdapterFromLuid(ref OpenCard open);
            [DllImport("gdi32.dll")] public static extern int D3DKMTCloseAdapter(ref uint handle);
            [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] public static extern int CM_Locate_DevNodeW(out uint node, string id, uint flags);
            [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] public static extern int CM_Get_DevNode_PropertyW(uint node, ref DeviceKey key, out uint type, [Out] byte[] data, ref int size, uint flags);
        }
    }
}
