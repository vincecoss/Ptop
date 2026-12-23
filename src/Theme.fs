module Ptop.Theme

open System
open Ptop.Terminal

/// 101 colors interpolated across `stops`, indexed by percentage.
let gradient (stops: string list) : int[] =
    let cs = stops |> List.map hex |> Array.ofList

    Array.init 101 (fun i ->
        let t = float i / 100.0

        if cs.Length = 1 then
            cs[0]
        else
            let seg = t * float (cs.Length - 1)
            let k = min (cs.Length - 2) (int seg)
            mix cs[k] cs[k + 1] (seg - float k))

let at (g: int[]) (v: float) =
    g[int (Math.Round(Util.clamp01 v * 100.0))]

let fg = hex "#cccccc"
let title = hex "#eeeeee"
let hi = hex "#b54040"
let selBg = hex "#6a2f2f"
let selBgDim = hex "#3d2626"
let selFg = hex "#eeeeee"
let inactive = hex "#505050"
let graphText = hex "#707070"
let meterBg = hex "#3a3a3a"
let divLine = hex "#303030"

let cpuBox = hex "#556d59"
let memBox = hex "#6c6c4b"
let netBox = hex "#5c588d"
let procBox = hex "#805252"
let detailBox = hex "#7a6a4f"
let logBox = hex "#4b6a73"
let focusBox = hex "#a4c4cc"
let popupBg = hex "#20242c"

let cpuGrad = gradient [ "#77ca9b"; "#cbc06c"; "#dc4c4c" ]
let usedGrad = gradient [ "#592b26"; "#d9626d"; "#ff4769" ]
let downGrad = gradient [ "#291f75"; "#4f43a3"; "#b0a9de" ]
let upGrad = gradient [ "#620665"; "#7d4180"; "#dcafde" ]
let procGrad = gradient [ "#80d0a3"; "#dcd179"; "#d45454" ]
let memLineGrad = gradient [ "#4e5da4"; "#74e6fc" ]

let down = hex "#b0a9de"
let up = hex "#dcafde"
let docker = hex "#4aa8e8"
let exLocal = hex "#80d0a3"
let exNetwork = hex "#e8a24a"
let exOpen = hex "#ef5b5b"
let err = hex "#e06c75"
let ok = hex "#80d0a3"
let note = hex "#8a8aa8"
let stderrFg = hex "#d7a3a3"
