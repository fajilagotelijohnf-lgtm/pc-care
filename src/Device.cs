// What this PC is made of and whether its protection is on.
// Reads the board's own tables, the registry and a few Windows calls. It changes nothing and needs no admin rights.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace LaptopCare
{
    public static class Device
    {
        static readonly object Gate = new object();
        static Slow _slow; static long _slowAt, _slowFor;
        sealed class Slow { public object Gpus, Drives, Security; }

        public static void Register()
        {
            Rpc.On("device.get", (a, c) => Get(a.Bool("fresh")));
            Rpc.On("device.driveDetails", (a, c) => DriveDetails(c));
        }

        static object Get(bool fresh)
        {
            lock (Gate)
            {
                var parts = new Parts("device", 3500);
                // These take milliseconds and change while the window is open, so they are never cached.
                var volumes = parts.Start("volumes", Volumes, new List<object>());
                var displays = parts.Start("displays", Displays, new List<object>());
                var network = parts.Start("network", Network, new List<object>());
                if (fresh || _slow == null || Time.NowMs - _slowAt > _slowFor)
                {
                    var gpus = parts.Start("graphics", Gpus, new List<object>());
                    var drives = parts.Start("drives", Drives, new List<Drive>());
                    var verdicts = parts.Start("drive health", WindowsHealth, new List<Drive>());
                    var antivirus = parts.Start("antivirus", Antivirus, new Protection());
                    var encryption = parts.Start("encryption", Encryption, null, sta: true);
                    var update = parts.Start("last update", LastUpdate, null);
                    var firewall = parts.Start("firewall", Firewall, new Protection());
                    var tpm = parts.Start("tpm", Tpm, null);
                    var secureBoot = parts.Start("secure boot", SecureBoot, null);
                    var restart = parts.Start("restart", RestartPending, false);
                    _slow = new Slow
                    {
                        Gpus = gpus(), Drives = Describe(drives(), verdicts()),
                        Security = new
                        {
                            antivirus = antivirus().State, antivirusName = antivirus().Name, antivirusUpToDate = antivirus().UpToDate,
                            firewall = firewall().State, firewallOffFor = firewall().OffFor, secureBoot = secureBoot(), tpm = tpm(),
                            driveEncryption = encryption(), lastUpdateAt = update(), restartPending = restart()
                        }
                    };
                    // An answer with a missing part is only kept for a moment, so the next look gets the rest.
                    _slowAt = Time.NowMs; _slowFor = parts.Complete ? 10 * 60000 : 15000;
                }
                return new
                {
                    model = Model(), os = Os(), cpu = Cpu(), memory = Memory(), gpus = _slow.Gpus, drives = _slow.Drives,
                    volumes = volumes(), displays = displays(), network = network(), security = _slow.Security
                };
            }
        }

        // Runs each part on its own thread against one shared deadline: a slow or broken Windows service must not hold up the rest.
        internal sealed class Parts
        {
            static readonly Dictionary<string, Task> Running = new Dictionary<string, Task>();
            readonly Stopwatch _clock = Stopwatch.StartNew(); readonly string _area; readonly int _limitMs;
            public bool Complete = true;
            public Parts(string area, int limitMs) { _area = area; _limitMs = limitMs; }
            public Func<V> Start<V>(string name, Func<V> read, V otherwise, bool sta = false)
            {
                Task<V> task; var key = _area + " " + name;
                lock (Running)
                {
                    Task earlier; Running.TryGetValue(key, out earlier);
                    // A part that is still stuck from last time is waited for again, not started twice.
                    if (earlier != null && !earlier.IsCompleted) task = (Task<V>)earlier;
                    else
                    {
                        var done = new TaskCompletionSource<V>(); Running[key] = task = done.Task;
                        var thread = new Thread(() => { V v = otherwise; try { v = read(); } catch (Exception e) { Log.Error(key, e); } done.TrySetResult(v); }) { IsBackground = true };
                        if (sta) thread.SetApartmentState(ApartmentState.STA);
                        thread.Start();
                    }
                }
                return () =>
                {
                    if (task.Wait(Math.Max(0, _limitMs - (int)_clock.ElapsedMilliseconds))) return task.Result;
                    if (Complete) Log.Write(_area, name + " took too long and was left out");
                    Complete = false; return otherwise;
                };
            }
        }

        // ---- Model, Windows, processor, memory ----

        static object Model()
        {
            using (var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS"))
            {
                Func<string, string> s = n => Tidy(k == null ? null : k.GetValue(n) as string);
                return new { maker = s("SystemManufacturer") ?? "Unknown", name = s("SystemProductName") ?? "Unknown", family = s("SystemFamily"), biosVersion = s("BIOSVersion"), biosDate = Date(s("BIOSReleaseDate"), "MM/dd/yyyy") };
            }
        }

        static object Os()
        {
            using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
            {
                int build; int.TryParse(k.GetValue("CurrentBuild") as string, out build);
                var name = k.GetValue("ProductName") as string ?? "Windows";
                if (build >= 22000) name = name.Replace("Windows 10", "Windows 11");   // Windows 11 still calls itself 10 in this value
                var up = Win.GetTickCount64();
                return new
                {
                    name, version = k.GetValue("DisplayVersion") as string ?? "Unknown", build = build + "." + Convert.ToInt32(k.GetValue("UBR", 0)),
                    installedAt = Time.FromFileTime(Convert.ToInt64(k.GetValue("InstallTime", 0L))), bootAt = Time.NowMs - up, uptimeHours = Math.Round(up / 3600000.0, 1)
                };
            }
        }

        static object Cpu()
        {
            string name; using (var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0")) name = Tidy(k == null ? null : k.GetValue("ProcessorNameString") as string);
            var p = Board().FirstOrDefault(x => x.Type == 4);
            int cores = p == null ? 0 : p.Byte(0x23) == 255 ? p.Word(0x2A) : p.Byte(0x23), threads = p == null ? 0 : p.Byte(0x25) == 255 ? p.Word(0x2E) : p.Byte(0x25);
            int fastest = p == null ? 0 : p.Word(0x14);
            var usual = BaseMhz();
            return new { name = name ?? "Unknown", cores = cores > 0 ? cores : Environment.ProcessorCount, threads = threads > 0 ? threads : Environment.ProcessorCount, baseMhz = usual, maxMhz = fastest > (usual ?? 0) ? fastest : (int?)null };
        }

        static int? _baseMhz;
        // The processor's normal speed, the one Task Manager calls the base speed.
        internal static int? BaseMhz()
        {
            if (_baseMhz == null)
            {
                var b = new byte[24 * Environment.ProcessorCount];
                if (Win.CallNtPowerInformation(11, IntPtr.Zero, 0, b, b.Length) == 0) { int mhz = BitConverter.ToInt32(b, 4); if (mhz > 0) _baseMhz = mhz; }
            }
            return _baseMhz;
        }

        static object Memory()
        {
            var board = Board(); var array = board.FirstOrDefault(x => x.Type == 16 && x.Byte(5) == 3);
            var slots = board.Where(x => x.Type == 17).Select((x, i) =>
            {
                long bytes = SlotBytes(x); int speed = x.Word(0x20) > 0 ? x.Word(0x20) : x.Word(0x15);
                return new { slot = "Slot " + (i + 1), filled = bytes > 0, bytes = bytes > 0 ? bytes : (long?)null, type = bytes > 0 ? MemoryType(x.Byte(0x12)) : null, speedMhz = bytes > 0 && speed > 0 ? speed : (int?)null, maker = bytes > 0 ? Maker(x.Str(0x17)) : null };
            }).ToList();
            long max = array == null ? 0 : array.Dword(7) == 0x80000000 ? array.Qword(0x0F) : array.Dword(7) * 1024;
            long usable = Live.Memory().Total, installed = slots.Sum(s => s.bytes ?? 0);
            return new { totalBytes = installed > 0 ? installed : usable, usableBytes = usable, slotsTotal = slots.Count > 0 ? slots.Count : (int?)null, maxBytes = max > 0 ? max : (long?)null, slots };
        }

        internal static long SlotBytes(BoardItem x)
        {
            int size = x.Word(0x0C);
            if (size == 0 || size == 0xFFFF) return 0;                                 // empty, or the board does not know
            if (size == 0x7FFF) return (x.Dword(0x1C) & 0x7FFFFFFF) * 1048576L;        // 32 GB and more has its own field
            return (size & 0x8000) != 0 ? (size & 0x7FFF) * 1024L : size * 1048576L;
        }

        static string MemoryType(int code)
        {
            switch (code) { case 20: return "DDR"; case 21: return "DDR2"; case 24: return "DDR3"; case 26: return "DDR4"; case 29: return "LPDDR3"; case 30: return "LPDDR4"; case 34: return "DDR5"; case 35: return "LPDDR5"; default: return null; }
        }

        static string Maker(string s) { s = Tidy(s); return s == null || s.IndexOf("unknown", StringComparison.OrdinalIgnoreCase) >= 0 || s.IndexOf("not specified", StringComparison.OrdinalIgnoreCase) >= 0 ? null : s; }

        // One record of the SMBIOS tables, the list of parts that the board itself reports.
        internal sealed class BoardItem
        {
            public int Type; public byte[] Data; public List<string> Strings = new List<string>();
            public int Byte(int at) { return at < Data.Length ? Data[at] : 0; }
            public int Word(int at) { return at + 1 < Data.Length ? BitConverter.ToUInt16(Data, at) : 0; }
            public long Dword(int at) { return at + 3 < Data.Length ? BitConverter.ToUInt32(Data, at) : 0; }
            public long Qword(int at) { return at + 7 < Data.Length ? BitConverter.ToInt64(Data, at) : 0; }
            public string Str(int at) { int n = Byte(at); return n > 0 && n <= Strings.Count ? Strings[n - 1] : null; }
        }

        static List<BoardItem> _board;
        static List<BoardItem> Board()
        {
            if (_board == null)
            {
                const uint Rsmb = 0x52534D42; int size = Win.GetSystemFirmwareTable(Rsmb, 0, null, 0); var raw = new byte[Math.Max(0, size)];
                if (size > 0) Win.GetSystemFirmwareTable(Rsmb, 0, raw, size);
                _board = ParseBoard(raw);
            }
            return _board;
        }

        // Each record is a fixed part with its length in byte 1, followed by its texts, each ending in a zero, and one more zero.
        internal static List<BoardItem> ParseBoard(byte[] raw)
        {
            var list = new List<BoardItem>(); int p = 8;
            while (p + 4 <= raw.Length)
            {
                int length = raw[p + 1], s = p + length;
                if (length < 4 || s + 1 >= raw.Length) break;
                var item = new BoardItem { Type = raw[p], Data = new byte[length] }; Array.Copy(raw, p, item.Data, 0, length);
                if (raw[s] == 0) s++;
                else while (s < raw.Length && raw[s] != 0)
                    {
                        int end = Array.IndexOf(raw, (byte)0, s); if (end < 0) end = raw.Length;
                        item.Strings.Add(Encoding.ASCII.GetString(raw, s, end - s)); s = end + 1;
                    }
                list.Add(item);
                if (item.Type == 127) break;
                p = s + 1;
            }
            return list;
        }

        // ---- Graphics ----

        static List<object> Gpus()
        {
            var list = new List<object>();
            foreach (var card in Live.Gpu.Cards())
            {
                string driver = null, date = null; long? memory = null;
                using (var device = card.DeviceId == null ? null : Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\" + card.DeviceId))
                {
                    var key = device == null ? null : device.GetValue("Driver") as string;
                    using (var k = key == null ? null : Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\" + key))
                        if (k != null)
                        {
                            driver = k.GetValue("DriverVersion") as string; date = k.GetValue("DriverDate") as string;
                            // The older 32-bit value stops at 4 GB, so only this one is right for bigger cards.
                            var size = k.GetValue("HardwareInformation.qwMemorySize"); if (size is long && (long)size > 0) memory = (long)size;
                        }
                }
                list.Add(new
                {
                    name = Tidy(card.Name), vramBytes = card.Dedicated ? memory : null,   // built-in graphics borrow main memory and have none of their own
                    driver = card.DeviceId != null && card.DeviceId.IndexOf("VEN_10DE", StringComparison.OrdinalIgnoreCase) >= 0 ? NvidiaVersion(driver) : driver,
                    driverDate = Date(date, "M-d-yyyy"), role = card.Dedicated ? "Dedicated" : "Integrated"
                });
            }
            return list;
        }

        // NVIDIA's own number is the last five digits of the Windows one: 32.0.15.8157 is driver 581.57.
        internal static string NvidiaVersion(string windows)
        {
            var digits = (windows ?? "").Replace(".", "");
            return digits.Length < 5 || !digits.All(char.IsDigit) ? windows : digits.Substring(digits.Length - 5).Insert(3, ".");
        }

        // ---- Drives ----

        internal sealed class Drive
        {
            public int Number; public string Name, Kind, Health; public long Bytes; public bool Internal;
            public double? TemperatureC, WearPercent; public long? PowerOnHours, WrittenBytes, MediaErrors, CheckedAt;
            public bool Detailed { get { return TemperatureC != null && WearPercent != null && PowerOnHours != null; } }
        }

        static string DetailsPath { get { return Path.Combine(AppInfo.DataDir, "drive-details.json"); } }

        // What the drives say themselves, right now.
        static List<Drive> AskDrives()
        {
            var list = new List<Drive>();
            for (int i = 0; i < 16; i++) using (var h = OpenDrive(i)) if (!h.IsInvalid) { var d = ReadDrive(h, i); if (d != null) list.Add(d); }
            return list;
        }

        static List<Drive> Drives()
        {
            var list = AskDrives(); var saved = Json.Load(DetailsPath);
            if (saved != null) foreach (var d in list) AddSaved(d, saved);
            return list;
        }

        internal static void MergeDrives(List<Drive> drives, List<Drive> windows)
        {
            // Match by device number. USB products often report a different name or no geometry.
            foreach (var source in windows)
            {
                var drive = drives.FirstOrDefault(d => d.Number == source.Number);
                if (drive == null)
                {
                    if (!source.Internal && source.Bytes > 0) drives.Add(source);
                    continue;
                }
                if (source.Health != "Unknown") drive.Health = source.Health;
                if (!source.Internal)
                {
                    drive.Internal = false; drive.Kind = source.Kind;
                    if (!string.IsNullOrEmpty(source.Name)) drive.Name = source.Name;
                    if (source.Bytes > 0) drive.Bytes = source.Bytes;
                }
            }
        }

        static List<object> Describe(List<Drive> drives, List<Drive> verdicts)
        {
            MergeDrives(drives, verdicts);
            int windows = SystemDriveNumber();
            return drives.Select(d => (object)new
            {
                name = d.Name, bytes = d.Bytes, kind = d.Kind, health = d.Health, temperatureC = d.TemperatureC, wearPercent = d.WearPercent, powerOnHours = d.PowerOnHours, writtenBytes = d.WrittenBytes,
                checkedAt = d.CheckedAt, mediaErrors = d.MediaErrors, @internal = d.Internal, holdsWindows = d.Number == windows
            }).ToList();
        }

        // Opened without any access rights: enough to ask the drive about itself, not enough to read or change what is on it.
        internal static SafeFileHandle OpenDrive(int number) { return Native.CreateFileW(@"\\.\PhysicalDrive" + number, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero); }

        // The physical drive Windows is on.
        internal static int SystemDriveNumber()
        {
            using (var h = Native.CreateFileW(@"\\.\" + Known.SystemDrive.TrimEnd('\\'), 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
            {
                var o = new byte[12]; int got;
                return !h.IsInvalid && Win.DeviceIoControl(h, 0x2D1080, null, 0, o, o.Length, out got, IntPtr.Zero) ? BitConverter.ToInt32(o, 4) : 0;
            }
        }

        static Drive ReadDrive(SafeFileHandle h, int number)
        {
            int got; var o = new byte[1024];
            if (!Win.DeviceIoControl(h, 0x2D1400, Query(0), 12, o, o.Length, out got, IntPtr.Zero)) return null;
            int bus = BitConverter.ToInt32(o, 28), nameAt = BitConverter.ToInt32(o, 16);
            if (bus == 14 || bus == 15) return null;                                   // a mounted disk image is a file, not a drive
            var d = new Drive { Number = number, Name = nameAt > 0 && nameAt < got ? Tidy(Encoding.ASCII.GetString(o, nameAt, got - nameAt).Split('\0')[0]) : null, Internal = bus != 7 && bus != 12 && bus != 13, Health = "Unknown" };
            d.Name = d.Name ?? "Drive " + (number + 1);
            var seek = new byte[12]; bool spins = Win.DeviceIoControl(h, 0x2D1400, Query(7), 12, seek, seek.Length, out got, IntPtr.Zero) && seek[8] != 0;
            d.Kind = bus == 7 ? "USB Drive" : bus == 12 || bus == 13 ? "Memory Card" : bus == 17 ? "NVMe SSD" : spins ? "Hard Drive" : "SSD";
            var geometry = new byte[64]; if (Win.DeviceIoControl(h, 0x700A0, null, 0, geometry, geometry.Length, out got, IntPtr.Zero)) d.Bytes = BitConverter.ToInt64(geometry, 24);
            if (d.Bytes <= 0) return null;                                             // a card reader without a card
            if (bus == 17) ReadNvme(h, d);
            return d;
        }

        static byte[] Query(int property) { var q = new byte[12]; BitConverter.GetBytes(property).CopyTo(q, 0); return q; }

        // The drive's own health log. Windows hands it out without admin rights, so the owner is not asked for permission to see it.
        static void ReadNvme(SafeFileHandle h, Drive d)
        {
            const int Head = 8, Request = 40, LogSize = 512; int got;
            var q = new byte[Head + Request + LogSize]; var o = new byte[q.Length];
            int[] ask = { 50, 0, 3, 2, 2, 0, Request, LogSize };                       // protocol data; NVMe, log page, health page, 512 bytes after the request
            for (int i = 0; i < ask.Length; i++) BitConverter.GetBytes(ask[i]).CopyTo(q, i * 4);
            if (!Win.DeviceIoControl(h, 0x2D1400, q, q.Length, o, o.Length, out got, IntPtr.Zero) || got < Head + Request + LogSize) return;
            int at = Head + BitConverter.ToInt32(o, 24);
            if (at + LogSize <= o.Length) { ParseNvme(o, at, d); d.CheckedAt = Time.NowMs; }
        }

        internal static void ParseNvme(byte[] b, int at, Drive d)
        {
            int kelvin = BitConverter.ToUInt16(b, at + 1);
            if (kelvin > 233 && kelvin < 423) d.TemperatureC = kelvin - 273;
            d.WearPercent = b[at + 5];
            d.WrittenBytes = BitConverter.ToInt64(b, at + 48) * 512000;                // counted in thousands of 512-byte blocks
            d.PowerOnHours = BitConverter.ToInt64(b, at + 128);
            d.MediaErrors = BitConverter.ToInt64(b, at + 160);
            d.Health = b[at] == 0 ? "Healthy" : "Warning";                             // Windows' own verdict replaces this when it answers
        }

        // The same health status that Windows Settings shows, by drive number.
        static List<Drive> WindowsHealth()
        {
            var map = new List<Drive>();
            try
            {
                var options = new System.Management.EnumerationOptions { Timeout = TimeSpan.FromSeconds(3), ReturnImmediately = true, Rewindable = false };
                using (var search = new ManagementObjectSearcher(new ManagementScope(@"\\.\root\Microsoft\Windows\Storage"), new ObjectQuery("SELECT DeviceId, HealthStatus, FriendlyName, Size, BusType FROM MSFT_PhysicalDisk"), options))
                using (var found = search.Get())
                    foreach (ManagementObject o in found) using (o)
                        {
                            int n; if (!int.TryParse(Convert.ToString(o["DeviceId"]), out n)) continue;
                            int bus = Convert.ToInt32(o["BusType"]), health = o["HealthStatus"] == null ? -1 : Convert.ToInt32(o["HealthStatus"]);
                            map.Add(new Drive { Number = n, Internal = bus != 7 && bus != 12 && bus != 13, Kind = bus == 7 ? "USB Drive" : "Memory Card",
                                Name = Tidy(Convert.ToString(o["FriendlyName"])) ?? "Drive " + (n + 1), Bytes = Convert.ToInt64(o["Size"]),
                                Health = health == 0 ? "Healthy" : health == 1 ? "Warning" : health == 2 ? "Unhealthy" : "Unknown" });
                        }
            }
            catch (Exception e) { Log.Error("device drive health", e); }
            return map;
        }

        // Fills what the drive did not tell us itself from the last admin check.
        internal static void AddSaved(Drive d, Args saved)
        {
            if (d.Detailed) return;
            var s = saved.List("drives").FirstOrDefault(x => string.Equals(x.Str("name"), d.Name, StringComparison.OrdinalIgnoreCase));
            if (s == null) return;
            if (d.TemperatureC == null && s.Has("temperatureC")) d.TemperatureC = s.Num("temperatureC");
            if (d.WearPercent == null && s.Has("wearPercent")) d.WearPercent = s.Num("wearPercent");
            if (d.PowerOnHours == null && s.Has("powerOnHours")) d.PowerOnHours = s.Long("powerOnHours");
            if (d.WrittenBytes == null && s.Has("writtenBytes")) d.WrittenBytes = s.Long("writtenBytes");
            if (d.CheckedAt == null) d.CheckedAt = saved.Has("checkedAt") ? saved.Long("checkedAt") : (long?)null;
        }

        static object DriveDetails(RpcContext ctx)
        {
            var drives = AskDrives(); var windows = WindowsHealth(); MergeDrives(drives, windows);
            if (NeedsAdmin(drives)) AskAdmin(drives, args => Rpc.Invoke("admin.run", args, ctx));
            var shown = Describe(drives, windows);
            Json.Save(DetailsPath, new { checkedAt = Time.NowMs, drives = shown });
            lock (Gate) if (_slow != null) _slow.Drives = shown;
            return new { drives = shown };
        }

        // Windows only has to ask the owner for permission when a built-in drive did not answer without it.
        internal static bool NeedsAdmin(List<Drive> drives) { return drives.Any(d => d.Internal && !d.Detailed); }
        internal static bool NeedsAdmin() { return NeedsAdmin(AskDrives()); }

        internal static void AskAdmin(List<Drive> drives, Func<Args, object> run)
        {
            var answer = new Args(Json.Parse(Json.Write(run(new Args(new Dictionary<string, object> { { "tasks", new object[] { "drive-details" } } })))));
            var result = answer.List("results").FirstOrDefault(r => r.Str("id") == "drive-details");
            if (result != null && !result.Bool("ok") && result.Has("message")) throw new UserError(result.Str("message"));
            if (result == null || !result.Bool("ok") || result.Obj("data").List("drives").Count == 0) throw new UserError("The drive did not give its details.");
            var saved = new Args(new Dictionary<string, object> { { "checkedAt", Time.NowMs }, { "drives", result.Obj("data").Raw["drives"] } });
            foreach (var d in drives) AddSaved(d, saved);
        }

        static List<object> Volumes()
        {
            var list = new List<object>();
            foreach (var v in DriveInfo.GetDrives().Where(x => x.DriveType == DriveType.Fixed || x.DriveType == DriveType.Removable))
            {
                try { if (v.IsReady) list.Add(new { letter = v.Name.Substring(0, 2), label = Tidy(v.VolumeLabel), totalBytes = v.TotalSize, freeBytes = v.TotalFreeSpace, fileSystem = v.DriveFormat }); }
                catch (IOException) { }                                                // pulled out while we were looking
                catch (UnauthorizedAccessException) { }
            }
            return list;
        }

        // ---- Screens ----

        static List<object> Displays()
        {
            int paths = 0, modes = 0; byte[] p = null, m = null; int rc = 122;
            for (int attempt = 0; rc == 122 && attempt < 3; attempt++)                 // 122: a screen was plugged in between the two calls
            {
                if (Win.GetDisplayConfigBufferSizes(2, out paths, out modes) != 0) return new List<object>();
                p = new byte[paths * 72]; m = new byte[modes * 64]; rc = Win.QueryDisplayConfig(2, ref paths, p, ref modes, m, IntPtr.Zero);
            }
            if (rc != 0) return new List<object>();
            var monitors = Monitors(); var shown = new HashSet<string>(); var list = new List<object>();
            foreach (int at in Enumerable.Range(0, paths).Select(i => i * 72).OrderBy(o => BuiltIn(BitConverter.ToInt32(p, o + 36)) ? 0 : 1))
            {
                var source = DisplayText(p, at, BitConverter.ToInt32(p, at + 8), 1, 84, 20, 64);
                var name = DisplayText(p, at + 20, BitConverter.ToInt32(p, at + 28), 2, 420, 36, 128);
                bool builtIn = BuiltIn(BitConverter.ToInt32(p, at + 36));
                int mode = BitConverter.ToInt32(p, at + 12) & 0xFFFF; if (source == null || mode >= modes) continue;
                int width = BitConverter.ToInt32(m, mode * 64 + 16), height = BitConverter.ToInt32(m, mode * 64 + 20);
                double top = BitConverter.ToUInt32(p, at + 48), bottom = BitConverter.ToUInt32(p, at + 52);
                bool mirrored = !shown.Add(source);                                    // a second screen that shows the same picture
                Monitor info; monitors.TryGetValue(source, out info);
                list.Add(new
                {
                    name = builtIn ? "Built-In Screen" : name ?? "External Screen", width, height, hz = bottom > 0 ? (int)Math.Round(top / bottom) : 0, maxHz = mirrored ? null : MaxHz(source, width, height),
                    scalePercent = info == null ? (int?)null : info.Scale, primary = !mirrored && info != null && info.Primary, builtIn, mirrored
                });
            }
            return list;
        }

        // The panel inside the PC: Windows marks it "internal", or as an embedded connection.
        static bool BuiltIn(int technology) { return technology == unchecked((int)0x80000000) || technology == 6 || technology == 11 || technology == 13; }

        static string DisplayText(byte[] path, int adapterAt, int id, int kind, int size, int textAt, int textBytes)
        {
            var r = new byte[size]; BitConverter.GetBytes(kind).CopyTo(r, 0); BitConverter.GetBytes(size).CopyTo(r, 4); Array.Copy(path, adapterAt, r, 8, 8); BitConverter.GetBytes(id).CopyTo(r, 16);
            return Win.DisplayConfigGetDeviceInfo(r) == 0 ? Tidy(Encoding.Unicode.GetString(r, textAt, textBytes).Split('\0')[0]) : null;
        }

        static int? MaxHz(string source, int width, int height)
        {
            var mode = new byte[220]; BitConverter.GetBytes((short)220).CopyTo(mode, 68); int max = 0;
            for (int i = 0; Win.EnumDisplaySettingsExW(source, i, mode, 0); i++)
                if (BitConverter.ToInt32(mode, 172) == width && BitConverter.ToInt32(mode, 176) == height) max = Math.Max(max, BitConverter.ToInt32(mode, 184));
            return max > 1 ? max : (int?)null;
        }

        sealed class Monitor { public int Scale; public bool Primary; }
        static Dictionary<string, Monitor> Monitors()
        {
            var map = new Dictionary<string, Monitor>();
            // Without this Windows answers 100% to a program that did not say it understands scaling. It applies to this thread only.
            var before = Win.SetThreadDpiAwarenessContext(new IntPtr(-4));
            try
            {
                Win.MonitorProc each = (h, dc, rect, data) =>
                {
                    var info = new byte[104]; BitConverter.GetBytes(104).CopyTo(info, 0); uint x, y;
                    if (Win.GetMonitorInfoW(h, info) && Win.GetDpiForMonitor(h, 0, out x, out y) == 0)
                        map[Encoding.Unicode.GetString(info, 40, 64).Split('\0')[0]] = new Monitor { Scale = (int)Math.Round(x / 96.0 * 100), Primary = (info[36] & 1) != 0 };
                    return true;
                };
                Win.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, each, IntPtr.Zero); GC.KeepAlive(each);
            }
            finally { if (before != IntPtr.Zero) Win.SetThreadDpiAwarenessContext(before); }
            return map;
        }

        // ---- Network ----

        static List<object> Network()
        {
            var signal = WifiSignal();
            return Live.Net.Adapters().OrderByDescending(n => n.Connected).ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase).Select(n =>
            {
                int s; bool known = signal.TryGetValue(n.Id, out s);
                return (object)new { name = n.Name, description = Tidy(n.Description), kind = n.Kind, connected = n.Connected, speedMbps = n.Connected && n.BitsPerSecond > 0 ? Math.Round(n.BitsPerSecond / 1e6, n.BitsPerSecond < 1e8 ? 1 : 0) : (double?)null, signalPercent = n.Connected && known ? s : (int?)null };
            }).ToList();
        }

        // Signal strength from the one Wi-Fi question that does not touch location: the older one can make Windows ask the owner to share where they are.
        static Dictionary<Guid, int> WifiSignal()
        {
            var map = new Dictionary<Guid, int>(); uint version; IntPtr client, found;
            try { if (Win.WlanOpenHandle(2, IntPtr.Zero, out version, out client) != 0) return map; }
            catch (DllNotFoundException) { return map; }                               // a PC without Wi-Fi support
            try
            {
                if (Win.WlanEnumInterfaces(client, IntPtr.Zero, out found) != 0) return map;
                try
                {
                    for (int i = 0; i < Marshal.ReadInt32(found); i++)
                    {
                        var id = (Guid)Marshal.PtrToStructure(new IntPtr(found.ToInt64() + 8 + i * 532), typeof(Guid)); int size, type; IntPtr data;
                        if (Win.WlanQueryInterface(client, ref id, 19, IntPtr.Zero, out size, out data, out type) != 0) continue;
                        if (size >= 8) map[id] = Math.Min(100, Marshal.ReadInt32(data, 4));
                        Win.WlanFreeMemory(data);
                    }
                }
                finally { Win.WlanFreeMemory(found); }
            }
            finally { Win.WlanCloseHandle(client, IntPtr.Zero); }
            return map;
        }

        // ---- Protection ----

        internal sealed class Protection { public string State = "Unknown", Name; public bool? UpToDate; public List<string> OffFor = new List<string>(); }

        [ComImport, Guid("722A338C-6E8E-4E72-AC27-1417FB0C81C2"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
        interface IProductList { void Initialize(uint provider); void Count(out int count); void Item(uint index, out IProduct product); }
        [ComImport, Guid("8C38232E-3A45-4A27-92B0-1A16A975F669"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
        interface IProduct { void Name([MarshalAs(UnmanagedType.BStr)] out string name); void State(out int state); void Signatures(out int status); }

        // Antivirus (4) or firewall (1) programs that are registered with the Windows Security app.
        static List<Protection> Registered(uint provider)
        {
            var list = new List<Protection>();
            var products = (IProductList)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("17072F7B-9ABE-4A74-A261-1EB76B55107A")));
            try
            {
                int count; products.Initialize(provider); products.Count(out count);
                for (uint i = 0; i < count; i++)
                {
                    IProduct p; string name; int state, signatures; products.Item(i, out p); p.Name(out name); p.State(out state);
                    try { p.Signatures(out signatures); } catch (COMException) { signatures = -1; }   // firewalls have none
                    list.Add(new Protection { Name = name == "Windows Defender" ? "Microsoft Defender Antivirus" : Tidy(name), State = state == 0 ? "On" : "Off", UpToDate = signatures < 0 ? (bool?)null : signatures == 1 });
                    Marshal.ReleaseComObject(p);
                }
            }
            finally { Marshal.ReleaseComObject(products); }
            return list;
        }

        static Protection Antivirus() { var all = Registered(4); return all.FirstOrDefault(p => p.State == "On") ?? all.FirstOrDefault() ?? new Protection(); }

        static Protection Firewall()
        {
            try { var other = Registered(1).FirstOrDefault(p => p.State == "On"); if (other != null) return other; }
            catch (COMException) { }                                                   // the security center is not up yet; the settings below still tell
            var result = new Protection(); int known = 0;
            foreach (var profile in new[] { new[] { "StandardProfile", "Private Networks" }, new[] { "PublicProfile", "Public Networks" } })
            {
                var on = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Policies\Microsoft\WindowsFirewall\" + profile[0], "EnableFirewall", null)
                      ?? Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\" + profile[0], "EnableFirewall", null);
                if (on == null) continue;
                known++; if (Convert.ToInt32(on) == 0) result.OffFor.Add(profile[1]);
            }
            int health; bool answered = Win.WscGetSecurityProviderHealth(1, out health) == 0;
            // Switched on in the settings is not enough: the Windows Security app also says whether it is really running.
            if (known > 0) result.State = result.OffFor.Count == known || (result.OffFor.Count == 0 && answered && health == 2) ? "Off" : "On";
            else if (answered) result.State = health == 0 ? "On" : health == 2 ? "Off" : "Unknown";
            return result;
        }

        static bool? SecureBoot() { var v = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\SecureBoot\State", "UEFISecureBootEnabled", null); return v == null ? (bool?)null : Convert.ToInt32(v) == 1; }

        static string Tpm() { var info = new int[] { 1, 0, 0, 0 }; return Win.Tbsi_GetDeviceInfo(16, info) != 0 ? null : info[1] == 2 ? "2.0" : info[1] == 1 ? "1.2" : null; }

        [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IPropertyStore { void GetCount(out uint count); void GetAt(uint index, out PropertyKey key); void GetValue(ref PropertyKey key, out PropertyValue value); }
        [StructLayout(LayoutKind.Sequential, Pack = 4)] internal struct PropertyKey { public Guid Group; public uint Id; }
        [StructLayout(LayoutKind.Explicit, Size = 24)] struct PropertyValue { [FieldOffset(0)] public ushort Type; [FieldOffset(8)] public int Number; }

        // File Explorer knows whether the drive is encrypted without admin rights; the BitLocker tools do not answer without them.
        static string Encryption()
        {
            PropertyKey key; if (Win.PSGetPropertyKeyFromName("System.Volume.BitLockerProtection", out key) != 0) return null;
            var iid = typeof(IPropertyStore).GUID; object o; if (Win.SHGetPropertyStoreFromParsingName(Known.SystemDrive, IntPtr.Zero, 0, ref iid, out o) != 0) return null;
            PropertyValue value; ((IPropertyStore)o).GetValue(ref key, out value); Marshal.ReleaseComObject(o);
            return value.Type == 3 ? EncryptionText(value.Number) : null;
        }

        internal static string EncryptionText(int state)
        {
            switch (state) { case 1: return "On"; case 2: return "Off"; case 3: return "Turning On"; case 4: return "Turning Off"; case 5: return "Paused"; case 6: return "Locked"; case 7: return "Not Available"; case 8: return "Waiting For Activation"; default: return null; }
        }

        // When the newest monthly Windows update went in, from the list Windows keeps of its own installed packages.
        static long? LastUpdate()
        {
            long newest = 0;
            using (var root = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\Packages"))
                foreach (var name in root == null ? new string[0] : root.GetSubKeyNames())
                {
                    if (!name.StartsWith("Package_for_RollupFix~", StringComparison.OrdinalIgnoreCase)) continue;
                    using (var k = root.OpenSubKey(name))
                    {
                        const int Installed = 112; if (k == null || Convert.ToInt32(k.GetValue("CurrentState", 0)) != Installed) continue;
                        newest = Math.Max(newest, ((long)Convert.ToInt32(k.GetValue("InstallTimeHigh", 0)) << 32) | (uint)Convert.ToInt32(k.GetValue("InstallTimeLow", 0)));
                    }
                }
            return Time.FromFileTime(newest);
        }

        static bool RestartPending()
        {
            foreach (var key in new[] { @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending" })
                try { using (var k = Registry.LocalMachine.OpenSubKey(key)) if (k != null) return true; }
                catch (SecurityException) { return true; }                             // it is there, only not for us to read
            return false;
        }

        // ---- Small helpers ----

        // Makers' names without trademark signs and doubled spaces; null when nothing is left.
        internal static string Tidy(string s)
        {
            if (s == null) return null;
            s = s.Replace("(R)", " ").Replace("(TM)", " ").Replace("(C)", " ").Replace("\0", " ");
            s = string.Join(" ", s.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries));
            return s.Length == 0 ? null : s;
        }

        static long? Date(string text, string format) { DateTime d; return DateTime.TryParseExact(text, format, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out d) ? Time.Ms(d) : (long?)null; }

        static class Win
        {
            [DllImport("kernel32.dll")] public static extern long GetTickCount64();
            [DllImport("kernel32.dll")] public static extern int GetSystemFirmwareTable(uint provider, uint id, byte[] buffer, int size);
            [DllImport("kernel32.dll", SetLastError = true)] public static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] input, int inputSize, byte[] output, int outputSize, out int got, IntPtr overlapped);
            [DllImport("powrprof.dll")] public static extern uint CallNtPowerInformation(int level, IntPtr input, int inputSize, byte[] output, int outputSize);
            [DllImport("tbs.dll")] public static extern uint Tbsi_GetDeviceInfo(uint size, int[] info);
            [DllImport("wscapi.dll")] public static extern int WscGetSecurityProviderHealth(uint provider, out int health);
            [DllImport("propsys.dll", CharSet = CharSet.Unicode)] public static extern int PSGetPropertyKeyFromName(string name, out PropertyKey key);
            [DllImport("shell32.dll", CharSet = CharSet.Unicode)] public static extern int SHGetPropertyStoreFromParsingName(string path, IntPtr context, int flags, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object store);
            [DllImport("user32.dll")] public static extern int GetDisplayConfigBufferSizes(uint flags, out int paths, out int modes);
            [DllImport("user32.dll")] public static extern int QueryDisplayConfig(uint flags, ref int paths, [Out] byte[] path, ref int modes, [Out] byte[] mode, IntPtr topology);
            [DllImport("user32.dll")] public static extern int DisplayConfigGetDeviceInfo([In, Out] byte[] request);
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool EnumDisplaySettingsExW(string device, int index, [In, Out] byte[] mode, uint flags);
            [DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
            [DllImport("shcore.dll")] public static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);
            public delegate bool MonitorProc(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr data);
            [DllImport("user32.dll")] public static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorProc each, IntPtr data);
            [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern bool GetMonitorInfoW(IntPtr monitor, [In, Out] byte[] info);
            [DllImport("wlanapi.dll")] public static extern uint WlanOpenHandle(uint version, IntPtr reserved, out uint negotiated, out IntPtr client);
            [DllImport("wlanapi.dll")] public static extern uint WlanEnumInterfaces(IntPtr client, IntPtr reserved, out IntPtr list);
            [DllImport("wlanapi.dll")] public static extern uint WlanQueryInterface(IntPtr client, ref Guid id, int question, IntPtr reserved, out int size, out IntPtr data, out int type);
            [DllImport("wlanapi.dll")] public static extern void WlanFreeMemory(IntPtr memory);
            [DllImport("wlanapi.dll")] public static extern uint WlanCloseHandle(IntPtr client, IntPtr reserved);
        }
    }
}
