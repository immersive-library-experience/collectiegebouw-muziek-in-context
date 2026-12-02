// Does a bundle keep its promises about identity? (docs/stabiele-ids.md)
//
//     bg-tools check-bundle-ids profiles/beeldengeluid/data
//
// Checks: every id unique; ids of the expected shape per kind (albums album:mb:|mw:|dc:|x:, Delpher news
// krant:kb:<urn>); no id that carries a bundle position; every link target present; every mediaFile on
// disk; manifest.itemsHash equals the hash of the ordered ids and td/items.tsv carries the same hash on
// every row (schema 1.1); curated.json names only ids that exist; and it counts what is still on an
// editorial key or a search URL. Exit code 1 when a hard check fails, so it can sit in a build script.
//
// Usage: bg-tools check-bundle-ids <bundle folder>
// (bg-tools is tools/BeeldEnGeluid.Tools/bin/Release/net10.0/bg-tools.exe; without building it first:
//  dotnet run --project tools/BeeldEnGeluid.Tools -c Release -- check-bundle-ids <bundle folder>)
// F# version of tools/check_bundle_ids.py with the same report and exit codes. What it reads (id, kind, url,
// mediaFile, links[].targetId, manifest.itemsHash, curated.json entries) is text as in CollectionItem.cs;
// null counts as absent, and any other JSON type stops the check with a message and exit code 1.
module CheckBundleIds

open System
open System.Globalization
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.RegularExpressions
open PyJson

let usage = "usage: bg-tools check-bundle-ids <bundle folder>   (e.g. profiles/beeldengeluid/data)"

// The id shapes. In .NET as in Python's re, \d is any decimal digit and $ also matches before a final "\n".
let albumId = Regex @"^album:(mb:[0-9a-f-]{36}|mw:[A-Z]{2,3}[A-Z0-9]*\d+|dc:[mr]\d+|x:[a-z0-9-]+)$"
let kbId = Regex @"^krant:kb:[A-Za-z0-9]+:\d+:mpeg21:a\d+$"
let editorialId = Regex @"^(movement|news|albumnews):\d{4}:[\p{L}\p{N}]+$" // slug: letters and digits, accents included
let numberAtEnd = Regex @":\d+$"

let startsWith (prefix: string) (s: string) = s.StartsWith(prefix, StringComparison.Ordinal)
let endsWith (suffix: string) (s: string) = s.EndsWith(suffix, StringComparison.Ordinal)

/// A string as Python's repr() shows it, which is how the report has always printed ids and kinds: in
/// quotes, with the quote, backslashes, control characters and other invisible characters escaped.
let repr (s: string) =
    let quote = if s.Contains '\'' && not (s.Contains '"') then '"' else '\''
    let visible (r: Rune) =
        match Rune.GetUnicodeCategory r with
        | UnicodeCategory.Control | UnicodeCategory.Format | UnicodeCategory.Surrogate | UnicodeCategory.PrivateUse
        | UnicodeCategory.OtherNotAssigned | UnicodeCategory.LineSeparator | UnicodeCategory.ParagraphSeparator -> false
        | UnicodeCategory.SpaceSeparator -> r.Value = int ' '
        | _ -> true
    let escape (r: Rune) =
        match r.Value with
        | 9 -> @"\t"
        | 10 -> @"\n"
        | 13 -> @"\r"
        | c when c = int quote || c = int '\\' -> "\\" + r.ToString()
        | _ when visible r -> r.ToString()
        | c when c < 0x100 -> $"\\x{c:x2}"
        | c when c < 0x10000 -> $"\\u{c:x4}"
        | c -> $"\\U{c:x8}"
    let body = s.EnumerateRunes() |> Seq.map escape |> String.concat ""
    $"{quote}{body}{quote}"

