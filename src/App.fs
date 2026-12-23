module Ptop.App

open System
open System.Collections.Concurrent
open System.IO
open System.Runtime.InteropServices
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Ptop.Util
open Ptop.Terminal
open Ptop.Sockets
open Ptop.Collector
open Ptop.Docker
open Ptop.Tunnels
open Ptop.Logs
open Ptop.State

type Ev =
    | KeyEv of ConsoleKeyInfo
    | DataEv
    | QuitEv

type Ctx =
    { Ui: UiState
      Coll: Collector
      Docker: DockerWatcher
      Tunnels: TunnelWatcher
      Events: BlockingCollection<Ev> }

let private post (ctx: Ctx) ev =
    try
        ctx.Events.Add ev
    with _ ->
        ()

let private background (work: unit -> Task) =
    Task.Run(Func<Task>(fun () -> work ())) |> ignore

let private firstLine (s: string) =
    s.Split('\n', StringSplitOptions.RemoveEmptyEntries)
    |> Array.tryHead
    |> Option.map (fun l -> l.Trim())
    |> Option.defaultValue ""

let private describeFd (t: Processes.FdTarget) =
    match t.Type with
    | "" -> "unknown (not visible to this user)"
    | "REG" -> shortenHome t.Name
    | "CHR" when t.Name = "/dev/null" -> "/dev/null (discarded)"
    | "CHR" -> sprintf "the terminal %s" t.Name
    | "PIPE" -> "a pipe read by its parent process"
    | "SOCK" -> "a socket"
    | other -> sprintf "%s %s" other t.Name

let private isTty (t: Processes.FdTarget) =
    t.Type = "CHR"
    && (t.Name.StartsWith "/dev/tty" || t.Name.StartsWith "/dev/pts/")

let private tmuxPaneFor (tty: string) : Task<(string * string * string) option> =
    match Exec.which "tmux" with
    | None -> Task.FromResult None
    | Some tmux ->
        task {
            let! r =
                Exec.run
                    1500
                    tmux
                    [ "list-panes"
                      "-a"
                      "-F"
                      "#{pane_tty} #{pane_id} #{session_name}:#{window_index}.#{pane_index}" ]

            match r with
            | Some r when r.Code = 0 ->
                return
                    r.Out.Split '\n'
                    |> Array.tryPick (fun l ->
                        let t = words l

                        if t.Length >= 3 && t[0] = tty then
                            Some(tmux, t[1], t[2])
                        else
                            None)
            | _ -> return None
        }

let private ancestorsOf (pid: int) : Task<Set<int>> =
    task {
        let! r = Exec.run 3000 "/bin/ps" [ "-axo"; "pid=,ppid=" ]
        let parent = Collections.Generic.Dictionary<int, int>()

        match r with
        | Some r when r.Code = 0 ->
            for l in r.Out.Split '\n' do
                match words l with
                | [| p; pp |] ->
                    match tryInt p, tryInt pp with
                    | Some p, Some pp -> parent[p] <- pp
                    | _ -> ()
                | _ -> ()
        | _ -> ()

        let mutable up = Set.singleton pid
        let mutable cur = pid

        while parent.ContainsKey cur && parent[cur] > 1 && not (up.Contains parent[cur]) do
            cur <- parent[cur]
            up <- up.Add cur

        return up
    }

let private herdrShells = ConcurrentDictionary<string, int>()

let private herdrShellPid (hc: string) (address: string) : Task<int option> =
    task {
        match herdrShells.TryGetValue address with
        | true, p -> return Some p
        | _ ->
            let! r = Exec.run 2000 hc [ "get"; address; "--json" ]

            match r with
            | Some r when r.Code = 0 ->
                try
                    use doc = JsonDocument.Parse r.Out

                    match doc.RootElement.TryGetProperty "pid" with
                    | true, v when v.ValueKind = JsonValueKind.Number ->
                        herdrShells[address] <- v.GetInt32()
                        return Some(v.GetInt32())
                    | _ -> return None
                with _ ->
                    return None
            | _ -> return None
    }

