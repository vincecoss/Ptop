module Ptop.Collector

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.Threading
open System.Threading.Tasks
open Ptop.Util
open Ptop.Sockets
open Ptop.Processes
open Ptop.Docker
open Ptop.Tunnels

/// Who can reach a port: this machine only; its networks, past the firewall or a tailnet's access rules;
/// or anyone with a route to it: the internet through a tunnel or a public address, or a network with the firewall off.
type Exposure =
    | Local
    | Network
    | Open

type Listener =
    { Key: string
      Proto: Proto
      Port: int
      Addrs: string list
      Fams: string list
      Pid: int
      Name: string
      Exe: string
      Cmd: string
      User: string
      Cwd: string
      Container: Container option
      Conns: int
      Peers: string list
      Workers: int list
      RxRate: float
      TxRate: float
      RxTotal: int64
      TxTotal: int64
      HasBytes: bool
      Cpu: float
      Mem: float
      Uptime: float
      Service: string
      Tunnels: Tunnel list
      Exposure: Exposure }

type Snapshot =
    {
        Listeners: Listener list
        Procs: Map<int, PInfo>
        ProcNet: Map<int, NetUse>
        Tunnels: Tunnel list
        PublicAddrs: Set<string>
        Firewall: bool option
        /// False where the platform gives no per-socket byte counters (Linux).
        SocketBytes: bool
        Error: string option
        At: DateTime
    }

    static member Empty =
        { Listeners = []
          Procs = Map.empty
          ProcNet = Map.empty
          Tunnels = []
          PublicAddrs = Set.empty
          Firewall = None
          SocketBytes = false
          Error = None
          At = DateTime.MinValue }

let private wellKnown =
    dict
        [ 21, "ftp"
          22, "ssh"
          25, "smtp"
          53, "dns"
          80, "http"
          88, "kerberos"
          110, "pop3"
          123, "ntp"
          143, "imap"
          389, "ldap"
          443, "https"
          445, "smb"
          465, "smtps"
          548, "afp"
          587, "submission"
          631, "ipp"
          993, "imaps"
          995, "pop3s"
          1080, "socks"
          1433, "mssql"
          1521, "oracle"
          1883, "mqtt"
          2049, "nfs"
          2181, "zookeeper"
          2375, "docker"
          2376, "docker-tls"
          2379, "etcd"
          3000, "web-dev"
          3001, "web-dev"
          3306, "mysql"
          3389, "rdp"
          4000, "web-dev"
          4317, "otlp-grpc"
          4318, "otlp-http"
          4369, "epmd"
          5000, "web-dev"
          5037, "adb"
          5173, "vite"
          5353, "mdns"
          5432, "postgres"
          5601, "kibana"
          5672, "amqp"
          5900, "vnc"
          6379, "redis"
          6380, "redis"
          6443, "k8s-api"
          7000, "web-dev"
          8000, "http-alt"
          8080, "http-alt"
          8081, "http-alt"
          8443, "https-alt"
          8888, "jupyter"
          9000, "http-alt"
          9090, "prometheus"
          9092, "kafka"
          9200, "elastic"
          9229, "node-debug"
          9300, "elastic-tx"
          11211, "memcached"
          15672, "rabbitmq-ui"
          27017, "mongodb" ]

let private byName =
    [ "postgres", "postgres"
      "mysqld", "mysql"
      "mariadbd", "mysql"
      "redis", "redis"
      "mongod", "mongodb"
      "nginx", "nginx"
      "caddy", "caddy"
      "httpd", "apache"
      "sshd", "ssh"
      "mDNSResponder", "dns"
      "ControlCe", "airplay"
      "rapportd", "continuity"
      "beam.smp", "erlang"
      "epmd", "epmd"
      "dnsmasq", "dns"
      "cupsd", "ipp" ]

