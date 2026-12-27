/// Downloads repositories with `git`. All packages of a user share the downloads.
module CatLang.Purr.Downloads

open System
open System.Collections.Generic
open System.ComponentModel
open System.IO
open System.Security.Cryptography
open System.Text
open System.Threading
open CatLang.Purr.Toml

type Version =
    | Tag of string
    | Branch of string
    /// It can be the start of a commit.
    | Commit of string

/// The version in a message.
let describe version =
    match version with
    | Tag name -> name
    | Branch name -> $"branch {name}"
    | Commit id -> $"commit {id.Substring(0, min 7 id.Length)}"

let shortCommit (id: string) = id.Substring(0, 7)
let isCommit (text: string) = text.Length >= 4 && text.Length <= 64 && text |> Seq.forall Char.IsAsciiHexDigitLower
let isFullCommit (text: string) = isCommit text && (text.Length = 40 || text.Length = 64)

/// The folder for downloads. It is not the one of the compiler, which a new installation replaces.
let private home =
    let variable name = match Environment.GetEnvironmentVariable name with null | "" -> None | text -> Some text

    match variable "PURR_DOWNLOADS" with
    | Some folder -> Path.GetFullPath folder
    | None when OperatingSystem.IsWindows() ->
        Path.Combine(Environment.GetFolderPath Environment.SpecialFolder.LocalApplicationData, "purr")
    | None ->
        let cache =
            variable "XDG_CACHE_HOME"
            |> Option.defaultWith (fun () -> Path.Combine(Environment.GetFolderPath Environment.SpecialFolder.UserProfile, ".cache"))

        Path.Combine(cache, "purr")

/// The same address in different forms.
let normalAddress (address: string) =
    let address = address.TrimEnd '/'
    if address.EndsWith ".git" then address.Substring(0, address.Length - 4).TrimEnd '/' else address

/// A name for the folder of a repository, which a person can recognize.
let private folderName (address: string) =
    let address = normalAddress address
    let last = address.Substring(address.LastIndexOfAny [| '/'; '\\'; ':' |] + 1)
    let safe = last |> String.map (fun c -> if Char.IsAsciiLetterOrDigit c || c = '-' || c = '_' then c else '_')
    let hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes address))
    $"{safe}-{hash.Substring(0, 12)}"

/// Runs `git`, and gives its output or its messages.
let private git (folder: string) (args: string list) : Result<string, string> =
    let settings =
        [ // The files are the same on every computer.
          "core.autocrlf=false"
          "core.longpaths=true"
          "advice.detachedHead=false"
          // A commit in use must not disappear when nothing refers to it any more.
          "gc.auto=0"
          // An address could start any program with it.
          "protocol.ext.allow=never" ]

    let prepare (start: Diagnostics.ProcessStartInfo) =
        // Git sets these for programs that it starts, such as hooks, and they would point to another repository.
        for name in [ "GIT_DIR"; "GIT_WORK_TREE"; "GIT_INDEX_FILE"; "GIT_PREFIX"; "GIT_OBJECT_DIRECTORY"; "GIT_COMMON_DIR" ] do
            start.Environment.Remove name |> ignore

    try
        match Processes.runWith prepare "git" ((settings |> List.collect (fun s -> [ "-c"; s ])) @ args) folder with
        | 0, output, _ -> Ok(output.Trim())
        | _, _, messages -> Error(messages.Trim())
    with :? Win32Exception ->
        problem "dependencies from repositories need `git`, which was not found: https://git-scm.com"

let private must (address: string) result =
    match result with
    | Ok(output: string) -> output
    | Error messages -> problem $"could not download {address}:\n{messages}"

/// Deletes a folder of Git, which contains files that cannot be changed.
let private deleteFolder (folder: string) =
    if Directory.Exists folder then
        for file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories) do
            let attributes = File.GetAttributes file
            if attributes.HasFlag FileAttributes.ReadOnly then File.SetAttributes(file, attributes &&& ~~~FileAttributes.ReadOnly)
        Directory.Delete(folder, true)

