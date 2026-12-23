module Ptop.View

open System
open Ptop.Util
open Ptop.Terminal
open Ptop.Widgets
open Ptop.Sockets
open Ptop.Collector
open Ptop.Docker
open Ptop.Logs
open Ptop.State

let private txt (s: Screen) x y maxX (str: string) color attr =
    s.Text(x, y, maxX, str, color, KeepBg, attr) |> ignore

let private txtR (s: Screen) rightX y (str: string) color attr =
    s.Text(rightX - str.Length, y, rightX, str, color, KeepBg, attr) |> ignore

let private brighten (c: int) = mix c 0xffffff 0.35

let private fmtAddr (a: string) (port: int) =
    if a.Contains ':' then
        sprintf "[%s]:%d" a port
    else
        sprintf "%s:%d" a port

let private peak (floor: float) (vals: float[]) = max floor (Array.fold max 0.0 vals)

let private ramBytes = lazy (float (GC.GetGCMemoryInfo().TotalAvailableMemoryBytes))

let private subjectSegs (ui: UiState) =
    match ui.Selection with
    | Some l ->
        match l.Container with
        | Some c -> [ seg "" c.Name Theme.docker ]
        | None -> [ seg "" l.Name Theme.title ]
    | None -> []

let private niceCeil (v: float) =
    [| 1.0; 2.0; 5.0; 10.0; 25.0; 50.0; 100.0; 200.0; 400.0; 800.0; 1600.0 |]
    |> Array.tryFind (fun step -> step >= v)
    |> Option.defaultValue v

let private noSelection (s: Screen) x y x1 =
    txt s (x + 2) (y + 1) x1 "select a port" Theme.graphText Attr.Italic

let private drawCpu (s: Screen) x y w h (ui: UiState) (snap: Snapshot) (coll: Collector) (docker: DockerWatcher) =
    box s x y w h Theme.cpuBox
    let x1 = x + w - 1

    let used =
        borderSegs
            s
            y
            (x + 1)
            x1
            Theme.cpuBox
            true
            false
            ([ seg "" "ptop" Theme.title; seg "" "cpu" Theme.title ] @ subjectSegs ui)

    borderSegs s y (x + 1 + used) x1 Theme.cpuBox true true [ seg "" (DateTime.Now.ToString "HH:mm:ss") Theme.title ]
    |> ignore

    match ui.Selection with
    | None -> noSelection s x y x1
    | Some l ->
        let threads =
            match ui.Extra with
            | Some(pid, ex) when pid = l.Pid -> ex.Threads
            | _ -> None

        let hist, facts, bottom =
            match l.Container with
            | Some c ->
                let pids =
                    docker.Stats c.Short
                    |> Option.map (fun st -> [ "pids", string st.Pids ])
                    |> Option.defaultValue []

                Some(docker.CpuHistory c.Short), pids, [ seg "" c.Status Theme.fg ]
            | None when l.Pid > 0 ->
                let p = snap.Procs.TryFind l.Pid

                Some(coll.CpuHistory l.Pid),
                [ match p with
                  | Some p -> "time", fmtSecs p.CpuSec
                  | None -> ()
                  match threads with
                  | Some t -> "threads", string t
                  | None -> ()
                  match p with
                  | Some p -> "state", p.State
                  | None -> () ],
                [ seg "" (sprintf "pid %d" l.Pid) Theme.fg
                  if l.Uptime > 0.0 then
                      seg "" ("up " + fmtSecs l.Uptime) Theme.fg ]
            | None -> None, [], []

        borderSegs s (y + h - 1) (x + 1) x1 Theme.cpuBox false false bottom |> ignore

        let ix, iy, iw, ih = x + 1, y + 1, w - 2, h - 2
        let panelW = if iw >= 50 then 18 else 0
        let gw = iw - panelW

        match hist with
        | None -> txt s (ix + 1) iy (ix + iw) "no process visible (try sudo)" Theme.graphText Attr.Italic
        | Some hh ->
            let vals = hh.Tail(gw * 2)
            let top = niceCeil (peak l.Cpu vals)
            graph s ix iy gw ih (vals |> Array.map (fun v -> v / top)) Theme.cpuGrad false
            let avg = if vals.Length = 0 then 0.0 else Array.average vals
            let hi = if vals.Length = 0 then 0.0 else Array.max vals

            let rows =
                [ "CPU", sprintf "%.1f%%" l.Cpu
                  "avg", sprintf "%.1f%%" avg
                  "peak", sprintf "%.1f%%" hi ]
                @ facts
                @ [ "scale", sprintf "%g%%" top ]

            if panelW = 0 then
                txt s (ix + 1) iy (ix + gw) (sprintf "CPU %.1f%%" l.Cpu) Theme.title Attr.Bold
            else
                let px = ix + gw + 1

                rows
                |> List.iteri (fun i (k, v) ->
                    if i < ih then
                        let first = i = 0
                        txt s px (iy + i) (px + 8) k (if first then Theme.title else Theme.graphText) Attr.Bold

                        txtR
                            s
                            (ix + iw - 1)
                            (iy + i)
                            v
                            (if first then
                                 Theme.at Theme.procGrad (l.Cpu / 100.0)
                             else
                                 Theme.fg)
                            (if first then Attr.Bold else Attr.Plain))


