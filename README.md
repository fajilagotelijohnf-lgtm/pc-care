# PC Care

PC Care is a local Windows utility for desktops and laptops. Check PC health, see what's using space and review changes before you make them.

[Get the Windows x64 preview installer](https://github.com/fajilagotelijohnf-lgtm/pc-care/releases/latest/download/PC-Care-Setup.exe) · [Release notes and checksum](https://github.com/fajilagotelijohnf-lgtm/pc-care/releases/latest)

## Install

Use a 64-bit Intel or AMD Windows 10 or 11 PC with .NET Framework 4.8 and the Microsoft Edge WebView2 Runtime already installed. Windows 11 is the system tested so far. This preview is unsigned. Verify the installer against the SHA-256 checksum on the release page before running it.

1. Open **PC-Care-Setup.exe**. Windows asks for permission to write to Program Files. An unsigned build can show **Unknown Publisher**.
2. Choose **OK** in PC Care Setup. Setup creates shortcuts in Start and on the desktop for all users. It does not launch the app, start a scan or restart Windows.
3. Open **PC Care** from Start as your normal user. Setup stops if it finds an existing installation folder or either shortcut.

The original internal folder name is retained for compatibility. Program files go in `%ProgramFiles%\Laptop Care`. Settings, reports, history and file move records stay in `%LOCALAPPDATA%\Laptop Care` for each Windows user. Keep that data if you need Undo. This first installer does not include automatic updates or an uninstaller.

## What you can check

- **Overview** shows a score based on the readings available. Select a category for details.
- **Cleaner** estimates space used by temporary files and caches. Review each selection. Permanent cleanup cannot be undone.
- **Storage** shows large files and duplicate groups. Recycle Bin recovery depends on the original items still being there.
- **File Organizer** proposes locations for loose files. Check for links from other apps before approving a move. History can reverse recorded moves. Edits and new contents of moved folders follow them back.
- **Optimizer** shows Windows settings and startup items. Selected tasks require administrator permission. The display refresh rate is read-only.
- **Battery** is hidden when Windows reports no battery. Calibration cannot restore capacity.
- **Device**, **Apps** and **History** show hardware, software and recorded changes.

## Privacy and limits

The app has no upload or account feature. Scans run locally. They can inspect file names, project references, shortcuts, local app configuration, process information, and system logs. Duplicate checks read file contents. History and reports can include paths. Do not post those files in public issues.

The installer contains the application and Microsoft WebView2 support libraries. It contains no personal organizing plan, sample scans, or user history. Hardware sensors vary. Tests included simulated desktops and USB devices. Physical testing on other PCs and administrator-only maintenance tasks is still pending. Back up important files and check the review screen before approving changes.

## Build locally

Use Windows PowerShell, Visual Studio 2022 Build Tools, .NET Framework reference assemblies, and the locally installed Microsoft WebView2 SDK libraries. Check the compiler and library paths in the build scripts. The scripts do not fetch dependencies. Choose empty, new output paths.

```powershell
powershell.exe -NoProfile -File .\build.ps1 -Out .\dist
powershell.exe -NoProfile -File .\package.ps1 -From .\dist -Out .\package
```

The packaging script checks extracted files and two shortcuts in a test folder. Distribute only `package\PC-Care-Setup.exe`. The check program is for development.
