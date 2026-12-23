module Ptop.Terminal

open System
open System.Text

[<Literal>]
let NoColor = -1

[<Literal>]
let KeepBg = -2

module Attr =
    [<Literal>]
    let Plain = 0uy

    [<Literal>]
    let Bold = 1uy

    [<Literal>]
    let Dim = 2uy

    [<Literal>]
    let Italic = 4uy

    [<Literal>]
    let Underline = 8uy

    [<Literal>]
    let Reverse = 16uy

let hex (s: string) = Convert.ToInt32(s.TrimStart '#', 16)

let inline chan (c: int) (shift: int) = (c >>> shift) &&& 0xff

let mix (a: int) (b: int) (t: float) =
    let f shift =
        let x = float (chan a shift)
        let y = float (chan b shift)
        int (Math.Round(x + (y - x) * t))

    (f 16 <<< 16) ||| (f 8 <<< 8) ||| f 0

let to256 (c: int) =
    let r, g, b = chan c 16, chan c 8, chan c 0

    if abs (r - g) < 12 && abs (g - b) < 12 && abs (r - b) < 12 then
        let avg = (r + g + b) / 3

        if avg < 8 then 16
        elif avg > 238 then 231
        else 232 + min 23 ((avg - 8) / 10)
    else
        let q v =
            if v < 48 then 0
            elif v < 115 then 1
            else min 5 ((v - 35) / 40)

        16 + 36 * q r + 6 * q g + q b

let cpWidth (cp: int) =
    if cp < 32 || (cp >= 0x7f && cp < 0xa0) then
        0
    elif
        (cp >= 0x300 && cp <= 0x36f)
        || (cp >= 0x200b && cp <= 0x200f)
        || (cp >= 0xfe00 && cp <= 0xfe0f)
        || (cp >= 0x20d0 && cp <= 0x20ff)
    then
        0
    elif
        (cp >= 0x1100 && cp <= 0x115f)
        || (cp >= 0x2e80 && cp <= 0xa4cf && cp <> 0x303f)
        || (cp >= 0xac00 && cp <= 0xd7a3)
        || (cp >= 0xf900 && cp <= 0xfaff)
        || (cp >= 0xfe30 && cp <= 0xfe4f)
        || (cp >= 0xff00 && cp <= 0xff60)
        || (cp >= 0xffe0 && cp <= 0xffe6)
        || (cp >= 0x1f300 && cp <= 0x1f64f)
        || (cp >= 0x1f680 && cp <= 0x1f6ff)
        || (cp >= 0x1f900 && cp <= 0x1f9ff)
        || (cp >= 0x20000 && cp <= 0x3fffd)
    then
        2
    else
        1

// Terminals disagree on many widths past U+2000; after other glyphs the renderer repositions the cursor.
let private reliable (cp: int) =
    cp < 0x2000
    || (cp >= 0x2010 && cp <= 0x2027)
    || (cp >= 0x2190 && cp <= 0x21ff)
    || (cp >= 0x2500 && cp <= 0x25ff)
    || (cp >= 0x2800 && cp <= 0x28ff)

let private sgrTo (sb: StringBuilder) (trueColor: bool) (f: int) (b: int) (a: byte) =
    sb.Append("\u001b[0") |> ignore

    if (a &&& Attr.Bold) <> 0uy then
        sb.Append(";1") |> ignore

    if (a &&& Attr.Dim) <> 0uy then
        sb.Append(";2") |> ignore

    if (a &&& Attr.Italic) <> 0uy then
        sb.Append(";3") |> ignore

    if (a &&& Attr.Underline) <> 0uy then
        sb.Append(";4") |> ignore

    if (a &&& Attr.Reverse) <> 0uy then
        sb.Append(";7") |> ignore

    let color (c: int) (code: int) =
        if c >= 0 then
            if trueColor then
                sb
                    .Append(';')
                    .Append(code)
                    .Append(";2;")
                    .Append(chan c 16)
                    .Append(';')
                    .Append(chan c 8)
                    .Append(';')
                    .Append(chan c 0)
                |> ignore
            else
                sb.Append(';').Append(code).Append(";5;").Append(to256 c) |> ignore

    color f 38
    color b 48
    sb.Append('m') |> ignore

