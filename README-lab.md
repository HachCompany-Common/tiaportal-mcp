# Lab fork: headless TIA Portal V21 over SSH, plus project-building tools

This branch adds three things to upstream TiaMcpServer:

1. **Remote, headless operation.** `--tcp <port>` serves MCP on `127.0.0.1:<port>` instead of stdio, and
   `--headless` starts TIA Portal without a user interface. Run as a scheduled task with an S4U logon, the server
   works with nobody logged on to the console, and clients on another machine reach it through `ssh -W`.
2. **Lab tools** for building a rig from nothing, which upstream does not cover (see below).
3. **A V21 build fix:** the HmiUnified references are removed so the project builds against the V21 Openness
   assemblies.

Everything else is upstream, unchanged. Upstream's own README still applies.

## Why TCP instead of stdio

Through Windows OpenSSH, a .NET Framework 4.8 process launched as a stdio MCP server receives nothing on stdin after
its first read. That happens with PowerShell as the default shell and with an sshd `Subsystem` alike, so stdio MCP
over SSH hangs after `initialize`. `ssh -W 127.0.0.1:<port> user@host` forwards a plain TCP stream instead, and
works. The server accepts one client at a time; the task's restart loop brings it back after each disconnect.

## Build

Prerequisites:

- .NET 8 SDK or later (the project targets `net48`; it builds on Windows, or on Linux with
  `EnableWindowsTargeting`).
- The TIA Portal V21 Openness assemblies. **They are Siemens' and are not in this repository.** On a machine with
  TIA Portal V21 installed the build finds them by itself. Elsewhere, copy the contents of
  `C:\Program Files\Siemens\Automation\Portal V21\PublicAPI\V21\net48` to a local directory and pass it as
  `SiemensEngineeringDirectory`.

```sh
dotnet build src/TiaMcpServer/TiaMcpServer.csproj -c Release \
    -p:EnableWindowsTargeting=true \
    -p:SiemensEngineeringDirectory=/path/to/openness-v21
```

The result is `src/TiaMcpServer/bin/Release/net48/TiaMcpServer.exe` (run it from that folder with its DLLs, or
copy the whole folder the first time).

## Install on the TIA Portal host

The host needs TIA Portal V21 with a STEP 7 licence, and OpenSSH Server with PowerShell as its default shell. The
user must be in the `Siemens TIA Openness` group.

1. Once, in an elevated PowerShell on the host (the defaults are shown):

   ```powershell
   powershell -ExecutionPolicy Bypass -File .\lab\install-task.ps1 -Dir C:\tia-mcp -Task tia-mcp -Port 8765 -AllowWrite
   ```

   Windows refuses to run scripts by default, hence `-ExecutionPolicy Bypass`. Copy the build output folder into
   `-Dir` the first time.

2. After every build, from the build machine:

   ```sh
   lab/deploy.sh --host <host> --user <user> --key ~/.ssh/<key> --dir 'C:\tia-mcp' --task tia-mcp
   ```

   This stops the task and any headless TIA Portal it started, copies the exe, rewrites its Openness allow-list entry
   and starts the task again.

### The allow-list trap

TIA Portal V21 trusts an Openness client only through
`HKLM\SOFTWARE\Siemens\Automation\Openness\AllowList\TiaMcpServer.exe\Entry`, with `Path`, `DateModified` (the file's
`LastWriteTimeUtc` as `yyyy/MM/dd HH:mm:ss.fff`) and `FileHash` (base64 SHA-256 of the file). The older
`Openness\21.0\Whitelist` key is ignored. If the entry does not match the current exe, a GUI TIA Portal shows an
access prompt, and a headless one fails with "not white-listed ... not UserInteractive". `deploy.sh` rewrites the
entry on every deploy.

## Connect a client

Claude Code (`.mcp.json`):

```json
{
  "mcpServers": {
    "tia": {
      "command": "ssh",
      "args": ["-W", "127.0.0.1:8765", "-o", "BatchMode=yes", "-i", "/home/me/.ssh/<key>", "<user>@<host>"]
    }
  }
}
```

Smoke test without an MCP client:

```sh
lab/mcpc.py --host <host> --user <user> --key ~/.ssh/<key> '[["Connect",{}],["GetProjects",{}]]'
```

Notes:

- Every new connection must call `Connect` first.
- The first `Connect` after a boot starts TIA Portal and takes about 20 s; opening a project and the first compile
  take about as long again. After that, calls return in well under a second.
- The headless TIA Portal holds a floating licence for as long as it runs. Stop the task before moving the licence.

## Lab tools

| Tool | Writes | What it does |
|---|---|---|
| `LabCreateProject` | yes | Closes the open project and creates a new one in a directory |
| `LabFindCatalog` | no | Searches the hardware catalog: type identifier, article number, version |
| `LabAddDevice` | yes | Adds a device from a catalog type identifier |
| `LabSetNodeAddress` | yes | Sets an Ethernet IP/mask or a PROFIBUS address on a device interface |
| `LabConnectDpSlave` | yes | Puts a master and a slave on one PROFIBUS subnet and DP master system |
| `LabPlugModule` | yes | Plugs a module into a slot, e.g. a GSD I/O module into a DP slave (plug in slot order) |
| `LabCompileDevice` | no | Compiles a CPU's station: hardware, DP slaves and software (`TiaCompile` is software only) |
| `LabConfidentialData` | yes | Shows or sets the protection of the CPU's confidential configuration data; reads the password from a file |
| `LabAnonymousFullAccess` | yes | Activates the anonymous user with the CPU's "Full access" runtime right (lab rigs only) |
| `LabDownloadTargets` | no | Lists the download modes, PG/PC interfaces and targets for a device |
| `LabDownload` | yes | Downloads hardware and software to a CPU |

Tools that write need `--allow-write`.

**`LabDownload` always asks first.** It stops the CPU, so before it starts it sends an MCP elicitation that the
human must answer with "Yes, download and stop the CPU". Declined, cancelled, or a client without elicitation
support: nothing is downloaded. No option turns this off.

### S7-1500 firmware 3.1 and later: two settings before the first compile

- **Confidential configuration data** must be protected with a password, or the compile fails; the "without
  password" setting is rejected. `LabConfidentialData` with `action: protect` reads the password from a file on the
  TIA Portal host (first line), so it never appears in a tool call. Keep the file readable only by the server's
  user. The first download writes the password to the CPU; `LabDownload` takes the same file as `passwordFile` and
  answers the CPU's prompt with it. Keep a copy: a replacement CPU or a wiped memory card needs it.
- **At least one user must hold the "Full access" runtime right** (firmware 4.x user management). On a lab rig,
  `LabAnonymousFullAccess` gives it to the anonymous user, the equivalent of the old "no protection" level: anyone
  who can reach the CPU can download to it and stop it. TIA compiles this with a warning that it is for testing
  only. `LabDownload` makes the project's users and roles the CPU's.

Openness has no API for installing GSD files: install a GSD once in the TIA Portal GUI (Options > Manage general
station description files), and `LabFindCatalog` finds it from then on.
