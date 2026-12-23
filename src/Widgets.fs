module LazyPort.Widgets

open System
open System.Text
open LazyPort.Util
open LazyPort.Terminal

let trunc (n: int) (s: string) =
    if n <= 0 then ""
    elif s.Length <= n then s
    elif n = 1 then "…"
    else s.Substring(0, n - 1) + "…"

let truncLeft (n: int) (s: string) =
    if n <= 0 then ""
    elif s.Length <= n then s
    elif n = 1 then "…"
    else "…" + s.Substring(s.Length - n + 1)

let padR (n: int) (s: string) = (trunc n s).PadRight n
let padL (n: int) (s: string) = (trunc n s).PadLeft n

let box (s: Screen) (x: int) (y: int) (w: int) (h: int) (color: int) =
    if w >= 2 && h >= 2 then
        let r = x + w - 1
        let b = y + h - 1

        for i in x + 1 .. r - 1 do
            s.Set(i, y, 0x2500, color, KeepBg, Attr.Plain)
            s.Set(i, b, 0x2500, color, KeepBg, Attr.Plain)

        for j in y + 1 .. b - 1 do
            s.Set(x, j, 0x2502, color, KeepBg, Attr.Plain)
            s.Set(r, j, 0x2502, color, KeepBg, Attr.Plain)

        s.Set(x, y, 0x256D, color, KeepBg, Attr.Plain)
        s.Set(r, y, 0x256E, color, KeepBg, Attr.Plain)
        s.Set(x, b, 0x2570, color, KeepBg, Attr.Plain)
        s.Set(r, b, 0x256F, color, KeepBg, Attr.Plain)

/// A label set into a box border; `Key` is drawn in the hotkey color before `Text`.
type Seg =
    { Key: string
      Text: string
      Color: int }

let seg key text color =
    { Key = key
      Text = text
      Color = color }

/// Draws labels along a border row between x0 and x1, as ┐label┌ on top rows and ┘label└ on bottom rows.
/// Labels that do not fit are dropped. Returns the columns used.
let borderSegs (s: Screen) (y: int) (x0: int) (x1: int) (border: int) (top: bool) (rightAlign: bool) (segs: Seg list) =
    let openC, closeC = if top then 0x2510, 0x250C else 0x2518, 0x2514
    let avail = x1 - x0
    let mutable used = 0

    let fitted =
        [ for g in segs do
              let need = g.Key.Length + g.Text.Length + 3

              if used + need <= avail then
                  used <- used + need
                  yield g ]

    let mutable cx = if rightAlign then x1 - used else x0

    for g in fitted do
        cx <- cx + 1
        s.Set(cx, y, openC, border, KeepBg, Attr.Plain)
        cx <- cx + 1
        cx <- s.Text(cx, y, x1, g.Key, Theme.hi, KeepBg, Attr.Bold)
        cx <- s.Text(cx, y, x1, g.Text, g.Color, KeepBg, (if top then Attr.Bold else Attr.Plain))
        s.Set(cx, y, closeC, border, KeepBg, Attr.Plain)
        cx <- cx + 1

    used

let private leftBits = [| 0x01; 0x02; 0x04; 0x40 |]
let private rightBits = [| 0x08; 0x10; 0x20; 0x80 |]

let private dots (levels: int) (v: float) =
    if v < 0.0 then
        0
    else
        let d = int (Math.Round(clamp01 v * float levels))
        if d = 0 && v > 0.004 then 1 else d

/// Braille area graph, two samples per column, newest on the right. Values are 0..1; negative means no data.
/// Rows are colored by height; `invert` grows the graph down from the top edge.
let graph (s: Screen) (x: int) (y: int) (w: int) (h: int) (values: float[]) (grad: int[]) (invert: bool) =
    if w > 0 && h > 0 then
        let n = w * 2

        let vals =
            Array.init n (fun i ->
                let j = values.Length - n + i
                if j >= 0 then values[j] else -1.0)

        let levels = h * 4

        for col in 0 .. w - 1 do
            let dl = dots levels vals[2 * col]
            let dr = dots levels vals[2 * col + 1]

            for row in 0 .. h - 1 do
                let level = if invert then row else h - 1 - row
                let fl = max 0 (min 4 (dl - level * 4))
                let fr = max 0 (min 4 (dr - level * 4))
                let mutable bits = 0

                for k in 0 .. fl - 1 do
                    bits <- bits ||| (if invert then leftBits[k] else leftBits[3 - k])

                for k in 0 .. fr - 1 do
                    bits <- bits ||| (if invert then rightBits[k] else rightBits[3 - k])

                if bits <> 0 then
                    let c = Theme.at grad ((float level + 0.5) / float h)
                    s.Set(x + col, y + row, 0x2800 + bits, c, KeepBg, Attr.Plain)

/// One-row braille sparkline, each column colored by its own value.
let spark (s: Screen) (x: int) (y: int) (w: int) (values: float[]) (grad: int[]) =
    let n = w * 2

    let vals =
        Array.init n (fun i ->
            let j = values.Length - n + i
            if j >= 0 then values[j] else -1.0)

    for col in 0 .. w - 1 do
        let a = vals[2 * col]
        let b = vals[2 * col + 1]
        let dl = dots 4 a
        let dr = dots 4 b
        let mutable bits = 0

        for k in 0 .. dl - 1 do
            bits <- bits ||| leftBits[3 - k]

        for k in 0 .. dr - 1 do
            bits <- bits ||| rightBits[3 - k]

        if bits <> 0 then
            s.Set(x + col, y, 0x2800 + bits, Theme.at grad (max a b), KeepBg, Attr.Plain)
        else
            s.Set(x + col, y, 0x2800 + 0x40 + 0x80, Theme.meterBg, KeepBg, Attr.Plain)

