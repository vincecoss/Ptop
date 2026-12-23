module LazyPort.Docker

open System
open System.Collections.Concurrent
open System.Net.Http
open System.Net.Sockets
open System.Text.Json
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks
open LazyPort.Util
open LazyPort.Sockets

type PortMap =
    { HostIp: string
      HostPort: int
      CPort: int
      Proto: Proto }

type Container =
    { Id: string
      Short: string
      Name: string
      Image: string
      State: string
      Status: string
      Ports: PortMap list
      Labels: Map<string, string>
      RunningFor: string
      Networks: string }

    member c.Label(k: string) =
        c.Labels |> Map.tryFind k |> Option.defaultValue ""

type CStats =
    { Cpu: float
      MemUsed: float
      MemLimit: float
      MemPct: float
      NetRx: float
      NetTx: float
      BlockR: float
      BlockW: float
      Pids: int }

type CInspect =
    { StartedAt: string
      RestartCount: int
      RestartPolicy: string
      Health: string
      Cmd: string
      Networks: (string * string) list
      Mounts: string list }

let private portRx =
    Regex(
        @"(?:(?<ip>[^,\s]*):)?(?<h1>\d+)(?:-(?<h2>\d+))?->(?<c1>\d+)(?:-(?<c2>\d+))?/(?<p>tcp|udp|sctp)",
        RegexOptions.Compiled
    )

let parsePorts (s: string) : PortMap list =
    [ for m in portRx.Matches s do
          let p = m.Groups["p"].Value

          if p <> "sctp" then
              let h1 = int m.Groups["h1"].Value

              let h2 =
                  if m.Groups["h2"].Success then
                      int m.Groups["h2"].Value
                  else
                      h1

              let c1 = int m.Groups["c1"].Value

              for i in 0 .. (h2 - h1) do
                  yield
                      { HostIp = m.Groups["ip"].Value
                        HostPort = h1 + i
                        CPort = c1 + i
                        Proto = (if p = "udp" then Udp else Tcp) } ]

let private parseLabels (s: string) =
    s.Split(',', StringSplitOptions.RemoveEmptyEntries)
    |> Array.choose (fun kv ->
        match kv.IndexOf '=' with
        | -1 -> None
        | i -> Some(kv.Substring(0, i), kv.Substring(i + 1)))
    |> Map.ofArray

let private str (e: JsonElement) (k: string) =
    match e.TryGetProperty k with
    | true, v when v.ValueKind = JsonValueKind.String -> v.GetString()
    | true, v when v.ValueKind = JsonValueKind.Number -> v.GetRawText()
    | _ -> ""

let private tryContainer (line: string) : Container option =
    let l = line.Trim()

    if not (l.StartsWith "{") then
        None
    else
        try
            use doc = JsonDocument.Parse l
            let r = doc.RootElement
            let id = str r "ID"

            Some
                { Id = id
                  Short = (if id.Length > 12 then id.Substring(0, 12) else id)
                  Name = str r "Names"
                  Image = str r "Image"
                  State = str r "State"
                  Status = str r "Status"
                  Ports = parsePorts (str r "Ports")
                  Labels = parseLabels (str r "Labels")
                  RunningFor = str r "RunningFor"
                  Networks = str r "Networks" }
        with _ ->
            None

/// Parses docker's human sizes: "766.3MiB", "1.75kB", "0B".
let parseSize (s: string) =
    let m = Regex.Match(s.Trim(), @"^([\d.]+)\s*([a-zA-Z]*)$")

    if not m.Success then
        0.0
    else
        let v = tryFloat m.Groups[1].Value |> Option.defaultValue 0.0

        let mult =
            match m.Groups[2].Value.ToLowerInvariant() with
            | "kb" -> 1e3
            | "mb" -> 1e6
            | "gb" -> 1e9
            | "tb" -> 1e12
            | "kib" -> 1024.0
            | "mib" -> 1048576.0
            | "gib" -> 1073741824.0
            | "tib" -> 1099511627776.0
            | _ -> 1.0

        v * mult

let private pair (s: string) =
    match s.Split '/' with
    | [| a; b |] -> parseSize a, parseSize b
    | _ -> 0.0, 0.0

let private pct (s: string) =
    tryFloat (s.Trim().TrimEnd '%') |> Option.defaultValue 0.0