/// The Herdr terminal whose shell started this process: its address and its "space / tab" name.
let private herdrTerminalFor (pid: int) : Task<(string * string * string) option> =
    match Exec.which "hc" with
    | None -> Task.FromResult None
    | Some hc ->
        task {
            let! ls = Exec.run 2000 hc [ "ls"; "--json" ]

            let terminals =
                match ls with
                | Some r when r.Code = 0 ->
                    try
                        use doc = JsonDocument.Parse r.Out

                        [ for t in doc.RootElement.GetProperty("terminals").EnumerateArray() do
                              match t.TryGetProperty "address", t.TryGetProperty "where" with
                              | (true, a), (true, w) -> yield a.GetString(), w.GetString()
                              | (true, a), _ -> yield a.GetString(), a.GetString()
                              | _ -> () ]
                    with _ ->
                        []
                | _ -> []

            if terminals.IsEmpty then
                return None
            else
                let! up = ancestorsOf pid
                let found = ref None

                for (address, where) in terminals do
                    if found.Value.IsNone then
                        let! shell = herdrShellPid hc address

                        if shell |> Option.exists up.Contains then
                            found.Value <- Some(hc, address, where)

                return found.Value
        }

let private systemLog (session: LogSession) (pid: int) =
    task {
        if isMac then
            session.Source <- sprintf "log stream --process %d" pid
            session.Buffer.Note "macOS unified log for this process (os_log output only, often empty for CLI tools):"

            let keep (l: string) =
                l <> ""
                && not (l.StartsWith "Filtering the log data")
                && not (l.StartsWith "Timestamp ")

            let! history =
                Exec.run 8000 "/usr/bin/log" [ "show"; "--last"; "10m"; "--style"; "compact"; "--process"; string pid ]

            match history with
            | Some r ->
                for l in r.Out.Split '\n' do
                    let c = clean l

                    if keep c then
                        session.Buffer.Add(c, Kind.Out)
            | None -> ()

            if not session.Token.IsCancellationRequested then
                streamCommand session "/usr/bin/log" [ "stream"; "--style"; "compact"; "--process"; string pid ] keep
        else
            match Exec.which "journalctl" with
            | None -> session.Buffer.Note "journalctl not found: no system log for this process."
            | Some j ->
                let common = [ "-f"; "-n"; "300"; "--no-pager"; "-o"; "short-iso" ]

                let args =
                    match Processes.systemdUnit pid with
                    | Some unit ->
                        session.Source <- sprintf "journalctl -u %s" unit
                        common @ [ "-u"; unit ]
                    | None ->
                        session.Source <- sprintf "journalctl _PID=%d" pid
                        common @ [ sprintf "_PID=%d" pid ]

                streamCommand session j args (fun _ -> true)
    }

