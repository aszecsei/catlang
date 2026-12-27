/// Runs other programs.
module CatLang.Purr.Processes

open System.Diagnostics
open System.Text

/// Runs a program and gives its exit code, its output, and its messages. It gets no input. `prepare` can change how it starts.
let runWith (prepare: ProcessStartInfo -> unit) (file: string) (args: string list) (folder: string) =
    let start =
        ProcessStartInfo(
            file, args, WorkingDirectory = folder, UseShellExecute = false, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = UTF8Encoding false,
            StandardErrorEncoding = UTF8Encoding false)

    prepare start
    use p = Process.Start start
    p.StandardInput.Close()
    // Both are read at the same time, because the program would wait if one of them was full.
    let messages = p.StandardError.ReadToEndAsync()
    let output = p.StandardOutput.ReadToEnd()
    p.WaitForExit()
    p.ExitCode, output, messages.Result

let runAndRead file args folder = runWith ignore file args folder
