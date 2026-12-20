<#
.SYNOPSIS
  Removes Linux Partition Browser: its Program Files folder, Start menu/desktop shortcuts and the optional logon task.
  Your Linux partition is never touched (the app only ever read from it).
#>
$ErrorActionPreference = 'Stop'
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    $p = Start-Process powershell.exe -Verb RunAs -ArgumentList @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"") -Wait -PassThru
    exit $p.ExitCode
}
try {
    $dir = Join-Path $env:ProgramFiles 'LinuxPartitionBrowser'
    Get-Process LinuxPartitionBrowser -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$dir*" } | ForEach-Object {
        throw 'Linux Partition Browser is running. Close it (this also unmounts the drive) and run uninstall again.'
    }
    Unregister-ScheduledTask -TaskName 'LinuxPartitionBrowser Mount' -Confirm:$false -ErrorAction SilentlyContinue
    foreach ($p in (Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs'), [Environment]::GetFolderPath('CommonDesktopDirectory')) {
        Get-ChildItem $p -Filter '*.lnk' -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -eq 'Linux Partition Browser.lnk' -or $_.Name -like 'Mount Linux drive (*).lnk' } |
            Remove-Item -Force
    }
    if (Test-Path $dir) {
        # This script may itself be running from $dir; remove everything else, then the folder once we exit.
        Get-ChildItem $dir | Where-Object { $_.FullName -ne $PSCommandPath } | Remove-Item -Recurse -Force
        Start-Process cmd.exe -ArgumentList "/c timeout /t 2 >nul & rmdir /s /q `"$dir`"" -WindowStyle Hidden
    }
    Write-Host 'Linux Partition Browser was removed.' -ForegroundColor Green
    Start-Sleep -Seconds 3
}
catch {
    Write-Host "Uninstall failed: $($_.Exception.Message)" -ForegroundColor Red
    Start-Sleep -Seconds 8
    exit 1
}
