# Builds LinuxPartitionBrowser.exe with the C# compiler that ships with Windows (.NET Framework 4.8). No SDK needed.
# The drive-letter feature compiles against WinFsp's .NET library, so WinFsp must be installed to build.
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$winfsp = (Get-ItemProperty 'HKLM:\SOFTWARE\WOW6432Node\WinFsp' -ErrorAction SilentlyContinue).InstallDir
if (-not $winfsp) { throw "WinFsp is not installed (needed to build the drive-letter feature)." }
$fspDll = Join-Path $winfsp 'bin\winfsp-msil.dll'
& $csc /nologo /target:winexe /optimize+ /platform:anycpu /out:"$root\LinuxPartitionBrowser.exe" `
    /win32manifest:"$root\src\app.manifest" /win32icon:"$root\src\app.ico" `
    /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:"$fspDll" `
    "$root\src\Ext4Reader.cs" "$root\src\MainForm.cs" "$root\src\DriveMount.cs" "$root\src\AssemblyInfo.cs"
if ($LASTEXITCODE -ne 0) { throw "Build failed" }
Write-Host "Built $root\LinuxPartitionBrowser.exe"
