module Ptop.Tunnels

open System
open System.IO
open System.Net
open System.Net.Http
open System.Net.NetworkInformation
open System.Net.Sockets
open System.Text.Json
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks
open Ptop.Util

/// A way in from outside this machine to one of its TCP ports.
type Tunnel =
    {
        Tool: string
        /// Public URL or remote endpoint; empty when the tool does not report it.
        Url: string
        Port: int
        /// The tunnel client's pid, or 0 for a daemon such as tailscaled.
        Pid: int
        /// False when only a private network can use it, as with Tailscale Serve.
        Internet: bool
    }

let private isLocalHost (h: string) =
    let h = h.Trim('[', ']').ToLowerInvariant()

    h = ""
    || h = "localhost"
    || h = "0.0.0.0"
    || h = "::"
    || h = "::1"
    || h.StartsWith "127."

/// The port of this machine that a target such as "http://localhost:4000", "localhost:22" or "8080" points at.
let localPort (target: string) : int option =
    let t = target.Trim().Trim('"', '\'')

    match tryInt t with
    | Some p when p > 0 -> Some p
    | Some _ -> None
    | None ->
        let withScheme = if t.Contains "://" then t else "tcp://" + t

        match Uri.TryCreate(withScheme, UriKind.Absolute) with
        | true, u when isLocalHost u.Host && u.Port > 0 -> Some u.Port
        | _ -> None

let private baseName (path: string) =
    let n = Path.GetFileName path

    [ ".js"; ".mjs"; ".cjs"; ".py" ]
    |> List.tryFind (fun (ext: string) -> n.EndsWith ext)
    |> Option.map (fun ext -> n.Substring(0, n.Length - ext.Length))
    |> Option.defaultValue n

/// Values of a flag given as "--name value" or "--name=value".
let private flagValues (names: string list) (args: string list) =
    let rec go acc =
        function
        | a :: v :: rest when List.contains a names -> go (v :: acc) rest
        | (a: string) :: rest ->
            match names |> List.tryFind (fun n -> a.StartsWith(n + "=")) with
            | Some n -> go (a.Substring(n.Length + 1) :: acc) rest
            | None -> go acc rest
        | [] -> List.rev acc

    go [] args

let private flag names args = flagValues names args |> List.tryLast

/// Arguments that are neither flags nor the value of one of `valued`.
let private positionals (valued: string list) (args: string list) =
    let rec go acc =
        function
        | a :: _ :: rest when List.contains a valued -> go acc rest
        | (a: string) :: rest when a.StartsWith "-" -> go acc rest
        | a :: rest -> go (a :: acc) rest
        | [] -> List.rev acc

    go [] args

let private prop (e: JsonElement) (k: string) =
    if e.ValueKind = JsonValueKind.Object then
        match e.TryGetProperty k with
        | true, v -> Some v
        | _ -> None
    else
        None

let private str (e: JsonElement) (k: string) =
    match prop e k with
    | Some v when v.ValueKind = JsonValueKind.String -> v.GetString()
    | _ -> ""

let private items (e: JsonElement option) =
    match e with
    | Some v when v.ValueKind = JsonValueKind.Array -> List.ofSeq (v.EnumerateArray())
    | _ -> []

let private fields (e: JsonElement option) =
    match e with
    | Some v when v.ValueKind = JsonValueKind.Object -> [ for p in v.EnumerateObject() -> p.Name, p.Value ]
    | _ -> []

/// The agent API's /api/tunnels answer.
let parseNgrok (pid: int) (root: JsonElement) =
    [ for t in items (prop root "tunnels") do
          let addr =
              prop t "config" |> Option.map (fun c -> str c "addr") |> Option.defaultValue ""

          match localPort addr with
          | Some port ->
              yield
                  { Tool = "ngrok"
                    Url = str t "public_url"
                    Port = port
                    Pid = pid
                    Internet = true }
          | None -> () ]