let private parseInspect (json: string) : CInspect option =
    try
        use doc = JsonDocument.Parse json
        let root = doc.RootElement

        if root.ValueKind <> JsonValueKind.Array || root.GetArrayLength() = 0 then
            None
        else
            let c = root[0]

            let rec path (e: JsonElement) (keys: string list) =
                match keys with
                | [] -> Some e
                | k :: rest ->
                    match e.ValueKind, e.TryGetProperty k with
                    | JsonValueKind.Object, (true, v) -> path v rest
                    | _ -> None

            let text keys =
                match path c keys with
                | Some v when v.ValueKind = JsonValueKind.String -> v.GetString()
                | _ -> ""

            let strArray keys =
                match path c keys with
                | Some v when v.ValueKind = JsonValueKind.Array ->
                    [ for x in v.EnumerateArray() ->
                          if x.ValueKind = JsonValueKind.String then
                              x.GetString()
                          else
                              x.GetRawText() ]
                | _ -> []

            let networks =
                match path c [ "NetworkSettings"; "Networks" ] with
                | Some v when v.ValueKind = JsonValueKind.Object ->
                    [ for p in v.EnumerateObject() -> p.Name, str p.Value "IPAddress" ]
                | _ -> []

            let mounts =
                match path c [ "Mounts" ] with
                | Some v when v.ValueKind = JsonValueKind.Array ->
                    [ for m in v.EnumerateArray() do
                          let src =
                              match str m "Type" with
                              | "volume" -> str m "Name"
                              | _ -> shortenHome (str m "Source")

                          yield sprintf "%s → %s" src (str m "Destination") ]
                | _ -> []

            let restarts =
                match path c [ "RestartCount" ] with
                | Some v when v.ValueKind = JsonValueKind.Number -> v.GetInt32()
                | _ -> 0

            Some
                { StartedAt = text [ "State"; "StartedAt" ]
                  RestartCount = restarts
                  RestartPolicy = text [ "HostConfig"; "RestartPolicy"; "Name" ]
                  Health = text [ "State"; "Health"; "Status" ]
                  Cmd = String.Join(" ", strArray [ "Config"; "Entrypoint" ] @ strArray [ "Config"; "Cmd" ])
                  Networks = networks
                  Mounts = mounts }
    with _ ->
        None

/// `docker stats` rounds byte counts to three digits, too coarse for rates; the Engine API gives exact counters.
type private EngineApi(socketPath: string) =
    let client =
        let handler = new SocketsHttpHandler()

        handler.ConnectCallback <-
            Func<_, _, _>(fun _ ct ->
                let sock =
                    new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)

                ValueTask<IO.Stream>(
                    task {
                        do! sock.ConnectAsync(UnixDomainSocketEndPoint socketPath, ct)
                        return new NetworkStream(sock, true) :> IO.Stream
                    }
                ))

        new HttpClient(handler, BaseAddress = Uri "http://docker", Timeout = TimeSpan.FromSeconds 3.0)

    /// Bytes received and sent by the container over all its networks; None without a network of its own.
    member _.NetBytes(id: string) : Task<(int64 * int64) option> =
        task {
            try
                let! body = client.GetStringAsync(sprintf "/containers/%s/stats?stream=false&one-shot=true" id)
                use doc = JsonDocument.Parse body

                match doc.RootElement.TryGetProperty "networks" with
                | true, nets when nets.ValueKind = JsonValueKind.Object ->
                    let mutable rx, tx = 0L, 0L

                    for n in nets.EnumerateObject() do
                        rx <- rx + n.Value.GetProperty("rx_bytes").GetInt64()
                        tx <- tx + n.Value.GetProperty("tx_bytes").GetInt64()

                    return Some(rx, tx)
                | _ -> return None
            with _ ->
                return None
        }

    interface IDisposable with
        member _.Dispose() = client.Dispose()

let private engineSocket (docker: string) : Task<string option> =
    task {
        let unixPath (h: string) =
            if h.StartsWith "unix://" then Some(h.Substring 7) else None

        match Environment.GetEnvironmentVariable "DOCKER_HOST" with
        | h when not (String.IsNullOrEmpty h) -> return unixPath h
        | _ ->
            let! r = Exec.run 5000 docker [ "context"; "inspect"; "--format"; "{{.Endpoints.docker.Host}}" ]

            return
                r
                |> Option.filter (fun r -> r.Code = 0)
                |> Option.bind (fun r -> unixPath (r.Out.Trim()))
    }

