module LazyPort.Sockets

open System
open System.Collections.Generic
open System.IO
open System.Net
open System.Threading.Tasks
open LazyPort.Util

type Proto =
    | Tcp
    | Udp

let protoName =
    function
    | Tcp -> "tcp"
    | Udp -> "udp"

type Sock =
    {
        Proto: Proto
        Fam: string
        LAddr: string
        LPort: int
        RAddr: string
        RPort: int
        State: string
        /// Bytes received and sent over the socket's life; -1 when the platform does not say.
        Rx: int64
        Tx: int64
        Pid: int
        PName: string
        Id: string
    }

/// Traffic of one process or container: bytes per second, and bytes counted so far.
type NetUse =
    { InRate: float
      OutRate: float
      InTotal: int64
      OutTotal: int64
      Sockets: int }

let private wildcard (a: string) =
    if a = "0.0.0.0" || a = "::" || a = "*" || a = "" then
        "*"
    else
        a

// netstat -anv lists every socket with its owner and byte counters, without root, unlike lsof.

let private splitDotted (s: string) =
    match s.LastIndexOf '.' with
    | -1 -> s, 0
    | i -> wildcard (s.Substring(0, i)), (tryInt (s.Substring(i + 1)) |> Option.defaultValue 0)

let parseNetstat (proto: Proto) (text: string) : Sock list =
    let headN = if proto = Tcp then 10 else 9

    [ for line in text.Split '\n' do
          let t = words line

          if t.Length >= headN + 8 && (t[0].StartsWith "tcp" || t[0].StartsWith "udp") then
              let la, lp = splitDotted t[3]
              let ra, rp = splitDotted t[4]
              let bytesAt = if proto = Tcp then 6 else 5
              let mid = String.Join(" ", t[headN .. t.Length - 9])

              let pname, pid =
                  match mid.LastIndexOf ':' with
                  | -1 -> mid, 0
                  | j -> mid.Substring(0, j), (tryInt (mid.Substring(j + 1)) |> Option.defaultValue 0)

              yield
                  { Proto = proto
                    Fam = t[0].Substring 3
                    LAddr = la
                    LPort = lp
                    RAddr = ra
                    RPort = rp
                    State = (if proto = Tcp then t[5] else "")
                    Rx = tryInt64 t[bytesAt] |> Option.defaultValue -1L
                    Tx = tryInt64 t[bytesAt + 1] |> Option.defaultValue -1L
                    Pid = pid
                    PName = pname
                    Id = protoName proto + t[t.Length - 6] } ]

let private macCollect (includeUdp: bool) =
    task {
        let tcpT = Exec.run 4000 "/usr/sbin/netstat" [ "-anv"; "-p"; "tcp" ]

        let udpT =
            if includeUdp then
                Exec.run 4000 "/usr/sbin/netstat" [ "-anv"; "-p"; "udp" ]
            else
                Task.FromResult None

        let! tcp = tcpT
        let! udp = udpT

        match tcp with
        | None -> return [], Some "netstat failed"
        | Some tcp ->
            let u =
                match udp with
                | Some u -> parseNetstat Udp u.Out
                | None -> []

            return parseNetstat Tcp tcp.Out @ u, None
    }

let private decodeAddr (hexAddr: string) =
    let i = hexAddr.IndexOf ':'
    let a = hexAddr.Substring(0, i)
    let port = Convert.ToInt32(hexAddr.Substring(i + 1), 16)

    let bytes =
        if a.Length = 8 then
            Array.init 4 (fun k -> Convert.ToByte(a.Substring((3 - k) * 2, 2), 16))
        else
            Array.init 16 (fun k ->
                let word = k / 4
                let inWord = 3 - (k % 4)
                Convert.ToByte(a.Substring(word * 8 + inWord * 2, 2), 16))

    wildcard (IPAddress(bytes).ToString()), port

let private tcpState =
    function
    | "01" -> "ESTABLISHED"
    | "02" -> "SYN_SENT"
    | "03" -> "SYN_RECEIVED"
    | "04" -> "FIN_WAIT_1"
    | "05" -> "FIN_WAIT_2"
    | "06" -> "TIME_WAIT"
    | "07" -> "CLOSED"
    | "08" -> "CLOSE_WAIT"
    | "09" -> "LAST_ACK"
    | "0A" -> "LISTEN"
    | "0B" -> "CLOSING"
    | s -> s

let private parseProcNet (path: string) (proto: Proto) (fam: string) =
    match tryReadFile path with
    | None -> []
    | Some text ->
        [ for line in text.Split '\n' |> Array.skip 1 do
              let t = words line

              if t.Length >= 10 then
                  let la, lp = decodeAddr t[1]
                  let ra, rp = decodeAddr t[2]

                  yield
                      { Proto = proto
                        Fam = fam
                        LAddr = la
                        LPort = lp
                        RAddr = ra
                        RPort = rp
                        State = (if proto = Tcp then tcpState t[3] else "")
                        Rx = -1L
                        Tx = -1L
                        Pid = 0
                        PName = ""
                        Id = t[9] } ]

let private inodeOwner = Dictionary<string, int>()

let private rescanInodes () =
    inodeOwner.Clear()

    for dir in Directory.EnumerateDirectories "/proc" do
        match tryInt (Path.GetFileName dir) with
        | Some pid ->
            try
                for fd in Directory.EnumerateFileSystemEntries(dir + "/fd") do
                    let target = FileInfo(fd).LinkTarget

                    if not (isNull target) && target.StartsWith "socket:[" then
                        inodeOwner[target.Substring(8, target.Length - 9)] <- pid
            with _ ->
                ()
        | None -> ()

let private commOf (pid: int) =
    match tryReadFile $"/proc/{pid}/comm" with
    | Some c -> c.Trim()
    | None -> ""

let private linuxCollect () =
    task {
        let socks =
            parseProcNet "/proc/net/tcp" Tcp "4"
            @ parseProcNet "/proc/net/tcp6" Tcp "6"
            @ parseProcNet "/proc/net/udp" Udp "4"
            @ parseProcNet "/proc/net/udp6" Udp "6"

        let interesting (s: Sock) =
            s.State = "LISTEN" || s.State = "ESTABLISHED" || s.Proto = Udp

        if
            socks
            |> List.exists (fun s -> interesting s && s.Id <> "0" && not (inodeOwner.ContainsKey s.Id))
        then
            rescanInodes ()

        let names = Dictionary<int, string>()

        let withOwners =
            socks
            |> List.map (fun s ->
                match inodeOwner.TryGetValue s.Id with
                | true, pid ->
                    if not (names.ContainsKey pid) then
                        names[pid] <- commOf pid

                    { s with Pid = pid; PName = names[pid] }
                | _ -> s)

        return withOwners, None
    }

let collect (includeUdp: bool) : Task<Sock list * string option> =
    if isMac then macCollect includeUdp
    elif isLinux then linuxCollect ()
    else Task.FromResult([], Some "unsupported platform")
