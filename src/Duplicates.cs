// Finds personal files that exist more than once, and knows which personal files have to stay where they are: parts of
// projects and programs, and everything that a video, audio or live-event project uses. Only reads.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace LaptopCare
{
    public static class Duplicates
    {
        public const long Smallest = 1 << 20;        // smaller files are not worth the owner's time
        const int Edge = 64 * 1024, Chunk = 1 << 20;
        const long LargestProject = 200L << 20;      // a project file bigger than this is treated as unreadable

        static bool Same(string a, string b) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
        static string Up(string path) { int cut = path.LastIndexOf('\\'); return cut < 0 ? "" : path.Substring(0, cut); }
        static string NameOf(string path) { return path.Substring(path.LastIndexOf('\\') + 1); }
        static string Stem(string path) { var n = NameOf(path); int dot = n.LastIndexOf('.'); return dot <= 0 ? n : n.Substring(0, dot); }
        static string Ending(string path) { var n = NameOf(path); int dot = n.LastIndexOf('.'); return dot < 0 ? "" : n.Substring(dot); }

        // ---- what has to stay ---------------------------------------------------------------------------------------

        // Projects of these programs only point at their media files. What a project uses, and what lies around it, stays.
        static readonly Dictionary<string, string> Editing = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { ".prproj", "Premiere Project" }, { ".aep", "After Effects Project" }, { ".aepx", "After Effects Project" }, { ".veg", "Vegas Project" }, { ".drp", "DaVinci Resolve Project" },
            { ".vmix", "vMix Preset" }, { ".capcut", "CapCut Project" }, { ".sesx", "Audition Session" }, { ".wfp", "Filmora Project" }, { ".kdenlive", "Kdenlive Project" },
            { ".fcpxml", "Final Cut Project" }, { ".als", "Ableton Project" }, { ".flp", "FL Studio Project" }, { ".rpp", "Reaper Project" }, { ".blend", "Blender Project" }
        };

        // Their files are not plain text, so some of what they use may stay unseen.
        static readonly HashSet<string> Closed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".aep", ".veg", ".drp", ".flp", ".blend", ".capcut" };

        // Presentations can point at videos outside themselves.
        static readonly Dictionary<string, string> Linking = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { { ".pptx", "Presentation" }, { ".pptm", "Presentation" }, { ".ppsx", "Presentation" } };

        // Files that hold a whole collection, or that a program has to find where it left them.
        static readonly Dictionary<string, string> Stores = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { ".pst", "Mail File" }, { ".ost", "Mail File" }, { ".one", "OneNote Notebook" }, { ".onetoc2", "OneNote Notebook" }, { ".db3", "Database" }, { ".sdf", "Database" }, { ".db", "Database" }, { ".sqlite", "Database" }, { ".sqlite3", "Database" },
            { ".mdb", "Database" }, { ".accdb", "Database" }, { ".mdf", "Database" }, { ".ldf", "Database" }, { ".kdbx", "Password File" },
            { ".vhd", "Virtual Disk" }, { ".vhdx", "Virtual Disk" }, { ".vmdk", "Virtual Disk" }, { ".vdi", "Virtual Disk" }, { ".qcow2", "Virtual Disk" }
        };

        static readonly HashSet<string> Media = new HashSet<string>((".mp4 .mov .mkv .avi .wmv .m4v .webm .mts .m2ts .mpeg .mpg .3gp .mxf .mp3 .wav .m4a .aac .flac .ogg .wma .aiff .aif " +
            ".jpeg .jpg .png .gif .bmp .webp .heic .tiff .tif .psd .ai .svg .pdf .pptx .ppt .gtzip").Split(' '), StringComparer.OrdinalIgnoreCase);
        static readonly Regex MediaEnding = new Regex(@"\.(" + string.Join("|", Media.Select(m => m.Substring(1)).OrderByDescending(m => m.Length)) + ")", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex Spare = new Regex(@"\\[^\\]*(auto-?save|backup)[^\\]*\\", RegexOptions.IgnoreCase | RegexOptions.Compiled);   // automatic copies of a project
        static readonly Regex SpareTime = new Regex(@"[-_ ]*\d{4}-\d{2}-\d{2}[-_ ]\d{2}-\d{2}-\d{2}$", RegexOptions.Compiled);

        // A fresh look at the personal folders: the files from a given size on, and everything that ties a file to its place.
        internal sealed class Look
        {
            const int Project = 1, Exe = 2, Dll = 4, Git = 8;
            static readonly HashSet<string> ProjectFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "package.json", "pyvenv.cfg", "requirements.txt", "pyproject.toml", "Cargo.toml", "go.mod", "pubspec.yaml", "composer.json", "appsscript.json", ".clasp.json", "build.gradle", "CMakeLists.txt"
            };
            static readonly HashSet<string> Sessions = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Codex", "ChatGPT", "Claude" };   // work folders of AI sessions in Documents

            sealed class Source { public string File, Title, Kind; }   // Kind only for projects in the personal folders: they also protect what lies around them

            public readonly List<FileRec> Files = new List<FileRec>();
            readonly List<string> _roots = new List<string>();
            readonly HashSet<string> _projects = new HashSet<string>(StringComparer.OrdinalIgnoreCase), _programs = new HashSet<string>(StringComparer.OrdinalIgnoreCase), _sessions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            readonly Dictionary<string, string> _trees = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), _beside = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                                                _used = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase), _names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // keepFrom: collect the files from this size on; 0 for only the rules.
            public static Look Now(long keepFrom, CancellationToken cancel)
            {
                var look = new Look(); var sources = new ConcurrentBag<string>(); var roots = Explorer.At.Personal.Select(r => r.TrimEnd('\\')).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                look._roots.AddRange(roots.Where(r => Disk.Exists(r) && !roots.Any(o => Guard.Inside(r, o))));
                foreach (var root in look._roots)
                {
                    bool documents = Same(root, Explorer.At.Documents.TrimEnd('\\')); var marks = new ConcurrentDictionary<DirNode, int>();
                    Action<DirNode, int> mark = (dir, what) => { if (what != 0) marks.AddOrUpdate(dir, what, (d, had) => had | what); };
                    var scan = new FastScan
                    {
                        Cancel = cancel, Threads = 6,
                        KeepFile = (dir, name, alloc, attr) =>
                        {
                            mark(dir, MarkOf(name)); var ending = Ending(name); if (Editing.ContainsKey(ending) || Linking.ContainsKey(ending)) sources.Add(dir.FullPath.TrimEnd('\\') + "\\" + name);
                            return keepFrom > 0 && (attr & (Native.CloudMask | Native.ReparsePoint)) == 0 && (alloc >= keepFrom || (attr & (Native.Sparse | Native.Compressed)) != 0);
                        },
                        SkipDir = (dir, name) =>
                        {
                            bool git = Same(name, ".git"); if (git || Same(name, "node_modules")) { mark(dir, git ? Git : Project); return true; }
                            if (!documents || dir.Parent != null || !Sessions.Contains(name)) return false;
                            lock (look._sessions) look._sessions.Add(root + "\\" + name); return true;
                        }
                    };
                    var open = new Stack<DirNode>(); open.Push(scan.Run(root.Length == 2 ? root + "\\" : root));
                    while (open.Count > 0) { var n = open.Pop(); if (n.Files != null) look.Files.AddRange(n.Files); if (n.Dirs != null) foreach (var d in n.Dirs) open.Push(d); }
                    foreach (var m in marks)
                    {
                        bool top = m.Key.Parent == null; var path = m.Key.FullPath.TrimEnd('\\'); // one stray package.json does not turn all of Downloads into a project
                        if ((m.Value & Git) != 0 || (!top && (m.Value & Project) != 0)) look._projects.Add(path);
                        else if (!top && (m.Value & (Exe | Dll)) == (Exe | Dll)) look._programs.Add(path);
                    }
                }
                look.ReadSources(sources, cancel);
                return look;
            }

            static int MarkOf(string name)
            {
                if (ProjectFiles.Contains(name)) return Project;
                var e = Ending(name); return Same(e, ".sln") || Same(e, ".csproj") ? Project : Same(e, ".exe") ? Exe : Same(e, ".dll") ? Dll : 0;
            }

            void ReadSources(IEnumerable<string> personal, CancellationToken cancel)
            {
                var list = personal.Select(p =>
                {
                    string kind; bool editing = Editing.TryGetValue(Ending(p), out kind);
                    return new Source { File = p, Kind = editing ? kind : null, Title = (editing ? kind : Linking[Ending(p)]) + " " + (Spare.IsMatch(p) ? SpareTime.Replace(Stem(p), "") + " (Auto-Save)" : Stem(p)) };
                }).Concat(AppSources()).OrderBy(s => Spare.IsMatch(s.File)).ThenBy(s => s.File, StringComparer.OrdinalIgnoreCase).ToList(); // the project itself names a file better than its automatic copies
                Parallel.ForEach(list, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancel }, s => Read(s.File)); // remembered for the loop below
                foreach (var s in list)
                {
                    cancel.ThrowIfCancellationRequested(); var known = Read(s.File);
                    foreach (var path in known.Uses) if (!_used.ContainsKey(path)) _used[path] = s.Title;
                    if (s.Kind != null) Protect(s, known.Clear && !Closed.Contains(Ending(s.File)));
                }
                // A file that is no longer where its project remembers it may only have been moved, so its name counts as well.
                var drives = new Dictionary<char, bool>();
                foreach (var u in _used) if (Media.Contains(Ending(u.Key)) && Stem(u.Key).Length > 2 && !_names.ContainsKey(NameOf(u.Key)) && !There(u.Key, drives)) _names[NameOf(u.Key)] = u.Value;
            }

            // Projects and libraries that apps keep in their own folders.
            static IEnumerable<Source> AppSources()
            {
                string local = Explorer.At.Local, roaming = Explorer.At.Roaming, drafts = local + @"\CapCut\User Data\Projects\com.lveditor.draft";
                foreach (var d in Disk.List(drafts) ?? new List<Entry>()) if (d.IsDir) foreach (var f in new[] { "draft_content.json", "draft_meta_info.json" }) yield return new Source { File = drafts + "\\" + d.Name + "\\" + f, Title = "CapCut Project " + d.Name };
                foreach (var x in new[]
                {
                    new[] { roaming + @"\obs-studio\basic\scenes", ".json", "OBS" }, new[] { roaming + @"\Wondershare\Wondershare Filmora\Backup", ".wfp", "A Filmora Project" },
                    new[] { roaming + @"\dslrBooth", ".db", "dslrBooth" }, new[] { local + @"\VirtualDJ", ".xml", "VirtualDJ" }, new[] { roaming, ".vmix", "The Last vMix Setup" }
                })
                    foreach (var f in Disk.List(x[0]) ?? new List<Entry>()) if (!f.IsDir && Same(Ending(f.Name), x[1])) yield return new Source { File = x[0] + "\\" + f.Name, Title = x[2] };
            }

            // Media usually lies beside or below its project, or in a folder next to it.
            void Protect(Source s, bool known)
            {
                var folder = Up(s.File); var root = RootOf(s.File); if (root == null) return;
                var why = "Same Folder As " + ("AEIOU".IndexOf(s.Kind[0]) >= 0 ? "An " : "A ") + s.Kind;
                if (Same(folder, root)) { _beside[root] = why; return; }
                var tree = Same(Up(folder), root) ? folder : Up(folder);
                while (!known && !Same(Up(tree), root)) tree = Up(tree); // nobody knows what it uses, so its whole folder tree stays
                if (!_trees.ContainsKey(tree)) _trees[tree] = why;
            }

            static bool There(string path, Dictionary<char, bool> drives)
            {
                char letter = char.ToUpperInvariant(path[0]); bool ready;
                if (!drives.TryGetValue(letter, out ready))
                {
                    try { var d = new DriveInfo(letter.ToString()); ready = d.DriveType != DriveType.Network && d.IsReady; } catch { ready = false; } // a network drive that is away would make us wait
                    drives[letter] = ready;
                }
                return ready && Disk.Exists(path);
            }

            string RootOf(string path) { return _roots.FirstOrDefault(r => Guard.Inside(path, r)); }
            public bool IsPersonal(string path) { return RootOf(path) != null; }
            public bool Uses(string path) { return _used.ContainsKey(path); }

            // Part of something bigger: never compared and never removed from here.
            public string PartOf(string path, uint attr)
            {
                var root = RootOf(path); if (root == null) return "Not In Your Personal Folders";
                if ((attr & (Native.Hidden | Native.SystemAttr)) != 0) return "Hidden Or System File";
                if (FileSafety.DatabasePart(path)) return "Database";
                string why; var ending = Ending(path); if (Editing.ContainsKey(ending)) return "Project File"; if (Stores.TryGetValue(ending, out why)) return why;
                if (_projects.Contains(root)) return "Inside A Project";
                for (var f = Up(path); f.Length > root.Length; f = Up(f))
                {
                    if (_projects.Contains(f)) return "Inside A Project"; if (_programs.Contains(f)) return "Part Of A Program"; if (_sessions.Contains(f)) return "Claude Or Codex Work Folder";
                }
                return null;
            }

            // Used by an editing or live-event project, or kept around one.
            public string TiedTo(string path)
            {
                string why; if (_used.TryGetValue(path, out why)) return "Used By " + why; if (_beside.TryGetValue(Up(path), out why)) return why;
                for (var f = Up(path); f.Length > 0; f = Up(f)) if (_trees.TryGetValue(f, out why)) return why;
                return null;
            }

            public string MayBeUsed(string path) { string title; return _names.TryGetValue(NameOf(path), out title) ? "May Be Used By " + title : null; }

            // copy: the file is one of several identical ones, so a project that lost sight of it can still find another.
            public string Why(string path, uint attr, bool copy) { return PartOf(path, attr) ?? TiedTo(path) ?? (copy ? null : MayBeUsed(path)); }
        }

        // ---- which files a project names ----------------------------------------------------------------------------

        // Clear: the file is plain text, so what it uses is known, even when that is nothing.
        sealed class Reading { public string Stamp; public bool Clear; public readonly HashSet<string> Uses = new HashSet<string>(StringComparer.OrdinalIgnoreCase); }
        static readonly ConcurrentDictionary<string, Reading> Remembered = new ConcurrentDictionary<string, Reading>(StringComparer.OrdinalIgnoreCase);

        internal static HashSet<string> UsesOf(string file) { return Read(file).Uses; }

        // Every full path written in a project file. It is read as plain bytes, so no app is needed: most of these files are
        // text, some of it packed (gzip or ZIP) or inside a database. Presentations list what they link to in .rels files.
        static Reading Read(string file)
        {
            var e = Disk.Find(file); if (e.Name == null || e.IsDir || e.IsCloud || e.Length == 0 || e.Length > LargestProject) return new Reading();
            var stamp = e.Length + "/" + e.Written; Reading r; if (Remembered.TryGetValue(file, out r) && r.Stamp == stamp) return r;
            r = new Reading { Stamp = stamp }; var found = r.Uses;
            try
            {
                byte[] data; using (var s = OpenShared(file)) { if (s == null) return r; data = ReadAll(s); }
                if (data.Length > 4 && data[0] == 0x1F && data[1] == 0x8B) using (var z = new GZipStream(new MemoryStream(data), CompressionMode.Decompress)) data = ReadAll(z);
                else if (data.Length > 4 && data[0] == 'P' && data[1] == 'K' && data[2] == 3)
                    using (var zip = new ZipArchive(new MemoryStream(data), ZipArchiveMode.Read))
                        foreach (var entry in zip.Entries.Where(x => x.Length > 0 && x.Length < LargestProject && (Linking.ContainsKey(Ending(file)) ? Same(Ending(x.FullName), ".rels") : !Media.Contains(Ending(x.FullName))))) using (var s = entry.Open()) FindPaths(ReadAll(s), found);
                FindPaths(data, found); r.Clear = data.Length > 0 && data.Take(1000).All(b => b >= 32 || b == 9 || b == 10 || b == 13);
            }
            catch (Exception x) when (x is IOException || x is InvalidDataException || x is UnauthorizedAccessException) { return new Reading(); } // not remembered: it may be readable next time
            Remembered[file] = r;
            return r;
        }

        static byte[] ReadAll(Stream s)
        {
            using (var m = new MemoryStream())
            {
                var b = new byte[1 << 16]; int n; while ((n = s.Read(b, 0, b.Length)) > 0 && m.Length < 2 * LargestProject) m.Write(b, 0, n);
                return m.ToArray();
            }
        }

        static bool IsLetter(int c) { return (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'); }
        static bool Stops(int c) { return c < 32 || c == '"' || c == '<' || c == '>' || c == '|' || c == '*' || c == '?' || c == ':'; }   // cannot be part of a Windows path

        // Looks for X:\ and X:/ in 8-bit and in 16-bit text.
        internal static void FindPaths(byte[] d, HashSet<string> into)
        {
            for (int i = 1; i + 1 < d.Length; i++)
            {
                if (d[i] != ':') continue;
                int end = i + 1;
                if (IsLetter(d[i - 1]) && (d[i + 1] == '\\' || (d[i + 1] == '/' && (i < 2 || !(IsLetter(d[i - 2]) || (d[i - 2] >= '0' && d[i - 2] <= '9')))))) // not the end of "http:/"
                {
                    while (end < d.Length && end - i < 2000 && !Stops(d[end])) end++;
                    Add(Encoding.UTF8.GetString(d, i - 1, end - i + 1), into); i = end - 1;
                }
                else if (i >= 2 && i + 3 < d.Length && d[i - 1] == 0 && d[i + 1] == 0 && IsLetter(d[i - 2]) && (d[i + 2] == '\\' || d[i + 2] == '/') && d[i + 3] == 0)
                {
                    end = i + 2; while (end + 1 < d.Length && end - i < 4000 && !Stops(d[end] | d[end + 1] << 8)) end += 2;
                    Add(Encoding.Unicode.GetString(d, i - 2, end - i + 2), into); i = end - 1;
                }
            }
        }

        static void Add(string raw, HashSet<string> into)
        {
            foreach (var text in Readings(raw))
            {
                var path = Regex.Replace(text.Replace('/', '\\'), @"\\{2,}", @"\").TrimEnd(' ', '.', '\\'); if (path.Length < 6 || path.Length > 1000) continue;
                into.Add(path);
                // In a database the next field follows without a gap, so the path may really end at any known file ending.
                foreach (Match m in MediaEnding.Matches(path)) { int end = m.Index + m.Length; if (end < path.Length && path.IndexOf('\\', end) < 0) into.Add(path.Substring(0, end)); }
            }
        }

        // XML, web addresses and JSON each write special letters in their own way.
        static IEnumerable<string> Readings(string raw)
        {
            yield return raw;
            if (raw.IndexOf('&') >= 0) yield return Regex.Replace(raw, "&(#x?[0-9a-fA-F]{1,6}|amp|apos|quot|lt|gt);", m => Letter(m.Groups[1].Value) ?? m.Value);
            if (raw.IndexOf('%') >= 0) yield return Uri.UnescapeDataString(raw);
            if (raw.IndexOf("\\u", StringComparison.Ordinal) >= 0) yield return Regex.Replace(raw, @"\\u([0-9a-fA-F]{4})", m => ((char)int.Parse(m.Groups[1].Value, NumberStyles.HexNumber)).ToString());
        }

        static string Letter(string name)
        {
            switch (name) { case "amp": return "&"; case "apos": return "'"; case "quot": return "\""; case "lt": return "<"; case "gt": return ">"; }
            bool hex = name[1] == 'x'; int code;
            return int.TryParse(name.Substring(hex ? 2 : 1), hex ? NumberStyles.HexNumber : NumberStyles.Integer, CultureInfo.InvariantCulture, out code) && code > 31 && code < 0xD800 ? ((char)code).ToString() : null;
        }

        // ---- reading files without getting in the way ---------------------------------------------------------------

        [StructLayout(LayoutKind.Sequential, Pack = 4)] struct HandleInfo { public uint Attr; public long Created, Accessed, Written; public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow; }
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetFileInformationByHandle(SafeFileHandle h, out HandleInfo info);

        // Others can still read, write, rename and delete the file while it is open here. Null when it cannot be opened.
        static FileStream OpenShared(string path)
        {
            var h = Native.CreateFileW(Native.Long(path), 0x80000000, 7, IntPtr.Zero, 3, 0x08000000, IntPtr.Zero); // read, from start to end
            if (h.IsInvalid) { h.Dispose(); return null; }
            return new FileStream(h, FileAccess.Read, 4096, false);
        }

        static int Fill(Stream s, byte[] buffer, int at, int count) { int got = 0, n; while (got < count && (n = s.Read(buffer, at + got, count - got)) > 0) got += n; return got; }

        static void ReadEdges(Candidate f, byte[] buffer)
        {
            try
            {
                using (var s = OpenShared(f.Path)) using (var sha = new SHA256Cng())
                {
                    HandleInfo i; if (s == null || s.Length != f.File.Length || !GetFileInformationByHandle(s.SafeFileHandle, out i)) return;
                    int n = Fill(s, buffer, 0, Edge); s.Position = Math.Max(0, s.Length - Edge); n += Fill(s, buffer, n, Edge);
                    f.Number = i.Volume + "-" + i.IndexHigh + "-" + i.IndexLow; f.Edges = Convert.ToBase64String(sha.ComputeHash(buffer, 0, n));
                }
            }
            catch (IOException) { } // went away or cannot be read: not compared
        }

        // Null when the file is gone, has another size now, or cannot be read.
        static byte[] HashOf(string path, long length, byte[] buffer, CancellationToken cancel, Action<int> read)
        {
            try
            {
                using (var s = OpenShared(path)) using (var sha = new SHA256Cng())
                {
                    if (s == null || s.Length != length) return null; int n;
                    while ((n = s.Read(buffer, 0, buffer.Length)) > 0) { cancel.ThrowIfCancellationRequested(); sha.TransformBlock(buffer, 0, n, null, 0); read(n); }
                    sha.TransformFinalBlock(buffer, 0, 0); return sha.Hash;
                }
            }
            catch (IOException) { return null; }
        }

        // ---- the search ---------------------------------------------------------------------------------------------

        sealed class Candidate { public FileRec File; public string Path, Edges, Number; public byte[] Hash; }
        sealed class Copy { public string Id, Path, Blocked; public long Bytes, Length, Written, Created; }
        sealed class Group { public string Id; public long Length; public byte[] Hash; public List<Copy> Copies; }   // the copy that stays comes first
        sealed class Result { public long At; public double Seconds; public int Compared; public List<Group> Groups; }

        static readonly object Gate = new object();
        static Result _last; static int _searching;
        internal static bool Searching { get { return Volatile.Read(ref _searching) != 0; } }

        static readonly Regex Unfinished = new Regex(@"\.(crdownload|part|partial|tmp|download|opdownload|!ut)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex CopyName = new Regex(@"(\(\d{1,3}\)|[ _-]copy([ _-]*\(?\d{1,3}\)?)?|^copy( \(\d+\))? of .+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex Counter = new Regex(@"^[ _\-()\d]+$", RegexOptions.Compiled);
        static readonly Regex ChatFolder = new Regex(@"^(viber ?downloads|telegram desktop|whatsapp.*|messenger.*)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        static object Search(RpcContext ctx)
        {
            if (Interlocked.CompareExchange(ref _searching, 1, 0) != 0) throw new UserError("A search for duplicates is already running.");
            try
            {
                var watch = Stopwatch.StartNew(); long read = 0; Action<int> count = n => Interlocked.Add(ref read, n);
                Action<string, long, long> report = (stage, done, total) => ctx.Emit("explorer.duplicatesProgress", new { stage, done, total, bytes = Interlocked.Read(ref read) });
                Action<string, List<Candidate>, Action<Candidate, byte[]>> each = (stage, list, work) =>
                {
                    long done = 0; report(stage, 0, list.Count);
                    var all = Task.Factory.StartNew(() => Parallel.ForEach(list, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ctx.Cancel }, () => new byte[Chunk],
                        (f, state, buffer) => { work(f, buffer); Interlocked.Increment(ref done); return buffer; }, buffer => { }), TaskCreationOptions.LongRunning);
                    while (Task.WaitAny(new Task[] { all }, 250) < 0) report(stage, Interlocked.Read(ref done), list.Count);
                    ctx.Cancel.ThrowIfCancellationRequested(); if (all.IsFaulted) throw new InvalidOperationException("The search stopped.", all.Exception.Flatten().InnerException);
                    report(stage, list.Count, list.Count);
                };

                report("Looking Through Your Folders", 0, 0); var look = Look.Now(Smallest, ctx.Cancel);
                var files = look.Files.Where(f => f.Length >= Smallest && !Unfinished.IsMatch(f.Name)).Select(f => new Candidate { File = f, Path = f.FullPath }).Where(f => look.PartOf(f.Path, f.File.Attr) == null).ToList();
                var same = files.GroupBy(f => f.File.Length).Where(g => g.Skip(1).Any()).SelectMany(g => g).ToList();
                each("Comparing Beginnings And Ends", same, ReadEdges);
                // One file with several names (hard links) takes its space once and is not a duplicate.
                same = same.Where(f => f.Edges != null).GroupBy(f => f.Number).Select(g => g.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).First()).GroupBy(f => f.File.Length + f.Edges).Where(g => g.Skip(1).Any()).SelectMany(g => g).ToList();
                each("Comparing Whole Files", same, (f, buffer) => f.Hash = HashOf(f.Path, f.File.Length, buffer, ctx.Cancel, count));

                var groups = same.Where(f => f.Hash != null).GroupBy(f => f.File.Length + Convert.ToBase64String(f.Hash)).Where(g => g.Skip(1).Any())
                    .Select(g => new Group { Length = g.First().File.Length, Hash = g.First().Hash, Copies = Ranked(g.ToList(), look) }).OrderByDescending(g => g.Copies.Skip(1).Sum(c => c.Bytes)).ToList();
                var id = Guid.NewGuid().ToString("N").Substring(0, 6); int number = 0;
                foreach (var g in groups) { g.Id = "g" + id + "-" + (++number); foreach (var c in g.Copies) c.Id = "d" + id + "-" + (++number); }
                var result = new Result { At = Time.NowMs, Seconds = watch.ElapsedMilliseconds / 1000.0, Compared = files.Count, Groups = groups };
                lock (Gate) _last = result;
                return Describe(result);
            }
            finally { Interlocked.Exchange(ref _searching, 0); }
        }

        // The copy that stays: one that a project uses or that has to stay anyway, then the best-placed one, then the oldest.
        static List<Copy> Ranked(List<Candidate> files, Look look)
        {
            var stems = files.Select(f => Stem(f.Path)).Distinct(StringComparer.OrdinalIgnoreCase).ToList(); var downloads = Explorer.At.Downloads.TrimEnd('\\');
            Func<string, bool> numbered = path =>
            {
                var stem = Stem(path); if (CopyName.IsMatch(stem) || Up(path).Split('\\').Any(p => CopyName.IsMatch(p))) return true;
                return stems.Any(o => o.Length < stem.Length && stem.StartsWith(o, StringComparison.OrdinalIgnoreCase) && Counter.IsMatch(stem.Substring(o.Length))); // "clip_1" beside "clip"
            };
            var list = files.Select(f => new Copy
            {
                Path = f.Path, Bytes = f.File.Alloc, Length = f.File.Length, Written = f.File.Written, Created = f.File.Created,
                Blocked = Explorer.WhyBlocked(f.Path, new Entry { Name = f.File.Name, Attr = f.File.Attr, Alloc = f.File.Alloc, Length = f.File.Length, Created = f.File.Created, Written = f.File.Written }, look, true)
            })
            .OrderBy(c => look.Uses(c.Path) ? 0 : c.Blocked != null ? 1 : look.MayBeUsed(c.Path) != null ? 2 : 3).ThenBy(c => numbered(c.Path)).ThenBy(c => Same(Up(c.Path), downloads) || ChatFolder.IsMatch(NameOf(Up(c.Path))))
            .ThenBy(c => c.Written).ThenBy(c => c.Created).ThenBy(c => c.Path.Length).ThenBy(c => c.Path, StringComparer.OrdinalIgnoreCase).ToList();
            if (list[0].Blocked == null) list[0].Blocked = look.MayBeUsed(list[0].Path);
            return list;
        }

        static bool Untouched(Copy c) { var e = Disk.Find(c.Path); return e.Name != null && e.Length == c.Length && e.Written == c.Written; }

        // Files that went away or changed since the search are left out, and a file with no other copy left is no longer a duplicate.
        static object Describe(Result r)
        {
            var groups = r.Groups.Select(g => new { Group = g, Copies = g.Copies.Where(Untouched).ToList() }).Where(x => x.Copies.Count > 1).Select(x => new
            {
                id = x.Group.Id, name = NameOf(x.Copies[0].Path), type = Explorer.TypeTitles[Explorer.TypeOf(NameOf(x.Copies[0].Path), x.Group.Length)], bytesEach = x.Group.Length, count = x.Copies.Count,
                wastedBytes = x.Copies.Skip(1).Sum(c => c.Bytes), removableBytes = x.Copies.Skip(1).Where(c => c.Blocked == null).Sum(c => c.Bytes),
                files = x.Copies.Select((c, i) => new { id = c.Id, path = c.Path, folder = Up(c.Path), modifiedAt = Time.FromFileTime(c.Written), keep = i == 0, blocked = c.Blocked }).ToList()
            }).ToList();
            return new { scannedAt = r.At, seconds = r.Seconds, filesCompared = r.Compared, wastedBytes = groups.Sum(g => g.wastedBytes), removableBytes = groups.Sum(g => g.removableBytes), groups };
        }

        internal static object Brief() { Result r; lock (Gate) r = _last; return r == null ? null : new { scannedAt = r.At, groups = r.Groups.Count, wastedBytes = r.Groups.SelectMany(g => g.Copies.Skip(1)).Sum(c => c.Bytes) }; }

        // ---- before copies go ---------------------------------------------------------------------------------------

        internal static List<Explorer.Pick> Picks(List<string> ids)
        {
            Result r; lock (Gate) r = _last; if (r == null) return new List<Explorer.Pick>();
            var copies = r.Groups.SelectMany(g => g.Copies).ToDictionary(c => c.Id);
            return ids.Where(copies.ContainsKey).Select(id => copies[id]).Select(c => new Explorer.Pick { Id = c.Id, Path = c.Path, Bytes = c.Bytes, Length = c.Length, Written = c.Written }).ToList();
        }

        // A copy that was not ticked must really be there with the very same content, and each copy that goes must still be that copy.
        internal static void CheckCopies(List<Explorer.Pick> picks, Look look, RpcContext ctx)
        {
            Result r; lock (Gate) r = _last; var going = picks.ToDictionary(p => p.Id); var buffer = new byte[Chunk]; int done = 0;
            foreach (var g in r.Groups.Where(g => g.Copies.Any(c => going.ContainsKey(c.Id))))
            {
                var staying = g.Copies.Where(c => !going.ContainsKey(c.Id)).ToList(); var seen = new Dictionary<string, bool>();
                Func<Copy, bool> intact = c =>
                {
                    bool ok; if (seen.TryGetValue(c.Id, out ok)) return ok;
                    var e = Disk.Find(c.Path); byte[] hash = e.Name == null || e.IsDir || e.IsLink || e.IsCloud ? null : HashOf(c.Path, g.Length, buffer, ctx.Cancel, n => { });
                    return seen[c.Id] = hash != null && hash.SequenceEqual(g.Hash);
                };
                bool one = staying.Any(intact);
                foreach (var c in g.Copies.Where(c => going.ContainsKey(c.Id)))
                {
                    ctx.Emit("explorer.recycleProgress", new { stage = "Checking Copies", done = done++, total = picks.Count, name = NameOf(c.Path) }); var maybe = look.MayBeUsed(c.Path);
                    going[c.Id].Refused = staying.Count == 0 ? "One Copy Must Stay" : !one ? "The Other Copy Is Gone Or Changed"
                        : maybe != null && !staying.Any(s => Same(NameOf(s.Path), NameOf(c.Path)) && intact(s)) ? maybe // the project looks for this name
                        : intact(c) ? null : "Changed Since The Search";
                }
            }
        }

        public static void Register()
        {
            // cached: the last result without searching again, or null.
            Rpc.On("explorer.duplicates", (a, c) => { if (!a.Bool("cached")) return Search(c); Result r; lock (Gate) r = _last; return r == null ? null : Describe(r); });
        }
    }
}
