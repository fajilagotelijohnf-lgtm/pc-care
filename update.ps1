# Make a version-specific patch from two local builds. No files are fetched.
param([Parameter(Mandatory)][string]$Base,[Parameter(Mandatory)][string]$From,[Parameter(Mandatory)][string]$Out)
$ErrorActionPreference='Stop'
$base=(Resolve-Path -LiteralPath $Base).Path
$new=(Resolve-Path -LiteralPath $From).Path
if((Get-Item "$base\LaptopCare.exe").VersionInfo.FileVersion -ne '1.0.2.0' -or
   (Get-Item "$new\LaptopCare.exe").VersionInfo.FileVersion -ne '1.1.0.0'){throw 'Wrong version pair.'}
if(Test-Path -LiteralPath $Out){throw 'Use a new output directory.'}
$b=(New-Item -ItemType Directory -Path $Out).FullName
$files='web\js\performance.js','web\js\monitor.js','web\css\optimizer.css','web\js\pages\optimizer.js','web\js\pages\overview.js','LaptopCare.exe'
function Get-ListHashes($path){
  ($files | ForEach-Object { $f=Join-Path $path $_; if(Test-Path -LiteralPath $f){'"'+(Get-FileHash -LiteralPath $f).Hash+'"'}else{'"absent"'} }) -join ','
}
$source=(Get-Content -LiteralPath "$PSScriptRoot\Update.cs.in" -Raw).Replace('/*BASE_DIGESTS*/',(Get-ListHashes $base)).Replace('/*TARGET_DIGESTS*/',(Get-ListHashes $new))
[IO.File]::WriteAllText("$b\Update.cs",$source)
$csc='C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools\MSBuild\Current\Bin\Roslyn\csc.exe'
$common=@('/nologo','/platform:x64','/optimize+','/deterministic','/r:System.Windows.Forms.dll',"$b\Update.cs")
for($i=0;$i -lt $files.Length;$i++){$common+="/resource:$new\$($files[$i]),pc$i"}
$box=(New-Item -ItemType Directory -Path "$b\trial").FullName
$dest="$box\Laptop Care"
Copy-Item -LiteralPath $base -Destination $dest -Recurse
& $csc @common /target:exe /define:TEST_SETUP "/out:$box\trial.exe"
if($LASTEXITCODE){throw 'test build'}
foreach($round in 1,2){
 & "$box\trial.exe" $box
 if($LASTEXITCODE){throw 'test update'}
 $n=0
 foreach($f in (Get-ChildItem $new -Recurse -File)){
  $rel=$f.FullName.Substring($new.Length+1)
  if((Get-FileHash -LiteralPath "$dest\$rel").Hash -ne (Get-FileHash -LiteralPath $f.FullName).Hash){throw "mismatch $rel"}
  $n++
 }
 "Trial $round verified $n files"
}
$backups=@(Get-ChildItem -LiteralPath $dest -Directory -Filter 'Backup-*')
if($backups.Count -ne 1){throw 'backup'}
foreach($rel in $files){
 if(!(Test-Path -LiteralPath "$base\$rel")){continue}
 if((Get-FileHash -LiteralPath (Join-Path $backups[0].FullName ((Split-Path $rel -Leaf)+'.bak'))).Hash -ne (Get-FileHash -LiteralPath "$base\$rel").Hash){throw 'backup mismatch'}
}
'Original files backed up correctly'
[IO.File]::AppendAllText("$dest\web\js\pages\optimizer.js",'test')
& "$box\trial.exe" $box
if($LASTEXITCODE -ne 1){throw 'mismatch not refused'}
'Refused changed test file as expected'
$manifest="$b\update.manifest"
(Get-Content -LiteralPath "$PSScriptRoot\app.manifest" -Raw -Encoding UTF8).Replace('asInvoker','requireAdministrator').Replace('LaptopCare.app','PCCare.Update') | Set-Content -LiteralPath $manifest -Encoding UTF8
$update="$b\PC-Care-Update-1.0.2-to-1.1.0.exe"
& $csc @common /target:winexe "/win32icon:$PSScriptRoot\app.ico" "/win32manifest:$manifest" "/out:$update"
if($LASTEXITCODE){throw 'updater build'}
(Get-FileHash -LiteralPath $update).Hash
exit 0
