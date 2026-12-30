// What is in use right now, so the cleaner can leave it alone. Read-only: nothing here closes or changes a program.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace LaptopCare
{
    // A snapshot of the running programs with their paths and command lines.
    public sealed class Running
    {
        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageNameW(IntPtr h, uint flags, StringBuilder name, ref int size);
        [DllImport("ntdll.dll")] static extern int NtQueryInformationProcess(IntPtr h, int what, IntPtr buffer, int size, out int needed);

        readonly HashSet<string> _names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly List<string> _text = new List<string>();
        readonly HashSet<string> _words = new HashSet<string>(StringComparer.Ordinal);   // every part of those texts, so most questions need one lookup
        static readonly char[] Between = "\\\" ;,'|)=(:\t\r\n".ToCharArray();

        public static Running Now()
        {
            var r = new Running();
            foreach (var p in Process.GetProcesses())
            {
                using (p)
                {
                    r._names.Add(p.ProcessName);
                    var h = OpenProcess(0x1000, false, p.Id); // PROCESS_QUERY_LIMITED_INFORMATION
                    if (h == IntPtr.Zero) continue;
                    try
                    {
                        var sb = new StringBuilder(2048); int n = sb.Capacity;
                        if (QueryFullProcessImageNameW(h, 0, sb, ref n)) r.Add(sb.ToString());
                        r.Add(CommandLine(h));
                    }
                    finally { CloseHandle(h); }
                }
            }
            // Files an installer has asked Windows to put in place at the next restart.
            try
            {
                using (var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager"))
                    foreach (var s in (k == null ? null : k.GetValue("PendingFileRenameOperations") as string[]) ?? new string[0]) r.Add(s);
            }
            catch { }
            return r;
        }

        public static Running Of(IEnumerable<string> names, IEnumerable<string> commandLines) { var r = new Running(); foreach (var n in names) r._names.Add(n); foreach (var c in commandLines) r.Add(c); return r; }

        void Add(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            text = text.ToLowerInvariant().Replace('/', '\\'); _text.Add(text); foreach (var w in text.Split(Between, StringSplitOptions.RemoveEmptyEntries)) _words.Add(w);
        }

        static string CommandLine(IntPtr h)
        {
            int size; NtQueryInformationProcess(h, 60, IntPtr.Zero, 0, out size); // ProcessCommandLineInformation
            if (size <= 0 || size > 1 << 20) return null;
            var b = Marshal.AllocHGlobal(size);
            try
            {
                if (NtQueryInformationProcess(h, 60, b, size, out size) != 0) return null;
                int length = Marshal.ReadInt16(b) & 0xFFFF; var text = Marshal.ReadIntPtr(b, IntPtr.Size);
                return text == IntPtr.Zero ? null : Marshal.PtrToStringUni(text, length / 2);
            }
            finally { Marshal.FreeHGlobal(b); }
        }

        public bool Has(string processName) { return _names.Contains(processName); }

        // True when a running program, or an update waiting for a restart, names this path or something inside it.
        public bool Mentions(string path)
        {
            var p = path.TrimEnd('\\').ToLowerInvariant(); var name = Path.GetFileName(p);
            if (name.IndexOfAny(Between) < 0) { if (!_words.Contains(name)) return false; if (name.Length >= 10) return true; } // the usual case: one lookup
            foreach (var t in _text)
                if (Contains(t, p) || (name.Length >= 10 && Contains(t, name))) return true; // the name alone also catches 8.3 paths such as SAMPLE~1
            return false;
        }

        static bool Contains(string text, string part)
        {
            for (int i = text.IndexOf(part, StringComparison.Ordinal); i >= 0; i = text.IndexOf(part, i + 1, StringComparison.Ordinal))
            {
                int end = i + part.Length;
                if (end == text.Length || "\\\" ;,'|)=".IndexOf(text[end]) >= 0) return true;
            }
            return false;
        }
    }

    // Whether any program has files of a folder open. Asks for each file "may I be the only one?", which Windows refuses at once
    // when somebody else has it, and lets go again right away. Nothing is read or changed.
    public static class InUse
    {
        public static bool Folder(string folder, int depth = 2)
        {
            var files = new List<KeyValuePair<long, string>>(); Collect(folder, depth, files);
            // A running app keeps its index files open; those and the newest ones are enough to know.
            return files.OrderByDescending(f => IndexNames.Contains(Path.GetFileName(f.Value)) ? long.MaxValue : f.Key).Take(24).Any(f => File(f.Value));
        }

        public static bool File(string path)
        {
            using (var h = Native.CreateFileW(Native.Long(path), 0x00010000, 0, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero))
            {
                if (!h.IsInvalid) return false;
                int error = Marshal.GetLastWin32Error(); return error == 32 || error == 33;
            }
        }

        static readonly HashSet<string> IndexNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "index", "data_0", "data_1", "data_2", "data_3", "LOCK", "lockfile" };

        static void Collect(string folder, int depth, List<KeyValuePair<long, string>> files)
        {
            foreach (var e in Disk.List(folder) ?? new List<Entry>())
            {
                if (files.Count > 4000) return;
                if (e.IsLink || e.IsCloud) continue;
                if (!e.IsDir) files.Add(new KeyValuePair<long, string>(e.Written, folder + "\\" + e.Name)); else if (depth > 1) Collect(folder + "\\" + e.Name, depth - 1, files);
            }
        }
    }
}