/// `tailscale serve status --json`: Serve reaches the tailnet, Funnel the internet.
let rec parseServe (root: JsonElement) : Tunnel list =
    let funnel =
        fields (prop root "AllowFunnel")
        |> List.filter (fun (_, v) -> v.ValueKind = JsonValueKind.True)
        |> List.map fst
        |> Set.ofList

    let tool isFunnel =
        if isFunnel then "tailscale funnel" else "tailscale serve"

    let web =
        [ for hostPort, site in fields (prop root "Web") do
              let host =
                  if hostPort.EndsWith ":443" then
                      hostPort.Substring(0, hostPort.Length - 4)
                  else
                      hostPort

              for path, h in fields (prop site "Handlers") do
                  match localPort (str h "Proxy") with
                  | Some port ->
                      let isFunnel = funnel.Contains hostPort

                      yield
                          { Tool = tool isFunnel
                            Url = sprintf "https://%s%s" host (if path = "/" then "" else path)
                            Port = port
                            Pid = 0
                            Internet = isFunnel }
                  | None -> () ]

    let tcp =
        [ for port, h in fields (prop root "TCP") do
              match localPort (str h "TCPForward") with
              | Some local ->
                  let isFunnel = funnel |> Set.exists (fun k -> k.EndsWith(":" + port))

                  yield
                      { Tool = tool isFunnel
                        Url = "tcp :" + port
                        Port = local
                        Pid = 0
                        Internet = isFunnel }
              | None -> () ]

    let foreground = fields (prop root "Foreground") |> List.collect (snd >> parseServe)
    web @ tcp @ foreground

/// The hostname and service pairs of a cloudflared config file's ingress rules.
let parseIngress (yaml: string) =
    let unquote (s: string) = s.Trim().Trim('"', '\'')
    let rules = ResizeArray<string * string>()
    let mutable host = ""

    for raw in yaml.Split '\n' do
        let noComment =
            match raw.IndexOf " #" with
            | -1 -> raw
            | i -> raw.Substring(0, i)

        let line = noComment.Trim().TrimStart('-').Trim()

        if line.StartsWith "hostname:" then
            host <- unquote (line.Substring 9)
        elif line.StartsWith "service:" then
            rules.Add(host, unquote (line.Substring 8))
            host <- ""
        elif raw.StartsWith "url:" then
            rules.Add("", unquote (raw.Substring 4))

    List.ofSeq rules

let private cloudflaredConfig (args: string list) =
    match flag [ "--config"; "-config" ] args with
    | Some p when p.StartsWith "~/" -> Some(Path.Combine(homeDir, p.Substring 2))
    | Some p -> Some p
    | None ->
        [ Path.Combine(homeDir, ".cloudflared")
          Path.Combine(homeDir, ".cloudflare-warp")
          Path.Combine(homeDir, "cloudflare-warp")
          "/etc/cloudflared"
          "/usr/local/etc/cloudflared" ]
        |> List.collect (fun d -> [ Path.Combine(d, "config.yml"); Path.Combine(d, "config.yaml") ])
        |> List.tryFind File.Exists

let private sshValued = set "BbcDEeFIiJLlmOopQRSWw"

let private remoteForward =
    Regex(@"^(?:(?:\[[^\]]*\]|[^:\[]*):)?(?<rport>\d+):(?<host>\[[^\]]*\]|[^:]+):(?<lport>\d+)$", RegexOptions.Compiled)

/// The -R forwards of an ssh command line, as (remote port, local port), and its destination host.
let parseSsh (args: string list) =
    let forwards = ResizeArray<string>()
    let mutable dest = ""
    let mutable rest = args

    while dest = "" && not rest.IsEmpty do
        let a = rest.Head
        rest <- rest.Tail

        if a.StartsWith "-" && a.Length > 1 then
            let mutable i = 1

            while i < a.Length do
                let c = a[i]

                if sshValued.Contains c then
                    let v =
                        if i + 1 < a.Length then
                            a.Substring(i + 1)
                        elif not rest.IsEmpty then
                            let v = rest.Head
                            rest <- rest.Tail
                            v
                        else
                            ""

                    if c = 'R' then
                        forwards.Add v

                    i <- a.Length
                else
                    i <- i + 1
        else
            dest <- a

    let host =
        let d = if dest.StartsWith "ssh://" then dest.Substring 6 else dest
        let d = d.Substring(d.LastIndexOf '@' + 1)

        match d.LastIndexOf ':' with
        | i when i > 0 && not (d.Contains "]") && d.IndexOf ':' = i -> d.Substring(0, i)
        | _ -> d

    let pairs =
        [ for f in forwards do
              let m = remoteForward.Match f

              if m.Success && isLocalHost m.Groups["host"].Value then
                  yield int m.Groups["rport"].Value, int m.Groups["lport"].Value ]

    pairs, host

