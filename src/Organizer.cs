// File Organizer, in two halves.
//  - Moving: Organizer.Apply runs a list of moves that can always be undone, also after a crash or a power cut. A move is one
//    Windows rename on the same drive, so nothing is copied, overwritten or deleted. The whole list is on disk before the first
//    move, and every step is written down before it happens.
//  - Looking: Organizer.Scan reads names only and suggests a better place for loose files. It learns from the folders that
//    exist now and never depends on what they are called.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace LaptopCare
{
    public sealed class Move { public string From, To; public bool IsFolder, ExactTarget; internal Func<string> Verify; }

    public sealed class MoveResult
    {
        public sealed class NewName { public string path; public string name; }
        public int moved; public long bytes; public string historyId;
        public bool stopped;                                            // cancelled, or stopped by an error, before the end of the list
        public List<Skip> skipped = new List<Skip>();
        public List<NewName> renamed = new List<NewName>();             // got a number added, because a different file has that name there
        public List<Skip> warnings = new List<Skip>();                  // only from Preview: can be moved, but a shortcut would stop working
    }

    public static partial class Organizer
    {
        // The folders this may work in. Tests point them at a sandbox.
        public sealed class Places
        {
            public string Desktop = Known.Desktop, Documents = Known.Documents, Downloads = Known.Downloads, Pictures = Known.Pictures, Videos = Known.Videos, Music = Known.Music;
            public string Owner = Environment.UserName + " " + NameOf(Known.Home);
            public string[] ShortcutFolders =
            {
                Known.Desktop, Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), Environment.GetFolderPath(Environment.SpecialFolder.StartMenu),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), Path.Combine(Known.Roaming, @"Microsoft\Internet Explorer\Quick Launch")
            };
            public Func<List<string>> SessionFolders = ReadSessionFolders;
            public string[] All { get { return new[] { Desktop, Documents, Downloads, Pictures, Videos, Music }.Where(x => !string.IsNullOrEmpty(x)).Select(x => x.TrimEnd('\\')).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(); } }
        }
        public static Places Where = new Places();

        public const int LongestPath = 240;      // room to spare below the 260 that many programs can open
        static string Folder { get { return Path.Combine(AppInfo.DataDir, "organizer"); } }

        public static void Register()
        {
            SavedPlan.Bind();
            Rpc.On("organizer.scan", (a, c) => Scan(c));
            Rpc.On("organizer.apply", (a, c) => ApplyChosen(a.Strings("ids"), c));
            Journal.OnUndo("organize", (a, c) => UndoFromHistory(a.Str("batch"), c));
        }

        // ---- Moving --------------------------------------------------------------------------------------------------

        // Runs the moves in the given order. One that cannot be done is skipped with a reason and the rest go on.
        public static MoveResult Apply(List<Move> moves, string title, RpcContext ctx)
        {
            Need(moves); ctx = ctx ?? new RpcContext();
            using (OneAtATime())
            {
                FinishInterrupted();
                var result = new MoveResult(); var say = new Progress(ctx, moves.Count);
                using (var batch = Batch.Create(title, moves))
                {
                    var checks = new Checks(ctx.Cancel, true); int i = 0; string stop = null;
                    for (; i < moves.Count && stop == null; i++)
                    {
                        string why = null; int before = result.moved;
                        say.At(i, moves[i].From);
                        try { ctx.Cancel.ThrowIfCancellationRequested(); why = MoveOne(batch, moves[i], checks, result); }
                        catch (OperationCanceledException) { stop = why = "Stopped Before This One"; }
                        catch (Exception e) { Log.Error("organizer", e); stop = "Stopped After An Error"; if (result.moved == before) why = "Could Not Be Moved"; }
                        if (why != null) {
                            result.skipped.Add(new Skip { path = moves[i].From, reason = why });
                            if (moves[i].Verify != null && stop == null) stop = "Stopped To Protect The Saved Plan";
                        }
                    }
                    for (; i < moves.Count; i++) result.skipped.Add(new Skip { path = moves[i].From, reason = stop });
                    result.stopped = stop != null;
                    result.historyId = batch.Close(result.moved, result.bytes, result.skipped.Count, false);
                }
                say.At(moves.Count, "", true);
                if (result.moved == 0) ctx.Cancel.ThrowIfCancellationRequested();
                return result;
            }
        }

        // What Apply would do right now, without touching anything: for looking over a long list first.
        public static MoveResult Preview(List<Move> moves, RpcContext ctx)
        {
            Need(moves); ctx = ctx ?? new RpcContext();
            var result = new MoveResult(); var checks = new Checks(ctx.Cancel, true, true); var say = new Progress(ctx, moves.Count); List<string> names; var pointedTo = ReadShortcuts(out names, ctx.Cancel);
            for (int i = 0; i < moves.Count; i++)
            {
                ctx.Cancel.ThrowIfCancellationRequested(); say.At(i, moves[i].From);
                Ready r; int error; var why = checks.Refuse(moves[i], true, out r);
                if (why == null && (error = Probe(r.From, r.Info.IsDir, 1)) != 0) why = Explain(error, r.Info.IsDir);
                if (why != null) { result.skipped.Add(new Skip { path = moves[i].From, reason = why }); if (moves[i].IsFolder) checks.FolderStayed(moves[i].To); continue; }
                if (checks.Warning != null) result.warnings.Add(new Skip { path = moves[i].From, reason = checks.Warning });
                checks.Imagine(moves[i].From, r); result.moved++; result.bytes += r.Bytes;
                if (r.Numbered) result.renamed.Add(new MoveResult.NewName { path = moves[i].From, name = NameOf(r.To) });
                if (pointedTo.Any(p => Same(p, r.From) || (r.Info.IsDir && Guard.Inside(p, r.From)))) result.warnings.Add(new Skip { path = moves[i].From, reason = "A Shortcut Points To It" });
            }
            return result;
        }

        static void Need(List<Move> moves)
        {
            if (moves == null || moves.Count == 0) throw new UserError("There is nothing to move.");
            if (moves.Any(m => m == null || m.From == null || m.To == null)) throw new ArgumentException("A move needs From and To.");
        }

        // Null when it was moved, otherwise the reason it stayed.
        static string MoveOne(Batch batch, Move m, Checks checks, MoveResult result)
        {
            int first = batch.Steps.Count;
            for (int attempt = 1; ; attempt++)
            {
                Ready r; int error; var why = checks.Refuse(m, true, out r);
                if (why == null && m.Verify != null) why = m.Verify();
                if (why == null && (error = Probe(r.From, m.IsFolder, 4)) != 0) why = Explain(error, m.IsFolder);
                if (why == null) foreach (var folder in r.NewFolders) if ((why = batch.MakeFolder(folder)) != null) break;
                if (why == null)
                {
                    var step = batch.Begin(r); error = Rename(r.From, r.To);
                    if (error == 0)
                    {
                        result.moved++; result.bytes += r.Bytes;
                        if (r.Numbered) result.renamed.Add(new MoveResult.NewName { path = m.From, name = NameOf(r.To) });
                        KeepCreated(r.To, r.Info.Id, r.Info.Created); batch.Did(step); checks.Moved(r);
                        return null;
                    }
                    batch.DidNot(step);
                    if ((error == 80 || error == 183) && attempt < 3) continue;      // the name was taken a moment ago: look again
                    why = Explain(error, m.IsFolder);
                }
                batch.RemoveUnused(first);
                if (m.IsFolder) checks.FolderStayed(m.To);
                return why;
            }
        }

        // Puts back everything of one batch that is still where it was put, last move first. "moved" counts what went back.
        public static MoveResult Undo(string batchName, RpcContext ctx)
        {
            ctx = ctx ?? new RpcContext();
            using (OneAtATime())
            using (var batch = Batch.Open(batchName))
            {
                if (batch == null) throw new UserError("The list of these moves is no longer there, so they cannot be undone.");
                batch.Settle();
                var result = new MoveResult(); var checks = new Checks(ctx.Cancel);
                var steps = batch.Steps.Where(s => s.Happened && !s.Undone).Reverse().ToList();
                var say = new Progress(ctx, steps.Count(s => !s.IsNewFolder)); int done = 0;
                foreach (var s in steps)
                {
                    ctx.Cancel.ThrowIfCancellationRequested();
                    if (s.IsNewFolder) { batch.RemoveFolder(s); continue; }
                    say.At(done++, s.To);
                    bool already; var why = PutBack(batch, s, checks, out already);
                    if (why != null) { result.skipped.Add(new Skip { path = s.To, reason = why }); continue; }
                    batch.MarkUndone(s);
                    if (!already) { result.moved++; result.bytes += s.Bytes; }
                }
                say.At(done, "", true);
                return result;
            }
        }

        static string PutBack(Batch batch, Step s, Checks checks, out bool already)
        {
            already = false;
            if (BadPath(s.From) != null || BadPath(s.To) != null || RootOf(s.From) == null || RootOf(s.To) == null) return "Outside Your Personal Folders";
            string fromParent = ParentOf(s.From), toParent = ParentOf(s.To), why; var now = Look(s.To); var old = Look(s.From);
            if (!now.There)
            {
                if (!now.Missing) return Explain(now.Error, s.IsFolder);
                if (!old.There || !s.IsSame(old)) return "Moved, Renamed Or Deleted Since";
                already = true;
                if (s.GoingBackAt != 0) { KeepCreated(s.From, s.Id, s.Created); RestoreAround(s, Since(Look(fromParent).Written, s.GoingBackAt), Since(Look(toParent).Written, s.GoingBackAt)); }     // an undo was cut off right here
                return null;
            }
            if (!s.IsSame(now) || now.IsDir != s.IsFolder) return "Something Else Has This Name Now";
            if (old.There) return "The Old Place Is Taken Now";
            if (!Same(Disk.RealPath(toParent), toParent)) return "Its Folder Is A Link";
            var missing = new List<string>(); if ((why = checks.Reach(fromParent, now.Volume, missing)) != null) return why.Replace("New Place", "Old Place");
            if (checks.ProgramRunsFrom(s.To)) return "A Program Is Running From It";
            int error = Probe(s.To, s.IsFolder, 4); if (error != 0) return Explain(error, s.IsFolder);
            var made = new List<string>(); foreach (var f in missing) if (CreateDirectoryW(Native.Long(f), IntPtr.Zero)) made.Insert(0, f);
            long fromTime = Look(fromParent).Written, toTime = Look(toParent).Written;
            batch.GoingBack(s);
            if ((error = Rename(s.To, s.From)) != 0) { foreach (var f in made) Disk.RemoveDirectoryW(Native.Long(f)); return error == 3 ? "The Old Folder Could Not Be Made Again" : Explain(error, s.IsFolder); }
            TestPoint?.Invoke("moved-back");
            KeepCreated(s.From, now.Id, now.Created);
            RestoreAround(s, s.FromAfter != 0 && fromTime == s.FromAfter, s.ToAfter != 0 && toTime == s.ToAfter);
            return null;
        }

        // The small traces a move leaves: a rename switches the archive flag on, and the two folders get a new date.
        // They go back too, unless the file or the folder was changed by something else in between.
        static void RestoreAround(Step s, bool from, bool to)
        {
            var back = Look(s.From);
            if (!s.IsFolder && back.There && back.Written == s.Written && back.Size == s.Size && (s.Attr & Archive) == 0 && (back.Attr & Archive) != 0) SetInfo(s.From, 0, 0, Settable(back.Attr & ~Archive));
            if (from) SetInfo(ParentOf(s.From), 0, s.FromBefore, 0);
            if (to) SetInfo(ParentOf(s.To), 0, s.ToBefore, 0);
        }

        // Was a folder last changed around this moment (epoch ms)? Then that was us, and nothing changed in it since.
        static bool Since(long written, long at) { long ms = MsOf(written) ?? 0; return ms >= at - 2000 && ms <= at + 10000; }

        // Damaged files can have a date thousands of years away, which .NET refuses.
        static long? MsOf(long fileTime) { return fileTime < DateTime.MaxValue.ToFileTimeUtc() ? Time.FromFileTime(fileTime) : null; }

        static string UndoFromHistory(string batchName, RpcContext ctx)
        {
            var r = Undo(batchName, ctx); int left = r.skipped.Count;
            var names = string.Join(", ", r.skipped.Take(3).Select(x => "\"" + NameOf(x.path) + "\" (" + x.reason + ")")) + (left > 3 ? " and " + (left - 3) + " more" : "");
            if (r.moved == 0 && left == 0) return "Everything was already back in its old place.";
            if (r.moved == 0) throw new UserError("Nothing could be put back: " + names + ".");
            if (left == 0) return "Put back " + Count(r.moved, "item") + ".";
            // The history closes an entry after one undo. What is still in its new place gets its own entry, so it can be tried again.
            Remember("Files Still To Put Back", Count(left, "item") + " could not go back yet: " + names + ".", 0, left, batchName);
            return "Put back " + Count(r.moved, "item") + ". " + left + " could not go back: " + names + ".";
        }

        // Adds a line to the history and looks whether it can be read. After a power cut the history can end in half a line, and the next
        // one is then glued to it and lost. The one after that is fine again.
        static string Remember(string title, string detail, long bytes, int count, string batch)
        {
            string id; int tries = 0;
            do id = Journal.Add("organize", title, detail, bytes, count, "organize", new { batch }); while (++tries < 2 && !Journal.Entries().Any(x => x.Str("id") == id));
            return id;
        }

        // Gives a batch that was cut off by a crash or a power cut its place in the history, so it can be undone.
        // Call it when the app starts. Scan and Apply do it too.
        public static void Recover()
        {
            if (!Directory.Exists(Folder)) return;
            try { using (OneAtATime()) FinishInterrupted(); } catch (UserError) { }     // another program is moving files right now: nothing was cut off
        }

        static void FinishInterrupted()
        {
            HashSet<string> listed = null;
            foreach (var plan in Directory.GetFiles(Folder, "*.json"))
            {
                try
                {
                    // Nothing to do when it was closed and is in the history. A power cut right after the last move can lose that line: it is in another file.
                    var name = Path.GetFileNameWithoutExtension(plan); var end = Batch.EndOf(name); var entry = end == null ? null : end.Str("historyId");
                    if (end != null && (entry == null || (listed = listed ?? new HashSet<string>(Journal.Entries().Select(x => x.Str("id")))).Contains(entry))) continue;
                    using (var b = Batch.Open(name))
                    {
                        if (b == null) continue;
                        b.Settle();
                        var moved = b.Steps.Where(s => s.Happened && !s.Undone && !s.IsNewFolder).ToList();
                        b.Close(moved.Count, moved.Sum(s => s.Bytes), b.Planned - moved.Count, end == null);
                    }
                }
                catch (Exception e) { Log.Error("organizer recover", e); }
            }
        }

        // One batch at a time, also when a second program of ours is open. Windows lets go of the lock by itself after a crash.
        static IDisposable OneAtATime()
        {
            try
            {
                Directory.CreateDirectory(Folder);
                return new FileStream(Path.Combine(Folder, "busy.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException e) when ((e.HResult & 0xFFFF) == 32) { throw new UserError("Files are being moved right now. Try again when that is finished."); }
            catch (Exception e) { Log.Error("organizer", e); throw new UserError("The list of moves could not be saved, so nothing was moved."); }
        }

        sealed class Progress
        {
            readonly RpcContext _ctx; readonly int _total; readonly Stopwatch _since = new Stopwatch();
            public Progress(RpcContext ctx, int total) { _ctx = ctx; _total = total; }
            public void At(int done, string path, bool always = false)
            {
                if (!always && _since.IsRunning && _since.ElapsedMilliseconds < 200) return;
                _since.Restart(); _ctx.Emit("organizer.progress", new { done, total = _total, name = NameOf(path) });
            }
        }

        // ---- What may be moved ---------------------------------------------------------------------------------------

        sealed class Ready { public string From, To; public Info Info; public bool Numbered; public long Bytes; public List<string> NewFolders = new List<string>(); }

        // Remembers what it looked up during one run.
        sealed class Checks
        {
            readonly CancellationToken _cancel;
            readonly Dictionary<string, bool> _projects = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            readonly List<string> _stayed = new List<string>();
            readonly List<string> _windowsFolders = WindowsFolders();
            List<string> _sessions, _programs; readonly Stopwatch _programsRead = new Stopwatch();
            public readonly HashSet<string> Reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            readonly Duplicates.Look _look;
            public string Warning;
            readonly bool _preview;
            public Checks(CancellationToken cancel, bool projects = false, bool preview = false)
            {
                _cancel = cancel; _preview = preview;
                if (projects) _look = Duplicates.Look.Now(0, cancel);
            }
            public string Used(string path) { return _look == null ? null : _look.TiedTo(path) ?? _look.MayBeUsed(path); }

            public void Moved(Ready r) { if (r.Info.IsDir) _projects.Clear(); }        // a single file never makes or ends a project: those files are refused
            public void FolderStayed(string to) { _stayed.Add(to); }

            // Preview moves nothing, but a later line of a list may count on an earlier one. So the moves so far are imagined: each path is
            // traced back to where it is now. From null stands for a new folder.
            readonly List<Move> _imagined = new List<Move>(); const string NewFolder = "";
            public void Imagine(string from, Ready r) { foreach (var f in r.NewFolders) _imagined.Add(new Move { To = f }); _imagined.Add(new Move { From = from, To = r.To }); Moved(r); }
            string Now(string path)
            {
                for (int i = _imagined.Count - 1; i >= 0; i--)
                {
                    var m = _imagined[i]; bool at = Same(path, m.To), under = Guard.Inside(path, m.To);
                    if (m.From == null) { if (at) return NewFolder; if (under) return null; }
                    else if (at || under) path = m.From + path.Substring(m.To.Length);
                    else if (Same(path, m.From) || Guard.Inside(path, m.From)) return null;
                }
                return path;
            }
            Info See(string path) { var now = Now(path); return now == null ? new Info { Error = 2 } : now == NewFolder ? Look(RootOf(path)) : Look(now); }

            // Every reason to leave something alone that can be known without touching it. compare: also read the files when the name is taken.
            public string Refuse(Move m, bool compare, out Ready r)
            {
                r = null; string from = m.From, to = m.To, why = BadPath(from) ?? BadPath(to);
                if (why != null) return why;
                string root = RootOf(from);
                if (root == null) return "Outside Your Personal Folders";
                if (RootOf(to) == null) return "The New Place Is Outside Your Personal Folders";
                if (Same(from, to)) return "Already In Its Place";
                if (Guard.Inside(to, from)) return "A Folder Cannot Go Inside Itself";
                if (to.Length > LongestPath) return "The New Path Is Too Long";

                var info = See(from);
                if (!info.There) return Explain(info.Error, false);
                if (info.IsDir != m.IsFolder) return info.IsDir ? "It Is A Folder, Not A File" : "It Is A File, Not A Folder";
                if (info.IsLink) return "It Is A Link";
                if (info.IsCloud) return "Cloud File";
                // The real spelling, so an undo gives back exactly the same name. Different means a link or a short name on the way.
                string now = Now(from), real = now == NewFolder ? null : Disk.RealPath(now);
                if (real == null) return "Windows Did Not Allow It";
                if (!Same(real, now)) return "Its Folder Is A Link";
                if (UsedByWindows(from)) return m.IsFolder ? "Windows Uses This Folder" : "Windows Uses This File";
                if (InSession(from)) return "Used By Claude Or Codex";
                if (IsMarker(NameOf(from)) || InProject(ParentOf(from), root)) return "Part Of A Project";
                if (!m.IsFolder && (why = Untouchable(NameOf(from))) != null) return why;
                if (ProgramRunsFrom(now)) return "A Program Is Running From It";

                Warning = Used(now);
                var ready = new Ready { From = real, Info = info, Bytes = info.Size };
                if (m.IsFolder)
                {
                    int longest; why = LookInside(now, _cancel, Used, ref Warning, out ready.Bytes, out longest); if (why != null) return why;
                    if (longest > now.Length && longest - now.Length + to.Length > Math.Max(LongestPath, longest)) return "Something Inside Would Get A Path That Is Too Long";
                }

                if (!_preview && Warning != null) return Warning;

                // Filing into a folder that should have been moved here first would make a second, half-empty one.
                if (_stayed.Any(f => Guard.Inside(to, f) && See(f).Missing)) return "Its Folder Could Not Be Moved";
                why = Reach(ParentOf(to), info.Volume, ready.NewFolders); if (why != null) return why;
                if (IsAssistantFolder(to)) return "The New Place Is Used By Claude Or Codex";
                if (InProject(ParentOf(to), RootOf(to))) return "The New Place Is Inside A Project";
                ready.To = to;
                for (int n = 2; ; n++)
                {
                    var there = See(ready.To);
                    if (there.Missing && !Reserved.Contains(ready.To)) break;
                    if (m.ExactTarget) return "The Approved Name Is Taken";
                    if (there.Missing)
                    {
                        if (m.IsFolder) return FolderTaken;
                        ready.To = Numbered(to, n); ready.Numbered = true;
                        if (ready.To.Length > LongestPath) return "The New Path Is Too Long";
                        continue;
                    }
                    if (!there.There) return Explain(there.Error, false);
                    if (m.IsFolder) return there.IsDir ? FolderTaken : "A File With This Name Is Already There";
                    if (compare && !there.IsDir && there.Size == info.Size)
                    {
                        if (there.IsLink || there.IsCloud) return "A File With This Name Is There And Cannot Be Compared";
                        bool? same = there.Id == info.Id && there.Volume == info.Volume ? true : SameContent(now, Now(ready.To), _cancel);
                        if (same == true) return "The Same File Is Already There";
                        if (same == null) return "A File With This Name Is There And Cannot Be Compared";
                    }
                    ready.To = Numbered(to, n); ready.Numbered = true;
                    if (ready.To.Length > LongestPath) return "The New Path Is Too Long";
                }
                r = ready; return null;
            }

            // Can something from this drive be put in this folder? Lists the folders that must be made first, outermost first.
            public string Reach(string folder, uint volume, List<string> missing)
            {
                string root = Where.All.Where(x => Same(x, folder) || Guard.Inside(folder, x)).OrderByDescending(x => x.Length).FirstOrDefault();
                if (root == null) return "The New Place Is Outside Your Personal Folders";
                var p = folder; var info = See(p);
                while (!info.There)
                {
                    if (!info.Missing) return Explain(info.Error, false);
                    if (Same(p, root)) return "The New Place Is Not There";
                    missing.Insert(0, p); p = ParentOf(p); info = See(p);
                }
                if (!info.IsDir) return "A File Is In The Way";
                var now = Now(p); if (info.IsLink || (now != NewFolder && !Same(Disk.RealPath(now), now))) return "The New Place Is A Link";
                return info.Volume == volume ? null : "On Another Drive";
            }

            // The folder itself or one above it is a project. The personal folder is not: a stray file there says nothing about the rest.
            public bool InProject(string folder, string root)
            {
                for (var p = folder; p.Length > root.Length; p = ParentOf(p))
                {
                    bool yes; if (!_projects.TryGetValue(p, out yes)) _projects[p] = yes = Holds(Now(p));
                    if (yes) return true;
                }
                return false;
            }

            static bool Holds(string folder) { return !string.IsNullOrEmpty(folder) && (Disk.List(folder) ?? new List<Entry>()).Any(e => IsMarker(e.Name)); }

            // Documents\Codex and Documents\ChatGPT belong to the assistants as a whole: nothing goes in or out.
            public static bool IsAssistantFolder(string path) { return new[] { "Codex", "ChatGPT" }.Select(x => Where.Documents.TrimEnd('\\') + "\\" + x).Any(f => Same(path, f) || Guard.Inside(path, f)); }

            // Other folders they worked in stay where they are, with everything in them. Adding a file there does no harm.
            public bool InSession(string path)
            {
                if (_sessions == null) _sessions = Where.SessionFolders();
                return IsAssistantFolder(path) || _sessions.Any(s => Same(s, path) || Guard.Inside(s, path) || Guard.Inside(path, s));
            }

            bool UsedByWindows(string path)
            {
                var name = NameOf(path);
                if (name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) || name.Equals("thumbs.db", StringComparison.OrdinalIgnoreCase)) return true;
                return _windowsFolders.Concat(Where.All).Any(f => Same(f, path) || Guard.Inside(f, path));
            }

            // Windows lets a running program be moved away from under itself, so this has to be asked separately.
            public bool ProgramRunsFrom(string path)
            {
                if (_programs == null || _programsRead.ElapsedMilliseconds > 2000) { _programs = RunningPrograms(); _programsRead.Restart(); }
                return _programs.Any(p => Same(p, path) || Guard.Inside(p, path));
            }
        }

        // Files that make a folder a development project. The same list as the Explorer module, and a few more.
        static readonly HashSet<string> Markers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".git", "package.json", "node_modules", "pyvenv.cfg", "requirements.txt", "pyproject.toml", "Cargo.toml", "go.mod", "pubspec.yaml",
            ".hg", ".svn", ".venv", "conda-meta", "composer.json", "pom.xml", "build.gradle", "appsscript.json", ".clasp.json", "CMakeLists.txt"
        };
        static bool IsMarker(string name) { return Markers.Contains(name) || name.EndsWith(".sln", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase); }

        // The owner's rule: local databases, settings and keys stay where the programs that need them look for them.
        const string Database = "Database";
        static string Untouchable(string name)
        {
            if (FileSafety.DatabasePart(name)) return Database;
            string kind; if (!Kinds.TryGetValue(ExtensionOf(name).TrimStart('.'), out kind)) return null;
            return kind == "settings" ? "Settings File" : kind == "key" ? "Key Or Sign-In File" : kind == "database" && !name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase) ? Database : null;
        }

        static readonly Regex Device = new Regex(@"^(con|prn|aux|nul|com\d|lpt\d)(\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // Guard knows the places that must never be touched. The rest is about names Windows cannot handle and settings.
        static string BadPath(string path)
        {
            if (path != null && path.Any(c => c < 32)) return "Not A Valid Path";
            var why = Guard.WhyProtected(path, true);
            if (why != null) return why;
            var parts = path.Substring(3).Split('\\');
            foreach (var part in parts)
            {
                if (part.Length == 0 || part.EndsWith(".") || part.EndsWith(" ")) return "Not A Plain Path";
                if (part.IndexOf(':') >= 0 || Device.IsMatch(part)) return "Not A Valid Path";
            }
            var root = RootOf(path);
            if (root != null && path.Substring(root.Length + 1).Split('\\').Any(p => p[0] == '.' && !IsMarker(p))) return "Settings File Or Folder";
            return null;
        }

        // Size and longest path of everything in a folder, or the reason it must stay as it is. Links inside are not followed.
        static string LookInside(string folder, CancellationToken cancel, Func<string, string> used, ref string warning, out long bytes, out int longest)
        {
            bytes = 0; longest = folder.Length; var todo = new Stack<string>(); todo.Push(folder);
            while (todo.Count > 0)
            {
                cancel.ThrowIfCancellationRequested();
                var p = todo.Pop(); var list = Disk.List(p);
                if (list == null) return "Holds A Folder That Cannot Be Opened";
                foreach (var e in list)
                {
                    if (IsMarker(e.Name)) return "Holds A Project";
                    if (e.IsCloud) return "Holds Cloud Files";
                    if (!e.IsDir && Untouchable(e.Name) == Database) return "Holds A Database";
                    if (warning == null) warning = used(p + "\\" + e.Name);
                    longest = Math.Max(longest, p.Length + 1 + e.Name.Length);
                    if (!e.IsDir) bytes += e.Length; else if (!e.IsLink) todo.Push(p + "\\" + e.Name);
                }
            }
            return null;
        }

        // ---- The written record --------------------------------------------------------------------------------------

        sealed class Step
        {
            public int Number; public bool IsNewFolder, IsFolder; public string From, To;
            public ulong Id; public long Created, Written, Size, Bytes, At, GoingBackAt; public uint Attr;
            public long FromBefore, FromAfter, ToBefore, ToAfter;       // the dates of the two folders it left and entered, around this step
            public bool? Done; public bool Undone;
            public bool Happened { get { return Done == true; } }
            // The same item, even after a program saved it in the usual way (a new file that takes over the name and the creation date).
            public bool IsSame(Info i) { return i.Id == Id || i.Created == Created; }
        }

        // One run: the list of moves (name.json, written once) and what really happened (name.log, a line before and after each step).
        sealed class Batch : IDisposable
        {
            public string Name, Title; public int Planned; public readonly List<Step> Steps = new List<Step>();
            FileStream _log;
            static readonly Regex NameForm = new Regex(@"^\d{8}-\d{6}-[0-9a-f]{6}$");
            static string FileOf(string name, string extension) { return Path.Combine(Folder, name + extension); }

            public static Batch Create(string title, List<Move> moves)
            {
                var b = new Batch { Name = DateTime.Now.ToString("yyyyMMdd-HHmmss-", CultureInfo.InvariantCulture) + Guid.NewGuid().ToString("N").Substring(0, 6), Title = title, Planned = moves.Count };
                try
                {
                    var plan = Line(new { batch = b.Name, title, at = Time.NowMs, moves = moves.Select(m => new { from = Pack(m.From), to = Pack(m.To), isFolder = m.IsFolder }).ToList() });
                    using (var f = new FileStream(FileOf(b.Name, ".new"), FileMode.CreateNew)) { f.Write(plan, 0, plan.Length); f.Flush(true); }
                    b.OpenLog();
                    File.Move(FileOf(b.Name, ".new"), FileOf(b.Name, ".json"));
                    b.Write(true, new { e = "start", at = Time.NowMs });
                }
                catch (Exception e) { b.Dispose(); Log.Error("organizer", e); throw new UserError("The list of moves could not be saved, so nothing was moved."); }
                TestPoint?.Invoke("planned");
                return b;
            }

            public static Batch Open(string name)
            {
                if (name == null || !NameForm.IsMatch(name)) return null;
                var plan = Json.Load(FileOf(name, ".json")); if (plan == null) return null;
                var b = new Batch { Name = name, Title = plan.Str("title"), Planned = plan.List("moves").Count }; var byNumber = new Dictionary<int, Step>();
                foreach (var a in ReadLog(name))
                {
                    Step s; byNumber.TryGetValue(a.Int("k", -1), out s);
                    switch (a.Str("e"))
                    {
                        case "folder":
                        case "move":
                            s = new Step
                            {
                                Number = a.Int("k"), IsNewFolder = a.Str("e") == "folder", IsFolder = a.Bool("isFolder"), From = Unpack(a.Str("from")), To = Unpack(a.Str("to")), Id = Hex(a.Str("id")), Created = a.Long("created"),
                                Written = a.Long("written"), Size = a.Long("size"), Bytes = a.Long("bytes"), At = a.Long("at"), Attr = (uint)a.Long("attr"), FromBefore = a.Long("fromBefore"), ToBefore = a.Long("toBefore")
                            };
                            b.Steps.Add(s); byNumber[s.Number] = s; break;
                        case "done": if (s != null) { s.Done = true; s.FromAfter = a.Long("fromAfter"); s.ToAfter = a.Long("toAfter"); if (s.IsNewFolder) s.Id = Hex(a.Str("id")); } break;
                        case "not": if (s != null) s.Done = false; break;
                        case "back": if (s != null) s.GoingBackAt = a.Long("at"); break;
                        case "undone": if (s != null) s.Undone = true; break;
                    }
                }
                b.OpenLog();
                return b;
            }

            // The line written when a batch was closed, or null. Found by a plain search, because there may be many old logs.
            public static Args EndOf(string name)
            {
                var path = FileOf(name, ".log"); var log = File.Exists(path) ? File.ReadAllText(path, Encoding.ASCII) : "";
                int at = log.LastIndexOf("\n{\"e\":\"end\",", StringComparison.Ordinal), stop = at < 0 ? -1 : log.IndexOf('\n', at + 1);
                return stop < 0 ? null : new Args(Json.Parse(log.Substring(at + 1, stop - at - 1)));
            }

            static IEnumerable<Args> ReadLog(string name)
            {
                var path = FileOf(name, ".log"); if (!File.Exists(path)) yield break;
                foreach (var line in File.ReadAllLines(path, Encoding.ASCII))
                {
                    Args a = null; try { a = new Args(Json.Parse(line)); } catch { }     // a line that was cut off by a crash
                    if (a != null) yield return a;
                }
            }

            void OpenLog()
            {
                _log = new FileStream(FileOf(Name, ".log"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
                if (_log.Length == 0) return;
                _log.Seek(-1, SeekOrigin.End); if (_log.ReadByte() != '\n') _log.WriteByte((byte)'\n');     // never add to a line that was cut off
            }

            // toDisk waits until it is safely on the drive. Without it a line survives a crash of the app, but not a power cut.
            void Write(bool toDisk, object line) { var b = Line(line); _log.Write(b, 0, b.Length); _log.Flush(toDisk); }

            static byte[] Line(object value)
            {
                var sb = new StringBuilder(); foreach (var c in Json.Write(value)) if (c < 127) sb.Append(c); else sb.Append("\\u").Append(((int)c).ToString("x4"));
                return Encoding.ASCII.GetBytes(sb.Append('\n').ToString());
            }

            // A file name may hold half a character (a cut-off emoji), which JSON turns into something else. It is written as |d83d: no name can have a "|".
            static readonly Regex Half = new Regex(@"[\uD800-\uDBFF](?![\uDC00-\uDFFF])|(?<![\uD800-\uDBFF])[\uDC00-\uDFFF]");
            static string Pack(string path) { return Half.Replace(path, m => "|" + ((int)m.Value[0]).ToString("x4")); }
            static string Unpack(string text) { return text == null ? null : Regex.Replace(text, @"\|([0-9a-f]{4})", m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString()); }
            static ulong Hex(string s) { ulong v; return ulong.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out v) ? v : 0; }

            // Makes one folder. Null when it is there now.
            public string MakeFolder(string path)
            {
                var parent = ParentOf(path); var s = new Step { Number = Steps.Count, IsNewFolder = true, To = path, ToBefore = Look(parent).Written, At = Time.NowMs }; Steps.Add(s);
                Write(true, new { e = "folder", k = s.Number, to = Pack(path), toBefore = s.ToBefore, at = s.At });
                TestPoint?.Invoke("folder-written");
                if (!CreateDirectoryW(Native.Long(path), IntPtr.Zero))
                {
                    int error = Marshal.GetLastWin32Error(); DidNot(s);
                    return Look(path).IsDir ? null : "The New Folder Could Not Be Made (" + Explain(error, false) + ")";     // someone else just made it: fine, but not ours to remove
                }
                TestPoint?.Invoke("folder-made");
                Did(s); return null;
            }

            // On disk before the move itself. From here on a crash leaves enough behind to find out what happened.
            public Step Begin(Ready r)
            {
                var s = new Step
                {
                    Number = Steps.Count, IsFolder = r.Info.IsDir, From = r.From, To = r.To, Id = r.Info.Id, Created = r.Info.Created, Written = r.Info.Written, Size = r.Info.Size, Bytes = r.Bytes,
                    Attr = r.Info.Attr, At = Time.NowMs, FromBefore = Look(ParentOf(r.From)).Written, ToBefore = Look(ParentOf(r.To)).Written
                };
                Steps.Add(s);
                Write(true, new
                {
                    e = "move", k = s.Number, from = Pack(s.From), to = Pack(s.To), isFolder = s.IsFolder, id = s.Id.ToString("x"), created = s.Created, written = s.Written, size = s.Size, bytes = s.Bytes, attr = s.Attr,
                    fromBefore = s.FromBefore, toBefore = s.ToBefore, at = s.At
                });
                TestPoint?.Invoke("move-written");
                return s;
            }

            public void Did(Step s)
            {
                TestPoint?.Invoke("moved");
                s.Done = true; s.ToAfter = Look(ParentOf(s.To)).Written; if (s.IsNewFolder) s.Id = Look(s.To).Id; else s.FromAfter = Look(ParentOf(s.From)).Written;
                WriteDone(s);
            }
            void WriteDone(Step s) { Write(false, new { e = "done", k = s.Number, id = s.Id.ToString("x"), fromAfter = s.FromAfter, toAfter = s.ToAfter }); TestPoint?.Invoke("done"); }
            public void DidNot(Step s) { s.Done = false; Write(false, new { e = "not", k = s.Number }); }
            public void GoingBack(Step s) { s.GoingBackAt = Time.NowMs; Write(true, new { e = "back", k = s.Number, at = s.GoingBackAt }); }
            public void MarkUndone(Step s) { s.Undone = true; Write(false, new { e = "undone", k = s.Number }); TestPoint?.Invoke("undone"); }

            // After a crash the last step may be written down without its result. What is in the new place now tells.
            public void Settle()
            {
                foreach (var s in Steps.Where(x => x.Done == null).ToList())
                {
                    var now = Look(s.To);
                    // A folder counts as ours only when it was made at that very moment, not when the owner made it later.
                    if (!now.There || (s.IsNewFolder ? !now.IsDir || !Since(now.Created, s.At) : now.Id != s.Id)) { DidNot(s); continue; }
                    s.Done = true; s.ToAfter = DateAfter(s, ParentOf(s.To));
                    if (s.IsNewFolder) s.Id = now.Id; else { KeepCreated(s.To, s.Id, s.Created); s.FromAfter = DateAfter(s, ParentOf(s.From)); }
                    WriteDone(s);
                }
            }

            // The date a folder had right after a step whose result was lost: what the next step in that folder found, or what it has now.
            long DateAfter(Step s, string folder)
            {
                foreach (var next in Steps.Where(x => x.Number > s.Number))
                {
                    if (!next.IsNewFolder && Same(ParentOf(next.From), folder)) return next.FromBefore;
                    if (Same(ParentOf(next.To), folder)) return next.ToBefore;
                }
                long now = Look(folder).Written; return Since(now, s.At) ? now : 0;
            }

            // Folders made for a move that then could not happen should not stay behind. The others wait for an undo.
            public void RemoveUnused(int firstStep)
            {
                for (int i = Steps.Count - 1; i >= firstStep; i--)
                {
                    var s = Steps[i]; if (s.IsNewFolder && s.Happened && !s.Undone && !Steps.Any(m => !m.IsNewFolder && m.Happened && Guard.Inside(m.To, s.To))) RemoveFolder(s);
                }
            }

            // Only a folder this batch made, and only while it is empty: Windows refuses to remove one that has something in it.
            public void RemoveFolder(Step s)
            {
                var now = Look(s.To);
                if (now.Missing) { MarkUndone(s); return; }
                if (!now.IsDir || now.IsLink || now.Id != s.Id) return;
                var parent = ParentOf(s.To); long time = Look(parent).Written;
                if (!Disk.RemoveDirectoryW(Native.Long(s.To))) return;
                SetInfo(parent, 0, s.ToAfter != 0 && time == s.ToAfter ? s.ToBefore : time, 0);       // taking our own folder away is no news about the one around it
                MarkUndone(s);
            }

            // Puts the batch in the history and closes it. When this fails, the next start of the app does it again.
            public string Close(int moved, long bytes, int left, bool interrupted)
            {
                string id = null;
                try
                {
                    RemoveUnused(0);
                    if (moved > 0)
                    {
                        var known = interrupted ? Journal.Entries().FirstOrDefault(x => x.Str("undoType") == "organize" && x.Obj("undoData").Str("batch") == Name) : null;
                        var text = interrupted ? "This was interrupted. " + moved + " of " + Count(Planned, "item") + " had been moved." : Count(moved, "item") + (moved == 1 ? " was moved." : " were moved.") + (left == 0 ? "" : " " + left + (left == 1 ? " was left where it was." : " were left where they were."));
                        id = known != null ? known.Str("id") : Remember(Title ?? "Organized Files", text, bytes, moved, Name);
                    }
                    TestPoint?.Invoke("journaled");
                    Write(true, new { e = "end", at = Time.NowMs, moved, historyId = id });
                }
                catch (Exception e) { Log.Error("organizer", e); }
                return id;
            }

            public void Dispose() { if (_log != null) _log.Dispose(); }
        }

        internal static Action<string> TestPoint = null;       // lets a test stop the program at any step, the way a crash would

        // ---- Looking -------------------------------------------------------------------------------------------------
        // Reads names, sizes and dates only. It never opens a file to read it, except the small shortcut files.

        // What a loose file could be, from the end of its name.
        static readonly Dictionary<string, string> Kinds = Table(
            "picture: jpg jpeg jfif png gif webp bmp heic heif avif tif tiff svg raw cr2 cr3 nef arw dng", "video: mp4 mov avi mkv wmv webm m4v mpg mpeg 3gp mts m2ts flv vob", "audio: mp3 wav m4a aac flac ogg wma opus aiff aif mid midi amr",
            "pdf: pdf", "word: doc docx docm dot dotx odt rtf", "excel: xls xlsx xlsm xlsb csv tsv ods", "powerpoint: ppt pptx pptm pps ppsx potx odp", "text: txt md", "web: html htm mht mhtml", "installer: exe msi msix msixbundle appx appxbundle",
            "archive: zip rar 7z tar gz tgz tar.gz bz2 xz iso cab", "font: ttf otf ttc woff woff2",
            "shortcut: lnk url website appref-ms", "partial: crdownload part partial tmp !ut opdownload download",
            "code: py pyw js mjs jsx ts tsx java c cpp h hpp cs vb css scss php rb go rs swift kt lua r sql sh ps1 psm1 psd1 bat cmd vbs ahk ipynb json jsonl xml log", "settings: ini cfg conf config env reg properties toml yaml yml lock",
            "database: db db3 sqlite sqlite3 mdb accdb mdf ldf sdf pst ost", "key: pem pfx p12 key kdbx ovpn rdp crt cer der asc gpg ppk jks keystore",
            "editing: prproj aep aepx sesx mogrt drp drt veg wfp aup aup3 cpr flp als vmix vmixzip kdenlive fcpxml blend");

        // Folders that sort by kind instead of by purpose say so in their name.
        static readonly Dictionary<string, string> KindWords = Table(
            "picture: picture image photo pic larawan litrato", "screenshot: screenshot", "video: video", "audio: audio music sound", "pdf: pdf", "word: word", "excel: excel spreadsheet", "powerpoint: powerpoint presentation slide", "text: text",
            "web: web html webpage page", "installer: installer setup software app program", "archive: archive compressed zip zipped", "font: font", "document: document doc dokumento",
            "any: other misc miscellaneous unsorted sorted various iba stuff", "none: file folder download random temp temporary saved");

        // Words that say little about what a file is for count less, others not at all. Everything else counts fully.
        const string MonthNames = "jan feb mar apr may jun jul aug sep sept oct nov dec january february march april june july august september october november december enero pebrero marso abril mayo hunyo hulyo agosto setyembre oktubre nobyembre disyembre";
        static readonly HashSet<string> Months = Words(MonthNames), Ignored = Words(MonthNames +
            " the a an of and or for to in on at by with from my your our is are be this that it as no not ng mga sa ang na ni si kay para ko mo ay po ito nang kung " +
            "mon tue wed thu fri sat sun monday tuesday wednesday thursday friday saturday sunday lunes martes miyerkules huwebes biyernes sabado linggo am pm " +
            "have has had who which what when where why how all any some more most than then there here they them we you he she his her out up down over under into about after before previously received use used can will do does " +
            "v ver version rev revision copy kopya final draft edited edit new old updated update latest bago luma nd rd th st px dpi x");
        static readonly HashSet<string> Generic = Words(
            "file document doc docs image img photo picture pic video vid audio screenshot screen shot recording record scan scanned untitled download output export template sample test page sheet slide presentation list data info form note material item part set size full hd " +
            "web app whatsapp messenger facebook fb viber telegram dsc dscn dcim pxl mvimg inshot capcut canva snapchat tiktok youtube instagram reel story dji gopr gopro mvi sam attachment unnamed message microsoft word excel powerpoint book pdf jpg png folder other misc online free google drive windows setup install installer " +
            "task thing stuff general main various random sorted unsorted saved");
        static readonly HashSet<string> Common = Words(
            "report schedule plan program certificate invoice receipt contract resume application meeting minute agenda budget lesson activity assignment exam quiz class group team family monthly weekly daily annual summary review proposal letter request order payment bill student teacher " +
            "service training event design logo banner poster card menu price quote quotation statement project work school personal client guide manual instruction official public private " +
            "reference upload digital system pack package demo device mobile code business company studio collection important planner space office launch show high low level local national making make tool software program update tracker board display store shop market media social content create video editing");

        // For a file that shares no word with any folder: subjects most people have a folder for. Never more than a guess.
        static readonly HashSet<string>[] Subjects = new[]
        {
            "school class lesson student teacher exam quiz assignment homework module thesis research grade enrollment tuition semester university college academy reviewer syllabus course worksheet study eskwela paaralan aralin klase guro",
            "church worship sermon choir hymn bible gospel ministry prayer devotional pastor christian mass parish baptism congregation simbahan awit dasal panalangin iglesia bibliya papuri koro",
            "finance financial money bank receipt invoice bill payment salary payslip tax budget loan insurance statement expense credit refund pera resibo sahod utang",
            "work job client contract proposal timesheet payroll meeting minute company office employment onboarding trabaho opisina",
            "career resume cv application portfolio hiring interview job",
            "personal passport visa license birth certificate marriage clearance diploma id identification barangay cedula",
            "health medical hospital doctor prescription laboratory lab xray vaccine dental clinic checkup reseta kalusugan",
            "travel flight ticket itinerary boarding hotel booking trip tour vacation airline byahe", "house home rent lease apartment utility electric water bahay upa"
        }.Select(Words).ToArray();

        static HashSet<string> Words(string list) { return new HashSet<string>(list.Split(' ')); }
        static Dictionary<string, string> Table(params string[] lines) { return lines.SelectMany(l => l.Substring(l.IndexOf(": ") + 2).Split(' ').Select(x => new { x, kind = l.Substring(0, l.IndexOf(':')) })).ToDictionary(x => x.x, x => x.kind, StringComparer.OrdinalIgnoreCase); }

        // A name taken apart. "Weekly Report 2026-12-12 (1).docx" is the series "weekly report" of the kind "word".
        sealed class Label
        {
            public string Kind = "", Series = "", Shape = "";
            public double Strength;                     // how much the series says: 0 for "IMG_0012", 1 and up for something distinctive
            public bool HasDate;
            public readonly Dictionary<string, string> Words = new Dictionary<string, string>();       // plain word -> the way it was written
            public double Shared(IEnumerable<string> others) { return others.Where(Words.ContainsKey).Sum(w => WeightOf(w)); }
        }

        static readonly Regex Pieces = new Regex(@"\p{Lu}{2,}(?!\p{Ll})|\p{Lu}?\p{Ll}+|\p{Lu}|\p{Lo}+|\p{Nd}+");      // "MCGIFiles2024" -> MCGI Files 2024
        static readonly Regex Numbers = new Regex(@"(?<![0-9a-z])(?:[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}|(?=[a-z]*\d)[0-9a-z]{16,}|\d{2,5}(?:px|p|x\d{2,5}))(?![0-9a-z])|%[0-9a-f]{2}", RegexOptions.IgnoreCase);     // ids, picture sizes, web spaces
        static readonly Regex CopyMark = new Regex(@"(?:\s*\(\d+\)|\s*- copy)+$", RegexOptions.IgnoreCase);

        static Label Take(string name, bool folder)
        {
            var x = new Label(); var end = folder ? "" : ExtensionOf(name); string kind; if (Kinds.TryGetValue(end.TrimStart('.'), out kind)) x.Kind = kind;
            var text = CopyMark.Replace(Numbers.Replace(name.Substring(0, name.Length - end.Length), " "), "");
            try { text = new string(text.Normalize(NormalizationForm.FormD).Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).ToArray()); } catch (ArgumentException) { }     // half a character cannot be normalized
            var series = new List<string>(); var shape = new StringBuilder(); var joined = ""; int last = 0, parts = 0;
            Action endOfRun = () => { if (parts > 1 && joined.Length > 4) x.Words[joined.ToLowerInvariant()] = joined; joined = ""; parts = 0; };
            foreach (Match m in Pieces.Matches(text))
            {
                var gap = text.Substring(last, m.Index - last); last = m.Index + m.Length; if (gap.Length > 0) endOfRun();
                bool number = char.IsDigit(m.Value[0]), capitals = m.Length > 1 && m.Length < 4 && m.Value.All(char.IsUpper);
                shape.Append(gap).Append(number ? "#" : capitals ? "@" + m.Length : "w");
                if (number) { endOfRun(); x.HasDate = true; continue; }
                joined += m.Value; parts++;
                var w = Plain(m.Value); if (Ignored.Contains(w)) { x.HasDate |= Months.Contains(w); continue; }
                if (w.Length < 2) continue;
                if (!x.Words.ContainsKey(w)) x.Words.Add(w, m.Value); series.Add(w);
            }
            endOfRun();
            if (x.Words.ContainsKey("untitled")) { x.Words.Clear(); series.Clear(); }       // "Untitled design (3)" says nothing
            x.Series = string.Join(" ", series); x.Strength = series.Any(w => WeightOf(w) >= .6) ? series.Sum(w => WeightOf(w)) : 0;
            var s = Regex.Replace(shape.ToString(), "w(?: +w)+", "w").Trim(); if (s.Count(c => c == '@') >= 2 && s.Contains("w")) x.Shape = s;     // "Makati, PH - AB" -> "w, @2 - @2"
            return x;
        }

        static string Plain(string word)
        {
            var w = word.ToLowerInvariant();
            if (w.Length > 6 && w.EndsWith("ies")) return w.Substring(0, w.Length - 3) + "y";
            if (w.EndsWith("sses") || w.EndsWith("ches") || w.EndsWith("shes") || w.EndsWith("xes")) return w.Substring(0, w.Length - 2);
            return w.Length > 3 && w.EndsWith("s") && !w.EndsWith("ss") && !w.EndsWith("us") && !w.EndsWith("is") ? w.Substring(0, w.Length - 1) : w;
        }

        static double WeightOf(string w)
        {
            if (w[0] >= 0x2E80) return w.Length > 1 ? 1 : .25;      // Chinese, Japanese and Korean words are short
            return w.Length < 3 ? .25 : Generic.Contains(w) ? .35 : Owner().Contains(w) ? .2 : Common.Contains(w) ? .6 : w.Length == 3 ? .7 : 1;
        }

        // The owner's own name is on many different files, so it says little.
        static string _ownerText; static HashSet<string> _owner;
        static HashSet<string> Owner()
        {
            var o = _owner; if (o != null && ReferenceEquals(_ownerText, Where.Owner)) return o;
            o = new HashSet<string>(Regex.Split(Where.Owner ?? "", @"[\W_\d]+").Where(p => p.Length > 2).Select(Plain)); _owner = o; _ownerText = Where.Owner; return o;
        }

        // An existing folder that something could go to.
        sealed class Place
        {
            public string Path, Kind = ""; public Place Parent; public Label Label;      // Kind: what it holds, when it sorts by kind ("PDF Files")
            public bool Dated, InDownloads, OfProgram; public int Depth, Files;           // Files: all of them, also in the folders below
            public bool Sorts { get { return Kind != "" && (Parent == null || Parent.Sorts); } }       // by kind for everything, not only for its own subject
            public bool Under(Place other) { for (var p = this; p != null; p = p.Parent) if (p == other) return true; return false; }
            public IEnumerable<string> AllWords { get { return Parent == null ? Label.Words.Keys : Label.Words.Keys.Concat(Parent.AllWords).Distinct(); } }
            public bool Fits(string kind) { return Kind == kind || (Kind == "document" && (kind == "pdf" || kind == "word" || kind == "excel" || kind == "powerpoint" || kind == "text")); }
        }
        sealed class Filed { public Place Place; public string Name; public Label Label; public bool IsFolder; }
        sealed class Choice { public Place Place; public string Folder, How, Reason, Note; public double Score; public bool Sure, IsNew; }

        // What the folders of today look like, and what that says about something new.
        sealed class Library
        {
            readonly List<Place> _places = new List<Place>(); readonly CancellationToken _cancel; readonly List<string> _programs; int _seen;
            readonly Dictionary<string, List<Filed>> _bySeries = new Dictionary<string, List<Filed>>(), _byShape = new Dictionary<string, List<Filed>>(), _byWord = new Dictionary<string, List<Filed>>();
            static readonly HashSet<string> ProgramFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Custom Office Templates", "My Games", "OneNote Notebooks", "Outlook Files", "WindowsPowerShell", "PowerShell", "My Data Sources", "Camera Roll", "Saved Pictures", "Playlists", "Captures" };

            public Library(List<string> programs, CancellationToken cancel)
            {
                _cancel = cancel; _programs = programs;
                foreach (var root in Where.All) Read(root, null, 0);
            }

            // Learns from one folder and what is below it. Projects, programs and folders of the assistants teach nothing and take nothing.
            void Read(string folder, Place me, int depth)
            {
                _cancel.ThrowIfCancellationRequested();
                if (depth > 8 || _seen > 60000) return;
                var list = Disk.List(folder); if (list == null) return;
                if (me != null)
                {
                    if (list.Any(e => IsMarker(e.Name)) || IsProgram(list) || IsWebsite(list) || me.OfProgram) return;
                    _places.Add(me);
                    foreach (var e in list.Where(e => !Unseen(e) && !e.IsLink)) { _seen++; if (!e.IsDir) foreach (var p in Up(me)) p.Files++; Add(new Filed { Place = me, Name = e.Name, Label = Take(e.Name, e.IsDir), IsFolder = e.IsDir }); }
                }
                foreach (var e in list.Where(e => e.IsDir && !Unseen(e) && !e.IsLink && !e.IsCloud))
                {
                    var path = folder + "\\" + e.Name; var label = Take(e.Name, true);
                    if (e.Name[0] == '.' || e.Name.EndsWith("_files", StringComparison.OrdinalIgnoreCase) || label.Words.Keys.Any(w => w == "backup" || w == "bak") || Checks.IsAssistantFolder(path)) continue;
                    var p = new Place { Path = path, Parent = me, Label = label, Depth = depth + 1 };
                    var kinds = label.Words.Keys.Select(w => { string k; return KindWords.TryGetValue(w, out k) ? k : null; }).ToList();
                    if (!kinds.Contains(null)) p.Kind = kinds.FirstOrDefault(k => k != "any" && k != "none") ?? (kinds.Contains("any") ? "any" : "");      // "New folder" sorts nothing
                    p.Dated = label.HasDate && p.Kind == "" && !label.Words.Keys.Any(w => WeightOf(w) >= .6);
                    p.InDownloads = p.Kind == "" && (me == null ? Same(folder, Where.Downloads) : me.InDownloads);
                    p.OfProgram = me == null && !Same(folder, Where.Downloads) && !Same(folder, Where.Desktop) && BelongsToProgram(e.Name, p);
                    Read(path, p, depth + 1);
                }
            }

            // "Zoom" or "vMixStorage" in Documents was made by the program of that name.
            bool BelongsToProgram(string name, Place p)
            {
                if (ProgramFolders.Contains(name)) return true;
                if (p.Kind != "" || p.Label.Words.Keys.Any(w => Subjects.Any(s => s.Contains(w)))) return false;
                var tight = Regex.Replace(name, @"[\W_]+", "").ToLowerInvariant(); bool oneWord = name.IndexOf(' ') < 0;
                return _programs.Any(x => { var t = Regex.Replace(x, @"[\W_]+", "").ToLowerInvariant(); return t.Length > 3 && (tight.StartsWith(t) || (oneWord && tight.Length > 3 && x.StartsWith(name + " ", StringComparison.OrdinalIgnoreCase))); });
            }

            void Add(Filed f)
            {
                if (f.Label.Strength >= .6) Into(_bySeries, f.Label.Series, f);
                if (f.Label.Shape != "") Into(_byShape, f.Label.Shape, f);
                foreach (var w in f.Label.Words.Keys.Where(w => WeightOf(w) >= .6)) Into(_byWord, w, f);
            }
            static void Into(Dictionary<string, List<Filed>> index, string key, Filed f) { List<Filed> l; if (!index.TryGetValue(key, out l)) index[key] = l = new List<Filed>(); l.Add(f); }
            static List<Filed> From(Dictionary<string, List<Filed>> index, string key) { List<Filed> l; return key != "" && index.TryGetValue(key, out l) ? l : new List<Filed>(); }

            // The best home for something new, or null.
            public Choice Decide(Label x, bool folder, string root)
            {
                var votes = new Dictionary<Place, Choice>();
                Action<Place, double, bool, string, string> vote = (p, score, sure, how, reason) =>
                {
                    if (folder && p.InDownloads) return;                                                            // two loose folders would point at each other
                    if (Same(root, Where.Documents) && Guard.Inside(p.Path, Where.Downloads)) return;               // Downloads is no step up from Documents
                    if (p.Kind != "") score -= .9;
                    if (p.Dated || p.InDownloads) score -= .4;
                    Choice c; if (!votes.TryGetValue(p, out c) || c.Score < score) votes[p] = new Choice { Place = p, Folder = p.Path, Score = score, Sure = sure, How = how, Reason = reason };
                };

                // 1. It belongs with others that are already filed.
                if (x.Strength >= .6)
                    foreach (var g in From(_bySeries, x.Series).Where(f => f.IsFolder == folder).GroupBy(f => f.Place))
                        vote(g.Key, 2.5 + .05 * Math.Min(8, g.Count()), x.Strength >= 1, "series", g.Count() == 1 ? "Goes with \"" + g.First().Name + "\", which is already there." : "Goes with " + g.Count() + (folder ? " folders" : " files") + " of the same series that are already there.");
                var strong = x.Words.Keys.Where(w => WeightOf(w) >= .6).ToList(); double mine = x.Words.Keys.Sum(w => WeightOf(w));
                foreach (var f in strong.Select(w => From(_byWord, w)).Where(l => l.Count <= 400).SelectMany(l => l).Distinct().Where(f => f.IsFolder == folder && f.Label.Series != x.Series))
                {
                    double shared = x.Shared(f.Label.Words.Keys), alike = shared / (mine + f.Label.Words.Keys.Sum(w => WeightOf(w)) - shared);
                    if (alike >= (folder ? .75 : .5) && shared >= 1) vote(f.Place, 1.2 + alike, alike >= .75 && shared >= 1.7, "similar", "Its name is close to \"" + f.Name + "\", which is already there.");
                }
                var built = From(_byShape, x.Shape);
                foreach (var g in built.Where(f => f.IsFolder == folder && f.Label.Kind == x.Kind).GroupBy(f => f.Place).Where(g => g.Count() >= 3 && g.Count() >= .6 * built.Count))
                    vote(g.Key, 1.9, g.Count() >= 5 && g.Count() >= .8 * built.Count, "pattern", g.Count() + " files with names built the same way are already there.");

                // 2. A folder whose name says the same, or whose files do.
                foreach (var p in _places.Where(p => p.Kind == "" && p.Depth <= Shallow))
                {
                    var own = p.Label.Words.Keys.Where(x.Words.ContainsKey).ToList(); if (own.Count == 0 || own.Max(w => WeightOf(w)) < .6) continue;
                    var clear = own.Where(w => WeightOf(w) >= .7).ToList(); double part = own.Sum(w => WeightOf(w)) / p.Label.Words.Keys.Sum(w => WeightOf(w));
                    // Backed: the files in there use the same word, and most files with that word are in there.
                    bool backed = clear.Any(w => { var all = From(_byWord, w); int here = all.Count(f => f.Place.Under(p)); return here >= 3 && here >= .6 * all.Count; });
                    if (part < (backed || clear.Count > 1 ? .4 : .55)) continue;
                    vote(p, 1.3 + .4 * Math.Min(2, x.Shared(p.AllWords)), clear.Count > 1 || backed, "folderName", "The folder name says " + Quoted(own.OrderByDescending(w => WeightOf(w)).Take(2).Select(w => x.Words[w])) + " too.");
                }
                // A word that a good part of one folder uses, and hardly anything else.
                foreach (var w in strong.Where(w => !folder && WeightOf(w) >= .7))
                {
                    var all = From(_byWord, w).Where(f => !f.IsFolder && f.Place.Kind == "").ToList(); if (all.Count < 3) continue;
                    var here = all.SelectMany(f => Up(f.Place)).GroupBy(p => p).Where(g => g.Key.Depth <= Shallow && g.Count() >= Math.Max(3, .6 * all.Count) && g.Count() >= .2 * g.Key.Files).OrderByDescending(g => g.Count()).ThenByDescending(g => g.Key.Path.Length).FirstOrDefault();
                    if (here != null) vote(here.Key, 1 + .3 * WeightOf(w), false, "files", "Most files with \"" + x.Words[w] + "\" in the name are there.");
                }
                foreach (var s in Subjects)
                {
                    int hits = x.Words.Keys.Count(s.Contains); if (hits == 0) continue;
                    foreach (var p in _places.Where(p => p.Kind == "" && p.Depth < Shallow && p.Label.Words.Keys.Any(s.Contains) && p.Label.Words.Keys.All(w => s.Contains(w) || WeightOf(w) < .6))) vote(p, .9 + .1 * Math.Min(3, hits) - .02 * Up(p).Count(), false, "subject", "Its name sounds like something for \"" + NameOf(p.Path) + "\".");
                }

                var best = votes.Values.OrderByDescending(c => c.Score).ThenByDescending(c => c.Sure).ThenBy(c => c.Folder, StringComparer.OrdinalIgnoreCase).FirstOrDefault(c => c.Score >= .7);
                if (best == null) return null;
                var other = votes.Values.Where(c => !c.Place.Under(best.Place) && !best.Place.Under(c.Place) && c.Score >= .8 * best.Score).OrderByDescending(c => c.Score).FirstOrDefault();
                if (other != null) { best.Sure = false; best.Note = "It could also belong in \"" + NameOf(other.Folder) + "\"."; }
                // A folder that sorts its own pictures or documents apart gets it in the right one.
                if (!folder && (best.How == "folderName" || best.How == "files" || best.How == "subject")) { var part = _places.FirstOrDefault(p => p.Parent == best.Place && p.Kind != "" && p.Fits(x.Kind)); if (part != null) best.Folder = part.Path; }
                if (best.Note == null && best.Place.Dated) { best.Sure = false; best.Note = "That folder is named after a date, so check that it is the right one."; }
                if (best.Note == null && best.Place.InDownloads) { best.Sure = false; best.Note = "That folder is still in Downloads itself."; }
                return best;
            }

            const int Shallow = 3;          // folders deeper than Documents\A\B\C are too special to be chosen by a word alone
            static IEnumerable<Place> Up(Place p) { for (; p != null; p = p.Parent) yield return p; }
            static string Quoted(IEnumerable<string> words) { return string.Join(" and ", words.Select(w => "\"" + w + "\"")); }

            // 3. By kind: a folder that sorts this kind already, or else a new one in the matching Windows folder.
            public Choice ByKind(string kind, string name, string root, bool old)
            {
                bool shot = kind == "picture" && Regex.IsMatch(name, @"^screen ?shot", RegexOptions.IgnoreCase); Sort s; if (!Sorts.TryGetValue(kind, out s)) return null;
                var home = s.Home();
                var place = _places.Where(p => p.Sorts && !p.OfProgram && (shot && p.Kind == "screenshot" || p.Fits(kind)) && (Guard.Inside(p.Path, home) || (!Same(home, root) && Guard.Inside(p.Path, Where.Downloads))))
                    .OrderByDescending(p => shot && p.Kind == "screenshot").ThenByDescending(p => p.Kind == kind).ThenByDescending(p => Guard.Inside(p.Path, home)).ThenBy(p => p.Path.Length).FirstOrDefault();
                bool clear = shot && place != null && place.Kind == "screenshot" || kind == "archive" || kind == "font" || (kind == "installer" && Regex.IsMatch(name, @"setup|instal|\.(msi|msix|appx)", RegexOptions.IgnoreCase)), certain = clear && old;
                var note = certain ? null : clear ? "It is from the last 7 days, so you may still need it here." : kind == "installer" ? "It may be a program that runs by itself, not an installer." : "Nothing in the name says what it is for.";
                if (place != null) return new Choice { Place = place, Folder = place.Path, How = "kind", Sure = certain, Note = note, Reason = place.Kind == "screenshot" ? "This is where your screenshots are." : "No folder fits it by name, so it goes with the other " + s.Plural + "." };
                if (Same(home, root) && Same(root, Where.Documents)) return null;      // it is where such files belong already
                return new Choice { Folder = home + "\\" + s.NewFolder, IsNew = true, How = "kind", Sure = certain, Note = note, Reason = "No folder fits it by name, so it goes into a new folder for " + s.Plural + "." };
            }

            sealed class Sort { public Func<string> Home; public string NewFolder, Plural; }
            static readonly Dictionary<string, Sort> Sorts = new Dictionary<string, Sort>
            {
                { "picture", new Sort { Home = () => Where.Pictures, NewFolder = "Other Pictures", Plural = "pictures" } }, { "video", new Sort { Home = () => Where.Videos, NewFolder = "Other Videos", Plural = "videos" } },
                { "audio", new Sort { Home = () => Where.Music, NewFolder = "Other Audio", Plural = "audio files" } }, { "pdf", new Sort { Home = () => Where.Documents, NewFolder = "PDF Files", Plural = "PDF files" } },
                { "word", new Sort { Home = () => Where.Documents, NewFolder = "Word Files", Plural = "Word files" } }, { "excel", new Sort { Home = () => Where.Documents, NewFolder = "Excel Files", Plural = "Excel files" } },
                { "powerpoint", new Sort { Home = () => Where.Documents, NewFolder = "PowerPoint Files", Plural = "PowerPoint files" } }, { "text", new Sort { Home = () => Where.Documents, NewFolder = "Text Files", Plural = "text files" } },
                { "web", new Sort { Home = () => Where.Documents, NewFolder = "Saved Web Pages", Plural = "saved web pages" } }, { "installer", new Sort { Home = () => Where.Downloads, NewFolder = "Installers", Plural = "installers" } },
                { "archive", new Sort { Home = () => Where.Downloads, NewFolder = "Archives", Plural = "archives" } }, { "font", new Sort { Home = () => Where.Downloads, NewFolder = "Fonts", Plural = "fonts" } }
            };
            public static string HomeOf(string kind) { Sort s; return Sorts.TryGetValue(kind, out s) ? s.Home() : null; }
            public bool SortsByKind(string folder) { var p = _places.FirstOrDefault(x => Same(x.Path, folder)); return p != null && p.Kind != ""; }
        }

        static bool Unseen(Entry e) { return (e.Attr & (Native.Hidden | Native.SystemAttr)) != 0; }
        static bool IsProgram(List<Entry> list) { return list.Any(e => !e.IsDir && e.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) && list.Any(e => !e.IsDir && e.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)); }

        static bool IsWebsite(List<Entry> list) { return list.Any(e => !e.IsDir && (e.Name.Equals("index.html", StringComparison.OrdinalIgnoreCase) || e.Name.Equals("index.php", StringComparison.OrdinalIgnoreCase))); }

        sealed class Kept { public string DisplayedTarget; public Move Move; public long Size, Written; }
        static readonly object Gate = new object(); static Dictionary<string, Kept> _latest = new Dictionary<string, Kept>();

        static object Scan(RpcContext ctx)
        {
            Recover();
            var checks = new Checks(ctx.Cancel, true); List<string> programs; var pointedTo = ReadShortcuts(out programs, ctx.Cancel); var library = new Library(programs, ctx.Cancel);
            var suggestions = new Dictionary<string, KeyValuePair<string, object>>(); var left = new List<Skip>(); var keep = new Dictionary<string, Kept>();
            int files = 0, folders = 0; long bytes = 0, nowTicks = DateTime.UtcNow.ToFileTimeUtc(), hour = TimeSpan.TicksPerHour;
            foreach (var root in new[] { Where.Desktop, Where.Downloads, Where.Documents }.Where(r => !string.IsNullOrEmpty(r)).Select(r => r.TrimEnd('\\')).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var list = Disk.List(root); if (list == null) continue;
                bool downloads = Same(root, Where.Downloads), desktop = Same(root, Where.Desktop); var names = new HashSet<string>(list.Select(e => e.Name), StringComparer.OrdinalIgnoreCase);
                foreach (var e in list.Where(e => !Unseen(e) && (!e.IsDir || downloads)))
                {
                    ctx.Cancel.ThrowIfCancellationRequested();
                    var path = root + "\\" + e.Name; if (Where.All.Any(r => Same(r, path) || Guard.Inside(r, path)) || (e.IsDir && library.SortsByKind(path))) continue;
                    var x = Take(e.Name, e.IsDir); var inside = new Contents { Bytes = e.Length, Newest = Math.Max(e.Created, e.Written), Kind = x.Kind };
                    if (!e.IsDir && x.Kind != "shortcut") { files++; bytes += e.Length; } else if (e.IsDir) folders++;

                    var why = pointedTo.Any(p => Same(p, path) || (e.IsDir && Guard.Inside(p, path))) ? (e.IsDir ? "A Shortcut Uses This Folder" : "A Shortcut Points To It") : e.IsDir ? WhyLeaveFolder(e, path, checks, names, ref inside, ctx.Cancel) : WhyLeaveFile(e, x.Kind, desktop, names);
                    if (why == null) why = checks.Used(path);
                    if (why == null && inside.Newest > nowTicks - 2 * hour && inside.Newest < nowTicks + 2 * hour) why = "Changed In The Last 2 Hours";
                    if (why != null) { left.Add(new Skip { path = path, reason = why }); continue; }

                    var c = library.Decide(x, e.IsDir, root) ?? (e.IsDir ? FolderByKind(inside, x) : library.ByKind(x.Kind, e.Name, root, inside.Newest < nowTicks - 7 * 24 * hour));
                    if (c == null) { left.Add(new Skip { path = path, reason = "No Better Place Found" }); continue; }
                    var move = new Move { From = path, To = c.Folder + "\\" + e.Name, IsFolder = e.IsDir }; Ready r; int error;
                    why = checks.Refuse(move, false, out r); if (why == null && (error = Probe(path, e.IsDir, 1)) != 0) why = Explain(error, e.IsDir);
                    if (why != null) { left.Add(new Skip { path = path, reason = why }); continue; }

                    if (r.Numbered && checks.Reserved.Contains(move.To)) move.To = r.To;
                    checks.Reserved.Add(r.To);
                    var note = r.Numbered ? "A file with this name is already there. If both are the same this one stays, otherwise it gets a number."
                        : x.Kind == "video" || x.Kind == "audio" ? "If an editing project uses this file, the project will ask where it went."
                        : e.IsDir ? "If a program uses this folder, it will not find it in the new place."
                        : c.Note ?? (desktop ? "It is on your Desktop, maybe because you still need it there." : c.Sure ? null : "This is a guess from the name only.");
                    bool sure = note == null && c.Sure; var id = Guid.NewGuid().ToString("N").Substring(0, 12); keep[id] = new Kept { DisplayedTarget = r.To, Move = move, Size = e.Length, Written = e.Written };
                    var group = c.How == "kind" || c.Place.Sorts ? "Sorted By Type" : c.Folder.Substring(RootOf(c.Folder).Length + 1).Split('\\')[0];
                    suggestions.Add(id, new KeyValuePair<string, object>(group, new
                    {
                        id, name = e.Name, path, bytes = inside.Bytes, isFolder = e.IsDir, modifiedAt = MsOf(e.Written), to = r.To, toLabel = ShowPath(c.Folder), group,
                        reason = c.Reason, risk = sure ? "none" : "check", riskNote = note, preselected = sure, how = c.How, newFolder = c.IsNew
                    }));
                }
            }
            var movingFolders = keep.Values.Where(k => k.Move.IsFolder).Select(k => k.Move.From).ToList();
            foreach (var pair in keep.Where(p => !p.Value.Move.IsFolder && movingFolders.Any(f => Guard.Inside(p.Value.Move.To, f))).ToList())
            {
                left.Add(new Skip { path = pair.Value.Move.From, reason = "Its Folder Is Waiting To Be Sorted" });
                keep.Remove(pair.Key); suggestions.Remove(pair.Key);
            }
            lock (Gate) _latest = keep;
            return new
            {
                scannedAt = Time.NowMs, looseCount = files, looseBytes = bytes, looseFolders = folders,
                suggestions = suggestions.Values.OrderBy(s => s.Key == "Sorted By Type").ThenBy(s => s.Key, StringComparer.OrdinalIgnoreCase).Select(s => s.Value).ToList(),
                leftAlone = left.Select(s => new { name = NameOf(s.path), s.path, s.reason }).ToList()
            };
        }

        // Moves what the owner ticked. Only things from the latest list, and only while they are still the way they were shown.
        static object ApplyChosen(List<string> ids, RpcContext ctx)
        {
            Dictionary<string, Kept> latest; lock (Gate) latest = _latest;
            if (ids == null || ids.Count == 0) throw new UserError("Nothing is selected.");
            var skipped = new List<Skip>(); var moves = new List<Move>();
            foreach (var id in ids.Distinct())
            {
                Kept k; if (!latest.TryGetValue(id, out k)) { skipped.Add(new Skip { path = "", reason = "Not In The Latest List" }); continue; }
                var now = Look(k.Move.From);
                if (now.There && !k.Move.IsFolder && (now.Size != k.Size || now.Written != k.Written)) { skipped.Add(new Skip { path = k.Move.From, reason = "Changed Since The Last Look" }); continue; }
                moves.Add(k.Move);
            }
            if (moves.Count == 0 && skipped.All(s => s.path == "")) throw new UserError("This list is out of date. Look again first.");
            var r = moves.Count == 0 ? new MoveResult() : Apply(moves.OrderBy(m => m.IsFolder).ToList(), "Organized Files", ctx);
            r.skipped.InsertRange(0, skipped);
            return r;
        }

        // ---- What stays where it is -----------------------------------------------------------------------------------

        static string WhyLeaveFile(Entry e, string kind, bool desktop, HashSet<string> names)
        {
            if (kind == "shortcut") return "Shortcut";
            if (kind == "partial") return "Download Not Finished";
            if (e.Name.StartsWith("~")) return "Temporary File";
            if (e.IsLink) return "It Is A Link";
            if (e.IsCloud) return "Cloud File";
            if (kind == "code" || kind == "settings" || IsMarker(e.Name) || e.Name[0] == '.') return "Code Or Settings File";
            var never = Untouchable(e.Name); if (never != null) return never;
            if (kind == "editing") return "An Editing Project";
            if (kind == "installer" && desktop) return "A Program Kept On The Desktop";
            if (kind == "web" && names.Contains(e.Name.Substring(0, e.Name.LastIndexOf('.')) + "_files")) return "Saved Web Page With Its Own Folder";
            return null;
        }

        struct Contents { public long Bytes, Newest; public string Kind; public bool Album; }     // Kind: what most of it is. Album: most pictures come from a camera or phone

        static readonly Regex CameraName = new Regex(@"^(img|dsc|pxl|mvimg|vid|mvi|dji|gopr|g[hx]\d|c\d{4}|p\d{6}|fb_img|received|whatsapp|viber|screenshot|photo[ _-]?\d|\d{8}[ _-]\d|\d{9,})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        static string WhyLeaveFolder(Entry folder, string path, Checks checks, HashSet<string> names, ref Contents inside, CancellationToken cancel)
        {
            if (folder.IsLink) return "It Is A Link";
            if (folder.Name[0] == '.') return "Code Or Settings File";
            if (checks.InSession(path)) return "Used By Claude Or Codex";
            if (folder.Name.EndsWith("_files", StringComparison.OrdinalIgnoreCase) && (names.Contains(folder.Name.Substring(0, folder.Name.Length - 6) + ".html") || names.Contains(folder.Name.Substring(0, folder.Name.Length - 6) + ".htm"))) return "Saved Web Page With Its Own Folder";
            var kinds = new Dictionary<string, int>(); int seen = 0, camera = 0; string why = null; var todo = new Stack<string>(); todo.Push(path); inside.Bytes = 0;
            while (todo.Count > 0 && seen < 50000)
            {
                cancel.ThrowIfCancellationRequested();
                var p = todo.Pop(); var list = Disk.List(p); if (list == null) return "Holds A Folder That Cannot Be Opened";
                if (list.Any(e => IsMarker(e.Name))) return "Holds A Project";
                if (IsWebsite(list)) return "Holds A Website";
                if (IsProgram(list)) why = "Holds A Program";
                foreach (var e in list)
                {
                    seen++; if (e.IsCloud) return "Holds Cloud Files";
                    if (e.IsDir) { if (!e.IsLink) todo.Push(p + "\\" + e.Name); continue; }
                    inside.Bytes += e.Length; inside.Newest = Math.Max(inside.Newest, e.Written);
                    string kind; if (!Kinds.TryGetValue(ExtensionOf(e.Name).TrimStart('.'), out kind)) kind = ""; int n; kinds.TryGetValue(kind, out n); kinds[kind] = n + 1;
                    if (kind == "picture" && CameraName.IsMatch(e.Name)) camera++;
                    if (why == null && Untouchable(e.Name) == Database) why = "Holds A Database"; if (kind == "editing" && why == null) why = "Holds An Editing Project";
                    if (why == null) why = checks.Used(p + "\\" + e.Name);
                }
            }
            int code; if (why == null && kinds.TryGetValue("code", out code) && code >= 3 && code >= .2 * kinds.Values.Sum()) why = "Holds Program Code";
            var most = kinds.OrderByDescending(k => k.Value).FirstOrDefault(); inside.Kind = most.Value > 0 && most.Value >= .8 * kinds.Values.Sum() ? most.Key : ""; inside.Album = camera >= .5 * most.Value;
            return why;
        }

        // A folder full of videos, audio or photos goes to that Windows folder as it is. Other pictures (drawings, screens, exports) are usually part of some work.
        static Choice FolderByKind(Contents inside, Label x)
        {
            if (inside.Kind != "picture" && inside.Kind != "video" && inside.Kind != "audio") return null;
            string says; if (inside.Kind == "picture" && !inside.Album && !x.Words.Keys.Any(w => w.StartsWith("photo") || w.StartsWith("album") || (KindWords.TryGetValue(w, out says) && (says == "picture" || says == "screenshot")))) return null;
            return new Choice { Folder = Library.HomeOf(inside.Kind), How = "kind", Reason = "Almost everything in it is " + (inside.Kind == "picture" ? "a picture." : inside.Kind == "video" ? "a video." : "audio.") };
        }

        static string ShowPath(string folder)
        {
            var root = Where.All.Where(r => Same(folder, r) || Guard.Inside(folder, r)).OrderByDescending(r => r.Length).First();
            var name = Same(root, Where.Desktop) ? "Desktop" : Same(root, Where.Documents) ? "Documents" : Same(root, Where.Downloads) ? "Downloads" : Same(root, Where.Pictures) ? "Pictures" : Same(root, Where.Videos) ? "Videos" : "Music";
            return folder.Length <= root.Length ? name : name + " › " + folder.Substring(root.Length + 1).Replace("\\", " › ");
        }

        // ---- Shortcuts -----------------------------------------------------------------------------------------------

        // Everything in the personal folders that a shortcut on the Desktop, in the Start menu or on the taskbar needs, and the names of the shortcuts.
        static List<string> ReadShortcuts(out List<string> programs, CancellationToken cancel)
        {
            var paths = new List<string>(); programs = new List<string>(); var todo = new Stack<string>(Where.ShortcutFolders.Where(f => !string.IsNullOrEmpty(f)));
            while (todo.Count > 0)
            {
                cancel.ThrowIfCancellationRequested();
                var folder = todo.Pop().TrimEnd('\\');
                foreach (var e in Disk.List(folder) ?? new List<Entry>())
                {
                    if (e.IsDir) { if (!e.IsLink && !Same(folder, Where.Desktop)) todo.Push(folder + "\\" + e.Name); continue; }
                    if (!e.Name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || e.Length > 1 << 20) continue;
                    programs.Add(e.Name.Substring(0, e.Name.Length - 4));
                    try { paths.AddRange(PathsInShortcut(File.ReadAllBytes(folder + "\\" + e.Name))); } catch (Exception x) when (x is IOException || x is UnauthorizedAccessException) { }
                }
            }
            // The Desktop itself is the working folder of some shortcuts. That says nothing about what is on it.
            return paths.Select(p => { try { return Environment.ExpandEnvironmentVariables(p).Replace('/', '\\').TrimEnd('\\', ' '); } catch (ArgumentException) { return ""; } }).Where(p => RootOf(p) != null && !Where.All.Any(r => Same(r, p))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        // The target, working folder and arguments, straight from the file (the format is public: MS-SHLLINK). Asking Windows takes a quarter of a
        // second for each one, and it may go looking for a target that is gone.
        static List<string> PathsInShortcut(byte[] b)
        {
            var found = new List<string>();
            try
            {
                if (b.Length < 76 || BitConverter.ToInt32(b, 0) != 76) return found;
                uint has = BitConverter.ToUInt32(b, 20); int p = 76; bool wide = (has & 0x80) != 0;
                if ((has & 1) != 0) p += 2 + BitConverter.ToUInt16(b, p);        // the target in a form only the shell reads; the same path follows as text
                if ((has & 2) != 0)
                {
                    int size = BitConverter.ToInt32(b, p), header = BitConverter.ToInt32(b, p + 4);
                    if ((BitConverter.ToInt32(b, p + 8) & 1) != 0) found.Add(header >= 36 ? Zero(b, p + BitConverter.ToInt32(b, p + 28), true) + Zero(b, p + BitConverter.ToInt32(b, p + 32), true) : Zero(b, p + BitConverter.ToInt32(b, p + 16), false) + Zero(b, p + BitConverter.ToInt32(b, p + 24), false));
                    p += size;
                }
                foreach (var part in new uint[] { 4, 8, 16, 32, 64 })       // description, relative path, working folder, arguments, icon
                {
                    if ((has & part) == 0) continue;
                    int n = BitConverter.ToUInt16(b, p); var text = wide ? Encoding.Unicode.GetString(b, p + 2, n * 2) : OldText.GetString(b, p + 2, n); p += 2 + (wide ? n * 2 : n);
                    if (part == 16) found.Add(text); else if (part == 32) foreach (Match m in Regex.Matches(text, @"[A-Za-z]:[\\/][^""<>|*?\r\n]+")) found.Add(m.Value);
                }
                for (int size; p + 8 <= b.Length && (size = BitConverter.ToInt32(b, p)) >= 8; p += size) if (BitConverter.ToUInt32(b, p + 4) == 0xA0000001 && size == 0x314) found.Add(Zero(b, p + 268, true));      // a target with %variables% in it
            }
            catch (ArgumentException) { }       // damaged: use what was readable
            return found;
        }
        static string Zero(byte[] b, int at, bool wide)
        {
            if (at < 0 || at > b.Length) return "";
            int end = at; if (wide) while (b.Length > end + 1 && (b[end] != 0 || b[end + 1] != 0)) end += 2; else while (b.Length > end && b[end] != 0) end++;
            return (wide ? Encoding.Unicode : OldText).GetString(b, at, end - at);
        }

        // The code page of this Windows. Not Encoding.Default: this program itself runs as UTF-8.
        static readonly Encoding OldText = FindOldText();
        static Encoding FindOldText()
        {
            try { using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Nls\CodePage")) return Encoding.GetEncoding(int.Parse((string)k.GetValue("ACP"), CultureInfo.InvariantCulture)); }
            catch { return Encoding.GetEncoding(1252); }
        }

        // ---- Windows -------------------------------------------------------------------------------------------------

        const string FolderTaken = "A Folder With This Name Is Already There";
        const uint Archive = 0x20, ReadAttributes = 0x80, WriteAttributes = 0x100, DeleteAccess = 0x10000, ItselfAlsoFolders = 0x02200000;

        [StructLayout(LayoutKind.Sequential, Pack = 4)] struct HandleInfo { public uint Attr; public long Created, Accessed, Written; public uint Volume, SizeHigh, SizeLow, Links, IdHigh, IdLow; }
        [StructLayout(LayoutKind.Sequential)] struct BasicInfo { public long Created, Accessed, Written, Changed; public uint Attr; }
        [StructLayout(LayoutKind.Sequential)] struct TagInfo { public uint Attr, Tag; }
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetFileInformationByHandle(SafeFileHandle h, out HandleInfo info);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetFileInformationByHandleEx(SafeFileHandle h, int infoClass, out TagInfo info, int size);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetFileInformationByHandle(SafeFileHandle h, int infoClass, ref BasicInfo info, int size);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool CreateDirectoryW(string path, IntPtr security);
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool K32EnumProcesses([Out] int[] ids, int bytes, out int needed);
        [DllImport("kernel32.dll", SetLastError = true)] static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int id);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool QueryFullProcessImageNameW(SafeProcessHandle h, uint flags, StringBuilder name, ref int size);

        sealed class Info
        {
            public int Error; public uint Attr, Tag, Volume; public ulong Id; public long Created, Written, Size;
            public bool There { get { return Error == 0; } }
            public bool Missing { get { return Error == 2 || Error == 3; } }
            public bool IsDir { get { return (Attr & Native.Directory) != 0; } }
            public bool IsLink { get { return (Attr & Native.ReparsePoint) != 0 && !Native.IsCloudTag(Tag); } }
            public bool IsCloud { get { return (Attr & Native.CloudMask) != 0 || ((Attr & Native.ReparsePoint) != 0 && Native.IsCloudTag(Tag)); } }
        }

        // What is at a path, without following a link and without disturbing a program that has it open.
        static Info Look(string path)
        {
            using (var h = Native.CreateFileW(Native.Long(path), ReadAttributes, 7, IntPtr.Zero, 3, ItselfAlsoFolders, IntPtr.Zero))
            {
                HandleInfo i; if (h.IsInvalid || !GetFileInformationByHandle(h, out i)) return new Info { Error = Math.Max(1, Marshal.GetLastWin32Error()) };
                TagInfo t = default(TagInfo); if ((i.Attr & Native.ReparsePoint) != 0) GetFileInformationByHandleEx(h, 9, out t, Marshal.SizeOf(typeof(TagInfo)));
                return new Info { Attr = i.Attr, Tag = t.Tag, Volume = i.Volume, Id = (ulong)i.IdHigh << 32 | i.IdLow, Created = i.Created, Written = i.Written, Size = (long)((ulong)i.SizeHigh << 32 | i.SizeLow) };
            }
        }

        // Zero leaves a value as it is.
        static bool SetInfo(string path, long created, long written, uint attr)
        {
            using (var h = Native.CreateFileW(Native.Long(path), WriteAttributes, 7, IntPtr.Zero, 3, ItselfAlsoFolders, IntPtr.Zero))
            {
                var b = new BasicInfo { Created = created, Written = written, Attr = attr };
                return !h.IsInvalid && SetFileInformationByHandle(h, 0, ref b, Marshal.SizeOf(typeof(BasicInfo)));
            }
        }
        static uint Settable(uint attr) { attr &= 0x2127; return attr == 0 ? 0x80 : attr; }       // read-only, hidden, system, archive, temporary, not indexed; 0x80 = none of them

        // Windows gives a file the creation date of another one that had the same name in the same folder moments ago. Put its own back.
        static void KeepCreated(string path, ulong id, long created) { var now = Look(path); if (now.There && now.Id == id && now.Created != created) SetInfo(path, created, 0, 0); }

        // Asks for a file for ourselves alone, for a moment. Windows says no while any program has it open, also one that would let it be moved.
        // A folder is only asked for the right to move it: Windows itself refuses to move one while something inside is open.
        static int Probe(string path, bool folder, int tries)
        {
            for (int i = 1; ; i++)
            {
                using (var h = Native.CreateFileW(Native.Long(path), DeleteAccess, folder ? 7u : 0u, IntPtr.Zero, 3, ItselfAlsoFolders, IntPtr.Zero))
                {
                    if (!h.IsInvalid) return 0;
                    int error = Marshal.GetLastWin32Error(); if (error != 32 || i >= tries) return error;
                }
                Thread.Sleep(60 * i);
            }
        }

        // A virus scanner or the search index can hold something for a moment, so a few short new tries.
        static int Rename(string from, string to)
        {
            for (int i = 0; ; i++)
            {
                if (Disk.MoveFileExW(Native.Long(from), Native.Long(to), 0)) return 0;
                int error = Marshal.GetLastWin32Error(); if (i == 3 || (error != 5 && error != 32 && error != 33)) return error;
                Thread.Sleep(100 << i);
            }
        }

        static string Explain(int error, bool folder)
        {
            switch (error)
            {
                case 2: case 3: return "Not There Anymore";
                case 5: return folder ? "Something Inside Is Open, Or Windows Did Not Allow It" : "Windows Did Not Allow It";
                case 17: return "On Another Drive";
                case 32: case 33: return "Open In Another Program";
                case 80: case 183: return "The Name Is Already Taken There";
                case 206: return "The New Path Is Too Long";
                default: return "Windows Error " + error;
            }
        }

        // Null when one of them cannot be read.
        static bool? SameContent(string a, string b, CancellationToken cancel)
        {
            using (var ha = Native.CreateFileW(Native.Long(a), 0x80000000, 7, IntPtr.Zero, 3, 0x08000000, IntPtr.Zero))
            using (var hb = Native.CreateFileW(Native.Long(b), 0x80000000, 7, IntPtr.Zero, 3, 0x08000000, IntPtr.Zero))
            {
                if (ha.IsInvalid || hb.IsInvalid) return null;
                try
                {
                    using (var fa = new FileStream(ha, FileAccess.Read, 1)) using (var fb = new FileStream(hb, FileAccess.Read, 1))
                    {
                        if (fa.Length != fb.Length) return false;
                        byte[] x = new byte[1 << 20], y = new byte[1 << 20];
                        while (true)
                        {
                            cancel.ThrowIfCancellationRequested();
                            int n = Fill(fa, x), m = Fill(fb, y);
                            if (n != m) return false;
                            for (int i = 0; i < n; i++) if (x[i] != y[i]) return false;
                            if (n < x.Length) return true;
                        }
                    }
                }
                catch (IOException) { return null; }
            }
        }
        static int Fill(FileStream f, byte[] buffer) { int n = 0, got; while (n < buffer.Length && (got = f.Read(buffer, n, buffer.Length - n)) > 0) n += got; return n; }

        static List<string> RunningPrograms()
        {
            var list = new List<string>(); var ids = new int[4096]; int bytes;
            if (!K32EnumProcesses(ids, ids.Length * 4, out bytes)) return list;
            var sb = new StringBuilder(2048);
            foreach (var id in ids.Take(bytes / 4).Where(x => x > 4))
                using (var h = OpenProcess(0x1000, false, id))      // the least Windows can be asked for; refused for a few system processes
                {
                    int size = sb.Capacity; if (!h.IsInvalid && QueryFullProcessImageNameW(h, 0, sb, ref size)) list.Add(sb.ToString(0, size));
                }
            return list;
        }

        // Folders that Claude and Codex list as places they worked in. Only the folder names are used.
        static List<string> ReadSessionFolders()
        {
            var list = new List<string>();
            var claude = Json.Load(Path.Combine(Known.Home, ".claude.json")); object projects;
            if (claude != null && claude.Raw.TryGetValue("projects", out projects) && projects is Dictionary<string, object>) list.AddRange(((Dictionary<string, object>)projects).Keys);
            try
            {
                var codex = Path.Combine(Known.Home, @".codex\config.toml");
                if (File.Exists(codex)) foreach (Match m in Regex.Matches(File.ReadAllText(codex), @"^\s*\[projects\.(?:'([^'\r\n]+)'|""([^""\r\n]+)"")\]", RegexOptions.Multiline)) list.Add(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value.Replace(@"\\", @"\"));
            }
            catch (Exception e) { Log.Error("organizer", e); }
            return list.Select(x => x.Replace('/', '\\').TrimEnd('\\')).Where(x => RootOf(x) != null).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        // Folders Windows keeps track of by itself, such as Pictures\Screenshots.
        static List<string> WindowsFolders()
        {
            var list = new List<string>();
            try
            {
                using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders"))
                    if (k != null) foreach (var n in k.GetValueNames()) { var v = k.GetValue(n) as string; if (!string.IsNullOrEmpty(v) && v.Length > 3) list.Add(v.TrimEnd('\\')); }
            }
            catch (Exception e) { Log.Error("organizer", e); }
            return list;
        }

        // ---- Paths. System.IO.Path refuses long ones, these do not. --------------------------------------------------

        static string ParentOf(string path) { return path.Substring(0, path.LastIndexOf('\\')); }
        static string NameOf(string path) { return path.Substring(path.LastIndexOf('\\') + 1); }
        static bool Same(string a, string b) { return a != null && b != null && string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase); }
        static string RootOf(string path) { return Where.All.Where(r => Guard.Inside(path, r)).OrderByDescending(r => r.Length).FirstOrDefault(); }
        static string Count(int n, string what) { return n + " " + what + (n == 1 ? "" : "s"); }

        static string ExtensionOf(string name)
        {
            int dot = name.LastIndexOf('.'); if (dot <= 0 || name.Length - dot > 12 || name.IndexOf(' ', dot) >= 0) return "";      // "Notes v2. Second try" has none
            int two = dot > 1 ? name.LastIndexOf('.', dot - 1) : -1;
            return name.Substring(two > 0 && string.Equals(name.Substring(two, dot - two), ".tar", StringComparison.OrdinalIgnoreCase) ? two : dot);
        }
        static string Numbered(string path, int n) { var name = NameOf(path); var x = ExtensionOf(name); return ParentOf(path) + "\\" + name.Substring(0, name.Length - x.Length) + " (" + n + ")" + x; }
    }
}
