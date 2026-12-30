// Work that needs Windows' permission. The same program is started a second time as administrator ("the helper"), and the
// two talk over a private pipe with a random name:
//  - The window accepts one client, and only the process it started itself.
//  - The helper refuses to work when it is not really elevated, or when the other end is not this same program.
//  - The helper knows only the tasks in the table below. It never receives a path, a name or a command.
//  - It leaves when the window closes or after 10 minutes without work, so Windows asks for permission only once.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace LaptopCare
{
    public static class Elevated
    {
        const int ToHelper = 16 * 1024, ToWindow = 4 * 1024 * 1024; // the largest message each side accepts
        const int MaxItems = 500;

        // ---- the table of tasks -------------------------------------------------------------------------------------

        internal sealed class Outcome { public bool Ok; public string Message, Error; public object Data; }
        static Outcome Good(string message, object data = null) { return new Outcome { Ok = true, Message = message, Data = data }; }
        static Outcome Bad(string message, object data = null) { return new Outcome { Message = message, Data = data }; }

        internal sealed class Job { public Action<int?, string> Progress = (percent, message) => { }; public CancellationToken Cancel = CancellationToken.None; }

        internal sealed class AdminTask
        {
            public string Id, Title, Detail;
            public string Done;                        // how the history names it; null when the task only looks
            public string Needs;                       // the list that must be made first, so nothing goes that was not shown
            public Func<Worker, Job, Outcome> Do;
            public Func<Outcome> WithoutAdmin;         // tried first; null when permission is needed after all
        }

        // ---- folders the helper may clean ---------------------------------------------------------------------------

        internal sealed class Source { public string Folder; public Func<DirNode, IEnumerable<object>> Items; } // Items: what counts as one item in this folder

        internal sealed class Place
        {
            public string Key, Title, Detail; public int Days; public Source[] Sources;
            public string[] Keep = new string[0];      // names that always stay
            public bool WaitsForUpdates;               // hands off while an update is waiting for a restart
        }

        static Source From(string folder, Func<DirNode, IEnumerable<object>> items) { return new Source { Folder = folder, Items = items }; }
        static readonly string Wer = Path.Combine(Known.ProgramData, @"Microsoft\Windows\WER"), Nvidia = Path.Combine(Known.ProgramData, "NVIDIA Corporation");

        internal static readonly Place[] Places = new[]
        {
            new Place { Key = "windows-temp", Days = 3, Title = "Old Windows Temporary Files", Detail = "Items in Windows' own Temp folder that nothing touched for 3 days.", Sources = new[] { From(Path.Combine(Known.Windows, "Temp"), Entries) } },
            new Place { Key = "update-cache", Days = 10, Title = "Old Update Downloads", Detail = "Windows Update downloads that nothing touched for 10 days.", WaitsForUpdates = true, Keep = new[] { "SharedFileCache" }, Sources = new[] { From(Path.Combine(Known.Windows, @"SoftwareDistribution\Download"), Entries) } },
            new Place { Key = "crash-files", Days = 7, Title = "Old Windows Crash Files", Detail = "Reports about crashes that Windows saved more than 7 days ago.", Sources = new[] { From(Path.Combine(Known.Windows, "Minidump"), EachFile), From(Path.Combine(Known.Windows, "LiveKernelReports"), EachFile), From(Path.Combine(Wer, "ReportArchive"), Entries), From(Path.Combine(Wer, "ReportQueue"), Entries) } },
            new Place { Key = "driver-downloads", Days = 7, Title = "Old Driver Setup Files", Detail = "NVIDIA setup files that nothing touched for 7 days. The driver itself stays installed.", Sources = new[] { From(Path.Combine(Nvidia, @"NVIDIA app\UpdateFramework\ota-artifacts"), Packages), From(Path.Combine(Nvidia, "Downloader"), d => d.Dirs ?? new List<DirNode>()) } }
        };

        static IEnumerable<object> Entries(DirNode d) { return (d.Dirs ?? new List<DirNode>()).Cast<object>().Concat(d.Files ?? new List<FileRec>()); }
        static IEnumerable<object> EachFile(DirNode d) { return (d.Files ?? new List<FileRec>()).Cast<object>().Concat((d.Dirs ?? new List<DirNode>()).SelectMany(EachFile)); }
        // NVIDIA keeps <channel>\<package> (the setup file) and <channel>\post-processing\<package> (the same, unpacked).
        static IEnumerable<object> Packages(DirNode d) { return (d.Dirs ?? new List<DirNode>()).SelectMany(channel => channel.Dirs ?? new List<DirNode>()).SelectMany(x => x.Name == "post-processing" ? x.Dirs ?? new List<DirNode>() : new List<DirNode> { x }); }

        internal sealed class Unit
        {
            public string Path, Root; public long Bytes, Created, Written, Newest; public int Files; public bool IsDir;
            public static Unit Of(object x, string root)
            {
                var f = x as FileRec;
                if (f != null) return (f.Attr & (Native.ReparsePoint | Native.CloudMask)) != 0 ? null : new Unit { Path = f.FullPath, Root = root, Bytes = f.Alloc, Files = 1, Created = f.Created, Written = f.Written, Newest = Math.Max(f.Created, f.Written) };
                var d = (DirNode)x;
                return d.Flags != NodeFlags.None ? null : new Unit { Path = d.FullPath, Root = root, IsDir = true, Bytes = d.Alloc, Files = d.FileCount, Created = d.Created, Written = d.Written, Newest = Math.Max(d.NewestTouch, Math.Max(d.Created, d.Written)) };
            }
        }

        // An update that waits for a restart still needs its files.
        internal static string UpdateWaiting()
        {
            foreach (var key in new[] { @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired", @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending" })
                using (var k = Registry.LocalMachine.OpenSubKey(key)) if (k != null) return "A Windows update is waiting for a restart. Restart the PC when it suits you, then check again.";
            return null;
        }

        static string Count(int n, string one, string many) { return n.ToString("N0", CultureInfo.InvariantCulture) + " " + (n == 1 ? one : many); }

        // ---- the work itself; only the helper makes a Worker --------------------------------------------------------

        internal sealed class Worker
        {
            // Tests replace these four. Nothing in the app does.
            public Func<Place, Source[]> SourcesOf = p => p.Sources;
            public Func<string> Waiting = UpdateWaiting;
            public IServices Services = new WindowsServices();
            public Func<string, ProcessStartInfo> DismStart = arguments => new ProcessStartInfo(Path.Combine(Known.Windows, @"System32\Dism.exe"), arguments);

            readonly Dictionary<string, List<Unit>> _listed = new Dictionary<string, List<Unit>>();
            Process _dism;

            public Outcome List(Place p, Job job)
            {
                _listed.Remove(p.Key); job.Progress(null, "Looking For " + p.Title);
                var wait = p.WaitsForUpdates ? Waiting() : null; if (wait != null) return Bad(wait);
                long limit = DateTime.UtcNow.AddDays(-p.Days).ToFileTimeUtc(); int newer = 0, closed = 0; var old = new List<Unit>();
                foreach (var s in SourcesOf(p))
                {
                    if (!Disk.Exists(s.Folder)) continue;
                    var tree = new FastScan { Threads = 4, Cancel = job.Cancel, KeepFile = (d, name, alloc, attr) => true }.Run(s.Folder);
                    if ((tree.Flags & NodeFlags.Denied) != 0) { closed++; continue; }
                    foreach (var x in s.Items(tree))
                    {
                        var u = Unit.Of(x, s.Folder);
                        if (u == null) closed++; else if (p.Keep.Contains(Path.GetFileName(u.Path), StringComparer.OrdinalIgnoreCase)) continue; else if (u.Newest > limit) newer++; else old.Add(u);
                    }
                }
                var shown = old.OrderByDescending(u => u.Bytes).ThenBy(u => u.Path, StringComparer.OrdinalIgnoreCase).Take(MaxItems).ToList(); int rest = old.Count - shown.Count;
                _listed[p.Key] = shown; long bytes = shown.Sum(u => u.Bytes);
                return Good(shown.Count == 0 ? "Nothing here is older than " + p.Days + " days." : Count(shown.Count, "item", "items") + " older than " + p.Days + " days, " + Text.Size(bytes) + "." + (rest > 0 ? " " + Count(rest, "smaller one comes", "smaller ones come") + " in the next round." : ""),
                    new { items = shown.Select(u => new { path = u.Path, bytes = u.Bytes, files = u.Files, modifiedAt = Time.FromFileTime(u.Newest) }).ToList(), bytes, files = shown.Sum(u => u.Files), skippedNewer = newer, notListed = rest, notReadable = closed });
            }

            public Outcome Clean(Place p, Job job)
            {
                List<Unit> units; if (!_listed.TryGetValue(p.Key, out units)) return Bad(NoList);
                var wait = p.WaitsForUpdates ? Waiting() : null; if (wait != null) return Bad(wait);
                _listed.Remove(p.Key); // one list, one cleaning
                var stats = new RemoveStats(); int done = 0, gone = 0;
                foreach (var u in units)
                {
                    if (job.Cancel.IsCancellationRequested) break;
                    var why = Changed(u);
                    if (why == null) Guard.DeletePermanently(u.Path, u.Root, stats, job.Cancel, false, true); else if (why != Gone) stats.Skip(u.Path, why);
                    if (why == null && !Disk.Exists(u.Path)) gone++;
                    job.Progress(++done * 100 / units.Count, "Removing " + p.Title);
                }
                var data = new { removedBytes = stats.Bytes, removedFiles = stats.Files, skippedCount = stats.SkippedCount, skipped = stats.Skipped.Select(s => new { path = s.path.Replace(Guard.Claimed, ""), s.reason }).ToList(), removedItems = gone };
                var text = "Removed " + Count(gone, "item", "items") + ", " + Text.Size(stats.Bytes) + "." + (stats.SkippedCount > 0 ? " " + Count(stats.SkippedCount, "was", "were") + " left alone." : "");
                return job.Cancel.IsCancellationRequested ? Bad("Stopped. " + text, data) : Good(text, data);
            }

            const string Gone = "Already Gone";

            // The item must be exactly what the owner saw in the list.
            static string Changed(Unit u)
            {
                var e = Disk.Find(u.Path);
                if (e.Name == null) return Gone;
                bool same = e.IsDir == u.IsDir && !e.IsLink && !e.IsCloud && e.Created == u.Created && e.Written == u.Written && (u.IsDir || e.Alloc == u.Bytes);
                if (same && u.IsDir) { var now = new FastScan { Threads = 2 }.Run(u.Path); same = now.Flags == NodeFlags.None && now.FileCount == u.Files && now.Alloc == u.Bytes && Math.Max(now.NewestTouch, Math.Max(e.Created, e.Written)) == u.Newest; }
                return same ? null : "Changed Since The List Was Made";
            }

            // ---- Windows components (DISM) ----

            public Outcome AnalyzeComponents(Job job) { return Dism("/English /Online /Cleanup-Image /AnalyzeComponentStore", "Windows Is Measuring Old Components", job, Analysis); }

            public Outcome CleanComponents(Job job)
            {
                var wait = Waiting(); if (wait != null) return Bad(wait);
                long before = Disk.FreeBytes(Known.SystemDrive);
                return Dism("/English /Online /Cleanup-Image /StartComponentCleanup", "Windows Is Removing Old Components", job, (code, text) => Cleanup(code, text, before, Disk.FreeBytes(Known.SystemDrive)));
            }

            // DISM is never stopped halfway. When the owner presses Stop, it finishes by itself while the helper stays with it.
            Outcome Dism(string arguments, string label, Job job, Func<int, string, Outcome> finished)
            {
                if (_dism != null && !_dism.HasExited) return Bad("Windows is still finishing the last step. Try again in a few minutes.");
                var si = DismStart(arguments); si.UseShellExecute = false; si.CreateNoWindow = true; si.RedirectStandardOutput = true; si.WorkingDirectory = Path.Combine(Known.Windows, "System32");
                // DISM unpacks parts of itself into the Temp folder and runs them, so give it the one only administrators can write to.
                var temp = Path.Combine(Known.Windows, "SystemTemp"); if (Directory.Exists(temp)) si.EnvironmentVariables["TEMP"] = si.EnvironmentVariables["TMP"] = temp;
                var p = _dism = Process.Start(si); var text = new StringBuilder();
                job.Progress(null, label);
                var reader = new Thread(() =>
                {
                    var line = new StringBuilder(); int c;
                    while ((c = p.StandardOutput.Read()) >= 0)
                    {
                        if (c != '\r' && c != '\n') { line.Append((char)c); continue; }
                        var s = line.ToString(); line.Clear(); lock (text) text.Append(s).Append('\n');
                        var m = Regex.Match(s, @"(\d{1,3})(\.\d+)?%"); if (m.Success) job.Progress(Math.Min(100, int.Parse(m.Groups[1].Value)), label);
                    }
                    lock (text) text.Append(line);
                }) { IsBackground = true };
                reader.Start();
                while (!p.WaitForExit(200)) if (job.Cancel.IsCancellationRequested) return Bad("Windows is finishing this step by itself in the background. Keep the PC on for a few more minutes.", new { background = true });
                reader.Join(5000);
                lock (text) return finished(p.ExitCode, text.ToString());
            }

            // Called before the helper leaves.
            public void Finish() { if (_dism != null) _dism.WaitForExit(); }

            // ---- restore point, drive, services ----

            // Null when Windows does not say.
            static uint? NewestRestorePoint() { try { return Query(@"root\default", "SELECT SequenceNumber FROM SystemRestore").Select(o => Convert.ToUInt32(o["SequenceNumber"])).DefaultIfEmpty(0u).Max(); } catch (ManagementException) { return null; } }

            public Outcome RestorePoint(Job job)
            {
                job.Progress(null, "Windows Is Creating A Restore Point");
                uint? before = NewestRestorePoint(); uint code;
                using (var c = new ManagementClass(@"\\.\root\default:SystemRestore")) // the same call as Checkpoint-Computer
                using (var a = c.GetMethodParameters("CreateRestorePoint"))
                {
                    a["Description"] = AppInfo.Name; a["RestorePointType"] = 12u; a["EventType"] = 100u; // changed settings; begin
                    using (var r = c.InvokeMethod("CreateRestorePoint", a, new InvokeMethodOptions { Timeout = TimeSpan.FromMinutes(5) })) code = Convert.ToUInt32(r["ReturnValue"]);
                }
                var after = NewestRestorePoint();
                return RestoreAnswer(code, before == null || after == null ? (bool?)null : after > before);
            }

            public Outcome Trim(Job job)
            {
                job.Progress(null, "Windows Is Optimizing The Drive");
                foreach (var v in Query(@"root\Microsoft\Windows\Storage", "SELECT * FROM MSFT_Volume WHERE DriveLetter='" + Known.SystemDrive[0] + "'")) // the same call as Optimize-Volume
                    using (var a = v.GetMethodParameters("Optimize"))
                    {
                        a["ReTrim"] = true;
                        using (var r = v.InvokeMethod("Optimize", a, new InvokeMethodOptions { Timeout = TimeSpan.FromMinutes(10) }))
                        {
                            var code = Convert.ToUInt32(r["ReturnValue"]);
                            return code == 0 ? Good("Windows told the drive which space is free.") : Bad("Windows could not optimize the drive (error " + code + "). Nothing was changed.");
                        }
                    }
                return Bad("The Windows drive was not found.");
            }

            public Outcome SetService(ServiceRule rule, string mode)
            {
                var now = Services.Find(rule);
                if (now == null) return Bad(rule.Title + " is not installed.");
                if (now.Mode == "disabled" || now.Mode == "other") return Bad("The " + rule.Title + " service was set up differently in Windows. PC Care leaves it alone.");
                if (now.Mode == mode || (now.Mode == "manual" && mode == "delayed" && rule.Best == "delayed")) return Good("It was already like that.", new { before = now.Mode, now = now.Mode });
                Services.Set(now.Name, mode);
                var after = Services.Find(rule);
                if (after == null || after.Mode != mode) return Bad("Windows did not keep the change. " + rule.Title + " starts as before.");
                return Good(rule.Title + (mode == "manual" ? " now starts only when it is needed." : mode == "delayed" ? " now starts about two minutes after Windows." : " now starts with Windows."), new { before = now.Mode, now = after.Mode });
            }
        }

        const string NoList = "This list is not current any more. Check these files again first, then clean.";

        internal static Outcome RestoreAnswer(uint code, bool? created)
        {
            if (code == 1058) return Bad("System Protection is turned off on this PC, so Windows cannot create a restore point. Nothing was changed.");
            if (code != 0) return Bad("Windows could not create a restore point (error " + code + "). Nothing was changed.");
            if (created == null) return Good("Windows said yes, but PC Care could not check that the restore point is there.", new { created });
            return Good(created.Value ? "Windows created a restore point." : "Windows skipped this, because it already made a restore point in the last 24 hours.", new { created });
        }

        // ---- what DISM says -----------------------------------------------------------------------------------------

        static string DismLine(string text, string label) { var m = Regex.Match(text, @"^\s*" + Regex.Escape(label) + @"\s*:\s*(.+?)\s*$", RegexOptions.Multiline); return m.Success ? m.Groups[1].Value : null; }

        internal static long? DismSize(string value)
        {
            var m = Regex.Match(value ?? "", @"^([\d.,]+)\s*(bytes|KB|MB|GB|TB)$", RegexOptions.IgnoreCase); double n;
            if (!m.Success || !double.TryParse(m.Groups[1].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out n)) return null;
            return (long)(n * Math.Pow(1024, Array.IndexOf(new[] { "BYTES", "KB", "MB", "GB", "TB" }, m.Groups[2].Value.ToUpperInvariant())));
        }

        static string DismProblem(int code)
        {
            if (code == unchecked((int)0x800F0806)) return "Windows is still busy with an update. Restart the PC when it suits you, then try again.";
            return "Windows could not finish this step (error 0x" + code.ToString("X8") + ").";
        }

        internal static Outcome Analysis(int code, string text)
        {
            var advice = DismLine(text, "Component Store Cleanup Recommended");
            if (code != 0 || advice == null) return Bad(code != 0 ? DismProblem(code) : "Windows gave an answer that PC Care does not understand. Nothing was changed.");
            long? backups = DismSize(DismLine(text, "Backups and Disabled Features")), cache = DismSize(DismLine(text, "Cache and Temporary Data")); bool yes = advice.Equals("Yes", StringComparison.OrdinalIgnoreCase);
            int packages; bool known = int.TryParse(DismLine(text, "Number of Reclaimable Packages"), out packages); long? most = backups == null && cache == null ? (long?)null : (backups ?? 0) + (cache ?? 0);
            return Good(yes ? "Windows recommends removing them. " + (most == null ? "" : "That frees up to " + Text.Size(most.Value) + "; the exact number is known afterwards.") : "Windows says this is not needed now.",
                new { recommended = yes, bytes = most, upTo = true, actualBytes = DismSize(DismLine(text, "Actual Size of Component Store")), backupBytes = backups, cacheBytes = cache, reclaimablePackages = known ? packages : (int?)null });
        }

        internal static Outcome Cleanup(int code, string text, long freeBefore, long freeAfter)
        {
            if (code != 0 && code != 3010) return Bad(DismProblem(code)); // 3010: done, and the rest follows at the next restart
            long freed = Math.Max(0, freeAfter - freeBefore);
            return Good("Windows removed its replaced parts. Free space grew by " + Text.Size(freed) + " while it ran." + (code == 3010 ? " The rest follows at the next restart." : ""), new { removedBytes = freed, removedFiles = 0, skippedCount = 0, skipped = new object[0] });
        }

        // ---- drive details ------------------------------------------------------------------------------------------

        internal static List<ManagementObject> Query(string scope, string query)
        {
            using (var s = new ManagementObjectSearcher(new ManagementScope(@"\\.\" + scope), new ObjectQuery(query), new EnumerationOptions { Timeout = TimeSpan.FromSeconds(20), ReturnImmediately = true }))
            using (var found = s.Get()) return found.Cast<ManagementObject>().ToList();
        }

        static long? Number(ManagementBaseObject o, string name) { var v = o == null ? null : o[name]; return v == null ? (long?)null : Convert.ToInt64(v); }

        // An NVMe drive's own health log. Windows gives it to normal programs too, so this needs no permission.
        static byte[] NvmeLog(int disk)
        {
            const int head = 48, size = 512; var b = new byte[head + size]; // query or descriptor (8), protocol data (40), log page
            var ask = new[] { 50, 0, 3, 2, 2, 0, 40, size }; Buffer.BlockCopy(ask, 0, b, 0, ask.Length * 4); // protocol data of the adapter; NVMe, log page 2 (health), its place and size
            using (var h = Native.CreateFileW(@"\\.\PhysicalDrive" + disk, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
            {
                int got; if (h.IsInvalid || !Api.DeviceIoControl(h, 0x002D1400, b, b.Length, b, b.Length, out got, IntPtr.Zero) || got < b.Length) return null; // IOCTL_STORAGE_QUERY_PROPERTY
                var log = new byte[size]; Array.Copy(b, head, log, 0, size); return BitConverter.ToUInt16(log, 1) == 0 ? null : log;
            }
        }

        internal static Outcome DriveDetails()
        {
            var drives = new List<object>();
            foreach (var d in Query(@"root\Microsoft\Windows\Storage", "SELECT * FROM MSFT_PhysicalDisk").OrderBy(d => Convert.ToString(d["DeviceId"]).PadLeft(4)))
            {
                ManagementBaseObject c = null; try { using (var related = d.GetRelated("MSFT_StorageReliabilityCounter")) c = related.Cast<ManagementBaseObject>().FirstOrDefault(); } catch (ManagementException) { } // administrators only
                int bus = Convert.ToInt32(d["BusType"]);
                int number; var log = bus == 17 && int.TryParse(Convert.ToString(d["DeviceId"]), out number) ? NvmeLog(number) : null;
                Func<int, long?> at = i => log == null ? (long?)null : (long)Math.Min(long.MaxValue, BitConverter.ToUInt64(log, i));
                long? heat = log != null ? BitConverter.ToUInt16(log, 1) - 273 : Number(c, "Temperature"), written = at(48);
                drives.Add(new
                {
                    @internal = bus != 7 && bus != 12 && bus != 13, name = Convert.ToString(d["FriendlyName"]).Trim(), temperatureC = heat == 0 ? null : heat, wearPercent = log != null ? log[5] : Number(c, "Wear"), powerOnHours = at(128) ?? Number(c, "PowerOnHours"),
                    readErrors = Number(c, "ReadErrorsTotal"), writeErrors = Number(c, "WriteErrorsTotal"), mediaErrors = at(160), writtenBytes = written * 512000, unsafeShutdowns = at(144), sparePercent = log == null ? (long?)null : log[3]
                });
            }
            return drives.Count == 0 ? Bad("Windows did not list any drive.") : Good("Read " + Count(drives.Count, "drive", "drives") + ".", new { drives });
        }

        static Outcome DriveDetailsWithoutAdmin()
        {
            var o = DriveDetails(); if (!o.Ok) return null;
            return EnoughDriveDetails(new Args(Json.Parse(Json.Write(o.Data))).List("drives")) ? o : null;
        }

        internal static bool EnoughDriveDetails(List<Args> drives)
        {
            return drives.Count != 0 && drives.All(d => !d.Bool("internal", true) || (d.Has("temperatureC") && d.Has("wearPercent")));
        }

        // ---- helper services of other makers that need not start with Windows ----------------------------------------

        internal sealed class ServiceRule
        {
            public string Key, Title, Name, Folder, Best, Why;   // Name ending in * matches the start, because some makers put the version in it
            public bool Matches(string name) { return Name.EndsWith("*") ? name.StartsWith(Name.TrimEnd('*'), StringComparison.OrdinalIgnoreCase) : name.Equals(Name, StringComparison.OrdinalIgnoreCase); }
        }

        // Chosen by hand after looking at each one on this PC. Windows, security, driver, audio and Acer services are never in here.
        internal static readonly ServiceRule[] ServiceTable = new[]
        {
            new ServiceRule { Key = "anydesk", Title = "AnyDesk", Name = "AnyDesk", Folder = Path.Combine(Known.ProgramFilesX86, "AnyDesk"), Best = "manual", Why = "Its background service runs only after you open AnyDesk. After a restart, others can connect only once AnyDesk was opened." },
            new ServiceRule { Key = "intel-xtu", Title = "Intel Extreme Tuning Utility", Name = "XtuService", Folder = Path.Combine(Known.ProgramFilesX86, @"Intel\Intel(R) Extreme Tuning Utility"), Best = "manual", Why = "This tuning tool's service runs only when you open the tool. Nothing else needs it." },
            new ServiceRule { Key = "vmix", Title = "vMix Helper", Name = "vMixService", Folder = Path.Combine(Known.ProgramFilesX86, "vMix"), Best = "delayed", Why = "vMix's helper service starts about two minutes after Windows, not together with it. It also holds back Windows Update while vMix is open. Before a live event, wait those two minutes before opening vMix." },
            new ServiceRule { Key = "play-games", Title = "Google Play Games", Name = "GooglePlayGamesServices-*", Folder = Path.Combine(Known.ProgramFiles, @"Google\Play Games Services"), Best = "delayed", Why = "Its background service starts about two minutes after Windows, not together with it. Your games work as before." },
            new ServiceRule { Key = "loklok", Title = "LokLok", Name = "LokLok Video Service", Folder = Path.Combine(Known.ProgramFiles, "LokLokClient"), Best = "delayed", Why = "Its background service starts about two minutes after Windows, not together with it. The app works as before." }
        };

        internal static readonly AdminTask[] Table = BuildTable();
        static readonly Dictionary<string, AdminTask> ById = Table.ToDictionary(t => t.Id, StringComparer.Ordinal);

        static AdminTask[] BuildTable()
        {
            var t = new List<AdminTask>();
            foreach (var p in Places)
            {
                t.Add(new AdminTask { Id = "list-" + p.Key, Title = "Find " + p.Title, Detail = p.Detail + " This only looks.", Do = (w, j) => w.List(p, j) });
                t.Add(new AdminTask { Id = "clean-" + p.Key, Title = "Remove " + p.Title, Detail = "Removes what the last list showed. Anything in use, or changed since then, stays.", Done = p.Title + " Removed", Needs = p.Key, Do = (w, j) => w.Clean(p, j) });
            }
            t.Add(new AdminTask { Id = "analyze-components", Title = "Check Old Windows Components", Detail = "Windows measures the parts of itself that newer updates replaced. This only looks and can take a few minutes.", Do = (w, j) => w.AnalyzeComponents(j) });
            t.Add(new AdminTask { Id = "clean-components", Title = "Remove Old Windows Components", Detail = "Windows removes replaced parts with its own tool. This can take a while. Updates that were replaced can no longer be uninstalled one by one.", Done = "Old Windows Components Removed", Do = (w, j) => w.CleanComponents(j) });
            t.Add(new AdminTask { Id = "create-restore-point", Title = "Create A Restore Point", Detail = "Windows saves its settings and system files, so it can go back to today if something goes wrong. Your own files are not part of it.", Done = "Restore Point Created", Do = (w, j) => w.RestorePoint(j) });
            t.Add(new AdminTask { Id = "drive-details", Title = "Read Drive Details", Detail = "Reads temperature, wear and hours from the drive. This only looks.", Do = (w, j) => DriveDetails(), WithoutAdmin = DriveDetailsWithoutAdmin });
            t.Add(new AdminTask { Id = "trim-drive", Title = "Optimize The Drive", Detail = "Tells the SSD which space is free again. Windows does the same by itself about once a week. No file is touched.", Done = "Drive Optimized", Do = (w, j) => w.Trim(j) });
            foreach (var s in ServiceTable)
            {
                if (s.Best == "manual") t.Add(new AdminTask { Id = "service-manual-" + s.Key, Title = "Start " + s.Title + " Only When Needed", Detail = s.Why, Done = s.Title + " Starts Only When Needed", Do = (w, j) => w.SetService(s, "manual") });
                t.Add(new AdminTask { Id = "service-delayed-" + s.Key, Title = "Start " + s.Title + " A Little Later", Detail = "Its background service starts about two minutes after Windows, not together with it.", Done = s.Title + " Starts A Little Later", Do = (w, j) => w.SetService(s, "delayed") });
                t.Add(new AdminTask { Id = "service-restore-" + s.Key, Title = "Start " + s.Title + " With Windows", Detail = "Its background service starts together with Windows, as its maker set it up.", Done = s.Title + " Starts With Windows Again", Do = (w, j) => w.SetService(s, "automatic") });
            }
            return t.ToArray();
        }

        internal sealed class ServiceState { public string Name, Mode; public bool Running; }
        internal interface IServices
        {
            ServiceState Find(ServiceRule rule);        // null when it is not installed, or not where its maker puts it
            void Set(string name, string mode);         // "manual", "delayed" or "automatic"
        }

        internal sealed class WindowsServices : IServices
        {
            public ServiceState Find(ServiceRule rule)
            {
                using (var all = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services"))
                    foreach (var name in all.GetSubKeyNames().Where(rule.Matches).OrderByDescending(n => n, StringComparer.OrdinalIgnoreCase))
                        using (var k = all.OpenSubKey(name))
                        {
                            var path = (k.GetValue("ImagePath") as string ?? "").TrimStart('"');
                            if (!Guard.Inside(path, rule.Folder)) continue;
                            int start = Convert.ToInt32(k.GetValue("Start", -1)); bool later = Convert.ToInt32(k.GetValue("DelayedAutostart", 0)) != 0, running = false;
                            try { using (var c = new ServiceController(name)) running = c.Status == ServiceControllerStatus.Running; } catch (InvalidOperationException) { }
                            return new ServiceState { Name = name, Running = running, Mode = start == 2 ? (later ? "delayed" : "automatic") : start == 3 ? "manual" : start == 4 ? "disabled" : "other" };
                        }
                return null;
            }

            // What the Services window does. The program behind the service, its account and everything else stay as they are.
            public void Set(string name, string mode)
            {
                const uint same = 0xFFFFFFFF; IntPtr manager = Api.OpenSCManagerW(null, null, 1), service = IntPtr.Zero;
                try
                {
                    if (manager == IntPtr.Zero || (service = Api.OpenServiceW(manager, name, 2)) == IntPtr.Zero) throw new Win32Exception(); // the right to change settings only
                    int later = mode == "delayed" ? 1 : 0;
                    if (mode != "manual" && !Api.ChangeServiceConfigW(service, same, 2, same, null, null, IntPtr.Zero, null, null, null, null)) throw new Win32Exception();
                    if (!Api.ChangeServiceConfig2W(service, 3, ref later)) throw new Win32Exception(); // the "delayed start" box
                    if (mode == "manual" && !Api.ChangeServiceConfigW(service, same, 3, same, null, null, IntPtr.Zero, null, null, null, null)) throw new Win32Exception();
                }
                finally { if (service != IntPtr.Zero) Api.CloseServiceHandle(service); if (manager != IntPtr.Zero) Api.CloseServiceHandle(manager); }
            }
        }

        // ---- messages on the pipe: length (4 bytes), then JSON ------------------------------------------------------

        internal static class Frames
        {
            static readonly Encoding Utf8 = new UTF8Encoding(false, true);

            public static void Write(Stream s, object message, int max)
            {
                var body = Utf8.GetBytes(Json.Write(message)); if (body.Length > max) throw new InvalidDataException("The message is too long.");
                var frame = new byte[4 + body.Length]; BitConverter.GetBytes(body.Length).CopyTo(frame, 0); body.CopyTo(frame, 4);
                lock (s) s.Write(frame, 0, frame.Length);
            }

            // Null when the other side has closed. Anything that is not a small, well-formed message is an error.
            public static Args Read(Stream s, int max)
            {
                var head = Fill(s, 4); if (head == null) return null;
                int n = BitConverter.ToInt32(head, 0); if (n < 2 || n > max) throw new InvalidDataException("A message has an impossible length.");
                var body = Fill(s, n); if (body == null) return null;
                var o = Json.ParseAny(Utf8.GetString(body)) as Dictionary<string, object>; if (o == null) throw new InvalidDataException("A message is not an object.");
                return new Args(o);
            }

            static byte[] Fill(Stream s, int n)
            {
                var b = new byte[n]; int at = 0;
                while (at < n) { int got = s.Read(b, at, n - at); if (got <= 0) return null; at += got; }
                return b;
            }
        }

        // ---- the helper's side --------------------------------------------------------------------------------------

        internal const string PipePrefix = "LaptopCare-";

        // True for anything that asks for the helper, also when it is malformed: that must never open the window as administrator.
        public static bool IsHelper(string[] args) { return args != null && args.Contains("--admin"); }

        static string PipeOf(string[] args) { return args.Length == 3 && args[0] == "--admin" && args[1] == "--pipe" && Regex.IsMatch(args[2], @"\A[0-9a-f]{32}\z") ? args[2] : null; }

        // The helper's entry point. The answer is the program's exit code: 0 finished, 2 wrong start, 3 not elevated, 4 no window to talk to, 5 garbage on the pipe.
        // With a second parameter the compiler does not take this for the program's own Main, and warning 28 says just that.
#pragma warning disable 28
        public static int Main(string[] args, int idleMinutes = 10)
#pragma warning restore 28
        {
            var pipe = PipeOf(args); if (pipe == null) return 2;
            if (!IsElevated()) return 3;
            Harden();
            return new Helper(new Worker(), TimeSpan.FromMinutes(idleMinutes)).Run(pipe);
        }

        internal static bool IsElevated()
        {
            using (var me = WindowsIdentity.GetCurrent())
            {
                int elevated, size; const int TokenElevation = 20;
                return new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator) && Api.GetTokenInformation(me.Token, TokenElevation, out elevated, 4, out size) && elevated != 0;
            }
        }

        // Windows libraries only from System32, and no following of folder links that a normal program made (Windows' own
        // "redirection guard"): some folders we clean can be written to by any program.
        internal static bool Harden()
        {
            uint on = 1; const int RedirectionTrust = 16;
            return Api.SetDefaultDllDirectories(0x800) & Api.SetProcessMitigationPolicy(RedirectionTrust, ref on, new IntPtr(4));
        }

        internal sealed class Helper
        {
            readonly Worker _worker; readonly TimeSpan _idle; readonly object _gate = new object();
            readonly BlockingCollection<Args> _todo = new BlockingCollection<Args>();
            CancellationTokenSource _running; long _runningId, _cancelled; bool _closed, _garbage;
            public Helper(Worker worker, TimeSpan idle) { _worker = worker; _idle = idle; }

            public int Run(string name)
            {
                // Anonymous: the window side may not act in our name.
                using (var pipe = new NamedPipeClientStream(".", PipePrefix + name, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous))
                {
                    int server;
                    try { pipe.Connect(15000); } catch (Exception e) when (e is System.TimeoutException || e is IOException || e is UnauthorizedAccessException) { return 4; }
                    if (!Api.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out server) || !SameProgram(server)) return 4;
                    try { Frames.Write(pipe, new { type = "hello", version = AppInfo.Version }, ToWindow); } catch (IOException) { return 4; }
                    new Thread(() => Listen(pipe)) { IsBackground = true }.Start();
                    Args next;
                    while (_todo.TryTake(out next, _idle)) Do(next, pipe);
                }
                _worker.Finish();
                lock (_gate) return _garbage ? 5 : 0;
            }

            // Its own thread, so Stop and a closed window are noticed while a task runs.
            void Listen(Stream pipe)
            {
                try
                {
                    Args m;
                    while ((m = Frames.Read(pipe, ToHelper)) != null)
                    {
                        if (m.Str("type") == "run" && _todo.Count < 4) _todo.Add(m);
                        else if (m.Str("type") == "cancel") lock (_gate) { _cancelled = Math.Max(_cancelled, m.Long("n")); if (_running != null && _runningId <= _cancelled) _running.Cancel(); }
                        else throw new InvalidDataException("An unknown message.");
                    }
                }
                catch (Exception e) when (e is IOException || e is ObjectDisposedException || e is OperationCanceledException) { } // the window is gone
                catch (Exception) { lock (_gate) _garbage = true; }
                lock (_gate) { _closed = true; if (_running != null) _running.Cancel(); }
                _todo.CompleteAdding();
            }

            void Do(Args m, Stream pipe)
            {
                long n = m.Long("n"); AdminTask task; Outcome o; var clock = Stopwatch.StartNew(); long last = -1000; string said = null;
                using (var stop = new CancellationTokenSource())
                {
                    lock (_gate) { _running = stop; _runningId = n; if (_closed || n <= _cancelled) stop.Cancel(); }
                    var job = new Job { Cancel = stop.Token, Progress = (percent, message) =>
                    {
                        lock (_gate) { if (message == said && clock.ElapsedMilliseconds - last < 200) return; last = clock.ElapsedMilliseconds; said = message; }
                        try { Frames.Write(pipe, new { type = "progress", n, percent, message }, ToWindow); } catch (Exception e) when (e is IOException || e is ObjectDisposedException || e is InvalidOperationException) { }
                    } };
                    if (!ById.TryGetValue(m.Str("task", ""), out task)) o = Bad("This action is not in the helper's list. Nothing was changed.");
                    else if (stop.IsCancellationRequested) o = Bad("Stopped before this step.");
                    else
                    {
                        try { o = task.Do(_worker, job); }
                        catch (OperationCanceledException) { o = Bad("Stopped."); }
                        catch (Exception e) { o = Bad("Windows could not finish this step."); o.Error = e.GetType().Name + ": " + e.Message; }
                    }
                    lock (_gate) _running = null;
                }
                try { Frames.Write(pipe, new { type = "result", n, ok = o.Ok, message = o.Message, error = o.Error, data = o.Data }, ToWindow); }
                catch (InvalidDataException) { Frames.Write(pipe, new { type = "result", n, ok = false, message = "The answer was too long to pass on." }, ToWindow); }
                catch (Exception e) when (e is IOException || e is ObjectDisposedException || e is InvalidOperationException) { }
            }
        }

        // ---- the window's side --------------------------------------------------------------------------------------

        static string ImageOf(IntPtr process) { var sb = new StringBuilder(1024); int n = sb.Capacity; return Api.QueryFullProcessImageNameW(process, 0, sb, ref n) ? sb.ToString() : null; }

        static bool SameProgram(int pid)
        {
            var h = Api.OpenProcess(0x1000, false, pid); if (h == IntPtr.Zero) return false; // query limited information
            try { var a = ImageOf(h); return a != null && a.Equals(ImageOf(Api.GetCurrentProcess()), StringComparison.OrdinalIgnoreCase); } finally { Api.CloseHandle(h); }
        }

        static Process StartElevated(string pipe)
        {
            return Process.Start(new ProcessStartInfo(ImageOf(Api.GetCurrentProcess()), "--admin --pipe " + pipe) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Path.Combine(Known.Windows, "System32") });
        }

        // One helper, from its start until it leaves.
        internal sealed class Link : IDisposable
        {
            readonly NamedPipeServerStream _pipe; readonly object _gate = new object();
            TaskCompletionSource<Args> _answer; Action<int?, string> _progress; long _n; bool _closed;
            public readonly HashSet<string> Listed = new HashSet<string>(); // lists this helper has made and not cleaned yet
            public readonly int ProcessId;
            public bool Alive { get { lock (_gate) return !_closed; } }

            Link(NamedPipeServerStream pipe, int processId) { _pipe = pipe; ProcessId = processId; new Thread(Listen) { IsBackground = true }.Start(); }

            // start: starts the helper for this pipe name. The app asks Windows for permission here; tests start a normal process.
            public static Link Open(Func<string, Process> start, TimeSpan patience)
            {
                var random = new byte[16]; using (var g = RandomNumberGenerator.Create()) g.GetBytes(random);
                var name = string.Concat(random.Select(b => b.ToString("x2")));
                var rules = new PipeSecurity(); using (var me = WindowsIdentity.GetCurrent()) rules.AddAccessRule(new PipeAccessRule(me.User, PipeAccessRights.ReadWrite, AccessControlType.Allow));
                rules.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
                rules.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
                var pipe = new NamedPipeServerStream(PipePrefix + name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 65536, 65536, rules); // 1: fails when the name is already taken
                try
                {
                    Process helper;
                    try { helper = start(name); }
                    catch (Win32Exception e) when (e.NativeErrorCode == 1223) { throw new UserError("Windows permission was not given. Nothing was changed."); }
                    using (helper)
                    {
                        int pid = Api.GetProcessId(helper.Handle), client; var clock = Stopwatch.StartNew();
                        Func<int> left = () => (int)Math.Max(0, (patience - clock.Elapsed).TotalMilliseconds);
                        while (true)
                        {
                            if (!WaitFor(pipe, helper, left)) throw new IOException("The helper did not connect" + (helper.HasExited ? " and left with code " + helper.ExitCode : "") + ".");
                            if (Api.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out client) && client == pid) break;
                            pipe.Disconnect(); // somebody else: hang up and keep waiting for our own
                        }
                        var hello = Task.Run(() => Frames.Read(pipe, ToHelper));
                        if (!hello.Wait(left()) || hello.Result == null || hello.Result.Str("type") != "hello" || hello.Result.Str("version") != AppInfo.Version) throw new IOException("The helper did not say hello.");
                        return new Link(pipe, pid);
                    }
                }
                catch (Exception e)
                {
                    pipe.Dispose(); if (e is UserError) throw;
                    Log.Error("admin start", e); throw new UserError("The helper for this step could not be started. Nothing was changed.");
                }
            }

            // False when the helper left or time ran out before anyone connected.
            static bool WaitFor(NamedPipeServerStream pipe, Process helper, Func<int> left)
            {
                while (true)
                {
                    var wait = pipe.BeginWaitForConnection(null, null);
                    using (var exit = new ManualResetEvent(false) { SafeWaitHandle = new SafeWaitHandle(helper.Handle, false) })
                        if (WaitHandle.WaitAny(new[] { wait.AsyncWaitHandle, exit }, left()) != 0) return false;
                    try { pipe.EndWaitForConnection(wait); return true; } catch (IOException) { pipe.Disconnect(); } // connected and gone again
                }
            }

            void Listen()
            {
                try
                {
                    Args m;
                    while ((m = Frames.Read(_pipe, ToWindow)) != null)
                    {
                        Action<int?, string> progress = null;
                        lock (_gate)
                        {
                            if (_answer == null || m.Long("n") != _n) continue; // the answer to something the owner stopped waiting for
                            if (m.Str("type") == "progress") progress = _progress; else if (m.Str("type") == "result") { _answer.TrySetResult(m); _answer = null; } else throw new InvalidDataException("An unknown message.");
                        }
                        if (progress != null) progress(m.Has("percent") ? m.Int("percent") : (int?)null, m.Str("message"));
                    }
                }
                catch (Exception e) when (e is IOException || e is ObjectDisposedException || e is OperationCanceledException) { }
                catch (Exception e) { Log.Error("admin pipe", e); }
                Dispose();
            }

            // The helper's answer, or null when it went away.
            public Args Run(string task, Action<int?, string> progress, CancellationToken cancel)
            {
                var answer = new TaskCompletionSource<Args>(); long n;
                lock (_gate) { if (_closed) return null; n = ++_n; _answer = answer; _progress = progress; }
                try { Frames.Write(_pipe, new { type = "run", n, task }, ToHelper); } catch (Exception e) when (e is IOException || e is ObjectDisposedException || e is InvalidOperationException) { Dispose(); return null; }
                using (cancel.Register(() => { try { Frames.Write(_pipe, new { type = "cancel", n }, ToHelper); } catch (Exception e) when (e is IOException || e is ObjectDisposedException || e is InvalidOperationException) { } }))
                {
                    Stopwatch stopped = null;
                    while (!answer.Task.Wait(200))
                    {
                        if (cancel.IsCancellationRequested && stopped == null) stopped = Stopwatch.StartNew();
                        if (stopped != null && stopped.Elapsed.TotalSeconds > 20) { lock (_gate) _answer = null; return new Args(new Dictionary<string, object> { { "ok", false }, { "message", "Windows is still finishing this step in the background." } }); }
                    }
                    return answer.Task.Result;
                }
            }

            public void Dispose()
            {
                TaskCompletionSource<Args> waiting; lock (_gate) { _closed = true; waiting = _answer; _answer = null; }
                _pipe.Dispose(); if (waiting != null) waiting.TrySetResult(null);
            }
        }

        internal sealed class Client : IDisposable
        {
            readonly Func<string, Process> _start; readonly TimeSpan _patience; readonly SemaphoreSlim _turn = new SemaphoreSlim(1, 1); volatile Link _link;
            public Client(Func<string, Process> start, TimeSpan patience) { _start = start; _patience = patience; }
            public Link Current { get { var l = _link; return l != null && l.Alive ? l : null; } }
            public void Dispose() { var l = _link; if (l != null) l.Dispose(); }

            public object State() { return new { ready = Current != null, busy = _turn.CurrentCount == 0, tasks = Table.Select(t => new { id = t.Id, title = t.Title, detail = t.Detail }).ToList() }; }

            // journal: false when the caller writes its own line in the history.
            public object Run(List<string> ids, bool journal, RpcContext ctx)
            {
                var tasks = ids.Distinct().Select(id => { AdminTask t; if (!ById.TryGetValue(id, out t)) throw new UserError("This action is not available."); return t; }).ToList();
                if (tasks.Count == 0) throw new UserError("Nothing was chosen.");
                _turn.Wait(ctx.Cancel); // one at a time
                try
                {
                    var results = new List<object>(); bool lost = false;
                    foreach (var t in tasks)
                    {
                        Args r = null; var easy = t.WithoutAdmin == null ? null : t.WithoutAdmin();
                        if (easy != null) r = Said(easy.Ok, easy.Message, easy.Data);
                        else if (ctx.Cancel.IsCancellationRequested) { if (results.Count == 0) throw new OperationCanceledException(); r = Said(false, "Stopped before this step."); }
                        else if (lost) r = Said(false, "Not started, because the helper had stopped.");
                        else if (t.Needs != null && (Current == null || !Current.Listed.Contains(t.Needs))) r = Said(false, NoList); // known without asking for permission
                        else
                        {
                            if (Current == null)
                            {
                                ctx.Emit("admin.progress", new { id = t.Id, percent = (int?)null, message = "Waiting For Windows Permission" });
                                try { _link = Link.Open(_start, _patience); } catch (UserError e) when (results.Count > 0) { results.Add(new { id = t.Id, ok = false, message = e.Message, data = (object)null, historyId = (string)null }); lost = true; continue; }
                            }
                            r = _link.Run(t.Id, (percent, message) => ctx.Emit("admin.progress", new { id = t.Id, percent, message }), ctx.Cancel);
                            if (r == null) { lost = true; r = Said(false, "The helper stopped before this step was finished."); }
                            if (r.Str("error") != null) Log.Write("admin " + t.Id, r.Str("error"));
                            if (t.Needs != null) _link.Listed.Remove(t.Needs); else if (t.Id.StartsWith("list-") && r.Bool("ok")) _link.Listed.Add(t.Id.Substring(5));
                        }
                        object data; r.Raw.TryGetValue("data", out data);
                        results.Add(new { id = t.Id, ok = r.Bool("ok"), message = r.Str("message"), data, historyId = journal ? Record(t, r) : null });
                    }
                    return new { results };
                }
                finally { _turn.Release(); }
            }

            static Args Said(bool ok, string message, object data = null) { return new Args(new Dictionary<string, object> { { "ok", ok }, { "message", message }, { "data", data } }); }

            // A line in the history for everything that changed something, also when it stopped halfway.
            static string Record(AdminTask t, Args r)
            {
                if (t.Done == null) return null;
                var d = r.Obj("data"); long bytes = d.Long("removedBytes"); int files = d.Int("removedFiles");
                if (t.Id.StartsWith("service-"))
                {
                    if (!r.Bool("ok") || d.Str("before") == d.Str("now")) return null;
                    return Journal.Add("admin", t.Done, r.Str("message"), 0, 0, "admin-service", new { task = ServiceTask(t.Id.Split(new[] { '-' }, 3)[2], d.Str("before")) });
                }
                bool changed = r.Bool("ok") ? !d.Has("created") || d.Bool("created") : d.Bool("background"); if (d.Has("removedItems")) changed = files > 0 || d.Int("removedItems") > 0;
                if (!changed) return null;
                return Journal.Add("admin", t.Done, r.Str("message"), bytes, files);
            }
        }

        // The task that puts a service into this mode.
        internal static string ServiceTask(string key, string mode) { return "service-" + (mode == "automatic" ? "restore" : mode) + "-" + key; }

        static readonly Client App = new Client(StartElevated, TimeSpan.FromSeconds(20));

        internal static string UndoTask(Args data)
        {
            var task = data.Str("task", "");
            if (!task.StartsWith("service-", StringComparison.Ordinal)) throw new UserError("This change cannot be undone from here.");
            return task;
        }

        public static void Register()
        {
            Rpc.On("admin.state", (a, c) => App.State());
            Rpc.On("admin.run", (a, c) => App.Run(a.Strings("tasks"), a.Bool("journal", true), c));
            Journal.OnUndo("admin-service", (d, c) =>
            {
                var task = UndoTask(d);
                var r = new Args(Json.Parse(Json.Write(App.Run(new List<string> { task }, false, c)))).List("results")[0];
                if (!r.Bool("ok")) throw new UserError(r.Str("message"));
                return r.Str("message");
            });
        }

        static class Api
        {
            [DllImport("kernel32.dll")] public static extern IntPtr GetCurrentProcess();
            [DllImport("kernel32.dll")] public static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
            [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
            [DllImport("kernel32.dll")] public static extern int GetProcessId(IntPtr process);
            [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern bool QueryFullProcessImageNameW(IntPtr h, uint flags, StringBuilder name, ref int size);
            [DllImport("kernel32.dll")] public static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int pid);
            [DllImport("kernel32.dll")] public static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int pid);
            [DllImport("kernel32.dll")] public static extern bool SetDefaultDllDirectories(uint flags);
            [DllImport("kernel32.dll")] public static extern bool SetProcessMitigationPolicy(int policy, ref uint value, IntPtr size);
            [DllImport("kernel32.dll", SetLastError = true)] public static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] input, int inputSize, byte[] output, int outputSize, out int got, IntPtr overlapped);
            [DllImport("advapi32.dll")] public static extern bool GetTokenInformation(IntPtr token, int what, out int value, int size, out int needed);
            [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern IntPtr OpenSCManagerW(string machine, string database, uint access);
            [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern IntPtr OpenServiceW(IntPtr manager, string name, uint access);
            [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern bool ChangeServiceConfigW(IntPtr service, uint type, uint start, uint error, string path, string group, IntPtr tag, string needs, string account, string password, string title);
            [DllImport("advapi32.dll", SetLastError = true)] public static extern bool ChangeServiceConfig2W(IntPtr service, uint what, ref int value);
            [DllImport("advapi32.dll")] public static extern bool CloseServiceHandle(IntPtr h);
        }
    }
}