let private startLogs (ctx: Ctx) (l: Listener) : LogSession =
    let session = new LogSession(l.Key)
    let note (t: string) = session.Buffer.Note t

    let work () : Task =
        task {
            match l.Container with
            | Some c ->
                match ctx.Docker.Bin with
                | Some docker ->
                    session.Source <- sprintf "docker logs -f %s" c.Name
                    streamCommand session docker [ "logs"; "-f"; "--tail"; "500"; c.Id ] (fun _ -> true)
                | None -> note "docker CLI not found"
            | None when l.Pid <= 0 ->
                note "The owner of this socket is not visible to your user."
                note "Run ptop with sudo to see its process and its logs."
            | None ->
                let! ex = Processes.extras l.Pid

                let fileOf (t: Processes.FdTarget) =
                    if t.Type = "REG" && File.Exists t.Name then
                        Some t.Name
                    else
                        None

                let files =
                    [ fileOf ex.Stdout, Kind.Out; fileOf ex.Stderr, Kind.Err ]
                    |> List.choose (fun (f, k) -> f |> Option.map (fun f -> f, k))
                    |> List.distinctBy fst

                if not files.IsEmpty then
                    session.Source <- "tail -f " + String.Join(" ", files |> List.map (fst >> Path.GetFileName))

                    for (f, k) in files do
                        note (sprintf "following %s" (shortenHome f))
                        tailFile session f (if files.Length = 1 then Kind.Out else k)
                else
                    let tty = [ ex.Stdout; ex.Stderr ] |> List.tryFind isTty

                    let! pane =
                        match tty with
                        | Some t -> tmuxPaneFor t.Name
                        | None -> Task.FromResult None

                    let! herdr =
                        match pane, tty with
                        | None, Some _ -> herdrTerminalFor l.Pid
                        | _ -> Task.FromResult None

                    match pane, herdr, tty with
                    | Some(tmux, paneId, label), _, Some t ->
                        session.Source <- sprintf "tmux pane %s" label

                        mirror
                            session
                            tmux
                            [ "capture-pane"; "-p"; "-e"; "-J"; "-t"; paneId; "-S"; "-1000" ]
                            (sprintf "tmux pane %s" label)
                            [ { Text = sprintf "mirroring tmux pane %s (%s)" label t.Name
                                Kind = Kind.Note } ]
                    | None, Some(hc, address, where), Some t ->
                        session.Source <- sprintf "hc read %s" address

                        mirror
                            session
                            hc
                            [ "read"; address; "--lines"; "1000" ]
                            (sprintf "Herdr terminal %s" where)
                            [ { Text = sprintf "mirroring Herdr terminal %s · %s (%s)" where address t.Name
                                Kind = Kind.Note } ]
                    | _ ->
                        note (sprintf "stdout → %s" (describeFd ex.Stdout))

                        if ex.Stderr <> ex.Stdout then
                            note (sprintf "stderr → %s" (describeFd ex.Stderr))

                        match tty with
                        | Some t ->
                            note (
                                sprintf "It prints into the terminal on %s, which other processes cannot read." t.Name
                            )

                            note "Start it inside tmux or a Herdr terminal and Ptop mirrors it here."
                        | None -> ()

                        do! systemLog session l.Pid
        }

    background (fun () ->
        task {
            try
                do! work ()
            with ex ->
                note ("log source failed: " + ex.Message)
        })

    session

let private switchLogs (ctx: Ctx) (l: Listener option) =
    ctx.Ui.Logs |> Option.iter (fun s -> (s :> IDisposable).Dispose())
    ctx.Ui.LogScroll <- 0
    ctx.Ui.Logs <- l |> Option.map (startLogs ctx)

let private refreshDetails (ctx: Ctx) (l: Listener) =
    background (fun () ->
        task {
            try
                if l.Pid > 0 then
                    let! ex = Processes.extras l.Pid

                    if ctx.Ui.SelectedKey = l.Key then
                        ctx.Ui.Extra <- Some(l.Pid, ex)

                match l.Container with
                | Some c ->
                    let! ins = ctx.Docker.Inspect c.Id

                    match ins with
                    | Some i when ctx.Ui.SelectedKey = l.Key -> ctx.Ui.Inspect <- Some(c.Id, i)
                    | _ -> ()
                | None -> ()

                post ctx DataEv
            with _ ->
                ()
        })

let private runAction (ctx: Ctx) (label: string) (file: string) (args: string list) =
    ctx.Ui.Say(label + "…")

    background (fun () ->
        task {
            let! r = Exec.run 30000 file args

            match r with
            | Some r when r.Code = 0 -> ctx.Ui.Say(label + ": done")
            | Some r -> ctx.Ui.Say(sprintf "%s failed: %s" label (firstLine (r.Err + "\n" + r.Out)), true)
            | None -> ctx.Ui.Say(label + ": no answer within 30 s", true)

            post ctx DataEv
        })

