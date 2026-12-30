// Storage explorer: one scan of the whole drive, kept in memory as a compact tree, and the answers the page needs from it.
// Everything here only reads, except explorer.recycle: it sends personal files the owner ticked to the Recycle Bin, with Undo.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace LaptopCare
{
    public static class Explorer
    {
        public const long OneByOne = 1 << 20;   // files from 1 MB are kept one by one; smaller ones are added up per folder and type

        // Places, settable so tests can run on a made-up drive.
        public sealed class Places
        {
            public string Root = Known.SystemDrive, Home = Known.Home, Local = Known.Local, Roaming = Known.Roaming, ProgramData = Known.ProgramData, ProgramFiles = Known.ProgramFiles,
                          ProgramFilesX86 = Known.ProgramFilesX86, Windows = Known.Windows, Temp = Known.Temp, Downloads = Known.Downloads, Documents = Known.Documents;
            public string[] Personal = Known.Personal;
            public Func<IEnumerable<string>> StoreFolders = () => Apps.StoreFolders();   // Store apps can be read one by one, although their parent folder cannot be listed
        }
        public static Places At = new Places();
        internal static Func<string, long, string> Send = RecycleBin.Send;
        internal static Func<IEnumerable<string>, long, long, string, string> Restore = RecycleBin.Restore;
        internal static Action<string, string> Open = (exe, arguments) => { using (Process.Start(new ProcessStartInfo(exe, arguments) { UseShellExecute = false })) { } };

        // ---- areas and types ----------------------------------------------------------------------------------------

        const byte Windows = 0, Programs = 1, Personal = 2, AppData = 3, Temporary = 4, Ai = 5, Hibernation = 6, Elsewhere = 7;
        static readonly string[] AreaIds = { "windows", "programs", "personal", "appdata", "temp", "ai", "hibernation", "other" };
        static readonly string[] AreaTitles = { "Windows", "Programs", "Your Files", "App Data", "Temporary Files", "AI Tools", "Hibernation And Page File", "Other" };

        internal const byte Videos = 0, Pictures = 1, Music = 2, Documents = 3, Archives = 4, Installers = 5, Code = 6, Parts = 7, Others = 8, Cloud = 9;
        static readonly string[] TypeIds = { "videos", "pictures", "music", "documents", "archives", "installers", "code", "apps", "other" };
        internal static readonly string[] TypeTitles = { "Videos", "Pictures", "Music", "Documents", "Archives", "Installers", "Code And Projects", "Apps And Libraries", "Other" };

        static readonly Dictionary<string, byte> Extensions = ReadExtensions(
            "mp4 mov mkv avi wmv m4v webm m2ts mpg mpeg 3gp flv vob mxf insv braw r3d ogv",
            "jpg jpeg jfif png gif bmp webp heic heif tif tiff raw cr2 cr3 nef arw dng orf rw2 raf psd psb ai eps svg ico avif xcf",
            "mp3 wav m4a aac flac ogg opus wma aif aiff mid midi amr",
            "pdf doc docx docm xls xlsx xlsm xlsb ppt pptx pptm pps ppsx potx odt ods odp rtf txt csv epub mobi pub vsdx one msg eml pages numbers ics srt vtt lrc",
            "zip rar 7z tar gz tgz bz2 xz zst iso cab lz4",
            "msi msp msu msix msixbundle appx appxbundle apk xapk aab dmg pkg deb rpm",
            "js mjs cjs ts mts cts tsx jsx py pyc pyi ipynb cs java kt c h cc cpp hpp rs go rb php html htm css scss less json jsonl xml xaml yml yaml toml map vue svelte sh bat cmd ps1 psm1 sql wasm lock cfg ini sln csproj prproj aep veg drp vmix sesx wfp kdenlive als flp",
            "exe dll sys drv ocx so dylib lib pdb pak asar node jar pyd cat mui mun ttf otf ttc woff woff2 onnx gguf safetensors pt pth ckpt tflite nupkg vsix");

        static Dictionary<string, byte> ReadExtensions(params string[] lists)
        {
            var map = new Dictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
            for (byte type = 0; type < lists.Length; type++) foreach (var e in lists[type].Split(' ')) map.Add(e, type);
            return map;
        }

        internal static byte TypeOf(string name, long bytes)
        {
            int dot = name.LastIndexOf('.'); if (dot < 0 || name.Length - dot > 16) return Others;
            var ending = name.Substring(dot + 1); byte type;
            if (!Extensions.TryGetValue(ending, out type)) return Others;
            if (type == Code && bytes >= OneByOne && (ending.Equals("ts", StringComparison.OrdinalIgnoreCase) || ending.Equals("mts", StringComparison.OrdinalIgnoreCase))) return Videos; // recordings share these endings with code
            if (type == Parts && ending.Equals("exe", StringComparison.OrdinalIgnoreCase) && (Has(name, "setup") || (Has(name, "install") && !Has(name, "uninst")))) return Installers;
            return type;
        }

        static bool Has(string text, string part) { return text.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0; }

        // Folders full of code packages: whatever lies in them is part of a project, not a picture or document of the owner.
        static readonly HashSet<string> CodeFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "node_modules", ".git", "site-packages", "venv", ".venv", "__pycache__" };

        // Which area each place belongs to. Everything below takes over the area of its parent, until another place in this list begins.
        static Dictionary<DirNode, byte> AreaRules(DirNode root)
        {
            var map = new Dictionary<DirNode, byte>(); map[root] = Elsewhere;
            Func<string, DirNode> node = path => { var rest = Below(path, At.Root); return rest == null ? null : root.Find(rest); };
            Action<string, byte> put = (path, area) => { var n = node(path); if (n != null) map[n] = area; };
            Action<string, string, byte> like = (parent, pattern, area) => { var p = node(parent); if (p != null && p.Dirs != null) foreach (var d in p.Dirs) if (Regex.IsMatch(d.Name, "^(" + pattern + ")$", RegexOptions.IgnoreCase)) map[d] = area; };
            var local = At.Local + "\\"; var home = At.Home + "\\"; const string assistants = "claude.*|codex.*|openai.*|chatgpt.*|antigravity.*|gemini.*|copilot|cursor.*|windsurf.*|ollama.*|lm-?studio|huggingface|hyperframes";
            put(At.Windows, Windows); like(At.Root, @"\$WinREAgent|\$Windows\..*|Windows\.old|\$SysReset|Recovery|PerfLogs|System Volume Information", Windows);
            put(At.ProgramFiles, Programs); put(At.ProgramFilesX86, Programs); like(At.Root, "Riot Games|XboxGames|Epic Games|SteamLibrary|Games", Programs);
            put(At.ProgramData, AppData);
            put(At.Home, Personal); like(At.Home, @"\..*", AppData); put(home + "AppData", AppData); put(local + "Programs", Programs);
            like(At.Home, @"\.(" + assistants + ")", Ai); like(home + ".cache", assistants, Ai);
            foreach (var x in new[] { @".local\share", @".local\state" }) like(home + x, assistants, Ai);
            if (node(home + @".local\share\claude") != null) put(home + @".local\bin", Ai); // where Claude Code puts its program
            like(At.Local, assistants, Ai); like(At.Roaming, assistants, Ai); like(At.ProgramData, assistants, Ai); like(local + "Programs", assistants, Ai);
            like(local + "Packages", assistants, Ai); like(At.ProgramFiles + @"\WindowsApps", assistants, Ai);
            put(At.Temp, Temporary); put(At.Windows + @"\Temp", Temporary);
            return map;
        }

        // Folders that only hold other places. The biggest places of an area are looked for right below them.
        static HashSet<DirNode> Shelves(DirNode root)
        {
            var set = new HashSet<DirNode> { root };
            foreach (var p in new[] { Path.GetDirectoryName(At.Home), At.Home, Path.GetDirectoryName(At.Local), At.Local, At.Roaming, Path.GetDirectoryName(At.Local) + @"\LocalLow", At.Local + @"\Programs", At.Local + @"\Packages", At.ProgramData, At.ProgramFiles, At.ProgramFiles + @"\WindowsApps", At.ProgramFilesX86, At.Windows })
            {
                var rest = Below(p, At.Root); var n = rest == null ? null : root.Find(rest); if (n != null) set.Add(n);
            }
            return set;
        }

        // The part of a path below a root ("" for the root itself), or null when it is somewhere else.
        internal static string Below(string path, string root)
        {
            root = root.TrimEnd('\\'); path = path.TrimEnd('\\');
            if (path.Equals(root, StringComparison.OrdinalIgnoreCase)) return "";
            return Guard.Inside(path, root) ? path.Substring(root.Length + 1) : null;
        }

        // ---- what the scanner does not tell -------------------------------------------------------------------------

        // Sees every file while the scanner reads: adds small ones up per folder and type, and notes the file numbers in
        // folders where Windows gives one file several names (hard links), because such a file takes its space only once.
        internal sealed class Collector
        {
            public struct Group { public DirNode Dir; public byte Type; public int Files; public long Bytes; }
            struct Alias { public DirNode Dir; public byte Type; public long Bytes; public string Name; }   // one name of a file; Name only for files kept one by one

            sealed class Lane   // one per scanner thread, so nothing needs a lock; a folder is always read by one thread
            {
                public DirNode Dir, Top; public bool Shared;
                public readonly int[] Files = new int[Cloud + 1]; public readonly long[] Bytes = new long[Cloud + 1];
                public readonly List<Group> Groups = new List<Group>(); public readonly List<long> Numbers = new List<long>(); public readonly List<Alias> Aliases = new List<Alias>();
                public void Flush()
                {
                    for (byte t = 0; t <= Cloud; t++) if (Files[t] > 0) { Groups.Add(new Group { Dir = Dir, Type = t, Files = Files[t], Bytes = Bytes[t] }); Files[t] = 0; Bytes[t] = 0; }
                }
            }

            readonly ThreadLocal<Lane> _lanes = new ThreadLocal<Lane>(() => new Lane(), true);
            readonly HashSet<string> _shared = new HashSet<string>(new[] { At.Windows, At.ProgramFiles, At.ProgramFilesX86 }, StringComparer.OrdinalIgnoreCase);
            public bool StoreApps;   // now reading single app folders instead of the drive
            public long Saved;       // what files with several names would have counted too much

            public bool See(DirNode dir, string name, long alloc, uint attr)
            {
                var lane = _lanes.Value;
                if (lane.Dir != dir) { lane.Flush(); lane.Dir = dir; if (MayShare(lane, dir)) ReadNumbers(dir, lane); }
                bool cloud = (attr & Native.CloudMask) != 0;
                if (!cloud && (alloc >= OneByOne || (dir.Parent == null && !StoreApps))) return true;
                byte type = cloud ? Cloud : TypeOf(name, alloc); lane.Files[type]++; lane.Bytes[type] += alloc;
                return false;
            }

            bool MayShare(Lane lane, DirNode dir)
            {
                if (StoreApps) return true;
                var top = dir; while (top.Parent != null && top.Parent.Parent != null) top = top.Parent;
                if (top != lane.Top) { lane.Top = top; lane.Shared = top.Parent != null && _shared.Contains(top.FullPath); }
                return lane.Shared;
            }

            static void ReadNumbers(DirNode dir, Lane lane)
            {
                const int size = 64 * 1024;
                using (var h = Native.CreateFileW(Native.Long(dir.FullPath), 1, 7, IntPtr.Zero, 3, 0x02000000 | 0x00200000, IntPtr.Zero))
                {
                    if (h.IsInvalid) return;
                    var buffer = Marshal.AllocHGlobal(size);
                    try
                    {
                        for (bool first = true; Native.GetFileInformationByHandleEx(h, first ? 11 : 10, buffer, size); first = false) // FileIdBothDirectoryInfo
                            for (long p = buffer.ToInt64(); ;)
                            {
                                var e = new IntPtr(p); int next = Marshal.ReadInt32(e, 0); uint attr = (uint)Marshal.ReadInt32(e, 56);
                                if ((attr & (Native.Directory | Native.CloudMask)) == 0)
                                {
                                    long alloc = Marshal.ReadInt64(e, 48); var name = Marshal.PtrToStringUni(new IntPtr(p + 104), Marshal.ReadInt32(e, 60) / 2);
                                    lane.Numbers.Add(Marshal.ReadInt64(e, 96)); lane.Aliases.Add(new Alias { Dir = dir, Bytes = alloc, Type = TypeOf(name, alloc), Name = alloc >= OneByOne ? name : null });
                                }
                                if (next == 0) break; p += next;
                            }
                    }
                    finally { Marshal.FreeHGlobal(buffer); }
                }
            }

            // Counts files with several names once, and returns the groups of small files. The space stays with the name that says
            // most: not the one in Windows' component store, then the one closest to the drive root.
            public List<List<Group>> Settle()
            {
                foreach (var l in _lanes.Values) l.Flush();
                var numbers = _lanes.Values.SelectMany(l => l.Numbers).ToArray(); var aliases = _lanes.Values.SelectMany(l => l.Aliases).ToArray();
                Array.Sort(numbers, aliases); var again = new List<Group>();
                for (int i = 0, j; i < numbers.Length; i = j)
                {
                    for (j = i + 1; j < numbers.Length && numbers[j] == numbers[i]; j++) { }
                    if (j - i < 2) continue;
                    foreach (var a in Enumerable.Range(i, j - i).Select(k => new { Alias = aliases[k], Path = aliases[k].Dir.FullPath }).OrderBy(x => Has(x.Path, @"\WinSxS\")).ThenBy(x => x.Path.Count(c => c == '\\')).ThenBy(x => x.Path, StringComparer.OrdinalIgnoreCase).Skip(1).Select(x => x.Alias))
                    {
                        if (a.Name != null)
                        {
                            if (a.Dir.Files == null || a.Dir.Files.RemoveAll(f => f.Name == a.Name) == 0) continue; // came or went between the two looks
                            again.Add(new Group { Dir = a.Dir, Type = a.Type, Files = 1 });
                        }
                        else again.Add(new Group { Dir = a.Dir, Type = a.Type, Bytes = -a.Bytes });
                        a.Dir.OwnAlloc -= a.Bytes; Saved += a.Bytes;
                    }
                }
                return _lanes.Values.Select(l => l.Groups).Concat(new[] { again }).ToList();
            }
        }

        // ---- the tree -----------------------------------------------------------------------------------------------

        // The whole drive in a few plain arrays: about 40 bytes for each folder instead of the 250 the scanner needs.
        internal sealed class Tree
        {
            public struct File { public string Name; public int Dir; public byte Type; public bool Gone; public uint Attr; public long Bytes, Length, Written; }

            public int Count; public int[] Parent, First, Kids, Files; public long[] Bytes; public uint[] Newest; public byte[] Flags, Area;
            int[] _nameAt, _groupAt, _fileAt; char[] _names; byte[] _groupType; int[] _groupFiles; long[] _groupBytes;
            public File[] Big; public int Denied;
            public readonly long[] AreaBytes = new long[8], TypeBytes = new long[10]; public readonly long[] TypeFiles = new long[10];
            public List<KeyValuePair<int, long>>[] Places;   // for each area its biggest places

            public Tree(DirNode root, List<List<Collector.Group>> groups)
            {
                var rules = AreaRules(root); var shelves = Shelves(root);
                var order = new List<DirNode>(1 << 16) { root };
                for (int i = 0; i < order.Count; i++) if (order[i].Dirs != null) order.AddRange(order[i].Dirs);
                Count = order.Count; for (int i = 0; i < Count; i++) order[i].DirCount = i; // the scanner is done with this field; now it is the folder's number
                Parent = new int[Count]; First = new int[Count]; Kids = new int[Count]; Files = new int[Count]; Bytes = new long[Count]; Newest = new uint[Count]; Flags = new byte[Count]; Area = new byte[Count];
                _nameAt = new int[Count + 1]; _groupAt = new int[Count + 1]; _fileAt = new int[Count + 1];

                // Names, areas, and whether a folder is part of a program or of a code project.
                var owner = new byte[Count]; int next = 1, letters = 0, files = 0; // owner: 0 nobody, 1 code project, 2 program
                for (int i = 0; i < Count; i++)
                {
                    var n = order[i]; int up = n.Parent == null ? -1 : n.Parent.DirCount; byte area; bool begins = rules.TryGetValue(n, out area);
                    Parent[i] = up; First[i] = next; Kids[i] = n.Dirs == null ? 0 : n.Dirs.Count; next += Kids[i];
                    Files[i] = n.OwnFiles; Bytes[i] = n.OwnAlloc; Newest[i] = Seconds(n.NewestWrite); Flags[i] = (byte)n.Flags; if ((n.Flags & NodeFlags.Denied) != 0) Denied++;
                    Area[i] = begins ? area : Area[up];
                    owner[i] = CodeFolders.Contains(n.Name) ? (byte)1 : begins ? (byte)(area == Windows || area == Programs ? 2 : up >= 0 && owner[up] == 2 && area == Ai ? 2 : 0) : owner[up];
                    _nameAt[i] = letters; letters += n.Name.Length; _fileAt[i] = files; files += n.Files == null ? 0 : n.Files.Count;
                }
                _nameAt[Count] = letters; _fileAt[Count] = files;
                _names = new char[letters]; for (int i = 0; i < Count; i++) order[i].Name.CopyTo(0, _names, _nameAt[i], order[i].Name.Length);

                // Small files.
                foreach (var list in groups) foreach (var g in list) _groupAt[g.Dir.DirCount + 1]++;
                for (int i = 0; i < Count; i++) _groupAt[i + 1] += _groupAt[i];
                _groupType = new byte[_groupAt[Count]]; _groupFiles = new int[_groupType.Length]; _groupBytes = new long[_groupType.Length]; var used = new int[Count];
                foreach (var list in groups) foreach (var g in list)
                {
                    int i = g.Dir.DirCount, from = _groupAt[i], at = from; byte type = Owned(g.Type, owner[i]);
                    while (at < from + used[i] && _groupType[at] != type) at++;
                    if (at == from + used[i]) { used[i]++; _groupType[at] = type; }
                    _groupFiles[at] += g.Files; _groupBytes[at] += g.Bytes; TypeFiles[type] += g.Files; TypeBytes[type] += g.Bytes;
                }

                // Big files.
                Big = new File[files]; int b = 0;
                for (int i = 0; i < Count; i++) if (order[i].Files != null) foreach (var f in order[i].Files)
                {
                    byte type = i == 0 && Reserved(f.Name) ? Others : Owned(TypeOf(f.Name, f.Alloc), owner[i]); TypeFiles[type]++; TypeBytes[type] += f.Alloc;
                    Big[b++] = new File { Name = f.Name, Dir = i, Type = type, Attr = f.Attr, Bytes = f.Alloc, Length = f.Length, Written = f.Written };
                }

                // Areas. The files Windows keeps for hibernation and memory lie loose at the drive root.
                var places = new Dictionary<long, long>(); var place = new int[Count];
                for (int i = 0; i < Count; i++)
                {
                    int up = Parent[i]; place[i] = up < 0 || shelves.Contains(order[i]) || shelves.Contains(order[up]) ? i : place[up];
                    AreaBytes[Area[i]] += Bytes[i]; long key = (long)Area[i] << 32 | (uint)place[i], sum; places.TryGetValue(key, out sum); places[key] = sum + Bytes[i];
                }
                for (int k = _fileAt[0]; k < _fileAt[1]; k++) if (Reserved(Big[k].Name)) { AreaBytes[Elsewhere] -= Big[k].Bytes; AreaBytes[Hibernation] += Big[k].Bytes; places[(long)Elsewhere << 32] -= Big[k].Bytes; }
                Places = Enumerable.Range(0, 8).Select(a => places.Where(x => x.Key >> 32 == a && x.Value > 0 && !shelves.Contains(order[(int)(uint)x.Key])).OrderByDescending(x => x.Value).Take(6).Select(x => new KeyValuePair<int, long>((int)(uint)x.Key, x.Value)).ToList()).ToArray();

                for (int i = Count - 1; i > 0; i--) { int up = Parent[i]; Bytes[up] += Bytes[i]; Files[up] += Files[i]; if (Newest[i] > Newest[up]) Newest[up] = Newest[i]; }
            }

            static byte Owned(byte type, byte owner) { return type == Cloud || owner == 0 ? type : owner == 1 ? Code : Parts; }
            static uint Seconds(long filetime) { var s = (filetime - 116444736000000000) / 10000000; return s <= 0 ? 0 : s >= uint.MaxValue ? uint.MaxValue : (uint)s; }
            public static bool Reserved(string name) { return name.Equals("hiberfil.sys", StringComparison.OrdinalIgnoreCase) || name.Equals("pagefile.sys", StringComparison.OrdinalIgnoreCase) || name.Equals("swapfile.sys", StringComparison.OrdinalIgnoreCase); }

            public string Name(int i) { return new string(_names, _nameAt[i], _nameAt[i + 1] - _nameAt[i]); }

            public string Path(int i)
            {
                var parts = new Stack<string>(); for (; Parent[i] >= 0; i = Parent[i]) parts.Push(Name(i));
                var root = Name(0); return parts.Count == 0 ? root : root.TrimEnd('\\') + "\\" + string.Join("\\", parts);
            }

            public string Path(File f) { return Path(f.Dir).TrimEnd('\\') + "\\" + f.Name; }

            // The number of a folder, or -1.
            public int Find(string path)
            {
                var rest = Below(path, Name(0)); if (rest == null) return -1; int at = 0;
                foreach (var part in rest.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    int kid = First[at], end = kid + Kids[at];
                    while (kid < end && !(_nameAt[kid + 1] - _nameAt[kid] == part.Length && Name(kid).Equals(part, StringComparison.OrdinalIgnoreCase))) kid++;
                    if (kid == end) return -1; at = kid;
                }
                return at;
            }

            public int FindFile(string path)
            {
                int cut = path.LastIndexOf('\\'), dir = cut < 0 ? -1 : Find(path.Substring(0, cut)); if (dir < 0) return -1; var name = path.Substring(cut + 1);
                for (int k = _fileAt[dir]; k < _fileAt[dir + 1]; k++) if (Big[k].Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return k;
                return -1;
            }

            public IEnumerable<int> FilesOf(int dir) { for (int k = _fileAt[dir]; k < _fileAt[dir + 1]; k++) if (!Big[k].Gone) yield return k; }
            public IEnumerable<Collector.Group> GroupsOf(int dir) { for (int g = _groupAt[dir]; g < _groupAt[dir + 1]; g++) if (_groupFiles[g] > 0) yield return new Collector.Group { Type = _groupType[g], Files = _groupFiles[g], Bytes = Math.Max(0, _groupBytes[g]) }; }

            // A file went to the Recycle Bin (or came back). The drive as a whole stays as full as it was.
            public void Move(int file, bool toBin)
            {
                if (Big[file].Gone == toBin) return;
                var f = Big[file]; Big[file].Gone = toBin; int bin = Find(Name(0).TrimEnd('\\') + "\\$Recycle.Bin"); if (bin < 0) bin = 0;
                Shift(f.Dir, toBin ? -f.Bytes : f.Bytes, toBin ? -1 : 1); Shift(bin, toBin ? f.Bytes : -f.Bytes, toBin ? 1 : -1);
            }

            void Shift(int dir, long bytes, int files, bool reserved = false) { AreaBytes[reserved ? Hibernation : Area[dir]] += bytes; for (int i = dir; i >= 0; i = Parent[i]) { Bytes[i] += bytes; Files[i] += files; } }

            // The file is no longer on the drive at all.
            public void Forget(int file) { if (Big[file].Gone) return; Big[file].Gone = true; Change(file, -Big[file].Bytes, -1); }

            // The file changed since the scan. The list shows it as it is now, so that is what counts from here on.
            public void Refresh(int file, Entry now)
            {
                if (Big[file].Gone) return; long more = now.Alloc - Big[file].Bytes;
                Big[file].Bytes = now.Alloc; Big[file].Length = now.Length; Big[file].Written = now.Written; Big[file].Attr = now.Attr; if (more != 0) Change(file, more, 0);
            }

            void Change(int file, long bytes, int files) { var f = Big[file]; Shift(f.Dir, bytes, files, f.Dir == 0 && Reserved(f.Name)); TypeBytes[f.Type] += bytes; TypeFiles[f.Type] += files; }

            public long Memory { get { return (long)Count * (4 * 4 + 8 + 4 + 2) + (Count + 1L) * 12 + _names.Length * 2L + _groupType.Length * 13L + Big.Length * 56L + Big.Sum(f => 26L + f.Name.Length * 2); } }
        }

        // ---- the scan -----------------------------------------------------------------------------------------------

        sealed class Scan { public string Id = Guid.NewGuid().ToString("N").Substring(0, 6); public long At, Total, Used, Free, Seconds; public Tree Tree; }

        static readonly object Gate = new object();
        static Scan _scan; static int _scanning, _recycling; static object _progress;

        static object RunScan(RpcContext ctx)
        {
            if (Interlocked.CompareExchange(ref _scanning, 1, 0) != 0) throw new UserError("A scan is already running.");
            try
            {
                var watch = Stopwatch.StartNew(); long used = Disk.TotalBytes(At.Root) - Disk.FreeBytes(At.Root);
                var seen = new Collector(); var scanner = new FastScan { Cancel = ctx.Cancel, KeepFile = seen.See }; DirNode root = null;
                var work = Task.Factory.StartNew(() => root = scanner.Run(At.Root), TaskCreationOptions.LongRunning);
                Action report = () =>
                {
                    var p = new { files = scanner.FilesSeen, bytes = Math.Min(used, scanner.BytesSeen), folders = scanner.DirsSeen, usedBytes = used };
                    lock (Gate) _progress = p; ctx.Emit("explorer.progress", p);
                };
                while (Task.WaitAny(new Task[] { work }, 250) < 0) report();
                if (work.IsFaulted) { if (ctx.Cancel.IsCancellationRequested) throw new OperationCanceledException(); throw new InvalidOperationException("The scan stopped.", work.Exception.InnerException); }
                report(); AddStoreApps(root, seen, ctx.Cancel); ctx.Cancel.ThrowIfCancellationRequested();

                var s = new Scan { At = Time.NowMs, Tree = new Tree(root, seen.Settle()) };
                s.Total = Disk.TotalBytes(At.Root); s.Free = Disk.FreeBytes(At.Root); s.Used = s.Total - s.Free; s.Seconds = watch.ElapsedMilliseconds / 1000;
                lock (Gate) { _scan = s; _look = null; }
                work = null; root = null; seen = null; scanner = null;
                return Describe(s);
            }
            finally
            {
                lock (Gate) _progress = null; Interlocked.Exchange(ref _scanning, 0);
                // Hand the scanner's own memory back to Windows now, not at some later moment.
                Task.Factory.StartNew(() => { GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce; GC.Collect(2, GCCollectionMode.Forced, true, true); });
            }
        }

        // Windows does not let anybody list the WindowsApps folder, but the folder of each Store app can be read when its name is known.
        static void AddStoreApps(DirNode root, Collector seen, CancellationToken cancel)
        {
            var path = At.ProgramFiles + @"\WindowsApps"; var rest = Below(path, At.Root); var shelf = rest == null ? null : root.Find(rest);
            if (shelf == null || (shelf.Flags & NodeFlags.Denied) == 0) return;
            seen.StoreApps = true; shelf.Dirs = new List<DirNode>(); IEnumerable<string> folders;
            try { folders = At.StoreFolders().Where(f => Guard.Inside(f, path)).Distinct(StringComparer.OrdinalIgnoreCase).ToList(); } catch (Exception e) { Log.Error("explorer store apps", e); return; }
            foreach (var folder in folders)
            {
                if (!Disk.Exists(folder)) continue;
                var n = new FastScan { Cancel = cancel, Threads = 4, KeepFile = seen.See }.Run(folder);
                n.Name = Path.GetFileName(folder); n.Parent = shelf; shelf.Dirs.Add(n);
            }
        }

        static Scan Current() { lock (Gate) { if (_scan == null) throw new UserError("Scan the drive first."); return _scan; } }

        static object Describe(Scan s)
        {
            lock (Gate)
            {
                var t = s.Tree; int bin = t.Find(At.Root.TrimEnd('\\') + "\\$Recycle.Bin"); long binBytes = bin < 0 ? 0 : t.Bytes[bin];
                var details = new[]
                {
                    "Windows itself, with its updates and recovery files.",
                    "Installed programs and Store apps.",
                    "Desktop, Documents, Downloads, Pictures, Videos, Music and your other folders.",
                    "Settings, caches and data that apps keep for you.",
                    "Files that apps and Windows made for a moment. The Cleaner shows what can go.",
                    "Claude, Codex and other AI tools, with their models and sessions. Their working files in the Temp folder count as Temporary Files.",
                    "Windows keeps this space for hibernation, Fast Startup and extra memory, and looks after it itself.",
                    binBytes > 0 ? "The Recycle Bin (" + Text.Size(binBytes) + "), folders of the PC maker and everything else." : "Folders of the PC maker and everything else."
                };
                var paths = new[] { At.Windows, At.ProgramFiles, At.Home, Path.GetDirectoryName(At.Local), At.Temp, null, null, null };
                return new
                {
                    scannedAt = s.At, totalBytes = s.Total, usedBytes = s.Used, freeBytes = s.Free, scannedBytes = t.Bytes[0], unreadableFolders = t.Denied,
                    unseenBytes = Math.Max(0, s.Used - t.Bytes[0]), files = t.Files[0], folders = t.Count - 1, recycleBinBytes = binBytes, seconds = s.Seconds, memoryBytes = t.Memory,
                    areas = Enumerable.Range(0, 8).Select(a => new
                    {
                        id = AreaIds[a], title = AreaTitles[a], bytes = t.AreaBytes[a], path = paths[a], detail = details[a],
                        places = t.Places[a].Select(p => new { name = t.Name(p.Key), path = t.Path(p.Key), bytes = p.Value }).ToList()
                    }).ToList(),
                    types = Enumerable.Range(0, 9).Select(k => new { id = TypeIds[k], title = TypeTitles[k], bytes = t.TypeBytes[k], files = t.TypeFiles[k] + (k == Others ? t.TypeFiles[Cloud] : 0) }).ToList() // files that are only in the cloud take no space here
                };
            }
        }

        // The size of one folder, with files that have several names counted once.
        internal static long SizeOf(string folder, CancellationToken cancel)
        {
            var seen = new Collector { StoreApps = true }; var bytes = new FastScan { Cancel = cancel, Threads = 4, KeepFile = seen.See }.Run(folder).Alloc;
            seen.Settle(); return bytes - seen.Saved;
        }

        // The size of a folder from the last scan, or null. Saves measuring it again. Not for programs that share files with
        // others under several names: the scan counts those files for only one of them.
        internal static long? Measured(string folder) { if (new[] { At.Windows, At.ProgramFiles, At.ProgramFilesX86 }.Any(p => Below(folder, p) != null)) return null; lock (Gate) { if (_scan == null) return null; int i = _scan.Tree.Find(folder); return i < 0 || (_scan.Tree.Flags[i] & (byte)NodeFlags.Denied) != 0 ? (long?)null : _scan.Tree.Bytes[i]; } }

        // ---- one folder ---------------------------------------------------------------------------------------------

        sealed class Row { public string name, path, kind, area, type; public long bytes; public int files; public long? modifiedAt; public bool single; public string id; }

        static object Folder(Args a)
        {
            var s = Current(); var path = a.Str("path"); if (string.IsNullOrWhiteSpace(path)) path = At.Root; int limit = Math.Max(1, Math.Min(5000, a.Int("limit", 400)));
            lock (Gate)
            {
                var t = s.Tree; int at = t.Find(path.Replace('/', '\\')); if (at < 0) throw new UserError("That folder was not there in the last scan. Scan again to see new folders.");
                var here = t.Path(at); var prefix = here.TrimEnd('\\') + "\\"; var area = AreaIds[t.Area[at]]; var rows = new List<Row>();
                for (int i = t.First[at]; i < t.First[at] + t.Kids[at]; i++)
                {
                    var flags = (NodeFlags)t.Flags[i];
                    rows.Add(new Row
                    {
                        name = t.Name(i), path = prefix + t.Name(i), bytes = t.Bytes[i], files = t.Files[i], modifiedAt = When(t.Newest[i]), area = AreaIds[t.Area[i]],
                        kind = (flags & NodeFlags.Link) != 0 ? "link" : (flags & NodeFlags.CloudOnly) != 0 ? "cloud" : (flags & NodeFlags.Denied) != 0 && t.Files[i] == 0 ? "denied" : "folder"
                    });
                }
                foreach (var k in t.FilesOf(at))
                    rows.Add(new Row { name = t.Big[k].Name, path = prefix + t.Big[k].Name, bytes = t.Big[k].Bytes, files = 1, kind = "files", single = true, area = at == 0 && Tree.Reserved(t.Big[k].Name) ? AreaIds[Hibernation] : area, type = TypeTitles[t.Big[k].Type], modifiedAt = Time.FromFileTime(t.Big[k].Written), id = FileId(s, k) });
                foreach (var g in t.GroupsOf(at))
                    rows.Add(new Row { name = g.Type == Cloud ? "Files Only In The Cloud" : (g.Type == Others ? "Other Files" : TypeTitles[g.Type]) + " Under 1 MB", path = here, bytes = g.Bytes, files = g.Files, kind = g.Type == Cloud ? "cloud" : "files", area = area, type = g.Type == Cloud ? null : TypeTitles[g.Type] });
                rows = rows.OrderByDescending(r => r.bytes).ThenByDescending(r => r.files).ThenBy(r => r.name, StringComparer.CurrentCultureIgnoreCase).ToList(); var more = rows.Skip(limit).ToList();
                return new
                {
                    path = here, name = t.Name(at).TrimEnd('\\'), parent = t.Parent[at] < 0 ? null : t.Path(t.Parent[at]), bytes = t.Bytes[at], files = t.Files[at], modifiedAt = When(t.Newest[at]), area, scannedAt = s.At,
                    children = rows.Take(limit).ToList(), moreCount = more.Count, moreBytes = more.Sum(r => r.bytes), moreFiles = more.Sum(r => (long)r.files)
                };
            }
        }

        static long? When(uint seconds) { return seconds == 0 ? (long?)null : seconds * 1000L; }
        static string FileId(Scan s, int file) { return "f" + s.Id + "-" + file; }

        // ---- large files --------------------------------------------------------------------------------------------

        // The projects and links between files are read again when they are older than this.
        static Duplicates.Look _look; static long _lookAt;
        static Duplicates.Look Look(CancellationToken cancel)
        {
            lock (Gate) if (_look != null && Time.NowMs - _lookAt < 60000) return _look;
            var fresh = Duplicates.Look.Now(0, cancel);
            lock (Gate) { _look = fresh; _lookAt = Time.NowMs; }
            return fresh;
        }

        static object LargeFiles(Args a, RpcContext ctx)
        {
            var s = Current(); bool all = a.Str("area", "personal") == "all"; long min = Math.Max(OneByOne, a.Long("minBytes", 104857600)); int limit = Math.Max(1, Math.Min(2000, a.Int("limit", 300)));
            var found = new List<KeyValuePair<int, string>>(); int total = 0; long bytes = 0;
            lock (Gate)
            {
                var t = s.Tree; var roots = At.Personal.Select(t.Find).Where(i => i >= 0).ToArray(); var inside = new Dictionary<int, bool>();
                Func<int, bool> personal = null; personal = i => { bool yes; if (i < 0) return false; if (inside.TryGetValue(i, out yes)) return yes; return inside[i] = roots.Contains(i) || personal(t.Parent[i]); };
                foreach (var k in Enumerable.Range(0, t.Big.Length).Where(k => t.Big[k].Bytes >= min && !t.Big[k].Gone && (all || personal(t.Big[k].Dir))).OrderByDescending(k => t.Big[k].Bytes))
                { total++; bytes += t.Big[k].Bytes; if (found.Count < limit) found.Add(new KeyValuePair<int, string>(k, t.Path(t.Big[k]))); }
            }
            var look = Look(ctx.Cancel); var rows = new List<object>();
            foreach (var f in found)
            {
                ctx.Cancel.ThrowIfCancellationRequested();
                var now = Disk.Find(f.Value); if (now.Name == null || now.IsDir) { lock (Gate) s.Tree.Forget(f.Key); total--; bytes -= s.Tree.Big[f.Key].Bytes; continue; }
                lock (Gate) { bytes += now.Alloc - s.Tree.Big[f.Key].Bytes; s.Tree.Refresh(f.Key, now); }
                rows.Add(new { id = FileId(s, f.Key), name = now.Name, folder = Path.GetDirectoryName(f.Value), path = f.Value, bytes = now.Alloc, modifiedAt = Time.FromFileTime(now.Written), type = TypeTitles[s.Tree.Big[f.Key].Type], blocked = WhyBlocked(f.Value, now, look, false) });
            }
            return new { files = rows, total, totalBytes = bytes };
        }

        static string OtherPlace(string path)
        {
            if (Guard.Inside(path, At.Windows)) return "Part Of Windows";
            if (Guard.Inside(path, At.Temp)) return "Temporary File, Use The Cleaner";
            if (Guard.Inside(path, At.ProgramFiles) || Guard.Inside(path, At.ProgramFilesX86) || Guard.Inside(path, At.Local + @"\Programs")) return "Part Of An Installed App";
            if (Guard.Inside(path, At.ProgramData) || Guard.Inside(path, Path.GetDirectoryName(At.Local)) || path.StartsWith(At.Home + @"\.", StringComparison.OrdinalIgnoreCase)) return "Belongs To An App";
            return "Not In Your Personal Folders";
        }

        // Why a file cannot be removed from here, or null. The most useful reason comes first.
        // copy: the file is one of several identical ones.
        internal static string WhyBlocked(string path, Entry now, Duplicates.Look look, bool copy)
        {
            if (Tree.Reserved(now.Name) && Below(Path.GetDirectoryName(path), At.Root) == "") return "Kept By Windows For Memory And Hibernation";
            if (!look.IsPersonal(path)) return OtherPlace(path);
            if (now.IsCloud) return "Cloud File"; if (now.IsLink) return "Link To Another File";
            return look.Why(path, now.Attr, copy) ?? Guard.WhyProtected(path) ?? (path.Length >= 259 ? "Path Is Too Long For The Recycle Bin" : now.Length >= RecycleBin.Capacity(Path.GetPathRoot(path)) ? "Too Big For The Recycle Bin" : null);
        }

        // ---- recycle ------------------------------------------------------------------------------------------------

        internal sealed class Pick { public string Id, Path, Refused; public long Bytes, Length, Written; }

        static List<Pick> LargePicks(List<string> ids)
        {
            var picks = new List<Pick>();
            lock (Gate)
                foreach (var id in ids)
                {
                    int k; if (_scan == null || !id.StartsWith("f" + _scan.Id + "-") || !int.TryParse(id.Substring(_scan.Id.Length + 2), out k) || k < 0 || k >= _scan.Tree.Big.Length || _scan.Tree.Big[k].Gone) continue;
                    var f = _scan.Tree.Big[k]; picks.Add(new Pick { Id = id, Path = _scan.Tree.Path(f), Bytes = f.Bytes, Length = f.Length, Written = f.Written });
                }
            return picks;
        }

        static object Recycle(Args a, RpcContext ctx)
        {
            var ids = a.Strings("ids").Distinct().ToList(); var source = a.Str("source"); if (ids.Count == 0) throw new UserError("Nothing is ticked.");
            if (source != "large" && source != "duplicates") throw new UserError("Choose the files from a list first.");
            if (Interlocked.CompareExchange(ref _recycling, 1, 0) != 0) throw new UserError("Files are already being moved to the Recycle Bin.");
            try
            {
                var picks = source == "large" ? LargePicks(ids) : Duplicates.Picks(ids);
                if (picks.Count == 0) throw new UserError("This list is out of date. Open it again first.");
                // Everything is looked at again now: a file may have changed, moved or become part of a project since the list was made.
                ctx.Emit("explorer.recycleProgress", new { stage = "Checking Your Projects", done = 0, total = picks.Count });
                bool copies = source == "duplicates"; var look = Duplicates.Look.Now(0, ctx.Cancel); if (copies) Duplicates.CheckCopies(picks, look, ctx);
                ctx.Cancel.ThrowIfCancellationRequested();

                long since = Time.NowMs, bytes = 0, done = 0, binNow, binItems; var drive = Path.GetPathRoot(picks[0].Path); RecycleBin.Query(drive, out binNow, out binItems); long room = RecycleBin.Capacity(drive) - binNow;
                var gone = new List<Pick>(); var skipped = new List<Skip>();
                foreach (var p in picks)
                {
                    if (ctx.Cancel.IsCancellationRequested) break; // what is done so far is still written down below
                    var now = Disk.Find(p.Path); string why = p.Refused;
                    if (now.Name == null) why = "Already Gone";
                    else if (why == null && (now.IsDir || now.Length != p.Length || now.Written != p.Written)) why = "Changed Since The Scan";
                    if (why == null) why = WhyBlocked(p.Path, now, look, copies);
                    // When the bin is full, Windows quietly deletes the oldest things in it. They may be the owner's only copy.
                    if (why == null && bytes + now.Alloc > room) why = "The Recycle Bin Is Full";
                    if (why == null) why = Send(p.Path, now.Length);
                    if (why == null) { gone.Add(p); bytes += now.Alloc; } else skipped.Add(new Skip { path = p.Path, reason = why });
                    ctx.Emit("explorer.recycleProgress", new { stage = "Moving To The Recycle Bin", done = ++done, total = picks.Count, name = Path.GetFileName(p.Path) });
                }
                string history = null;
                if (gone.Count > 0)
                {
                    var names = string.Join(", ", gone.Take(3).Select(p => Path.GetFileName(p.Path))) + (gone.Count > 3 ? " and " + (gone.Count - 3) + " more" : "");
                    history = Journal.Add("recycle", "Moved " + gone.Count + (gone.Count == 1 ? " File" : " Files") + " To The Recycle Bin", names, bytes, gone.Count, "explorer-recycle", new { paths = gone.Select(p => p.Path).ToArray(), since, until = Time.NowMs });
                    lock (Gate) if (_scan != null) foreach (var p in gone) { int k = _scan.Tree.FindFile(p.Path); if (k >= 0) _scan.Tree.Move(k, true); }
                }
                return new { removedBytes = bytes, removedCount = gone.Count, skipped, historyId = history };
            }
            finally { Interlocked.Exchange(ref _recycling, 0); }
        }

        static string PutBack(Args d, RpcContext ctx)
        {
            var paths = d.Strings("paths"); var note = Restore(paths, d.Long("since"), d.Long("until"), "explorer-recycle");
            lock (Gate) if (_scan != null) foreach (var p in paths) { int k = _scan.Tree.FindFile(p); if (k >= 0 && _scan.Tree.Big[k].Gone && Disk.Exists(p)) _scan.Tree.Move(k, false); }
            return note;
        }

        // ---- show in File Explorer ----------------------------------------------------------------------------------

        static object Reveal(Args a)
        {
            string path = null; var id = a.Str("id");
            if (id != null) path = LargePicks(new List<string> { id }).Concat(Duplicates.Picks(new List<string> { id })).Select(p => p.Path).FirstOrDefault();
            else if (a.Str("path") != null)
            {
                var s = Current(); var asked = a.Str("path").Replace('/', '\\');
                lock (Gate) { int i = s.Tree.Find(asked), k = i < 0 ? s.Tree.FindFile(asked) : -1; path = i >= 0 ? s.Tree.Path(i) : k >= 0 ? s.Tree.Path(s.Tree.Big[k]) : null; }
            }
            if (path == null) throw new UserError("That item is not in the last scan.");
            if (!Disk.Exists(path)) throw new UserError("That item is not there any more.");
            while (path.Length > 247) path = Path.GetDirectoryName(path); // File Explorer cannot select longer paths, so show the folder above
            // Only ever File Explorer itself, with the item selected. The item is never opened or run.
            Open(Path.Combine(Known.Windows, "explorer.exe"), path.Length <= 3 ? path : "/select,\"" + path + "\"");
            return new { ok = true };
        }

        public static void Register()
        {
            Rpc.On("explorer.scan", (a, c) => RunScan(c));
            Rpc.On("explorer.state", (a, c) =>
            {
                Scan s; object progress; lock (Gate) { s = _scan; progress = _progress; }
                return new { scanning = Volatile.Read(ref _scanning) != 0, progress, result = s == null ? null : Describe(s), searching = Duplicates.Searching, duplicates = Duplicates.Brief() };
            });
            Rpc.On("explorer.folder", (a, c) => Folder(a));
            Rpc.On("explorer.largeFiles", LargeFiles);
            Rpc.On("explorer.recycle", Recycle);
            Rpc.On("explorer.reveal", (a, c) => Reveal(a));
            Journal.OnUndo("explorer-recycle", PutBack);
        }
    }
}
