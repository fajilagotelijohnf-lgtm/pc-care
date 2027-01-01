# Builds the app into a folder that is ready to run: the program, its web pages and the three WebView2 files.
#   build.ps1 -Out C:\...\Laptop Care
param([Parameter(Mandatory)][string]$Out)
$ErrorActionPreference = 'Stop'; $root = $PSScriptRoot
$csc = 'C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe'
$web = 'C:\Program Files\Microsoft Office\root\Office16\ADDINS\Microsoft Power Query for Excel Integrated\bin'   # Microsoft's signed WebView2 files that Office brought along
$dll = 'Microsoft.Web.WebView2.Core.dll', 'Microsoft.Web.WebView2.WinForms.dll', 'WebView2Loader.dll'
foreach ($d in $dll) { $s = Get-AuthenticodeSignature "$web\$d"; if ($s.Status -ne 'Valid' -or $s.SignerCertificate.Subject -notmatch 'O=Microsoft Corporation') { throw "$d is not signed by Microsoft" } }
if (Test-Path -LiteralPath $Out) { throw 'Choose a new output folder.' }
New-Item -ItemType Directory -Force $Out | Out-Null
$refs = 'System.dll','System.Security.dll','System.Core.dll','System.Drawing.dll','System.Windows.Forms.dll','System.Management.dll','System.ServiceProcess.dll','System.Web.Extensions.dll','System.Xml.dll','System.Xml.Linq.dll','System.IO.Compression.dll','System.IO.Compression.FileSystem.dll','Microsoft.CSharp.dll', "$web\$($dll[0])", "$web\$($dll[1])"
& $csc /nologo /target:winexe /langversion:latest /platform:x64 /optimize+ /debug- /deterministic /warn:4 /nowarn:9236 "/win32icon:$root\app.ico" "/win32manifest:$root\app.manifest" /out:"$Out\LaptopCare.exe" ($refs | ForEach-Object { "/r:$_" }) (Get-ChildItem "$root\src\*.cs" | ForEach-Object FullName)
if ($LASTEXITCODE -ne 0) { exit 1 }
Copy-Item "$root\app.config" "$Out\LaptopCare.exe.config" -Force
foreach ($d in $dll) { Copy-Item "$web\$d" "$Out\$d" -Force }
robocopy "$root\web" "$Out\web" /E /XF chassis.js /NJH /NJS /NDL /NFL /NP | Out-Null; if ($LASTEXITCODE -ge 8) { throw 'The web pages could not be copied' }
"built $Out"; exit 0