/// Waits until no other `purr` uses a repository.
let private exclusively (name: string) (action: unit -> 'a) : 'a =
    Directory.CreateDirectory home |> ignore
    let path = Path.Combine(home, name + ".lock")

    let rec opened () =
        try
            new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)
        with :? IOException when File.Exists path ->
            Thread.Sleep 100
            opened ()

    use _ = opened ()
    action ()

/// `purr describe` changes nothing, so it cannot use the network. The text says what is missing.
let mutable mayDownload = true

let private missing (what: string) : 'a = problem $"{what}. `purr build` downloads it"

/// The repositories that are already up to date.
let private fetched = HashSet<string>()

/// The copy of a repository, with all branches and tags. It is up to date if `isNew`.
let private copyOf (address: string) isNew =
    let folder = Path.Combine(home, "repositories", folderName address)

    if not (Directory.Exists(Path.Combine(folder, "refs"))) then
        Directory.CreateDirectory folder |> ignore
        git folder [ "init"; "--quiet"; "--bare" ] |> must address |> ignore
        // A checkout asks for a commit that no branch has to contain.
        git folder [ "config"; "uploadpack.allowAnySHA1InWant"; "true" ] |> must address |> ignore

    if isNew && fetched.Add folder then
        eprintfn $"downloading {address}"
        git folder [ "fetch"; "--quiet"; "--prune"; "--no-tags"; "--"; address
                     "+refs/heads/*:refs/heads/*"; "+refs/tags/*:refs/tags/*"; "+HEAD:refs/purr/default" ]
        |> must address |> ignore

    folder

let private commitOf folder (name: string) =
    match git folder [ "rev-parse"; "--verify"; "--quiet"; "--end-of-options"; $"{name}^{{commit}}" ] with
    | Ok id -> Some id
    | Error _ -> None

/// Whether the copy of a repository has a commit now. A server can have commits that no branch contains any more.
let private getCommit (address: string) (id: string) =
    let folder = copyOf address false

    if (commitOf folder id).IsSome then folder
    else
        let folder = copyOf address true

        if (commitOf folder id).IsNone then
            match git folder [ "fetch"; "--quiet"; "--no-tags"; "--"; address; id ] with
            | Ok _ -> ()
            | Error messages -> problem $"the repository {address} has no commit {id}:\n{messages}"

        folder

/// The newest commit of a version, or of the default branch. It is missing if the repository has no such version.
let find (address: string) (version: Version option) : string option =
    if not mayDownload then missing $"the version of {address} is not recorded yet"

    exclusively (folderName address) (fun () ->
        match version with
        | Some(Commit id) when isFullCommit id -> Some id
        | _ ->

        let folder = copyOf address true

        match version with
        | None -> commitOf folder "refs/purr/default"
        | Some(Tag name) -> commitOf folder $"refs/tags/{name}"
        | Some(Branch name) -> commitOf folder $"refs/heads/{name}"
        | Some(Commit id) -> commitOf folder id)

/// The folder with the files of a commit, which nobody changes.
let checkout (address: string) (commit: string) : string =
    let name = folderName address
    let folder = Path.Combine(home, "packages", name, commit)

    if not (Directory.Exists folder) then
        if not mayDownload then missing $"{address} is not downloaded yet"

        exclusively name (fun () ->
            if not (Directory.Exists folder) then
                let copy = getCommit address commit
                // The folder gets its name when it is complete.
                let part = folder + ".part"
                deleteFolder part
                Directory.CreateDirectory part |> ignore
                let run args = git part args |> must address |> ignore
                run [ "init"; "--quiet" ]
                // The addresses of submodules can be relative to this one.
                run [ "remote"; "add"; "origin"; address ]
                run [ "fetch"; "--quiet"; "--no-tags"; "--depth"; "1"; "--"; Uri(copy).AbsoluteUri; commit ]
                run [ "checkout"; "--quiet"; "--detach"; commit ]
                if File.Exists(Path.Combine(part, ".gitmodules")) then run [ "submodule"; "--quiet"; "update"; "--init"; "--recursive" ]
                // The files are not a repository to work in.
                for file in Directory.GetFiles(part, ".git", SearchOption.AllDirectories) do File.Delete file
                deleteFolder (Path.Combine(part, ".git"))
                Directory.Move(part, folder))

    folder