let private stop (ctx: Ctx) (force: bool) =
    match ctx.Ui.Selection with
    | None -> ()
    | Some l ->
        match l.Container, ctx.Docker.Bin with
        | Some c, Some docker ->
            let verb = if force then "kill" else "stop"

            ctx.Ui.Ask(
                sprintf "docker %s %s ?" verb c.Name,
                (fun () -> runAction ctx (sprintf "docker %s %s" verb c.Name) docker [ verb; c.Id ])
            )
        | _ when l.Pid > 0 ->
            let signal = if force then "KILL" else "TERM"
            let kill = Exec.which "kill" |> Option.defaultValue "/bin/kill"

            ctx.Ui.Ask(
                sprintf "Send SIG%s to %s (pid %d)?" signal l.Name l.Pid,
                (fun () -> runAction ctx (sprintf "kill -%s %d" signal l.Pid) kill [ "-" + signal; string l.Pid ])
            )
        | _ -> ctx.Ui.Say("No process to signal for this port.", true)

let private restart (ctx: Ctx) =
    match ctx.Ui.Selection, ctx.Docker.Bin with
    | Some { Container = Some c }, Some docker ->
        ctx.Ui.Ask(
            sprintf "docker restart %s ?" c.Name,
            (fun () -> runAction ctx (sprintf "docker restart %s" c.Name) docker [ "restart"; c.Id ])
        )
    | _ -> ctx.Ui.Say("R restarts docker containers only.", true)

let private openBrowser (ctx: Ctx) =
    match ctx.Ui.Selection with
    | Some l when l.Proto = Tcp ->
        let tls =
            l.Port = 443
            || l.Port = 8443
            || (ctx.Ui.Probes.TryFind l.Key |> Option.exists (fun p -> p.StartsWith "TLS"))

        let host =
            match l.Addrs with
            | a :: _ when not (isWild a || isLoop a || a.Contains ':') -> a
            | _ -> "localhost"

        let url = sprintf "%s://%s:%d" (if tls then "https" else "http") host l.Port

        let opener =
            if isMac then
                "/usr/bin/open"
            else
                Exec.which "xdg-open" |> Option.defaultValue "xdg-open"

        runAction ctx ("open " + url) opener [ url ]
    | Some _ -> ctx.Ui.Say("Only TCP ports can be opened in a browser.", true)
    | None -> ()

let private probe (ctx: Ctx) =
    match ctx.Ui.Selection with
    | Some l when l.Proto = Tcp ->
        ctx.Ui.Probes <- ctx.Ui.Probes.Add(l.Key, "probing…")

        background (fun () ->
            task {
                let! r = Probe.run l.Port l.Addrs
                ctx.Ui.Probes <- ctx.Ui.Probes.Add(l.Key, r)
                post ctx DataEv
            })
    | Some _ -> ctx.Ui.Say("Probing works on TCP ports only.", true)
    | None -> ()

let private moveTo (ui: UiState) (i: int) =
    if ui.Visible.Length > 0 then
        ui.Selected <- clampi 0 (ui.Visible.Length - 1) i
        ui.SelectedKey <- ui.Visible[ui.Selected].Key

