using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Runtime.InteropServices;

namespace LaptopCare
{
    public static partial class Organizer
    {
        // Only the reviewed list in this user's private data folder is eligible.
        // The window receives paths for display, but can send back only a one-time review id.
        internal sealed class SavedPlan
        {
            const string Title = "Organized Saved Plan";
            const int MaxBytes = 8388608;
            readonly object gate = new object();
            string ticket;
            List<Move> reviewed;
            Dictionary<string,string> stamps;
            bool applying;
            internal static string PlanFile { get { return Path.Combine(AppInfo.DataDir, "organizer-plan.dat"); } }
            static readonly byte[] Purpose = Encoding.UTF8.GetBytes("PC Care Organizer v1");

            // The UI can submit only IDs issued by the most recent scan. The plan never
            // accepts arbitrary source or destination paths from a web message or import.
            internal object Save(List<string> ids, bool replace)
            {
                lock (gate)
                {
                    if (applying) throw new UserError("The plan is running. Wait for it to finish.");
                    var reason=blocked();
                    if (reason!=null) throw new UserError(reason);
                    if (ids==null || ids.Count==0) throw new UserError("Select at least one item.");
                    Dictionary<string,Kept> scan;
                    lock (Gate) scan=_latest;
                    var moves=new List<Move>();
                    foreach (string id in ids.Distinct())
                    {
                        Kept item;
                        if (!scan.TryGetValue(id,out item)) throw new UserError("Look again before saving this list.");
                        var m=item.Move;
                        var info=Look(m.From);
                        if (!info.There || info.IsLink || info.IsCloud || info.IsDir!=m.IsFolder ||
                            info.Written!=item.Written || (!m.IsFolder && info.Size!=item.Size))
                            throw new UserError("An item changed. Look again before saving.");
                        moves.Add(new Move { From=m.From, To=item.DisplayedTarget, IsFolder=m.IsFolder, ExactTarget=true });
                    }
                    var path=PlanFile;
                    bool exists=File.Exists(path);
                    if (exists && (!replace || !FileSafety.DirectPath(path,Disk.RealPath(path))))
                        throw new UserError("Check the existing saved plan before replacing it.");
                    var previous=Journal.Entries().FirstOrDefault(e=>e.Str("title")==Title)?.Str("id");
                    var data=Encoding.UTF8.GetBytes(Json.Write(new {previous, moves=moves.OrderBy(m=>m.IsFolder).ToArray()}));
                    if (data.Length>MaxBytes-4096) throw new UserError("Select fewer items to save at once.");
                    var bytes=ProtectedData.Protect(data,Purpose,DataProtectionScope.CurrentUser);
                    var tmp=path+"."+Guid.NewGuid().ToString("N");
                    using (var f=new FileStream(tmp,FileMode.CreateNew,FileAccess.Write)) { f.Write(bytes,0,bytes.Length); f.Flush(true); }
                    if (exists) File.Replace(tmp,path,null); else File.Move(tmp,path);
                    ticket=null; reviewed=null; stamps=null;
                    return new {count=moves.Count};
                }
            }

            static Args ReadPlan()
            {
                try
                {
                    if (!FileSafety.DirectPath(PlanFile,Disk.RealPath(PlanFile)) || new FileInfo(PlanFile).Length>MaxBytes)
                        throw new UserError("The saved plan is not in its original location.");
                    var bytes=ProtectedData.Unprotect(File.ReadAllBytes(PlanFile),Purpose,DataProtectionScope.CurrentUser);
                    return new Args(Json.Parse(Encoding.UTF8.GetString(bytes)));
                }
                catch (Exception e) when (e is CryptographicException || e is IOException || e is UnauthorizedAccessException)
                {
                    throw new UserError("The plan could not be read. Save a new plan from Other Suggestions.");
                }
            }

            internal static List<Move> Load()
            {
                var list=ReadPlan().List("moves").Select(x=>new Move {
                    From=x.Str("From"), To=x.Str("To"), IsFolder=x.Bool("IsFolder"), ExactTarget=true
                }).ToList();
                if (list.Count==0 || list.Any(m=>string.IsNullOrEmpty(m.From) || string.IsNullOrEmpty(m.To) ||
                    RootOf(m.From)==null || RootOf(m.To)==null) ||
                    list.Select(m=>m.To).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=list.Count)
                    throw new UserError("The saved plan no longer matches your folders. Review Other Suggestions.");
                return list;
            }

