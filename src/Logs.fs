module LazyPort.Logs

open System
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks

module Kind =
    [<Literal>]
    let Out = 0uy

    [<Literal>]
    let Err = 1uy

    [<Literal>]
    let Note = 2uy

[<Struct>]
type LogLine = { Text: string; Kind: byte }

type LogBuffer(capacity: int) =
    let lines = ResizeArray<LogLine>()
    let sync = obj ()
    let mutable version = 0L

    member _.Add(text: string, kind: byte) =
        lock sync (fun () ->
            lines.Add { Text = text; Kind = kind }

            if lines.Count > capacity + capacity / 5 then
                lines.RemoveRange(0, lines.Count - capacity)

            version <- version + 1L)

    member this.Note(text: string) = this.Add(text, Kind.Note)

    /// Swaps the whole content, for sources that are re-read as snapshots.
    member _.Replace(newLines: LogLine seq) =
        lock sync (fun () ->
            lines.Clear()
            lines.AddRange newLines
            version <- version + 1L)

    member _.Clear() =
        lock sync (fun () ->
            lines.Clear()
            version <- version + 1L)

    member _.Version = lock sync (fun () -> version)
    member _.Count = lock sync (fun () -> lines.Count)

    /// The newest `n` lines, oldest first.
    member _.Tail(n: int) =
        lock sync (fun () ->
            let n = max 0 (min n lines.Count)
            lines.GetRange(lines.Count - n, n).ToArray())

/// Collapses carriage-return redraws to their final state and expands tabs.
let clean (line: string) =
    let l = line.TrimEnd '\r'

    let l =
        match l.LastIndexOf '\r' with
        | -1 -> l
        | i -> l.Substring(i + 1)

    l.Replace("\t", "    ")

/// The log view of one port: its sources, its buffer, and how it was obtained.
type LogSession(key: string) =
    let buffer = LogBuffer 5000
    let cts = new CancellationTokenSource()
    let owned = ResizeArray<IDisposable>()

    member _.Key = key
    member _.Buffer = buffer
    member _.Token = cts.Token
    member val Source = "" with get, set

    member _.Own(d: IDisposable) =
        lock owned (fun () ->
            if cts.IsCancellationRequested then
                d.Dispose()
            else
                owned.Add d)

    interface IDisposable with
        member _.Dispose() =
            cts.Cancel()

            lock owned (fun () ->
                for d in owned do
                    try
                        d.Dispose()
                    with _ ->
                        ()

                owned.Clear())

let streamCommand (s: LogSession) (file: string) (args: string list) (keep: string -> bool) =
    let st =
        new Exec.Streamer(
            file,
            args,
            (fun line isErr ->
                let l = clean line

                if keep l then
                    s.Buffer.Add(l, (if isErr then Kind.Err else Kind.Out))),
            (fun code -> s.Buffer.Note(sprintf "%s exited with code %d" (Path.GetFileName file) code))
        )

    if st.Start() then
        s.Own st
    else
        s.Buffer.Note(sprintf "could not start %s" file)

let private delay (ms: int) (ct: CancellationToken) =
    task {
        try
            do! Task.Delay(ms, ct)
        with _ ->
            ()
    }

/// Follows a file like `tail -F`, starting with its last 128 KiB and restarting when it is truncated.
let tailFile (s: LogSession) (path: string) (kind: byte) =
    let ct = s.Token

    Task.Run(
        Func<Task>(fun () ->
            task {
                try
                    use fs =
                        new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite ||| FileShare.Delete)

                    let start = max 0L (fs.Length - 131072L)
                    fs.Seek(start, SeekOrigin.Begin) |> ignore
                    let decoder = Encoding.UTF8.GetDecoder()
                    let buf = Array.zeroCreate<byte> 65536
                    let chars = Array.zeroCreate<char> 65540
                    let sb = StringBuilder()
                    let mutable skipPartial = start > 0L
                    let mutable pos = start

                    while not ct.IsCancellationRequested do
                        if fs.Length < pos then
                            pos <- 0L
                            fs.Seek(0L, SeekOrigin.Begin) |> ignore
                            sb.Clear() |> ignore
                            s.Buffer.Note(sprintf "%s was truncated" (Path.GetFileName path))

                        let n = fs.Read(buf, 0, buf.Length)

                        if n > 0 then
                            pos <- pos + int64 n
                            let cc = decoder.GetChars(buf, 0, n, chars, 0)

                            for i in 0 .. cc - 1 do
                                if chars[i] = '\n' then
                                    if skipPartial then
                                        skipPartial <- false
                                    else
                                        s.Buffer.Add(clean (sb.ToString()), kind)

                                    sb.Clear() |> ignore
                                else
                                    sb.Append chars[i] |> ignore
                        else
                            do! delay 300 ct
                with ex ->
                    if not ct.IsCancellationRequested then
                        s.Buffer.Note(sprintf "cannot read %s: %s" path ex.Message)
            })
    )
    |> ignore

/// Mirrors a tmux pane by re-capturing it every second.
let tmuxPane (s: LogSession) (tmux: string) (pane: string) (header: LogLine list) =
    let ct = s.Token

    Task.Run(
        Func<Task>(fun () ->
            task {
                let mutable last = ""

                while not ct.IsCancellationRequested do
                    let! r = Exec.run 2000 tmux [ "capture-pane"; "-p"; "-e"; "-J"; "-t"; pane; "-S"; "-1000" ]

                    match r with
                    | Some r when r.Code = 0 && r.Out <> last ->
                        last <- r.Out

                        let lines =
                            r.Out.TrimEnd().Split('\n')
                            |> Array.map (fun l -> { Text = clean l; Kind = Kind.Out })

                        s.Buffer.Replace(Seq.append header lines)
                    | Some r when r.Code <> 0 ->
                        s.Buffer.Note(sprintf "tmux pane %s is gone" pane)
                        last <- "\u0000gone"
                    | _ -> ()

                    do! delay 1000 ct
            })
    )
    |> ignore