let private drawMem (s: Screen) x y w h (ui: UiState) (coll: Collector) (docker: DockerWatcher) =
    box s x y w h Theme.memBox
    let x1 = x + w - 1

    let used =
        borderSegs s y (x + 1) x1 Theme.memBox true false [ seg "" "mem" Theme.title ]

    match ui.Selection with
    | None -> noSelection s x y x1
    | Some l ->
        let ram = ramBytes.Force()

        let label, ofTotal, ofLabel, hist, bottom =
            match l.Container with
            | Some c ->
                let st = docker.Stats c.Short
                let limit = st |> Option.map (fun st -> st.MemLimit) |> Option.defaultValue 0.0

                let io =
                    st
                    |> Option.map (fun st ->
                        [ seg "" (sprintf "disk ▼%s ▲%s" (fmtBytes st.BlockR) (fmtBytes st.BlockW)) Theme.fg ])
                    |> Option.defaultValue []

                "Used", limit, "limit", Some(docker.MemHistory c.Short), io
            | None when l.Pid > 0 -> "Resident", ram, "ram", Some(coll.MemHistory l.Pid), []
            | None -> "Resident", ram, "ram", None, []

        if ofTotal > 0.0 then
            borderSegs
                s
                y
                (x + 1 + used)
                x1
                Theme.memBox
                true
                true
                [ seg "" (fmtBytes ofTotal + " " + ofLabel) Theme.fg ]
            |> ignore

        borderSegs s (y + h - 1) (x + 1) x1 Theme.memBox false false bottom |> ignore

        let ix, iy, iw, ih = x + 2, y + 1, w - 4, h - 2

        match hist with
        | None -> txt s ix iy (ix + iw) "no process visible (try sudo)" Theme.graphText Attr.Italic
        | Some hh ->
            txt s ix iy (ix + iw) (label + ":") Theme.title Attr.Bold
            txtR s (ix + iw) iy (fmtBytes l.Mem) Theme.fg Attr.Bold

            if ofTotal > 0.0 then
                let frac = l.Mem / ofTotal
                meter s ix (iy + 1) (iw - 7) frac Theme.usedGrad
                txtR s (ix + iw) (iy + 1) (sprintf "%.1f%%" (frac * 100.0)) Theme.fg Attr.Plain

            let graphH = ih - 3

            if graphH >= 1 then
                let vals = hh.Tail(iw * 2)
                let top = peak 1.0 vals * 1.15
                graph s ix (iy + 2) iw graphH (vals |> Array.map (fun v -> v / top)) Theme.memLineGrad false

                if vals.Length > 0 then
                    txt s ix (iy + ih - 1) (ix + iw) ("low " + fmtBytes (Array.min vals)) Theme.graphText Attr.Plain
                    txtR s (ix + iw) (iy + ih - 1) ("peak " + fmtBytes (Array.max vals)) Theme.graphText Attr.Plain

let private drawNet (s: Screen) x y w h (ui: UiState) (snap: Snapshot) (coll: Collector) (docker: DockerWatcher) =
    box s x y w h Theme.netBox
    let x1 = x + w - 1

    let used =
        borderSegs s y (x + 1) x1 Theme.netBox true false [ seg "" "net" Theme.title ]

    let ix, iy, iw, ih = x + 1, y + 1, w - 2, h - 2

    let show (u: NetUse) (rx: History) (tx: History) (scope: string) =
        borderSegs s y (x + 1 + used) x1 Theme.netBox true true [ seg "" scope Theme.fg ]
        |> ignore

        let downH = (ih + 1) / 2
        let upH = ih - downH
        let rv = rx.Tail(iw * 2)
        let tv = tx.Tail(iw * 2)
        let scale = peak 1024.0 (Array.append rv tv)
        graph s ix iy iw downH (rv |> Array.map (fun v -> v / scale)) Theme.downGrad false
        graph s ix (iy + downH) iw upH (tv |> Array.map (fun v -> v / scale)) Theme.upGrad true
        txt s (ix + 1) iy x1 (sprintf "▼ %s/s" (fmtBytes u.InRate)) Theme.down Attr.Bold
        txt s (ix + 1) (iy + ih - 1) x1 (sprintf "▲ %s/s" (fmtBytes u.OutRate)) Theme.up Attr.Bold
        txtR s (ix + iw) iy (sprintf "total %s" (fmtBytes (float u.InTotal))) Theme.graphText Attr.Plain

        txtR s (ix + iw) (iy + ih - 1) (sprintf "total %s" (fmtBytes (float u.OutTotal))) Theme.graphText Attr.Plain

        borderSegs
            s
            (y + h - 1)
            (x + 1)
            x1
            Theme.netBox
            false
            false
            [ seg "" (sprintf "scale %s/s" (fmtBytes scale)) Theme.graphText ]
        |> ignore

    let note (msg: string) =
        txt s (ix + 1) iy (ix + iw) msg Theme.graphText Attr.Italic

    match ui.Selection with
    | None -> noSelection s x y x1
    | Some l ->
        match l.Container with
        | Some c when docker.ExactNet && docker.Focus = c.Id ->
            let rx, tx = docker.FocusNetHistory

            match docker.FocusNet with
            | Some u -> show u rx tx "container"
            | None -> note "sampling the container's network…"
        | Some c ->
            match docker.Stats c.Short with
            | Some st ->
                note "rates need the Docker Engine socket"

                txt
                    s
                    (ix + 1)
                    (iy + 1)
                    (ix + iw)
                    (sprintf "▼ %s  ▲ %s in total" (fmtBytes st.NetRx) (fmtBytes st.NetTx))
                    Theme.fg
                    Attr.Plain
            | None -> note "waiting for docker stats…"
        | None when l.Pid > 0 && snap.SocketBytes ->
            let u =
                snap.ProcNet
                |> Map.tryFind l.Pid
                |> Option.defaultValue
                    { InRate = 0.0
                      OutRate = 0.0
                      InTotal = 0L
                      OutTotal = 0L
                      Sockets = 0 }

            let protos = if ui.ShowUdp then "tcp+udp" else "tcp"

            show
                u
                (coll.NetInHistory l.Pid)
                (coll.NetOutHistory l.Pid)
                (sprintf "%d %s socket%s" u.Sockets protos (if u.Sockets = 1 then "" else "s"))
        | None when l.Pid > 0 -> note "no per-process byte counters on this system"
        | None -> note "no process visible (try sudo)"

type private Col =
    { Id: string
      Head: string
      W: int
      Prio: int
      Right: bool }

/// W is the minimum width; the "where" column takes whatever is left once the rest are placed.
let private columns =
    [ { Id = "port"
        Head = "  PORT"
        W = 7
        Prio = 0
        Right = false }
      { Id = "proto"
        Head = "PROTO"
        W = 5
        Prio = 11
        Right = false }
      { Id = "addr"
        Head = "ADDRESS"
        W = 12
        Prio = 7
        Right = false }
      { Id = "proc"
        Head = "PROCESS"
        W = 18
        Prio = 0
        Right = false }
      { Id = "pid"
        Head = "PID"
        W = 6
        Prio = 4
        Right = true }
      { Id = "user"
        Head = "USER"
        W = 9
        Prio = 10
        Right = false }
      { Id = "cpu"
        Head = "CPU%"
        W = 5
        Prio = 1
        Right = true }
      { Id = "spark"
        Head = ""
        W = 5
        Prio = 9
        Right = false }
      { Id = "mem"
        Head = "MEM"
        W = 6
        Prio = 2
        Right = true }
      { Id = "conn"
        Head = "CONN"
        W = 4
        Prio = 5
        Right = true }
      { Id = "rx"
        Head = "▼/s"
        W = 6
        Prio = 6
        Right = true }
      { Id = "tx"
        Head = "▲/s"
        W = 6
        Prio = 6
        Right = true }
      { Id = "svc"
        Head = "SERVICE"
        W = 10
        Prio = 8
        Right = false }
      { Id = "where"
        Head = "WHERE"
        W = 16
        Prio = 3
        Right = false } ]

