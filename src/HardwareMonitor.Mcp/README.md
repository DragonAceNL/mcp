# HardwareMonitor.Mcp

Reads motherboard / CPU / GPU sensors (temperatures, fan RPMs, fan-control
duty %, voltages, power, clocks) via
[LibreHardwareMonitorLib](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor)
and exposes them as MCP tools. Tested on ASUS ROG STRIX B660-A (Nuvoton
Super-I/O) + Intel i7-12700K.

## Why there is an install step

Reading CPU core temperatures (Intel MSRs) and motherboard fan RPMs
(Super-I/O port I/O) requires a **kernel driver**, which needs **Administrator**.
VS Code launches MCP servers **non-elevated** on purpose — and it should stay
that way. So the design is split:

- An **elevated monitor** (run as `SYSTEM` via a scheduled task) takes a reading
  every few seconds and writes it to
  `%ProgramData%\DragonHW\sensors.json`.
- The **MCP server** (non-elevated, launched by VS Code) just reads that JSON.

Without the monitor task, the MCP still runs but CPU temps and fan RPMs are
blank. Every tool then returns a `monitor` block telling you to install it, and
`hw_status` reports the exact command.

## Install (run once, elevated)

From an **Administrator** PowerShell:

```powershell
cd "C:\Users\Dragon Ace\Source\repos\mcp\src\HardwareMonitor.Mcp"
dotnet build -c Release
.\install-task.ps1
```

This registers and starts a scheduled task named `HardwareMonitor` that runs as
`SYSTEM` at boot. Options: `-IntervalSeconds <n>` (default 3), `-TaskName <name>`.

Verify:

```powershell
Get-ScheduledTask HardwareMonitor
Get-Content "$env:ProgramData\DragonHW\sensors.json" | ConvertFrom-Json | Select Elevated,Timestamp
```

Uninstall:

```powershell
Unregister-ScheduledTask -TaskName HardwareMonitor -Confirm:$false
```

## MCP registration

In `mcp.json` (non-elevated — no `env` needed):

```jsonc
"hardwaremonitor": {
  "command": "dotnet",
  "args": [
    "C:\\Users\\Dragon Ace\\Source\\repos\\mcp\\src\\HardwareMonitor.Mcp\\bin\\Release\\net10.0-windows\\HardwareMonitor.Mcp.dll"
  ]
}
```

## Tools

| Tool | Purpose |
|------|---------|
| `hw_status` | Is the monitor running and fresh? If not, gives the install command. |
| `hw_summary` | CPU package + hottest core temp, GPU temp, all fan RPMs and control %. |
| `hw_temperatures` | Every temperature sensor with session min/max. |
| `hw_fans` | Fan RPMs and commanded duty %. |
| `hw_raw` | The full snapshot (every hardware + sensor). |
| `hw_refresh` | Live reading — only works if the MCP process itself is elevated. |

## Modes (the same exe)

- *(default)* — MCP stdio server; reads the cached snapshot.
- `--monitor [--interval <seconds>]` — elevated loop writing the snapshot (used by the task).
- `--once` — take a single reading, write the cache, print it to stdout.

## Notes

- No ASUS drivers needed; LibreHardwareMonitorLib carries its own signed driver.
- This is **read-only**. Actual fan control stays with Armoury Crate /
  AsusFanControlService.