let private handleKey (ctx: Ctx) (k: ConsoleKeyInfo) : bool =
    let ui = ctx.Ui

    if k.Key = ConsoleKey.C && k.Modifiers.HasFlag ConsoleModifiers.Control then
        false
    else
        match ui.Overlay with
        | Confirm(_, action) ->
            ui.Overlay <- ui.Behind
            ui.Behind <- NoOverlay

            if k.KeyChar = 'y' || k.KeyChar = 'Y' then
                action ()

            true
        | Help ->
            ui.Overlay <- NoOverlay
            true
        | Info ->
            let page = max 1 (Console.WindowHeight - 4)

            match k.Key, k.KeyChar with
            | ConsoleKey.UpArrow, _ ->
                moveTo ui (ui.Selected - 1)
                ui.InfoScroll <- 0
            | ConsoleKey.DownArrow, _ ->
                moveTo ui (ui.Selected + 1)
                ui.InfoScroll <- 0
            | _, 'k' -> ui.InfoScroll <- max 0 (ui.InfoScroll - 1)
            | _, 'j' -> ui.InfoScroll <- ui.InfoScroll + 1
            | ConsoleKey.PageUp, _ -> ui.InfoScroll <- max 0 (ui.InfoScroll - page)
            | ConsoleKey.PageDown, _ -> ui.InfoScroll <- ui.InfoScroll + page
            | _, '[' ->
                ui.InfoTab <- max 0 (ui.InfoTab - 1)
                ui.InfoScroll <- 0
            | _, ']' ->
                ui.InfoTab <- ui.InfoTab + 1
                ui.InfoScroll <- 0
            | _, 'p' -> probe ctx
            | _, 'o' -> openBrowser ctx
            | _, 'x' -> stop ctx false
            | _, 'X' -> stop ctx true
            | _, 'R' -> restart ctx
            | ConsoleKey.Escape, _
            | ConsoleKey.Enter, _
            | ConsoleKey.Spacebar, _
            | _, 'q' -> ui.Overlay <- NoOverlay
            | _ -> ()

            true
        | NoOverlay when ui.Editing ->
            match k.Key with
            | ConsoleKey.Escape ->
                ui.Filter <- ""
                ui.Editing <- false
            | ConsoleKey.Enter -> ui.Editing <- false
            | ConsoleKey.Backspace ->
                if ui.Filter.Length > 0 then
                    ui.Filter <- ui.Filter.Substring(0, ui.Filter.Length - 1)
            | ConsoleKey.UpArrow -> moveTo ui (ui.Selected - 1)
            | ConsoleKey.DownArrow -> moveTo ui (ui.Selected + 1)
            | _ when not (Char.IsControl k.KeyChar) -> ui.Filter <- ui.Filter + string k.KeyChar
            | _ -> ()

            true
        | NoOverlay ->
            let logs = ui.Focus = FocusLogs || ui.ZoomLogs
            let page = max 1 ((if logs then ui.LogRows else ui.ListRows) - 1)

            let scroll delta =
                ui.LogScroll <- max 0 (ui.LogScroll + delta)

            match k.Key, k.KeyChar with
            | _, 'q' -> false
            | ConsoleKey.Escape, _ ->
                if ui.ZoomLogs then
                    ui.ZoomLogs <- false
                elif ui.Filter <> "" then
                    ui.Filter <- ""
                elif ui.Focus = FocusLogs then
                    ui.Focus <- FocusList

                true
            | ConsoleKey.Tab, _ ->
                ui.Focus <- (if ui.Focus = FocusList then FocusLogs else FocusList)
                true
            | ConsoleKey.UpArrow, _
            | _, 'k' ->
                (if logs then scroll 1 else moveTo ui (ui.Selected - 1))
                true
            | ConsoleKey.DownArrow, _
            | _, 'j' ->
                (if logs then scroll (-1) else moveTo ui (ui.Selected + 1))
                true
            | ConsoleKey.PageUp, _ ->
                (if logs then scroll page else moveTo ui (ui.Selected - page))
                true
            | ConsoleKey.PageDown, _ ->
                (if logs then
                     scroll (-page)
                 else
                     moveTo ui (ui.Selected + page))

                true
            | ConsoleKey.Home, _
            | _, 'g' ->
                (if logs then
                     ui.LogScroll <- Int32.MaxValue / 2
                 else
                     moveTo ui 0)

                true
            | ConsoleKey.End, _
            | _, 'G' ->
                (if logs then
                     ui.LogScroll <- 0
                 else
                     moveTo ui (ui.Visible.Length - 1))

                true
            | ConsoleKey.Enter, _
            | _, 'l' ->
                ui.ZoomLogs <- not ui.ZoomLogs
                true
            | ConsoleKey.Spacebar, _ when ui.Selection.IsSome ->
                ui.Overlay <- Info
                ui.InfoScroll <- 0
                ui.InfoTab <- 0
                true
            | _, '/' ->
                ui.Editing <- true
                true
            | _, 's' ->
                ui.Sort <- nextSort ui.Sort
                ui.Reverse <- false
                true
            | _, 'S' ->
                ui.Reverse <- not ui.Reverse
                true
            | _, 'u' ->
                ui.ShowUdp <- not ui.ShowUdp
                ctx.Coll.IncludeUdp <- ui.ShowUdp

                ui.Say(
                    if ui.ShowUdp then
                        "UDP shown from the next refresh"
                    else
                        "UDP hidden"
                )

                true
            | _, 'f' ->
                ui.LogScroll <- 0
                true
            | _, 'w' ->
                ui.LogWrap <- not ui.LogWrap
                true
            | _, 'c' ->
                ui.Logs |> Option.iter (fun s -> s.Buffer.Clear())
                true
            | _, 'o' ->
                openBrowser ctx
                true
            | _, 'p' ->
                probe ctx
                true
            | _, 'x' ->
                stop ctx false
                true
            | _, 'X' ->
                stop ctx true
                true
            | _, 'R' ->
                restart ctx
                true
            | _, '?'
            | _, 'h' ->
                ui.Overlay <- Help
                true
            | _, '+' ->
                ctx.Coll.IntervalMs <- min 10000 (ctx.Coll.IntervalMs + 250)
                ui.Say(sprintf "refresh every %d ms" ctx.Coll.IntervalMs)
                true
            | _, '-' ->
                ctx.Coll.IntervalMs <- max 250 (ctx.Coll.IntervalMs - 250)
                ui.Say(sprintf "refresh every %d ms" ctx.Coll.IntervalMs)
                true
            | _ -> true

