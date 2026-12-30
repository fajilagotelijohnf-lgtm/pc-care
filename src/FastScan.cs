// Fast, read-only disk scanner.
// Reads directory entries in 64 KB batches on several threads and adds up the real size on disk (AllocationSize),
// so cloud-only, sparse and compressed files are not over-counted. A folder is opened from its parent's handle, which
// saves Windows from walking the whole path again (about 1.6 times faster on a Temp folder with 278,000 folders).
// Links (junctions, symlinks, mount points) are never followed. Cloud folders that are not on this PC are never opened.
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace LaptopCare
{
    [Flags]
    public enum NodeFlags : byte { None = 0, Denied = 1, Link = 2, CloudOnly = 4 }

    public sealed class FileRec
    {
        public string Name;
        public DirNode Dir;
        public long Alloc;
        public long Length;
        public long Created;   // FILETIME, UTC
        public long Written;   // FILETIME, UTC
        public uint Attr;
        public string FullPath { get { return Path.Combine(Dir.FullPath, Name); } }
        public bool IsCloudOnly { get { return (Attr & Native.CloudMask) != 0; } }
    }

    public sealed class DirNode
    {
        public string Name;
        public DirNode Parent;
        public List<DirNode> Dirs;
        public List<FileRec> Files;      // only files that pass FastScan.KeepFile
        public long OwnAlloc, OwnLength;
        public int OwnFiles;
        public long Alloc, Length;       // whole subtree, filled in by Rollup
        public int FileCount, DirCount;
        public long Created, Written;    // of the folder itself, read from the folder and not from its parent's list
        public long NewestWrite;         // newest file write in the subtree
        public long NewestTouch;         // newest creation or write of any file or folder in the subtree (copies keep old write times)
        public NodeFlags Flags;

        public string FullPath
        {
            get
            {
                if (Parent == null) return Name;
                var parts = new Stack<string>();
                var n = this;
                while (n.Parent != null) { parts.Push(n.Name); n = n.Parent; }
                var root = n.Name;
                if (!root.EndsWith("\\")) root += "\\";
                return root + string.Join("\\", parts);
            }
        }

        public DirNode Find(string relative)
        {
            var node = this;
            foreach (var part in relative.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (node.Dirs == null) return null;
                DirNode next = null;
                foreach (var d in node.Dirs) if (string.Equals(d.Name, part, StringComparison.OrdinalIgnoreCase)) { next = d; break; }
                if (next == null) return null;
                node = next;
            }
            return node;
        }
    }

    public static class Native
    {
        public const uint ReadOnly = 0x1, Hidden = 0x2, SystemAttr = 0x4, Directory = 0x10, Sparse = 0x200, ReparsePoint = 0x400,
                          Compressed = 0x800, Offline = 0x1000, RecallOnOpen = 0x40000, RecallOnDataAccess = 0x400000;
        public const uint CloudMask = Offline | RecallOnOpen | RecallOnDataAccess;
        public const uint TagMountPoint = 0xA0000003, TagSymlink = 0xA000000C;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetFileInformationByHandleEx(SafeFileHandle h, int infoClass, IntPtr buffer, uint size);

        [StructLayout(LayoutKind.Sequential)] public struct UnicodeString { public ushort Length, MaximumLength; public IntPtr Buffer; }
        [StructLayout(LayoutKind.Sequential)] public struct ObjectAttributes { public int Length; public IntPtr RootDirectory, ObjectName; public uint Attributes; public IntPtr SecurityDescriptor, SecurityQualityOfService; }
        [StructLayout(LayoutKind.Sequential)] public struct IoStatusBlock { public IntPtr Status, Information; }
        [DllImport("ntdll.dll")] static extern int NtOpenFile(out IntPtr handle, uint access, ref ObjectAttributes attributes, out IoStatusBlock io, uint share, uint options);
        [DllImport("ntdll.dll")] public static extern int NtQueryDirectoryFile(IntPtr handle, IntPtr ev, IntPtr apc, IntPtr context, out IoStatusBlock io, IntPtr buffer, uint length, int infoClass, bool single, IntPtr name, bool restart);
        [DllImport("ntdll.dll")] public static extern int NtClose(IntPtr handle);
        [DllImport("ntdll.dll")] public static extern int NtQueryInformationFile(IntPtr handle, out IoStatusBlock io, IntPtr buffer, uint length, int infoClass);

        // Opens a folder for listing only: by full path (parent zero) or by its name inside an open parent. Below zero means refused.
        public static int OpenFolder(IntPtr parent, string name, out IntPtr handle)
        {
            const uint ListDirectory = 0x1 | 0x80 /* and its own times */, Synchronize = 0x100000, ShareAll = 0x7, DirectoryFile = 0x1, SyncIo = 0x20, BackupIntent = 0x4000, CaseInsensitive = 0x40;
            if (parent == IntPtr.Zero) name = @"\??\" + Long(name).Substring(4);
            var text = Marshal.StringToHGlobalUni(name); var us = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(UnicodeString)));
            try
            {
                Marshal.StructureToPtr(new UnicodeString { Length = (ushort)(name.Length * 2), MaximumLength = (ushort)(name.Length * 2), Buffer = text }, us, false);
                var oa = new ObjectAttributes { Length = Marshal.SizeOf(typeof(ObjectAttributes)), RootDirectory = parent, ObjectName = us, Attributes = CaseInsensitive }; IoStatusBlock io;
                return NtOpenFile(out handle, ListDirectory | Synchronize, ref oa, out io, ShareAll, DirectoryFile | SyncIo | BackupIntent);
            }
            finally { Marshal.FreeHGlobal(us); Marshal.FreeHGlobal(text); }
        }

        // Paths of any length, without changing dots or trailing spaces.
        public static string Long(string path)
        {
            if (path.StartsWith(@"\\?\")) return path;
            if (path.StartsWith(@"\\")) return @"\\?\UNC\" + path.Substring(2);
            return @"\\?\" + path;
        }

        // A microsoft cloud tag is 0x9000x01A; the x nibble carries flags.
        public static bool IsCloudTag(uint tag) { return (tag & 0xFFFF0FFF) == 0x9000001A; }
    }

    public sealed class FastScan
    {
        public Func<DirNode, string, long, uint, bool> KeepFile;   // (dir, name, alloc, attr) => keep the record
        public Func<DirNode, string, bool> SkipDir;                 // (parent, name) => do not go in
        public int Threads = Math.Max(4, Math.Min(12, Environment.ProcessorCount));   // uses about 3 cores in all: Windows itself is the limit
        public CancellationToken Cancel = CancellationToken.None;
        public ThreadPriority Priority = ThreadPriority.Normal;   // never lower: on a busy PC that made the same scan up to 40 times slower

        long _files, _bytes, _dirs;
        int _pending;
        public long FilesSeen { get { return Interlocked.Read(ref _files); } }
        public long BytesSeen { get { return Interlocked.Read(ref _bytes); } }
        public long DirsSeen { get { return Interlocked.Read(ref _dirs); } }

        // An open folder, closed once all its subfolders were opened from it.
        sealed class Held
        {
            readonly IntPtr _handle; int _users;
            public Held(IntPtr handle, int users) { _handle = handle; _users = users; }
            public IntPtr Handle { get { return _handle; } }
            public void Release() { if (Interlocked.Decrement(ref _users) == 0) Native.NtClose(_handle); }
        }

        struct Work { public DirNode Node; public string Path; public Held Parent; }   // Path only for the first folder
        readonly ConcurrentStack<Work> _stack = new ConcurrentStack<Work>();
        readonly SemaphoreSlim _signal = new SemaphoreSlim(0);

        public DirNode Run(string rootPath)
        {
            var root = new DirNode { Name = rootPath.Length <= 3 ? rootPath : rootPath.TrimEnd('\\') };
            _pending = 1;
            _stack.Push(new Work { Node = root, Path = root.Name });
            _signal.Release();
            var workers = new Thread[Threads];
            for (int i = 0; i < workers.Length; i++)
            {
                workers[i] = new Thread(Worker, 512 * 1024) { IsBackground = true, Priority = Priority };
                workers[i].Start();
            }
            foreach (var w in workers) w.Join();
            Cancel.ThrowIfCancellationRequested();
            Rollup(root);
            return root;
        }

        void Worker()
        {
            const int BufferSize = 64 * 1024;
            var buffer = Marshal.AllocHGlobal(BufferSize);
            try
            {
                while (true)
                {
                    _signal.Wait();
                    Work work;
                    if (!_stack.TryPop(out work))
                    {
                        if (Volatile.Read(ref _pending) == 0) { _signal.Release(); return; }
                        continue;
                    }
                    try { if (!Cancel.IsCancellationRequested) ReadDirectory(work, buffer, BufferSize); }
                    catch { work.Node.Flags |= NodeFlags.Denied; }
                    if (work.Parent != null) work.Parent.Release();
                    Interlocked.Increment(ref _dirs);
                    if (Interlocked.Decrement(ref _pending) == 0) { _signal.Release(Threads); return; }
                }
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }

        void ReadDirectory(Work work, IntPtr buffer, int size)
        {
            var node = work.Node; IntPtr h;
            if (Native.OpenFolder(work.Parent == null ? IntPtr.Zero : work.Parent.Handle, work.Parent == null ? work.Path : node.Name, out h) < 0) { node.Flags |= NodeFlags.Denied; return; }
            bool kept = false;
            try
            {
                long alloc = 0, length = 0, newest = 0, touch = 0; int files = 0;
                List<DirNode> dirs = null, inside = null; List<FileRec> keep = null;
                bool first = true; Native.IoStatusBlock io;
                // The parent's list can show an old time for a folder that changed a moment ago, so ask the folder itself.
                if (Native.NtQueryInformationFile(h, out io, buffer, 40, 4) >= 0) { node.Created = Marshal.ReadInt64(buffer, 0); node.Written = Marshal.ReadInt64(buffer, 16); touch = Math.Max(node.Created, node.Written); } // FileBasicInformation
                while (true)
                {
                    int status = Native.NtQueryDirectoryFile(h, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out io, buffer, (uint)size, 2, false, IntPtr.Zero, first); // FileFullDirectoryInformation
                    if (status != 0) { if (status != unchecked((int)0x80000006) && status != unchecked((int)0xC000000F)) node.Flags |= NodeFlags.Denied; break; } // no more files, no such file
                    first = false;
                    if (Cancel.IsCancellationRequested) return;
                    long p = buffer.ToInt64();
                    while (true)
                    {
                        var e = new IntPtr(p);
                        int next = Marshal.ReadInt32(e, 0);
                        uint attr = (uint)Marshal.ReadInt32(e, 56);
                        int nameBytes = Marshal.ReadInt32(e, 60);
                        uint tag = (attr & Native.ReparsePoint) != 0 ? (uint)Marshal.ReadInt32(e, 64) : 0;
                        var name = Marshal.PtrToStringUni(new IntPtr(p + 68), nameBytes / 2);
                        if (name != "." && name != "..")
                        {
                            touch = Math.Max(touch, Math.Max(Marshal.ReadInt64(e, 8), Marshal.ReadInt64(e, 24)));
                            if ((attr & Native.Directory) != 0)
                            {
                                var d = new DirNode { Name = name, Parent = node, Created = Marshal.ReadInt64(e, 8), Written = Marshal.ReadInt64(e, 24) };
                                bool link = (attr & Native.ReparsePoint) != 0 && !Native.IsCloudTag(tag);
                                bool cloudOnly = (attr & Native.RecallOnOpen) != 0;
                                if (link) d.Flags |= NodeFlags.Link;
                                if (cloudOnly) d.Flags |= NodeFlags.CloudOnly;
                                (dirs ?? (dirs = new List<DirNode>())).Add(d);
                                if (!link && !cloudOnly && (SkipDir == null || !SkipDir(node, name))) (inside ?? (inside = new List<DirNode>())).Add(d);
                            }
                            else
                            {
                                long len = Marshal.ReadInt64(e, 40), al = Marshal.ReadInt64(e, 48), written = Marshal.ReadInt64(e, 24);
                                files++; alloc += al; length += len; if (written > newest) newest = written;
                                if (KeepFile != null && KeepFile(node, name, al, attr))
                                    (keep ?? (keep = new List<FileRec>())).Add(new FileRec { Name = name, Dir = node, Alloc = al, Length = len, Created = Marshal.ReadInt64(e, 8), Written = written, Attr = attr });
                            }
                        }
                        if (next == 0) break;
                        p += next;
                    }
                }
                node.OwnAlloc = alloc; node.OwnLength = length; node.OwnFiles = files; node.NewestWrite = newest; node.NewestTouch = touch;
                node.Dirs = dirs; node.Files = keep;
                Interlocked.Add(ref _files, files); Interlocked.Add(ref _bytes, alloc);
                if (inside == null) return;
                var held = new Held(h, inside.Count); kept = true;
                var children = new Work[inside.Count]; for (int i = 0; i < children.Length; i++) children[i] = new Work { Node = inside[i], Parent = held };
                Interlocked.Add(ref _pending, children.Length);
                _stack.PushRange(children);
                _signal.Release(children.Length);
            }
            finally { if (!kept) Native.NtClose(h); }
        }

        // Adds up subtrees without recursion, so very deep folders cannot overflow the stack.
        static void Rollup(DirNode root)
        {
            var order = new List<DirNode>(1 << 16); order.Add(root);
            for (int i = 0; i < order.Count; i++) if (order[i].Dirs != null) order.AddRange(order[i].Dirs);
            for (int i = order.Count - 1; i >= 0; i--)
            {
                var n = order[i];
                n.Alloc += n.OwnAlloc; n.Length += n.OwnLength; n.FileCount += n.OwnFiles;
                if (n.Parent != null)
                {
                    n.Parent.Alloc += n.Alloc; n.Parent.Length += n.Length; n.Parent.FileCount += n.FileCount;
                    n.Parent.DirCount += n.DirCount + 1;
                    if (n.NewestWrite > n.Parent.NewestWrite) n.Parent.NewestWrite = n.NewestWrite;
                    if (n.NewestTouch > n.Parent.NewestTouch) n.Parent.NewestTouch = n.NewestTouch;
                }
            }
        }
    }
}
