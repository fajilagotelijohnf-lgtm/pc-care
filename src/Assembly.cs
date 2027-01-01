using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

[assembly: AssemblyTitle("PC Care")]
[assembly: AssemblyProduct("PC Care")]
[assembly: AssemblyDescription("Cleaner, health check, optimizer and file organizer for this PC")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.2.0")]
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)] // Windows' own libraries only from Windows' own folder
[assembly: TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")] // without it .NET falls back to its 4.0 habits, such as refusing long paths