let serviceGuess (port: int) (name: string) =
    match byName |> List.tryFind (fun (k, _) -> name.StartsWith k) with
    | Some(_, v) when not (wellKnown.ContainsKey port) || v = "airplay" -> v
    | _ ->
        match wellKnown.TryGetValue port with
        | true, v -> v
        | _ -> ""

let isWild (a: string) =
    a = "*" || a = "0.0.0.0" || a = "::" || a = "[::]" || a = ""

let isLoop (a: string) =
    a.StartsWith "127."
    || a = "::1"
    || a = "[::1]"
    || a = "localhost"
    || a.StartsWith "::ffff:127."

let onPublicAddr (publicAddrs: Set<string>) (addrs: string list) =
    not publicAddrs.IsEmpty && addrs |> List.exists isWild
    || addrs |> List.exists publicAddrs.Contains

let exposureOf (publicAddrs: Set<string>) (firewall: bool option) (tunnels: Tunnel list) (addrs: string list) =
    let unguarded = firewall = Some false && addrs |> List.exists (isLoop >> not)

    if
        onPublicAddr publicAddrs addrs
        || unguarded
        || tunnels |> List.exists (fun t -> t.Internet)
    then
        Open
    elif addrs |> List.forall isLoop && tunnels.IsEmpty then
        Local
    else
        Network

// Some processes rewrite their title ("puma 6.4 (tcp://localhost:3001)"): keep its first word.
let private displayName (comm: string) (fallback: string) =
    if String.IsNullOrWhiteSpace comm then
        fallback
    elif comm.StartsWith "/" then
        let n = Path.GetFileName(comm.TrimEnd '/')
        if String.IsNullOrEmpty n then comm else n
    elif comm.Contains ' ' then
        comm.Substring(0, comm.IndexOf ' ')
    else
        comm

