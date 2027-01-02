using System;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Principal;
using System.Windows.Forms;
using System.Runtime.InteropServices;
[assembly: AssemblyTitle("PC Care Setup")]
[assembly: AssemblyVersion("1.1.0.0")]
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
static class Setup
{
    const string Product = "PC Care", Folder = "Laptop Care", App = "LaptopCare.exe";
    static string Special(Environment.SpecialFolder id)
    {
        string dir = Environment.GetFolderPath(id);
        if (!Directory.Exists(dir)) throw new IOException("Windows did not return the installation folder.");
        return dir;
    }

    [STAThread]
    static int Main(string[] args)
    {
        try
        {
#if TEST_SETUP
            var home = Path.GetFullPath(args[0]);
            if (Directory.Exists(home)) throw new IOException("Use a new test folder.");
            Directory.CreateDirectory(home);
            Install(home, new []{Directory.CreateDirectory(Path.Combine(home,"Desktop")).FullName, Directory.CreateDirectory(Path.Combine(home,"Programs")).FullName});
#else
            Application.EnableVisualStyles();
            if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
                throw new IOException("Windows needs your permission to install PC Care in Program Files.");
            string root = Special(Environment.SpecialFolder.ProgramFiles);
            if (MessageBox.Show("Install PC Care for all users in " + Path.Combine(root, Folder) +
                "?\n\nThis adds shortcuts to Start and the desktop. It will not clean, move files, or change PC settings.",
                "PC Care Setup",MessageBoxButtons.OKCancel,MessageBoxIcon.Information)!=DialogResult.OK) return 2;
            Install(root, new []{Special(Environment.SpecialFolder.CommonDesktopDirectory),Special(Environment.SpecialFolder.CommonPrograms)});
            MessageBox.Show("Installed. Open PC Care from Start.", "PC Care Setup", MessageBoxButtons.OK, MessageBoxIcon.Information);
#endif
            return 0;
        }
        catch (Exception e)
        {
#if TEST_SETUP
            Console.Error.WriteLine(e);
#else
            MessageBox.Show(e.Message,"PC Care Setup",MessageBoxButtons.OK,MessageBoxIcon.Error);
#endif
            return 1;
        }
    }

    static void Install(string root, string[] menus)
    {
        string dest = Path.Combine(root,Folder);
        if (Directory.Exists(dest) || File.Exists(dest)) throw new IOException("The installation folder already exists. No files were replaced.");
        foreach (var dir in menus)
            if (File.Exists(Path.Combine(dir, Product + ".lnk"))) throw new IOException("A PC Care shortcut already exists. Nothing was replaced.");
        string stage = Path.Combine(root,"PC Care-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        using (var zip = new ZipArchive(Assembly.GetExecutingAssembly().GetManifestResourceStream("app.zip"),ZipArchiveMode.Read))
        {
            foreach (var item in zip.Entries)
            {
                string f=Path.GetFullPath(Path.Combine(stage,item.FullName));
                if(!f.StartsWith(stage+"\\",StringComparison.OrdinalIgnoreCase)||item.FullName.Contains(":")) throw new IOException("Unexpected file in package.");
                Directory.CreateDirectory(Path.GetDirectoryName(f));
                using (var src=item.Open()) using (var output=new FileStream(f, FileMode.CreateNew, FileAccess.Write)) src.CopyTo(output);
            }
        }
        foreach (var f in new[]{App, App+".config", @"web\index.html", @"web\js\app.js", "Microsoft.Web.WebView2.Core.dll","Microsoft.Web.WebView2.WinForms.dll","WebView2Loader.dll"})
            if (!File.Exists(Path.Combine(stage,f))) throw new IOException("A program file is missing.");
        Directory.Move(stage,dest);
        var target = Path.Combine(dest,App);
        dynamic shell=Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
        foreach (var dir in menus)
        {
            string path=Path.Combine(dir,Product+".lnk");
            dynamic link=shell.CreateShortcut(path);
            link.TargetPath=target; link.WorkingDirectory=dest; link.IconLocation=target+",0"; link.Description="PC Care"; link.Save();
            dynamic check=shell.CreateShortcut(path);
            if(!File.Exists(path) || !string.Equals((string)check.TargetPath,target,StringComparison.OrdinalIgnoreCase))
                throw new IOException("PC Care was installed, but a shortcut could not be verified.");
        }
    }
}