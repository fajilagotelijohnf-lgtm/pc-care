// What starts when the owner signs in, and the switch for it. The switch writes exactly what Task Manager and Settings write,
// so both always show the same. Entries are never deleted. Entries for the whole PC are only shown.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Win32;

namespace LaptopCare
{
    public static class Startup
    {
        // ---- the registry behind a small door: tests use a made-up one, so they never change a setting -------------------

        internal interface IValues // paths start with "HKCU\" or "HKLM\"
        {
            string[] Keys(string path);
            string[] Names(string path);
            object Get(string path, string name);               // null when it is not there
            void Set(string path, string name, object value);   // null removes the value; only under HKCU
        }

        internal sealed class WindowsValues : IValues
        {
            static RegistryKey Open(string path)
            {
                using (var hive = RegistryKey.OpenBaseKey(path.StartsWith("HKCU\\") ? RegistryHive.CurrentUser : RegistryHive.LocalMachine, RegistryView.Registry64)) return hive.OpenSubKey(path.Substring(5));
            }
            static V Read<V>(string path, V none, Func<RegistryKey, V> read)
            {
                try { using (var k = Open(path)) return k == null ? none : read(k); }
                catch (Exception e) when (e is System.Security.SecurityException || e is UnauthorizedAccessException || e is IOException) { return none; }
            }
            public string[] Keys(string path) { return Read(path, new string[0], k => k.GetSubKeyNames()); }
            public string[] Names(string path) { return Read(path, new string[0], k => k.GetValueNames()); }
            public object Get(string path, string name) { return Read<object>(path, null, k => k.GetValue(name)); }

            public void Set(string path, string name, object value)
            {
                if (!path.StartsWith("HKCU\\")) throw new InvalidOperationException("Only the owner's own settings are changed here.");
                var before = Get(path, name); Write(path, name, value);
                if (Arrived(path.Substring(5), name, value)) return;
                Write(path, name, before);
                throw new UserError("Windows did not get this change, because PC Care was opened from inside another app. Open it from the Start menu and try again.");
            }

            static void Write(string path, string name, object value)
            {
                using (var k = Registry.CurrentUser.CreateSubKey(path.Substring(5)))
                    if (value == null) k.DeleteValue(name, false); else k.SetValue(name, value, value is int ? RegistryValueKind.DWord : value is long ? RegistryValueKind.QWord : value is byte[] ? RegistryValueKind.Binary : RegistryValueKind.String);
            }

            // A program that was started from inside a Store app writes into a private copy of the registry that Windows never
            // looks at. WMI runs outside of it and sees the real one.
            internal static bool Arrived(string key, string name, object value)
            {
                try
                {
                    string sid; using (var me = WindowsIdentity.GetCurrent()) sid = me.User.Value;
                    var method = value == null ? "EnumValues" : value is int ? "GetDWORDValue" : value is long ? "GetQWORDValue" : value is byte[] ? "GetBinaryValue" : "GetStringValue";
                    using (var c = new ManagementClass(@"\\.\root\default:StdRegProv")) using (var a = c.GetMethodParameters(method))
                    {
                        a["hDefKey"] = 0x80000003u; a["sSubKeyName"] = sid + "\\" + key; if (value != null) a["sValueName"] = name; // HKEY_USERS
                        using (var r = c.InvokeMethod(method, a, null))
                        {
                            if (value == null) return !(r["sNames"] as string[] ?? new string[0]).Contains(name, StringComparer.OrdinalIgnoreCase);
                            if (Convert.ToUInt32(r["ReturnValue"]) != 0) return false;
                            return value is byte[] ? ((byte[])value).SequenceEqual(r["uValue"] as byte[] ?? new byte[0]) : value is string ? (string)value == r["sValue"] as string : value is int ? (uint)(int)value == Convert.ToUInt32(r["uValue"]) : (ulong)(long)value == Convert.ToUInt64(r["uValue"]);
                        }
                    }
                }
                catch (Exception e) when (e is ManagementException || e is COMException || e is UnauthorizedAccessException) { return true; } // WMI does not answer; the value itself was read back fine
            }
        }

