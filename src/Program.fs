module Ptop.Program

open System
open Ptop.Terminal

let private usage =
    """ptop: which process listens on which port, with its output, CPU, memory and traffic.

usage: ptop [options]

  -i, --interval MS   refresh interval in milliseconds (default 1000)
      --once          collect for a few seconds, print one frame to stdout, exit
      --size WxH      frame size for --once (default 160x48)
      --select PORT   port to select for --once
      --plain         no colors in --once output
      --info          show the selected port's info popup in --once
  -h, --help          show this help
  -v, --version       show the version

Inside the app, press ? for the keys.
"""

[<EntryPoint>]
let main argv =
    let mutable interval = 1000
    let mutable once = false
    let mutable width, height = 160, 48
    let mutable select = None
    let mutable plain = false
    let mutable info = false
    let mutable exitCode = None
    let mutable i = 0

    let value () =
        if i + 1 < argv.Length then
            i <- i + 1
            Some argv[i]
        else
            None

    while i < argv.Length && exitCode.IsNone do
        match argv[i] with
        | "-h"
        | "--help" ->
            printf "%s" usage
            exitCode <- Some 0
        | "-v"
        | "--version" ->
            printfn "ptop 0.1.0"
            exitCode <- Some 0
        | "-i"
        | "--interval" ->
            match value () |> Option.bind Util.tryInt with
            | Some ms -> interval <- max 250 ms
            | None -> exitCode <- Some 2
        | "--once" -> once <- true
        | "--size" ->
            match value () |> Option.map (fun v -> v.Split 'x') with
            | Some [| w; h |] when (Util.tryInt w).IsSome && (Util.tryInt h).IsSome ->
                width <- int w
                height <- int h
            | _ -> exitCode <- Some 2
        | "--select" ->
            match value () |> Option.bind Util.tryInt with
            | Some p -> select <- Some p
            | None -> exitCode <- Some 2
        | "--plain" -> plain <- true
        | "--info" -> info <- true
        | other ->
            eprintfn "ptop: unknown option %s (see --help)" other
            exitCode <- Some 2

        i <- i + 1

    match exitCode with
    | Some code -> code
    | None when not (Util.isMac || Util.isLinux) ->
        eprintfn "Ptop runs on macOS and Linux."
        1
    | None when once ->
        App.once interval width height (not plain) select info
        0
    | None when Console.IsInputRedirected || Console.IsOutputRedirected ->
        eprintfn "Ptop needs an interactive terminal (or use --once)."
        1
    | None ->
        try
            App.run interval
            0
        with ex ->
            Tty.leave ()
            eprintfn "Ptop crashed: %O" ex
            1
