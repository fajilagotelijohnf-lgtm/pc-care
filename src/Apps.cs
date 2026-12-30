// Installed apps: what is on the PC, how much space it takes, when it was last used, and what removed apps left behind.
// Only reads. An app is only ever removed by its own uninstaller or by Windows Settings, which are opened for the owner.
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using Microsoft.Win32;

namespace LaptopCare
{
    public static class Apps
    {
        static bool Same(string a, string b) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
        static string Up(string path) { int cut = path.LastIndexOf('\\'); return cut < 0 ? "" : path.Substring(0, cut); }
        static string NameOf(string path) { return path.Substring(path.LastIndexOf('\\') + 1); }
        static string Stem(string path) { var n = NameOf(path); int dot = n.LastIndexOf('.'); return dot <= 0 ? n : n.Substring(0, dot); }
        static string Key(string text) { return new string((text ?? "").ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray()); }

        // ---- what Windows knows about apps --------------------------------------------------------------------------

        internal sealed class Listed   // one entry of the uninstall list in the registry
        {
            public string Key, Name, Publisher, Version, Location, Uninstall, Icon, Date; public long EstimateKb;
            public bool Msi, Hidden, Fixed;   // Hidden: an update or a part of another app; Fixed: its maker does not allow removing it
        }
        internal sealed class Package { public string FullName, Family, Name, Title, Publisher, Version, Folder; public bool Visible; public long? InstalledAt; }
        internal sealed class Use { public string What; public long At; }
        internal sealed class Link { public string Name, Target; }   // a shortcut and the program behind it

        // Read once per request. Tests make their own.
        internal sealed class Facts
        {
            public List<Listed> Entries = new List<Listed>(); public List<Package> Packages = new List<Package>(); public List<Use> Uses = new List<Use>();
            public List<Link> Links = new List<Link>();         // shortcuts whose program still exists
            public List<string> Running = new List<string>();   // full paths of the programs that run now
            public List<string> Starts = new List<string>();    // programs behind services and startup entries, as far as they still exist
            public List<string> Ran = new List<string>();       // programs that were started on this PC some day, whether they still exist or not
        }

        internal static Func<List<Listed>> Entries = ReadEntries;
        internal static Func<bool, Facts> Read = deep =>
        {
            var f = new Facts(); var work = new List<Action> { () => f.Entries = Entries(), () => f.Packages = ReadPackages(), () => f.Uses = ReadUses(), () => f.Links = ReadLinks(), () => f.Running = ReadRunning() };
            if (deep) { work.Add(() => f.Starts = ReadStarts()); work.Add(() => f.Ran = ReadRan()); }
            Task.WaitAll(work.Select(w => Task.Run(() => { try { w(); } catch (Exception e) { Log.Error("apps", e); } })).ToArray());
            return f;
        };

        internal static Action<string, string, string> Start = (exe, arguments, folder) => { using (Process.Start(new ProcessStartInfo(exe, arguments) { UseShellExecute = true, WorkingDirectory = folder ?? "" })) { } }; // through the shell, so Windows can ask for permission itself

        static List<Listed> ReadEntries()
        {
            var list = new List<Listed>();
            foreach (var place in new[] { new { Hive = RegistryHive.LocalMachine, View = RegistryView.Registry64 }, new { Hive = RegistryHive.LocalMachine, View = RegistryView.Registry32 }, new { Hive = RegistryHive.CurrentUser, View = RegistryView.Default } })
                try
                {
                    using (var hive = RegistryKey.OpenBaseKey(place.Hive, place.View)) using (var root = hive.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall"))
                        foreach (var name in root == null ? new string[0] : root.GetSubKeyNames())
                            using (var k = root.OpenSubKey(name))
                            {
                                if (k == null) continue;
                                Func<string, string> text = v => { var s = k.GetValue(v) as string; return string.IsNullOrWhiteSpace(s) ? null : s.Trim(); };
                                Func<string, long> number = v => { try { return Convert.ToInt64(k.GetValue(v) ?? 0); } catch { return 0; } };
                                list.Add(new Listed
                                {
                                    Key = place.Hive + "\\" + place.View + "\\" + name, Name = text("DisplayName"), Publisher = text("Publisher"), Version = text("DisplayVersion"), Location = text("InstallLocation"), Uninstall = text("UninstallString"),
                                    Icon = text("DisplayIcon"), Date = text("InstallDate"), EstimateKb = number("EstimatedSize"), Msi = number("WindowsInstaller") == 1, Fixed = number("NoRemove") == 1,
                                    Hidden = number("SystemComponent") == 1 || text("ParentKeyName") != null || Regex.IsMatch(text("ReleaseType") ?? "", "update|hotfix|service pack", RegexOptions.IgnoreCase)
                                });
                            }
                }
                catch (Exception e) { Log.Error("apps uninstall list", e); }
            return list;
        }

        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] static extern int SHLoadIndirectString(string source, StringBuilder output, int size, IntPtr reserved);
        static string Resource(string reference) { var sb = new StringBuilder(512); return SHLoadIndirectString(reference, sb, sb.Capacity, IntPtr.Zero) == 0 && sb.Length > 0 ? sb.ToString() : null; }

        // Full name -> folder and title of every Store app package Windows has set up for this user, old versions included.
        static List<KeyValuePair<string, string[]>> Registered()
        {
            var list = new List<KeyValuePair<string, string[]>>();
            using (var root = Registry.CurrentUser.OpenSubKey(@"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages"))
                foreach (var name in root == null ? new string[0] : root.GetSubKeyNames())
                    using (var k = root.OpenSubKey(name)) { var folder = k == null ? null : k.GetValue("PackageRootFolder") as string; if (!string.IsNullOrEmpty(folder)) list.Add(new KeyValuePair<string, string[]>(name, new[] { folder.TrimEnd('\\'), k.GetValue("DisplayName") as string })); }
            return list;
        }

        internal static IEnumerable<string> StoreFolders() { return Registered().Select(r => r.Value[0]).Distinct(StringComparer.OrdinalIgnoreCase).ToList(); }