/// Tunnels a client's command line alone reveals.
let fromArgs (pid: int) (tool: string) (args: string list) : Tunnel list =
    let make name url port internet =
        { Tool = name
          Url = url
          Port = port
          Pid = pid
          Internet = internet }

    match tool with
    | "ssh" ->
        let pairs, host = parseSsh args

        [ for rport, lport in pairs -> make "ssh -R" (if rport = 0 then host else sprintf "%s:%d" host rport) lport true ]
    | "lt"
    | "localtunnel" ->
        let local = flag [ "--local-host"; "-l" ] args |> Option.defaultValue "localhost"

        match flag [ "--port"; "-p" ] args |> Option.bind tryInt with
        | Some port when isLocalHost local ->
            let url =
                flag [ "--subdomain"; "-s" ] args
                |> Option.map (sprintf "https://%s.loca.lt")
                |> Option.defaultValue ""

            [ make "localtunnel" url port true ]
        | _ -> []
    | "bore" ->
        let valued =
            [ "--to"; "-t"; "--port"; "-p"; "--local-host"; "-l"; "--secret"; "-s" ]

        let local = flag [ "--local-host"; "-l" ] args |> Option.defaultValue "localhost"

        match positionals valued args with
        | "local" :: p :: _ when isLocalHost local ->
            match tryInt p, flag [ "--to"; "-t" ] args with
            | Some port, Some server ->
                let url =
                    match flag [ "--port"; "-p" ] args with
                    | Some rp -> sprintf "%s:%s" server rp
                    | None -> server

                [ make "bore" url port true ]
            | _ -> []
        | _ -> []
    | "zrok" ->
        match positionals [] args with
        | "share" :: ("public" | "private") :: targets ->
            targets
            |> List.tryPick localPort
            |> Option.map (fun p -> make "zrok" "" p true)
            |> Option.toList
        | _ -> []
    | "devtunnel" ->
        match args with
        | "host" :: rest ->
            let rec ports acc =
                function
                | ("-p" | "--port-numbers") :: more ->
                    let nums =
                        more
                        |> List.takeWhile (fun s -> s.Split ',' |> Array.forall (tryInt >> Option.isSome))

                    ports
                        (acc
                         @ (nums
                            |> List.collect (fun s -> s.Split ',' |> Array.choose tryInt |> List.ofArray)))
                        more
                | _ :: more -> ports acc more
                | [] -> acc

            ports [] rest |> List.distinct |> List.map (fun p -> make "devtunnel" "" p true)
        | _ -> []
    | "tmole"
    | "tunnelmole" ->
        positionals [ "--set-api-key" ] args
        |> List.tryPick tryInt
        |> Option.map (fun p -> make "tunnelmole" "" p true)
        |> Option.toList
    | _ -> []

let private isPublicV4 (ip: IPAddress) =
    ip.AddressFamily = AddressFamily.InterNetwork
    && (let b = ip.GetAddressBytes()

        not (
            b[0] = 0uy
            || b[0] = 10uy
            || b[0] = 127uy
            || b[0] >= 224uy
            || (b[0] = 100uy && b[1] >= 64uy && b[1] <= 127uy)
            || (b[0] = 169uy && b[1] = 254uy)
            || (b[0] = 172uy && b[1] >= 16uy && b[1] <= 31uy)
            || (b[0] = 192uy && b[1] = 168uy)
            || (b[0] = 198uy && (b[1] = 18uy || b[1] = 19uy))
        ))

// IPv6 global addresses are left out: home routers usually drop unsolicited inbound IPv6.
let private publicAddrs () =
    try
        NetworkInterface.GetAllNetworkInterfaces()
        |> Seq.filter (fun n -> n.OperationalStatus = OperationalStatus.Up)
        |> Seq.collect (fun n -> n.GetIPProperties().UnicastAddresses)
        |> Seq.map (fun a -> a.Address)
        |> Seq.filter isPublicV4
        |> Seq.map string
        |> Set.ofSeq
    with _ ->
        Set.empty

/// The macOS application firewall: Some true when on, None where Ptop cannot tell (Linux needs root).
let private firewallOn () =
    task {
        if not isMac then
            return None
        else
            let! r = Exec.run 2000 "/usr/libexec/ApplicationFirewall/socketfilterfw" [ "--getglobalstate" ]

            match r with
            | Some r when r.Out.Contains "State = 0" -> return Some false
            | Some r when r.Out.Contains "State = " -> return Some true
            | _ -> return None
    }