let private chooseCols (avail: int) =
    let mutable used = 0

    let chosen =
        [ for c in columns |> List.sortBy (fun c -> c.Prio) do
              if used + c.W + 1 <= avail then
                  used <- used + c.W + 1
                  yield c.Id ]
        |> Set.ofList

    let grow = if chosen.Contains "where" then "where" else "proc"
    let spare = avail - used

    columns
    |> List.filter (fun c -> chosen.Contains c.Id)
    |> List.map (fun c -> if c.Id = grow then { c with W = c.W + spare } else c)

let private sortCol =
    function
    | ByPort -> "port"
    | ByProcess -> "proc"
    | ByCpu -> "cpu"
    | ByMem -> "mem"
    | ByConns -> "conn"
    | ByTraffic -> "rx"

let private exposureColor =
    function
    | Local -> Theme.exLocal
    | Network -> Theme.exNetwork
    | Open -> Theme.exOpen

let private drawCell (s: Screen) cx ry (c: Col) (l: Listener) (sel: bool) (coll: Collector) (docker: DockerWatcher) =
    let maxX = cx + c.W

    let put (text: string) (color: int) =
        let t = if c.Right then padL c.W text else trunc c.W text
        txt s cx ry maxX t (if sel then Theme.selFg else color) (if sel then Attr.Bold else Attr.Plain)

    match c.Id with
    | "port" ->
        s.Set(cx, ry, int (if l.Tunnels.IsEmpty then '●' else '↗'), exposureColor l.Exposure, KeepBg, Attr.Plain)
        txt s (cx + 2) ry maxX (string l.Port) (if sel then Theme.selFg else Theme.title) Attr.Bold
    | "proto" -> put (protoName l.Proto) Theme.graphText
    | "addr" ->
        put
            (match l.Addrs with
             | [] -> ""
             | [ a ] -> a
             | a :: rest -> sprintf "%s +%d" a rest.Length)
            Theme.fg
    | "proc" ->
        match l.Container with
        | Some ct ->
            s.Set(cx, ry, int '◆', Theme.docker, KeepBg, Attr.Plain)

            txt
                s
                (cx + 2)
                ry
                maxX
                (trunc (c.W - 2) ct.Name)
                (if sel then Theme.selFg else Theme.docker)
                (if sel then Attr.Bold else Attr.Plain)
        | None -> put l.Name Theme.fg
    | "pid" -> put (if l.Pid > 0 then string l.Pid else "-") Theme.graphText
    | "user" -> put l.User Theme.graphText
    | "cpu" -> put (sprintf "%.1f" l.Cpu) (Theme.at Theme.procGrad (l.Cpu / 100.0))
    | "spark" ->
        let hist =
            match l.Container with
            | Some ct -> Some(docker.CpuHistory ct.Short)
            | None when l.Pid > 0 -> Some(coll.CpuHistory l.Pid)
            | None -> None

        hist
        |> Option.iter (fun hh -> spark s cx ry c.W (hh.Tail(c.W * 2) |> Array.map (fun v -> v / 100.0)) Theme.procGrad)
    | "mem" -> put (if l.Mem > 0.0 then fmtBytes l.Mem else "-") Theme.fg
    | "conn" -> put (string l.Conns) (if l.Conns > 0 then Theme.title else Theme.inactive)
    | "rx" -> put (if l.HasBytes then fmtRate l.RxRate else "-") (if l.RxRate > 0.5 then Theme.down else Theme.inactive)
    | "tx" -> put (if l.HasBytes then fmtRate l.TxRate else "-") (if l.TxRate > 0.5 then Theme.up else Theme.inactive)
    | "svc" -> put l.Service Theme.graphText
    | "where" ->
        match l.Container with
        | Some ct ->
            let proj = ct.Label "com.docker.compose.project"
            let svc = ct.Label "com.docker.compose.service"

            let text =
                if proj <> "" then
                    sprintf "%s/%s · %s" proj svc ct.Image
                else
                    ct.Image

            put text Theme.graphText
        | None ->
            let t =
                if l.Cwd = "/" then
                    ""
                else
                    truncLeft c.W (shortenHome l.Cwd)

            txt s cx ry maxX t (if sel then Theme.selFg else Theme.graphText) Attr.Plain
    | _ -> ()

