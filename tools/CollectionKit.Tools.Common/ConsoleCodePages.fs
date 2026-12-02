// The console's code pages, given back at the end. Repo.useUtf8Console sets Console.OutputEncoding, and on Windows
// that switches the console window itself to UTF-8 (SetConsoleOutputCP 65001) for the rest of the window's life.
// Python and dotnet fsi left the window as they found it, so every tool program calls restoreAtExit first thing.
module ConsoleCodePages

open System
open System.Runtime.InteropServices

module private Native =
    [<DllImport("kernel32.dll")>]
    extern uint32 GetConsoleCP()

    [<DllImport("kernel32.dll")>]
    extern uint32 GetConsoleOutputCP()

    [<DllImport("kernel32.dll")>]
    extern bool SetConsoleCP(uint32 codePage)

    [<DllImport("kernel32.dll")>]
    extern bool SetConsoleOutputCP(uint32 codePage)

/// Kept for the life of the process: a registration that is collected stops listening.
let private signals = ResizeArray<PosixSignalRegistration>()

/// Puts the code pages of now back when the process ends: at exit, and at a Ctrl+C or Ctrl+Break that the program
/// does not take (that one ends the process without exit). The newest handler of a signal runs first, so call this
/// before a subcommand registers its own: then it sees whether the signal was taken. Nothing to do without a console.
let restoreAtExit () =
    let input, output =
        if OperatingSystem.IsWindows() then Native.GetConsoleCP(), Native.GetConsoleOutputCP() else 0u, 0u
    if input <> 0u && output <> 0u then
        let restore () =
            if Native.GetConsoleCP() <> input then Native.SetConsoleCP input |> ignore
            if Native.GetConsoleOutputCP() <> output then Native.SetConsoleOutputCP output |> ignore
        AppDomain.CurrentDomain.ProcessExit.Add(fun _ -> restore ())
        try
            for signal in [ PosixSignal.SIGINT; PosixSignal.SIGQUIT ] do
                signals.Add(PosixSignalRegistration.Create(signal, fun context -> if not context.Cancel then restore ()))
        with _ -> () // then only at exit