/// Double-buffered cell grid; Render emits only the cells that changed since the last frame.
type Screen(trueColor: bool) =
    let mutable w = 0
    let mutable h = 0
    let mutable ch: int[] = [||]
    let mutable fg: int[] = [||]
    let mutable bg: int[] = [||]
    let mutable at: byte[] = [||]
    let mutable pch: int[] = [||]
    let mutable pfg: int[] = [||]
    let mutable pbg: int[] = [||]
    let mutable pat: byte[] = [||]
    let mutable full = true
    let sb = StringBuilder(1 <<< 16)

    member _.Width = w
    member _.Height = h

    member _.Resize(nw: int, nh: int) =
        let nw = max 1 nw
        let nh = max 1 nh

        if nw <> w || nh <> h then
            w <- nw
            h <- nh
            let n = w * h
            ch <- Array.create n 32
            fg <- Array.create n NoColor
            bg <- Array.create n NoColor
            at <- Array.zeroCreate n
            pch <- Array.create n 32
            pfg <- Array.create n NoColor
            pbg <- Array.create n NoColor
            pat <- Array.zeroCreate n
            full <- true

    member _.Invalidate() = full <- true

    member _.Clear() =
        Array.Fill(ch, 32)
        Array.Fill(fg, NoColor)
        Array.Fill(bg, NoColor)
        Array.Fill(at, 0uy)

    member _.Set(x: int, y: int, cp: int, f: int, b: int, a: byte) =
        if x >= 0 && y >= 0 && x < w && y < h then
            let i = y * w + x
            ch[i] <- cp
            fg[i] <- f

            if b <> KeepBg then
                bg[i] <- b

            at[i] <- a

    /// Fades every cell drawn so far toward black by `t`, so an overlay drawn next stands out.
    member _.Dim(t: float) =
        for i in 0 .. ch.Length - 1 do
            if fg[i] >= 0 then
                fg[i] <- mix fg[i] 0 t

            if bg[i] >= 0 then
                bg[i] <- mix bg[i] 0 t

    member _.Fill(x: int, y: int, fw: int, fh: int, b: int) =
        for yy in max 0 y .. min (h - 1) (y + fh - 1) do
            for xx in max 0 x .. min (w - 1) (x + fw - 1) do
                let i = yy * w + xx
                ch[i] <- 32
                fg[i] <- NoColor
                bg[i] <- b
                at[i] <- 0uy

    /// Writes `s` from column x, clipped before maxX. Returns the column after the last cell written.
    member this.Text(x: int, y: int, maxX: int, s: string, f: int, b: int, a: byte) : int =
        let mutable cx = x
        let maxX = min maxX w

        if y >= 0 && y < h && not (isNull s) then
            let mutable i = 0

            while i < s.Length && cx < maxX do
                let cp =
                    if Char.IsHighSurrogate s[i] && i + 1 < s.Length && Char.IsLowSurrogate s[i + 1] then
                        let c = Char.ConvertToUtf32(s[i], s[i + 1])
                        i <- i + 2
                        c
                    else
                        let c = int s[i]
                        i <- i + 1
                        c

                match cpWidth cp with
                | 1 ->
                    this.Set(cx, y, cp, f, b, a)
                    cx <- cx + 1
                | 2 ->
                    if cx + 1 < maxX then
                        this.Set(cx, y, cp, f, b, a)
                        this.Set(cx + 1, y, 0, f, b, a)
                        cx <- cx + 2
                    else
                        cx <- maxX
                | _ -> ()

        cx

    member _.Render() : string =
        sb.Clear() |> ignore
        sb.Append("\u001b[?2026h") |> ignore

        if full then
            sb.Append("\u001b[0m\u001b[H\u001b[2J") |> ignore

        let mutable cf = Int32.MinValue
        let mutable cb = Int32.MinValue
        let mutable ca = 255uy
        let mutable cx = -1
        let mutable cy = -1

        for y in 0 .. h - 1 do
            for x in 0 .. w - 1 do
                let i = y * w + x
                let c = ch[i]

                if full || c <> pch[i] || fg[i] <> pfg[i] || bg[i] <> pbg[i] || at[i] <> pat[i] then
                    pch[i] <- c
                    pfg[i] <- fg[i]
                    pbg[i] <- bg[i]
                    pat[i] <- at[i]

                    if c <> 0 then
                        if cx <> x || cy <> y then
                            sb.Append("\u001b[").Append(y + 1).Append(';').Append(x + 1).Append('H')
                            |> ignore

                        if fg[i] <> cf || bg[i] <> cb || at[i] <> ca then
                            sgrTo sb trueColor fg[i] bg[i] at[i]
                            cf <- fg[i]
                            cb <- bg[i]
                            ca <- at[i]

                        if c < 0x10000 then
                            sb.Append(char c) |> ignore
                        else
                            sb.Append(Char.ConvertFromUtf32 c) |> ignore

                        cx <- (if reliable c && cpWidth c = 1 then x + 1 else -1)
                        cy <- y

        full <- false
        sb.Append("\u001b[0m\u001b[?2026l") |> ignore
        sb.ToString()

    /// The whole grid as text, one line per row, for non-interactive output.
    member _.Dump(ansi: bool) : string =
        let out = StringBuilder()

        for y in 0 .. h - 1 do
            let mutable cf = Int32.MinValue
            let mutable cb = Int32.MinValue
            let mutable ca = 255uy

            for x in 0 .. w - 1 do
                let i = y * w + x
                let c = ch[i]

                if c <> 0 then
                    if ansi && (fg[i] <> cf || bg[i] <> cb || at[i] <> ca) then
                        sgrTo out trueColor fg[i] bg[i] at[i]
                        cf <- fg[i]
                        cb <- bg[i]
                        ca <- at[i]

                    if c < 0x10000 then
                        out.Append(char c) |> ignore
                    else
                        out.Append(Char.ConvertFromUtf32 c) |> ignore

            if ansi then
                out.Append("\u001b[0m") |> ignore

            out.Append('\n') |> ignore

        out.ToString()

module Tty =
    let private out = lazy (Console.OpenStandardOutput())

    let write (s: string) =
        let bytes = Encoding.UTF8.GetBytes s
        out.Value.Write(bytes, 0, bytes.Length)
        out.Value.Flush()

    let enter () =
        write "\u001b[?1049h\u001b[?25l\u001b[?7l\u001b[H\u001b[2J"

    let leave () =
        write "\u001b[0m\u001b[?7h\u001b[?25h\u001b[?1049l"

    let size () =
        try
            let w = Console.WindowWidth
            let h = Console.WindowHeight
            if w > 0 && h > 0 then w, h else 120, 40
        with _ ->
            120, 40

    let detectTrueColor () =
        let env (n: string) =
            Environment.GetEnvironmentVariable n |> Option.ofObj |> Option.defaultValue ""

        let ct = (env "COLORTERM").ToLowerInvariant()
        let term = env "TERM"

        ct.Contains "truecolor"
        || ct.Contains "24bit"
        || List.contains (env "TERM_PROGRAM") [ "iTerm.app"; "WezTerm"; "ghostty"; "vscode"; "kitty"; "Hyper" ]
        || term.Contains "kitty"
        || term.Contains "ghostty"
        || term.EndsWith "-direct"