            // Read line power, charge and flags in one Windows snapshot. Charging and AC are distinct.
            [StructLayout(LayoutKind.Sequential)]
            struct PowerStatus { public byte Ac, Flags, Percent, Saver; public int SecondsLeft, SecondsFull; }
            [DllImport("kernel32.dll")] static extern bool GetSystemPowerStatus(out PowerStatus status);

            internal sealed class PowerGate
            {
                bool needsOutlet;
                internal string Note { get; private set; }
                internal void Reset() { needsOutlet=false; Note=null; }
                internal string Check()
                {
                    PowerStatus p;
                    return Check(GetSystemPowerStatus(out p), p.Ac, p.Flags, p.Percent);
                }
                internal string Check(bool known, int ac, int flags, int percent)
                {
                    if (!known || flags==255) return "Windows could not confirm the power status. Check again before moving.";
                    if ((flags & 128) != 0) return needsOutlet ? "Battery status changed. Check the plan again." : null;
                    if (percent>100) return "Windows could not read the battery level. Check again before moving.";
                    if (percent<4) return "The battery is below 4%. Charge it to at least 4% and check again.";
                    if (percent<=5 || (flags & 4)!=0) needsOutlet=true;
                    if (!needsOutlet) return null;
                    if (ac!=1) return "PC Care needs confirmed outlet power for this move. Plug in and check again.";
                    Note="Battery at "+percent+"%. Keep the laptop plugged in. If Windows reports a loss of outlet power, PC Care will stop before the next item.";
                    return null;
                }
            }

            static string Blocked()
            {
                if (new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
                    return "Open PC Care normally from Start to use this plan.";
                var dir=AppInfo.DataDir;
                if (!FileSafety.DirectPath(Path.Combine(Known.Local,"Laptop Care"),dir) ||
                    !FileSafety.DirectPath(dir,Disk.RealPath(dir)) ||
                    new[]{"organizer","history.jsonl"}.Select(n=>Path.Combine(dir,n)).Any(f=>Disk.Exists(f) && !FileSafety.DirectPath(f,Disk.RealPath(f))))
                    return "The Undo folder is unavailable. Open PC Care normally from Start.";
                return null;
            }

            readonly Func<List<Move>> load;
            readonly Func<string> blocked;
            readonly PowerGate power;
            internal SavedPlan(Func<List<Move>> load, Func<string> blocked, PowerGate power=null) { this.load=load; this.blocked=blocked; this.power=power; }
            string CheckReady() { return power?.Check() ?? blocked(); }

            internal static void Bind()
            {
                var saved = new SavedPlan(Load, Blocked, new PowerGate());
                Rpc.On("organizer.savePlan", (a,c) => saved.Save(a.Strings("ids"),a.Bool("replace")));
                Rpc.On("organizer.saved", (a,c) => File.Exists(PlanFile) ? saved.Status() : new {available=false});
                Rpc.On("organizer.reviewSaved", (a,c) => saved.Review(c));
                Rpc.On("organizer.applySaved", (a,c) => saved.Run(a.Str("reviewId"),c));
            }

            static Args Pending(List<Args> entries, Args original)
            {
                if (original==null) return null;
                var batch=original.Obj("undoData").Str("batch");
                return entries.FirstOrDefault(e=>e.Str("undoType")=="organize" && !e.Has("undoneAt") && e.Obj("undoData").Str("batch")==batch);
            }

            internal object Status()
            {
                var entries=Journal.Entries();
                var original=entries.FirstOrDefault(e=>e.Str("title")==Title && e.Str("undoType")=="organize");
                // Saving a different plan leaves earlier batches accessible in History.
                if (original!=null && File.Exists(PlanFile))
                {
                    try { if (ReadPlan().Str("previous")==original.Str("id")) original=null; }
                    catch (UserError) { original=null; }
                }
                var pending=Pending(entries,original);
                return new { available=true, historyId=pending?.Str("id"), count=pending?.Int("count") ?? 0,
                    restored=original!=null && pending==null, blocked=blocked() };
            }

            // Include nested names, sizes and change times. A folder may gain a file during review.
            static string Stamp(Move m, CancellationToken cancel)
            {
                var i=Look(m.From);
                if (!i.There || i.IsLink || i.IsCloud || i.IsDir!=m.IsFolder) return null;
                var s=new StringBuilder().Append(i.Volume).Append('|').Append(i.Id).Append('|').Append(i.Created)
                    .Append('|').Append(i.Written).Append('|').Append(i.Size);
                if (!m.IsFolder) return s.ToString();
                var todo=new Stack<string>(); todo.Push(m.From);
                while(todo.Count>0)
                {
                    cancel.ThrowIfCancellationRequested();
                    var folder=todo.Pop(); var items=Disk.List(folder);
                    if (items==null) return null;
                    foreach(var e in items.OrderBy(x=>x.Name,StringComparer.Ordinal))
                    {
                        if(e.IsLink || e.IsCloud) return null;
                        var path=folder+"\\"+e.Name;
                        s.Append('|').Append(path).Append('|').Append(e.Attr).Append('|').Append(e.Length).Append('|').Append(e.Created).Append('|').Append(e.Written);
                        if(e.IsDir) todo.Push(path);
                    }
                }
                using(var sha=SHA256.Create()) return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(s.ToString())));
            }