let private newCtx (intervalMs: int) =
    let docker = new DockerWatcher()
    let tunnels = new TunnelWatcher()
    let coll = Collector(docker, tunnels)
    coll.IntervalMs <- intervalMs

    { Ui = UiState()
      Coll = coll
      Docker = docker
      Tunnels = tunnels
      Events = new BlockingCollection<Ev>() }

let private shutdown (ctx: Ctx) (cts: CancellationTokenSource) =
    cts.Cancel()
    ctx.Ui.Logs |> Option.iter (fun s -> (s :> IDisposable).Dispose())
    (ctx.Docker :> IDisposable).Dispose()
    (ctx.Tunnels :> IDisposable).Dispose()

let run (intervalMs: int) =
    let ctx = newCtx intervalMs
    let ui = ctx.Ui
    use cts = new CancellationTokenSource()
    ctx.Coll.Updated.Add(fun () -> post ctx DataEv)
    ctx.Docker.Start cts.Token
    ctx.Tunnels.Start cts.Token
    ctx.Coll.Start cts.Token

    let onSignal =
        Action<PosixSignalContext>(fun c ->
            c.Cancel <- true
            post ctx QuitEv)

    use _term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, onSignal)
    use _hup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, onSignal)
    use _int = PosixSignalRegistration.Create(PosixSignal.SIGINT, onSignal)

    Console.TreatControlCAsInput <- true
    let screen = Screen(Tty.detectTrueColor ())
    Tty.enter ()

    let reader =
        Thread(
            (fun () ->
                try
                    while true do
                        post ctx (KeyEv(Console.ReadKey true))
                with _ ->
                    ()),
            IsBackground = true
        )

    reader.Start()

    try
        let running = ref true
        let mutable dirty = true
        let mutable pendingKey = "\u0000"
        let mutable pendingAt = DateTime.MinValue
        let mutable detailsAt = DateTime.MinValue
        let mutable logVersion = -1L
        let mutable lastSize = (0, 0)
        let mutable lastSecond = -1

        while running.Value do
            let mutable ev = Unchecked.defaultof<Ev>

            if ctx.Events.TryTake(&ev, 100) then
                let mutable more = true

                while more do
                    match ev with
                    | KeyEv k ->
                        if not (handleKey ctx k) then
                            running.Value <- false
                    | QuitEv -> running.Value <- false
                    | DataEv -> ()

                    dirty <- true
                    more <- ctx.Events.TryTake(&ev)

            ui.Visible <- computeVisible ui ctx.Coll.Snapshot
            syncSelection ui
            ctx.Docker.Focus <- focusedContainer ui
            let now = DateTime.UtcNow
            let selected = ui.SelectedKey
            let showing = ui.Logs |> Option.map (fun s -> s.Key) |> Option.defaultValue ""

            // Wait for the cursor to settle so scrolling through the list does not spawn a log reader per row.
            if selected <> showing then
                if pendingKey <> selected then
                    pendingKey <- selected
                    pendingAt <- now
                elif (now - pendingAt).TotalMilliseconds >= 180.0 then
                    switchLogs ctx ui.Selection
                    ui.Selection |> Option.iter (refreshDetails ctx)
                    detailsAt <- now
                    dirty <- true
            elif (now - detailsAt).TotalSeconds >= 3.0 then
                ui.Selection |> Option.iter (refreshDetails ctx)
                detailsAt <- now

            let v = ui.Logs |> Option.map (fun s -> s.Buffer.Version) |> Option.defaultValue -1L

            if v <> logVersion then
                logVersion <- v
                dirty <- true

            let size = Tty.size ()

            if size <> lastSize then
                lastSize <- size
                let w, h = size
                screen.Resize(w, h)
                screen.Invalidate()
                dirty <- true

            if DateTime.Now.Second <> lastSecond then
                lastSecond <- DateTime.Now.Second
                dirty <- true

            if dirty && running.Value then
                View.draw screen ui ctx.Coll.Snapshot ctx.Coll ctx.Docker
                Tty.write (screen.Render())
                dirty <- false
    finally
        shutdown ctx cts
        Tty.leave ()