let private drawPorts (s: Screen) x y w h (ui: UiState) (snap: Snapshot) (coll: Collector) (docker: DockerWatcher) =
    let focused = ui.Focus = FocusList
    let border = if focused then brighten Theme.procBox else Theme.procBox
    box s x y w h border
    let x1 = x + w - 1
    let vis = ui.Visible

    let total =
        snap.Listeners
        |> List.filter (fun l -> ui.ShowUdp || l.Proto = Tcp)
        |> List.length

    let filterSeg =
        if ui.Editing || ui.Filter <> "" then
            seg "/" (" " + ui.Filter + (if ui.Editing then "█" else "")) Theme.title
        else
            seg "/" " filter" Theme.graphText

    let used =
        borderSegs
            s
            y
            (x + 1)
            x1
            border
            true
            false
            [ seg "" "ports" Theme.title
              seg
                  ""
                  (if vis.Length = total then
                       string total
                   else
                       sprintf "%d of %d" vis.Length total)
                  Theme.fg
              filterSeg ]

    borderSegs
        s
        y
        (x + 1 + used)
        x1
        border
        true
        true
        [ seg "s" (sprintf "ort %s%s" (sortName ui.Sort) (if ui.Reverse then " ↑" else "")) Theme.fg
          seg "u" (if ui.ShowUdp then "dp on" else "dp off") Theme.fg ]
    |> ignore

    let by = y + h - 1

    let usedB =
        match ui.Flash with
        | Some f when (DateTime.Now - f.At).TotalSeconds < 5.0 ->
            borderSegs s by (x + 1) x1 border false false [ seg "" f.Text (if f.IsError then Theme.err else Theme.ok) ]
        | _ ->
            borderSegs
                s
                by
                (x + 1)
                x1
                border
                false
                false
                [ seg "↑↓" " select" Theme.fg
                  seg "⏎" " logs" Theme.fg
                  seg "x" " stop" Theme.fg
                  seg "o" "pen" Theme.fg
                  seg "p" "robe" Theme.fg
                  seg "?" " help" Theme.fg ]

    let pos = sprintf "%d/%d" (if vis.Length = 0 then 0 else ui.Selected + 1) vis.Length

    let errSeg =
        match snap.Error with
        | Some e -> [ seg "" e Theme.err ]
        | None -> []

    borderSegs s by (x + 1 + usedB) x1 border false true (errSeg @ [ seg "" pos Theme.fg ])
    |> ignore

    let ix, iy, iw, ih = x + 1, y + 1, w - 2, h - 2
    let cols = chooseCols (iw - 1)
    let mutable cx = ix + 1

    for c in cols do
        let isSort = sortCol ui.Sort = c.Id
        let head = if c.Right then padL c.W c.Head else padR c.W c.Head
        txt s cx iy (cx + c.W) head (if isSort then Theme.hi else Theme.title) Attr.Bold
        cx <- cx + c.W + 1

    let rows = max 1 (ih - 1)
    ui.ListRows <- rows

    if ui.Selected < ui.ListScroll then
        ui.ListScroll <- ui.Selected

    if ui.Selected >= ui.ListScroll + rows then
        ui.ListScroll <- ui.Selected - rows + 1

    ui.ListScroll <- clampi 0 (max 0 (vis.Length - rows)) ui.ListScroll

    if vis.Length = 0 then
        let msg =
            if snap.At = DateTime.MinValue then "scanning sockets…"
            elif ui.Filter <> "" then "no port matches the filter"
            else "nothing is listening"

        txt s (ix + 2) (iy + 2) x1 msg Theme.graphText Attr.Italic

    for r in 0 .. rows - 1 do
        let idx = ui.ListScroll + r

        if idx < vis.Length then
            let l = vis[idx]
            let ry = iy + 1 + r
            let sel = idx = ui.Selected

            if sel then
                s.Fill(ix, ry, iw, 1, (if focused then Theme.selBg else Theme.selBgDim))

            let mutable cx = ix + 1

            for c in cols do
                drawCell s cx ry c l sel coll docker
                cx <- cx + c.W + 1

    if ui.ListScroll > 0 then
        s.Set(x1, iy + 1, int '▲', Theme.title, KeepBg, Attr.Plain)

    if ui.ListScroll + rows < vis.Length then
        s.Set(x1, y + h - 2, int '▼', Theme.title, KeepBg, Attr.Plain)

let private wrapText (width: int) (text: string) =
    if width <= 0 then
        []
    else
        [ let mutable rest = text

          while rest.Length > width do
              yield rest.Substring(0, width)
              rest <- rest.Substring width

          if rest <> "" then
              yield rest ]

type private Show =
    | Always
    | WithGraphs
    | InfoOnly

/// One line of the details pane and the info popup. Lines caps its wrapped height in the pane only.
type private Fact =
    { Key: string
      Value: string
      Color: int
      Lines: int
      Show: Show }

let private bindText (addrs: string list) =
    if addrs |> List.exists isWild then "all interfaces"
    elif addrs |> List.forall isLoop then "loopback only"
    else "one interface"

let private reachText (snap: Snapshot) (l: Listener) =
    let tools =
        l.Tunnels |> List.map (fun t -> t.Tool) |> List.distinct |> String.concat ", "

    match l.Exposure with
    | Open when l.Tunnels |> List.exists (fun t -> t.Internet) -> "internet via " + tools
    | Open when onPublicAddr snap.PublicAddrs l.Addrs ->
        l.Addrs
        |> List.tryFind snap.PublicAddrs.Contains
        |> Option.orElse (Seq.tryHead snap.PublicAddrs)
        |> Option.map (sprintf "internet: public address %s")
        |> Option.defaultValue "internet"
    | Open -> "your networks: the macOS firewall is off"
    | Network when l.Tunnels.IsEmpty && snap.Firewall = Some true -> "local network, if the firewall allows the app"
    | Network when l.Tunnels.IsEmpty -> "local network"
    | Network when l.Addrs |> List.forall isLoop -> "tailnet via " + tools
    | Network -> "local network, tailnet via " + tools
    | Local -> "this machine only"

let private tunnelColor (t: Tunnels.Tunnel) =
    if t.Internet then Theme.exOpen else Theme.exNetwork

