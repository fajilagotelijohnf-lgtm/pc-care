$ErrorActionPreference='Stop'
$csc='C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe'
$src=Get-ChildItem "$PSScriptRoot\..\src\*.cs" -Exclude Main.cs | ForEach-Object FullName
$refs='System.dll','System.Core.dll','System.Security.dll','System.Drawing.dll','System.Windows.Forms.dll','System.Management.dll','System.ServiceProcess.dll','System.Web.Extensions.dll','System.Xml.dll','System.Xml.Linq.dll','System.IO.Compression.dll','System.IO.Compression.FileSystem.dll','Microsoft.CSharp.dll'
$out=Join-Path ([IO.Path]::GetTempPath()) ("pc-care-plan-"+[guid]::NewGuid().ToString("N")+".exe")
& $csc /nologo /langversion:latest /platform:x64 /optimize+ /nowarn:9236 /main:LaptopCare.PlanTest "/out:$out" ($refs | ForEach-Object { "/r:$_" }) $src "$PSScriptRoot\Plan.cs"
if($LASTEXITCODE){throw 'Test build failed.'}
& $out
if($LASTEXITCODE){throw 'Saved plan test failed.'}
