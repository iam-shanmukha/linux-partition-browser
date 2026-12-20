<#
.SYNOPSIS
  Installs Linux Partition Browser and adds Start menu shortcuts.

.DESCRIPTION
  Copies LinuxPartitionBrowser.exe (from this folder) to C:\Program Files\LinuxPartitionBrowser and creates:
    Start menu > Linux Partition Browser       opens the browser window
    Start menu > Mount Linux drive (L:)        mounts the partition read-only as L: and sits in the tray
  The app is installed under Program Files on purpose: it runs as administrator, so its exe must live
  somewhere ordinary programs cannot modify.

.PARAMETER Letter
  Drive letter for the "Mount Linux drive" shortcut. Default: L

.PARAMETER Desktop
  Also put both shortcuts on the desktop.

.PARAMETER AtLogon
  Mount the drive automatically when you sign in, without a UAC prompt (uses a Task Scheduler task
  that runs with highest privileges). The Mount shortcut then also starts without a prompt.

.EXAMPLE
  .\install.ps1
  .\install.ps1 -Letter M -Desktop -AtLogon
#>
param(
    [ValidatePattern('^[D-Zd-z]:?$')][string]$Letter = 'L',
    [switch]$Desktop,
    [switch]$AtLogon,
    [string]$ForUser   # internal: the signed-in user, passed through self-elevation
)
$ErrorActionPreference = 'Stop'
$Letter = $Letter.Substring(0, 1).ToUpper()
if (-not $ForUser) { $ForUser = "$env:USERDOMAIN\$env:USERNAME" }

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    $argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-Letter', $Letter, '-ForUser', "`"$ForUser`"")
    if ($Desktop) { $argList += '-Desktop' }
    if ($AtLogon) { $argList += '-AtLogon' }
    Write-Host 'Asking for administrator rights to install into Program Files...'
    $p = Start-Process powershell.exe -Verb RunAs -ArgumentList $argList -Wait -PassThru
    exit $p.ExitCode
}

try {
    $src = Join-Path $PSScriptRoot 'LinuxPartitionBrowser.exe'
    if (-not (Test-Path $src)) { throw "LinuxPartitionBrowser.exe not found next to install.ps1. Build it first with .\build.ps1." }

    $dir = Join-Path $env:ProgramFiles 'LinuxPartitionBrowser'
    New-Item -ItemType Directory -Force $dir | Out-Null
    Get-Process LinuxPartitionBrowser -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$dir*" } | ForEach-Object {
        throw "Linux Partition Browser is running from $dir. Close it (and unmount) first."
    }
    $exe = Join-Path $dir 'LinuxPartitionBrowser.exe'
    Copy-Item $src $exe -Force
    foreach ($f in 'README.md', 'LICENSE', 'uninstall.ps1') {
        $s = Join-Path $PSScriptRoot $f
        if (Test-Path $s) { Copy-Item $s $dir -Force }
    }

    $taskName = 'LinuxPartitionBrowser Mount'
    $shell = New-Object -ComObject WScript.Shell
    function New-Shortcut($path, $target, $arguments, $desc) {
        $lnk = $shell.CreateShortcut($path)
        $lnk.TargetPath = $target
        $lnk.Arguments = $arguments
        $lnk.WorkingDirectory = $dir
        $lnk.IconLocation = "$exe,0"
        $lnk.Description = $desc
        if ($target -like '*schtasks.exe') { $lnk.WindowStyle = 7 } # minimized: no console flash
        $lnk.Save()
    }

    if ($AtLogon) {
        $action = New-ScheduledTaskAction -Execute $exe -Argument "--mount ${Letter}:" -WorkingDirectory $dir
        $trigger = New-ScheduledTaskTrigger -AtLogOn -User $ForUser
        $principal = New-ScheduledTaskPrincipal -UserId $ForUser -LogonType Interactive -RunLevel Highest
        $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew
        Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
        $mountTarget = Join-Path $env:WINDIR 'System32\schtasks.exe'
        $mountArgs = "/run /tn `"$taskName`""
    } else {
        Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
        $mountTarget = $exe
        $mountArgs = "--mount ${Letter}:"
    }

    $startMenu = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs'
    $places = @($startMenu)
    if ($Desktop) { $places += [Environment]::GetFolderPath('CommonDesktopDirectory') }
    foreach ($p in $places) {
        New-Shortcut (Join-Path $p 'Linux Partition Browser.lnk') $exe '' 'Browse your Linux (ext4) partition, read-only'
        New-Shortcut (Join-Path $p "Mount Linux drive (${Letter}).lnk") $mountTarget $mountArgs "Mount your Linux partition read-only as ${Letter}:"
    }

    $winfsp = (Get-ItemProperty 'HKLM:\SOFTWARE\WOW6432Node\WinFsp' -ErrorAction SilentlyContinue).InstallDir
    Write-Host ''
    Write-Host "Installed to $dir" -ForegroundColor Green
    Write-Host "Start menu: 'Linux Partition Browser' and 'Mount Linux drive (${Letter})'"
    if ($AtLogon) { Write-Host "Drive ${Letter}: will mount automatically when $ForUser signs in." }
    if (-not $winfsp) { Write-Host 'Note: WinFsp is not installed, so mounting as a drive will not work (browsing will). Get it from https://github.com/winfsp/winfsp/releases' -ForegroundColor Yellow }
    Start-Sleep -Seconds 3
}
catch {
    Write-Host "Install failed: $($_.Exception.Message)" -ForegroundColor Red
    Start-Sleep -Seconds 8
    exit 1
}