let private facts (ui: UiState) (snap: Snapshot) (docker: DockerWatcher) (l: Listener) : Fact list =
    let fact show lines key value color =
        { Key = key
          Value = value
          Color = color
          Lines = lines
          Show = show }

    let one = fact Always 1
    let wrap lines = fact Always lines
    let graphs = fact WithGraphs 1
    let info = fact InfoOnly 1

    let extra =
        match ui.Extra with
        | Some(pid, ex) when pid = l.Pid -> Some ex
        | _ -> None

    [ wrap
          2
          "listen"
          (sprintf
              "%s %s · %s"
              (protoName l.Proto)
              (String.Join(" ", l.Addrs |> List.map (fun a -> fmtAddr a l.Port)))
              (bindText l.Addrs))
          (exposureColor (exposureOf snap.PublicAddrs snap.Firewall [] l.Addrs))
      one "reach" (reachText snap l) (exposureColor l.Exposure)

      for t in l.Tunnels do
          wrap
              2
              "tunnel"
              (sprintf "%s %s" t.Tool (if t.Url = "" then "(public URL not reported)" else t.Url))
              (tunnelColor t)

          if t.Pid > 0 then
              info "tunnel pid" (string t.Pid) Theme.fg

      if l.Pid > 0 then
          for t in snap.Tunnels |> List.filter (fun t -> t.Pid = l.Pid) do
              wrap 2 "forwards" (sprintf "%s → :%d" (if t.Url = "" then t.Tool else t.Url) t.Port) (tunnelColor t)

      one "service" l.Service Theme.fg

      match l.Container with
      | Some c ->
          let ins =
              match ui.Inspect with
              | Some(id, i) when id = c.Id -> Some i
              | _ -> None

          one "container" (sprintf "%s  %s" c.Name c.Short) Theme.docker
          one "image" c.Image Theme.fg

          let health =
              ins
              |> Option.map (fun i -> i.Health)
              |> Option.filter (fun h -> h <> "")
              |> Option.defaultValue ""

          one
              "status"
              c.Status
              (if c.State <> "running" || health = "unhealthy" then
                   Theme.err
               else
                   Theme.ok)

          let proj = c.Label "com.docker.compose.project"

          if proj <> "" then
              one "compose" (sprintf "%s / %s" proj (c.Label "com.docker.compose.service")) Theme.fg

          let ports =
              c.Ports
              |> List.distinctBy (fun p -> p.HostPort, p.CPort, p.Proto)
              |> List.map (fun p -> sprintf "%d→%d/%s" p.HostPort p.CPort (protoName p.Proto))

          wrap 2 "ports" (String.Join("  ", ports)) Theme.fg

          match docker.Stats c.Short with
          | Some st ->
              graphs "cpu" (sprintf "%.2f%%" st.Cpu) (Theme.at Theme.procGrad (st.Cpu / 100.0))

              graphs
                  "memory"
                  (sprintf "%s / %s (%.1f%%)" (fmtBytes st.MemUsed) (fmtBytes st.MemLimit) st.MemPct)
                  Theme.fg

              graphs "net i/o" (sprintf "▼ %s  ▲ %s" (fmtBytes st.NetRx) (fmtBytes st.NetTx)) Theme.fg
              graphs "block i/o" (sprintf "read %s  write %s" (fmtBytes st.BlockR) (fmtBytes st.BlockW)) Theme.fg
              graphs "pids" (string st.Pids) Theme.fg
          | None -> graphs "stats" "waiting for docker stats…" Theme.graphText

          match ins with
          | Some i ->
              one
                  "restarts"
                  (sprintf "%d · policy %s" i.RestartCount (if i.RestartPolicy = "" then "no" else i.RestartPolicy))
                  Theme.fg

              wrap
                  2
                  "networks"
                  (String.Join(
                      "  ",
                      i.Networks
                      |> List.map (fun (n, ip) -> if ip = "" then n else sprintf "%s %s" n ip)
                  ))
                  Theme.fg

              wrap 2 "mounts" (String.Join("  ", i.Mounts)) Theme.fg
              wrap 2 "cmd" i.Cmd Theme.fg
          | None -> ()

          if l.Pid > 0 then
              one "via" (sprintf "%s (pid %d)" l.Name l.Pid) Theme.graphText
      | None ->
          if l.Pid > 0 then
              info "process" (sprintf "%s · pid %d" l.Name l.Pid) Theme.title

          wrap 3 "command" (if l.Cmd <> "" then l.Cmd else l.Exe) Theme.fg

          one
              "cwd"
              (shortenHome (
                  extra
                  |> Option.map (fun e -> e.Cwd)
                  |> Option.filter ((<>) "")
                  |> Option.defaultValue l.Cwd
              ))
              Theme.fg

          one "user" l.User Theme.fg

          match snap.Procs.TryFind l.Pid with
          | Some p ->
              let parent =
                  match snap.Procs.TryFind p.PPid with
                  | Some pp -> sprintf "%d %s" p.PPid (IO.Path.GetFileName pp.Comm)
                  | None -> string p.PPid

              one "parent" parent Theme.fg

              let threads =
                  extra
                  |> Option.bind (fun e -> e.Threads)
                  |> Option.map (sprintf " · threads %d")
                  |> Option.defaultValue ""

              let fds =
                  extra
                  |> Option.bind (fun e -> e.Fds)
                  |> Option.map (sprintf " · fds %d")
                  |> Option.defaultValue ""

              one "state" (p.State + threads + fds) Theme.fg
              info "cpu" (sprintf "%.1f%%" l.Cpu) (Theme.at Theme.procGrad (l.Cpu / 100.0))

              let ram = ramBytes.Force()

              let memPct =
                  if ram > 0.0 then
                      sprintf " (%.1f%% of RAM)" (float p.RssKb * 1024.0 / ram * 100.0)
                  else
                      ""

              graphs "memory" (fmtBytes (float p.RssKb * 1024.0) + " resident" + memPct) Theme.fg
          | None -> one "process" "not visible to this user (try sudo)" Theme.err

      one "conns" (sprintf "%d established" l.Conns) (if l.Conns > 0 then Theme.title else Theme.graphText)
      wrap 2 "peers" (String.Join("  ", l.Peers)) Theme.fg

      if l.HasBytes then
          one
              "traffic"
              (sprintf "▼ %s  ▲ %s on this port" (fmtBytes (float l.RxTotal)) (fmtBytes (float l.TxTotal)))
              Theme.fg

          info "rate" (sprintf "▼ %s/s  ▲ %s/s" (fmtRate l.RxRate) (fmtRate l.TxRate)) Theme.fg

      one "workers" (String.Join(" ", l.Workers |> List.truncate 8 |> List.map string)) Theme.fg

      match ui.Logs with
      | Some ls when ls.Key = l.Key -> one "logs" ls.Source Theme.graphText
      | _ -> ()

      match ui.Probes.TryFind l.Key with
      | Some p ->
          wrap
              2
              "probe"
              p
              (if p.StartsWith "HTTP/" || p.StartsWith "greeting" || p.StartsWith "TLS" then
                   Theme.ok
               else
                   Theme.fg)
      | None when l.Proto = Tcp -> one "probe" "press p to probe" Theme.inactive
      | None -> ()

      if l.Uptime > 0.0 then
          info "uptime" (fmtSecs l.Uptime) Theme.fg ]

