module Ptop.State

open System
open Ptop.Sockets
open Ptop.Collector

type SortKey =
    | ByPort
    | ByProcess
    | ByCpu
    | ByMem
    | ByConns
    | ByTraffic

let sortName =
    function
    | ByPort -> "port"
    | ByProcess -> "process"
    | ByCpu -> "cpu"
    | ByMem -> "mem"
    | ByConns -> "conns"
    | ByTraffic -> "traffic"

let nextSort =
    function
    | ByPort -> ByProcess
    | ByProcess -> ByCpu
    | ByCpu -> ByMem
    | ByMem -> ByConns
    | ByConns -> ByTraffic
    | ByTraffic -> ByPort

type Focus =
    | FocusList
    | FocusLogs

type Overlay =
    | NoOverlay
    | Help
    | Info
    | Confirm of question: string * action: (unit -> unit)

type Flash =
    { Text: string
      IsError: bool
      At: DateTime }

type UiState() =
    member val Selected = 0 with get, set
    member val SelectedKey = "" with get, set
    member val ListScroll = 0 with get, set
    member val ListRows = 10 with get, set
    member val Filter = "" with get, set
    member val Editing = false with get, set
    member val Sort = ByPort with get, set
    member val Reverse = false with get, set
    member val ShowUdp = false with get, set
    member val Focus = FocusList with get, set
    member val LogScroll = 0 with get, set
    member val LogRows = 10 with get, set
    member val LogWrap = true with get, set
    member val ZoomLogs = false with get, set
    member val Overlay = NoOverlay with get, set
    /// Where a confirmation returns once answered.
    member val Behind = NoOverlay with get, set
    member val InfoScroll = 0 with get, set
    member val InfoTab = 0 with get, set
    member val Flash: Flash option = None with get, set
    member val Visible: Listener[] = [||] with get, set
    member val Extra: (int * Processes.PExtra) option = None with get, set
    member val Inspect: (string * Docker.CInspect) option = None with get, set
    member val Probes: Map<string, string> = Map.empty with get, set
    member val Logs: Logs.LogSession option = None with get, set

    member this.Selection =
        if this.Selected >= 0 && this.Selected < this.Visible.Length then
            Some this.Visible[this.Selected]
        else
            None

    member this.Ask(question: string, action: unit -> unit) =
        this.Behind <- this.Overlay
        this.Overlay <- Confirm(question, action)

    member this.Say(text: string, ?isError: bool) =
        this.Flash <-
            Some
                { Text = text
                  IsError = defaultArg isError false
                  At = DateTime.Now }

let computeVisible (ui: UiState) (snap: Snapshot) =
    let terms =
        ui.Filter.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries)

    let matches (l: Listener) =
        terms.Length = 0
        || (let hay =
                String
                    .Join(
                        " ",
                        [ string l.Port
                          l.Name
                          l.Cmd
                          l.User
                          l.Cwd
                          l.Service
                          string l.Pid
                          String.Join(" ", l.Addrs)
                          (if l.Tunnels.IsEmpty then "" else "tunnel")
                          String.Join(" ", l.Tunnels |> List.map (fun t -> t.Tool + " " + t.Url))
                          (match l.Container with
                           | Some c -> c.Name + " " + c.Image + " docker"
                           | None -> "") ]
                    )
                    .ToLowerInvariant()

            terms |> Array.forall hay.Contains)

    let list =
        snap.Listeners
        |> List.filter (fun l -> (ui.ShowUdp || l.Proto = Tcp) && matches l)

    let sorted =
        match ui.Sort with
        | ByPort -> list |> List.sortBy (fun l -> l.Port, l.Proto, l.Pid)
        | ByProcess -> list |> List.sortBy (fun l -> l.Name.ToLowerInvariant(), l.Port)
        | ByCpu -> list |> List.sortBy (fun l -> -l.Cpu, l.Port)
        | ByMem -> list |> List.sortBy (fun l -> -l.Mem, l.Port)
        | ByConns -> list |> List.sortBy (fun l -> -l.Conns, l.Port)
        | ByTraffic ->
            list
            |> List.sortBy (fun l -> -(l.RxRate + l.TxRate), -(l.RxTotal + l.TxTotal), l.Port)

    (if ui.Reverse then List.rev sorted else sorted) |> Array.ofList

/// Keeps the cursor on the same listener across refreshes, falling back to the same row index.
let syncSelection (ui: UiState) =
    let vis = ui.Visible

    if vis.Length = 0 then
        ui.Selected <- 0
        ui.SelectedKey <- ""
    else
        match Array.tryFindIndex (fun (l: Listener) -> l.Key = ui.SelectedKey) vis with
        | Some i -> ui.Selected <- i
        | None ->
            ui.Selected <- Util.clampi 0 (vis.Length - 1) ui.Selected
            ui.SelectedKey <- vis[ui.Selected].Key

let focusedContainer (ui: UiState) =
    ui.Selection
    |> Option.bind (fun l -> l.Container)
    |> Option.map (fun c -> c.Id)
    |> Option.defaultValue ""