/// Finds tunnel clients (ngrok, cloudflared, ssh -R, ...) and Tailscale Serve, and the local ports they expose.
type TunnelWatcher() =
    let handler = new SocketsHttpHandler(UseProxy = false)
    let client = new HttpClient(handler, Timeout = TimeSpan.FromSeconds 1.0)

    let tailscale =
        Exec.which "tailscale"
        |> Option.orElse (
            Some "/Applications/Tailscale.app/Contents/MacOS/Tailscale"
            |> Option.filter File.Exists
        )

    let mutable tunnels: Tunnel list = []
    let mutable publicIps: Set<string> = Set.empty
    let mutable firewall: bool option = None
    let mutable listening: Map<int, int list> = Map.empty

    let fetch (url: string) (parse: JsonElement -> Tunnel list) =
        task {
            try
                let! body = client.GetStringAsync url
                use doc = JsonDocument.Parse body
                return parse doc.RootElement
            with _ ->
                return []
        }

    let ngrok (pid: int) =
        task {
            let ports = listening.TryFind pid |> Option.defaultValue [ 4040 ]
            let found = ResizeArray<Tunnel>()

            for p in ports do
                let! ts = fetch (sprintf "http://127.0.0.1:%d/api/tunnels" p) (parseNgrok pid)
                found.AddRange ts

            return List.ofSeq found
        }

    let cloudflared (pid: int) (args: string list) =
        task {
            match flag [ "--url"; "-url" ] args |> Option.bind localPort with
            | Some port ->
                let mutable url = ""

                for p in listening.TryFind pid |> Option.defaultValue [] do
                    if url = "" then
                        let! ts =
                            fetch (sprintf "http://127.0.0.1:%d/quicktunnel" p) (fun r ->
                                match str r "hostname" with
                                | "" -> []
                                | h ->
                                    [ { Tool = "cloudflared"
                                        Url = "https://" + h
                                        Port = port
                                        Pid = pid
                                        Internet = true } ])

                        url <- ts |> List.tryHead |> Option.map (fun t -> t.Url) |> Option.defaultValue ""

                return
                    [ { Tool = "cloudflared"
                        Url = url
                        Port = port
                        Pid = pid
                        Internet = true } ]
            | None ->
                match cloudflaredConfig args |> Option.bind tryReadFile with
                | Some yaml ->
                    return
                        [ for host, service in parseIngress yaml do
                              match localPort service with
                              | Some port ->
                                  yield
                                      { Tool = "cloudflared"
                                        Url = (if host = "" then "" else "https://" + host)
                                        Port = port
                                        Pid = pid
                                        Internet = true }
                              | None -> () ]
                | None -> return []
        }

    let serve () =
        task {
            match tailscale with
            | None -> return []
            | Some bin ->
                let! r = Exec.run 3000 bin [ "serve"; "status"; "--json" ]

                match r with
                | Some r when r.Code = 0 && r.Out.TrimStart().StartsWith "{" ->
                    try
                        use doc = JsonDocument.Parse r.Out
                        return parseServe doc.RootElement
                    with _ ->
                        return []
                | _ -> return []
        }

    let scan () =
        task {
            publicIps <- publicAddrs ()
            let! fw = firewallOn ()
            firewall <- fw
            let! procs = Processes.allArgs ()
            let found = ResizeArray<Tunnel>()

            for (pid, cmd) in procs do
                match words cmd |> List.ofArray with
                | [] -> ()
                | exe :: rest ->
                    let tool, args =
                        match baseName exe, rest with
                        | ("node" | "nodejs" | "bun"), script :: more -> baseName script, more
                        | name, _ -> name, rest

                    match tool with
                    | "ngrok" ->
                        let! ts = ngrok pid
                        found.AddRange ts
                    | "cloudflared" when List.contains "tunnel" args ->
                        let! ts = cloudflared pid args
                        found.AddRange ts
                    | _ -> found.AddRange(fromArgs pid tool args)

            let! ts = serve ()
            found.AddRange ts
            tunnels <- found |> List.ofSeq |> List.distinct
        }

    member _.Tunnels = tunnels

    /// Public IPv4 addresses of this machine's interfaces.
    member _.PublicAddrs = publicIps

    member _.Firewall = firewall

    /// The TCP ports each process listens on, so the agent APIs of ngrok and cloudflared can be found.
    member _.Listening
        with set (v: Map<int, int list>) = listening <- v

    member _.Scan() : Task = scan ()

    member _.Start(ct: CancellationToken) =
        Task.Run(
            Func<Task>(fun () ->
                task {
                    while not ct.IsCancellationRequested do
                        try
                            do! scan ()
                        with _ ->
                            ()

                        try
                            do! Task.Delay(3000, ct)
                        with _ ->
                            ()
                })
        )
        |> ignore

    interface IDisposable with
        member _.Dispose() = client.Dispose()