        // ---- the list -----------------------------------------------------------------------------------------------

        const string Explorer = @"\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\", AppModel = @"HKCU\Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel";
        const string StoreTasks = AppModel + @"\SystemAppData";

        internal sealed class Item
        {
            public string Id, Name, Publisher, Source, Suggestion, Note, Path, Key, Value; // Key and Value: where Windows keeps the switch
            public bool Enabled, NeedsAdmin, Missing, Fixed;
            public object Json { get { return new { id = Id, name = Name, publisher = Publisher, source = Source, enabled = Enabled, needsAdmin = NeedsAdmin, missing = Missing, suggestion = Suggestion, note = Note, path = Path, canChange = !NeedsAdmin && !Fixed, openSettings = "ms-settings:startupapps" }; } }
        }

        internal static List<Item> Scan(IValues v, string userFolder, string commonFolder)
        {
            var all = new List<Item>();
            Run(v, all, @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", @"HKCU\Software" + Explorer + "Run");
            Run(v, all, @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Run", @"HKLM\SOFTWARE" + Explorer + "Run");
            Run(v, all, @"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run", @"HKLM\SOFTWARE" + Explorer + "Run32");
            Folder(v, all, userFolder, @"HKCU\Software" + Explorer + "StartupFolder");
            Folder(v, all, commonFolder, @"HKLM\SOFTWARE" + Explorer + "StartupFolder");
            Store(v, all);
            return all.OrderByDescending(i => i.Enabled).ThenBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        // On unless the first byte is odd: 02 and 06 are on, 03 and 07 are off, and no value means never switched off.
        static bool IsOn(object approved) { var b = approved as byte[]; return b == null || b.Length == 0 || (b[0] & 1) == 0; }

        static void Run(IValues v, List<Item> all, string key, string approved)
        {
            foreach (var name in v.Names(key))
            {
                var command = v.Get(key, name) as string; if (string.IsNullOrWhiteSpace(command)) continue;
                Classic(all, "Registry", name, name, ProgramOf(command, File.Exists), approved, v);
            }
        }

        static void Folder(IValues v, List<Item> all, string folder, string approved)
        {
            foreach (var e in (string.IsNullOrEmpty(folder) ? null : Disk.List(folder)) ?? new List<Entry>())
            {
                if (e.IsDir || (e.Attr & Native.Hidden) != 0 || e.Name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                var file = Path.Combine(folder, e.Name);
                Classic(all, "Startup Folder", Path.GetFileNameWithoutExtension(e.Name), e.Name, e.Name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) ? TargetOf(file) : file, approved, v);
            }
        }

        static void Classic(List<Item> all, string source, string title, string value, string program, string approved, IValues v)
        {
            bool full = program != null && program.Length > 3 && program[1] == ':', exists = full && File.Exists(program);
            string company = null, product = null, description = null;
            if (exists) try { var f = FileVersionInfo.GetVersionInfo(program); company = Clean(f.CompanyName); product = Clean(f.ProductName); description = Clean(f.FileDescription); } catch (IOException) { }
            var i = new Item { Source = source, Path = full ? program : null, Publisher = company, Key = approved, Value = value, Enabled = IsOn(v.Get(approved, value)), NeedsAdmin = approved.StartsWith("HKLM"), Missing = full && !exists && Directory.Exists(program.Substring(0, 3)) };
            var plain = new[] { description, product }.FirstOrDefault(x => x != null && x.Length <= 40 && !x.EndsWith(".") && !Regex.IsMatch(x, @"update|setup|install|operating system|https?:", RegexOptions.IgnoreCase));
            Describe(i, title + "|" + (program == null ? "" : Path.GetFileName(program)), source == "Startup Folder" ? title : plain ?? title);
            all.Add(i);
        }

        // Startup tasks of Store apps: 0 off, 1 turned off by the owner, 2 on, 3 and 4 decided by a company.
        static void Store(IValues v, List<Item> all)
        {
            ILookup<string, string> packages = null;
            foreach (var family in v.Keys(StoreTasks))
                foreach (var task in v.Keys(StoreTasks + "\\" + family))
                {
                    var key = StoreTasks + "\\" + family + "\\" + task; var state = v.Get(key, "State") as int?; if (state == null) continue;
                    // A full package name is Name_Version_Processor_Resource_Publisher; the family name is Name_Publisher.
                    if (packages == null) packages = v.Keys(AppModel + @"\Repository\Packages").Where(p => p.Split('_').Length == 5).ToLookup(p => p.Split('_')[0] + "_" + p.Split('_')[4], StringComparer.OrdinalIgnoreCase);
                    if (!packages[family].Any()) continue; // uninstalled; Windows does not show it either
                    string publisher, name = StoreName(v, packages[family].ToList(), out publisher);
                    var i = new Item { Source = "Store App", Publisher = publisher, Key = key, Value = "State", Enabled = state == 2 || state == 4, Fixed = state > 2 };
                    Describe(i, family + "|" + task, name); if (i.Fixed) i.Note = "Your organization decides this one.";
                    all.Add(i);
                }
        }

        static string StoreName(IValues v, List<string> packages, out string publisher)
        {
            var main = packages.OrderByDescending(p => p.Split('_')[3].Length == 0).ThenByDescending(p => { Version n; return Version.TryParse(p.Split('_')[1], out n) ? n : new Version(0, 0); }).First(); var parts = main.Split('_');
            publisher = parts[4] == "8wekyb3d8bbwe" || parts[4] == "cw5n1h2txyewy" ? "Microsoft" : null; string name = null;
            foreach (var p in new[] { main }.Concat(packages)) if ((name = v.Get(AppModel + @"\Repository\Packages\" + p, "DisplayName") as string) != null) break;
            var folder = v.Get(AppModel + @"\Repository\Packages\" + main, "PackageRootFolder") as string ?? Path.Combine(Known.ProgramFiles, "WindowsApps", main);
            try
            {
                var properties = XDocument.Load(Path.Combine(folder, "AppxManifest.xml")).Root.Elements().First(e => e.Name.LocalName == "Properties").Elements().ToList();
                var by = properties.Where(e => e.Name.LocalName == "PublisherDisplayName").Select(e => e.Value).FirstOrDefault(); if (publisher == null && by != null && !by.StartsWith("ms-resource:")) publisher = by;
                name = name ?? properties.Where(e => e.Name.LocalName == "DisplayName").Select(e => e.Value).FirstOrDefault();
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is System.Xml.XmlException || e is InvalidOperationException) { }
            if (name != null && name.StartsWith("ms-resource:"))
            {
                var r = name.Substring(12); var full = r.StartsWith("//") ? name : "ms-resource://" + parts[0] + (r.StartsWith("/") ? r : r.Contains("/") ? "/" + r : "/Resources/" + r);
                var sb = new StringBuilder(256); name = SHLoadIndirectString("@{" + main + "?" + full + "}", sb, sb.Capacity, IntPtr.Zero) == 0 ? sb.ToString() : null;
            }
            return string.IsNullOrWhiteSpace(name) ? parts[0].Substring(parts[0].LastIndexOf('.') + 1) : Clean(name);
        }
        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] static extern int SHLoadIndirectString(string source, StringBuilder result, int size, IntPtr reserved);

        // ---- what we say about each ---------------------------------------------------------------------------------

        sealed class Rule
        {
            readonly Regex _match; public readonly string Title, Suggestion, On, Off;
            public Rule(string match, string title, string suggestion, string on, string off = null) { _match = new Regex(match, RegexOptions.IgnoreCase); Title = title; Suggestion = suggestion; On = on; Off = off ?? on; }
            public bool Fits(string text) { return _match.IsMatch(text); }
        }

        const string Opens = "Opens when you sign in. You can also open it yourself when you need it.", Closed = "It stays closed until you open it.", Sync = "Keeps your files in sync with the cloud. Leave it on.", Driver = "Belongs to the graphics driver. Leave it on.", Launcher = "Game launcher. It opens by itself when you start a game.";
        static readonly Rule[] Rules = new[]
        {
            new Rule(@"^SecurityHealth", "Windows Security", "keep", "Shows how your protection is doing. Leave it on."),
            new Rule(@"avast|\bavg|bitdefender|\beset|egui|kaspersky|mcafee|malwarebytes|norton|sophos", null, "keep", "Part of your protection. Leave it on."),
            new Rule(@"RtkAud|RtHDV|Realtek", "Realtek Audio", "keep", "Sound and headphones need it. Leave it on."),
            new Rule(@"WavesSvc|MaxxAudio|Dolby|Nahimic", null, "keep", "Sound and headphones need it. Leave it on."),
            new Rule(@"SynTP|ETDCtrl|\belan|touchpad", null, "keep", "Your touchpad needs it. Leave it on."),
            new Rule(@"^OneDrive", "OneDrive", "keep", Sync, "It is off, so your files sync only after you open OneDrive."),
            new Rule(@"dropbox|GoogleDrive|Google Drive|iCloud|pCloud|MEGAsync", null, "keep", Sync, "It is off, so your files sync only after you open it."),
            new Rule(@"IntelArcSoftware|IntelGraphicsSoftware", "Intel Graphics Software", "keep", Driver),
            new Rule(@"IntelGraphicsExperience", "Intel Graphics Command Center", "keep", "Intel's older graphics panel. It belongs to the graphics driver, so leave it on."),
            new Rule(@"nvidia|nvbackend|NvCpl|igfx|Radeon", null, "keep", Driver),
            new Rule(@"AcerSense|QuickAccess|Quick Access|NitroSense|PredatorSense", null, "keep", "Belongs to this PC: special keys, fans and battery care. Leave it on."),

            new Rule(@"RiotClient", "Riot Client", "off", Launcher),
            new Rule(@"\bsteam\b|EpicGames|\bEA(DM|Desktop|Background)|Ubisoft|Battle\.net|GalaxyClient", null, "off", Launcher),
            new Rule(@"^GoogleChromeAutoLaunch", "Google Chrome", "off", "Opens Chrome in the background when you sign in. Chrome works the same without it.", "Chrome opens when you open it, and works the same."),
            new Rule(@"^MicrosoftEdgeAutoLaunch", "Microsoft Edge", "off", "Opens Edge in the background when you sign in. Edge works the same without it.", "Edge opens when you open it, and works the same."),
            new Rule(@"CCXProcess", "Adobe Creative Cloud Helper", "off", "Shows templates and tips in Adobe apps. The apps work without it."),
            new Rule(@"Wondershare", "Wondershare Helper", "off", "Shows news from Wondershare. Its apps work without it."),

            new Rule(@"SunJavaUpdate|jusched", "Java Update Check", "optional", "Looks for new versions of Java. Java itself works without it."),
            new Rule(@"CrossDevice", "Mobile Devices", "optional", "Connects Windows to your phone. Turn it off if you do not use that.", "Connects Windows to your phone. It is off."),
            new Rule(@"YourPhone", "Phone Link", "optional", "Shows calls and messages from your phone. You can also open it yourself.", Closed),
            new Rule(@"discord|viber|telegram|whatsapp|messenger|skype|slack|zoom|teams|signal", null, "optional", "Messages arrive right after you sign in. Turned off, they arrive once you open it.", "Messages arrive once you open it."),
            new Rule(@"AnyDesk", "AnyDesk", "optional", "Others can reach this PC right after you sign in. Turned off, only after you open AnyDesk.", "Others can reach this PC only after you open AnyDesk."),
            new Rule(@"Focusrite", "Focusrite Notifier", "optional", "Tells you about updates for your Focusrite audio device. The sound works without it."),
            new Rule(@"Creative\.App", "Creative App", "optional", "Settings for your Creative sound device. You can also open it yourself.", Closed),
            new Rule(@"^electron\.app\.Loom|^Loom", "Loom", "optional", "Screen recorder. You can also open it yourself when you record.", Closed),
            new Rule(@"GamingApp", "Xbox", "optional", Opens, Closed),
            new Rule(@"OneNote", "Send To OneNote", "optional", "Small helper for quick notes. OneNote works without it.")
        };

        static void Describe(Item i, string match, string name)
        {
            var r = Rules.FirstOrDefault(x => x.Fits(match));
            i.Name = r != null && r.Title != null ? r.Title : name; i.Suggestion = r == null ? "optional" : r.Suggestion; i.Note = r == null ? (i.Enabled ? Opens : Closed) : i.Enabled ? r.On : r.Off;
            // An installer that sets the same app up again for every person who signs in.
            if (i.Path != null && i.Path.IndexOf(@"\SquirrelMachineInstalls\", StringComparison.OrdinalIgnoreCase) > 0) { i.Suggestion = "off"; i.Note = "Sets " + i.Name + " up again for every person who signs in. " + i.Name + " works without it."; i.Name += " Installer"; }
            if (i.Missing) { i.Suggestion = "off"; i.Note = "The program behind it is no longer on this PC, so this entry does nothing."; }
            using (var sha = SHA1.Create()) i.Id = "s" + BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes((i.Key + "\\" + i.Value).ToLowerInvariant())), 0, 6).Replace("-", "").ToLowerInvariant();
        }

        // Trims, and repairs names whose maker saved them in the wrong text encoding: one accented letter then shows as two odd ones.
        static string Clean(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return null;
            if (s.IndexOf('\u00C3') >= 0) { var fixedText = Encoding.UTF8.GetString(Encoding.GetEncoding(1252).GetBytes(s)); if (fixedText.IndexOf('\uFFFD') < 0) s = fixedText; }
            return s.Trim();
        }

        // The program in a command line. Windows also takes paths with spaces and no quotes, so every possible end is tried.
        internal static string ProgramOf(string command, Func<string, bool> exists)
        {
            var c = Environment.ExpandEnvironmentVariables(command).Trim();
            if (c.StartsWith("\"")) { int end = c.IndexOf('"', 1); c = end > 0 ? c.Substring(1, end - 1) : c.Substring(1); return Plain(c) ? c : null; }
            for (int i = c.IndexOf(' '); ; i = c.IndexOf(' ', i + 1))
            {
                var part = i < 0 ? c : c.Substring(0, i); if (!Plain(part)) break;
                if (exists(part)) return part;
                if (exists(part + ".exe")) return part + ".exe";
                if (i < 0) break;
            }
            var guess = Regex.Match(c, @"^(.+?\.(exe|com|bat|cmd|scr))(\s|$)", RegexOptions.IgnoreCase); c = guess.Success ? guess.Groups[1].Value : c.Split(' ')[0];
            return Plain(c) ? c : null;
        }
        static bool Plain(string path) { return path.IndexOfAny(Path.GetInvalidPathChars()) < 0; }

        [ComImport, Guid("00021401-0000-0000-C000-000000000046")] class ShellLink { }
        [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellLink { void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int size, IntPtr data, uint flags); } // the first method is all we need

        static string TargetOf(string shortcut)
        {
            object link = null;
            try { link = new ShellLink(); ((IPersistFile)link).Load(shortcut, 0); var sb = new StringBuilder(1024); ((IShellLink)link).GetPath(sb, sb.Capacity, IntPtr.Zero, 0); return sb.Length == 0 ? null : Environment.ExpandEnvironmentVariables(sb.ToString()); }
            catch (Exception e) when (e is COMException || e is IOException || e is UnauthorizedAccessException || e is ArgumentException) { return null; }
            finally { if (link != null) Marshal.ReleaseComObject(link); }
        }

        // ---- the switch ---------------------------------------------------------------------------------------------

        // What Windows writes when its own switch is used. The answer is what an undo needs.
        internal static object[] Switch(IValues v, Item i, bool on)
        {
            var writes = new List<KeyValuePair<string, object>>();
            if (i.Source == "Store App")
            {
                writes.Add(new KeyValuePair<string, object>("State", on ? 2 : 1));
                writes.Add(on ? new KeyValuePair<string, object>("UserEnabledStartupOnce", 1) : new KeyValuePair<string, object>("LastDisabledTime", Time.NowMs / 1000));
            }
            else
            {
                var b = new byte[12]; b[0] = 2; var old = v.Get(i.Key, i.Value) as byte[]; if (old != null) Array.Copy(old, b, Math.Min(4, old.Length));
                if (on) b[0] &= 0xFE; else { b[0] |= 1; BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc()).CopyTo(b, 4); } // off, and since when
                writes.Add(new KeyValuePair<string, object>(i.Value, b));
            }
            var before = writes.Select(w => { var x = v.Get(i.Key, w.Key); return (object)new { key = i.Key, name = w.Key, kind = x == null ? "none" : x is int ? "int" : x is long ? "long" : "bytes", value = x is byte[] ? Convert.ToBase64String((byte[])x) : x }; }).ToArray();
            try { foreach (var w in writes) v.Set(i.Key, w.Key, w.Value); }
            catch { try { Restore(v, Undoable(before)); } catch (Exception) { } throw; } // never half a change; the first error is the one to report
            return before;
        }

        internal static void Restore(IValues v, List<Args> before)
        {
            foreach (var x in before)
            {
                var key = x.Str("key", ""); if (!key.StartsWith(@"HKCU\Software" + Explorer) && !key.StartsWith(StoreTasks + "\\")) throw new UserError("This change cannot be undone from here.");
                v.Set(key, x.Str("name"), x.Str("kind") == "none" ? null : x.Str("kind") == "int" ? x.Int("value") : x.Str("kind") == "long" ? x.Long("value") : (object)Convert.FromBase64String(x.Str("value")));
            }
        }

        static readonly object Gate = new object();

        internal static object Set(IValues v, Func<List<Item>> scan, string id, bool on)
        {
            lock (Gate)
            {
                Func<Item> find = () => scan().FirstOrDefault(x => x.Id == id); var i = find();
                if (i == null) throw new UserError("That entry is not there any more. Look at the list again.");
                if (i.NeedsAdmin) throw new UserError("This one is set for the whole PC. You can change it in Windows' own list of startup apps.");
                if (i.Fixed) throw new UserError("Your organization decides this one.");
                if (i.Enabled == on) return new { item = i.Json, historyId = (string)null };
                var before = Switch(v, i, on); var now = find();
                if (now == null || now.Enabled != on) { Restore(v, Undoable(before)); throw new UserError("Windows did not keep the change, so nothing is different."); }
                return new { item = now.Json, historyId = Journal.Add("startup", i.Name + (on ? " Turned On At Startup" : " Turned Off At Startup"), on ? "It opens when you sign in." : "It no longer opens when you sign in. The app itself is still there.", 0, 0, "startup", new { name = i.Name, on = !on, before }) };
            }
        }

        static List<Args> Undoable(object[] before) { return new Args(Json.Parse(Json.Write(new { before }))).List("before"); }

        internal static string Undo(IValues v, Args data) { lock (Gate) Restore(v, data.List("before")); return data.Str("name") + (data.Bool("on") ? " opens at sign-in again." : " no longer opens at sign-in."); }

        internal static List<Item> Scan(IValues v) { return Scan(v, Environment.GetFolderPath(Environment.SpecialFolder.Startup), Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup)); }

        internal static bool RequestedState(Args a)
        {
            if (!(a.Raw.ContainsKey("enabled") && a.Raw["enabled"] is bool)) throw new UserError("Choose on or off.");
            return a.Bool("enabled");
        }

        public static void Register()
        {
            var v = new WindowsValues();
            Rpc.On("startup.list", (a, c) => { var all = Scan(v); return new { items = all.Select(i => i.Json).ToList(), enabledCount = all.Count(i => i.Enabled && !i.Missing) }; });
            Rpc.On("startup.set", (a, c) => { return Set(v, () => Scan(v), a.Str("id"), RequestedState(a)); });
            Journal.OnUndo("startup", (d, c) => Undo(v, d));
        }
    }
}