/// ['a', 'b'] and {'a': 1}, as Python prints a list and a dict.
let reprList (xs: string list) = "[" + String.concat ", " (List.map repr xs) + "]"
let reprCounts (counts: (string * int) list) = "{" + String.concat ", " [ for k, n in counts -> $"{repr k}: {n}" ] + "}"

/// Reads a file of the bundle; an error in its content names the file.
let readFile (file: string) (parse: string -> 'a) =
    try parse file with
    | JSONDecodeError message -> failwith $"{file}: {message}"
    | :? DecoderFallbackException as e -> failwith $"{file}: {e.Message}"

/// The value under key in a JSON object, None when it is null or absent.
let field (where: string) (key: string) (json: Json) =
    match json with
    | Obj _ -> tryMember key json |> Option.filter (fun v -> v <> Null)
    | _ -> failwith $"{where} is geen object"

let text where key json =
    match field where key json with
    | Some (Str s) -> Some s
    | Some _ -> failwith $"{where}: {key} is geen tekst"
    | None -> None

let required where key json =
    text where key json |> Option.defaultWith (fun () -> failwith $"{where}: {key} ontbreekt")

type Item = { Id: string; Kind: string; Url: string; MediaFile: string; Links: string list }

let readItem (index: int) (json: Json) =
    let where = $"items.json, item {index + 1}"
    let links =
        match field where "links" json with
        | Some (Arr links) -> links |> List.map (required $"{where}, links" "targetId")
        | Some _ -> failwith $"{where}: links is geen lijst"
        | None -> []
    { Id = required where "id" json
      Kind = required where "kind" json
      Url = text where "url" json |> Option.defaultValue ""
      MediaFile = text where "mediaFile" json |> Option.defaultValue ""
      Links = links }

/// The problems of one item, in the order the original reports them.
let itemProblems (mediaFolder: string) (known: Set<string>) (item: Item) = [
    let id = item.Id
    if item.Kind = "album" then
        if not (albumId.IsMatch id) then $"album-id niet van de vorm album:mb|mw|dc|x: {id}"
    elif item.Kind = "news" && startsWith "http://resolver.kb.nl" item.Url then
        if not (kbId.IsMatch id) then $"Delpher-item zonder KB-urn als id: {id}"
    elif (item.Kind = "news" || item.Kind = "movement") && not (kbId.IsMatch id || editorialId.IsMatch id) then
        $"onverwachte id-vorm: {id}"
    if numberAtEnd.IsMatch id && (startsWith "delpher:" id || startsWith "delpherevent:" id) then
        $"positie in de id: {id}"
    for target in item.Links do
        if not (known.Contains target) then $"{id} verwijst naar onbekend item {target}"
    if item.MediaFile <> "" && not (Path.Exists(Path.Combine(mediaFolder, item.MediaFile))) then
        $"{id}: mediaFile {item.MediaFile} ontbreekt"
]

/// td/items.tsv, the table TouchDesigner reads: the hash of this items.json on every row, the same ids in
/// the same order, and decimal points in the layout columns.
let tsvProblems (file: string) (hash: string) (ids: string list) = [
    let lines = readFile file (fun f -> File.ReadAllLines(f, UTF8Encoding(false, true))) |> List.ofArray
    let header = (List.tryHead lines |> Option.defaultWith (fun () -> failwith $"{file} is leeg")).Split '\t'
    if not (Array.contains "bundle" header) then
        "td/items.tsv heeft geen kolom bundle"
    else
        let column name =
            match Array.IndexOf(header, name) with -1 -> failwith $"{file} heeft geen kolom {name}" | k -> k
        let bundleCol, idCol = column "bundle", column "id"
        let rows = lines.Tail |> List.filter (fun line -> line <> "") |> List.map _.Split('\t')
        let cell (row: string[]) k = if k < row.Length then row[k] else failwith $"{file}: een rij is te kort"
        if rows.Length <> ids.Length then
            $"td/items.tsv heeft {rows.Length} rijen, items.json {ids.Length}"
        elif rows |> List.exists (fun r -> cell r bundleCol <> hash) || [ for r in rows -> cell r idCol ] <> ids then
            "td/items.tsv hoort niet bij deze items.json (hash of id-volgorde wijkt af)"
        let layoutCols = [ for k, name in Array.indexed header do if endsWith "_x" name || endsWith "_y" name then k ]
        if rows |> List.exists (fun r -> layoutCols |> List.exists (fun k -> (cell r k).Contains ',')) then
            "td/items.tsv: decimale komma in de layoutkolommen"
]

/// curated.json holds item ids since schema 1.1, indices before.
let curatedProblems (file: string) (known: Set<string>) = [
    match readFile file loadFile with
    | Arr (Int _ :: _) -> "curated.json bevat nog indices (schema 1.0); bouw de bundel opnieuw"
    | Arr entries ->
        let ids = entries |> List.map (function Str s -> s | _ -> failwith $"{file}: een id is geen tekst")
        let missing = ids |> List.filter (known.Contains >> not)
        if not missing.IsEmpty then $"curated.json noemt onbekende ids: {reprList (List.truncate 5 missing)}"
    | _ -> failwith $"{file} is geen lijst"
]

let check (bundle: string) =
    let file (name: string) = Path.Combine(bundle, name)
    let itemsFile, tsvFile = file "items.json", Path.Combine(bundle, "td", "items.tsv")
    let items =
        match readFile itemsFile loadFile with
        | Arr items -> List.mapi readItem items
        | _ -> failwith $"{itemsFile} is geen lijst"
    let ids = items |> List.map _.Id
    let known = set ids
    let hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(String.concat "\n" ids)))[..31]
    let problems = [
        let duplicates = ids |> List.countBy id |> List.filter (fun (_, n) -> n > 1) |> List.map fst
        if not duplicates.IsEmpty then $"dubbele ids: {reprList (List.truncate 5 duplicates)}"
        for item in items do
            yield! itemProblems (file "media") known item
        // schema 1.1: the manifest and the TSV must belong to THIS items.json, not merely have as many rows
        let stated = readFile (file "manifest.json") loadFile |> text "manifest.json" "itemsHash"
        if stated <> Some hash then
            let shown = defaultArg stated "(leeg)"
            $"manifest.itemsHash {shown} is niet de hash van items.json ({hash})"
        if Path.Exists tsvFile then yield! tsvProblems tsvFile hash ids
        if Path.Exists(file "curated.json") then yield! curatedProblems (file "curated.json") known
    ]
    let albums = items |> List.filter (fun item -> item.Kind = "album")
    let shapes = albums |> List.filter (fun a -> albumId.IsMatch a.Id) |> List.countBy (fun a -> a.Id.Split(':')[1])
    let searchUrls = albums |> List.filter (fun a -> a.Url.Contains "Search?search=") |> List.length
    let noCover = albums |> List.filter (fun a -> a.MediaFile = "") |> List.map _.Id
    printfn "%d items: %s" items.Length (reprCounts (List.countBy _.Kind items))
    printfn "album-sleutels: %s; albums met zoek-URL: %d; albums zonder hoes: %d %s"
        (reprCounts shapes) searchUrls noCover.Length (reprList (List.truncate 6 noCover))
    for problem in List.truncate 20 problems do
        printfn "FOUT: %s" problem
    if problems.Length > 20 then printfn "... en %d meer" (problems.Length - 20)
    printfn "%s" (if problems.IsEmpty then "OK" else $"{problems.Length} problemen")
    if problems.IsEmpty then 0 else 1

let run (args: string list) : int =
    Repo.useUtf8Console ()
    match args with
    | [] ->
        eprintfn "%s" usage
        1
    | first :: _ when first = "--help" || first = "-h" ->
        printfn "%s" usage
        0
    | bundle :: _ ->
        try check bundle with e ->
            eprintfn "check_bundle_ids: %s" e.Message
            1