/// Polls `docker ps` and keeps a `docker stats` stream open, so container ports, CPU and memory stay current.
type DockerWatcher() =
    let bin = Exec.which "docker"
    let mutable containers: Container list = []
    let mutable error: string option = None
    let mutable streamer: Exec.Streamer option = None
    let mutable streamAlive = false
    let stats = ConcurrentDictionary<string, CStats>()
    let cpuHist = ConcurrentDictionary<string, History>()
    let memHist = ConcurrentDictionary<string, History>()
    let inspectCache = ConcurrentDictionary<string, CInspect * DateTime>()
    let mutable api: EngineApi option = None
    let mutable focus = ""
    let mutable focusNet: NetUse option = None
    let mutable focusPrev: (int64 * int64 * DateTime) option = None
    let mutable focusHist = History 600, History 600

    let sampleFocus (a: EngineApi) =
        task {
            let id = focus

            if id <> "" then
                let! r = a.NetBytes id

                match r with
                | Some(rx, tx) when id = focus ->
                    let now = DateTime.UtcNow

                    let inRate, outRate =
                        match focusPrev with
                        | Some(r0, t0, at) when (now - at).TotalSeconds > 0.0 ->
                            let dt = (now - at).TotalSeconds
                            float (max 0L (rx - r0)) / dt, float (max 0L (tx - t0)) / dt
                        | _ -> 0.0, 0.0

                    if focusPrev.IsSome then
                        (fst focusHist).Add inRate
                        (snd focusHist).Add outRate

                    focusPrev <- Some(rx, tx, now)

                    focusNet <-
                        Some
                            { InRate = inRate
                              OutRate = outRate
                              InTotal = rx
                              OutTotal = tx
                              Sockets = 0 }
                | _ -> ()
        }

    let onStatsLine (line: string) =
        let a = line.IndexOf '{'
        let b = line.LastIndexOf '}'

        if a >= 0 && b > a then
            try
                use doc = JsonDocument.Parse(line.Substring(a, b - a + 1))
                let r = doc.RootElement
                let id = str r "ID"
                let short = if id.Length > 12 then id.Substring(0, 12) else id
                let memUsed, memLimit = pair (str r "MemUsage")
                let rx, tx = pair (str r "NetIO")
                let br, bw = pair (str r "BlockIO")

                let st =
                    { Cpu = pct (str r "CPUPerc")
                      MemUsed = memUsed
                      MemLimit = memLimit
                      MemPct = pct (str r "MemPerc")
                      NetRx = rx
                      NetTx = tx
                      BlockR = br
                      BlockW = bw
                      Pids = tryInt (str r "PIDs") |> Option.defaultValue 0 }

                stats[short] <- st
                cpuHist.GetOrAdd(short, fun _ -> History 600).Add st.Cpu
                memHist.GetOrAdd(short, fun _ -> History 600).Add st.MemUsed
            with _ ->
                ()

    let startStats (docker: string) =
        streamer |> Option.iter (fun s -> (s :> IDisposable).Dispose())

        let s =
            new Exec.Streamer(
                docker,
                [ "stats"; "--format"; "{{json .}}" ],
                (fun line _ -> onStatsLine line),
                (fun _ -> streamAlive <- false)
            )

        streamAlive <- s.Start()
        streamer <- Some s

    member _.Bin = bin
    member _.Containers = containers
    member _.Error = error

    member _.Stats(short: string) =
        match stats.TryGetValue short with
        | true, s -> Some s
        | _ -> None

    member _.CpuHistory(short: string) =
        cpuHist.GetOrAdd(short, fun _ -> History 600)

    member _.MemHistory(short: string) =
        memHist.GetOrAdd(short, fun _ -> History 600)

    /// Full id of the one container whose traffic is sampled, once a second.
    member _.Focus
        with get () = focus
        and set (v: string) =
            if v <> focus then
                focus <- v
                focusNet <- None
                focusPrev <- None
                focusHist <- History 600, History 600

    member _.FocusNet = focusNet
    member _.FocusNetHistory = focusHist
    member _.ExactNet = api.IsSome

    member _.Start(ct: CancellationToken) =
        match bin with
        | None -> error <- Some "docker CLI not found"
        | Some docker ->
            Task.Run(
                Func<Task>(fun () ->
                    task {
                        while not ct.IsCancellationRequested do
                            let! r = Exec.run 6000 docker [ "ps"; "--no-trunc"; "--format"; "{{json .}}" ]

                            match r with
                            | Some r when r.Code = 0 ->
                                containers <- r.Out.Split '\n' |> Array.choose tryContainer |> List.ofArray
                                error <- None

                                if not streamAlive then
                                    startStats docker
                            | Some r ->
                                containers <- []

                                error <-
                                    Some(
                                        r.Err.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                                        |> Array.tryHead
                                        |> Option.defaultValue "docker ps failed"
                                    )
                            | None -> error <- Some "docker ps timed out"

                            try
                                do! Task.Delay(3000, ct)
                            with _ ->
                                ()
                    })
            )
            |> ignore

            Task.Run(
                Func<Task>(fun () ->
                    task {
                        let! sock = engineSocket docker
                        api <- sock |> Option.map (fun p -> new EngineApi(p))

                        match api with
                        | Some a ->
                            while not ct.IsCancellationRequested do
                                do! sampleFocus a

                                try
                                    do! Task.Delay(1000, ct)
                                with _ ->
                                    ()
                        | None -> ()
                    })
            )
            |> ignore

    member _.Inspect(id: string) : Task<CInspect option> =
        task {
            match inspectCache.TryGetValue id with
            | true, (v, at) when DateTime.UtcNow - at < TimeSpan.FromSeconds 10.0 -> return Some v
            | _ ->
                match bin with
                | None -> return None
                | Some docker ->
                    let! r = Exec.run 5000 docker [ "inspect"; id ]

                    match
                        r
                        |> Option.filter (fun r -> r.Code = 0)
                        |> Option.bind (fun r -> parseInspect r.Out)
                    with
                    | Some v ->
                        inspectCache[id] <- (v, DateTime.UtcNow)
                        return Some v
                    | None -> return None
        }

    interface IDisposable with
        member _.Dispose() =
            streamer |> Option.iter (fun s -> (s :> IDisposable).Dispose())
            api |> Option.iter (fun a -> (a :> IDisposable).Dispose())
