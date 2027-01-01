// Shared plumbing: app paths, JSON, the request table the window talks to, settings, and the history journal with undo.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace LaptopCare
{
    // A problem worth telling the user about in plain words. Its message is shown as it is.
    public sealed class UserError : Exception { public UserError(string message) : base(message) { } }

    public static class AppInfo
    {
        public const string Name = "PC Care";
        public const string Version = "1.0.2";
        public static string ExeDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
        static string _dataDir;
        // %LOCALAPPDATA%\Laptop Care unless a test (or LAPTOPCARE_DATA) points somewhere else.
        public static string DataDir
        {
            get
            {
                if (_dataDir == null)
                {
                    var env = Environment.GetEnvironmentVariable("LAPTOPCARE_DATA");
                    _dataDir = !string.IsNullOrEmpty(env) ? env : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Laptop Care");
                    Directory.CreateDirectory(_dataDir);
                }
                return _dataDir;
            }
            set { _dataDir = value; Directory.CreateDirectory(value); }
        }
    }

    public static class Known
    {
        public static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        public static readonly string Local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        public static readonly string Roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        public static readonly string LocalLow = Path.Combine(Path.GetDirectoryName(Local), "LocalLow");
        public static readonly string ProgramData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        public static readonly string ProgramFiles = Environment.GetEnvironmentVariable("ProgramW6432") ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        public static readonly string ProgramFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        public static readonly string Windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        public static readonly string SystemDrive = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        public static readonly string Temp = LongName(Path.GetTempPath()).TrimEnd('\\');
        public static readonly string Desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        public static readonly string Documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        public static readonly string Pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        public static readonly string Videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        public static readonly string Music = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
        public static readonly string Downloads = FindDownloads();
        public static string[] Personal { get { return new[] { Desktop, Documents, Downloads, Pictures, Videos, Music }.Where(x => !string.IsNullOrEmpty(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(); } }

        static string FindDownloads()
        {
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders"))
                {
                    var v = k == null ? null : k.GetValue("{374DE290-123F-4565-9164-39C4925E467B}") as string;
                    if (!string.IsNullOrEmpty(v)) return Environment.ExpandEnvironmentVariables(v).TrimEnd('\\');
                }
            }
            catch { }
            return Path.Combine(Home, "Downloads");
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        static extern int GetLongPathNameW(string shortPath, StringBuilder longPath, int size);
        // %TEMP% can be an 8.3 name such as C:\Users\SAMPLE~1\... ; every comparison needs the real name.
        public static string LongName(string path)
        {
            var sb = new StringBuilder(1024);
            var n = GetLongPathNameW(path, sb, sb.Capacity);
            return n > 0 && n < sb.Capacity ? sb.ToString() : path;
        }
    }

    public static class Time
    {
        static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        public static long Ms(DateTime t) { return (long)(t.ToUniversalTime() - Epoch).TotalMilliseconds; }
        public static long? Ms(DateTime? t) { return t == null ? (long?)null : Ms(t.Value); }
        public static long NowMs { get { return Ms(DateTime.UtcNow); } }
        public static long? FromFileTime(long ft) { return ft <= 0 ? (long?)null : Ms(DateTime.FromFileTimeUtc(ft)); }
        public static DateTime FromMs(long ms) { return Epoch.AddMilliseconds(ms); }
    }

    public static class Json
    {
        static JavaScriptSerializer New() { return new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 64 }; }
        // Anonymous objects, dictionaries and lists. Send times as Time.Ms numbers, never as DateTime.
        public static string Write(object value) { return New().Serialize(value); }
        public static Dictionary<string, object> Parse(string text) { return New().DeserializeObject(text) as Dictionary<string, object> ?? new Dictionary<string, object>(); }
        public static object ParseAny(string text) { return New().DeserializeObject(text); }

        // Write to a temporary file first, so a crash or power loss never leaves half a file.
        public static void Save(string path, object value)
        {
            var tmp = path + ".new";
            File.WriteAllText(tmp, Write(value), new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path);
        }
        public static Args Load(string path)
        {
            try { return File.Exists(path) ? new Args(Parse(File.ReadAllText(path, Encoding.UTF8))) : null; } catch { return null; }
        }
    }

    // Read-only view over a parsed JSON object.
    public sealed class Args
    {
        public readonly Dictionary<string, object> Raw;
        public Args(Dictionary<string, object> raw) { Raw = raw ?? new Dictionary<string, object>(); }
        object Get(string n) { object v; return Raw.TryGetValue(n, out v) ? v : null; }
        public bool Has(string n) { return Get(n) != null; }
        public string Str(string n, string def = null) { var v = Get(n); return v == null ? def : Convert.ToString(v, CultureInfo.InvariantCulture); }
        public long Long(string n, long def = 0) { var v = Get(n); try { return v == null ? def : Convert.ToInt64(v, CultureInfo.InvariantCulture); } catch { return def; } }
        public int Int(string n, int def = 0) { return (int)Math.Max(int.MinValue, Math.Min(int.MaxValue, Long(n, def))); }
        public double Num(string n, double def = 0) { var v = Get(n); try { return v == null ? def : Convert.ToDouble(v, CultureInfo.InvariantCulture); } catch { return def; } }
        public bool Bool(string n, bool def = false) { var v = Get(n); return v is bool ? (bool)v : def; }
        public Args Obj(string n) { return new Args(Get(n) as Dictionary<string, object>); }
        public List<string> Strings(string n) { var a = Get(n) as IEnumerable; return a == null || a is string ? new List<string>() : a.Cast<object>().Where(x => x != null).Select(x => Convert.ToString(x, CultureInfo.InvariantCulture)).ToList(); }
        public List<Args> List(string n) { var a = Get(n) as IEnumerable; return a == null || a is string ? new List<Args>() : a.Cast<object>().OfType<Dictionary<string, object>>().Select(x => new Args(x)).ToList(); }
    }

    public sealed class RpcContext
    {
        public Action<string, object> Emit = (name, data) => { };   // events to the window, for example progress
        public CancellationToken Cancel = CancellationToken.None;
    }

    // The table of everything the window may ask for. Handlers run on background threads.
    public static class Rpc
    {
        static readonly Dictionary<string, Func<Args, RpcContext, object>> Handlers = new Dictionary<string, Func<Args, RpcContext, object>>(StringComparer.Ordinal);
        public static void On(string method, Func<Args, RpcContext, object> handler) { Handlers.Add(method, handler); }
        public static IEnumerable<string> Methods { get { return Handlers.Keys; } }
        public static object Invoke(string method, Args args, RpcContext ctx)
        {
            Func<Args, RpcContext, object> h;
            if (!Handlers.TryGetValue(method, out h)) throw new UserError("This action is not available: " + method);
            return h(args ?? new Args(null), ctx ?? new RpcContext());
        }
        public static bool Has(string method) { return Handlers.ContainsKey(method); }
        // Lets one module use another's answer without depending on its code. Null when that module is missing or failed.
        public static Args Ask(string method, object args = null, RpcContext ctx = null)
        {
            if (!Has(method)) return null;
            try { return new Args(Json.Parse(Json.Write(Invoke(method, args == null ? null : new Args(Json.Parse(Json.Write(args))), ctx)))); }
            catch (OperationCanceledException) { throw; }
            catch (Exception e) { Log.Error("ask " + method, e); return null; }
        }
    }

    public static class Log
    {
        static readonly object Gate = new object();
        public static void Write(string area, string message)
        {
            try
            {
                lock (Gate)
                {
                    var path = Path.Combine(AppInfo.DataDir, "app.log");
                    var info = new FileInfo(path);
                    if (info.Exists && info.Length > 2 * 1048576) { File.Copy(path, path + ".old", true); File.Delete(path); }
                    File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  " + area + "  " + message + Environment.NewLine);
                }
            }
            catch { }
        }
        public static void Error(string area, Exception e) { Write(area, "ERROR " + e.GetType().Name + ": " + e.Message + " | " + (e.StackTrace ?? "").Replace(Environment.NewLine, " ")); }
    }

    public static class Settings
    {
        static readonly object Gate = new object();
        static Dictionary<string, object> _values;
        static string FilePath { get { return Path.Combine(AppInfo.DataDir, "settings.json"); } }
        static Dictionary<string, object> Values { get { if (_values == null) { var a = Json.Load(FilePath); _values = a == null ? new Dictionary<string, object>() : a.Raw; } return _values; } }
        public static Args All { get { lock (Gate) return new Args(new Dictionary<string, object>(Values)); } }
        public static void Set(string name, object value) { lock (Gate) { Values[name] = value; Json.Save(FilePath, Values); } }
        public static void Reset() { lock (Gate) _values = null; }
    }

    // One line of JSON per thing the app changed. Undo handlers are registered by the module that made the change.
    public static class Journal
    {
        static readonly object Gate = new object();
        static readonly Dictionary<string, Func<Args, RpcContext, string>> UndoHandlers = new Dictionary<string, Func<Args, RpcContext, string>>();
        static string FilePath { get { return Path.Combine(AppInfo.DataDir, "history.jsonl"); } }

        // kind: clean, recycle, organize, optimize, startup, battery, uninstall, admin
        // undoType + undoData: what a later undo needs; leave null when it cannot be undone.
        public static string Add(string kind, string title, string detail, long bytes = 0, int count = 0, string undoType = null, object undoData = null)
        {
            var id = DateTime.Now.ToString("yyyyMMdd-HHmmss-") + Guid.NewGuid().ToString("N").Substring(0, 6);
            Append(new Dictionary<string, object> { { "id", id }, { "at", Time.NowMs }, { "kind", kind }, { "title", title }, { "detail", detail }, { "bytes", bytes }, { "count", count }, { "undoType", undoType }, { "undoData", undoData } });
            return id;
        }

        // Written through to the drive, and always on a line of its own, even after a line that was cut off when the laptop lost power.
        static void Append(object line)
        {
            var b = new UTF8Encoding(false).GetBytes(Json.Write(line) + "\n");
            lock (Gate) using (var f = new FileStream(FilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read))
            {
                if (f.Length > 0) { f.Seek(-1, SeekOrigin.End); if (f.ReadByte() != '\n') f.WriteByte((byte)'\n'); }
                f.Write(b, 0, b.Length); f.Flush(true);
            }
        }

        public static List<Args> Entries()
        {
            var list = new List<Args>(); var undone = new Dictionary<string, Args>();
            string[] lines; lock (Gate) lines = File.Exists(FilePath) ? File.ReadAllLines(FilePath, Encoding.UTF8) : new string[0];
            foreach (var line in lines)
            {
                if (line.Trim().Length == 0) continue;
                Args a; try { a = new Args(Json.Parse(line)); } catch { continue; }
                if (a.Has("undoOf")) undone[a.Str("undoOf")] = a; else if (a.Has("id")) list.Add(a);
            }
            foreach (var a in list) { Args u; if (undone.TryGetValue(a.Str("id"), out u)) { a.Raw["undoneAt"] = u.Long("at"); a.Raw["undoNote"] = u.Str("note"); } }
            list.Reverse();
            return list;
        }

        // The handler returns a short sentence about the result, or throws a UserError when nothing could be undone.
        public static void OnUndo(string undoType, Func<Args, RpcContext, string> handler) { UndoHandlers[undoType] = handler; }

        public static string Undo(string id, RpcContext ctx)
        {
            var e = Entries().FirstOrDefault(x => x.Str("id") == id);
            if (e == null) throw new UserError("That entry is no longer in the history.");
            if (e.Has("undoneAt")) throw new UserError("This was already undone.");
            Func<Args, RpcContext, string> h;
            if (e.Str("undoType") == null || !UndoHandlers.TryGetValue(e.Str("undoType"), out h)) throw new UserError("This change cannot be undone from here.");
            var note = h(e.Obj("undoData"), ctx);
            Append(new Dictionary<string, object> { { "undoOf", id }, { "at", Time.NowMs }, { "note", note } });
            return note;
        }

        public static void Register()
        {
            Rpc.On("history.list", (a, c) => new
            {
                entries = Entries().Take(a.Int("limit", 300)).Select(e => new
                {
                    id = e.Str("id"), at = e.Long("at"), kind = e.Str("kind"), title = e.Str("title"), detail = e.Str("detail"),
                    bytes = e.Long("bytes"), count = e.Int("count"), canUndo = e.Str("undoType") != null && !e.Has("undoneAt"),
                    undoneAt = e.Has("undoneAt") ? (long?)e.Long("undoneAt") : null, undoNote = e.Str("undoNote")
                }).ToList()
            });
            Rpc.On("history.undo", (a, c) => new { note = Undo(a.Str("id"), c) });
        }
    }

    public static class Text
    {
        public static string Size(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            double v = bytes / 1024.0; var units = new[] { "KB", "MB", "GB", "TB" }; int i = 0;
            while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
            return v.ToString(v >= 100 ? "0" : v >= 10 ? "0.0" : "0.00", CultureInfo.InvariantCulture) + " " + units[i];
        }
    }
}