let private drawDetails
    (s: Screen)
    x
    y
    w
    h
    (graphs: bool)
    (ui: UiState)
    (snap: Snapshot)
    (coll: Collector)
    (docker: DockerWatcher)
    =
    box s x y w h Theme.detailBox
    let x1 = x + w - 1

    match ui.Selection with
    | None ->
        borderSegs s y (x + 1) x1 Theme.detailBox true false [ seg "" "details" Theme.title ]
        |> ignore
    | Some l ->
        let titleText, titleColor =
            match l.Container with
            | Some c -> c.Name, Theme.docker
            | None -> l.Name, Theme.title

        let used =
            borderSegs
                s
                y
                (x + 1)
                x1
                Theme.detailBox
                true
                false
                [ seg "" titleText titleColor; seg "" (sprintf ":%d" l.Port) Theme.fg ]

        if l.Pid > 0 then
            borderSegs s y (x + 1 + used) x1 Theme.detailBox true true [ seg "" (sprintf "pid %d" l.Pid) Theme.fg ]
            |> ignore

        if l.Uptime > 0.0 then
            borderSegs
                s
                (y + h - 1)
                (x + 1)
                x1
                Theme.detailBox
                false
                false
                [ seg "" ("up " + fmtSecs l.Uptime) Theme.fg ]
            |> ignore

        let ix, iy, iw, ih = x + 2, y + 1, w - 4, h - 2
        let bottom = y + h - 1
        let row = ref iy
        let gx = ix + 4
        let gw = iw - 4 - 10

        let cpuHist, memHist =
            match l.Container with
            | Some c -> Some(docker.CpuHistory c.Short), Some(docker.MemHistory c.Short)
            | None when l.Pid > 0 -> Some(coll.CpuHistory l.Pid), Some(coll.MemHistory l.Pid)
            | None -> None, None

        if graphs && ih >= 14 && gw >= 10 then
            cpuHist
            |> Option.iter (fun hh ->
                let vals = hh.Tail(gw * 2)
                let top = peak 100.0 vals
                txt s ix row.Value gx "cpu" Theme.graphText Attr.Plain
                graph s gx row.Value gw 2 (vals |> Array.map (fun v -> v / top)) Theme.cpuGrad false
                txtR s (ix + iw) row.Value (sprintf "%.1f%%" l.Cpu) (Theme.at Theme.procGrad (l.Cpu / 100.0)) Attr.Bold
                row.Value <- row.Value + 2)

            memHist
            |> Option.iter (fun hh ->
                let vals = hh.Tail(gw * 2)
                let top = peak 1.0 vals * 1.15
                txt s ix row.Value gx "mem" Theme.graphText Attr.Plain
                graph s gx row.Value gw 1 (vals |> Array.map (fun v -> v / top)) Theme.memLineGrad false
                txtR s (ix + iw) row.Value (fmtBytes l.Mem) Theme.fg Attr.Bold
                row.Value <- row.Value + 1)

            if l.HasBytes then
                let rv = (coll.RxHistory l.Key).Tail(gw * 2)
                let tv = (coll.TxHistory l.Key).Tail(gw * 2)
                let top = peak 1024.0 (Array.append rv tv)
                txt s ix row.Value gx "net" Theme.graphText Attr.Plain
                graph s gx row.Value gw 1 (rv |> Array.map (fun v -> v / top)) Theme.downGrad false
                graph s gx (row.Value + 1) gw 1 (tv |> Array.map (fun v -> v / top)) Theme.upGrad true
                txtR s (ix + iw) row.Value ("▼" + fmtRate l.RxRate) Theme.down Attr.Bold
                txtR s (ix + iw) (row.Value + 1) ("▲" + fmtRate l.TxRate) Theme.up Attr.Bold
                row.Value <- row.Value + 2

            for i in ix .. ix + iw - 1 do
                s.Set(i, row.Value, 0x2500, Theme.divLine, KeepBg, Attr.Plain)

            row.Value <- row.Value + 1

        let vx = ix + 10
        let vw = iw - 10

        for f in facts ui snap docker l do
            if f.Value <> "" && (f.Show = Always || f.Show = WithGraphs && graphs) then
                let lines = wrapText vw f.Value

                lines
                |> List.truncate f.Lines
                |> List.iteri (fun i line ->
                    if row.Value < bottom then
                        let shown =
                            if i = f.Lines - 1 && lines.Length > f.Lines then
                                trunc vw (line + "…")
                            else
                                line

                        txt s ix row.Value vx (if i = 0 then f.Key else "") Theme.graphText Attr.Plain
                        txt s vx row.Value (ix + iw) shown f.Color Attr.Plain
                        row.Value <- row.Value + 1)

let private drawLogs (s: Screen) x y w h (ui: UiState) =
    let focused = ui.Focus = FocusLogs || ui.ZoomLogs
    let border = if focused then brighten Theme.logBox else Theme.logBox
    box s x y w h border
    let x1 = x + w - 1

    let subject =
        match ui.Selection with
        | Some l ->
            match l.Container with
            | Some c -> sprintf "%s :%d" c.Name l.Port
            | None -> sprintf "%s :%d" l.Name l.Port
        | None -> ""

    let used =
        borderSegs s y (x + 1) x1 border true false [ seg "" "logs" Theme.title; seg "" subject Theme.fg ]

    let ix, iy, iw, ih = x + 1, y + 1, w - 2, h - 2
    ui.LogRows <- ih

    match ui.Logs with
    | None -> txt s (ix + 1) iy x1 "select a port to see its output" Theme.graphText Attr.Italic
    | Some session ->
        let buf = session.Buffer
        let count = buf.Count
        ui.LogScroll <- clampi 0 (max 0 (count - ih)) ui.LogScroll

        let follow =
            if ui.LogScroll = 0 then
                seg "f" "ollow ●" Theme.ok
            else
                seg "f" (sprintf "ollow ○ ↑%d" ui.LogScroll) Theme.fg

        borderSegs s y (x + 1 + used) x1 border true true [ seg "" session.Source Theme.graphText; follow ]
        |> ignore

        let usedB =
            borderSegs
                s
                (y + h - 1)
                (x + 1)
                x1
                border
                false
                false
                [ seg "tab" " focus" Theme.fg
                  seg "⏎" (if ui.ZoomLogs then " unzoom" else " zoom") Theme.fg
                  seg "w" (if ui.LogWrap then "rap on" else "rap off") Theme.fg
                  seg "c" "lear" Theme.fg ]

        borderSegs
            s
            (y + h - 1)
            (x + 1 + usedB)
            x1
            border
            false
            true
            [ seg "" (sprintf "%d lines" count) Theme.graphText ]
        |> ignore

        let lines = buf.Tail(ih + ui.LogScroll)
        let usable = lines.Length - ui.LogScroll
        let textX = ix + 1
        let textW = iw - 1

        let layout (line: LogLine) =
            let runs =
                match line.Kind with
                | Kind.Note ->
                    let r = styledRuns ("› " + line.Text) Theme.note

                    for k in 0 .. r.Count - 1 do
                        r[k] <- { r[k] with Attr = Attr.Italic }

                    r
                | Kind.Err -> styledRuns line.Text Theme.stderrFg
                | _ -> styledRuns line.Text Theme.fg

            let len = runsLength runs

            runs,
            (if ui.LogWrap && textW > 0 then
                 max 1 ((len + textW - 1) / textW)
             else
                 1)

        let laid = Array.init (max 0 usable) (fun k -> layout lines[k])
        let needed = laid |> Array.sumBy snd
        // Short logs start at the top; longer ones stay pinned to the newest line at the bottom.
        let mutable rowY = if needed < ih then iy + needed - 1 else iy + ih - 1
        let mutable i = usable - 1

        while i >= 0 && rowY >= iy do
            let runs, nrows = laid[i]

            for r in nrows - 1 .. -1 .. 0 do
                if rowY >= iy then
                    drawRuns s textX rowY (textX + textW) runs (r * textW) None
                    rowY <- rowY - 1

            i <- i - 1

        if count = 0 then
            txt s textX iy x1 "waiting for output…" Theme.graphText Attr.Italic

