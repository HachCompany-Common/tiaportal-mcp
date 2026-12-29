#!/usr/bin/env bash
#--------------------------------------------------------------------------------------------------------------------#
#! @file deploy.sh
#
#! @brief Copy a freshly built TiaMcpServer.exe to the TIA Portal host over SSH and restart its task.
#
#! @section DESCRIPTION
#! Stops the scheduled task, the server and any headless TIA Portal it started (the exe is locked otherwise), copies
#! the exe, rewrites its Openness AllowList entry and starts the task again. TIA Portal V21 trusts an Openness client
#! only through HKLM\SOFTWARE\Siemens\Automation\Openness\AllowList\<exe>\Entry, whose FileHash and DateModified must
#! match the file: every rebuild needs this refresh, or a headless server fails with "not white-listed". The host's
#! OpenSSH default shell must be PowerShell. The task itself is created once by install-task.ps1.
#
#! @copyright     MIT License, see LICENSE.txt
#--------------------------------------------------------------------------------------------------------------------#
set -euo pipefail

usage() {
    cat <<USAGE
usage: deploy.sh --host HOST --user USER [--key KEY] [--exe PATH] [--dir WINDIR] [--task NAME] [--port PORT]
  --host   TIA Portal host (ssh)            --user  ssh/Windows user
  --key    ssh identity file                --exe   built exe (default: src/TiaMcpServer/bin/Release/net48/TiaMcpServer.exe)
  --dir    install dir on the host (default C:\\tia-mcp)
  --task   scheduled task name (default tia-mcp)          --port  TCP port the server listens on (default 8765)
USAGE
    exit 2
}

repo=$(cd "$(dirname "$0")/.." && pwd)
host="" user="" key="" exe="$repo/src/TiaMcpServer/bin/Release/net48/TiaMcpServer.exe"
dir='C:\tia-mcp' task=tia-mcp port=8765
while [ $# -gt 0 ]; do
    case $1 in
        --host) host=$2; shift 2 ;;
        --user) user=$2; shift 2 ;;
        --key)  key=$2; shift 2 ;;
        --exe)  exe=$2; shift 2 ;;
        --dir)  dir=$2; shift 2 ;;
        --task) task=$2; shift 2 ;;
        --port) port=$2; shift 2 ;;
        *) usage ;;
    esac
done
[ -n "$host" ] && [ -n "$user" ] || usage
[ -f "$exe" ] || { echo "no exe at $exe; build first" >&2; exit 1; }

ssh_opts=(-o BatchMode=yes -o LogLevel=ERROR)
[ -n "$key" ] && ssh_opts+=(-i "$key")

#--------------------------------------------------------------------------------------------------------------------#
#! Run a PowerShell script on the host. -EncodedCommand (UTF-16LE base64) sidesteps every layer of quoting.
#! @param[in]  stdin - the PowerShell script
#
remote_ps() {
    local enc
    enc=$(iconv -f UTF-8 -t UTF-16LE | base64 -w0)
    ssh "${ssh_opts[@]}" "$user@$host" "powershell -NoProfile -NonInteractive -EncodedCommand $enc" 2>/dev/null |
        grep -v '^#< CLIXML' || true
}

remote_ps <<PS
Stop-ScheduledTask '$task' -ea 0
Get-Process TiaMcpServer -ea 0 | Stop-Process -Force
Get-CimInstance Win32_Process -Filter "Name='cmd.exe'" | ? CommandLine -like '*tia-mcp-loop*' | % { Stop-Process -Id \$_.ProcessId -Force }
Get-Process Siemens.Automation.Portal -ea 0 | Stop-Process -Force
Start-Sleep 2
PS

scp -q "${ssh_opts[@]}" "$exe" "$user@$host:${dir//\\//}/TiaMcpServer.exe"

remote_ps <<PS
\$ProgressPreference = 'SilentlyContinue'
\$exe = Join-Path '$dir' 'TiaMcpServer.exe'
\$key = 'HKLM:\SOFTWARE\Siemens\Automation\Openness\AllowList\TiaMcpServer.exe\Entry'
New-Item \$key -Force | Out-Null
\$fi = Get-Item \$exe
Set-ItemProperty \$key Path \$exe
Set-ItemProperty \$key DateModified (\$fi.LastWriteTimeUtc.ToString('yyyy/MM/dd HH:mm:ss.fff'))
Set-ItemProperty \$key FileHash ([Convert]::ToBase64String([Security.Cryptography.SHA256]::Create().ComputeHash([IO.File]::ReadAllBytes(\$exe))))
Start-ScheduledTask '$task'
Start-Sleep 3
\$l = Get-NetTCPConnection -LocalPort $port -State Listen -ea 0
if (\$l) { "listening on 127.0.0.1:$port, pid " + \$l.OwningProcess } else { "NOT listening on $port yet" }
PS
