# Dozer

**Dozer puts idle Docker containers to sleep and wakes them up on the first request.**

It is a small Windows tray app for Docker Desktop. If you are a developer who leaves a dozen stacks running
"just in case", Dozer stops the ones nobody is talking to and starts them again, transparently, the moment
something connects to one of their ports.

- **Idle = no traffic from outside the group.** Dozer counts only the bytes that reach a group from
  Windows, from other groups or from anything else, on connections opened from outside. Chatter between the
  containers of one stack (an app talking to its own Redis, Supabase's internal log shipping, health checks)
  does not count. A group that is busy with CPU work (more than 15% of a core by default) also counts as active,
  so long background jobs are not cut off.
- **Wake on first request.** While a group sleeps, Dozer holds its published ports on `127.0.0.1`. The first
  connection starts the group, waits until it answers, and is passed through, so the request that woke
  it still gets its response. Later connections go straight to Docker.
- **Dependencies are respected.** Dozer learns which groups call which (from the traffic itself and from
  container settings such as `SUPABASE_URL=http://supabase_kong_x:8000` or `host.docker.internal:54321`).
  Waking a group wakes what it needs first, a group in use keeps its dependencies awake, and a dependency only
  sleeps after everything that uses it is asleep.
- **Crash-loop guard.** A container that restarts over and over is never idle, so Dozer stops its group after
  5 restarts in 10 minutes and tells you.
- **Light.** One check per minute (two `docker` CLI calls), about 0.2% of one CPU core and ~45 MB of memory.
  No service, no administrator rights.

## How groups are formed

| Containers | Group |
| --- | --- |
| Supabase CLI stack (`supabase_*_<project>`) | `supabase-<project>` |
| Docker Compose project | the compose project name |
| Anything else | the container name up to the first `-`, `_` or `.` (`myapp-api`, `myapp-redis` → `myapp`) |

Override with the label `dozer.group=<name>` or with `GroupOverrides` in the settings file.

## Install

Requirements: Windows 10/11 and Docker Desktop with the WSL 2 backend. .NET Framework 4.8 ships with Windows.

**Download:** get `Dozer.exe` from the [latest release](https://github.com/lucascarneirodev/Dozer/releases/latest), put it in a folder you keep (for example `%LOCALAPPDATA%\Programs\Dozer`) and run it. The exe is not code signed, so SmartScreen may warn the first time; `SHA256SUMS.txt` in the release has its checksum.

**Build from source:**

```powershell
git clone https://github.com/lucascarneirodev/Dozer.git
cd Dozer
.\build.ps1          # uses the C# compiler included in Windows, no SDK needed
.\dist\Dozer.exe     # starts in the tray, adds a Start menu shortcut and starts at logon
```

The startup entry is a per-user scheduled task named `Dozer` (toggle it from the menu).

## Using it

Click the tray icon (the blue "z") or open **Dozer** from the Start menu to get the window:

- **Containers**: every group, its state (in use, idle and when it will stop, sleeping), last activity
  and ports. Select one to stop or start it now, or tick **Never stop automatically**.
- **Settings**: idle time, check interval, pause, wake on first request, notifications, start with
  Windows, and the advanced thresholds. Changes are saved as you make them.
- **Log**: the latest log lines.

Right-click the tray icon for a quick menu with the same group actions and toggles.

Command line (talks to the running instance):

```powershell
Dozer.exe --stop <group>    # stop now; it wakes on the next request
Dozer.exe --wake <group>    # start a sleeping group now
Dozer.exe --show [tab]      # open the window (tab: containers, settings or log)
Dozer.exe --dump-menu       # write the menu to %USERPROFILE%\.dozer\menu.txt
Dozer.exe --uninstall       # remove the startup task, Start menu shortcut, counting rules and helper container
```

## Settings

`%USERPROFILE%\.dozer\config.json` (reloaded automatically when saved):

| Key | Default | Meaning |
| --- | --- | --- |
| `IdleMinutes` | 15 | minutes without outside traffic or CPU work before a group stops |
| `PollSeconds` | 60 | how often Docker is checked |
| `WakeOnAccess` | true | hold the ports of sleeping groups and start them on connection |
| `ActivityBytesPerMinute` | 128 | outside traffic above this counts as activity |
| `CpuActivePercent` | 15 | CPU use (percent of one core) above this counts as activity; 0 disables |
| `CrashLoopRestarts` | 5 | restarts within 10 minutes that stop a group; 0 disables |
| `StopTimeoutSeconds` | 10 | grace period passed to `docker stop` |
| `WakeTimeoutSeconds` | 120 | how long a waking request may wait for the app to answer |
| `NeverStop` | [] | groups that are never stopped automatically |
| `GroupOverrides` | {} | `"container-name": "group"` |
| `Notifications`, `Paused`, `Verbose` | | as in the menu; `Verbose` logs every measurement |

State (sleeping groups, learned dependencies) is in `state.json` and the log in `dozer.log`, both in the same folder.

## How it works

Dozer runs one tiny helper container, `dozer-helper` (Alpine, `sleep infinity`, 16 MB limit). It is
privileged with the host PID namespace so it can reach the Docker VM's network stack. Through it, Dozer
adds **counting-only** iptables rules: a `DOZER` chain jumped from `DOCKER-USER` and `OUTPUT` for packets in
the connection's original direction. Each rule ends in `RETURN`, so nothing is ever blocked or changed. It
also reads each container's CPU time from its cgroup. The rules are rebuilt whenever containers or
addresses change, and restored automatically if Docker restarts.

Waking relies on a Windows detail: a socket bound to `127.0.0.1:<port>` does not stop Docker from binding
`0.0.0.0`/`[::]:<port>`. So holding the port never blocks a manual `docker start` or `docker compose up`.
Dozer notices the group came back and releases the port.

## Limitations

- Only TCP ports published on the host can wake a group. A container calling a sleeping container directly
  on the Docker network cannot wake it, which is why dependencies are kept awake instead.
- Wake on access listens on `127.0.0.1`. `localhost` works because clients fall back to it when `::1` is
  refused, but a client that only tries `::1`, or a connection from another machine, does not wake a group.
- Containers with no published ports and no dependents wake only from the menu, the command line or Docker.
- Docker Desktop on Windows with the WSL 2 backend is the only setup tested so far.

## License

MIT
