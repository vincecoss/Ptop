module LazyPort.Util

open System
open System.Globalization
open System.IO

let isMac = OperatingSystem.IsMacOS()
let isLinux = OperatingSystem.IsLinux()
let inv = CultureInfo.InvariantCulture

let words (s: string) =
    s.Split([| ' '; '\t' |], StringSplitOptions.RemoveEmptyEntries)

let tryFloat (s: string) =
    match Double.TryParse(s.Trim().Replace(',', '.'), NumberStyles.Float, inv) with
    | true, v -> Some v
    | _ -> None

let tryInt (s: string) =
    match Int32.TryParse(s.Trim(), NumberStyles.Integer, inv) with
    | true, v -> Some v
    | _ -> None

let tryInt64 (s: string) =
    match Int64.TryParse(s.Trim(), NumberStyles.Integer, inv) with
    | true, v -> Some v
    | _ -> None

let clamp01 (v: float) =
    if Double.IsNaN v || v < 0.0 then 0.0
    elif v > 1.0 then 1.0
    else v

let clampi lo hi (v: int) =
    if v < lo then lo
    elif v > hi then hi
    else v

let fmtBytes (b: float) =
    let units = [| "B"; "K"; "M"; "G"; "T"; "P" |]
    let mutable v = max 0.0 b
    let mutable i = 0

    while v >= 1024.0 && i < units.Length - 1 do
        v <- v / 1024.0
        i <- i + 1

    if i = 0 then sprintf "%.0f%s" v units[i]
    elif v >= 100.0 then sprintf "%.0f%s" v units[i]
    elif v >= 10.0 then sprintf "%.1f%s" v units[i]
    else sprintf "%.2f%s" v units[i]

let fmtRate (bps: float) = if bps < 0.5 then "0" else fmtBytes bps

let fmtSecs (secs: float) =
    let ts = TimeSpan.FromSeconds(max 0.0 secs)

    if ts.TotalDays >= 1.0 then
        sprintf "%dd %02dh" (int ts.TotalDays) ts.Hours
    elif ts.TotalHours >= 1.0 then
        sprintf "%dh %02dm" (int ts.TotalHours) ts.Minutes
    elif ts.TotalMinutes >= 1.0 then
        sprintf "%dm %02ds" (int ts.TotalMinutes) ts.Seconds
    else
        sprintf "%ds" (int ts.TotalSeconds)

/// Parses ps-style clocks: "[[dd-]hh:]mm:ss[.cc]", returning seconds.
let parseClock (s: string) : float option =
    try
        let s = s.Trim()

        let days, rest =
            match s.IndexOf '-' with
            | -1 -> 0.0, s
            | i -> Double.Parse(s.Substring(0, i), inv), s.Substring(i + 1)

        let total =
            rest.Split ':'
            |> Array.fold (fun acc p -> acc * 60.0 + Double.Parse(p, inv)) 0.0

        Some(days * 86400.0 + total)
    with _ ->
        None

let homeDir = Environment.GetFolderPath Environment.SpecialFolder.UserProfile

let shortenHome (p: string) =
    if String.IsNullOrEmpty p || String.IsNullOrEmpty homeDir then
        p
    elif p = homeDir then
        "~"
    elif p.StartsWith(homeDir + "/") then
        "~" + p.Substring homeDir.Length
    else
        p

let tryReadFile (path: string) =
    try
        Some(File.ReadAllText path)
    with _ ->
        None

/// Fixed-size history of samples, safe to read from the UI thread while a collector writes.
type History(capacity: int) =
    let data = Array.zeroCreate<float> capacity
    let mutable start = 0
    let mutable count = 0
    let sync = obj ()

    member _.Add(v: float) =
        lock sync (fun () ->
            if count < capacity then
                data[(start + count) % capacity] <- v
                count <- count + 1
            else
                data[start] <- v
                start <- (start + 1) % capacity)

    member _.Count = lock sync (fun () -> count)

    member _.Last =
        lock sync (fun () ->
            if count = 0 then
                0.0
            else
                data[(start + count - 1) % capacity])

    /// The newest `n` samples, oldest first.
    member _.Tail(n: int) =
        lock sync (fun () ->
            let n = max 0 (min n count)
            Array.init n (fun i -> data[(start + count - n + i) % capacity]))