let meter (s: Screen) (x: int) (y: int) (w: int) (v: float) (grad: int[]) =
    let filled = int (Math.Round(clamp01 v * float w))

    for i in 0 .. w - 1 do
        let c =
            if i < filled then
                Theme.at grad (float i / float (max 1 (w - 1)))
            else
                Theme.meterBg

        s.Set(x + i, y, int '■', c, KeepBg, Attr.Plain)

let private ansi16 =
    [| "#5c5c5c"
       "#e06c75"
       "#98c379"
       "#e5c07b"
       "#61afef"
       "#c678dd"
       "#56b6c2"
       "#d0d0d0"
       "#7f7f7f"
       "#ff7a85"
       "#b5e890"
       "#ffd88a"
       "#82c4ff"
       "#dc9cf0"
       "#7fdcec"
       "#ffffff" |]
    |> Array.map hex

let xterm256 (n: int) =
    if n < 16 then
        ansi16[max 0 n]
    elif n < 232 then
        let n = n - 16
        let lv = [| 0; 95; 135; 175; 215; 255 |]
        (lv[n / 36] <<< 16) ||| (lv[(n / 6) % 6] <<< 8) ||| lv[n % 6]
    else
        let g = 8 + (min 255 n - 232) * 10
        (g <<< 16) ||| (g <<< 8) ||| g

[<Struct>]
type Run = { Text: string; Fg: int; Attr: byte }

/// Splits a line into styled runs, honoring SGR foreground colors and attributes and dropping every other escape sequence.
let styledRuns (line: string) (defaultFg: int) : ResizeArray<Run> =
    let runs = ResizeArray()
    let sb = StringBuilder()
    let mutable fgc = defaultFg
    let mutable attr = Attr.Plain

    let flush () =
        if sb.Length > 0 then
            runs.Add
                { Text = sb.ToString()
                  Fg = fgc
                  Attr = attr }

            sb.Clear() |> ignore

    let n = line.Length
    let mutable i = 0

    while i < n do
        let c = line[i]

        if c = '\u001b' && i + 1 < n then
            match line[i + 1] with
            | '[' ->
                let mutable j = i + 2

                while j < n && not (line[j] >= '@' && line[j] <= '~') do
                    j <- j + 1

                if j < n && line[j] = 'm' then
                    flush ()
                    let ps = line.Substring(i + 2, j - i - 2).Split([| ';'; ':' |])

                    let num k =
                        if k < ps.Length then
                            (tryInt ps[k] |> Option.defaultValue 0)
                        else
                            0

                    let mutable k = 0

                    while k < ps.Length do
                        match num k with
                        | 0 ->
                            fgc <- defaultFg
                            attr <- Attr.Plain
                        | 1 -> attr <- attr ||| Attr.Bold
                        | 2 -> attr <- attr ||| Attr.Dim
                        | 3 -> attr <- attr ||| Attr.Italic
                        | 4 -> attr <- attr ||| Attr.Underline
                        | 22 -> attr <- attr &&& ~~~(Attr.Bold ||| Attr.Dim)
                        | 23 -> attr <- attr &&& ~~~Attr.Italic
                        | 24 -> attr <- attr &&& ~~~Attr.Underline
                        | 39 -> fgc <- defaultFg
                        | p when p >= 30 && p <= 37 -> fgc <- ansi16[p - 30]
                        | p when p >= 90 && p <= 97 -> fgc <- ansi16[p - 90 + 8]
                        | 38 when num (k + 1) = 5 ->
                            fgc <- xterm256 (num (k + 2))
                            k <- k + 2
                        | 38 when num (k + 1) = 2 ->
                            fgc <-
                                ((num (k + 2) &&& 0xff) <<< 16)
                                ||| ((num (k + 3) &&& 0xff) <<< 8)
                                ||| (num (k + 4) &&& 0xff)

                            k <- k + 4
                        | 48 when num (k + 1) = 5 -> k <- k + 2
                        | 48 when num (k + 1) = 2 -> k <- k + 4
                        | _ -> ()

                        k <- k + 1

                i <- j + 1
            | ']' ->
                let mutable j = i + 2

                while j < n
                      && line[j] <> '\a'
                      && not (line[j] = '\u001b' && j + 1 < n && line[j + 1] = '\\') do
                    j <- j + 1

                i <- (if j < n && line[j] = '\a' then j + 1 else j + 2)
            | _ -> i <- i + 2
        elif c < ' ' then
            i <- i + 1
        else
            sb.Append c |> ignore
            i <- i + 1

    flush ()
    runs

let runsLength (runs: ResizeArray<Run>) =
    let mutable n = 0

    for r in runs do
        n <- n + r.Text.Length

    n

/// Draws runs on one row starting at character offset `skip`, clipped before maxX.
let drawRuns (s: Screen) (x: int) (y: int) (maxX: int) (runs: ResizeArray<Run>) (skip: int) (override': int option) =
    let mutable cx = x
    let mutable toSkip = skip

    for r in runs do
        if cx < maxX then
            let text =
                if toSkip >= r.Text.Length then
                    toSkip <- toSkip - r.Text.Length
                    ""
                elif toSkip > 0 then
                    let t = r.Text.Substring toSkip
                    toSkip <- 0
                    t
                else
                    r.Text

            if text.Length > 0 then
                let f = defaultArg override' r.Fg
                cx <- s.Text(cx, y, maxX, text, f, KeepBg, r.Attr)
