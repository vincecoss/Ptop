module LazyPort.Exec

open System
open System.Diagnostics
open System.IO
open System.Text
open System.Threading
open System.Threading.Tasks

let private extraDirs =
    [ "/usr/local/bin"
      "/opt/homebrew/bin"
      "/usr/bin"
      "/bin"
      "/usr/sbin"
      "/sbin"
      "/Applications/Docker.app/Contents/Resources/bin"
      Path.Combine(Util.homeDir, ".orbstack/bin")
      Path.Combine(Util.homeDir, ".docker/bin")
      Path.Combine(Util.homeDir, ".rd/bin")
      Path.Combine(Util.homeDir, ".local/bin") ]

let which (name: string) : string option =
    let path =
        Environment.GetEnvironmentVariable "PATH"
        |> Option.ofObj
        |> Option.defaultValue ""

    Seq.append (path.Split(':', StringSplitOptions.RemoveEmptyEntries)) extraDirs
    |> Seq.map (fun d -> Path.Combine(d, name))
    |> Seq.tryFind File.Exists

type RunResult = { Code: int; Out: string; Err: string }

let private makePsi (file: string) (args: string seq) =
    let psi = ProcessStartInfo(file)
    psi.UseShellExecute <- false
    psi.RedirectStandardOutput <- true
    psi.RedirectStandardError <- true
    // Children must never read from the terminal the TUI owns, or they would steal keystrokes.
    psi.RedirectStandardInput <- true
    psi.CreateNoWindow <- true
    psi.StandardOutputEncoding <- Encoding.UTF8
    psi.StandardErrorEncoding <- Encoding.UTF8

    for a in args do
        psi.ArgumentList.Add a

    psi.Environment.Remove "LC_ALL" |> ignore
    psi.Environment["LC_NUMERIC"] <- "C"
    psi

let private killQuietly (p: Process) =
    try
        p.Kill true
    with _ ->
        ()

let private childEnv () =
    let vars = Environment.GetEnvironmentVariables()

    [ for k in vars.Keys do
          let key = string k

          if key <> "LC_ALL" && key <> "LC_NUMERIC" then
              yield sprintf "%s=%s" key (string vars[k])

      yield "LC_NUMERIC=C" ]

/// Process.Start on macOS forks the whole runtime (~20 ms of CPU per call); posix_spawn costs a fraction.
module private MacSpawn =
    open System.Runtime.InteropServices
    open Microsoft.Win32.SafeHandles

    [<Literal>]
    let private Lib = "libSystem.dylib"

    [<DllImport(Lib)>]
    extern int pipe(int[] fds)

    [<DllImport(Lib)>]
    extern int close(int fd)

    [<DllImport(Lib)>]
    extern int posix_spawn_file_actions_init(nativeint& actions)

    [<DllImport(Lib)>]
    extern int posix_spawn_file_actions_adddup2(nativeint& actions, int fd, int newfd)

    [<DllImport(Lib)>]
    extern int posix_spawn_file_actions_addopen(nativeint& actions, int fd, string path, int oflag, uint16 mode)

    [<DllImport(Lib)>]
    extern int posix_spawn_file_actions_destroy(nativeint& actions)

    [<DllImport(Lib)>]
    extern int posix_spawnattr_init(nativeint& attr)

    [<DllImport(Lib)>]
    extern int posix_spawnattr_setflags(nativeint& attr, int16 flags)

    [<DllImport(Lib)>]
    extern int posix_spawnattr_setsigdefault(nativeint& attr, uint32& sigs)

    [<DllImport(Lib)>]
    extern int posix_spawnattr_setsigmask(nativeint& attr, uint32& sigs)

    [<DllImport(Lib)>]
    extern int posix_spawnattr_destroy(nativeint& attr)

    [<DllImport(Lib)>]
    extern int posix_spawn(
        int& pid,
        string path,
        nativeint& actions,
        nativeint& attr,
        nativeint[] argv,
        nativeint[] envp
    )

    [<DllImport(Lib, SetLastError = true)>]
    extern int waitpid(int pid, int& status, int options)

    [<DllImport(Lib)>]
    extern int kill(int pid, int signal)

    let private SETSIGDEF = 0x0004s
    let private SETSIGMASK = 0x0008s
    let private CLOEXEC_DEFAULT = 0x4000s

    // The runtime ignores SIGPIPE and friends; children get the defaults back.
    let private defaultSignals =
        [ 1; 2; 3; 13; 15; 18; 20; 21; 22 ]
        |> List.fold (fun acc s -> acc ||| (1u <<< (s - 1))) 0u

    let private env =
        lazy
            (let ptrs = childEnv () |> List.map Marshal.StringToCoTaskMemUTF8
             Array.append (Array.ofList ptrs) [| 0n |])

    let private reader (fd: int) =
        new StreamReader(new FileStream(new SafeFileHandle(nativeint fd, true), FileAccess.Read, 1), Encoding.UTF8)

    let private reap (pid: int) =
        let mutable status = 0
        let mutable r = waitpid (pid, &status, 0)

        while r = -1 && Marshal.GetLastPInvokeError() = 4 do
            r <- waitpid (pid, &status, 0)

        if r = pid && (status &&& 0x7f) = 0 then
            (status >>> 8) &&& 0xff
        else
            -1

    let run (timeoutMs: int) (file: string) (args: string list) : Task<RunResult option> =
        let outFds = Array.zeroCreate<int> 2
        let errFds = Array.zeroCreate<int> 2

        if pipe outFds <> 0 then
            Task.FromResult None
        elif pipe errFds <> 0 then
            close outFds[0] |> ignore
            close outFds[1] |> ignore
            Task.FromResult None
        else
            let mutable actions = 0n
            let mutable attr = 0n
            posix_spawn_file_actions_init &actions |> ignore
            posix_spawn_file_actions_addopen (&actions, 0, "/dev/null", 0, 0us) |> ignore
            posix_spawn_file_actions_adddup2 (&actions, outFds[1], 1) |> ignore
            posix_spawn_file_actions_adddup2 (&actions, errFds[1], 2) |> ignore
            posix_spawnattr_init &attr |> ignore

            posix_spawnattr_setflags (&attr, SETSIGDEF ||| SETSIGMASK ||| CLOEXEC_DEFAULT)
            |> ignore

            let mutable sigs = defaultSignals
            let mutable none = 0u
            posix_spawnattr_setsigdefault (&attr, &sigs) |> ignore
            posix_spawnattr_setsigmask (&attr, &none) |> ignore
            let argv = (file :: args) |> List.map Marshal.StringToCoTaskMemUTF8
            let argvArr = Array.append (Array.ofList argv) [| 0n |]
            let mutable pid = 0
            let rc = posix_spawn (&pid, file, &actions, &attr, argvArr, env.Value)
            argv |> List.iter Marshal.FreeCoTaskMem
            posix_spawn_file_actions_destroy &actions |> ignore
            posix_spawnattr_destroy &attr |> ignore
            close outFds[1] |> ignore
            close errFds[1] |> ignore

            if rc <> 0 then
                close outFds[0] |> ignore
                close errFds[0] |> ignore
                Task.FromResult None
            else
                task {
                    use out = reader outFds[0]
                    use err = reader errFds[0]
                    let timedOut = ref false

                    use _timer =
                        new Timer(
                            (fun _ ->
                                timedOut.Value <- true
                                kill (pid, 9) |> ignore),
                            null,
                            timeoutMs,
                            Timeout.Infinite
                        )

                    let outT = out.ReadToEndAsync()
                    let errT = err.ReadToEndAsync()
                    let! o = outT
                    let! e = errT
                    let! code = Task.Run(fun () -> reap pid)

                    return
                        if timedOut.Value then
                            None
                        else
                            Some { Code = code; Out = o; Err = e }
                }