            static MoveResult Check(List<Move> moves, RpcContext ctx)
            {
                return Preview(moves,new RpcContext {Cancel=ctx.Cancel});
            }

            internal object Review(RpcContext ctx)
            {
                lock(gate)
                {
                    if(applying) throw new UserError("The plan is already running.");
                    ticket=null; reviewed=null; stamps=null;
                    var list=load(); var check=Check(list,ctx);
                    var issues=check.skipped.Concat(check.warnings).GroupBy(x=>x.path,StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(g=>g.Key,g=>g.First().reason,StringComparer.OrdinalIgnoreCase);
                    var now=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
                    foreach(var m in list)
                    {
                        ctx.Cancel.ThrowIfCancellationRequested();
                        if(issues.ContainsKey(m.From)) continue;
                        var s=Stamp(m,ctx.Cancel);
                        if(s==null) issues[m.From]="Unavailable Or Linked Item"; else now.Add(m.From,s);
                    }
                    power?.Reset();
                    var reason=CheckReady();
                    if(issues.Count==0 && check.moved==list.Count && check.renamed.Count==0 && reason==null)
                    {
                        ticket=Guid.NewGuid().ToString("N"); reviewed=list; stamps=now;
                    }
                    return new {reviewId=ticket, bytes=check.bytes, blocked=reason, powerNote=power?.Note, issues=issues.Count,
                        items=list.Select(m=>new {path=m.From,to=m.To,isFolder=m.IsFolder,reason=issues.ContainsKey(m.From)?issues[m.From]:null}).ToList()};
                }
            }

            internal MoveResult Run(string id,RpcContext ctx)
            {
                List<Move> moves; Dictionary<string,string> before;
                lock(gate)
                {
                    if(applying || ticket==null || ticket!=id) throw new UserError("Review the saved plan again first.");
                    applying=true; moves=reviewed; before=stamps; ticket=null; reviewed=null; stamps=null;
                }
                try
                {
                    var reason=CheckReady(); if(reason!=null) throw new UserError(reason);
                    var current=load();
                    if (!current.Select(x=>x.From+"|"+x.To).SequenceEqual(moves.Select(x=>x.From+"|"+x.To)))
                        throw new UserError("The list changed. Review it again.");
                    var check=Check(moves,ctx);
                    if(check.moved!=moves.Count || check.warnings.Count!=0 || check.renamed.Count!=0 || check.skipped.Count!=0 ||
                        moves.Any(m=>Stamp(m,ctx.Cancel)!=before[m.From]))
                        throw new UserError("Something changed after the review. Nothing was moved. Review the plan again.");
                    reason=CheckReady(); if(reason!=null) throw new UserError(reason);
                    ctx.Cancel.ThrowIfCancellationRequested();
                    foreach (var m in moves)
                        m.Verify=()=>CheckReady() ?? (Stamp(m,ctx.Cancel)==before[m.From] ? null : "Changed Since The Review");
                    return Apply(moves,Title,ctx);
                }
                finally { lock(gate) applying=false; }
            }
        }
    }
}