/// Samples sockets, processes and containers on a fixed interval and publishes immutable snapshots.
type Collector(docker: DockerWatcher, tunnels: TunnelWatcher) =
    let cpuHist = ConcurrentDictionary<int, History>()
    let memHist = ConcurrentDictionary<int, History>()
    let rxHist = ConcurrentDictionary<string, History>()
    let txHist = ConcurrentDictionary<string, History>()
    let netInHist = ConcurrentDictionary<int, History>()
    let netOutHist = ConcurrentDictionary<int, History>()
    let mutable netSeen = Dictionary<int, struct (int64 * int64)>()
    let prevCpu = Dictionary<int, float>()
    let mutable prevSock = Dictionary<string, struct (int64 * int64)>()
    let argsCache = ConcurrentDictionary<int, string>()
    let cwdCache = ConcurrentDictionary<int, string>()
    let mutable prevAt = DateTime.MinValue
    let mutable snapshot = Snapshot.Empty
    let mutable ticks = 0
    let updated = Event<unit>()

    let hist (d: ConcurrentDictionary<'k, History>) (k: 'k) = d.GetOrAdd(k, fun _ -> History 600)

    member val IntervalMs = 1000 with get, set
    member val IncludeUdp = false with get, set
    member _.Snapshot = snapshot
    member _.Updated = updated.Publish
    member _.Ticks = ticks
    member _.CpuHistory(pid: int) = hist cpuHist pid
    member _.MemHistory(pid: int) = hist memHist pid
    member _.RxHistory(key: string) = hist rxHist key
    member _.TxHistory(key: string) = hist txHist key
    member _.NetInHistory(pid: int) = hist netInHist pid
    member _.NetOutHistory(pid: int) = hist netOutHist pid

    member this.Tick() : Task =
        task {
            let now = DateTime.UtcNow

            let dt =
                if prevAt = DateTime.MinValue then
                    0.0
                else
                    (now - prevAt).TotalSeconds

            prevAt <- now
            let! socks, sockErr = Sockets.collect this.IncludeUdp

            let containers = docker.Containers
            let published = Dictionary<struct (Proto * int), Container * PortMap>()

            for c in containers do
                for pm in c.Ports do
                    let k = struct (pm.Proto, pm.HostPort)

                    if pm.HostPort > 0 && not (published.ContainsKey k) then
                        published[k] <- (c, pm)

            let isListening (s: Sock) =
                match s.Proto with
                | Tcp -> s.State = "LISTEN"
                | Udp -> s.RPort = 0

            let listening = socks |> List.filter isListening

            tunnels.Listening <-
                listening
                |> List.filter (fun s -> s.Proto = Tcp && s.Pid > 0)
                |> List.groupBy (fun s -> s.Pid)
                |> List.map (fun (pid, ss) -> pid, ss |> List.map (fun s -> s.LPort) |> List.distinct)
                |> Map.ofList

            let tunnelList = tunnels.Tunnels
            let publicAddrs = tunnels.PublicAddrs
            let firewall = tunnels.Firewall

            let tunnelsTo proto port =
                if proto = Tcp then
                    tunnelList |> List.filter (fun t -> t.Port = port)
                else
                    []

            let groups = listening |> List.groupBy (fun s -> s.Proto, s.LPort, s.Pid)

            let accepted =
                socks
                |> List.filter (fun s -> s.Proto = Tcp && s.State <> "LISTEN")
                |> List.groupBy (fun s -> s.LPort)
                |> dict

            let deltas = Dictionary<string, struct (int64 * int64)>()
            let nextSock = Dictionary<string, struct (int64 * int64)>()

            for s in socks do
                if s.Rx >= 0L && s.Id <> "" then
                    nextSock[s.Id] <- struct (s.Rx, s.Tx)

                    match prevSock.TryGetValue s.Id with
                    | true, struct (r0, t0) -> deltas[s.Id] <- struct (max 0L (s.Rx - r0), max 0L (s.Tx - t0))
                    | _ when ticks > 0 -> deltas[s.Id] <- struct (s.Rx, s.Tx)
                    | _ -> ()

            prevSock <- nextSock
            let socketBytes = socks |> List.exists (fun s -> s.Rx >= 0L)

            let rate (bytes: int64) =
                if dt > 0.0 then float bytes / dt else 0.0

            let nextSeen = Dictionary<int, struct (int64 * int64)>()

            // Totals accumulate deltas, so they keep counting after short-lived sockets disappear.
            let procNet =
                socks
                |> List.filter (fun s -> s.Pid > 0 && s.Rx >= 0L)
                |> List.groupBy (fun s -> s.Pid)
                |> List.map (fun (pid, ss) ->
                    let moved pick =
                        ss
                        |> List.sumBy (fun s ->
                            match deltas.TryGetValue s.Id with
                            | true, d -> pick d
                            | _ -> 0L)

                    let mIn = moved (fun struct (r, _) -> r)
                    let mOut = moved (fun struct (_, t) -> t)

                    let struct (totIn, totOut) =
                        match netSeen.TryGetValue pid with
                        | true, struct (r, t) -> struct (r + mIn, t + mOut)
                        | _ -> struct (ss |> List.sumBy (fun s -> s.Rx), ss |> List.sumBy (fun s -> s.Tx))

                    nextSeen[pid] <- struct (totIn, totOut)

                    pid,
                    { InRate = rate mIn
                      OutRate = rate mOut
                      InTotal = totIn
                      OutTotal = totOut
                      Sockets =
                        ss
                        |> List.filter (fun s -> s.State <> "TIME_WAIT" && s.State <> "CLOSED")
                        |> List.length })
                |> Map.ofList

            netSeen <- nextSeen

            let listenerPids =
                listening
                |> List.map (fun s -> s.Pid)
                |> List.filter (fun p -> p > 0)
                |> List.distinct

            let parentPids =
                snapshot.Procs
                |> Seq.map (fun kv -> kv.Value.PPid)
                |> Seq.filter (fun p -> p > 0)
                |> List.ofSeq

            let! procs = Processes.sample (listenerPids @ parentPids |> List.distinct)

            let cpuPct = Dictionary<int, float>()

            for KeyValue(pid, p) in procs do
                match prevCpu.TryGetValue pid with
                | true, prev when dt > 0.0 -> cpuPct[pid] <- max 0.0 ((p.CpuSec - prev) / dt * 100.0)
                | _ -> ()

                prevCpu[pid] <- p.CpuSec

            for pid in List.ofSeq prevCpu.Keys do
                if not (procs.ContainsKey pid) then
                    prevCpu.Remove pid |> ignore

            for pid in listenerPids do
                if socketBytes && dt > 0.0 then
                    let pn = procNet |> Map.tryFind pid
                    (hist netInHist pid).Add(pn |> Option.map (fun u -> u.InRate) |> Option.defaultValue 0.0)
                    (hist netOutHist pid).Add(pn |> Option.map (fun u -> u.OutRate) |> Option.defaultValue 0.0)

                match cpuPct.TryGetValue pid, procs.TryFind pid with
                | (true, c), Some p ->
                    (hist cpuHist pid).Add c
                    (hist memHist pid).Add(float p.RssKb * 1024.0)
                | _ -> ()

            let missingArgs = listenerPids |> List.filter (argsCache.ContainsKey >> not)
            let missingCwd = listenerPids |> List.filter (cwdCache.ContainsKey >> not)
            let! newArgs = Processes.argsBatch missingArgs
            let! newCwd = Processes.cwdBatch missingCwd

            for pid in missingArgs do
                argsCache[pid] <- newArgs |> Map.tryFind pid |> Option.defaultValue ""

            for pid in missingCwd do
                cwdCache[pid] <- newCwd |> Map.tryFind pid |> Option.defaultValue ""

            let seen = HashSet<struct (Proto * int)>()

            let fromSockets =
                [ for ((proto, port, pid), ss) in groups do
                      seen.Add(struct (proto, port)) |> ignore
                      let addrs = ss |> List.map (fun s -> s.LAddr) |> List.distinct
                      let pinfo = procs.TryFind pid

                      let name =
                          displayName (pinfo |> Option.map (fun p -> p.Comm) |> Option.defaultValue "") ss.Head.PName

                      let container =
                          match published.TryGetValue(struct (proto, port)) with
                          | true, (c, _) -> Some c
                          | _ -> None

                      let conns =
                          if proto = Tcp then
                              match accepted.TryGetValue port with
                              | true, l -> l
                              | _ -> []
                          else
                              []

                      let established = conns |> List.filter (fun s -> s.State = "ESTABLISHED")
                      let all = ss @ conns
                      let hasBytes = all |> List.exists (fun s -> s.Rx >= 0L)

                      let sumDelta pick =
                          all
                          |> List.sumBy (fun s ->
                              match deltas.TryGetValue s.Id with
                              | true, d -> pick d
                              | _ -> 0L)

                      let rxRate =
                          if dt > 0.0 then
                              float (sumDelta (fun struct (r, _) -> r)) / dt
                          else
                              0.0

                      let txRate =
                          if dt > 0.0 then
                              float (sumDelta (fun struct (_, t) -> t)) / dt
                          else
                              0.0

                      let key = sprintf "%s:%d:%d" (protoName proto) port pid

                      if hasBytes && dt > 0.0 then
                          (hist rxHist key).Add rxRate
                          (hist txHist key).Add txRate

                      let stats = container |> Option.bind (fun c -> docker.Stats c.Short)

                      yield
                          { Key = key
                            Proto = proto
                            Port = port
                            Addrs = addrs
                            Fams = ss |> List.map (fun s -> s.Fam) |> List.distinct
                            Pid = pid
                            Name = name
                            Exe = pinfo |> Option.map (fun p -> p.Comm) |> Option.defaultValue ""
                            Cmd = argsCache.GetValueOrDefault(pid, "")
                            User = pinfo |> Option.map (fun p -> p.User) |> Option.defaultValue ""
                            Cwd = cwdCache.GetValueOrDefault(pid, "")
                            Container = container
                            Conns = established.Length
                            Peers =
                              established
                              |> List.map (fun s -> sprintf "%s:%d" s.RAddr s.RPort)
                              |> List.distinct
                              |> List.truncate 24
                            Workers =
                              established
                              |> List.map (fun s -> s.Pid)
                              |> List.filter (fun p -> p > 0 && p <> pid)
                              |> List.distinct
                            RxRate = rxRate
                            TxRate = txRate
                            RxTotal = all |> List.sumBy (fun s -> max 0L s.Rx)
                            TxTotal = all |> List.sumBy (fun s -> max 0L s.Tx)
                            HasBytes = hasBytes
                            Cpu =
                              match stats with
                              | Some st -> st.Cpu
                              | None -> cpuPct.GetValueOrDefault(pid, 0.0)
                            Mem =
                              match stats, pinfo with
                              | Some st, _ -> st.MemUsed
                              | None, Some p -> float p.RssKb * 1024.0
                              | _ -> 0.0
                            Uptime = pinfo |> Option.map (fun p -> p.ElapsedSec) |> Option.defaultValue 0.0
                            Service = serviceGuess port name
                            Tunnels = tunnelsTo proto port
                            Exposure = exposureOf publicAddrs firewall (tunnelsTo proto port) addrs } ]

            // Published ports with no visible socket (iptables-only forwarding, or a forwarder owned by root).
            let orphans =
                [ for KeyValue(struct (proto, port), (c, pm)) in published do
                      if not (seen.Contains(struct (proto, port))) then
                          let stats = docker.Stats c.Short
                          let addrs = [ (if pm.HostIp = "" then "*" else pm.HostIp) ]

                          yield
                              { Key = sprintf "%s:%d:docker:%s" (protoName proto) port c.Short
                                Proto = proto
                                Port = port
                                Addrs = addrs
                                Fams = []
                                Pid = 0
                                Name = c.Name
                                Exe = ""
                                Cmd = ""
                                User = ""
                                Cwd = ""
                                Container = Some c
                                Conns = 0
                                Peers = []
                                Workers = []
                                RxRate = 0.0
                                TxRate = 0.0
                                RxTotal = 0L
                                TxTotal = 0L
                                HasBytes = false
                                Cpu = stats |> Option.map (fun s -> s.Cpu) |> Option.defaultValue 0.0
                                Mem = stats |> Option.map (fun s -> s.MemUsed) |> Option.defaultValue 0.0
                                Uptime = 0.0
                                Service = serviceGuess pm.CPort c.Name
                                Tunnels = tunnelsTo proto port
                                Exposure = exposureOf publicAddrs firewall (tunnelsTo proto port) addrs } ]

            ticks <- ticks + 1

            snapshot <-
                { Listeners = fromSockets @ orphans
                  ProcNet = procNet
                  Tunnels = tunnelList
                  PublicAddrs = publicAddrs
                  Firewall = firewall
                  SocketBytes = socketBytes
                  Procs = procs
                  Error = sockErr
                  At = DateTime.Now }

            updated.Trigger()
        }

    member this.Start(ct: CancellationToken) =
        Task.Run(
            Func<Task>(fun () ->
                task {
                    while not ct.IsCancellationRequested do
                        let t0 = DateTime.UtcNow

                        try
                            do! this.Tick()
                        with ex ->
                            snapshot <-
                                { snapshot with
                                    Error = Some ex.Message }

                            updated.Trigger()

                        let spent = int (DateTime.UtcNow - t0).TotalMilliseconds

                        try
                            do! Task.Delay(max 100 (this.IntervalMs - spent), ct)
                        with _ ->
                            ()
                })
        )
        |> ignore
