module Ptop.Processes

open System
open System.Collections.Generic
open System.IO
open System.Threading.Tasks
open Ptop.Util

type PInfo =
    { Pid: int
      PPid: int
      User: string
      CpuSec: float
      RssKb: int64
      ElapsedSec: float
      State: string
      Threads: int
      Comm: string }

/// Where a file descriptor points: Type is REG, CHR, PIPE, SOCK, ... and Name the path or description.
type FdTarget = { Type: string; Name: string }

type PExtra =
    { Args: string
      Cwd: string
      Threads: int option
      Fds: int option
      Stdout: FdTarget
      Stderr: FdTarget }

let private noTarget = { Type = ""; Name = "" }

let private pidList (pids: int seq) = String.Join(",", pids)

let private macSample (pids: int list) =
    task {
        if pids.IsEmpty then
            return Map.empty
        else
            let! r =
                Exec.run 3000 "/bin/ps" [ "-o"; "pid=,ppid=,user=,rss=,time=,etime=,state=,comm="; "-p"; pidList pids ]

            match r with
            | None -> return Map.empty
            | Some r ->
                return
                    r.Out.Split '\n'
                    |> Array.choose (fun line ->
                        let t = words line

                        if t.Length >= 8 then
                            match tryInt t[0] with
                            | Some pid ->
                                Some(
                                    pid,
                                    { Pid = pid
                                      PPid = tryInt t[1] |> Option.defaultValue 0
                                      User = t[2]
                                      RssKb = tryInt64 t[3] |> Option.defaultValue 0L
                                      CpuSec = parseClock t[4] |> Option.defaultValue 0.0
                                      ElapsedSec = parseClock t[5] |> Option.defaultValue 0.0
                                      State = t[6]
                                      Threads = 0
                                      Comm = String.Join(" ", t[7..]) }
                                )
                            | None -> None
                        else
                            None)
                    |> Map.ofArray
    }

/// Parses `lsof -F` output into (pid, fd, type, name) records.
let private parseLsofF (text: string) =
    let out = ResizeArray<int * string * string * string>()
    let mutable pid = 0
    let mutable fd = ""
    let mutable typ = ""

    for line in text.Split '\n' do
        if line.Length > 0 then
            let v = line.Substring 1

            match line[0] with
            | 'p' ->
                pid <- tryInt v |> Option.defaultValue 0
                fd <- ""
                typ <- ""
            | 'f' ->
                fd <- v
                typ <- ""
            | 't' -> typ <- v
            | 'n' -> out.Add((pid, fd, typ, v))
            | _ -> ()

    List.ofSeq out

let private macArgsBatch (pids: int list) =
    task {
        let! r = Exec.run 3000 "/bin/ps" [ "-ww"; "-o"; "pid=,args="; "-p"; pidList pids ]

        match r with
        | None -> return Map.empty
        | Some r ->
            return
                r.Out.Split '\n'
                |> Array.choose (fun line ->
                    let l = line.TrimStart()

                    match l.IndexOf ' ' with
                    | -1 -> None
                    | i ->
                        tryInt (l.Substring(0, i))
                        |> Option.map (fun pid -> pid, l.Substring(i + 1).Trim()))
                |> Map.ofArray
    }

let private macCwdBatch (pids: int list) =
    task {
        let! r = Exec.run 4000 "/usr/sbin/lsof" [ "-a"; "-n"; "-P"; "-d"; "cwd"; "-p"; pidList pids; "-Fpn" ]

        match r with
        | None -> return Map.empty
        | Some r ->
            return
                parseLsofF r.Out
                |> List.filter (fun (_, fd, _, _) -> fd = "cwd")
                |> List.map (fun (pid, _, _, name) -> pid, name)
                |> Map.ofList
    }

let private argsCache = Collections.Concurrent.ConcurrentDictionary<int, string>()

