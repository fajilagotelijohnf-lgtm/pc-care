using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;

namespace LaptopCare
{
    static class PlanTest
    {
        static void Check(bool ok, string label)
        {
            if (!ok) throw new Exception(label);
            Console.WriteLine("Passed: "+label);
        }
        static bool Refused(Action action)
        {
            try { action(); return false; } catch (UserError) { return true; }
        }
        static Args Read(object value) { return new Args(Json.Parse(Json.Write(value))); }
        static int Main()
        {
            string root=Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),"pc-care-"+Guid.NewGuid().ToString("N"))).FullName;
            root=Known.LongName(root);
            Func<string,string> folder=n=>Directory.CreateDirectory(Path.Combine(root,n)).FullName;
            AppInfo.DataDir=folder("data");
            Organizer.Where=new Organizer.Places {
                Desktop=folder("Desktop"), Downloads=folder("Downloads"), Documents=folder("Documents"),
                Pictures=folder("Pictures"), Videos=folder("Videos"), Music=folder("Music"),
                ShortcutFolders=new[]{folder("Links")}, SessionFolders=()=>new List<string>()
            };
            Explorer.At=new Explorer.Places {Personal=Organizer.Where.All, Documents=Organizer.Where.Documents,
                Local=folder("Local"), Roaming=folder("Roaming")};
            Journal.Register(); Organizer.Register();
            var c=new RpcContext();
            foreach (var name in new[]{@"Documents\Club\Meeting Notes 2024-01.xlsx",
                @"Downloads\Meeting Notes 2024-02.xlsx",@"Downloads\Meeting Notes 2024-03.xlsx",
                @"Downloads\Trip\IMG_1.jpg"})
            {
                string file=Path.Combine(root,name);
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                File.WriteAllText(file,name);
                File.SetCreationTime(file,new DateTime(2023,1,1));
                File.SetLastWriteTime(file,new DateTime(2023,1,1));
            }
            var suggestions=Rpc.Ask("organizer.scan").List("suggestions");
            Check(suggestions.Count>=2,"test suggestions");
            var ids=suggestions.Select(a=>a.Str("id")).ToList();
            var power=new Organizer.SavedPlan.PowerGate();
            int ac=1;
            Func<Organizer.SavedPlan> reopen=()=>new Organizer.SavedPlan(Organizer.SavedPlan.Load,()=>power.Check(true,ac,6,4));
            var s=reopen();
            Check(Refused(()=>s.Save(new List<string>{root},false)),"arbitrary paths refused");
            s.Save(ids,false);
            Check(Refused(()=>s.Save(ids,false)),"replacement requires consent");
            Check(suggestions.All(a=>Disk.Exists(a.Str("path"))),"saving does not move");
            s=reopen();
            Func<string> review=()=>Read(s.Review(c)).Str("reviewId");
            var id=review();
            Check(id!=null && power.Note.Contains("4%"),"plugged in at 4 percent");
            ac=0;
            Check(Refused(()=>s.Run(id,c)) && review()==null,"unplugged after preview");
            ac=1;
            var result=s.Run(review(),c);
            Check(result.moved==ids.Count && result.skipped.Count==0 && suggestions.All(a=>Disk.Exists(a.Str("to"))),"exact destinations");
            Check(Refused(()=>s.Run(id,c)),"stale review refused");
            Check(Read(reopen().Status()).Str("historyId")==result.historyId,"persistent Undo");
            Journal.Undo(result.historyId,c);
            Check(suggestions.All(a=>Disk.Exists(a.Str("path"))) && Read(s.Status()).Bool("restored"),"original locations");
            var next=Rpc.Ask("organizer.scan").List("suggestions").Take(1).Select(a=>a.Str("id")).ToList();
            s.Save(next,true);
            Check(!Read(s.Status()).Bool("restored") && Organizer.SavedPlan.Load().Count==1,"replacement independent of older history");
            File.WriteAllText(Organizer.SavedPlan.PlanFile,"invalid");
            Check(Refused(()=>s.Review(c)),"changed plan refused");
            power.Reset();
            Check(power.Check(true,1,128,255)==null,"desktop without battery");
            Check(power.Check(true,1,6,3)!=null && power.Check(true,255,6,4)!=null,"below four or unknown outlet");
            return 0;
        }
    }
}
