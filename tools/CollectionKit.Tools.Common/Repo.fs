// Where the repository is, for tools that used to resolve paths next to their script (__file__):
// the first folder upwards from the working directory or from the program itself that holds a
// *.slnx file. The private workshop has CollectionKit.slnx; a public repository has its own .slnx.
module Repo

open System
open System.IO
open System.Text

let private hasSolution (dir: string) = Directory.EnumerateFiles(dir, "*.slnx").GetEnumerator().MoveNext()

let private upwards (start: string) : DirectoryInfo seq =
    let rec go (dir: DirectoryInfo | null) =
        seq {
            match dir with
            | null -> ()
            | d ->
                yield d
                yield! go d.Parent
        }
    go (DirectoryInfo start)

/// The repository root, or an error naming where the search started.
let root () : string =
    [ Environment.CurrentDirectory; AppContext.BaseDirectory ]
    |> Seq.collect upwards
    |> Seq.tryFind (fun d -> hasSolution d.FullName)
    |> function
        | Some d -> d.FullName
        | None -> failwithf "no repository (*.slnx) above %s or %s" Environment.CurrentDirectory AppContext.BaseDirectory

/// A path inside the repository, from forward-slash parts: Repo.path "demos/tijdbeeld".
let path (relative: string) : string = Path.Combine(root (), relative.Replace('/', Path.DirectorySeparatorChar))

/// UTF-8 without BOM on the console, as the tools have always written.
let useUtf8Console () =
    Console.OutputEncoding <- UTF8Encoding(false)
