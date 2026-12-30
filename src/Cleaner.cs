// Finds what can be cleaned, shows the exact list, and removes only what the owner reviewed and confirmed.
//   scan    -> categories with their items (read-only)
//   prepare -> freezes the ticked items into a plan; the review sheet shows exactly that plan
//   clean   -> works through that one plan, checking every item again first
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace LaptopCare
{
    public static class Cleaner
    {
        // ---- what the scan produces ---------------------------------------------------------------------------------

        public sealed class Item
        {
            public string Id, Name, Path, Root, Note, Blocked;
            public long Bytes; public int Files; public long Touched;      // FILETIME of the newest change inside
            public bool IsFolder, Loose;                                  // Loose: a throw-away browser profile, whose "Cookies" and "Login Data" are nobody's
            public string[] Programs;                                     // must be closed before this item may go
            public string LockFile;                                       // exists while a Chromium browser uses this profile
            public string Home; public string[] Watch;                    // the app's own folder and its caches: when any of them is in use, the app is open
            public string Data;                                           // Recycle Bin: the one file this record stands for; two can have the same old path
            public Func<string> StillTrue;                                // looks again at the reason this was offered; null when it still holds
            public long TopWritten, TopLength;                            // what the entry itself looked like at scan time
            public Guard.Seen Seen;                                       // what the whole folder held at scan time
        }

        public sealed class Category
        {
            public string Id, Group, Title, Detail, Effect, Note;
            public string Action = "delete";                              // delete, recycle, bin, admin
            public bool Preselected;
            public string AdminTask;
            public bool Checked = true;                                   // admin groups are unknown until Windows gives permission
            public List<Item> Items = new List<Item>();
            public long Bytes { get { return Items.Where(i => i.Blocked == null).Sum(i => i.Bytes); } }
            public int Count { get { return Items.Count(i => i.Blocked == null); } }
        }

        sealed class Scan
        {
            public string Id = Guid.NewGuid().ToString("N").Substring(0, 8);
            public long At = Time.NowMs; public DateTime Now = DateTime.UtcNow;
            public Running Running; public Args Apps;
            public ConcurrentBag<Category> Found = new ConcurrentBag<Category>();
            public List<Category> Categories = new List<Category>();
            public List<object> Kept = new List<object>();
            public long Seconds;
            public long Before(double days) { return Now.AddDays(-days).ToFileTimeUtc(); }
        }

        sealed class Plan { public string Id, ScanId; public long At; public List<KeyValuePair<Category, List<Item>>> Parts = new List<KeyValuePair<Category, List<Item>>>(); }

        static readonly object Gate = new object();
        static Scan _scan; static Plan _plan; static int _busy;           // _busy: 0 idle, 1 scanning, 2 cleaning

        // Places, settable so tests can run on a made-up home folder.
        public sealed class Places
        {
            public string Temp = Known.Temp, Local = Known.Local, Roaming = Known.Roaming, LocalLow = Known.LocalLow, ProgramData = Known.ProgramData, Home = Known.Home;
            public string[] Personal = new[] { Known.Downloads, Known.Desktop, Known.Documents };
            public string PublicDocuments = Path.Combine(Known.SystemDrive, @"Users\Public\Documents");
            public string[] Drives = new[] { Known.SystemDrive };
            public Func<string, IEnumerable<RecycleBin.Record>> BinRecords = RecycleBin.Records;   // tests use a made-up bin, never the owner's
            public Func<string, bool> EmptyBin = RecycleBin.Empty;
            public Func<string, long> BinRoom = RecycleBin.Room;
        }
        public static Places At = new Places();

        static readonly Dictionary<string, string> CacheNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "Cache", "Page Cache" }, { "Code Cache", "Script Cache" }, { "CachedData", "Script Cache" }, { "GPUCache", "Graphics Cache" }, { "DawnGraphiteCache", "Graphics Cache" }, { "DawnWebGPUCache", "Graphics Cache" },
            { "GrShaderCache", "Graphics Cache" }, { "GraphiteDawnCache", "Graphics Cache" }, { "ShaderCache", "Graphics Cache" }, { "component_crx_cache", "Component Setup Files" }, { "extensions_crx_cache", "Extension Setup Files" }, { "CachedExtensionVSIXs", "Extension Setup Files" }
        };

        // ---- helpers ------------------------------------------------------------------------------------------------

        static Item FromFile(string folder, Entry e, string name = null, string note = null)
        {
            return new Item { Name = name ?? e.Name, Path = folder + "\\" + e.Name, Root = folder, Note = note, Bytes = e.Alloc, Files = 1, Touched = Math.Max(e.Created, e.Written), TopWritten = e.Written, TopLength = e.Length };
        }

        static Item FromFolder(DirNode n, string name = null, string note = null, bool loose = false)
        {
            var path = n.FullPath;
            return new Item { Name = name ?? n.Name, Path = path, Root = Path.GetDirectoryName(path), Note = note, Bytes = n.Alloc, Files = n.FileCount, Touched = Math.Max(n.NewestTouch, n.Created), IsFolder = true, Loose = loose, TopWritten = n.Written, Seen = Guard.Seen.Of(n) };
        }

        static bool Unreadable(DirNode n) { return (n.Flags & NodeFlags.Denied) != 0 || (n.Dirs != null && n.Dirs.Any(Unreadable)); }

        static IEnumerable<DirNode> Kids(DirNode n) { return n == null || n.Dirs == null ? Enumerable.Empty<DirNode>() : n.Dirs.Where(d => (d.Flags & (NodeFlags.Link | NodeFlags.CloudOnly)) == 0); }

        static DirNode Measure(string path, CancellationToken cancel, int threads = 4)
        {
            if (!Directory.Exists(path)) return null;
            return new FastScan { Cancel = cancel, Threads = threads }.Run(path);
        }

        static string Plural(int n, string one, string many) { return n.ToString("N0") + " " + (n == 1 ? one : many); }

        static readonly string[] ProjectMarks = { ".git", "node_modules", "package.json", "pyvenv.cfg", "requirements.txt", "pyproject.toml", "cargo.toml", "go.mod", "pubspec.yaml", "composer.json" };
        static bool IsProjectMark(string name) { return ProjectMarks.Contains(name, StringComparer.OrdinalIgnoreCase) || name.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase); }

        // ---- the scan -----------------------------------------------------------------------------------------------

        static object RunScan(RpcContext ctx)
        {
            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) throw new UserError(_busy == 2 ? "Cleaning is still running. Scan again when it is done." : "A scan is already running.");
            var watch = Stopwatch.StartNew(); var s = new Scan();
            try
            {
                s.Running = Running.Now();
                var kinds = new ConcurrentDictionary<DirNode, Kind>();
                var temp = new FastScan { Cancel = ctx.Cancel, Threads = 8, KeepFile = (d, n, a, t) => { if (d.Parent == null) return true; Mark(kinds, d, KindOf(n, a)); return false; }, SkipDir = (d, n) => { if (IsProjectMark(n)) Mark(kinds, d, Kind.Never); return false; } };
                var cutOff = new ConcurrentBag<KeyValuePair<DirNode, string>>();
                var data = new FastScan { Cancel = ctx.Cancel, Threads = 8 };
                data.SkipDir = (d, n) => { if (n.EndsWith(Guard.Claimed, StringComparison.Ordinal)) cutOff.Add(new KeyValuePair<DirNode, string>(d, n)); return d.Parent != null && d.Parent.Parent == null && d.Name == "Local" && (Same(d, n, At.Temp) || n.Equals("Claude-Data", StringComparison.OrdinalIgnoreCase)); };
                var steps = new List<KeyValuePair<string, Action>>
                {
                    Step("Temporary Files", () => TempFolder(s, temp.Run(At.Temp), kinds)),
                    Step("Browsers And Apps", () => { AppData(s, data.Run(Path.GetDirectoryName(At.Local)), ctx.Cancel); CutOff(s, cutOff); }),
                    Step("Driver Setup Files", () => DriverFiles(s, ctx.Cancel)),
                    Step("Downloads And Documents", () => PersonalFolders(s, ctx.Cancel)),
                    Step("Folders Of Removed Apps", () => Leftovers(s, ctx)),
                    Step("Recycle Bin", () => Bin(s)),
                    Step("Things To Keep", () => KeptOutside(s, ctx.Cancel)),
                };
                WindowsFiles(s);
                int done = 0; var running = new ConcurrentDictionary<string, bool>();
                var tasks = steps.Select(x => Task.Factory.StartNew(() =>
                {
                    running[x.Key] = true;
                    try { x.Value(); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception e) { Log.Error("cleaner scan: " + x.Key, e); }
                    bool gone; running.TryRemove(x.Key, out gone); Interlocked.Increment(ref done);
                }, TaskCreationOptions.LongRunning)).ToArray();
                var all = Task.WhenAll(tasks); var sent = new HashSet<string>();
                while (!all.Wait(250))
                {
                    foreach (var c in s.Found.Where(c => sent.Add(c.Id))) ctx.Emit("cleaner.category", Brief(c));
                    ctx.Emit("cleaner.progress", new { done, total = steps.Count, label = running.Keys.OrderBy(k => k == "Temporary Files" ? 1 : 0).FirstOrDefault(), files = temp.FilesSeen + data.FilesSeen, bytes = temp.BytesSeen + data.BytesSeen, seconds = watch.ElapsedMilliseconds / 1000 });
                }
                ctx.Cancel.ThrowIfCancellationRequested();
                NoOverlap(s.Found);
                s.Categories = s.Found.Where(c => c.Items.Count > 0 || c.Action == "admin").ToList();
                int id = 0;
                foreach (var c in s.Categories) { c.Items = c.Items.OrderBy(i => i.Blocked != null).ThenByDescending(i => i.Bytes).ToList(); foreach (var i in c.Items) i.Id = s.Id + "-" + (++id); }
                s.Seconds = watch.ElapsedMilliseconds / 1000;
                lock (Gate) { _scan = s; _plan = null; }
                Remember(s);
                return Summary(s);
            }
            catch (AggregateException e) when (e.Flatten().InnerExceptions.Any(x => x is OperationCanceledException)) { throw new OperationCanceledException(); }
            finally { Interlocked.Exchange(ref _busy, 0); }
        }

        // For the next start of the app: what the last scan found, and what is left of it after a cleaning.
        static void Remember(Scan s) { try { Json.Save(Path.Combine(AppInfo.DataDir, "last-scan.json"), new { at = s.At, safeBytes = Total(s, "safe"), reviewBytes = Total(s, "review") }); } catch (Exception e) { Log.Error("cleaner", e); } }

        // Nothing may stand in two groups: it would count twice, and cleaning the one would change the other. The outer folder wins.
        static void NoOverlap(IEnumerable<Category> all)
        {
            var own = all.Where(c => c.Action == "delete" || c.Action == "recycle").ToList();
            var folders = new HashSet<string>(own.SelectMany(c => c.Items).Where(i => i.IsFolder).Select(i => i.Path), StringComparer.OrdinalIgnoreCase);
            foreach (var c in own) c.Items.RemoveAll(i => { for (int at = i.Path.LastIndexOf('\\'); at > 2; at = i.Path.LastIndexOf('\\', at - 1)) if (folders.Contains(i.Path.Substring(0, at))) return true; return false; });
        }

        // What is left of folders that an earlier cleaning was deleting when the app or the PC stopped.
        static void CutOff(Scan s, IEnumerable<KeyValuePair<DirNode, string>> found)
        {
            var c = new Category { Id = "cut-off", Group = "safe", Preselected = true, Title = "Rest Of An Earlier Cleaning", Detail = "Caches that PC Care was deleting when it was stopped halfway.", Effect = "Nothing changes for you." };
            foreach (var f in found) { var n = Kids(f.Key).FirstOrDefault(d => d.Name == f.Value); if (n != null && !Unreadable(n)) c.Items.Add(FromFolder(n, n.Name.Replace(Guard.Claimed, ""))); }
            s.Found.Add(c);
        }

        static KeyValuePair<string, Action> Step(string name, Action a) { return new KeyValuePair<string, Action>(name, a); }
        static bool Same(DirNode parent, string name, string path) { return string.Equals(parent.FullPath + "\\" + name, path, StringComparison.OrdinalIgnoreCase); }
        static long Total(Scan s, string group) { return s.Categories.Where(c => c.Group == group).Sum(c => c.Bytes); }

        // ---- Temp ---------------------------------------------------------------------------------------------------

        static readonly Regex ThrowAway = new Regex(@"^(reelchrome-|scoped_dir\d+_\d+$|puppeteer_dev_(chrome|firefox)_profile-|playwright_(chromium|firefox|webkit)dev_profile-|playwright-artifacts-|(chrome|msedge|brave)\w*_(BITS|url_fetcher|Unpacker|ComponentUnpacker)|\.?(org|com)\.(chromium|google)\.Chrom|lighthouse\.)", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex Hex16 = new Regex("^[0-9a-f]{16}$", RegexOptions.Compiled);

        // Temp is for things that programs throw away, but people and AI tools also work in there. So a thing in Temp only counts as
        // safe when everything in it is of a kind that nobody works on. Projects, databases and sign-ins are not offered at all.
        enum Kind : byte { Nothing, Work, Never }
        static readonly HashSet<string> ThrownAway = new HashSet<string>(("tmp temp log etl evtx dmp mdmp hdmp cache old lock pid exe dll msi msix msp msu mst cab sys inf cat mui pyd node ocx tlb pdb ico cur ani manifest xsl " +
            "ttf otf woff woff2 fon pak crx blockmap nupkg part partial crdownload download " + "lcdel").Split(' '), StringComparer.OrdinalIgnoreCase);
        static readonly HashSet<string> NotOurs = new HashSet<string>("db db3 sqlite sqlite3 sqlitedb s3db mdb accdb mdf ldf ndf dbf frm ibd myd myi realm duckdb env pem key ppk pfx p12 kdbx ovpn rdp".Split(' '), StringComparer.OrdinalIgnoreCase);

        static Kind KindOf(string name, long bytes)
        {
            if (IsProjectMark(name) || Guard.IsSignIn(name)) return Kind.Never;
            int dot = name.LastIndexOf('.'); var type = dot < 0 ? "" : name.Substring(dot + 1);
            if (NotOurs.Contains(type) && !name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase)) return Kind.Never;
            return bytes == 0 || ThrownAway.Contains(type) ? Kind.Nothing : Kind.Work;
        }

        static void Mark(ConcurrentDictionary<DirNode, Kind> kinds, DirNode folder, Kind kind)
        {
            Kind now; if (kind == Kind.Nothing || (kinds.TryGetValue(folder, out now) && now >= kind)) return;
            kinds.AddOrUpdate(folder, kind, (k, old) => old > kind ? old : kind);
        }

        static void TempFolder(Scan s, DirNode root, ConcurrentDictionary<DirNode, Kind> kinds)
        {
            var kindOf = new Dictionary<DirNode, Kind>(); // the strictest kind anywhere inside each folder of Temp
            foreach (var k in kinds) { var n = k.Key; while (n.Parent != null && n.Parent.Parent != null) n = n.Parent; Kind now; kindOf.TryGetValue(n, out now); if (k.Value > now) kindOf[n] = k.Value; }

            var profiles = new Category { Id = "temp-browsers", Group = "safe", Preselected = true, Title = "Leftover Browser Profiles", Detail = "Throw-away Chrome windows that video, design and test tools open in the background and forget to remove. Your own Chrome, with your bookmarks, passwords and history, is somewhere else.", Effect = "Nothing changes for you." };
            var frames = new Category { Id = "video-frames", Group = "safe", Preselected = true, Title = "Video Render Cache", Detail = "Single pictures that your video tool pulled out of clips while rendering, not used for a day or more. Your videos and projects are not here.", Effect = "The next render of the same clip takes longer once." };
            var other = new Category { Id = "temp-files", Group = "safe", Preselected = true, Title = "Old Temporary Files", Detail = "Files that apps left in the Windows Temp folder and did not touch for 3 days or more.", Effect = "Nothing changes for you." };
            var work = new Category { Id = "temp-work", Group = "review", Action = "recycle", Title = "Documents, Media And Code In Temp", Detail = "Pictures, sound, documents, scripts and other files that could be someone's work, left in the Windows Temp folder by apps and AI tools and not touched for 3 days or more.", Effect = "They go to the Recycle Bin, so you can put them back." };
            var ai = new Category { Id = "ai-work", Group = "review", Action = "recycle", Title = "Old AI Session Work Files", Detail = "Work folders of Claude sessions, not touched for 2 days or more. They can hold test videos, pictures and copies of projects, so look inside first.", Effect = "Your chats stay. If you continue an old session, Claude may have to make these files again." };
            long day = s.Before(1), days2 = s.Before(2), days3 = s.Before(3); int newer = 0; long newerBytes = 0; int newerAi = 0, never = 0;

            foreach (var d in Kids(root))
            {
                var lower = d.Name.ToLowerInvariant();
                if (lower == "claude")
                {
                    foreach (var w in Kids(d.Dirs == null ? null : d.Find("s")).Concat(Kids(d).Where(x => Hex16.IsMatch(x.Name)).SelectMany(Kids)))
                    {
                        if (w.Alloc < 1 << 20 || Unreadable(w)) continue;
                        var desk = w.Find("scratchpad") ?? w; var inside = Kids(desk).OrderByDescending(x => x.Alloc).Take(4).Select(x => x.Name).ToList();
                        var i = FromFolder(w, "Session Folder " + w.Name.Substring(0, Math.Min(8, w.Name.Length)), inside.Count > 0 ? "Inside: " + string.Join(", ", inside) : null);
                        if (i.Touched > days2 || s.Running.Mentions(i.Path)) { newerAi++; continue; }
                        ai.Items.Add(i);
                    }
                    continue;
                }
                if (lower.StartsWith("hyperframes-extract-cache"))
                {
                    foreach (var c in Kids(d).Where(x => x.Name.StartsWith("hfcache-", StringComparison.OrdinalIgnoreCase))) Add(frames, FromFolder(c, "Clip Frames " + c.Name.Substring(c.Name.LastIndexOf('-') + 1)), day);
                    continue;
                }
                if (lower == "laptop-care-tests") continue;
                bool throwAway = ThrowAway.IsMatch(d.Name), cutOff = lower.EndsWith(Guard.Claimed, StringComparison.Ordinal); // the second: a cleaning that was stopped halfway
                if (Unreadable(d)) continue; // cannot see everything inside, so its age is not known
                Kind kind = Kind.Nothing; if (!throwAway) kindOf.TryGetValue(d, out kind); if (IsProjectMark(d.Name)) kind = Kind.Never;
                Put(kind, throwAway ? profiles : other, FromFolder(d, null, null, throwAway), throwAway || cutOff ? day : days3);
            }
            foreach (var f in root.Files ?? new List<FileRec>())
                Put(KindOf(f.Name, f.Alloc), other, new Item { Name = f.Name, Path = f.FullPath, Root = root.FullPath, Bytes = f.Alloc, Files = 1, Touched = Math.Max(f.Created, f.Written), TopWritten = f.Written, TopLength = f.Length }, days3);

            void Put(Kind kind, Category safe, Item i, long limit)
            {
                if (kind != Kind.Never) Add(kind == Kind.Work ? work : safe, i, limit); else if (i.Touched <= limit) never++;
            }

            void Add(Category c, Item i, long limit)
            {
                if (i.Touched > limit || s.Running.Mentions(i.Path)) { newer++; newerBytes += i.Bytes; if (c == frames) c.Note = "Clips used in the last day are left alone."; return; }
                c.Items.Add(i);
            }
            if (newer > 0) other.Note = Plural(newer, "newer item was", "newer items were") + " left alone (" + Text.Size(newerBytes) + "), because apps may still need them.";
            if (never > 0) work.Note = Plural(never, "item is", "items are") + " not listed, because a project, a database or a sign-in is inside.";
            if (newerAi > 0) ai.Note = Plural(newerAi, "newer session folder is", "newer session folders are") + " not listed.";
            if (profiles.Items.Count > 200) profiles.Note = "They come back when a video tool renders many clips, so clean here after a big render.";
            foreach (var c in new[] { profiles, frames, other, work, ai }) s.Found.Add(c);
        }

        // ---- browsers and apps --------------------------------------------------------------------------------------

        sealed class Browser { public string Name, Data; }

        static void AppData(Scan s, DirNode root, CancellationToken cancel)
        {
            Func<string, DirNode> local = p => root.Find("Local\\" + p), roaming = p => root.Find("Roaming\\" + p);
            var web = new Category { Id = "browser-cache", Group = "safe", Preselected = true, Title = "Browser Cache", Detail = "Copies of pictures and scripts from websites. Passwords, sign-ins, bookmarks and history are not touched.", Effect = "Websites load a little slower the first time. You stay signed in." };
            var offline = new Category { Id = "offline-sites", Group = "review", Title = "Offline Website Files", Detail = "Files that websites such as Canva, YouTube or Google Docs keep on this PC to open faster. This is not your passwords, sign-ins or history.", Effect = "Websites download them again. You stay signed in, but pages meant for offline use need internet the next time." };
            var apps = new Category { Id = "app-cache", Group = "safe", Preselected = true, Title = "App Cache", Detail = "The same kind of copies, kept by apps such as Teams, Discord and VS Code.", Effect = "Apps open a little slower the first time. You stay signed in." };
            var crash = new Category { Id = "crash-reports", Group = "safe", Preselected = true, Title = "Crash Reports", Detail = "Snapshots that Windows and apps saved when something crashed, older than 7 days.", Effect = "Nothing changes for you." };
            var shaders = new Category { Id = "shader-cache", Group = "safe", Preselected = true, Title = "Graphics Cache", Detail = "Prepared graphics code of games and video apps, not used for 7 days or more.", Effect = "Games and video apps prepare it again when they need it." };
            var updates = new Category { Id = "update-files", Group = "safe", Preselected = true, Title = "Finished Update Files", Detail = "Setup files that apps downloaded to update themselves, older than 14 days.", Effect = "An app downloads its update again if it still needs one." };
            var editing = new Category { Id = "editing-cache", Group = "review", Title = "Editing App Cache", Detail = "Effects, previews and sound waves that CapCut, Premiere and VirtualDJ can make or download again. Your projects and exports are not here.", Effect = "Projects open slower the first time, and CapCut may need internet to get effects again." };
            var dev = new Category { Id = "dev-cache", Group = "review", Title = "Developer Download Cache", Detail = "Packages that npm, pip and similar tools keep after installing them.", Effect = "The next install downloads them again. Your projects stay as they are." };
            var old = new Category { Id = "old-versions", Group = "review", Action = "recycle", Title = "Old App Versions", Detail = "Earlier versions that an app left behind after updating itself. The version you use stays.", Effect = "Nothing changes, unless you want to go back to the old version." };
            long week = s.Before(7), weeks2 = s.Before(14);

            // Every folder that looks like a Chromium profile, in browsers and in apps built on the same engine.
            var browsers = new[]
            {
                new Browser { Name = "Google Chrome", Data = @"Local\Google\Chrome\User Data" }, new Browser { Name = "Microsoft Edge", Data = @"Local\Microsoft\Edge\User Data" }, new Browser { Name = "Brave", Data = @"Local\BraveSoftware\Brave-Browser\User Data" },
                new Browser { Name = "Vivaldi", Data = @"Local\Vivaldi\User Data" }, new Browser { Name = "Opera", Data = @"Local\Opera Software\Opera Stable" }
            };
            foreach (var b in browsers)
            {
                var data = root.Find(b.Data); if (data == null) continue;
                var path = data.FullPath; var lockFile = path + "\\lockfile"; var names = ProfileNames(path);
                var closed = !Disk.Exists(lockFile); var why = closed ? null : "Close " + b.Name + " First";
                foreach (var home in new[] { data }.Concat(Kids(data)))
                {
                    string profile = null; if (home != data) names.TryGetValue(home.Name, out profile);
                    var label = b.Name + (home == data ? "" : ", " + (home.Name == "Default" ? "Main Profile" : home.Name) + (string.IsNullOrEmpty(profile) ? "" : " (" + profile + ")"));
                    foreach (var c in Kids(home).Where(x => CacheNames.ContainsKey(x.Name) && x.Alloc >= 1 << 20)) { var i = FromFolder(c, label, CacheNames[c.Name]); i.LockFile = lockFile; i.Blocked = why; web.Items.Add(i); }
                    var sw = home == data ? null : home.Find(@"Service Worker\CacheStorage");
                    if (sw != null && sw.Alloc >= 5 << 20) { var i = FromFolder(sw, label, "Offline Website Files"); i.LockFile = lockFile; i.Blocked = why; offline.Items.Add(i); }
                }
            }
            foreach (var p in Kids(local(@"Mozilla\Firefox\Profiles")))
                foreach (var c in Kids(p).Where(x => new[] { "cache2", "startupCache", "thumbnails" }.Contains(x.Name) && x.Alloc >= 1 << 20)) web.Items.Add(NeedsClosed(s, FromFolder(c, "Mozilla Firefox", c.Name == "cache2" ? "Page Cache" : c.Name == "thumbnails" ? "Page Pictures" : "Script Cache"), "Firefox", "firefox"));

            var stack = new Stack<DirNode>(); foreach (var top in new[] { root.Find("Local"), root.Find("Roaming") }) if (top != null) stack.Push(top);
            while (stack.Count > 0)
            {
                cancel.ThrowIfCancellationRequested();
                var n = stack.Pop(); var rel = n.FullPath.Substring(root.FullPath.Length + 1);
                if (browsers.Any(b => rel.Equals(b.Data, StringComparison.OrdinalIgnoreCase))) { CrashReports(n, crash, week, 3); continue; }
                if (NotForAppCache.IsMatch(rel)) continue;
                foreach (var k in Kids(n)) stack.Push(k);
                if (n.Name == "Crashpad") { CrashReports(n, crash, week, 1); continue; }
                if (n.Dirs == null || !n.Dirs.Any(d => d.Name == "Code Cache") || !n.Dirs.Any(d => d.Name == "GPUCache" || d.Name == "Cache" || d.Name == "Local Storage")) continue;
                var app = AppName(rel); var caches = Kids(n).Where(x => CacheNames.ContainsKey(x.Name)).ToList(); if (!caches.Any(x => x.Alloc >= 1 << 20)) continue;
                var home = rel.Split('\\').Length > 3 && s.Running.Mentions(n.Parent.FullPath) ? n.Parent.FullPath : n.FullPath; var watch = caches.Select(x => x.FullPath).ToArray(); bool open = IsOpen(s.Running, home, watch);
                foreach (var c in caches.Where(x => x.Alloc >= 1 << 20)) { var i = FromFolder(c, app, CacheNames[c.Name]); i.Home = home; i.Watch = watch; if (open) i.Blocked = "Close " + app + " First"; apps.Items.Add(i); }
            }

            // Crash snapshots.
            var dumps = At.Local + @"\CrashDumps";
            foreach (var e in Disk.List(dumps) ?? new List<Entry>()) if (!e.IsDir && !e.IsLink && Math.Max(e.Created, e.Written) < week) crash.Items.Add(FromFile(dumps, e, null, "Windows Crash Snapshot"));
            foreach (var q in new[] { "ReportArchive", "ReportQueue" }) foreach (var r in Kids(local(@"Microsoft\Windows\WER\" + q))) { var i = FromFolder(r, null, "Windows Error Report"); if (i.Touched < week) crash.Items.Add(i); }
            foreach (var z in Kids(roaming(@"Zoom\logs")).Where(x => x.Name.StartsWith("zoomcrash_", StringComparison.OrdinalIgnoreCase))) { var i = FromFolder(z, "Zoom Crash Report"); if (i.Touched < week) crash.Items.Add(i); }

            // Graphics caches: only what has not been used for a week.
            foreach (var p in new[] { @"Local\NVIDIA\DXCache", @"Local\NVIDIA\GLCache", @"Local\D3DSCache", @"LocalLow\Intel\ShaderCache", @"Local\Intel\ShaderCache", @"Local\AMD\DxCache" })
            {
                var n = root.Find(p); if (n == null) continue; var folder = n.FullPath; var label = p.Contains("NVIDIA") ? "NVIDIA Graphics Cache" : p.Contains("Intel") ? "Intel Graphics Cache" : "Windows Graphics Cache";
                foreach (var e in Disk.List(folder) ?? new List<Entry>()) if (!e.IsDir && !e.IsLink && Math.Max(e.Created, e.Written) < week) shaders.Items.Add(FromFile(folder, e, null, label));
                foreach (var k in Kids(n)) { var i = FromFolder(k, null, label); if (i.Touched < week) shaders.Items.Add(i); }
            }

            // Setup files that updaters keep.
            foreach (var u in Kids(root.Find("Local")).Where(x => x.Name.EndsWith("-updater", StringComparison.OrdinalIgnoreCase)))
            {
                var app = TitleCase(u.Name.Substring(0, u.Name.Length - 8)); var folder = u.FullPath;
                foreach (var e in Disk.List(folder) ?? new List<Entry>())
                {
                    if (e.IsLink || !(e.IsDir ? e.Name == "pending" : e.Name.Equals("installer.exe", StringComparison.OrdinalIgnoreCase))) continue;
                    var i = e.IsDir ? FromFolder(u.Find(e.Name) ?? u, app, "Downloaded Update") : FromFile(folder, e, app, "Last Setup File");
                    if (i.Path != folder && i.Bytes > 0 && i.Touched < weeks2 && !s.Running.Mentions(folder)) updates.Items.Add(i);
                }
            }
            foreach (var v in Kids(roaming(@"LokLokClient\update"))) { var i = FromFolder(v, "LokLok " + v.Name, "Downloaded Update"); if (i.Touched < weeks2 && !s.Running.Mentions(i.Path)) updates.Items.Add(i); }

            // Editing apps.
            foreach (var c in Kids(local(@"CapCut\User Data\Cache")).Where(x => x.Alloc >= 1 << 20)) editing.Items.Add(NeedsClosed(s, FromFolder(c, "CapCut: " + TitleCase(Regex.Replace(c.Name, "([a-z])([A-Z])", "$1 $2").Replace('_', ' ')), "CapCut Cache"), "CapCut", "CapCut"));
            foreach (var c in Kids(roaming(@"Adobe\Common")).Where(x => new[] { "Media Cache", "Media Cache Files", "Peak Files" }.Contains(x.Name) && x.Alloc >= 1 << 20)) editing.Items.Add(NeedsClosed(s, FromFolder(c, "Premiere: " + c.Name, "Adobe Preview Files"), "Premiere", "Adobe Premiere Pro", "AfterFX", "Adobe Media Encoder", "Adobe Audition"));
            var dj = At.Local + @"\VirtualDJ\Cache";
            foreach (var e in Disk.List(dj) ?? new List<Entry>()) if (!e.IsDir && Regex.IsMatch(e.Name, @"^cache\d+\.db$", RegexOptions.IgnoreCase) && e.Alloc >= 1 << 20) editing.Items.Add(NeedsClosed(s, FromFile(dj, e, "VirtualDJ: " + e.Name, "Online Catalog Copy"), "VirtualDJ", "virtualdj", "virtualdj8", "virtualdj_pro"));

            // Developer downloads.
            foreach (var p in new[] { @"npm-cache\_cacache|npm Packages", @"pip\Cache|pip Packages", @"Yarn\Cache|Yarn Packages", @"electron\Cache|Electron Downloads", @"electron-builder\Cache|Electron Builder Downloads", @"node-gyp\Cache|Node Build Headers", @"NuGet\v3-cache|NuGet Packages", @"go-build|Go Build Cache" })
            {
                var parts = p.Split('|'); var n = local(parts[0]); if (n == null || n.Alloc < 1 << 20) continue;
                var i = FromFolder(n, parts[1]); i.Home = i.Path; i.Watch = new[] { i.Path }; if (IsOpen(s.Running, i.Home, i.Watch)) i.Blocked = "In Use Right Now"; dev.Items.Add(i);
            }

            // Versions an app left behind: "Apps\9.4.0.4015" (CapCut) and "app-3.6.5" (GitHub Desktop, Discord and others).
            foreach (var g in new[] { local(@"CapCut\Apps") }.Concat(Kids(root.Find("Local"))).Where(x => x != null).Distinct())
            {
                bool capcut = g.Name == "Apps"; var pattern = capcut ? @"^(\d+(\.\d+){1,3})$" : @"^app-(\d+(\.\d+){1,3})$";
                var versions = Kids(g).Select(d => new { d, m = Regex.Match(d.Name, pattern) }).Where(x => x.m.Success).Select(x => { Version v; return new { x.d, v = Version.TryParse(x.m.Groups[1].Value, out v) ? v : null }; }).Where(x => x.v != null).OrderByDescending(x => x.v).ToList();
                foreach (var x in versions.Skip(1).Where(x => x.d.Alloc >= 5 << 20))
                {
                    var app = capcut ? "CapCut" : TitleCase(g.Name); var i = FromFolder(x.d, app + " " + x.v, "Newer Version In Use: " + versions[0].v);
                    if (s.Running.Mentions(i.Path)) i.Blocked = "In Use Right Now"; else if (capcut) NeedsClosed(s, i, "CapCut", "CapCut");
                    var newest = versions[0].d.FullPath; i.StillTrue = () => Directory.Exists(newest) ? null : "The Newer Version Is Gone";
                    old.Items.Add(i);
                }
            }

            // Big things this app leaves alone on purpose, so nobody wonders where the space went.
            var kept = new[]
            {
                new { path = @"Local\Google\Chrome\User Data\OptGuideOnDeviceModel", title = "Chrome's Built-In AI Model", why = "You chose to keep it." },
                new { path = @"Roaming\Wondershare", title = "Filmora Files And Finished Videos", why = "Your own videos are inside." },
            };
            foreach (var k in kept) { var n = root.Find(k.path); if (n != null && n.Alloc > 100 << 20) lock (s.Kept) s.Kept.Add(new { title = k.title, bytes = n.Alloc, k.why }); }

            foreach (var c in new[] { web, offline, apps, crash, shaders, updates, editing, dev, old }) s.Found.Add(c);
        }

        static void KeptOutside(Scan s, CancellationToken cancel)
        {
            var claude = At.Local + @"\Claude-Data";
            if (Directory.Exists(claude)) { var n = Measure(claude, cancel); if (n.Alloc > 100 << 20) lock (s.Kept) s.Kept.Add(new { title = "Claude Sessions", bytes = n.Alloc, why = "Your chats and their files. Delete old sessions inside the Claude app." }); }
            foreach (var f in new[] { "hiberfil.sys", "pagefile.sys" }) { var e = Disk.Find(Known.SystemDrive + f); if (e.Alloc > 0) lock (s.Kept) s.Kept.Add(new { title = f == "hiberfil.sys" ? "Hibernation File" : "Windows Memory File", bytes = e.Alloc, why = f == "hiberfil.sys" ? "Saves your open work when the battery runs out." : "Windows and your editing apps need it." }); }
        }

        // Windows' own web views are always running, Claude's data is off limits, and Service Worker folders hold app data.
        static readonly Regex NotForAppCache = new Regex(@"^(Local\\Packages\\(MicrosoftWindows\.|Microsoft\.Windows|Claude_)|Local\\(Claude|Claude-Data|Laptop Care|PC Care)(\\|$)|Roaming\\Claude(\\|$)|Local\\Microsoft\\Windows\\)|\\(Service Worker|IndexedDB|Storage)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        static void CrashReports(DirNode n, Category crash, long limit, int depth)
        {
            if (n.Name == "Crashpad")
            {
                var folder = n.FullPath + "\\reports"; var app = AppName(n.FullPath.Substring(Path.GetDirectoryName(At.Local).Length + 1));
                foreach (var e in Disk.List(folder) ?? new List<Entry>()) if (!e.IsDir && !e.IsLink && Math.Max(e.Created, e.Written) < limit) crash.Items.Add(FromFile(folder, e, null, app + " Crash Snapshot"));
                return;
            }
            if (depth > 0) foreach (var k in Kids(n)) CrashReports(k, crash, limit, depth - 1);
        }

        // Whether the app whose folder this is runs now: something names the folder, or one of its caches is in use.
        static bool IsOpen(Running now, string home, string[] caches) { return now.Mentions(home) || caches.Any(c => InUse.Folder(c)); }

        static Item NeedsClosed(Scan s, Item i, string app, params string[] programs)
        {
            i.Programs = programs; if (programs.Any(s.Running.Has)) i.Blocked = "Close " + app + " First";
            return i;
        }

        static readonly Dictionary<string, string> AppNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "Code", "VS Code" }, { "MSTeams", "Microsoft Teams" }, { "Olk", "Outlook" }, { "obs-studio", "OBS Studio" }, { "riot-client-ux", "Riot Client" }, { "OpenAI.Codex", "ChatGPT And Codex" }, { "SharedWebView", "Windows Widgets" },
            { "CapCut", "CapCut" }, { "Chrome", "Google Chrome" }, { "Edge", "Microsoft Edge" }, { "BraveSoftware", "Brave" }, { "WhatsAppDesktop", "WhatsApp" }, { "NVIDIA Corporation", "NVIDIA App" }, { "LokLokClient", "LokLok" }, { "ViberPC", "Viber" }
        };

        // "Roaming\Code\..." or "Local\Packages\MSTeams_8wekyb3d8bbwe\..." -> a name the owner knows.
        static string AppName(string relative)
        {
            var p = relative.Split('\\'); int at = 1;
            if (p.Length > 2 && p[1].Equals("Packages", StringComparison.OrdinalIgnoreCase)) at = 2;
            else if (p.Length > 2 && new[] { "Microsoft", "Google", "Programs" }.Contains(p[1], StringComparer.OrdinalIgnoreCase)) at = 2;
            var name = p.Length > at ? p[at].Split('_')[0] : p[p.Length - 1]; string known;
            return AppNames.TryGetValue(name, out known) ? known : TitleCase(name.Contains(".") ? name.Substring(name.LastIndexOf('.') + 1) : name);
        }

        static string TitleCase(string name) { return Regex.Replace(name.Replace('-', ' ').Replace('_', ' ').Trim(), @"\b[a-z]", m => m.Value.ToUpperInvariant()); }

        // The names the owner gave to Chrome profiles, from the browser's own list. Read-only.
        static Dictionary<string, string> ProfileNames(string userData)
        {
            var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using (var f = new FileStream(userData + "\\Local State", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) using (var r = new StreamReader(f, Encoding.UTF8))
                {
                    var info = new Args(Json.Parse(r.ReadToEnd())).Obj("profile").Obj("info_cache");
                    foreach (var k in info.Raw.Keys) names[k] = info.Obj(k).Str("name");
                }
            }
            catch { }
            return names;
        }

        // ---- driver setup files -------------------------------------------------------------------------------------

        static void DriverFiles(Scan s, CancellationToken cancel)
        {
            var c = new Category { Id = "driver-files", Group = "safe", Preselected = true, Title = "Old Driver Setup Files", Detail = "NVIDIA setup files that were downloaded and unpacked more than 7 days ago. The driver itself is installed somewhere else and stays.", Effect = "NVIDIA App downloads the setup again if you ever repair the driver." };
            var root = Measure(At.ProgramData + @"\NVIDIA Corporation\NVIDIA app\UpdateFramework\ota-artifacts", cancel);
            foreach (var channel in Kids(root))
                foreach (var d in Kids(channel).SelectMany(x => x.Name == "post-processing" ? Kids(x) : new[] { x }))
                {
                    var i = FromFolder(d, null, channel.Name == "nvapp" ? "NVIDIA App Setup" : "NVIDIA Driver Setup");
                    var setup = (Disk.List(i.Path) ?? new List<Entry>()).Where(e => !e.IsDir && e.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)).OrderByDescending(e => e.Length).FirstOrDefault().Name;
                    var version = setup == null ? null : Regex.Match(setup, @"\d+(\.\d+)+").Value;
                    i.Name = (channel.Name == "nvapp" ? "NVIDIA App" : "NVIDIA Driver") + (string.IsNullOrEmpty(version) ? "" : " " + version) + (d.Parent.Name == "post-processing" ? ", Unpacked Files" : ", Setup File");
                    if (i.Bytes >= 1 << 20 && i.Touched < s.Before(7) && !s.Running.Mentions(i.Path) && Disk.CanDelete(i.Path)) c.Items.Add(i);
                }
            s.Found.Add(c);
        }

        // ---- Downloads, Desktop, Documents: things the owner decides about -------------------------------------------

        static readonly Regex SetupName = new Regex(@"(set-?up|(?<!un)install|bootstrap|redist|web-?setup|offline|(?<![a-z])(x64|x86|win64|win32|amd64|64bit|64-bit)(?![a-z]))", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex Partial = new Regex(@"\.(crdownload|part|partial|opdownload|!ut|fdmdownload|aria2|download|~p2s)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        static void PersonalFolders(Scan s, CancellationToken cancel)
        {
            var setups = new Category { Id = "installers", Group = "review", Action = "recycle", Title = "Old Installers", Detail = "Setup files in your Downloads, Desktop and Documents, older than 14 days. Keep the ones you need for reinstalling, such as paid apps.", Effect = "Installed apps keep working." };
            var zips = new Category { Id = "extracted", Group = "review", Action = "recycle", Title = "Archives Already Extracted", Detail = "ZIP files whose contents are all in the folder next to them. Every file inside was compared by name and size.", Effect = "The extracted folder stays as it is." };
            var partial = new Category { Id = "partial", Group = "review", Action = "recycle", Title = "Unfinished Downloads", Detail = "Downloads that stopped halfway more than 7 days ago. They cannot be opened.", Effect = "If you still want one, download it again from the start." };
            long week = s.Before(7), weeks2 = s.Before(14);
            foreach (var place in At.Personal.Concat(new[] { At.PublicDocuments }).Where(Directory.Exists))
            {
                var marks = new ConcurrentDictionary<DirNode, bool>(); var libraries = new ConcurrentDictionary<DirNode, int>();
                var scan = new FastScan { Cancel = cancel, Threads = 4 };
                scan.SkipDir = (d, n) => { if (d.Parent == null && SessionFolders.Contains(n)) return true; if (!IsProjectMark(n)) return false; marks[d] = true; return true; };
                scan.KeepFile = (d, n, a, t) =>
                {
                    if (IsProjectMark(n)) marks[d] = true;
                    var x = Path.GetExtension(n).ToLowerInvariant();
                    if (x == ".dll") libraries.AddOrUpdate(d, 1, (k, v) => v + 1);
                    return a >= 1 << 20 && (t & Native.CloudMask) == 0 && (x == ".exe" || x == ".msi" || x == ".msix" || x == ".msixbundle" || x == ".zip" || Partial.IsMatch(n));
                };
                var root = scan.Run(place); var stack = new Stack<DirNode>(); stack.Push(root);
                while (stack.Count > 0)
                {
                    cancel.ThrowIfCancellationRequested();
                    var n = stack.Pop(); if (n != root && marks.ContainsKey(n)) continue; // a project: leave everything under it alone
                    foreach (var k in Kids(n)) stack.Push(k);
                    foreach (var f in n.Files ?? new List<FileRec>())
                    {
                        var folder = n.FullPath; var touched = Math.Max(f.Created, f.Written); var ext = Path.GetExtension(f.Name).ToLowerInvariant();
                        var i = new Item { Name = f.Name, Path = folder + "\\" + f.Name, Root = folder, Bytes = f.Alloc, Files = 1, Touched = touched, TopWritten = f.Written, TopLength = f.Length };
                        if (s.Running.Mentions(i.Path)) continue;
                        if (Partial.IsMatch(f.Name)) { if (touched < week) { i.Note = "Unfinished Download"; partial.Items.Add(i); } continue; }
                        if (ext == ".zip") { var next = ExtractedTo(n, f, cancel); if (next != null) { i.Note = "All Files Are In \"" + next + "\""; i.StillTrue = () => ExtractedTo(n, f, CancellationToken.None) == null ? "The Extracted Files Are Not All There" : null; zips.Items.Add(i); } continue; }
                        int dlls; libraries.TryGetValue(n, out dlls);
                        if (touched < weeks2 && (ext != ".exe" || (dlls < 3 && IsSetup(i.Path, f.Name)))) { i.Note = SetupNote(s, i.Path, f.Name); setups.Items.Add(i); }
                    }
                }
            }
            foreach (var c in new[] { setups, zips, partial }) s.Found.Add(c);
        }

        static readonly HashSet<string> SessionFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Codex", "ChatGPT", "Claude" }; // work folders of AI sessions in Documents

        static bool IsSetup(string path, string name)
        {
            if (SetupName.IsMatch(Path.GetFileNameWithoutExtension(name))) return true;
            try { var v = FileVersionInfo.GetVersionInfo(path); return new[] { v.FileDescription, v.OriginalFilename, v.InternalName }.Any(x => !string.IsNullOrEmpty(x) && Regex.IsMatch(x, "setup|(?<!un)install|self-extract|7zS|bootstrap", RegexOptions.IgnoreCase)); }
            catch { return false; }
        }

        static string Words(string s) { return Regex.Replace((s ?? "").ToLowerInvariant(), "[^a-z0-9]+", ""); }

        static string SetupNote(Scan s, string path, string name)
        {
            lock (s) if (s.Apps == null) s.Apps = Rpc.Ask("apps.list") ?? new Args(null);
            string product = null; try { product = FileVersionInfo.GetVersionInfo(path).ProductName; } catch { }
            var words = new[] { Words(Regex.Replace(product ?? "", "setup|installer|install", "", RegexOptions.IgnoreCase)), Words(Regex.Match(name, @"^[A-Za-z][A-Za-z ]{3,}").Value.Replace("Setup", "").Replace("Installer", "")) }.Where(w => w.Length >= 4).ToList();
            var app = s.Apps.List("apps").FirstOrDefault(a => { var n = Words(a.Str("name")); return n.Length >= 4 && words.Any(w => n.StartsWith(w) || w.StartsWith(n)); });
            return app != null ? "Already Installed: " + app.Str("name") : "Not Found In Your Apps";
        }

        // The folder beside a ZIP that already holds everything in it, or null.
        static string ExtractedTo(DirNode folder, FileRec zip, CancellationToken cancel)
        {
            var name = Path.GetFileNameWithoutExtension(zip.Name);
            var beside = Kids(folder).ToList(); if (beside.Count == 0) return null;
            try
            {
                using (var stream = new FileStream(zip.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) using (var z = new ZipArchive(stream, ZipArchiveMode.Read))
                {
                    var entries = z.Entries.Where(e => !e.FullName.EndsWith("/") && !e.FullName.EndsWith("\\")).Select(e => new KeyValuePair<string, long>(e.FullName.Replace('/', '\\').TrimStart('\\'), e.Length)).ToList();
                    if (entries.Count == 0 || entries.Count > 200000) return null;
                    var tops = entries.Select(e => e.Key.Split('\\')[0]).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToList();
                    foreach (var d in beside)
                    {
                        // Either extracted into a folder named after the ZIP, or the ZIP's own single folder sits beside it.
                        string prefix = d.Name.Equals(name, StringComparison.OrdinalIgnoreCase) ? d.FullPath + "\\" : tops.Count == 1 && entries.All(e => e.Key.Contains("\\")) && d.Name.Equals(tops[0], StringComparison.OrdinalIgnoreCase) ? folder.FullPath + "\\" : null;
                        if (prefix == null) continue;
                        if (entries.All(e => { cancel.ThrowIfCancellationRequested(); return LengthOf(prefix + e.Key) == e.Value; })) return d.Name;
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { } // not a readable ZIP: nothing to say about it
            return null;
        }

        static long LengthOf(string path) { try { var f = new FileInfo(path.Length < 248 ? path : Native.Long(path)); return f.Exists ? f.Length : -1; } catch { return -1; } }

        // ---- leftovers, Recycle Bin, Windows' own files -------------------------------------------------------------

        static void Leftovers(Scan s, RpcContext ctx)
        {
            var c = new Category { Id = "leftovers", Group = "review", Action = "recycle", Title = "Folders Of Removed Apps", Detail = "Data folders whose app is no longer installed on this PC.", Effect = "If you install that app again, it starts fresh." };
            var found = Rpc.Ask("apps.leftovers", null, new RpcContext { Cancel = ctx.Cancel });
            foreach (var x in found == null ? new List<Args>() : found.List("items"))
            {
                var path = x.Str("path"); if (path == null || Guard.WhyProtected(path) != null || s.Running.Mentions(path)) continue;
                var e = Disk.Find(path); if (e.Name == null || e.IsLink) continue;
                c.Items.Add(e.IsDir ? FromFolder(Measure(path, ctx.Cancel), x.Str("name"), x.Str("reason")) : FromFile(Path.GetDirectoryName(path), e, x.Str("name"), x.Str("reason")));
            }
            s.Found.Add(c);
        }

        // What is in the bins now. Windows sometimes leaves a record behind whose file is gone; nothing can be lost there.
        static IEnumerable<KeyValuePair<string, RecycleBin.Record>> InBin()
        {
            return At.Drives.SelectMany(d => At.BinRecords(d).Where(r => Disk.Exists(r.Data)).Select(r => new KeyValuePair<string, RecycleBin.Record>(d, r)));
        }

        static void Bin(Scan s)
        {
            var c = new Category { Id = "recycle-bin", Group = "review", Action = "bin", Title = "Recycle Bin", Detail = "Everything you already deleted. This is the last place to get it back from.", Effect = "Emptying cannot be undone." };
            foreach (var x in InBin())
            {
                var r = x.Value; var e = Disk.Find(r.Data); if (e.Name == null) continue;
                c.Items.Add(new Item { Name = Path.GetFileName(r.Original), Path = r.Original, Root = x.Key, Data = r.Data, Note = "Deleted " + Time.FromMs(r.Deleted).ToLocalTime().ToString("MMMM d, yyyy"), Bytes = Math.Max(r.Bytes, e.Alloc), Files = 1, Touched = Time.FromMs(r.Deleted).ToFileTimeUtc(), IsFolder = e.IsDir });
            }
            s.Found.Add(c);
        }

        static void WindowsFiles(Scan s)
        {
            if (!Rpc.Has("admin.run")) return;
            Func<string, string, string, string, string, Category> make = (id, task, title, detail, effect) => new Category { Id = id, Group = "windows", Action = "admin", AdminTask = task, Checked = false, Title = title, Detail = detail, Effect = effect };
            s.Found.Add(make("windows-temp", "windows-temp", "Windows Temporary Files", "Files in Windows' own Temp folder, older than 3 days.", "Nothing changes for you."));
            s.Found.Add(make("windows-update", "update-cache", "Old Update Downloads", "Windows Update files that were installed already, older than 10 days. Windows Update itself keeps working.", "Windows downloads a file again if it still needs it."));
            s.Found.Add(make("windows-crash", "crash-files", "Windows Crash Files", "Reports that Windows saved about crashes, older than 7 days.", "Nothing changes for you."));
            s.Found.Add(make("windows-components", "components", "Old Windows Components", "Parts of Windows that newer updates replaced. Windows removes them with its own tool, which can take several minutes.", "Updates that were replaced can no longer be uninstalled one by one."));
        }

        // Asks Windows for permission once, then fills in what the four Windows groups hold.
        static object CheckWindows(RpcContext ctx)
        {
            Current();                                                     // no scan, no question
            var tasks = new Dictionary<string, string> { { "windows-temp", "list-windows-temp" }, { "windows-update", "list-update-cache" }, { "windows-crash", "list-crash-files" }, { "windows-components", "analyze-components" } };
            var answer = new Args(Json.Parse(Json.Write(Rpc.Invoke("admin.run", new Args(new Dictionary<string, object> { { "tasks", tasks.Values.ToArray() } }), ctx)))); var s = Current();   // this takes minutes: a new scan may have ended in the meantime
            foreach (var r in answer.List("results"))
            {
                var c = s.Categories.FirstOrDefault(x => tasks.ContainsKey(x.Id) && tasks[x.Id] == r.Str("id")); if (c == null) continue;
                var d = r.Obj("data"); lock (Gate)
                {
                    c.Checked = r.Bool("ok"); c.Note = r.Bool("ok") && c.Id != "windows-components" ? (d.Int("skippedNewer") > 0 ? Plural(d.Int("skippedNewer"), "newer item is", "newer items are") + " left alone." : null) : r.Str("message"); int n = 0;
                    c.Items = d.List("items").Select(i => new Item { Id = s.Id + "-" + c.Id + "-" + (++n), Name = Path.GetFileName(i.Str("path")), Path = i.Str("path"), Root = Path.GetDirectoryName(i.Str("path")), Bytes = i.Long("bytes"), Files = i.Int("files", 1), Touched = i.Has("modifiedAt") ? Time.FromMs(i.Long("modifiedAt")).ToFileTimeUtc() : 0 }).ToList();
                    if (c.Id == "windows-components" && c.Checked && d.Bool("recommended")) c.Items.Add(new Item { Id = s.Id + "-components", Name = "Replaced Windows Components", Note = "Up To This Size, Windows Decides", Path = Known.Windows + @"\WinSxS", Root = Known.Windows, Bytes = d.Long("bytes"), Files = 0 });
                }
            }
            return Summary(s);
        }

        // ---- answers for the window ---------------------------------------------------------------------------------

        static Scan Current() { lock (Gate) { if (_scan == null) throw new UserError("Scan first."); return _scan; } }

        static object Brief(Category c)
        {
            return new
            {
                id = c.Id, group = c.Group, title = c.Title, detail = c.Detail, effect = c.Effect, note = c.Note, action = c.Action, preselected = c.Preselected, isChecked = c.Checked,
                bytes = c.Bytes, count = c.Count, blockedBytes = c.Items.Where(i => i.Blocked != null).Sum(i => i.Bytes), blockedCount = c.Items.Count(i => i.Blocked != null),
                blocked = c.Items.Where(i => i.Blocked != null).Select(i => i.Blocked).Distinct().Take(4).ToList()
            };
        }

        static object Summary(Scan s)
        {
            lock (Gate) return new
            {
                scanId = s.Id, scannedAt = s.At, seconds = s.Seconds, freeBytes = Disk.FreeBytes(Known.SystemDrive), totalBytes = Disk.TotalBytes(Known.SystemDrive),
                safeBytes = Total(s, "safe"), reviewBytes = Total(s, "review"),
                categories = s.Categories.OrderBy(c => c.Group == "safe" ? 0 : c.Group == "review" ? 1 : 2).ThenByDescending(c => c.Bytes).Select(Brief).ToList(),
                kept = s.Kept
            };
        }

        static object Show(Item i)
        {
            return new { id = i.Id, name = i.Name, path = i.Path, note = i.Note, blocked = i.Blocked, bytes = i.Bytes, files = i.Files, touchedAt = Time.FromFileTime(i.Touched), isFolder = i.IsFolder };
        }

        static Item Find(Args a)
        {
            var s = Current(); var id = a.Str("id"); lock (Gate) { var i = s.Categories.SelectMany(c => c.Items).FirstOrDefault(x => x.Id == id); if (i == null) throw new UserError("That item is no longer in the list. Scan again."); return i; }
        }

        // What is inside a folder, so the owner can decide: the biggest files and how many of each kind.
        static object Peek(Args a, RpcContext ctx)
        {
            var i = Find(a); if (!i.IsFolder) return new { path = i.Path, files = 1, bytes = i.Bytes, types = new object[0], biggest = new object[0] };
            var types = new ConcurrentDictionary<string, long[]>(StringComparer.OrdinalIgnoreCase);
            var scan = new FastScan { Cancel = ctx.Cancel, KeepFile = (d, n, al, at) => { var t = types.GetOrAdd(Path.GetExtension(n).ToLowerInvariant(), k => new long[2]); Interlocked.Increment(ref t[0]); Interlocked.Add(ref t[1], al); return al >= 256 << 10; } };
            var root = scan.Run(i.Path); var all = new List<FileRec>(); var stack = new Stack<DirNode>(); stack.Push(root);
            while (stack.Count > 0) { var n = stack.Pop(); if (n.Files != null) all.AddRange(n.Files); foreach (var k in Kids(n)) stack.Push(k); }
            return new
            {
                path = i.Path, files = root.FileCount, bytes = root.Alloc,
                types = types.OrderByDescending(t => t.Value[1]).Take(8).Select(t => new { type = t.Key == "" ? "No Extension" : t.Key.TrimStart('.').ToUpperInvariant(), files = t.Value[0], bytes = t.Value[1] }).ToList(),
                biggest = all.OrderByDescending(f => f.Alloc).Take(12).Select(f => new { name = f.Name, folder = Path.GetDirectoryName(f.FullPath).Substring(i.Path.Length).TrimStart('\\'), bytes = f.Alloc, modifiedAt = Time.FromFileTime(f.Written) }).ToList()
            };
        }

        // Freezes what the owner ticked. picks: [{categoryId, all, ids, except}]
        static object Prepare(Args a)
        {
            lock (Gate)
            {
                var s = Current(); if (a.Str("scanId") != s.Id) throw new UserError("The list has changed since then. Look at the new scan first.");
                if (Time.NowMs - s.At > 24 * 60 * 60 * 1000) throw new UserError("This scan is more than a day old. Scan again first.");
                var p = new Plan { Id = Guid.NewGuid().ToString("N"), ScanId = s.Id, At = Time.NowMs };
                foreach (var pick in a.List("picks"))
                {
                    var c = s.Categories.FirstOrDefault(x => x.Id == pick.Str("categoryId")); if (c == null) continue;
                    var ids = new HashSet<string>(pick.Strings("ids")); var except = new HashSet<string>(pick.Strings("except"));
                    // The Recycle Bin and Windows' own groups are emptied as a whole.
                    var items = c.Items.Where(i => i.Blocked == null && (c.Action == "bin" || c.Action == "admin" || (pick.Bool("all") ? !except.Contains(i.Id) : ids.Contains(i.Id)))).ToList();
                    if (items.Count > 0 && c.Checked) p.Parts.Add(new KeyValuePair<Category, List<Item>>(c, items));
                }
                if (p.Parts.Count == 0) throw new UserError("Tick at least one item first.");
                _plan = p;
                Func<string, long> sum = action => p.Parts.Where(x => x.Key.Action == action).Sum(x => x.Value.Sum(i => i.Bytes));
                long recycle = sum("recycle"), room = p.Parts.Any(x => x.Key.Action == "bin") ? RecycleBin.Capacity(Known.SystemDrive) : At.BinRoom(Known.SystemDrive); var warnings = new List<string>();
                if (recycle > room) warnings.Add("The Recycle Bin has room for " + Text.Size(room) + " more. What does not fit stays where it is. Empty the bin first if you want all of it to go.");
                return new
                {
                    planId = p.Id, deleteBytes = sum("delete"), recycleBytes = recycle, binBytes = sum("bin"), windowsBytes = sum("admin"), freeBytes = Disk.FreeBytes(Known.SystemDrive), warnings,
                    parts = p.Parts.Select(x => new { categoryId = x.Key.Id, title = x.Key.Title, action = x.Key.Action, effect = x.Key.Effect, bytes = x.Value.Sum(i => i.Bytes), count = x.Value.Count }).ToList()
                };
            }
        }

        static object PlanItems(Args a)
        {
            lock (Gate)
            {
                if (_plan == null || _plan.Id != a.Str("planId")) throw new UserError("Review the list again.");
                var items = _plan.Parts.Where(x => x.Key.Id == a.Str("categoryId")).SelectMany(x => x.Value).ToList();
                return new { total = items.Count, items = items.Skip(a.Int("offset")).Take(Math.Min(500, a.Int("limit", 200))).Select(Show).ToList() };
            }
        }

        // ---- cleaning -----------------------------------------------------------------------------------------------

        // Why an item may not go after all, although it was fine at scan time.
        static string Changed(Item i, Running now)
        {
            if (i.LockFile != null && Disk.Exists(i.LockFile)) return "The Browser Is Open Again";
            if (i.Programs != null && i.Programs.Any(now.Has)) return "The App Is Open Again";
            if (now.Mentions(i.Path)) return "In Use By Another App";
            if (i.Home != null && IsOpen(now, i.Home, i.Watch)) return "The App Is Open Again";
            var e = Disk.Find(i.Path);
            if (e.Name == null) return "Already Gone";
            if (e.IsLink || e.IsDir != i.IsFolder || (i.IsFolder ? Disk.FolderWritten(i.Path) : e.Written) != i.TopWritten || (!i.IsFolder && e.Length != i.TopLength)) return "Changed Since The Scan";
            return i.StillTrue == null ? null : i.StillTrue();
        }

        // To the Recycle Bin, after one more look at everything inside.
        static string Recycle(Item i, Running now, CancellationToken cancel)
        {
            try { return Changed(i, now) ?? (i.IsFolder ? Guard.WhyNotNow(i.Path, i.Seen, cancel) : null) ?? (i.Bytes >= At.BinRoom(Path.GetPathRoot(i.Path)) ? "The Recycle Bin Is Full" : RecycleBin.Send(i.Path, i.Bytes)); }
            catch (OperationCanceledException) { return Stopped; }
        }
        const string Stopped = "You Pressed Stop";

        static object RunClean(Args a, RpcContext ctx)
        {
            Plan p; lock (Gate) { p = _plan; if (p == null || p.Id != a.Str("planId")) throw new UserError("Review the list again before cleaning."); }
            if (Time.NowMs - p.At > 60 * 60 * 1000) throw new UserError("This list is more than an hour old. Scan again first.");
            if (Interlocked.CompareExchange(ref _busy, 2, 0) != 0) throw new UserError("Something is still running. Try again in a moment.");
            lock (Gate) _plan = null; // one confirmation, one run
            try
            {
                long freeBefore = Disk.FreeBytes(Known.SystemDrive), started = Time.NowMs;
                var now = Running.Now(); var stats = new RemoveStats(); var record = new ConcurrentQueue<string>();
                var delete = p.Parts.Where(x => x.Key.Action == "delete").SelectMany(x => x.Value).ToList();
                var recycle = p.Parts.Where(x => x.Key.Action == "recycle").SelectMany(x => x.Value).ToList();
                var admin = p.Parts.Where(x => x.Key.Action == "admin").Select(x => x.Key).ToList();
                bool bin = p.Parts.Any(x => x.Key.Action == "bin");
                long total = delete.Sum(i => i.Bytes) + recycle.Sum(i => i.Bytes); long recycledBytes = 0; int recycledCount = 0, next = -1, done = 0; string label = null;
                Action report = () => ctx.Emit("cleaner.cleaning", new { doneBytes = Math.Min(total, stats.Bytes + Interlocked.Read(ref recycledBytes)), totalBytes = total, doneItems = Volatile.Read(ref done), totalItems = delete.Count + recycle.Count, files = stats.Files, label });

                // Caches and temporary files, a few at a time so the PC stays usable. (Low priority threads would take many times longer.)
                var workers = Enumerable.Range(0, Math.Min(6, Math.Max(1, delete.Count))).Select(_ => new Thread(() =>
                {
                    int n;
                    while (!ctx.Cancel.IsCancellationRequested && (n = Interlocked.Increment(ref next)) < delete.Count)
                    {
                        var i = delete[n]; label = i.Name;
                        try
                        {
                            var why = Changed(i, now);
                            if (why == "Already Gone") { } else if (why != null) stats.Skip(i.Path, why); else Guard.DeletePermanently(i.Path, i.Root, stats, ctx.Cancel, i.Loose, true, i.Seen);
                            if (!Disk.Exists(i.Path)) record.Enqueue("Deleted\t" + i.Bytes + "\t" + i.Path);
                        }
                        catch (Exception e) { Log.Error("clean " + i.Path, e); stats.Skip(i.Path, "Could Not Be Removed"); }
                        Interlocked.Increment(ref done);
                    }
                }) { IsBackground = true }).ToList();
                foreach (var w in workers) w.Start();
                while (workers.Any(w => !w.Join(200))) report();
                report();

                // The Recycle Bin first, so what goes into it in this run can still be taken back.
                long binBytes = 0; var messages = new List<string>(); if (bin && !ctx.Cancel.IsCancellationRequested)
                {
                    // Only what the owner saw: when something was added after the scan, the bin is left for the next review.
                    label = "Recycle Bin"; report();
                    try
                    {
                        var seen = p.Parts.Where(x => x.Key.Action == "bin").SelectMany(x => x.Value).ToDictionary(i => i.Data, StringComparer.OrdinalIgnoreCase); var inside = InBin().ToList();
                        if (inside.Count == 0) messages.Add("The Recycle Bin was empty already.");
                        else if (!inside.All(x => seen.ContainsKey(x.Value.Data))) messages.Add("The Recycle Bin was not emptied, because new files were added to it after your review.");
                        else
                        {
                            foreach (var drive in inside.Select(x => x.Key).Distinct()) At.EmptyBin(drive);
                            foreach (var x in inside.Where(x => !Disk.Exists(x.Value.Data)).Select(x => seen[x.Value.Data])) { binBytes += x.Bytes; record.Enqueue("Recycle Bin Emptied\t" + x.Bytes + "\t" + x.Path); }
                            if (inside.Any(x => Disk.Exists(x.Value.Data))) messages.Add("Windows did not empty all of the Recycle Bin. Try it in File Explorer.");
                        }
                    }
                    catch (Exception e) { Log.Error("clean bin", e); messages.Add("The Recycle Bin was not emptied, because it could not be read."); }
                }

                // Files that may matter go to the Recycle Bin, one by one.
                var recycled = new List<string>(); long since = Time.NowMs;
                foreach (var i in recycle)
                {
                    if (ctx.Cancel.IsCancellationRequested) break;
                    label = i.Name; report();
                    var why = Recycle(i, now, ctx.Cancel); if (why == Stopped) break;
                    if (why == null) { recycled.Add(i.Path); Interlocked.Add(ref recycledBytes, i.Bytes); recycledCount++; record.Enqueue("Recycle Bin\t" + i.Bytes + "\t" + i.Path); }
                    else if (why != "Already Gone") stats.Skip(i.Path, why);
                    Interlocked.Increment(ref done);
                }
                long until = Time.NowMs;
                report();

                // Windows' own files, through the helper that Windows asked permission for.
                long windowsBytes = 0; string later = null, completed = null;
                if (admin.Count > 0 && !ctx.Cancel.IsCancellationRequested)
                {
                    // Whatever happens here, for example a No to Windows' question: what was cleaned before it still goes into the history.
                    const string not = "The files of Windows itself were not cleaned. ";
                    try
                    {
                        var answer = new Args(Json.Parse(Json.Write(Rpc.Invoke("admin.run", new Args(new Dictionary<string, object> { { "tasks", admin.Select(c => "clean-" + c.AdminTask).ToArray() }, { "journal", false } }), ctx))));
                        foreach (var r in answer.List("results"))
                        {
                            if (r.Str("id") == "clean-components" && r.Bool("ok") && r.Obj("data").Long("removedBytes") == 0)
                                completed = r.Str("message") ?? "Windows finished. No increase in free space was measured.";
                            windowsBytes += r.Obj("data").Long("removedBytes"); if (!r.Bool("ok")) messages.Add(r.Str("message"));
                            foreach (var x in r.Obj("data").List("skipped")) stats.Skip(x.Str("path"), x.Str("reason"));
                            bool goesOn = r.Obj("data").Bool("background"); if (goesOn) later = r.Str("message");   // Stop does not stop this step: Windows ends it by itself
                            record.Enqueue((r.Bool("ok") ? "Windows" : goesOn ? "Windows Finishes This By Itself" : "Not Done") + "\t" + r.Obj("data").Long("removedBytes") + "\t" + r.Str("id"));
                        }
                    }
                    catch (OperationCanceledException) { messages.Add(not + "You pressed Stop."); }
                    catch (UserError e) { messages.Add(not + e.Message.Replace(" Nothing was changed.", "")); }
                    catch (Exception e) { Log.Error("clean windows", e); messages.Add(not + "The reason was saved in the app's log."); }
                }
                long freed = stats.Bytes + windowsBytes + binBytes, freeAfter = Disk.FreeBytes(Known.SystemDrive); var ids = new List<string>();
                if (freed > 0 || stats.Files > 0) ids.Add(Journal.Add("clean", "Cleaned " + Text.Size(freed), string.Join(", ", p.Parts.Where(x => x.Key.Action != "recycle").Select(x => x.Key.Title)), freed, stats.Files));
                if (recycled.Count > 0) ids.Add(Journal.Add("recycle", "Moved " + Plural(recycled.Count, "Item", "Items") + " To The Recycle Bin", string.Join(", ", p.Parts.Where(x => x.Key.Action == "recycle").Select(x => x.Key.Title)), recycledBytes, recycled.Count, "cleaner-recycle", new { paths = recycled, since, until }));
                if (completed != null) ids.Add(Journal.Add("clean", "Old Windows Components", completed));
                if (later != null) ids.Add(Journal.Add("clean", "Old Windows Components", later));
                if (ids.Count > 0) try { var dir = Path.Combine(AppInfo.DataDir, "cleaned"); Directory.CreateDirectory(dir); File.WriteAllLines(Path.Combine(dir, ids[0] + ".tsv"), new[] { "What\tBytes\tPath" }.Concat(record), new UTF8Encoding(true)); } catch (Exception e) { Log.Error("cleaner record", e); }
                Forget(p);
                return new
                {
                    freedBytes = freed, removedFiles = stats.Files, recycledBytes, recycledCount, freeBefore, freeAfter, seconds = (Time.NowMs - started) / 1000, stopped = ctx.Cancel.IsCancellationRequested,
                    skippedCount = stats.SkippedCount, skipped = stats.Skipped.Take(200).Select(x => new { path = x.path.Replace(Guard.Claimed, ""), x.reason }).ToList(), messages, historyIds = ids
                };
            }
            finally { Interlocked.Exchange(ref _busy, 0); }
        }

        // Takes what is gone out of the scan in memory, so the page is right without scanning again.
        static void Forget(Plan p)
        {
            lock (Gate)
            {
                if (_scan == null || _scan.Id != p.ScanId) return;
                foreach (var part in p.Parts)
                {
                    var gone = new HashSet<Item>(part.Value.Where(i => part.Key.Action == "admin" || !Disk.Exists(part.Key.Action == "bin" ? i.Data : i.Path)));
                    part.Key.Items = part.Key.Items.Where(i => !gone.Contains(i)).ToList();
                    if (part.Key.Action == "admin") { part.Key.Checked = false; part.Key.Note = null; }
                }
                _scan.Categories = _scan.Categories.Where(c => c.Items.Count > 0 || c.Action == "admin").ToList();
                Remember(_scan);
            }
        }

        public static void Register()
        {
            Rpc.On("cleaner.scan", (a, c) => RunScan(c));
            Rpc.On("cleaner.state", (a, c) =>
            {
                lock (Gate)
                {
                    var last = Json.Load(Path.Combine(AppInfo.DataDir, "last-scan.json"));
                    return new { busy = _busy == 1 ? "scanning" : _busy == 2 ? "cleaning" : null, result = _scan == null ? null : Summary(_scan), last = last == null ? null : last.Raw };
                }
            });
            Rpc.On("cleaner.items", (a, c) =>
            {
                var s = Current(); lock (Gate)
                {
                    var cat = s.Categories.FirstOrDefault(x => x.Id == a.Str("categoryId")); if (cat == null) return new { total = 0, items = new object[0] };
                    return new { total = cat.Items.Count, items = cat.Items.Skip(a.Int("offset")).Take(Math.Min(500, a.Int("limit", 200))).Select(Show).ToList() };
                }
            });
            Rpc.On("cleaner.peek", Peek);
            Rpc.On("cleaner.reveal", (a, c) =>
            {
                var i = Find(a); if (!Disk.Exists(i.Path)) throw new UserError("That item is not there any more.");
                Process.Start(new ProcessStartInfo(Path.Combine(Known.Windows, "explorer.exe"), "/select,\"" + i.Path + "\"") { UseShellExecute = false }); return new { ok = true };
            });
            Rpc.On("cleaner.checkWindows", (a, c) => CheckWindows(c));
            Rpc.On("cleaner.prepare", (a, c) => Prepare(a));
            Rpc.On("cleaner.planItems", (a, c) => PlanItems(a));
            Rpc.On("cleaner.clean", RunClean);
            Journal.OnUndo("cleaner-recycle", (d, c) => RecycleBin.Restore(d.Strings("paths"), d.Long("since"), d.Long("until"), "cleaner-recycle"));
        }
    }
}