let private macExtras (pid: int) =
    task {
        let p = string pid

        let argsT =
            match argsCache.TryGetValue pid with
            | true, a ->
                Task.FromResult(
                    Some
                        { Exec.Code = 0
                          Exec.Out = a
                          Exec.Err = "" }
                )
            | _ -> Exec.run 2000 "/bin/ps" [ "-ww"; "-o"; "args="; "-p"; p ]

        let fdT = Exec.run 5000 "/usr/sbin/lsof" [ "-n"; "-P"; "-p"; p; "-Ftn" ]
        let thrT = Exec.run 2000 "/bin/ps" [ "-M"; "-p"; p ]
        let! args = argsT
        let! fds = fdT
        let! thr = thrT

        args
        |> Option.filter (fun r -> r.Code = 0)
        |> Option.iter (fun r -> argsCache[pid] <- r.Out)

        let entries =
            fds |> Option.map (fun r -> parseLsofF r.Out) |> Option.defaultValue []

        let target fd =
            entries
            |> List.tryFind (fun (_, f, _, _) -> f = fd)
            |> Option.map (fun (_, _, t, n) ->
                { Type = (if t = "unix" || t.StartsWith "IPv" then "SOCK" else t)
                  Name = n })
            |> Option.defaultValue noTarget

        let threads =
            thr
            |> Option.filter (fun r -> r.Code = 0)
            |> Option.map (fun r -> (r.Out.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length) - 1)

        let fdCount =
            entries
            |> List.filter (fun (_, fd, _, _) -> fd.Length > 0 && Char.IsDigit fd[0])
            |> List.length
            |> Some
            |> Option.filter (fun n -> n > 0)

        return
            { Args = args |> Option.map (fun r -> r.Out.Trim()) |> Option.defaultValue ""
              Cwd = (target "cwd").Name
              Threads = threads |> Option.filter (fun n -> n > 0)
              Fds = fdCount
              Stdout = target "1"
              Stderr = target "2" }
    }

let private pageKb = int64 Environment.SystemPageSize / 1024L

let private users =
    lazy
        (match tryReadFile "/etc/passwd" with
         | Some t ->
             t.Split '\n'
             |> Array.choose (fun l ->
                 let f = l.Split ':'

                 if f.Length > 2 then
                     tryInt f[2] |> Option.map (fun uid -> uid, f[0])
                 else
                     None)
             |> Array.distinctBy fst
             |> dict
         | None -> dict [])

let userName (uid: int) =
    match users.Value.TryGetValue uid with
    | true, n -> n
    | _ -> string uid

let private linuxOne (pid: int) (uptime: float) : PInfo option =
    try
        let stat = File.ReadAllText $"/proc/{pid}/stat"
        let lp = stat.IndexOf '('
        let rp = stat.LastIndexOf ')'
        let comm = stat.Substring(lp + 1, rp - lp - 1)
        let f = words (stat.Substring(rp + 2))
        let num i = tryInt64 f[i] |> Option.defaultValue 0L
        let status = File.ReadAllText $"/proc/{pid}/status"

        let uid =
            status.Split '\n'
            |> Array.tryFind (fun l -> l.StartsWith "Uid:")
            |> Option.bind (fun l -> words l |> Array.tryItem 1 |> Option.bind tryInt)
            |> Option.defaultValue -1

        let exe =
            try
                FileInfo($"/proc/{pid}/exe").LinkTarget
                |> Option.ofObj
                |> Option.defaultValue comm
            with _ ->
                comm

        Some
            { Pid = pid
              PPid = int (num 1)
              User = userName uid
              CpuSec = float (num 11 + num 12) / 100.0
              RssKb = num 21 * pageKb
              ElapsedSec = uptime - float (num 19) / 100.0
              State = f[0]
              Threads = int (num 17)
              Comm =
                (if exe.EndsWith comm || comm.Length < 15 then
                     comm
                 else
                     Path.GetFileName exe) }
    with _ ->
        None

