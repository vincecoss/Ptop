# lazyport

A btop-style terminal UI that shows which process listens on which port, with its output, CPU, memory and traffic.

```
╭─┐ports┌─┐12┌─┐/ filter┌───────────────────────────────────────┐sort port┌─┐udp off┌╮╭─┐db-1┌─┐:5432┌────────────┐pid 2681┌╮
│   PORT  ADDRESS      PROCESS               PID  CPU%          MEM CONN    ▼/s    ▲/s WHERE        ││ cpu   ⣀⣀⣠⣤⣀⣀              0.8% │
│ ● 80    *            caddy                 889   0.0 ⣀⣀⣀⣀⣀  25.4M    0      0      0              ││ mem   ⣶⣶⣶⣶⣶⣶               542M │
│ ● 3000  127.0.0.1    node                24898   0.9 ⣀⣀⣀⢀⢀  19.4M    2  1.90K  5.26K ~/code/shop  ││ container db-1                   │
│ ● 5432  *            ◆ db-1               2681   0.8 ⣀⣀⣀⣀⣀   542M    4    310    880 postgres:17  ││ status    Up 5 hours (healthy)   │
╰─┘↑↓ select└─┘⏎ logs└─┘x stop└─┘open└─┘probe└─┘? help└───────────────────────────────────┘3/12└╯╰──────────────────────────────────╯
╭─┐logs┌─┐db-1 :5432┌──────────────────────────────────────────────────────────────────┐docker logs -f db-1┌─┐follow ●┌╮
│ 2026-12-21 15:36:28.660 UTC [1] LOG:  database system is ready to accept connections                                         │
╰─┘tab focus└─┘⏎ zoom└─┘wrap on└─┘clear└────────────────────────────────────────────────────────────────────────┘13 lines└╯
```

## Goal

A development machine runs many servers at once: dev servers, databases in Docker, Homebrew services, and processes you forgot about.
When a port is busy or a request goes to the wrong place, lazyport answers these questions on one screen:

- **Who listens:** the process or Docker container behind each port.
- **Where it runs:** its folder, its container, or the terminal that started it.
- **What it prints:** its logs, found without knowing how it was started.
- **What it costs:** its CPU, memory and network traffic.

You can then probe the port, open it in a browser, or stop the process or container.

## Run it

The flake only sees files that git tracks, so add them first: `git add -A`.

```sh
nix run .                          # build and start
nix develop                        # shell with the .NET 10 SDK, fsautocomplete and fantomas
dotnet run --project src           # inside the dev shell
dotnet run --project src -- --once # print one frame and exit (for scripts and checks)
```

With direnv, `direnv allow` loads the dev shell from `.envrc`.

Options: `-i MS` sets the refresh interval (default 1000). `--once`, `--size WxH`, `--select PORT` and `--plain` control the single-frame mode.

## What it shows

- **Top row**: CPU, memory and network graphs of the selected port's process or container.
  - Process traffic adds up all its TCP sockets (UDP too with `u`), counted since lazyport started.
  - Container traffic comes from the Docker Engine API, so it covers every network of the container.
- **Ports**: every listening TCP socket (UDP with `u`). Each row has the port, bind address, process or container, PID, CPU, memory, established connections, bytes per second through the port, the service the port usually carries, and the folder the process runs in.
  - The dot color is the exposure: yellow for all interfaces, green for loopback only, blue for one interface.
- **Details**: the command line, working folder, user, parent, state, threads, open files, connections and peers.
  - For containers: image, status, compose project, port map, restarts, networks, mounts and command.
  - When the window is too short for the top row, the details pane shows the CPU, memory and traffic graphs.
- **Logs**: the output of the selected port's process or container. See [Logs](#logs).

## Logs

lazyport finds the output of the selected process by itself. It tries these sources in order and uses the first that applies.

| Source | When it applies | What you get |
| --- | --- | --- |
| Docker container | the port is published by a container | `docker logs -f`: the last 500 lines of stdout and stderr, then new lines live |
| Log file | stdout or stderr goes to a regular file | the last 128 KiB of the file, then new lines live; stderr in red when it has its own file |
| tmux pane | the process prints into a tmux pane | the pane's screen and last 1000 lines, refreshed every second, with colors |
| Herdr terminal | the process was started from a Herdr terminal | the terminal's screen and last 1000 lines (`hc read`), refreshed every second, without colors |
| macOS unified log | none of the above, on macOS | `log show` for the last 10 minutes, then `log stream` for the process |
| journald | none of the above, on Linux | `journalctl -u UNIT` for a systemd service, else `journalctl _PID=PID` |

Examples of log files: Homebrew services (`brew services`), launchd jobs with `StandardOutPath`, and `cmd > app.log &`.

What lazyport cannot read:

- **Another terminal window.** Output printed to a Terminal, iTerm or Ghostty tab outside tmux and Herdr cannot be read by other processes.
  - Start the process inside tmux or a Herdr terminal instead.
- **A pipe.** When a parent process reads the output, for example a process manager like `foreman`, only that parent sees it.
  - Select the parent, if it prints to a terminal or a file.
- **The unified log** has only `os_log` messages: it is often empty for dev servers and CLI tools.

The logs pane says where stdout and stderr go when it falls back to the system log.
The pane keeps the last 5000 lines. Use `f` to follow, `w` to wrap, `c` to clear, `Tab` to scroll and `Enter` to zoom.

## Keys

| Key | Action |
| --- | --- |
| `↑ ↓` `j k` | move, or scroll the logs when they have focus |
| `PgUp PgDn` `Home End` `g G` | page, first, last |
| `Tab` | switch focus between ports and logs |
| `Enter` `l` | zoom the logs |
| `/` | filter by port, process, user, folder or container |
| `s` `S` | cycle the sort column, reverse it |
| `u` | show UDP sockets |
| `f` `w` `c` | follow, wrap, clear the logs |
| `o` | open `http://localhost:PORT` |
| `p` | probe the port: server greeting or HTTP `HEAD` |
| `x` `X` | SIGTERM or `docker stop`, SIGKILL or `docker kill` (asks first) |
| `R` | `docker restart` (asks first) |
| `+` `-` | refresh slower, faster |
| `?` | help |
| `q` `Ctrl-C` | quit |

## Where the data comes from

| | macOS | Linux |
| --- | --- | --- |
| Sockets and owners | `netstat -anv` (all users, no root needed) | `/proc/net/{tcp,udp}{,6}` and `/proc/*/fd` |
| Bytes per port and process | per-socket counters from `netstat -anv` | not available |
| Processes | `ps`, `lsof` | `/proc` |
| Containers | `docker ps`, `docker stats`, `docker inspect` | same |
| Container traffic | Docker Engine API on the context's Unix socket | same |

On Linux, the process behind a socket owned by another user stays hidden unless lazyport runs with `sudo`.

## Development

- `src/` holds the F# project. It has no NuGet dependencies beyond FSharp.Core.
- Run `fantomas src` to format.
- After you add a NuGet package, refresh the Nix lock file: `nix build .#default.fetch-deps && ./result deps.json`.
