// One honest score for the PC, made of eight things that can be measured. Each one says what it means and what to do about it.
// Reads only: the other modules' answers and the Windows event logs. What cannot be measured is left out, not guessed.
using System;
using System.Collections.Generic;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace LaptopCare
{
    public static class Health
    {
        static readonly object Gate = new object();
        static object _answer; static long _answeredAt, _keepFor;

        public static void Register() { Rpc.On("health.get", (a, c) => Get(a.Bool("fresh"), c)); }

        static object Get(bool fresh, RpcContext ctx)
        {
            lock (Gate)
            {
                if (!fresh && _answer != null && Time.NowMs - _answeredAt < _keepFor) return _answer;
                var parts = new Device.Parts("health", 4000); bool counters = false;
                var device = parts.Start("device", () => Rpc.Ask("device.get", new { fresh }, ctx), null);
                var battery = parts.Start("battery", () => Rpc.Ask("battery.get", null, ctx), null);
                var startup = parts.Start("startup", () => Rpc.Ask("startup.list", null, ctx), null);
                var live = parts.Start("live", () => Rpc.Ask("live.get", null, ctx), null);
                // The temperature comes from counters that can take seconds to open the first time. Everything else is known without them.
                var warm = parts.Start("temperature", () => { counters = Live.Counters.WaitOpened(3000); return counters ? Rpc.Ask("live.get", null, ctx) : null; }, null);
                var memory = parts.Start("memory", MemoryUse, (double?)null);
                var system = parts.Start("system log", () => ReadLog("System", SystemQuery), null);
                var crashes = parts.Start("crash log", () => ReadLog("Application", CrashQuery), null);
                var days = parts.Start("system log age", () => LogDays("System"), 30);
                var crashDays = parts.Start("crash log age", () => LogDays("Application"), 30);
                var facts = new Facts
                {
                    FreeBytes = Disk.FreeBytes(Known.SystemDrive), TotalBytes = Disk.TotalBytes(Known.SystemDrive), Device = device(), Battery = battery(), Startup = startup(), Live = warm() ?? live(), MemoryPercent = memory(),
                    Log = system() == null ? null : Sort(system(), crashes(), Device.SystemDriveNumber(), days(), crashDays(), InstalledNow)
                };
                _answer = Answer(Factors(facts)); _answeredAt = Time.NowMs;
                // An answer with something missing is asked again soon.
                _keepFor = parts.Complete && counters && !(facts.Battery != null && facts.Battery.Bool("reportPending")) ? 60000 : 10000;
                return _answer;
            }
        }

        // ---- What was measured ----

        internal sealed class Facts
        {
            public long FreeBytes, TotalBytes; public double? MemoryPercent;
            public Args Device, Battery, Startup, Live; public LogFacts Log;
        }

        // The average of a few looks, so one busy moment does not decide the score.
        static double? MemoryUse()
        {
            double sum = 0; const int Looks = 4;
            for (int i = 0; i < Looks; i++) { if (i > 0) Thread.Sleep(250); var m = Live.Memory(); if (m.Total <= 0) return null; sum += 100.0 * (m.Total - m.Available) / m.Total; }
            return sum / Looks;
        }

        // ---- The event logs ----

        internal sealed class LogLine { public string Provider; public int Id; public DateTime When; public string[] Values; }
        internal sealed class Crash { public string Name; public int Count, OnDays; public DateTime Last; public bool Installed; }
        internal sealed class LogFacts
        {
            public int Days, CrashDays, DriveErrors, Shutdowns, Forced, BlueScreens; public DateTime LastDriveError, LastShutdown, LastBlueScreen;   // forced: of these shutdowns, with the power button
            public List<Crash> Crashes;                                                // null when that log could not be read
        }

        const string Recent = "TimeCreated[timediff(@SystemTime) <= 2592000000]";      // 30 days in milliseconds
        const string SystemQuery = "*[System[" + Recent + " and ("
            + "(Provider[@Name='disk'] and (EventID=7 or EventID=11 or EventID=51 or EventID=52 or EventID=153 or EventID=154))"
            + " or (Provider[@Name='stornvme' or @Name='storahci'] and (EventID=11 or EventID=129))"
            + " or (Provider[@Name='Microsoft-Windows-Ntfs' or @Name='Ntfs'] and (EventID=55 or EventID=98) and (Level=1 or Level=2 or Level=3))"
            + " or (Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=41)"
            + " or (Provider[@Name='Microsoft-Windows-WER-SystemErrorReporting'] and EventID=1001))]]";
        const string CrashQuery = "*[System[" + Recent + " and Provider[@Name='Application Error'] and EventID=1000]]";

        static List<LogLine> ReadLog(string log, string query)
        {
            var list = new List<LogLine>();
            using (var reader = new EventLogReader(new EventLogQuery(log, PathType.LogName, query)))
            {
                EventRecord e;
                while (list.Count < 5000 && (e = reader.ReadEvent()) != null)
                    using (e) if (e.TimeCreated != null) list.Add(new LogLine { Provider = e.ProviderName, Id = e.Id, When = e.TimeCreated.Value, Values = e.Properties.Select(p => Convert.ToString(p.Value, CultureInfo.InvariantCulture)).ToArray() });
            }
            return list;
        }

        // How many days back a log really goes, up to 30: "no crashes in 30 days" would be a lie for a log that was emptied yesterday.
        static int LogDays(string log)
        {
            using (var reader = new EventLogReader(new EventLogQuery(log, PathType.LogName)))
            using (var oldest = reader.ReadEvent())
                return oldest == null || oldest.TimeCreated == null ? 30 : (int)Math.Max(1, Math.Min(30, Math.Ceiling((DateTime.Now - oldest.TimeCreated.Value).TotalDays)));
        }

        internal static LogFacts Sort(List<LogLine> system, List<LogLine> crashes, int windowsDrive, int days, int crashDays, Func<string, bool> installed)
        {
            var f = new LogFacts { Days = days, CrashDays = crashDays }; int stops = 0;
            Func<LogLine, int, string> value = (e, i) => e.Values != null && i < e.Values.Length ? e.Values[i] ?? "" : "";
            foreach (var e in system.OrderBy(x => x.When))
            {
                if (e.Provider == "Microsoft-Windows-Kernel-Power")
                {
                    // A stop code means Windows itself gave up: a blue screen, which is logged a second time below.
                    if (value(e, 0) != "0" && value(e, 0) != "") { stops++; if (e.When > f.LastBlueScreen) f.LastBlueScreen = e.When; }
                    else
                    {
                        // Windows also notes when the power button was pressed (6) or held down (15), so the cause does not have to be guessed.
                        f.Shutdowns++; f.LastShutdown = e.When; if ((value(e, 6) != "0" && value(e, 6) != "") || value(e, 15) == "True") f.Forced++;
                    }
                }
                else if (e.Provider == "Microsoft-Windows-WER-SystemErrorReporting") { f.BlueScreens++; if (e.When > f.LastBlueScreen) f.LastBlueScreen = e.When; }
                else if (AboutWindowsDrive(e, windowsDrive)) { f.DriveErrors++; f.LastDriveError = e.When; }
            }
            f.BlueScreens = Math.Max(f.BlueScreens, stops);
            if (crashes != null) f.Crashes = crashes.GroupBy(e => value(e, 0), StringComparer.OrdinalIgnoreCase).Where(g => g.Key != "").Select(g =>
            {
                var path = value(g.OrderBy(e => e.When).Last(), 10); var maker = Folder(path); bool here = installed(path);
                return new Crash { Name = here ? Live.FriendlyName(g.Key, path) : g.Key + (maker == null ? "" : " (" + maker + ")"), Count = g.Count(), OnDays = g.Select(e => e.When.Date).Distinct().Count(), Last = g.Max(e => e.When), Installed = here };
            }).OrderByDescending(c => c.Installed).ThenByDescending(c => c.Count).ToList();
            return f;
        }

        // A USB drive that is pulled out leaves the same warnings by the hundred. Only the drive Windows is on counts here.
        static bool AboutWindowsDrive(LogLine e, int number)
        {
            if (e.Provider == "disk") return e.Values.Any(v => v != null && v.StartsWith(@"\Device\Harddisk" + number + @"\", StringComparison.OrdinalIgnoreCase));
            if (e.Provider.EndsWith("Ntfs")) return e.Values.Any(v => v != null && v.TrimEnd('\\').Equals(Known.SystemDrive.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
            return true;                                                               // the controller of the built-in drive
        }

        // C:\Program Files (x86)\Acer\Amundsen\2.9\awc.exe -> Acer
        internal static string Folder(string path)
        {
            var parts = (path ?? "").Split('\\'); int i = Array.FindIndex(parts, p => p.StartsWith("Program Files", StringComparison.OrdinalIgnoreCase));
            return i >= 0 && i + 2 < parts.Length && !parts[i + 1].Equals("WindowsApps", StringComparison.OrdinalIgnoreCase) ? parts[i + 1] : null;
        }

        // Many apps keep each version in its own folder, so a missing file can also mean the app was updated.
        static bool InstalledNow(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || path.IndexOf(@"\WindowsApps\", StringComparison.OrdinalIgnoreCase) >= 0 || File.Exists(path)) return true;
                var app = Path.GetDirectoryName(Path.GetDirectoryName(path)); var file = Path.GetFileName(path);
                return app != null && app.Length > 3 && Directory.Exists(app) && Directory.GetDirectories(app).Any(d => File.Exists(Path.Combine(d, file)));
            }
            catch (Exception) { return true; }                                         // not readable is not the same as gone
        }

        // ---- The eight factors ----

        internal sealed class Factor { public string Id, Title, Headline, Detail, Page, Fix; public int Weight, Score; public double Urgency = 1; public string Status { get { return Score >= 80 ? "good" : Score >= 50 ? "warning" : Score >= 25 ? "serious" : "critical"; } } }

        internal static List<Factor> Factors(Facts f)
        {
            return new[] { Storage(f), Battery(f), Memory(f), Drive(f), Heat(f), Security(f), Startup(f), Stability(f) }.Where(x => x != null).ToList();
        }

        // Straight lines between points given as x, score, x, score. Flat before the first and after the last.
        internal static double Curve(double x, params double[] p)
        {
            if (x <= p[0]) return p[1];
            for (int i = 2; i < p.Length; i += 2) if (x <= p[i]) return p[i - 1] + (p[i + 1] - p[i - 1]) * (x - p[i - 2]) / (p[i] - p[i - 2]);
            return p[p.Length - 1];
        }

        static int Round(double score) { return (int)Math.Round(Math.Max(0, Math.Min(100, score))); }

        static Factor Storage(Facts f)
        {
            if (f.TotalBytes <= 0) return null;
            double free = 100.0 * f.FreeBytes / f.TotalBytes; long wanted = (long)(f.TotalBytes * 0.2) - f.FreeBytes; var share = Math.Round(free) + "%"; var drive = "drive " + Known.SystemDrive[0];
            var x = new Factor { Id = "storage", Title = "Storage", Weight = 25, Page = "cleaner", Score = Round(Curve(free, 2, 5, 5, 25, 10, 60, 15, 85, 20, 100)), Headline = Text.Size(f.FreeBytes) + " Free Of " + Text.Size(f.TotalBytes) };
            x.Detail = x.Status == "good" ? "That is " + share + " of " + drive + ", enough room for Windows updates and new projects."
                : x.Score >= 25 ? "That is " + share + " of " + drive + ". Windows updates and video exports need room to work, and 20% free is comfortable. Clearing about " + Text.Size(wanted) + " would get you there."
                : "That is only " + share + " of " + drive + ". Windows updates, video exports and saving files can fail. Clearing about " + Text.Size(wanted) + " would make it comfortable again.";
            x.Fix = "Clearing space on " + drive + " will help most right now, because only " + share + " of it is free.";
            return x;
        }

        static Factor Battery(Facts f)
        {
            if (f.Battery == null || !f.Battery.Bool("present") || !f.Battery.Has("healthPercent")) return null;
            double health = f.Battery.Num("healthPercent"); var share = Math.Round(health) + "%";
            // Counts half when the summary picks what to fix first: a problem that can be solved today is more use to the owner.
            var x = new Factor { Id = "battery", Title = "Battery", Weight = 15, Urgency = 0.5, Page = "battery", Score = Round(Curve(health, 20, 5, 40, 20, 50, 40, 60, 55, 70, 70, 80, 85, 90, 100)), Headline = "Battery Holds " + share + " Of Its Original Charge" };
            x.Detail = health >= 90 ? "A full charge lasts nearly as long as it did when the PC was new."
                : "A full charge lasts about " + share + " as long as it did when the PC was new. " + (x.Status == "good" ? "That is normal for a battery that has been in use for a while." : "Batteries wear out with use and no app can undo it, so keep the charger close for events and long edits." + (x.Score < 50 && !f.Battery.Bool("reportPending") ? " When it no longer lasts long enough for you, a service center can replace the battery." : ""));
            x.Fix = "The battery is the weakest part: it holds only " + share + " of its original charge, so keep the charger close.";
            // The Battery page may know, once its report is ready, that this number jumps around. Then it is a bad measurement as much as a worn battery, and nobody should buy a new one because of it.
            var reading = f.Battery.Obj("reading");
            if (reading.Has("steady") && !reading.Bool("steady") && reading.Has("lowPercent") && reading.Has("highPercent"))
            {
                var range = "between " + reading.Int("lowPercent") + "% and " + reading.Int("highPercent") + "%"; bool can = f.Battery.Bool("canCalibrate");
                x.Detail = "This number is not steady. It moved " + range + (reading.Has("days") ? " in the last " + Days(reading.Int("days")) : "") + ", so the battery is not measuring itself well. " + (can ? "Calibrate it" : "Look at the Battery page") + " before you think about a new one, and keep the charger close until then.";
                x.Fix = (can ? "Calibrate the battery" : "Look at the Battery page") + ", because its reading jumps " + range + " and cannot be trusted.";
                x.Score = Math.Min(x.Score, 79);                                       // never "good" next to a text that says the number cannot be trusted
            }
            return x;
        }

        static Factor Memory(Facts f)
        {
            if (f.MemoryPercent == null) return null;
            double used = f.MemoryPercent.Value; var share = Math.Round(used) + "%"; long total = f.Live == null ? 0 : f.Live.Long("memoryTotalBytes");
            // Windows and its protection are always there. The owner can only do something about the biggest app of their own.
            var app = f.Live == null ? null : f.Live.List("topMemory").FirstOrDefault(a => !IsWindows(a.Str("name")));
            var x = new Factor { Id = "memory", Title = "Memory", Weight = 15, Page = "optimizer", Score = Round(Curve(used, 60, 100, 75, 80, 85, 55, 95, 20, 100, 5)), Headline = share + " Of Memory In Use" };
            var first = total > 0 ? Text.Size((long)(total * used / 100)) + " of " + Text.Size(total) + " is in use" : share + " is in use";
            first += app == null ? ". " : ", and " + app.Str("name") + " uses the most of any app, about " + Text.Size(app.Long("bytes")) + ". ";
            x.Detail = first + (x.Status == "good" ? "There is still room to open more." : x.Score >= 50 ? "If things feel slow, close browser tabs and apps you are not using." : "Little is left, and everything can get slow when it runs out. Close browser tabs and apps you are not using.");
            x.Fix = "Closing apps and browser tabs you are not using will help most right now, because " + share + " of memory is in use.";
            return x;
        }

        static bool IsWindows(string name) { return name == null || name.StartsWith("Windows", StringComparison.Ordinal) || name == "File Explorer And Taskbar" || name == "Microsoft Defender Antivirus" || name == AppInfo.Name; }

        static Factor Drive(Facts f)
        {
            var d = f.Device == null ? null : f.Device.List("drives").OrderByDescending(v => v.Bool("holdsWindows")).ThenByDescending(v => v.Bool("internal")).FirstOrDefault();
            if (d == null || (d.Str("health") == "Unknown" && !d.Has("wearPercent") && f.Log == null)) return null;
            var health = d.Str("health"); double wear = d.Num("wearPercent"); int errors = f.Log == null ? 0 : f.Log.DriveErrors; long media = d.Long("mediaErrors");
            double score = health == "Unhealthy" ? 10 : health == "Warning" ? 45 : 100;
            score -= Curve(wear, 50, 0, 80, 15, 90, 30, 100, 50) + (errors == 0 ? 0 : errors < 3 ? 15 : errors < 10 ? 35 : 55) + (media > 0 ? 25 : 0);
            var x = new Factor { Id = "drive", Title = "Drive Health", Weight = 15, Page = "device", Score = Round(Math.Max(3, score)) };
            if (x.Score < 50) x.Urgency = 3;                                           // losing files is worse than anything else on this list
            var used = d.Has("wearPercent") ? "It has used " + Math.Round(wear) + "% of its expected life" + (d.Has("powerOnHours") ? " after " + d.Long("powerOnHours").ToString("N0", CultureInfo.InvariantCulture) + " hours of use" : "") + ". " : "";
            var logged = f.Log == null ? "" : errors == 0 ? "Windows noted no drive errors in the last " + Days(f.Log.Days) + "." : "Windows noted " + Many(errors, "drive error") + " in the last " + Days(f.Log.Days) + When(errors, f.Log.LastDriveError) + ".";
            if (health == "Unhealthy") { x.Headline = "Back Up Your Files Today"; x.Detail = "Windows says this drive may fail. Copy your important files to another drive or the cloud first, then have the drive checked. " + logged; }
            else if (health == "Warning") { x.Headline = "The Drive Reports A Problem"; x.Detail = "Windows gives this drive a warning. Make sure your important files also exist somewhere else, then have the drive checked. " + used + logged; }
            else if (errors > 0 || media > 0) { x.Headline = errors > 0 ? Many(errors, "Drive Error") + " In " + Span(f.Log.Days) : Many(media, "Damaged Spot") + " On The Drive"; x.Detail = (media > 0 ? "The drive found " + Many(media, "spot") + " it could not read. " : "") + (logged == "" ? "" : logged + " ") + "Make sure your important files also exist somewhere else, and have the drive checked if this keeps happening."; }
            else if (wear >= 80) { x.Headline = "The Drive Is Getting Old"; x.Detail = used + "It still works, but plan for a new drive and keep copies of important files somewhere else. " + logged; }
            else if (health == "Healthy") { x.Headline = "Drive Is Healthy"; x.Detail = "Windows reports no problems with it. " + used + logged; }
            else { x.Headline = "No Drive Errors Found"; x.Detail = used + logged; }
            x.Detail = x.Detail.Trim();
            x.Fix = health == "Healthy" && errors == 0 && media == 0 ? "Plan for a new drive and keep copies of important files somewhere else, because this one has used " + Math.Round(wear) + "% of its expected life."
                : "Make a copy of your important files first, because the drive in this PC reports problems.";
            return x;
        }

        static Factor Heat(Facts f)
        {
            if (f.Live == null) return null;
            bool cpuKnown = f.Live.Has("cpuTempC"), gpuKnown = f.Live.Has("gpuTempC"), slowed = f.Live.Bool("cpuHeldBack"); if (!cpuKnown && !gpuKnown && !slowed) return null;
            double cpu = f.Live.Num("cpuTempC"), gpu = f.Live.Num("gpuTempC"), score = 100;
            if (cpuKnown) score = Math.Min(score, Curve(cpu, 75, 100, 85, 80, 92, 55, 100, 20));
            if (gpuKnown) score = Math.Min(score, Curve(gpu, 72, 100, 80, 80, 87, 50, 95, 15));
            if (slowed) score = Math.Min(score - 20, 60);
            bool charger = f.Live.Obj("battery").Bool("pluggedIn");
            double hottest = Math.Max(cpuKnown ? cpu : 0, gpuKnown ? gpu : 0);
            var x = new Factor { Id = "heat", Title = "Heat", Weight = 10, Page = "device", Score = Round(Math.Max(5, score)) };
            x.Headline = slowed ? "The Processor Is Being Held Back" : x.Status == "good" ? (hottest < 72 ? "Running Cool" : "Running Warm") : "Running Hot";
            var now = (cpuKnown ? "The processor is at " + cpu + " °C" : "") + (gpuKnown ? (cpuKnown ? " and the graphics card is at " : "The graphics card is at ") + gpu + " °C" : cpuKnown && f.Live.Bool("gpuAsleep") ? ", and the graphics card is asleep because nothing needs it" : "") + (cpuKnown || gpuKnown ? ". " : "");
            x.Detail = now + (slowed ? "The processor is running slower than normal to stay cool" + (charger ? ". Use" : " or to save power. Plug in the charger, use") + " a hard surface and keep the air vents free."
                : x.Status == "good" ? (hottest < 72 ? "That is a normal temperature." : "That is normal while working hard.") : "Use a hard surface, keep the air vents free, and give it a break from heavy work if the fans stay loud.");
            x.Fix = slowed ? (charger ? "Give" : "Plug in the charger and give") + " the PC some air, because the processor is being held back right now." : "Give the PC some air, because it is running hot at " + hottest + " °C.";
            return x;
        }

        static Factor Security(Facts f)
        {
            if (f.Device == null) return null;
            var s = f.Device.Obj("security"); double got = 0, of = 0; var bad = new List<Trouble>(); var good = new List<string>();
            var antivirus = s.Str("antivirus"); var name = s.Str("antivirusName", "Antivirus");
            if (antivirus == "On")
            {
                of += 40; if (!s.Has("antivirusUpToDate") || s.Bool("antivirusUpToDate")) { got += 40; good.Add(name + " is on"); }
                else { got += 25; bad.Add(new Trouble(70, "Antivirus Needs An Update", name + " is on, but its list of known threats is old. Open Windows Security and check for updates.", "Check for antivirus updates in Windows Security, because its list of known threats is old.")); }
            }
            else if (antivirus == "Off") { of += 40; bad.Add(new Trouble(15, "Antivirus Is Off", "Nothing is checking your files for threats. Open Windows Security and turn protection back on.", "Turn antivirus protection back on in Windows Security, because nothing is checking your files for threats.")); }
            var firewall = s.Str("firewall"); var open = s.Strings("firewallOffFor");
            if (firewall == "On" && open.Count == 0) { of += 25; got += 25; good.Add("the firewall is on"); }
            else if (firewall == "On") { of += 25; got += 12; bad.Add(new Trouble(60, "Firewall Is Off For " + open[0], "The firewall is off for " + open[0].ToLowerInvariant() + ". Open Windows Security and turn it on there too, above all before using Wi-Fi at an event.", "Turn the firewall on for " + open[0].ToLowerInvariant() + " too in Windows Security, above all before using Wi-Fi at an event.")); }
            else if (firewall == "Off") { of += 25; bad.Add(new Trouble(40, "Firewall Is Off", "Other devices on the same network can reach this PC more easily. Open Windows Security and turn the firewall back on.", "Turn the firewall back on in Windows Security, because other devices on the same network can reach this PC more easily.")); }
            if (s.Has("lastUpdateAt"))
            {
                var at = Time.FromMs(s.Long("lastUpdateAt")).ToLocalTime(); int age = (int)Math.Max(0, (DateTime.Now - at).TotalDays); of += 20; got += age <= 45 ? 20 : age <= 90 ? 10 : 0;
                if (age <= 45) good.Add("Windows was last updated on " + Day(at)); else bad.Add(new Trouble(age <= 90 ? 75 : 55, "Windows Was Last Updated " + age + " Days Ago", "The newest Windows update went in on " + Day(at) + ". Open Windows Update in Settings and check for updates.", "Check for updates in Windows Settings, because the last one went in " + age + " days ago."));
            }
            if (s.Has("secureBoot"))
            {
                of += 15; if (s.Bool("secureBoot")) { got += 15; good.Add("Secure Boot is on"); }
                else bad.Add(new Trouble(75, "Secure Boot Is Off", "Secure Boot stops harmful software from starting before Windows does. It is a setting of the PC itself, so ask someone you trust before changing it.", "Ask someone you trust about Secure Boot, because it is off and it stops harmful software from starting before Windows does."));
            }
            if (of == 0) return null;
            double score = Math.Min(100 * got / of, bad.Select(b => b.AtMost).DefaultIfEmpty(100).Min());   // one open door is not made good by three closed ones
            var x = new Factor { Id = "security", Title = "Security", Weight = 10, Urgency = antivirus == "Off" ? 3 : 1, Page = "device", Score = Round(score), Headline = bad.Count == 0 ? "Protection Is On" : bad[0].Headline };
            x.Detail = (bad.Count == 0 ? "" : string.Join(" ", bad.Select(b => b.Detail)) + (good.Count > 0 ? " " : "")) + (good.Count == 0 ? "" : Sentence(good)) + (s.Bool("restartPending") ? " A Windows update is waiting for a restart, so restart when it suits you." : "");
            x.Fix = bad.Count == 0 ? "" : bad[0].Fix;
            return x;
        }

        sealed class Trouble { public readonly int AtMost; public readonly string Headline, Detail, Fix; public Trouble(int atMost, string headline, string detail, string fix) { AtMost = atMost; Headline = headline; Detail = detail; Fix = fix; } }

        static Factor Startup(Facts f)
        {
            if (f.Startup == null || !f.Startup.Has("enabledCount")) return null;
            int count = f.Startup.Int("enabledCount");
            var x = new Factor { Id = "startup", Title = "Startup", Weight = 5, Page = "optimizer", Score = Round(Curve(count, 5, 100, 8, 85, 12, 65, 20, 35, 30, 10)), Headline = count == 0 ? "No Apps Start With Windows" : Many(count, "App") + (count == 1 ? " Starts With Windows" : " Start With Windows") };
            var spare = f.Startup.List("items").Where(i => i.Bool("enabled") && i.Has("name") && (i.Str("suggestion") == "off" || (x.Status != "good" && i.Str("suggestion") != "keep"))).OrderBy(i => i.Str("suggestion") == "off" ? 0 : 1).Select(i => i.Str("name")).Distinct().Take(3).ToList();
            x.Detail = x.Status == "good" ? "That is a reasonable number." + (spare.Count > 0 ? " You can still turn off " + List(spare) + " if you do not need " + (spare.Count == 1 ? "it" : "them") + " right away." : "")
                : "They all open when you sign in and keep using memory. " + (spare.Count > 0 ? "You could turn off " + List(spare) + ", and open " + (spare.Count == 1 ? "it" : "them") + " yourself when needed." : "Turn off the ones you do not need right away.");
            x.Fix = "Turning off startup apps you do not need will help most right now, because " + count + " of them open every time you sign in.";
            return x;
        }

        static Factor Stability(Facts f)
        {
            var l = f.Log; if (l == null) return null;
            var crashes = l.Crashes ?? new List<Crash>(); var here = crashes.Where(c => c.Installed).ToList(); var gone = crashes.Where(c => !c.Installed).ToList(); int count = here.Sum(c => c.Count);
            // A program that crashes in a loop counts once a day, so one broken helper does not look like a broken PC.
            double score = 100 - Math.Min(60, 25 * l.BlueScreens) - Math.Min(36, 12 * l.Shutdowns) - Math.Min(20, 2 * here.Sum(c => c.OnDays));
            var x = new Factor { Id = "stability", Title = "Stability", Weight = 5, Page = "device", Score = Round(Math.Max(5, score)) };
            x.Headline = l.BlueScreens > 0 ? Many(l.BlueScreens, "Blue Screen") + " In " + Span(l.Days) : l.Shutdowns > 0 ? Many(l.Shutdowns, "Unexpected Shutdown") + " In " + Span(l.Days) : count > 0 ? Many(count, "App Crash") + " In " + Span(l.CrashDays)
                : gone.Count > 0 ? "Nothing Is Crashing Now" : l.Crashes == null ? "No Unexpected Shutdowns In " + Span(l.Days) : "No Crashes In " + Span(Math.Min(l.Days, l.CrashDays));
            var span = " in the last " + Days(l.Days); var text = new List<string>();
            if (l.BlueScreens > 0) text.Add("Windows stopped with a blue screen " + Times(l.BlueScreens) + span + When(l.BlueScreens, l.LastBlueScreen) + ". If it happens again, check for Windows and driver updates.");
            if (l.Shutdowns > 0) text.Add("The PC switched off suddenly " + Times(l.Shutdowns) + span + ". Windows noticed " + (l.Shutdowns == 1 ? "it" : "the latest one") + " when it started again on " + Day(l.LastShutdown) + ". "
                + (l.Forced == l.Shutdowns ? "The power button was held down, which can lose unsaved work. If the PC freezes often, install Windows and driver updates."
                : (l.Forced > 0 ? "The power button was held down " + Times(l.Forced) + ", and otherwise it lost power or froze." : (l.BlueScreens == 0 ? "There was no blue screen and the power button was not used" : "The power button was not used") + ", so it lost power or froze.") + " Save your work often, and install Windows and driver updates if it keeps happening."));
            if (l.BlueScreens + l.Shutdowns == 0) text.Add(l.Crashes == null || crashes.Count > 0 ? "Windows ran without a blue screen or an unexpected shutdown" + span + "." : "Windows and your apps ran without a crash or an unexpected shutdown in the last " + Days(Math.Min(l.Days, l.CrashDays)) + ".");
            if (count > 0) text.Add(here[0].Name + " crashed " + Times(here[0].Count) + When(here[0].Count, here[0].Last) + (here.Count > 1 ? ", and " + Many(here.Count - 1, "other app") + " crashed " + Times(count - here[0].Count) : "") + ". Updating the app often fixes this.");
            if (gone.Count > 0) text.Add(gone[0].Name + (gone.Count > 1 ? " and " + Many(gone.Count - 1, "other app") : "") + (count > 0 ? " also" : "") + " crashed " + Times(gone.Sum(c => c.Count)) + ", but " + (gone.Count > 1 ? "they are" : "it is") + " no longer on this PC, so that is solved.");
            x.Detail = string.Join(" ", text);
            x.Fix = l.BlueScreens > 0 ? "Check for Windows and driver updates, because Windows stopped with a blue screen " + Times(l.BlueScreens) + span + "." : l.Shutdowns > 0 ? (l.Forced == l.Shutdowns ? "Give the PC a minute before you hold the power button, because it was forced off " : "Save your work often, because the PC switched off suddenly ") + Times(l.Shutdowns) + span + "."
                : count > 0 ? "Update " + here[0].Name + ", because it keeps crashing." : "";
            return x;
        }

        // ---- The answer ----

        internal static object Answer(List<Factor> factors)
        {
            double weight = factors.Sum(x => x.Weight); int score = weight == 0 ? 0 : Round(factors.Sum(x => x.Score * x.Weight) / weight); var worst = Worst(factors);
            if (factors.Any(x => x.Urgency > 1 && x.Status != "good")) score = Math.Min(score, 49);   // a failing drive or no antivirus is not made good by everything else
            return new
            {
                score, grade = score >= 85 ? "Excellent" : score >= 70 ? "Good" : score >= 50 ? "Fair" : "Needs Care", summary = Summary(factors), checkedAt = Time.NowMs,
                first = worst == null ? null : worst.Id,                               // the part the summary is about, so the window opens on that one
                factors = factors.Select(x => new { id = x.Id, title = x.Title, score = x.Score, weight = x.Weight, status = x.Status, headline = x.Headline, detail = x.Detail, action = new { label = Labels[x.Page], page = x.Page } }).ToList()
            };
        }

        static readonly Dictionary<string, string> Labels = new Dictionary<string, string> { { "cleaner", "Open Cleaner" }, { "battery", "Open Battery" }, { "optimizer", "Open Optimizer" }, { "device", "Open Device" } };

        // The biggest loss of points goes first, except for what cannot wait or cannot be fixed. Null when everything is good.
        static Factor Worst(List<Factor> factors) { return factors.Where(x => x.Status != "good").OrderByDescending(x => x.Weight * (100 - x.Score) * x.Urgency).FirstOrDefault(); }

        internal static string Summary(List<Factor> factors)
        {
            if (factors.Count == 0) return "Nothing could be checked right now.";
            var worst = Worst(factors);
            return worst == null ? "Everything that was checked looks good." : worst.Fix;
        }

        // ---- Words ----

        static string Many(long n, string thing) { return n + " " + thing + (n == 1 ? "" : thing.EndsWith("h") ? "es" : "s"); }
        static string Times(int n) { return n == 1 ? "once" : n == 2 ? "twice" : n + " times"; }
        static string When(int n, DateTime last) { return (n == 1 ? ", on " : ", the latest on ") + Day(last); }
        static string Days(int n) { return n == 1 ? "day" : n + " days"; }
        static string Span(int n) { return n == 1 ? "1 Day" : n + " Days"; }
        static string List(List<string> names) { return names.Count < 2 ? string.Join("", names) : string.Join(", ", names.Take(names.Count - 1)) + (names.Count > 2 ? ", or " : " or ") + names.Last(); }
        static string Sentence(List<string> parts) { var s = parts.Count < 2 ? parts[0] : string.Join(", ", parts.Take(parts.Count - 1)) + (parts.Count > 2 ? ", and " : " and ") + parts.Last(); return char.ToUpperInvariant(s[0]) + s.Substring(1) + "."; }
        static string Day(DateTime d) { return d.ToString(d.Year == DateTime.Now.Year ? "MMM d" : "MMM d, yyyy", CultureInfo.InvariantCulture); }
    }
}
