module LazyPort.Probe

open System
open System.Diagnostics
open System.Net
open System.Net.Sockets
open System.Text
open System.Threading
open System.Threading.Tasks

let private printable (buf: byte[]) (n: int) =
    let sb = StringBuilder()

    for i in 0 .. n - 1 do
        let c = char buf[i]
        sb.Append(if c >= ' ' && c < '\u007f' then c else '.') |> ignore

    let s = sb.ToString()
    Text.RegularExpressions.Regex.Replace(s, @"\.{2,}", " ").Trim()

let private target (addrs: string list) =
    let specific =
        addrs
        |> List.tryFind (fun a -> a <> "*" && a <> "::1" && not (a.StartsWith "127."))

    match specific with
    | Some a -> a
    | None when addrs |> List.forall (fun a -> a = "::1") -> "::1"
    | None -> "127.0.0.1"

/// Connects to a TCP port, reads a greeting if the server sends one, otherwise sends a HEAD request.
let run (port: int) (addrs: string list) : Task<string> =
    task {
        let host = target addrs

        try
            let ip = IPAddress.Parse host
            use client = new TcpClient(ip.AddressFamily)
            let sw = Stopwatch.StartNew()
            use cts = new CancellationTokenSource(2000)
            do! client.ConnectAsync(ip, port, cts.Token)
            let connectMs = sw.Elapsed.TotalMilliseconds
            let stream = client.GetStream()
            let buf = Array.zeroCreate<byte> 4096

            let! greeted =
                Task.Run(fun () -> client.Client.Poll(400_000, SelectMode.SelectRead) && client.Available > 0)

            if greeted then
                let n = stream.Read(buf, 0, buf.Length)
                return sprintf "greeting: %s · connect %.1f ms" (printable buf (min n 120)) connectMs
            else
                let req =
                    Encoding.ASCII.GetBytes(
                        sprintf
                            "HEAD / HTTP/1.1\r\nHost: localhost:%d\r\nUser-Agent: lazyport\r\nConnection: close\r\n\r\n"
                            port
                    )

                let sw2 = Stopwatch.StartNew()
                do! stream.WriteAsync(req, 0, req.Length)
                let! ready = Task.Run(fun () -> client.Client.Poll(2_000_000, SelectMode.SelectRead))
                let n = if ready then stream.Read(buf, 0, buf.Length) else 0
                let ttfb = sw2.Elapsed.TotalMilliseconds

                if n <= 0 then
                    return sprintf "open · connect %.1f ms · no reply to HTTP" connectMs
                elif buf[0] = 0x15uy || buf[0] = 0x16uy then
                    return sprintf "TLS endpoint (use https) · %.1f ms" ttfb
                else
                    let text = Encoding.ASCII.GetString(buf, 0, n)

                    if text.StartsWith "HTTP/" then
                        let lines = text.Split("\r\n")

                        let header (name: string) =
                            lines
                            |> Array.tryFind (fun l -> l.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase))
                            |> Option.map (fun l -> l.Substring(name.Length + 1).Trim())

                        let extras =
                            [ header "Server" |> Option.map (sprintf "server %s")
                              header "Location" |> Option.map (sprintf "→ %s")
                              header "X-Powered-By" |> Option.map (sprintf "via %s") ]
                            |> List.choose id

                        let tail =
                            if extras.IsEmpty then
                                ""
                            else
                                " · " + String.Join(" · ", extras)

                        return sprintf "%s · %.0f ms%s" lines[0] ttfb tail
                    else
                        return sprintf "non-HTTP reply: %s" (printable buf (min n 120))
        with
        | :? OperationCanceledException -> return sprintf "no answer from %s:%d within 2 s" host port
        | ex ->
            let msg =
                match ex with
                | :? SocketException as se -> se.SocketErrorCode.ToString()
                | _ -> ex.Message

            return sprintf "connect to %s:%d failed: %s" host port msg
    }