let private linuxUptime () =
    match tryReadFile "/proc/uptime" with
    | Some t -> words t |> Array.tryHead |> Option.bind tryFloat |> Option.defaultValue 0.0
    | None -> 0.0

let private readLink (path: string) =
    try
        FileInfo(path).LinkTarget |> Option.ofObj |> Option.defaultValue ""
    with _ ->
        ""

let private linuxArgs (pid: int) =
    match tryReadFile $"/proc/{pid}/cmdline" with
    | Some c -> c.TrimEnd('\000').Replace('\000', ' ')
    | None -> ""

let private linuxTarget (pid: int) (fd: int) =
    let n = readLink $"/proc/{pid}/fd/{fd}"

    if n = "" then noTarget
    elif n.StartsWith "pipe:" then { Type = "PIPE"; Name = n }
    elif n.StartsWith "socket:" then { Type = "SOCK"; Name = n }
    elif n.StartsWith "/dev/" then { Type = "CHR"; Name = n }
    elif n.StartsWith "/" then { Type = "REG"; Name = n }
    else { Type = "?"; Name = n }

let private linuxExtras (pid: int) =
    let fds =
        try
            Some(Directory.GetFileSystemEntries($"/proc/{pid}/fd").Length)
        with _ ->
            None

    { Args = linuxArgs pid
      Cwd = readLink $"/proc/{pid}/cwd"
      Threads = linuxOne pid (linuxUptime ()) |> Option.map (fun p -> p.Threads)
      Fds = fds
      Stdout = linuxTarget pid 1
      Stderr = linuxTarget pid 2 }

let sample (pids: int list) : Task<Map<int, PInfo>> =
    if isMac then
        macSample pids
    else
        let up = linuxUptime ()

        Task.FromResult(
            pids
            |> List.choose (fun p -> linuxOne p up |> Option.map (fun i -> p, i))
            |> Map.ofList
        )

let argsBatch (pids: int list) : Task<Map<int, string>> =
    if pids.IsEmpty then
        Task.FromResult Map.empty
    elif isMac then
        macArgsBatch pids
    else
        Task.FromResult(pids |> List.map (fun p -> p, linuxArgs p) |> Map.ofList)

/// Every process this user can see, with its command line.
let allArgs () : Task<(int * string) list> =
    if isMac then
        task {
            let! r = Exec.run 3000 "/bin/ps" [ "-axww"; "-o"; "pid=,args=" ]

            match r with
            | None -> return []
            | Some r ->
                return
                    [ for line in r.Out.Split '\n' do
                          let l = line.TrimStart()

                          match l.IndexOf ' ' with
                          | -1 -> ()
                          | i ->
                              match tryInt (l.Substring(0, i)) with
                              | Some pid -> yield pid, l.Substring(i + 1).Trim()
                              | None -> () ]
        }
    else
        Task.FromResult(
            try
                [ for d in Directory.EnumerateDirectories "/proc" do
                      match tryInt (Path.GetFileName d) with
                      | Some pid ->
                          let a = linuxArgs pid

                          if a <> "" then
                              yield pid, a
                      | None -> () ]
            with _ ->
                []
        )

let cwdBatch (pids: int list) : Task<Map<int, string>> =
    if pids.IsEmpty then
        Task.FromResult Map.empty
    elif isMac then
        macCwdBatch pids
    else
        Task.FromResult(pids |> List.map (fun p -> p, readLink $"/proc/{p}/cwd") |> Map.ofList)

let extras (pid: int) : Task<PExtra> =
    if isMac then
        macExtras pid
    else
        Task.FromResult(linuxExtras pid)

let systemdUnit (pid: int) =
    match tryReadFile $"/proc/{pid}/cgroup" with
    | Some t ->
        t.Split '\n'
        |> Array.tryPick (fun l -> l.Split '/' |> Array.rev |> Array.tryFind (fun seg -> seg.EndsWith ".service"))
    | None -> None
