#--------------------------------------------------------------------------------------------------------------------#
#! @file install-task.ps1
#
#! @brief One-time set-up on the TIA Portal host: a scheduled task that runs TiaMcpServer headless at boot.
#
#! @section DESCRIPTION
#! Creates the install directory, a restart loop (tia-mcp-loop.cmd) that runs the server with --tcp and --headless,
#! and a scheduled task that starts the loop at boot as the given user with an S4U logon: no stored password and
#! nobody logged on at the console. TIA Portal then runs in session 0 without a user interface, and the licence is
#! still found. Run it from an elevated PowerShell; re-running replaces the task. Copy the exe in afterwards with
#! deploy.sh, which also writes the Openness AllowList entry.
#
#! @copyright     MIT License, see LICENSE.txt
#--------------------------------------------------------------------------------------------------------------------#
param(
    [string]$Dir = 'C:\tia-mcp',
    [string]$Task = 'tia-mcp',
    [int]$Port = 8765,
    [string]$User = $env:USERNAME,
    # Without this switch the server refuses tools that change a project.
    [switch]$AllowWrite
)
$ErrorActionPreference = 'Stop'

New-Item -ItemType Directory -Force $Dir | Out-Null
$write = if ($AllowWrite) { ' --allow-write' } else { '' }
$loop = Join-Path $Dir 'tia-mcp-loop.cmd'
# The server serves one client per run and exits when it disconnects; the loop brings it back for the next one.
@"
@echo off
:loop
"$Dir\TiaMcpServer.exe" --tcp $Port --headless$write --logging 3
timeout /t 2 /nobreak >nul
goto loop
"@ | Set-Content -Encoding ASCII $loop

$action = New-ScheduledTaskAction -Execute $loop -WorkingDirectory $Dir
$trigger = New-ScheduledTaskTrigger -AtStartup
$principal = New-ScheduledTaskPrincipal -UserId $User -LogonType S4U -RunLevel Limited
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
    -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 99 -RestartInterval (New-TimeSpan -Minutes 1) `
    -MultipleInstances IgnoreNew
Register-ScheduledTask -TaskName $Task -Action $action -Trigger $trigger -Principal $principal -Settings $settings `
    -Force | Out-Null
"task '$Task' registered: $loop as $User (S4U), port $Port$write"
