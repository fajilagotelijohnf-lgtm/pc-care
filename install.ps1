# Run in an administrator PowerShell opened from Start. The app is launched separately by its owner.
param([Parameter(Mandatory)][string]$From)
$ErrorActionPreference = 'Stop'
if(-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)){throw 'Open PowerShell as administrator from Start.'}
$installer=Join-Path $From 'PC-Care-Setup.exe'
if(-not (Test-Path -LiteralPath $installer -PathType Leaf)){throw 'Build the installer with package.ps1 first.'}
& $installer | Out-Null
if ($LASTEXITCODE -ne 0){throw 'Setup did not finish.'}
$shell=New-Object -ComObject WScript.Shell
$exe=Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'Laptop Care\LaptopCare.exe'
foreach($name in 'CommonDesktopDirectory','CommonPrograms'){
  $p=Join-Path ([Environment]::GetFolderPath($name)) 'PC Care.lnk'
  if(!(Test-Path -LiteralPath $p) -or $shell.CreateShortcut($p).TargetPath -ne $exe){throw "Check shortcut $p"}
  "Verified $p"
}
'Open PC Care from Start.'