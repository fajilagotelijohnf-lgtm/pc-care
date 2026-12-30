# Build the offline installer from a clean app build.
param([Parameter(Mandatory)][string]$From,[Parameter(Mandatory)][string]$Out)
$ErrorActionPreference='Stop'
$csc='C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe'
$from=(Resolve-Path -LiteralPath $From).Path
if(Test-Path -LiteralPath $Out){throw 'Use a new output directory.'}
$dest=(New-Item -ItemType Directory -Path $Out).FullName
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip=Join-Path $dest 'app.zip'
[IO.Compression.ZipFile]::CreateFromDirectory($from,$zip)
$manifest=Join-Path $dest 'setup.manifest'
(Get-Content -LiteralPath "$PSScriptRoot\app.manifest" -Raw -Encoding UTF8).Replace('asInvoker','requireAdministrator').Replace('LaptopCare.app','PCCare.Setup') | Set-Content -LiteralPath $manifest -Encoding UTF8
$common=@('/nologo','/optimize+','/platform:x64','/deterministic','/r:System.IO.Compression.dll','/r:System.Windows.Forms.dll','/r:Microsoft.CSharp.dll',"/resource:$zip,app.zip","/win32icon:$PSScriptRoot\app.ico","$PSScriptRoot\Setup.cs")
& $csc @common /target:winexe "/win32manifest:$manifest" "/out:$dest\PC-Care-Setup.exe"
if($LASTEXITCODE){throw 'Build failed.'}
& $csc @common /define:TEST_SETUP /target:exe "/out:$dest\check.exe"
if($LASTEXITCODE){throw 'Test build failed.'}
& "$dest\check.exe" "$dest\check"
if($LASTEXITCODE){throw 'Installer test failed.'}
foreach($f in Get-ChildItem -LiteralPath $from -File -Recurse){
  $target=Join-Path "$dest\check\Laptop Care" $f.FullName.Substring($from.Length+1)
  if((Get-FileHash -LiteralPath $target).Hash -ne (Get-FileHash -LiteralPath $f.FullName).Hash){throw 'Different after installation.'}
}
"Verified files and two test shortcuts."
Get-FileHash -LiteralPath "$dest\PC-Care-Setup.exe" | Select-Object -ExpandProperty Hash