let private runProcess (timeoutMs: int) (file: string) (args: string list) : Task<RunResult option> =
    task {
        try
            use p = new Process(StartInfo = makePsi file args)

            if not (p.Start()) then
                return None
            else
                p.StandardInput.Close()
                let outT = p.StandardOutput.ReadToEndAsync()
                let errT = p.StandardError.ReadToEndAsync()
                use cts = new CancellationTokenSource(timeoutMs)

                try
                    do! p.WaitForExitAsync(cts.Token)
                    let! o = outT
                    let! e = errT
                    return Some { Code = p.ExitCode; Out = o; Err = e }
                with :? OperationCanceledException ->
                    killQuietly p
                    return None
        with _ ->
            return None
    }

/// Runs a command to completion. None when it cannot start or exceeds the timeout.
let run (timeoutMs: int) (file: string) (args: string list) : Task<RunResult option> =
    if Util.isMac then
        try
            MacSpawn.run timeoutMs file args
        with _ ->
            Task.FromResult None
    else
        runProcess timeoutMs file args

let private pumpLines (reader: StreamReader) (emit: string -> unit) : Task =
    task {
        let buf = Array.zeroCreate<char> 8192
        let sb = StringBuilder()
        let mutable go = true

        while go do
            let! n = reader.ReadAsync(buf, 0, buf.Length)

            if n <= 0 then
                go <- false

                if sb.Length > 0 then
                    emit (sb.ToString())
            else
                for i in 0 .. n - 1 do
                    let c = buf[i]

                    if c = '\n' || sb.Length >= 16384 then
                        emit (sb.ToString())
                        sb.Clear() |> ignore

                    if c <> '\n' then
                        sb.Append c |> ignore
    }

/// A long-running child whose stdout and stderr lines are pushed to `onLine` (the flag marks stderr).
type Streamer(file: string, args: string list, onLine: string -> bool -> unit, onExit: int -> unit) =
    let mutable proc: Process = null
    let mutable disposed = false

    member _.Start() =
        try
            let p = new Process(StartInfo = makePsi file args)

            if p.Start() then
                proc <- p
                p.StandardInput.Close()

                let emit isErr line =
                    if not disposed then
                        try
                            onLine line isErr
                        with _ ->
                            ()

                let t1 = pumpLines p.StandardOutput (emit false)
                let t2 = pumpLines p.StandardError (emit true)

                Task
                    .WhenAll(t1, t2)
                    .ContinueWith(fun (_: Task) ->
                        let code =
                            try
                                p.WaitForExit 2000 |> ignore
                                p.ExitCode
                            with _ ->
                                -1

                        if not disposed then
                            onExit code)
                |> ignore

                true
            else
                false
        with _ ->
            false

    interface IDisposable with
        member _.Dispose() =
            disposed <- true

            if not (isNull proc) then
                try
                    if not proc.HasExited then
                        proc.Kill true
                with _ ->
                    ()

                try
                    proc.Dispose()
                with _ ->
                    ()