let private helpLines =
    [ "↑ ↓  j k", "move, or scroll the logs when they have focus"
      "PgUp PgDn", "page up / down"
      "Home End  g G", "first / last"
      "Tab", "switch focus between ports and logs"
      "Space", "popup: every table column uncut, and the details"
      "Enter  l", "zoom the logs to full screen"
      "/", "filter by port, process, user, folder, container"
      "Esc", "clear the filter, leave zoom"
      "s  S", "cycle the sort column / reverse it"
      "u", "show UDP sockets too"
      "f", "follow the logs (jump to the end)"
      "w", "wrap long log lines"
      "c", "clear the log view"
      "o", "open http://localhost:PORT in the browser"
      "p", "probe the port: greeting or HTTP HEAD"
      "x  X", "stop: SIGTERM or docker stop / SIGKILL or docker kill"
      "R", "restart the docker container"
      "+  -", "refresh slower / faster"
      "q  Ctrl-C", "quit" ]

let private overlayBox (s: Screen) (w: int) (h: int) (color: int) =
    let w = min w (s.Width - 2)
    let h = min h (s.Height - 2)
    let x = (s.Width - w) / 2
    let y = (s.Height - h) / 2
    s.Dim 0.55
    s.Fill(x, y, w, h, Theme.popupBg)
    box s x y w h color
    x, y, w, h

let private drawHelp (s: Screen) (intervalMs: int) =
    let x, y, w, h = overlayBox s 74 (helpLines.Length + 4) (brighten Theme.procBox)

    borderSegs s y (x + 1) (x + w - 1) (brighten Theme.procBox) true false [ seg "" "keys" Theme.title ]
    |> ignore

    borderSegs
        s
        (y + h - 1)
        (x + 1)
        (x + w - 1)
        (brighten Theme.procBox)
        false
        true
        [ seg "" (sprintf "refresh %d ms · any key closes" intervalMs) Theme.graphText ]
    |> ignore

    helpLines
    |> List.iteri (fun i (k, d) ->
        let ry = y + 2 + i

        if ry < y + h - 1 then
            txt s (x + 3) ry (x + 18) k Theme.hi Attr.Bold
            txt s (x + 18) ry (x + w - 2) d Theme.fg Attr.Plain)

/// A sparkline drawn after a popup value. Top gives, from the samples shown, the value drawn at full height.
type private Trend =
    { Hist: History
      Top: float[] -> float
      Grad: int[] }

type private InfoRow =
    { Key: string
      Text: string
      Color: int
      Trend: Trend option }

let private infoTabs = [| "table"; "details" |]

/// Every column of the ports table for one row, uncut, then the listener fields no column shows.
let private columnRows (ui: UiState) (snap: Snapshot) (coll: Collector) (docker: DockerWatcher) (l: Listener) =
    let row key text color trend =
        { Key = key
          Text = (if text = "" then "-" else text)
          Color = color
          Trend = trend }

    let trend (top: float[] -> float) grad hist =
        hist |> Option.map (fun h -> { Hist = h; Top = top; Grad = grad })

    let cpuHist, memHist =
        match l.Container with
        | Some c -> Some(docker.CpuHistory c.Short), Some(docker.MemHistory c.Short)
        | None when l.Pid > 0 -> Some(coll.CpuHistory l.Pid), Some(coll.MemHistory l.Pid)
        | None -> None, None

    let netHist (h: History) = if l.HasBytes then Some h else None

    [ for c in columns do
          let head = c.Head.Trim()

          match c.Id with
          | "port" -> row head (string l.Port) (exposureColor l.Exposure) None
          | "proto" -> row head (protoName l.Proto) Theme.fg None
          | "addr" -> row head (String.Join("  ", l.Addrs |> List.map (fun a -> fmtAddr a l.Port))) Theme.fg None
          | "proc" ->
              match l.Container with
              | Some ct -> row head ct.Name Theme.docker None
              | None -> row head l.Name Theme.fg None
          | "pid" -> row head (if l.Pid > 0 then string l.Pid else "") Theme.fg None
          | "user" -> row head l.User Theme.fg None
          | "cpu" ->
              row
                  head
                  (sprintf "%.1f" l.Cpu)
                  (Theme.at Theme.procGrad (l.Cpu / 100.0))
                  (trend (fun _ -> 100.0) Theme.procGrad cpuHist)
          | "mem" ->
              row
                  head
                  (if l.Mem > 0.0 then fmtBytes l.Mem else "")
                  Theme.fg
                  (trend (peak 1.0) Theme.memLineGrad memHist)
          | "conn" -> row head (string l.Conns) (if l.Conns > 0 then Theme.title else Theme.fg) None
          | "rx" ->
              row
                  head
                  (if l.HasBytes then fmtRate l.RxRate else "")
                  Theme.down
                  (trend (peak 1024.0) Theme.downGrad (netHist (coll.RxHistory l.Key)))
          | "tx" ->
              row
                  head
                  (if l.HasBytes then fmtRate l.TxRate else "")
                  Theme.up
                  (trend (peak 1024.0) Theme.upGrad (netHist (coll.TxHistory l.Key)))
          | "svc" -> row head l.Service Theme.fg None
          | "where" ->
              match l.Container with
              | Some ct ->
                  let proj = ct.Label "com.docker.compose.project"

                  let text =
                      if proj <> "" then
                          sprintf "%s/%s · %s" proj (ct.Label "com.docker.compose.service") ct.Image
                      else
                          ct.Image

                  row head text Theme.fg None
              | None -> row head (if l.Cwd = "/" then "" else shortenHome l.Cwd) Theme.fg None
          | _ -> ()

      row "REACH" (reachText snap l) (exposureColor l.Exposure) None
      row
          "FAMILY"
          (l.Fams
           |> List.map (function
               | "4" -> "IPv4"
               | "6" -> "IPv6"
               | "46" -> "IPv4 + IPv6"
               | f -> f)
           |> String.concat ", ")
          Theme.fg
          None
      row "EXECUTABLE" l.Exe Theme.fg None
      row "UPTIME" (if l.Uptime > 0.0 then fmtSecs l.Uptime else "") Theme.fg None

      if l.Proto = Tcp then
          match ui.Probes.TryFind l.Key with
          | Some p -> row "PROBE" p Theme.fg None
          | None -> row "PROBE" "press p to probe" Theme.inactive None ]

