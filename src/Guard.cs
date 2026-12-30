// The only code in the app that removes anything. Every removal passes Guard.Check first.
//  - A path must sit strictly inside the root its category declared, with no link anywhere on the way to it.
//  - Windows, programs, sign-ins, passwords, app data stores and whole personal folders are refused outright.
//  - Links are never followed. Files in use are skipped, never forced.
//  - Personal files only ever go to the Recycle Bin, and only when they fit in it.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace LaptopCare
{
    public struct Entry
    {
        public string Name; public uint Attr, Tag; public long Alloc, Length, Created, Written;
        public bool IsDir { get { return (Attr & Native.Directory) != 0; } }
        public bool IsLink { get { return (Attr & Native.ReparsePoint) != 0 && !Native.IsCloudTag(Tag); } }
        public bool IsCloud { get { return (Attr & Native.CloudMask) != 0 || ((Attr & Native.ReparsePoint) != 0 && Native.IsCloudTag(Tag)); } }
    }

    public static class Disk
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern bool DeleteFileW(string path);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern bool RemoveDirectoryW(string path);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern bool SetFileAttributesW(string path, uint attr);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern uint GetFileAttributesW(string path);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern bool MoveFileExW(string from, string to, uint flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern uint GetFinalPathNameByHandleW(SafeFileHandle h, StringBuilder path, uint size, uint flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool GetDiskFreeSpaceExW(string dir, out ulong available, out ulong total, out ulong free);

        public static bool Exists(string path) { return GetFileAttributesW(Native.Long(path)) != 0xFFFFFFFF; }
        public static long FreeBytes(string drive) { ulong a, t, f; return GetDiskFreeSpaceExW(drive, out a, out t, out f) ? (long)a : 0; }
        public static long TotalBytes(string drive) { ulong a, t, f; return GetDiskFreeSpaceExW(drive, out a, out t, out f) ? (long)t : 0; }

        // Direct children of a folder. Returns null when it cannot be read.
        public static List<Entry> List(string path)
        {
            const int size = 64 * 1024;
            using (var h = Native.CreateFileW(Native.Long(path), 1, 7, IntPtr.Zero, 3, 0x02000000 | 0x00200000, IntPtr.Zero)) // the folder itself, not a link target
            {
                if (h.IsInvalid) return null;
                var list = new List<Entry>(); var buffer = Marshal.AllocHGlobal(size);
                try
                {
                    bool first = true;
                    while (Native.GetFileInformationByHandleEx(h, first ? 15 : 14, buffer, size))
                    {
                        first = false; long p = buffer.ToInt64();
                        while (true)
                        {
                            var e = new IntPtr(p); int next = Marshal.ReadInt32(e, 0);
                            var x = new Entry { Attr = (uint)Marshal.ReadInt32(e, 56), Created = Marshal.ReadInt64(e, 8), Written = Marshal.ReadInt64(e, 24), Length = Marshal.ReadInt64(e, 40), Alloc = Marshal.ReadInt64(e, 48) };
                            x.Tag = (x.Attr & Native.ReparsePoint) != 0 ? (uint)Marshal.ReadInt32(e, 64) : 0;
                            x.Name = Marshal.PtrToStringUni(new IntPtr(p + 68), Marshal.ReadInt32(e, 60) / 2);
                            if (x.Name != "." && x.Name != "..") list.Add(x);
                            if (next == 0) break; p += next;
                        }
                    }
                    return list;
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct FindData { public uint Attr, CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh, SizeHigh, SizeLow, Tag, Unused; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string Short; }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr FindFirstFileW(string path, out FindData data);
        [DllImport("kernel32.dll")] static extern bool FindClose(IntPtr h);

        // One file or folder as its parent lists it. Name is null when it is not there.
        public static Entry Find(string path)
        {
            FindData d; var h = FindFirstFileW(Native.Long(path.TrimEnd('\\')), out d);
            if (h == new IntPtr(-1)) return new Entry();
            FindClose(h);
            var e = new Entry { Name = d.Name, Attr = d.Attr, Tag = (d.Attr & Native.ReparsePoint) != 0 ? d.Tag : 0, Created = (long)d.CreatedHigh << 32 | d.CreatedLow, Written = (long)d.WrittenHigh << 32 | d.WrittenLow, Length = (long)d.SizeHigh << 32 | d.SizeLow };
            if (e.IsDir) return e;
            e.Alloc = e.Length;
            using (var f = Native.CreateFileW(Native.Long(path), 0, 7, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero)) // attributes only: works while the file is in use
            {
                var b = Marshal.AllocHGlobal(24);
                try { if (!f.IsInvalid && Native.GetFileInformationByHandleEx(f, 1, b, 24)) e.Alloc = Marshal.ReadInt64(b); } finally { Marshal.FreeHGlobal(b); }
            }
            return e;
        }

        // When the contents of a folder last changed, read from the folder itself (its parent's list can lag behind). 0 when it cannot be opened.
        public static long FolderWritten(string path)
        {
            using (var h = Native.CreateFileW(Native.Long(path), 0x80, 7, IntPtr.Zero, 3, 0x02000000 | 0x00200000, IntPtr.Zero))
            {
                if (h.IsInvalid) return 0;
                var b = Marshal.AllocHGlobal(40);
                try { return Native.GetFileInformationByHandleEx(h, 0, b, 40) ? Marshal.ReadInt64(b, 16) : 0; } finally { Marshal.FreeHGlobal(b); }
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetFileInformationByHandle(SafeFileHandle h, int infoClass, ref uint flags, uint size);
        const int DispositionEx = 21; const uint Delete = 1, AtOnce = 2, NotWhileLoaded = 4, EvenReadOnly = 16;

        // Deletes one file. unused: only when no program has it open in any way; Windows checks and deletes in one step.
        // back: the space this gives back, which is nothing while the same file lives on under another name (a hard link).
        // Returns 0, or Windows' error. The read-only mark is never taken off, because another name of the file would lose it too.
        public static int DeleteFile(string path, bool unused, out long back)
        {
            back = 0; int error;
            using (var h = Native.CreateFileW(Native.Long(path), 0x00010000 | 0x80, unused ? 0u : 7u, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero)) // delete, read its facts; a link itself, not its target
            {
                if (h.IsInvalid) return Marshal.GetLastWin32Error();
                var b = Marshal.AllocHGlobal(24); try { if (Native.GetFileInformationByHandleEx(h, 1, b, 24) && Marshal.ReadInt32(b, 16) <= 1) back = Marshal.ReadInt64(b); } finally { Marshal.FreeHGlobal(b); }
                uint flags = Delete | AtOnce | NotWhileLoaded | EvenReadOnly; if (SetFileInformationByHandle(h, DispositionEx, ref flags, 4)) return 0;
                error = Marshal.GetLastWin32Error();
            }
            if (error == 1 || error == 50 || error == 87) { if (DeleteFileW(Native.Long(path))) return 0; error = Marshal.GetLastWin32Error(); } // a drive that does not know this way, such as a USB stick
            back = 0; return error;
        }

        // Whether a running program has loaded this DLL or EXE, or somebody else holds it so that it cannot go. Its file may be closed
        // again by then, so nothing shows until Windows refuses. Asks and lets go; the file stays as it is.
        public static bool Loaded(string path)
        {
            using (var h = Native.CreateFileW(Native.Long(path), 0x2, 7, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero)) // may I write to it?
            {
                if (!h.IsInvalid) return false;
                int error = Marshal.GetLastWin32Error(); if (error == 2 || error == 3) return false; if (error != 5) return true;
            }
            // Refused by the read-only mark or by permission: ask to delete it and take that back.
            using (var h = Native.CreateFileW(Native.Long(path), 0x00010000, 7, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero))
            {
                if (h.IsInvalid) return true;
                uint flags = Delete | NotWhileLoaded | EvenReadOnly; if (!SetFileInformationByHandle(h, DispositionEx, ref flags, 4)) return true;
                flags = 0; SetFileInformationByHandle(h, DispositionEx, ref flags, 4); return false;
            }
        }

        // Whether Windows would let us delete this right now (permission, and nobody holding it). Changes nothing.
        public static bool CanDelete(string path)
        {
            using (var h = Native.CreateFileW(Native.Long(path), 0x00010000, 7, IntPtr.Zero, 3, 0x02000000 | 0x00200000, IntPtr.Zero)) return !h.IsInvalid;
        }

        // Where a path really is after following every link. Null when it cannot be opened.
        public static string RealPath(string path)
        {
            using (var h = Native.CreateFileW(Native.Long(path), 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero))
            {
                if (h.IsInvalid) return null;
                var sb = new StringBuilder(4096); var n = GetFinalPathNameByHandleW(h, sb, (uint)sb.Capacity, 0);
                if (n == 0 || n >= sb.Capacity) return null;
                var s = sb.ToString();
                return s.StartsWith(@"\\?\UNC\") ? @"\\" + s.Substring(8) : s.StartsWith(@"\\?\") ? s.Substring(4) : s;
            }
        }
    }

    internal static class FileSafety
    {
        static readonly System.Text.RegularExpressions.Regex Companion = new System.Text.RegularExpressions.Regex(
            @"\.(db|db3|sqlite|sqlite3)-(wal|shm|journal)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        internal static bool DatabasePart(string name) { return Companion.IsMatch(name); }
        internal static bool DirectPath(string expected, string actual)
        {
            if (actual == null) return false;
            if (actual.StartsWith(@"\\?\")) actual = actual.Substring(4);
            return string.Equals(expected.TrimEnd('\\'), actual.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        }
    }

    public sealed class Skip { public string path; public string reason; }

    public sealed class RemoveStats
    {
        long _bytes; int _files;
        readonly List<Skip> _skipped = new List<Skip>(); int _skippedCount;
        public long Bytes { get { return Interlocked.Read(ref _bytes); } }
        public int Files { get { return Volatile.Read(ref _files); } }
        public int SkippedCount { get { return Volatile.Read(ref _skippedCount); } }
        public void Removed(long bytes) { Interlocked.Add(ref _bytes, bytes); Interlocked.Increment(ref _files); }
        public void Skip(string path, string reason) { Interlocked.Increment(ref _skippedCount); lock (_skipped) if (_skipped.Count < 500) _skipped.Add(new Skip { path = path, reason = reason }); }
        public List<Skip> Skipped { get { lock (_skipped) return _skipped.ToList(); } }
    }

    public static class Guard
    {
        static bool Same(string a, string b) { return string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase); }
        public static bool Inside(string path, string root) { return path.Length > root.TrimEnd('\\').Length + 1 && path.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase); }

        // Folders that must always survive, together with every folder above them.
        static readonly string[] Anchors = new[]
        {
            Known.Windows, Known.ProgramFiles, Known.ProgramFilesX86, Known.ProgramData, Known.Home, Known.Local, Known.Roaming, Known.LocalLow, Known.Temp,
            Known.Desktop, Known.Documents, Known.Downloads, Known.Pictures, Known.Videos, Known.Music,
            Path.Combine(Known.Windows, "Temp"), Path.Combine(Known.Windows, @"SoftwareDistribution\Download"),
            Path.Combine(Known.Home, "OneDrive"), Path.Combine(Known.Home, "Dropbox"), Path.Combine(Known.Home, ".claude"), Path.Combine(Known.Home, ".codex"),
            Path.Combine(Known.Local, "Packages"), Path.Combine(Known.Local, "Programs"), Path.Combine(Known.Local, "Microsoft"), Path.Combine(Known.Roaming, "Microsoft"),
            Path.Combine(Known.Local, "Claude-Data"), Path.Combine(Known.SystemDrive, "Users"), Path.Combine(Known.SystemDrive, @"Users\Public"), AppInfo.ExeDir
        }.Where(x => !string.IsNullOrEmpty(x)).ToArray();

        // Nothing inside these may be removed, whatever a category asks for.
        static readonly string[] Never = new[]
        {
            Path.Combine(Known.Windows, "System32"), Path.Combine(Known.Windows, "SysWOW64"), Path.Combine(Known.Windows, "WinSxS"), Path.Combine(Known.Windows, "Installer"),
            Path.Combine(Known.Windows, "servicing"), Path.Combine(Known.Windows, "assembly"), Path.Combine(Known.Windows, "Boot"), Path.Combine(Known.Windows, "Fonts"),
            Path.Combine(Known.SystemDrive, "Boot"), Path.Combine(Known.SystemDrive, "Recovery"), Path.Combine(Known.SystemDrive, "$WinREAgent"), Path.Combine(Known.SystemDrive, "System Volume Information"),
            Path.Combine(Known.ProgramData, "Package Cache"), Path.Combine(Known.ProgramData, @"Microsoft\Crypto"), Path.Combine(Known.ProgramData, @"Microsoft\Windows Defender"),
            Path.Combine(Known.Home, ".ssh"), Path.Combine(Known.Home, ".gnupg"), Path.Combine(Known.Home, ".aws"), Path.Combine(Known.Home, ".claude"), Path.Combine(Known.Home, ".codex"),
            Path.Combine(Known.Local, "Claude-Data"), Path.Combine(Known.Local, "Laptop Care"), Path.Combine(Known.Local, @"Programs\Laptop Care"), Path.Combine(Known.Home, "OneDrive"), Path.Combine(Known.Home, "Dropbox"), Path.Combine(Known.Home, "CrossDevice"), Path.Combine(Known.Home, "Creative Cloud Files"),
            Path.Combine(Known.Roaming, @"Microsoft\Credentials"), Path.Combine(Known.Roaming, @"Microsoft\Protect"), Path.Combine(Known.Roaming, @"Microsoft\Crypto"), Path.Combine(Known.Roaming, @"Microsoft\Vault"),
            Path.Combine(Known.Roaming, @"Microsoft\SystemCertificates"), Path.Combine(Known.Local, @"Microsoft\Credentials"), Path.Combine(Known.Local, @"Microsoft\Vault"), Path.Combine(Known.Roaming, @"Microsoft\Windows\Start Menu")
        };

        // The only places inside Windows, Program Files and ProgramData that a category may clean.
        static readonly string[] SystemAllowed = new[]
        {
            Path.Combine(Known.Windows, "Temp"), Path.Combine(Known.Windows, @"SoftwareDistribution\Download"), Path.Combine(Known.Windows, "Minidump"), Path.Combine(Known.Windows, "LiveKernelReports"),
            Path.Combine(Known.ProgramData, @"Microsoft\Windows\WER\ReportArchive"), Path.Combine(Known.ProgramData, @"Microsoft\Windows\WER\ReportQueue"), Path.Combine(Known.ProgramData, @"Microsoft\Windows\WER\Temp"),
            Path.Combine(Known.ProgramData, @"NVIDIA Corporation\NVIDIA app\UpdateFramework\ota-artifacts"), Path.Combine(Known.ProgramData, @"NVIDIA Corporation\Downloader")
        };

        // Sign-ins, saved passwords, history and similar stores of any browser or app, wherever they are.
        static readonly HashSet<string> NeverNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Login Data", "Login Data For Account", "Cookies", "Web Data", "History", "Bookmarks", "Preferences", "Secure Preferences", "Local State", "key4.db", "logins.json", "cookies.sqlite", "places.sqlite",
            "NTUSER.DAT", "UsrClass.dat", "desktop.ini", "hiberfil.sys", "pagefile.sys", "swapfile.sys"
        };

        // Null when the path may be removed; otherwise the reason it may not. looseNames skips the name list for
        // throw-away browser profiles inside Temp, which hold files with those names but no one's real sign-ins.
        public static string WhyProtected(string path, bool looseNames = false)
        {
            if (string.IsNullOrWhiteSpace(path) || path.Length < 4 || path[1] != ':' || path[2] != '\\') return "Not A Local Path";
            if (path.IndexOfAny(new[] { '*', '?', '"', '<', '>', '|', '/' }) >= 0 || path.Split('\\').Any(p => p == "." || p == "..")) return "Not A Plain Path";
            if (path.Length < 248) { string full; try { full = Path.GetFullPath(path); } catch { return "Not A Valid Path"; } if (!Same(full, path)) return "Not A Plain Path"; }
            foreach (var a in Anchors) if (Same(path, a) || Inside(a, path)) return "Windows Or Your Main Folders";
            foreach (var n in Never) if (Same(path, n) || Inside(path, n)) return "Protected Folder";
            foreach (var root in new[] { Known.Windows, Known.ProgramFiles, Known.ProgramFilesX86, Known.ProgramData })
                if (Inside(path, root) && !SystemAllowed.Any(s => Inside(path, s))) return "System Or Program Files";
            if (!looseNames && NeverNames.Contains(Path.GetFileName(path.TrimEnd('\\')))) return "Settings Or Sign-In Data";
            if (path.Split('\\').Length < 4 && !SystemAllowed.Any(s => Inside(path, s))) return "Too Close To The Drive Root";
            return null;
        }

        // Full check just before a removal: allowed place, strictly inside its declared root, and no link on the way.
        public static string Check(string path, string root, bool looseNames = false)
        {
            var why = WhyProtected(path, looseNames);
            if (why != null) return why;
            if (!Inside(path, root)) return "Outside Its Category Folder";
            var parent = Path.GetDirectoryName(path.TrimEnd('\\'));
            var real = Disk.RealPath(parent);
            if (real == null) return "Folder Cannot Be Opened";
            if (!Same(real, parent)) return "Folder Is A Link";
            return null;
        }

        static string Reason(int error)
        {
            switch (error)
            {
                case 2: case 3: return "Already Gone";
                case 5: return "In Use Or No Permission";
                case 32: case 33: return "In Use By Another App";
                case 145: return "Folder Still Has Files In Use";
                default: return "Windows Error " + error;
            }
        }

        public const string Claimed = ".lcdel";

        public static bool IsSignIn(string name) { return NeverNames.Contains(name) && !name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase); }

        // What a folder held when the owner saw it in the list.
        public sealed class Seen
        {
            public int Files; public long Bytes, Touched;
            public static Seen Of(DirNode n) { return new Seen { Files = n.FileCount, Bytes = n.Alloc, Touched = Math.Max(n.NewestTouch, n.Created) }; }
        }

        static readonly HashSet<string> ProgramFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".exe", ".dll", ".pyd", ".node", ".ocx", ".cpl", ".ax", ".drv", ".sys", ".mui", ".scr", ".com", ".tmp" }; // .tmp: some programs load a library under such a name
        static string Extension(string name) { int dot = name.LastIndexOf('.'); return dot < 0 ? "" : name.Substring(dot); }

        // The last look at a folder, right before anything in it goes: still exactly what the owner saw, down to the deepest folder,
        // and no running program has loaded a part of it. Null when it may go.
        public static string WhyNotNow(string folder, Seen seen, CancellationToken cancel)
        {
            var root = new FastScan { Cancel = cancel, Threads = 2, KeepFile = (d, n, a, t) => ProgramFiles.Contains(Extension(n)) }.Run(folder);
            var all = new Stack<DirNode>(); all.Push(root); var programs = new List<FileRec>();
            while (all.Count > 0)
            {
                var n = all.Pop(); if ((n.Flags & NodeFlags.Denied) != 0) return "Part Of It Cannot Be Read";
                if (n.Files != null) programs.AddRange(n.Files); if (n.Dirs != null) foreach (var d in n.Dirs) all.Push(d);
            }
            var now = Seen.Of(root); if (seen != null && (now.Files != seen.Files || now.Bytes != seen.Bytes || now.Touched != seen.Touched)) return "Changed Since The Scan";
            foreach (var p in programs) { cancel.ThrowIfCancellationRequested(); if (Disk.Loaded(folder + p.FullPath.Substring(root.Name.Length))) return "In Use By Another App"; }
            return null;
        }

        // Deletes a file or folder for good. For caches and temporary files only.
        // claim: something in use or changed stays whole. A folder is looked at once more and then renamed, which Windows refuses while
        // any program has something open inside it; from then on nobody can put anything new in. (Looking first, so that a program that
        // still uses the folder never misses it, not even for a moment.) A single file is deleted only when nobody has it open.
        public static void DeletePermanently(string path, string root, RemoveStats stats, CancellationToken cancel, bool looseNames = false, bool claim = false, Seen seen = null)
        {
            var why = Check(path, root, looseNames);
            if (why != null) { stats.Skip(path, why); return; }
            foreach (var personal in Known.Personal) if (Inside(path, personal)) { stats.Skip(path, "Personal Files Only Go To The Recycle Bin"); return; }
            var attr = Disk.GetFileAttributesW(Native.Long(path));
            if (attr == 0xFFFFFFFF) { stats.Skip(path, "Already Gone"); return; }
            var name = Path.GetFileName(path); var entry = Disk.Find(path);
            if (entry.Name == null) { stats.Skip(path, "Already Gone"); return; }
            if (!claim || !entry.IsDir || entry.IsLink) { Remove(path, entry, stats, cancel, looseNames, claim); return; }
            try { why = WhyNotNow(path, seen, cancel); } catch (OperationCanceledException) { return; } // stopped before anything was removed
            if (why != null) { stats.Skip(path, why); return; }
            var mine = path + Claimed; while (Disk.Exists(mine)) mine += Claimed; // one may be left from a cleaning that was cut off
            if (!Disk.MoveFileExW(Native.Long(path), Native.Long(mine), 0)) { int error = Marshal.GetLastWin32Error(); stats.Skip(path, error == 5 ? Reason(32) : Reason(error)); return; } // 5 is how Windows says that something inside is open
            bool gone = false;
            try { gone = Remove(mine, entry, stats, cancel, looseNames, false, seen == null ? long.MaxValue : seen.Touched); }
            finally { if (!gone) Disk.MoveFileExW(Native.Long(mine), Native.Long(path), 0); } // what is left gets its own name back
        }

        // newest: a file younger than this was put in after the last look, so it stays.
        static bool Remove(string path, Entry e, RemoveStats stats, CancellationToken cancel, bool looseNames, bool onlyUnused = false, long newest = long.MaxValue)
        {
            if (cancel.IsCancellationRequested) return false;
            // A cache never holds a sign-in or history file. If one turns up, the category was wrong about this folder: leave it.
            if (!looseNames && IsSignIn(e.Name)) { stats.Skip(path, "Settings Or Sign-In Data"); return false; }
            var lp = Native.Long(path);
            if (e.IsCloud) { stats.Skip(path, "Cloud File"); return false; }
            if (e.IsLink)
            {
                // Take away the link itself; what it points at is left alone.
                bool gone = e.IsDir ? Disk.RemoveDirectoryW(lp) : Disk.DeleteFileW(lp);
                if (!gone) stats.Skip(path, Reason(Marshal.GetLastWin32Error()));
                return gone;
            }
            if (e.IsDir)
            {
                var children = Disk.List(path);
                if (children == null) { stats.Skip(path, "Folder Cannot Be Opened"); return false; }
                bool all = true;
                foreach (var c in children) if (!Remove(path + "\\" + c.Name, c, stats, cancel, looseNames, false, newest)) all = false;
                if (!all || cancel.IsCancellationRequested) return false;
                if ((e.Attr & Native.ReadOnly) != 0) Disk.SetFileAttributesW(lp, e.Attr & ~Native.ReadOnly);
                if (Disk.RemoveDirectoryW(lp)) return true;
                stats.Skip(path, Reason(Marshal.GetLastWin32Error())); return false;
            }
            if (Math.Max(e.Created, e.Written) > newest) { stats.Skip(path, "Changed Since The Scan"); return false; }
            long back; var error = Disk.DeleteFile(path, onlyUnused, out back);
            if (error == 0) { stats.Removed(back); return true; }
            if (error == 2 || error == 3) return true;
            stats.Skip(path, Reason(error)); return false;
        }
    }

    public static class RecycleBin
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct SHFILEOPSTRUCT { public IntPtr hwnd; public uint wFunc; public string pFrom; public string pTo; public ushort fFlags; public bool fAnyOperationsAborted; public IntPtr hNameMappings; public string lpszProgressTitle; }
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHFileOperationW(ref SHFILEOPSTRUCT op);
        [StructLayout(LayoutKind.Sequential)] struct SHQUERYRBINFO { public int cbSize; public long i64Size; public long i64NumItems; }
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHQueryRecycleBinW(string root, ref SHQUERYRBINFO info);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern int SHEmptyRecycleBinW(IntPtr hwnd, string root, uint flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool GetVolumeNameForVolumeMountPointW(string mount, StringBuilder name, int size);

        public static void Query(string drive, out long bytes, out long items)
        {
            var i = new SHQUERYRBINFO { cbSize = Marshal.SizeOf(typeof(SHQUERYRBINFO)) };
            if (SHQueryRecycleBinW(drive, ref i) == 0) { bytes = i.i64Size; items = i.i64NumItems; } else { bytes = 0; items = 0; }
        }

        public static bool Empty(string drive) { return SHEmptyRecycleBinW(IntPtr.Zero, drive, 1 | 2 | 4) == 0; }

        // How much this drive's Recycle Bin may hold; 0 when it is switched off.
        public static long Capacity(string drive)
        {
            var sb = new StringBuilder(100);
            if (GetVolumeNameForVolumeMountPointW(drive, sb, sb.Capacity))
            {
                var s = sb.ToString(); int a = s.IndexOf('{'), b = s.IndexOf('}');
                if (a >= 0 && b > a)
                    using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\BitBucket\Volume\" + s.Substring(a, b - a + 1)))
                        if (k != null)
                        {
                            if (Convert.ToInt32(k.GetValue("NukeOnDelete", 0)) != 0) return 0;
                            var mb = k.GetValue("MaxCapacity"); if (mb != null) return Convert.ToInt64(mb) * 1048576L;
                        }
            }
            return Disk.TotalBytes(drive) / 20;
        }

        // How much more fits. When it is full, Windows quietly destroys the oldest things in it, and they may be the owner's only copy.
        public static long Room(string drive) { long bytes, items; Query(drive, out bytes, out items); return Math.Max(0, Capacity(drive) - bytes); }

        // Sends one personal file or folder to the Recycle Bin. Returns null on success or the reason it was left alone.
        public static string Send(string path, long bytes)
        {
            var why = Guard.WhyProtected(path);
            if (why != null) return why;
            var parent = Path.GetDirectoryName(path);
            var real = Disk.RealPath(parent);
            if (real == null || !string.Equals(real.TrimEnd('\\'), parent.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) return "Folder Is A Link";
            if (path.Length >= 259) return "Path Is Too Long For The Recycle Bin";
            var attr = Disk.GetFileAttributesW(Native.Long(path));
            if (attr == 0xFFFFFFFF) return "Already Gone";
            if ((attr & Native.CloudMask) != 0) return "Cloud File";
            var drive = Path.GetPathRoot(path); if (bytes >= Capacity(drive)) return "Too Big For The Recycle Bin";
            if (bytes >= Room(drive)) return "The Recycle Bin Is Full";
            string result = null;
            var t = new Thread(() =>
            {
                // DELETE; allow undo, no confirmation, no error boxes, silent, warn rather than destroy, and only this item
                // (without 0x2000 Windows also takes the "Page_files" folder that belongs to a saved web page).
                var op = new SHFILEOPSTRUCT { wFunc = 3, pFrom = path + "\0", fFlags = 0x40 | 0x10 | 0x400 | 0x4 | 0x4000 | 0x2000 };
                int rc = SHFileOperationW(ref op);
                if (op.fAnyOperationsAborted) result = "Cancelled";
                else if (rc != 0) result = rc == 0x20 ? "In Use By Another App" : "In Use Or No Permission";
            });
            t.SetApartmentState(ApartmentState.STA); t.IsBackground = true; t.Start(); t.Join();
            if (result == null && Disk.Exists(path)) result = "Still There After The Move";
            return result;
        }

        public sealed class Record { public string Info, Data, Original; public long Deleted, Bytes; }

        // What is in this drive's Recycle Bin for the signed-in user.
        public static IEnumerable<Record> Records(string drive)
        {
            var dir = Path.Combine(drive, "$Recycle.Bin", WindowsIdentity.GetCurrent().User.Value); var list = Disk.List(dir);
            if (list == null) { if (Disk.Exists(dir)) throw new IOException("The Recycle Bin cannot be read."); yield break; }
            foreach (var e in list)
            {
                if (e.IsDir || !e.Name.StartsWith("$I", StringComparison.OrdinalIgnoreCase)) continue;
                Record r = null;
                try
                {
                    byte[] b; using (var f = new FileStream(Path.Combine(dir, e.Name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) { b = new byte[f.Length]; for (int at = 0, got; at < b.Length && (got = f.Read(b, at, b.Length - at)) > 0;) at += got; }
                    var version = BitConverter.ToInt64(b, 0);
                    var name = version >= 2 ? Encoding.Unicode.GetString(b, 28, BitConverter.ToInt32(b, 24) * 2) : Encoding.Unicode.GetString(b, 24, Math.Min(520, b.Length - 24));
                    r = new Record { Info = Path.Combine(dir, e.Name), Data = Path.Combine(dir, "$R" + e.Name.Substring(2)), Original = name.TrimEnd('\0'), Deleted = Time.Ms(DateTime.FromFileTimeUtc(BitConverter.ToInt64(b, 16))), Bytes = BitConverter.ToInt64(b, 8) };
                }
                catch { }
                if (r != null) yield return r;
            }
        }

        // Puts files this app recycled back where they were. Never overwrites something that is there now.
        public static string Restore(IEnumerable<string> paths, long sinceMs, long untilMs, string undoType)
        {
            return RestoreFrom(paths, sinceMs, untilMs, undoType, Records);
        }

        internal static string RestoreFrom(IEnumerable<string> paths, long sinceMs, long untilMs, string undoType, Func<string, IEnumerable<Record>> source)
        {
            if (sinceMs <= 0 || untilMs < sinceMs) throw new UserError("The time of removal is incomplete. Check the Recycle Bin.");
            int back = 0;
            var left = new List<string>();
            foreach (var group in paths.Distinct(StringComparer.OrdinalIgnoreCase).GroupBy(p => Path.GetPathRoot(p), StringComparer.OrdinalIgnoreCase))
            {
                Record[] records;
                try
                {
                    Func<Record[]> read = () => source(group.Key).Where(r => r.Deleted >= sinceMs && r.Deleted <= untilMs).ToArray();
                    records = read();
                    for (int i = 0; i < 10 && Time.NowMs - untilMs < 60000 && !group.All(p => records.Any(r => string.Equals(r.Original, p, StringComparison.OrdinalIgnoreCase))); i++)
                    { Thread.Sleep(200); records = read(); }
                }
                catch (IOException) { left.AddRange(group); continue; }
                catch (UnauthorizedAccessException) { left.AddRange(group); continue; }
                foreach (var p in group)
                {
                    var matches = records.Where(x => string.Equals(x.Original, p, StringComparison.OrdinalIgnoreCase)).ToArray();
                    if (matches.Length != 1 || Disk.Exists(p) || !Disk.Exists(matches[0].Data)) { left.Add(p); continue; }
                    var r = matches[0];
                    try
                    {
                        var parent = Path.GetDirectoryName(p);
                        var ancestor = parent;
                        while (ancestor != null && !Directory.Exists(ancestor)) ancestor = Path.GetDirectoryName(ancestor);
                        if (ancestor == null || !FileSafety.DirectPath(ancestor, Disk.RealPath(ancestor))) { left.Add(p); continue; }
                        Directory.CreateDirectory(parent);
                        if (!FileSafety.DirectPath(parent, Disk.RealPath(parent)) || !Disk.MoveFileExW(Native.Long(r.Data), Native.Long(p), 0)) { left.Add(p); continue; }
                        back++; Disk.DeleteFileW(Native.Long(r.Info));
                    }
                    catch (IOException) { left.Add(p); }
                    catch (UnauthorizedAccessException) { left.Add(p); }
                }
            }
            string rest = string.Join(", ", left);
            if (back == 0) throw new UserError("Could not put back: " + rest + ". Check for a name in use or a missing Recycle Bin item.");
            if (left.Count > 0) Journal.Add("recycle", "Files Still To Restore", rest, 0, left.Count, undoType, new { paths = left, since = sinceMs, until = untilMs });
            return "Put back " + back + "." + (left.Count > 0 ? " Could not put back: " + rest + "." : "");
        }
    }
}