/// Collects for a few seconds and prints a single frame: for scripts, screenshots and smoke tests.
let once (intervalMs: int) (width: int) (height: int) (ansi: bool) (select: int option) (info: bool) =
    let ctx = newCtx intervalMs
    let ui = ctx.Ui
    use cts = new CancellationTokenSource()
    ctx.Docker.Start cts.Token
    ctx.Tunnels.Start cts.Token
    Thread.Sleep 1500
    ctx.Coll.Tick().Wait()
    Thread.Sleep 1000
    ctx.Coll.Tick().Wait()
    ui.Visible <- computeVisible ui ctx.Coll.Snapshot

    match select with
    | Some port ->
        match ui.Visible |> Array.tryFindIndex (fun l -> l.Port = port) with
        | Some i -> moveTo ui i
        | None -> ()
    | None -> ()

    syncSelection ui
    ctx.Docker.Focus <- focusedContainer ui
    switchLogs ctx ui.Selection
    ui.Selection |> Option.iter (refreshDetails ctx)
    Thread.Sleep 1000
    ctx.Coll.Tick().Wait()
    Thread.Sleep 2000
    ctx.Coll.Tick().Wait()
    ui.Visible <- computeVisible ui ctx.Coll.Snapshot
    syncSelection ui

    if info && ui.Selection.IsSome then
        ui.Overlay <- Info

    let screen = Screen(true)
    screen.Resize(width, height)
    View.draw screen ui ctx.Coll.Snapshot ctx.Coll ctx.Docker
    let out = Console.OpenStandardOutput()
    let bytes = Text.Encoding.UTF8.GetBytes(screen.Dump ansi)
    out.Write(bytes, 0, bytes.Length)
    out.Flush()
    shutdown ctx cts