        // The names of the packages that are installed right now, straight from Windows. Null when it does not answer.
        static HashSet<string> CurrentPackages()
        {
            try
            {
                var type = Type.GetType("Windows.Management.Deployment.PackageManager, Windows.Management.Deployment, ContentType=WindowsRuntime"); if (type == null) return null;
                var find = type.GetMethods().First(m => m.Name == "FindPackagesForUser" && m.GetParameters().Length == 1); var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in (IEnumerable)find.Invoke(Activator.CreateInstance(type), new object[] { "" })) { var id = p.GetType().GetProperty("Id").GetValue(p); names.Add((string)id.GetType().GetProperty("FullName").GetValue(id)); }
                return names.Count == 0 ? null : names;
            }
            catch (Exception e) { Log.Error("apps store list", e); return null; }
        }

        static List<Package> ReadPackages()
        {
            var ask = Task.Run(() => CurrentPackages()); var registered = Registered(); var current = ask.Wait(3000) ? ask.Result : null; // the first question after a restart can take Windows many seconds
            var list = new ConcurrentBag<Package>();
            Parallel.ForEach(registered.Where(r => (current == null || current.Contains(r.Key)) && !Guard.Inside(r.Value[0], Explorer.At.Windows)), new ParallelOptions { MaxDegreeOfParallelism = 4 }, r =>
            {
                var parts = r.Key.Split('_'); if (parts.Length != 5 || !Disk.Exists(r.Value[0] + @"\AppxManifest.xml")) return;
                var p = new Package { FullName = r.Key, Name = parts[0], Version = parts[1], Family = parts[0] + "_" + parts[4], Folder = r.Value[0] };
                try { if (ReadManifest(p, r.Value[1])) list.Add(p); } catch (Exception e) when (e is IOException || e is XmlException || e is UnauthorizedAccessException) { }
            });
            return list.GroupBy(p => p.Family, StringComparer.OrdinalIgnoreCase).Select(g => g.OrderByDescending(p => { Version v; return Version.TryParse(p.Version, out v) ? v : new Version(); }).First()).ToList();
        }