let private detailRows (ui: UiState) (snap: Snapshot) (docker: DockerWatcher) (l: Listener) =
    [ for f in facts ui snap docker l do
          if f.Value <> "" then
              { Key = f.Key
                Text = f.Value
                Color = f.Color
                Trend = None } ]

let private wrapRows (width: int) (rows: InfoRow list) =
    [ for r in rows do
          for i, line in List.indexed (wrapText width r.Text) do
              if i = 0 then
                  { r with Text = line }
              else
                  { r with
                      Key = ""
                      Text = line
                      Trend = None } ]

let private drawInfo (s: Screen) (ui: UiState) (snap: Snapshot) (coll: Collector) (docker: DockerWatcher) =
    match ui.Selection with
    | None -> ui.Overlay <- NoOverlay
    | Some l ->
        let border = brighten Theme.detailBox
        let w = min 110 (s.Width - 4)
        let keyW = 12
        let vw = w - 4 - keyW

        let tabs =
            [| wrapRows vw (columnRows ui snap coll docker l)
               wrapRows vw (detailRows ui snap docker l) |]

        ui.InfoTab <- clampi 0 (tabs.Length - 1) ui.InfoTab
        let rows = tabs[ui.InfoTab]
        let tallest = tabs |> Array.map List.length |> Array.max
        let x, y, w, h = overlayBox s w (tallest + 2) border
        let x1 = x + w - 1
        let ih = h - 2
        ui.InfoScroll <- clampi 0 (max 0 (rows.Length - ih)) ui.InfoScroll

        let titleText, titleColor =
            match l.Container with
            | Some c -> c.Name, Theme.docker
            | None -> l.Name, Theme.title

        borderSegs
            s
            y
            (x + 1)
            x1
            border
            true
            false
            [ seg "" titleText titleColor; seg "" (sprintf ":%d" l.Port) Theme.fg ]
        |> ignore

        borderSegs
            s
            y
            (x + 1)
            x1
            border
            true
            true
            [ for i, name in Array.indexed infoTabs ->
                  seg "" name (if i = ui.InfoTab then Theme.hi else Theme.graphText) ]
        |> ignore

        let usedB =
            borderSegs
                s
                (y + h - 1)
                (x + 1)
                x1
                border
                false
                false
                [ seg "[ ]" " tab" Theme.fg
                  seg "↑↓" " row" Theme.fg
                  seg "j k" " scroll" Theme.fg
                  seg "p" "robe" Theme.fg
                  seg "o" "pen" Theme.fg
                  seg "x" " stop" Theme.fg
                  seg "space" " close" Theme.fg ]

        let footer =
            match ui.Flash with
            | Some f when (DateTime.Now - f.At).TotalSeconds < 5.0 ->
                [ seg "" f.Text (if f.IsError then Theme.err else Theme.ok) ]
            | _ when rows.Length > ih ->
                [ seg "" (sprintf "%d-%d of %d" (ui.InfoScroll + 1) (ui.InfoScroll + ih) rows.Length) Theme.graphText ]
            | _ -> []

        borderSegs s (y + h - 1) (x + 1 + usedB) x1 border false true footer |> ignore

        let vx = x + 2 + keyW

        rows
        |> List.skip ui.InfoScroll
        |> List.truncate ih
        |> List.iteri (fun i r ->
            let ry = y + 1 + i
            txt s (x + 2) ry vx r.Key Theme.graphText Attr.Plain
            txt s vx ry (x1 - 1) r.Text r.Color Attr.Plain

            r.Trend
            |> Option.iter (fun t ->
                let sx = vx + r.Text.Length + 2
                let sw = min 40 (x1 - 1 - sx)

                if sw >= 8 then
                    let vals = t.Hist.Tail(sw * 2)
                    let top = t.Top vals
                    spark s sx ry sw (vals |> Array.map (fun v -> v / top)) t.Grad))

        if ui.InfoScroll > 0 then
            s.Set(x1, y + 1, int '▲', Theme.title, KeepBg, Attr.Plain)

        if ui.InfoScroll + ih < rows.Length then
            s.Set(x1, y + h - 2, int '▼', Theme.title, KeepBg, Attr.Plain)

let private drawConfirm (s: Screen) (question: string) =
    let w = max 36 (question.Length + 8)
    let x, y, w, h = overlayBox s w 5 Theme.hi

    borderSegs s y (x + 1) (x + w - 1) Theme.hi true false [ seg "" "confirm" Theme.title ]
    |> ignore

    txt s (x + 3) (y + 1) (x + w - 2) question Theme.title Attr.Bold
    txt s (x + 3) (y + 3) (x + w - 2) "y  yes      any other key  cancel" Theme.fg Attr.Plain
    s.Set(x + 3, y + 3, int 'y', Theme.hi, KeepBg, Attr.Bold)

let draw (s: Screen) (ui: UiState) (snap: Snapshot) (coll: Collector) (docker: DockerWatcher) =
    s.Clear()
    let W, H = s.Width, s.Height

    if W < 60 || H < 14 then
        txt s 0 0 W (sprintf "Ptop needs at least 60×14 (now %d×%d)" W H) Theme.fg Attr.Plain
    else
        let topH =
            if ui.ZoomLogs then 0
            elif H >= 42 then 10
            elif H >= 30 then 7
            else 0

        if topH > 0 then
            let cw = W * 45 / 100
            let mw = W * 24 / 100
            drawCpu s 0 0 cw topH ui snap coll docker
            drawMem s cw 0 mw topH ui coll docker
            drawNet s (cw + mw) 0 (W - cw - mw) topH ui snap coll docker

        let rest = H - topH

        if ui.ZoomLogs then
            drawLogs s 0 topH W rest ui
        else
            let showLogs = rest >= 20
            let midH = if showLogs then rest * 56 / 100 else rest
            let showDetails = W >= 110
            let listW = if showDetails then max 70 (W * 60 / 100) else W
            drawPorts s 0 topH listW midH ui snap coll docker

            if showDetails then
                drawDetails s listW topH (W - listW) midH (topH = 0) ui snap coll docker

            if showLogs then
                drawLogs s 0 (topH + midH) W (rest - midH) ui

        match ui.Overlay with
        | Help -> drawHelp s coll.IntervalMs
        | Info -> drawInfo s ui snap coll docker
        | Confirm(q, _) ->
            match ui.Behind with
            | Info -> drawInfo s ui snap coll docker
            | _ -> ()

            drawConfirm s q
        | NoOverlay -> ()
