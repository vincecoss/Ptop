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
- **Details**: CPU, memory and traffic graphs, then the command line, working folder, parent, threads, open files and peers.
  - For containers: image, status, compose project, port map, `docker stats` figures, restarts, networks and mounts.
- **Logs**: the output of the selected listener, found in this order:
  1. a Docker container: `docker logs -f`.
  2. stdout or stderr redirected to a file (Homebrew services, launchd jobs): `tail -f` on that file.
  3. a process running inside a tmux pane: a live mirror of that pane.
  4. anything else: the macOS unified log (`log stream`) or `journalctl` on Linux.
     A process that prints into a plain terminal window cannot be read from outside; the panel says so.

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