        // False for frameworks and language packs, which are not apps.
        internal static bool ReadManifest(Package p, string registeredTitle)
        {
            XDocument x; using (var r = XmlReader.Create(p.Folder + @"\AppxManifest.xml", new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null })) x = XDocument.Load(r);
            Func<XElement, string, IEnumerable<XElement>> inside = (e, name) => e.Descendants().Where(d => d.Name.LocalName == name);
            var properties = inside(x.Root, "Properties").FirstOrDefault(); if (properties == null) return false;
            Func<string, string> property = name => inside(properties, name).Select(e => e.Value.Trim()).FirstOrDefault(v => v.Length > 0);
            if (Same(property("Framework"), "true") || Same(property("ResourcePackage"), "true")) return false;
            var looks = inside(x.Root, "VisualElements").Where(e => !Same((string)e.Attribute("AppListEntry"), "none")).ToList(); p.Visible = looks.Count > 0;
            // Start and Windows Settings show the name of the app, not of its package: "Calculator", not "Windows Calculator".
            p.Title = (looks.Count == 1 ? Readable(p, (string)looks[0].Attribute("DisplayName")) : null) ?? Readable(p, property("DisplayName")) ?? (registeredTitle != null && registeredTitle.StartsWith("@") ? Resource(registeredTitle) : null) ?? looks.Select(e => Readable(p, (string)e.Attribute("DisplayName"))).FirstOrDefault(t => t != null) ?? p.Name.Split('.').Last();
            p.Publisher = Readable(p, property("PublisherDisplayName"));
            try { p.InstalledAt = Time.Ms(new DirectoryInfo(p.Folder).CreationTimeUtc); } catch (IOException) { }
            return true;
        }

        // Most Store apps keep their name in their own language files and only point at it: ms-resource:AppName, ms-resource:Texts/AppName, ms-resource://Package/Texts/AppName.
        static string Readable(Package p, string text)
        {
            const string mark = "ms-resource:"; if (text == null || !text.StartsWith(mark, StringComparison.OrdinalIgnoreCase)) return text;
            var rest = text.Substring(mark.Length); var own = "//" + p.Name;
            var places = rest.StartsWith("///") ? new[] { own + rest.Substring(2) } : rest.StartsWith("//") ? new[] { rest } : rest.StartsWith("/") ? new[] { own + rest } : new[] { own + "/Resources/" + rest, own + "/" + rest };
            return places.Select(x => Resource("@{" + p.FullName + "?" + mark + x + "}")).FirstOrDefault(t => t != null);
        }

        static readonly Dictionary<string, Func<string>> KnownFolders = new Dictionary<string, Func<string>>(StringComparer.OrdinalIgnoreCase)
        {
            { "{6D809377-6AF0-444B-8957-A3773F02200E}", () => Explorer.At.ProgramFiles }, { "{7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E}", () => Explorer.At.ProgramFilesX86 }, { "{F38BF404-1D43-42F2-9305-67DE0B28FC23}", () => Explorer.At.Windows },
            { "{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}", () => Explorer.At.Windows + @"\System32" }, { "{D65231B0-B2F1-4857-A4CE-A8E7C6EA7D27}", () => Explorer.At.Windows + @"\SysWOW64" }
        };

        // Windows remembers for the Start menu which programs and shortcuts were opened, and when (names in ROT13).
        static List<Use> ReadUses()
        {
            var list = new List<Use>();
            foreach (var group in new[] { "{CEBFF5CD-ACE2-4F4F-9178-9926F41749EA}", "{F4E57C4B-2036-45F0-A9AB-443BCFE33D9F}" })
                using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist\" + group + @"\Count"))
                    foreach (var name in k == null ? new string[0] : k.GetValueNames()) { var u = ReadUse(name, k.GetValue(name) as byte[]); if (u != null) list.Add(u); }
            return list;
        }

        internal static Use ReadUse(string name, byte[] data)
        {
            if (data == null || data.Length != 72) return null; var at = Time.FromFileTime(BitConverter.ToInt64(data, 60)); if (at == null) return null; // only looked at, never started
            var what = new string(name.Select(c => c >= 'a' && c <= 'z' ? (char)((c - 'a' + 13) % 26 + 'a') : c >= 'A' && c <= 'Z' ? (char)((c - 'A' + 13) % 26 + 'A') : c).ToArray());
            Func<string> folder; if (what.Length > 38 && KnownFolders.TryGetValue(what.Substring(0, 38), out folder)) what = folder() + what.Substring(38);
            return new Use { What = what, At = at.Value };
        }

        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageNameW(IntPtr h, uint flags, StringBuilder name, ref int size);

        static List<string> ReadRunning()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in Process.GetProcesses())
                using (p)
                {
                    var h = OpenProcess(0x1000, false, p.Id); if (h == IntPtr.Zero) continue; // PROCESS_QUERY_LIMITED_INFORMATION
                    try { var sb = new StringBuilder(2048); int n = sb.Capacity; if (QueryFullProcessImageNameW(h, 0, sb, ref n)) set.Add(sb.ToString()); } finally { CloseHandle(h); }
                }
            return set.ToList();
        }

        static List<string> ReadStarts()
        {
            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Action<string> add = command => { string rest; var exe = Program(command, out rest); if (exe != null && Disk.Exists(exe)) found.Add(exe); };
            using (var services = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services"))
                foreach (var name in services == null ? new string[0] : services.GetSubKeyNames()) try { using (var k = services.OpenSubKey(name)) if (k != null) add(k.GetValue("ImagePath") as string); } catch (System.Security.SecurityException) { }
            foreach (var hive in new[] { Registry.LocalMachine, Registry.CurrentUser }) foreach (var path in new[] { @"Software\Microsoft\Windows\CurrentVersion\Run", @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run" })
                using (var k = hive.OpenSubKey(path)) foreach (var name in k == null ? new string[0] : k.GetValueNames()) add(k.GetValue(name) as string);
            return found.ToList();
        }

        static List<Link> ReadLinks()
        {
            var files = new List<string>();
            foreach (var place in new[] { Environment.SpecialFolder.CommonPrograms, Environment.SpecialFolder.Programs }.Select(Environment.GetFolderPath).Where(p => p.Length > 0 && Disk.Exists(p)))
                new FastScan { Threads = 2, KeepFile = (d, n, a, t) => { if (n.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) lock (files) files.Add(d.FullPath + "\\" + n); return false; } }.Run(place);
            foreach (var place in new[] { Environment.SpecialFolder.CommonDesktopDirectory, Environment.SpecialFolder.DesktopDirectory }.Select(Environment.GetFolderPath).Where(p => p.Length > 0))
                files.AddRange((Disk.List(place) ?? new List<Entry>()).Where(e => !e.IsDir && e.Name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)).Select(e => place + "\\" + e.Name));
            // A shortcut file holds the path of its program as plain text.
            return files.AsParallel().AsOrdered().WithDegreeOfParallelism(4).Select(f => new Link { Name = Stem(f), Target = Duplicates.UsesOf(f).FirstOrDefault(t => t.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && Disk.Exists(t)) }).Where(l => l.Target != null).ToList();
        }

        static List<string> ReadRan()
        {
            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Classes\Local Settings\Software\Microsoft\Windows\Shell\MuiCache"))
                foreach (var name in k == null ? new string[0] : k.GetValueNames()) { var m = Regex.Match(name, @"^(.+\.exe)\.(FriendlyAppName|ApplicationCompany)$", RegexOptions.IgnoreCase); if (m.Success) found.Add(m.Groups[1].Value); }
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows NT\CurrentVersion\AppCompatFlags\Compatibility Assistant\Store"))
                foreach (var name in k == null ? new string[0] : k.GetValueNames()) if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) found.Add(name);
            return found.Where(p => p.Length > 3 && p[1] == ':').ToList();
        }

        // ---- commands -----------------------------------------------------------------------------------------------

        // The program in a command line: quoted, or the first part that is an existing .exe (paths with spaces are often not quoted).
        internal static string Program(string command, out string arguments)
        {
            arguments = ""; if (string.IsNullOrWhiteSpace(command)) return null;
            var text = Environment.ExpandEnvironmentVariables(command).Trim(); if (text.StartsWith(@"\??\")) text = text.Substring(4); if (text.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase)) text = Known.Windows + text.Substring(11);
            if (text[0] == '"')
            {
                int end = text.IndexOf('"', 1); if (end < 0) return null; arguments = text.Substring(end + 1).Trim(); text = text.Substring(1, end - 1);
                return IsLocalProgram(text) ? text : null;
            }
            string first = null;
            for (int at = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase); at >= 0; at = text.IndexOf(".exe", at + 4, StringComparison.OrdinalIgnoreCase))
            {
                if (at + 4 < text.Length && text[at + 4] != ' ') continue; var exe = text.Substring(0, at + 4); if (!IsLocalProgram(exe)) return null;
                if (first == null) { first = exe; arguments = text.Substring(at + 4).Trim(); }
                if (Disk.Exists(exe)) { arguments = text.Substring(at + 4).Trim(); return exe; }
            }
            return first;
        }

        static bool IsLocalProgram(string path) { return path.Length > 7 && char.IsLetter(path[0]) && path[1] == ':' && path[2] == '\\' && path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && path.IndexOfAny(new[] { '"', '<', '>', '|', '*', '?', '/' }) < 0; }

        internal sealed class Command { public string Exe, Arguments, Folder; }   // Exe null: open Windows Settings instead

        static readonly Regex Silent = new Regex(@"(^|\s)[/-]{1,2}(s|silent|verysilent|q[a-z0-9]?|quiet|passive|unattended|force-uninstall|y|yes|noui)([\s=:+!-]|$)", RegexOptions.IgnoreCase);

        // True for uninstallers that are known to ask: the ones installer kits put beside an app, browsers, Office, and programs that
        // are started without any order and so only open their window. Others begin to remove at once, like those of OneDrive, Python and Discord.
        static bool AsksFirst(string exe, string arguments)
        {
            if (Silent.IsMatch(arguments) || Guard.Inside(exe, Known.Windows)) return false; var name = NameOf(exe);
            return arguments.Length == 0 || name.StartsWith("unins", StringComparison.OrdinalIgnoreCase) || Same(name, "OfficeClickToRun.exe") || arguments.IndexOf("--uninstall-app-id=", StringComparison.OrdinalIgnoreCase) >= 0
                || (Same(name, "setup.exe") && Regex.IsMatch(exe, @"\\InstallShield Installation Information\\|\\Application\\[\d.]+\\Installer\\", RegexOptions.IgnoreCase));
        }

        // How to open the uninstaller so that it asks the owner itself. When that is not certain, the way goes through Windows
        // Settings, where the owner presses Uninstall.
        internal static Command UninstallerOf(Listed e)
        {
            var msi = Regex.Match(e.Uninstall ?? "", @"^""?([a-z]:\\windows\\(system32|syswow64)\\)?msiexec(\.exe)?""?\s+/(?:i|x|uninstall|package)\s*(\{[0-9a-f-]{36}\})", RegexOptions.IgnoreCase);
            if (msi.Success) return new Command { Exe = Path.Combine(Known.Windows, @"System32\msiexec.exe"), Arguments = "/X" + msi.Groups[4].Value }; // asks "Are you sure"; the /I that some apps write down may only repair them
            string arguments; var exe = Program(e.Uninstall, out arguments);
            return exe != null && Disk.Exists(exe) && AsksFirst(exe, arguments) ? new Command { Exe = exe, Arguments = arguments, Folder = Up(exe) } : new Command();
        }

        // ---- the list -----------------------------------------------------------------------------------------------

        sealed class App
        {
            public string Id, Name, Publisher, Version, Kind, Folder, Exe, Family, Note, Key; public bool CanUninstall, Own; public long Estimate; public long? InstalledAt, LastUsedAt;
            public App Host;             // the app whose folder this one shares; Own: its own uninstaller can be opened from here
            public bool Alone = true;    // the folder is its own
        }

        static readonly object Gate = new object();
        static List<App> _apps; static long _appsAt;
        static readonly ConcurrentDictionary<string, long> Sizes = new ConcurrentDictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        static string IdOf(string prefix, string key) { using (var sha = new SHA256Cng()) return prefix + BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(key.ToLowerInvariant())), 0, 6).Replace("-", "").ToLowerInvariant(); }

        static string Plain(string path) { if (path == null) return null; path = Environment.ExpandEnvironmentVariables(path).Trim(' ', '"').Replace('/', '\\').TrimEnd('\\'); return path.Length > 3 && path[1] == ':' ? path : null; }
        static string IconFile(Listed e) { return e.Icon == null ? null : Plain(Regex.Replace(e.Icon.Trim(), @",\s*-?\d+$", "")); }

        // Folders that hold the programs of many makers. Never the folder of one app.
        static IEnumerable<string> Shelves()
        {
            var at = Explorer.At; var data = Path.GetDirectoryName(at.Local);
            return new[] { at.ProgramFiles, at.ProgramFilesX86, at.Local + @"\Programs", at.Local + @"\Packages", at.Local, at.Roaming, data + @"\LocalLow", at.ProgramData, at.ProgramFiles + @"\Common Files", at.ProgramFilesX86 + @"\Common Files", at.ProgramFiles + @"\WindowsApps", data, at.Home, at.Root.TrimEnd('\\') };
        }

        static bool IsAppFolder(string path)
        {
            if (path == null || Guard.Inside(path, Explorer.At.Windows) || Same(path, Explorer.At.Windows) || Shelves().Any(s => Same(s, path) || Guard.Inside(s, path)) || Explorer.At.Personal.Any(p => Same(p, path) || Guard.Inside(p, path))) return false;
            if (Regex.IsMatch(path, @"\\(Package Cache|InstallShield Installation Information|Uninstall Information|Common Files|NVIDIA Corporation\\Installer2)(\\|$)", RegexOptions.IgnoreCase)) return false;
            var a = Disk.GetFileAttributesW(Native.Long(path)); return a != 0xFFFFFFFF && (a & Native.Directory) != 0;
        }

        // Where an app lives: what its installer wrote down, or else the place of its icon, its uninstaller or its shortcut.
        static string FolderOf(Listed e, string name, List<Link> links)
        {
            var place = Plain(e.Location); string rest; var key = Key(name);
            if (IsAppFolder(place)) { var own = (Disk.List(place) ?? new List<Entry>()).FirstOrDefault(d => d.IsDir && Key(d.Name) == key).Name; return own == null ? place : place + "\\" + own; } // some makers only write down their shared folder
            foreach (var file in new[] { IconFile(e), Program(e.Uninstall, out rest) }.Concat(links.Where(l => Key(l.Name) == key).Select(l => l.Target)))
            {
                if (file == null) continue; var folder = Up(file); while (Regex.IsMatch(NameOf(folder), @"^(bin|app|application|cef|current|uninstall|uninst|x64|win64|64bit|32bit|[\d.]+)$", RegexOptions.IgnoreCase)) folder = Up(folder);
                if (IsAppFolder(folder)) return folder;
            }
            return null;
        }

        // An entry whose program, folder and icon are all gone: the app was removed, only its line in the list stayed.
        internal static bool IsOrphan(Listed e)
        {
            if (e.Msi) return false; string rest;
            var paths = new[] { Program(e.Uninstall, out rest), Plain(e.Location), IconFile(e) }.Where(p => p != null && !Guard.Inside(p, Known.Windows)).ToList();
            return paths.Count > 0 && !paths.Any(Disk.Exists);
        }

        static bool IsShown(Listed e) { return e.Name != null && !e.Hidden && !Regex.IsMatch(e.Name, @"\bKB\d{6,}\b") && (e.Uninstall ?? "").IndexOf("sdbinst", StringComparison.OrdinalIgnoreCase) < 0; }

        static readonly Regex Runtime = new Regex(@"redistributable|\.net (runtime|host|sdk|core|desktop)|asp\.net|windows desktop runtime|webview2|directx|vulkan run ?time", RegexOptions.IgnoreCase);
        static readonly Regex Driver = new Regex(@"\bdrivers?\b|chipset|management engine|serial io|realtek|physx|hd audio|frameview|touchpad|thunderbolt|^intel\(r\)", RegexOptions.IgnoreCase);
        static readonly Regex CoreStore = new Regex(@"^(Microsoft\.(WindowsStore|StorePurchaseApp|DesktopAppInstaller|SecHealthUI|Windows\..*)|MicrosoftWindows\..*)$", RegexOptions.IgnoreCase);

        static List<App> Build(Facts f)
        {
            var apps = new List<App>();
            foreach (var e in f.Entries.Where(e => IsShown(e) && !IsOrphan(e)))
            {
                var icon = IconFile(e); var name = ShortName(e); bool program = icon != null && icon.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !Regex.IsMatch(Stem(icon), "unins|setup|install|update", RegexOptions.IgnoreCase);
                var note = Runtime.IsMatch(e.Name) ? "Other Apps Need This" : Driver.IsMatch(e.Name) ? "Part Of A Driver" : e.Fixed ? "Its Maker Does Not Allow Removing It" : null;
                apps.Add(new App
                {
                    Id = IdOf("a", e.Key), Key = e.Key, Kind = "Desktop", Name = name, Publisher = e.Publisher == null ? null : Regex.Replace(e.Publisher.Replace('\\', ' '), @"^(©|\(c\)|copyright)?\s*\d{4}\s*(-\s*\d{4})?\s+", "", RegexOptions.IgnoreCase), Version = e.Version, Folder = FolderOf(e, name, f.Links), Exe = program ? icon : null,
                    Note = note, CanUninstall = note == null && (e.Uninstall != null || e.Msi), Own = UninstallerOf(e).Exe != null, Estimate = Math.Max(0, e.EstimateKb) * 1024, InstalledAt = ReadDate(e.Date)
                });
            }
            // Some apps register twice, once for the bundle and once for what is inside. Keep the newer one.
            apps = apps.GroupBy(a => Key(a.Name) + "|" + Key(a.Publisher)).Select(g => g.OrderByDescending(a => VersionOf(a.Version)).First()).ToList();
            foreach (var p in f.Packages.Where(p => p.Visible))
            {
                bool core = CoreStore.IsMatch(p.Name);
                apps.Add(new App { Id = IdOf("s", p.Family), Key = p.Family, Kind = "Store", Name = p.Title, Publisher = p.Publisher, Version = p.Version, Folder = p.Folder, Family = p.Family, CanUninstall = !core, Note = core ? "Part Of Windows" : null, InstalledAt = p.InstalledAt });
            }
            // A folder that several apps share belongs to the one it is named after, if there is one.
            foreach (var a in apps.Where(a => a.Folder != null))
            {
                var others = apps.Where(b => b != a && b.Folder != null && (Same(a.Folder, b.Folder) || Guard.Inside(b.Folder, a.Folder))).ToList(); if (others.Count == 0) continue;
                Func<App, bool> named = b => Same(a.Folder, b.Folder) && Key(b.Name).StartsWith(Key(NameOf(a.Folder)));
                a.Alone = named(a) && !others.Any(named); if (!a.Alone) a.Host = others.FirstOrDefault(b => named(b) && !named(a));
            }
            var uses = f.Uses.Where(u => !Regex.IsMatch(Stem(u.What), "unins|setup|install|updat", RegexOptions.IgnoreCase)).ToList(); var targets = f.Links.GroupBy(l => Key(l.Name)).ToDictionary(g => g.Key, g => g.First().Target);
            foreach (var a in apps) a.LastUsedAt = LastUse(a, uses, targets);
            return apps;
        }

        // "Loom 0.384.0" is "Loom", "WinRAR 7.13 (64-bit)" is "WinRAR 7.13": version and language are of no use in a name.
        static string ShortName(Listed e)
        {
            var name = e.Name; if (!Runtime.IsMatch(name)) name = Regex.Replace(name, @"\s*(\((x64|x86|64-bit|32-bit|user|(x64|x86) [a-z]{2}-[a-z]{2})\)|- [a-z]{2}-[a-z]{2})$", "", RegexOptions.IgnoreCase);
            // Only a whole version number after a space or dash: the 23 in "Audition 2023" belongs to the name.
            if (e.Version != null && e.Version.Contains(".") && name.EndsWith(e.Version, StringComparison.OrdinalIgnoreCase)) name = Regex.Replace(name, @"[\s\-_(]+(v(ersion)?\.?\s*)?" + Regex.Escape(e.Version) + "$", "", RegexOptions.IgnoreCase);
            return name.Length < 2 ? e.Name : name;
        }

        static Version VersionOf(string text) { Version v; var m = Regex.Match(text ?? "", @"\d+(\.\d+){1,3}"); return m.Success && Version.TryParse(m.Value, out v) ? v : new Version(0, 0); }

        // Installers write the date in different ways: 20251121, 12/17/2025.
        internal static long? ReadDate(string text)
        {
            DateTime d; if (text == null || !DateTime.TryParseExact(text, new[] { "yyyyMMdd", "M/d/yyyy", "yyyy-MM-dd", "yyyy/MM/dd" }, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out d)) return null;
            return d.Year < 2000 || d > DateTime.Now.AddDays(1) ? (long?)null : Time.Ms(d);
        }

        static long? LastUse(App a, List<Use> uses, Dictionary<string, string> targets)
        {
            long best = 0; var name = Key(a.Name); Func<string, bool> inside = path => (a.Exe != null && Same(path, a.Exe)) || (a.Alone && a.Folder != null && Guard.Inside(path, a.Folder));
            foreach (var u in uses)
            {
                if (u.At <= best) continue; bool mine; string target;
                if (a.Kind == "Store") mine = Same(FamilyOf(u.What), a.Family);
                else if (u.What.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) { var link = Key(Stem(u.What)); mine = targets.TryGetValue(link, out target) && a.Folder != null ? inside(target) : Fits(name, link); }
                else mine = inside(u.What) || (u.What.StartsWith("Microsoft.Office.", StringComparison.OrdinalIgnoreCase) && name.StartsWith("microsoftoffice")); // Word, PowerPoint and Excel use a name of their own here
                if (mine) best = u.At;
            }
            return best == 0 ? (long?)null : best;
        }

        // Store apps appear as Family!App, or with the path of one of their versions.
        static string FamilyOf(string what)
        {
            int mark = what.IndexOf('!'); if (mark > 0) return what.Substring(0, mark);
            var m = Regex.Match(what, @"\\WindowsApps\\([^\\_]+)_[^\\]*_([a-z0-9]{13})\\", RegexOptions.IgnoreCase); return m.Success ? m.Groups[1].Value + "_" + m.Groups[2].Value : null;
        }

        static bool Fits(string a, string b) { return a.Length > 0 && (a == b || (Math.Min(a.Length, b.Length) >= 5 && (a.StartsWith(b) || b.StartsWith(a)))); }

        // Measures app folders on the side. Whatever is not ready in time keeps the number its installer wrote down, until the next request.
        static Task _measuring;
        static bool Measuring { get { var m = _measuring; return m != null && !m.IsCompleted; } }

        static void Measure(List<App> apps, int waitMs)
        {
            lock (Gate) if (!Measuring)
            {
                var queue = new ConcurrentQueue<string>(apps.Where(a => a.Folder != null && a.Alone && !Sizes.ContainsKey(a.Folder) && Explorer.Measured(a.Folder) == null).OrderBy(a => a.Estimate > 0).ThenByDescending(a => a.Estimate).Select(a => a.Folder).Distinct(StringComparer.OrdinalIgnoreCase));
                _measuring = queue.IsEmpty ? null : Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Factory.StartNew(() =>
                {
                    string folder; while (queue.TryDequeue(out folder)) try { Sizes[folder] = Explorer.SizeOf(folder, CancellationToken.None); } catch (Exception e) { Log.Error("apps size", e); }
                }, TaskCreationOptions.LongRunning)));
            }
            var work = _measuring; if (work != null) work.Wait(Math.Max(0, waitMs));
        }

        // Bytes on the drive, and whether they were measured or come from the installer. Null when nobody knows.
        static KeyValuePair<long?, bool> SizeOf(App a)
        {
            if (a.Folder != null && a.Alone) { var tree = Explorer.Measured(a.Folder); if (tree != null) return new KeyValuePair<long?, bool>(tree, true); long own; if (Sizes.TryGetValue(a.Folder, out own)) return new KeyValuePair<long?, bool>(own, true); }
            return new KeyValuePair<long?, bool>(a.Estimate > 0 && a.Host == null ? a.Estimate : (long?)null, false); // what shares another app's folder is already counted there
        }

        static object List(Args a)
        {
            var watch = Stopwatch.StartNew(); List<App> apps; lock (Gate) apps = _apps != null && !a.Bool("fresh") && Time.NowMs - _appsAt < 600000 ? _apps : null; List<string> running;
            if (apps == null)
            {
                var facts = Read(false); apps = Build(facts); running = facts.Running; if (a.Bool("fresh") && !Measuring) Sizes.Clear();
                Measure(apps, 3500 - (int)watch.ElapsedMilliseconds); lock (Gate) { _apps = apps; _appsAt = Time.NowMs; }
            }
            else running = ReadRunning();
            var rows = apps.Select(x =>
            {
                var size = SizeOf(x); bool on = running.Any(r => (x.Exe != null && Same(r, x.Exe)) || (x.Alone && x.Folder != null && Guard.Inside(r, x.Folder)));
                return new
                {
                    id = x.Id, name = x.Name, publisher = x.Publisher, version = x.Version, sizeBytes = size.Key, sizeMeasured = size.Value, installedAt = x.InstalledAt, lastUsedAt = x.LastUsedAt,
                    kind = x.Kind, canUninstall = x.CanUninstall, uninstallIn = !x.CanUninstall ? null : x.Own ? "app" : "windows", running = on, note = x.Note ?? (x.Host != null ? "Part Of " + x.Host.Name : null)
                };
            }).OrderByDescending(x => x.sizeBytes ?? 0).ThenBy(x => x.name, StringComparer.CurrentCultureIgnoreCase).ToList();
            return new { apps = rows, totalBytes = rows.Sum(x => x.sizeBytes ?? 0), measuring = Measuring };
        }

        static object Uninstall(Args a)
        {
            App app; lock (Gate) app = _apps == null ? null : _apps.FirstOrDefault(x => x.Id == a.Str("id")); if (app == null) throw new UserError("This list is out of date. Open it again first.");
            if (!app.CanUninstall) throw new UserError(app.Name + " cannot be removed from here.");
            var command = new Command();
            if (app.Kind == "Desktop")
            {
                var entry = Entries().FirstOrDefault(e => e.Key == app.Key); if (entry == null || IsOrphan(entry)) throw new UserError(app.Name + " is no longer installed.");
                command = UninstallerOf(entry);
            }
            try { if (command.Exe != null) Start(command.Exe, command.Arguments, command.Folder); else Start("ms-settings:appsfeatures", "", null); }
            catch (Win32Exception e) { if (e.NativeErrorCode == 1223) throw new UserError("Windows permission was not given. Nothing was changed."); throw new UserError("The uninstaller of " + app.Name + " could not be opened."); }
            Journal.Add("uninstall", (command.Exe != null ? "Opened The Uninstaller Of " : "Opened Installed Apps For ") + app.Name, command.Exe != null ? "PC Care only opened it. Whether the app was removed was decided there." : "Opened Installed Apps in Windows Settings.");
            return new { message = command.Exe != null ? "The uninstaller of " + app.Name + " is open. Follow its steps there." : "Find " + app.Name + " in the list, then choose Uninstall." };
        }

        // ---- folders of removed apps --------------------------------------------------------------------------------

        // Makers that share folders between programs, Windows' own folders, and everything this app must never touch: browsers with
        // the owner's passwords and history, security programs, VPNs, cloud drives, AI sessions, and Filmora's folder with finished videos.
        static readonly string[] Never =
        {
            "microsoft", "windows", "packages", "packagecache", "programs", "publishers", "temp", "comms", "connecteddevices", "crashdumps", "d3dscache", "virtualstore", "isolatedstorage", "placeholder", "usoshared", "usoprivate", "softwaredistribution", "regid", "ssh", "desktop", "documents", "startmenu", "templates", "oem",
            "nvidia", "intel", "amd", "realtek", "acer", "clevo", "qualcomm", "mediatek", "dell", "lenovo", "asus", "hewlett", "canon", "epson", "brother", "logitech", "creative", "adobe", "apple", "oracle", "sun", "java", "python", "pip", "npm", "node", "nuget", "yarn", "pnpm", "deno", "docker", "git", "vscode", "code", "jetbrains", "android", "gradle", "cef", "electron", "fontconfig",
            "google", "chrom", "mozilla", "firefox", "brave", "opera", "vivaldi", "edge", "torbrowser", "arc", "duckduckgo", "waterfox", "librewolf", "yandex",
            "mcafee", "norton", "symantec", "avast", "avg", "avira", "kaspersky", "eset", "bitdefender", "malwarebytes", "sophos", "trendmicro", "webroot", "defender", "1password", "bitwarden", "lastpass", "dashlane", "keepass",
            "tunnelbear", "polarbear", "windscribe", "nordvpn", "expressvpn", "protonvpn", "proton", "surfshark", "openvpn", "wireguard", "cisco", "fortinet", "forticlient", "globalprotect", "paloalto", "zscaler", "tailscale", "cloudflare", "hotspotshield", "cyberghost", "vpn",
            "dropbox", "onedrive", "googledrive", "box", "mega", "icloud", "nextcloud", "claude", "anthropic", "openai", "codex", "chatgpt", "gemini", "copilot", "ollama", "antigravity", "cursor", "wondershare", "filmora", "laptopcare"
        };

        static readonly HashSet<string> Generic = new HashSet<string> { "setup", "update", "updater", "launcher", "helper", "service", "services", "program", "files", "application", "applications", "software", "technology", "technologies", "corporation", "company", "group", "team", "inc", "ltd", "games", "studio", "studios", "media", "client", "common", "tools", "system", "data", "user", "users", "roaming", "local", "resources", "current", "version", "with", "from", "windows", "microsoft", "uninstall" };

        // The name itself and its telling words.
        static IEnumerable<string> Words(string text)
        {
            if (string.IsNullOrEmpty(text)) yield break; yield return Key(text);
            foreach (var w in Regex.Split(text.ToLowerInvariant(), @"[^\p{L}\p{Nd}]+")) if (w.Length >= 4 && !Generic.Contains(w)) yield return w;
        }

        // The folder right below a shelf that a program sits in, or null.
        static string Top(string path)
        {
            foreach (var shelf in Shelves()) if (Guard.Inside(path, shelf)) { var rest = path.Substring(shelf.TrimEnd('\\').Length + 1); int cut = rest.IndexOf('\\'); return cut <= 0 ? null : shelf.TrimEnd('\\') + "\\" + rest.Substring(0, cut); }
            return null;
        }

        // The names of everything that is here now.
        static HashSet<string> Present(Facts f)
        {
            var set = new HashSet<string>(); Action<string> name = text => set.UnionWith(Words(text)); string rest;
            Action<string> program = path => { if (path == null) return; var top = Top(path); if (top != null) name(NameOf(top)); foreach (var part in (top == null ? "" : path.Substring(top.Length)).Split('\\')) if (part.Length > 0) name(part.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? Stem(part) : part); };
            foreach (var e in f.Entries.Where(e => !IsOrphan(e))) { name(e.Name); name(e.Publisher); program(Plain(e.Location) == null ? null : Plain(e.Location) + "\\"); program(IconFile(e)); program(Program(e.Uninstall, out rest)); }
            foreach (var p in f.Packages) { name(p.Name); name(p.Title); name(p.Publisher); }
            foreach (var p in f.Running.Concat(f.Starts).Concat(f.Links.Select(l => l.Target))) program(p);
            foreach (var shelf in new[] { Explorer.At.ProgramFiles, Explorer.At.ProgramFilesX86, Explorer.At.Local + @"\Programs" }) foreach (var d in Disk.List(shelf) ?? new List<Entry>()) if (d.IsDir) name(d.Name);
            set.RemoveWhere(w => w.Length < 3); return set;
        }

        // Programs that were on this PC and are gone: name -> how to call it. Only when nothing that runs is left in their folder.
        static Dictionary<string, string> Gone(Facts f, CancellationToken cancel)
        {
            var map = new Dictionary<string, string>(); var alive = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase); string rest; var windowsApps = Explorer.At.ProgramFiles + @"\WindowsApps";
            Action<string> add = path =>
            {
                if (path == null || Disk.Exists(path) || Guard.Inside(path, Explorer.At.Windows) || Guard.Inside(path, Explorer.At.Temp) || Guard.Inside(path, windowsApps) || Explorer.At.Personal.Any(p => Guard.Inside(path, p))) return; // an installer that was thrown away is not a removed app
                var top = Top(path); if (top == null) return; bool has;
                if (!alive.TryGetValue(top, out has)) alive[top] = has = Disk.Exists(top) && HasPrograms(top, cancel);
                if (has) return; var inner = path.Substring(top.Length + 1); int cut = inner.IndexOf('\\');
                foreach (var name in new[] { NameOf(top), cut > 0 ? inner.Substring(0, cut) : null }) if (name != null && Key(name).Length >= 4 && !Generic.Contains(Key(name)) && !map.ContainsKey(Key(name))) map[Key(name)] = name;
            };
            foreach (var e in f.Entries.Where(e => e.Name != null && IsOrphan(e))) { add(Program(e.Uninstall, out rest)); if (!map.ContainsKey(Key(e.Name)) && Key(e.Name).Length >= 4) map[Key(e.Name)] = e.Name; }
            foreach (var p in f.Ran.Concat(f.Uses.Select(u => u.What).Where(w => w.Length > 3 && w[1] == ':' && w.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)))) add(p);
            return map;
        }

        static bool HasPrograms(string folder, CancellationToken cancel)
        {
            using (var enough = CancellationTokenSource.CreateLinkedTokenSource(cancel))
                try { return Unreadable(new FastScan { Threads = 4, Cancel = enough.Token, KeepFile = (d, name, alloc, attr) => { if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) enough.Cancel(); return false; } }.Run(folder)); }
                catch (OperationCanceledException) { cancel.ThrowIfCancellationRequested(); return true; } // one is enough
        }

        static bool Unreadable(DirNode n) { return (n.Flags & NodeFlags.Denied) != 0 || (n.Dirs != null && n.Dirs.Any(Unreadable)); }

        static object Leftovers(RpcContext ctx)
        {
            var f = Read(true); var present = Present(f); var gone = Gone(f, ctx.Cancel); var items = new List<KeyValuePair<long, object>>(); var at = Explorer.At;
            foreach (var place in new[] { at.Local, at.Roaming, Path.GetDirectoryName(at.Local) + @"\LocalLow", at.ProgramData })
                foreach (var e in Disk.List(place) ?? new List<Entry>())
                {
                    ctx.Cancel.ThrowIfCancellationRequested(); if (!e.IsDir || e.IsLink || e.IsCloud || (e.Attr & (Native.Hidden | Native.SystemAttr)) != 0) continue;
                    var path = place + "\\" + e.Name; bool updater = Regex.IsMatch(e.Name, "[-_ .]updater?$", RegexOptions.IgnoreCase); var name = updater ? Regex.Replace(e.Name, "[-_ .]updater?$", "", RegexOptions.IgnoreCase) : e.Name;
                    if (Regex.IsMatch(name, @"^(com|org|net|io)\.[^.]+\..+")) name = name.Substring(name.LastIndexOf('.') + 1); // com.maker.product
                    var key = Key(name); if (key.Length < 3 || Never.Any(n => key.StartsWith(n)) || present.Any(p => Near(p, key))) continue;
                    var evidence = gone.Where(g => Near(g.Key, key)).OrderByDescending(g => g.Key == key).ThenBy(g => g.Key.Length).Select(g => g.Value).FirstOrDefault(); if (evidence == null && !updater) continue; // nothing says it belonged to a removed app
                    if (f.Running.Any(r => Guard.Inside(r, path))) continue;

                    var n = Inspect(path, ctx.Cancel); if (n == null || n.Alloc < 1 << 20) continue;
                    double days = (DateTime.UtcNow - DateTime.FromFileTimeUtc(Math.Max(n.NewestTouch, n.NewestWrite))).TotalDays;
                    // Fresh changes mean that something still uses it. A program that is proven gone may have written here until the day it was removed.
                    if (days < (evidence == null ? 30 : 7)) continue;
                    var since = DateTime.FromFileTimeUtc(Math.Max(n.NewestTouch, n.NewestWrite)).ToLocalTime().ToString("MMM d, yyyy", CultureInfo.InvariantCulture);
                    items.Add(new KeyValuePair<long, object>(n.Alloc, new
                    {
                        id = IdOf("l", path), name = e.Name, path, bytes = n.Alloc, files = n.FileCount, modifiedAt = Time.FromFileTime(n.NewestWrite), confidence = days >= 30 && evidence != null ? "high" : "medium", blocked = Guard.WhyProtected(path),
                        reason = (evidence ?? name) + " is no longer installed. Nothing here has changed since " + since + "."
                    }));
                }
            return new { items = items.OrderByDescending(i => i.Key).Select(i => i.Value).ToList() };
        }

        static bool Near(string a, string b) { return a == b || (Math.Min(a.Length, b.Length) >= 4 && (a.StartsWith(b) || b.StartsWith(a))); }

        // Measures a folder, or returns null when it may hold something of the owner, cannot be read completely, or is a project.
        static DirNode Inspect(string folder, CancellationToken cancel)
        {
            int mine = 0;
            var root = new FastScan
            {
                Threads = 4, Cancel = cancel,
                KeepFile = (dir, name, alloc, attr) =>
                {
                    var type = Explorer.TypeOf(name, alloc); var ending = Path.HasExtension(name) ? name.Substring(name.LastIndexOf('.')).ToLowerInvariant() : "";
                    bool own = (attr & Native.CloudMask) != 0 || type == Explorer.Videos || (type == Explorer.Pictures && alloc >= 100 << 10) || (type == Explorer.Music && alloc >= 1 << 20) // apps bring small pictures and sounds of their own
                        || (type == Explorer.Documents && !(ending == ".txt" && Regex.IsMatch(name, "licen[cs]e|notice|readme|credits|eula|legal|third|copying|version|install|change|log", RegexOptions.IgnoreCase)))
                        || Regex.IsMatch(name, @"^(package\.json|pyvenv\.cfg|requirements\.txt|.*\.(sln|csproj|prproj|aep|veg|vmix|sesx|wfp|drp|kdenlive|sav|save|pst|kdbx))$", RegexOptions.IgnoreCase) || Regex.IsMatch(dir.Name, "^(saves?|saved ?games?|savegames?|projects?|recordings?|exports?)$", RegexOptions.IgnoreCase);
                    if (own && !InExtension(dir)) Interlocked.Increment(ref mine); return false;
                }
            }.Run(folder);
            return mine > 0 || Unreadable(root) ? null : root;
        }

        // Inside a browser extension, such as the ones that apps with a built-in browser download. Nothing in there is the owner's.
        static bool InExtension(DirNode d) { for (; d.Parent != null; d = d.Parent) if (Regex.IsMatch(d.Name, "^[a-p]{32}$") && Same(d.Parent.Name, "Extensions")) return true; return false; }

        public static void Register()
        {
            Rpc.On("apps.list", (a, c) => List(a));
            Rpc.On("apps.uninstall", (a, c) => Uninstall(a));
            Rpc.On("apps.leftovers", (a, c) => Leftovers(c));
        }
    }
}
