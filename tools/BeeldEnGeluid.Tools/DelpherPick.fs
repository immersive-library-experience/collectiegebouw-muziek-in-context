// Hand curation next to CollectionKit.Import.Delpher, for when its automatic choice is off the subject
// or its OCR is unreadable: look at the candidates of a query, and set chosen articles as the hits of an
// event key. Same SRU endpoint, same record shape and the same opening-sentence rule as the importer.
//
//     bg-tools delpher-pick list "<term + term>" <dd-MM-yyyy> <dd-MM-yyyy> [n]
//     bg-tools delpher-pick ocr <urn>
//     bg-tools delpher-pick pick <key> "<term + term>" <dd-MM-yyyy> <dd-MM-yyyy> <urn> [<urn> ...]
//
// `pick` replaces the hits of <key> in news-delpher-events.json by the named articles, which must be among
// the results of the given search (that is where date, headline and paper come from). The key has to exist
// in events-delpher.json (albumNrs and replaces are taken from it); write the search you used back into that
// query, with a "note", so the file says what was asked. An importer run with --force redoes every query
// and loses hand picks.
//
// Source folder: profiles/beeldengeluid/source, or --source <dir> as the first two arguments.
//
// The F# version of tools/delpher_pick.py, a subcommand of bg-tools:
//     dotnet run --project tools/BeeldEnGeluid.Tools -c Release -- delpher-pick [--source <dir>] <mode> [args]
//     tools/BeeldEnGeluid.Tools/bin/Release/net10.0/bg-tools delpher-pick [--source <dir>] <mode> [args]
// Every request waits 0.6 s first, sends the User-Agent below, gives up after 40 s and is never retried.
// An HTTP error (429 included) ends list and pick with exit code 1, and gives an empty line in ocr. Lengths
// and cuts count characters (code points) as the Python version did: a character outside the BMP counts
// once and is never cut in half.
module DelpherPick

open System
open System.Collections.Generic
open System.IO
open System.Net.Http
open System.Text
open System.Threading
open System.Xml.Linq
open PyJson

let usage =
    """usage: bg-tools delpher-pick list "<term + term>" <dd-MM-yyyy> <dd-MM-yyyy> [n]
       bg-tools delpher-pick ocr <urn>
       bg-tools delpher-pick pick <key> "<term + term>" <dd-MM-yyyy> <dd-MM-yyyy> <urn> [<urn> ...]
list shows the first n results of a search (30 unless given), ocr the opening sentence of an article, and pick
makes the named articles (among the first 50 results) the hits of <key> in news-delpher-events.json.
Source folder: profiles/beeldengeluid/source, or --source <dir> as the first two arguments."""

/// profiles/beeldengeluid/source of the repository (Repo.root: the first folder with a *.slnx above the
/// working folder or the program); only pick needs it.
let defaultSource () = Repo.path "profiles/beeldengeluid/source"
let sru = "http://jsru.kb.nl/sru/sru?version=1.2&operation=searchRetrieve&x-collection=DDD_artikel&recordSchema=ddd"

// ---- text, counted in characters ------------------------------------------------------------

/// The number of characters in s.
let length (s: string) = s.EnumerateRunes() |> Seq.length

/// The first n characters of s.
let left (n: int) (s: string) = s.EnumerateRunes() |> Seq.truncate n |> Seq.map string |> String.concat ""

/// The first n characters of s, padded with spaces to n (Python's f"{s[:n]:n}").
let column (n: int) (s: string) = let cut = left n s in cut + String(' ', n - length cut)

/// The position (in characters) of the first ". " at or after character position start, or -1.
let findStop (s: string) (start: int) =
    match s.IndexOf(". ", (left start s).Length, StringComparison.Ordinal) with
    | -1 -> -1
    | i -> length (s.Substring(0, i))

/// print(): UTF-8, and every line ends in \r\n on Windows, also a line break inside the text.
let print (text: string) = Console.Out.Write(text.Replace("\n", Environment.NewLine) + Environment.NewLine)

// ---- the KB ------------------------------------------------------------------------------------

// as urllib did: at most 10 redirects, no cookies
let http = new HttpClient(new HttpClientHandler(MaxAutomaticRedirections = 10, UseCookies = false))
http.Timeout <- TimeSpan.FromSeconds 40.0
http.DefaultRequestHeaders.UserAgent.ParseAdd "CollectionKit-demo/1.0 (collection disclosure prototype)"

/// The page at url as text; an HTTP error status throws.
let get (url: string) =
    Thread.Sleep 600 // be polite to the KB endpoint, like the importer
    let text = Encoding.UTF8.GetString(http.GetByteArrayAsync(url).GetAwaiter().GetResult())
    if text.StartsWith(char 0xFEFF) then text.Substring 1 else text // a byte order mark, which XDocument refuses

let parseXml (text: string) = XDocument.Parse(text, LoadOptions.PreserveWhitespace).Root

/// The text of an element up to its first child element, comments skipped (ElementTree's .text).
let textOf (e: XElement) =
    e.Nodes()
    |> Seq.takeWhile (fun node -> not (node :? XElement))
    |> Seq.choose (function :? XText as t -> Some t.Value | _ -> None)
    |> String.concat ""

/// cql as a URL query value: every byte escaped except letters, digits, '-', '_', '.', '~' and '/'.
let quote (cql: string) = Uri.EscapeDataString(cql).Replace("%2F", "/")

/// s up to the first separator (all of s when there is none).
let before (separator: string) (s: string) = s.Split(separator, 2)[0]

/// The paper's name without the cataloguing tail ("De Telegraaf : nieuws- en advertentieblad").
let tidy (paper: string) =
    let name = (paper |> before " : " |> before " / ").Trim().TrimEnd('.', ',')
    if name = "" then paper else name

/// The article's link: its identifier without the ":ocr" that asks for the text.
let articleLink (ident: string) =
    if ident.EndsWith(":ocr", StringComparison.Ordinal) then ident.Remove(ident.Length - 4) else ident

type Record = { Date: string; Headline: string; Paper: string; Url: string }

/// (total, records) for the terms (joined by ' + ', each a phrase) within the date window, articles only.
let search (query: string) (from: string) (until: string) (n: int) =
    let terms = query.Split(" + ") |> Array.map (fun t -> t.Trim()) |> Array.filter (fun t -> t <> "")
    let phrases = terms |> Array.map (fun t -> "(\"" + t.Replace("\"", "") + "\")")
    let cql = String.Join(" AND ", phrases) + $" AND (date within \"{from} {until}\") AND (type=artikel)"
    let root = parseXml (get $"{sru}&maximumRecords=%d{n}&query={quote cql}")
    let elements = root.DescendantsAndSelf() |> List.ofSeq
    let named (suffix: string) (e: XElement) = e.Name.LocalName.EndsWith(suffix, StringComparison.Ordinal)
    let total =
        match elements |> List.tryFind (named "numberOfRecords") with
        | Some e -> int64 (textOf e)
        | None -> 0L
    let seen = HashSet<string>()
    let records =
        [ for record in elements |> List.filter (named "recordData") do
              // a field is the first element of that name in the record
              let fields = Dictionary<string, string>()
              for e in record.DescendantsAndSelf() do
                  fields.TryAdd(e.Name.LocalName, (textOf e).Trim()) |> ignore
              let field name = match fields.TryGetValue name with | true, value -> value | _ -> ""
              let title, date, ident = field "title", field "date", field "identifier"
              let paper = [ field "papertitle"; field "publisher"; "onbekende krant" ] |> List.find (fun p -> p <> "")
              if title <> "" && date <> "" && ident <> "" && seen.Add title then
                  { Date = (before " " date).Replace('/', '-')
                    Headline = title
                    Paper = tidy paper
                    Url = articleLink ident } ]
    total, records

/// The share of characters that belong in running text; OCR of mastheads and datelines is symbol soup.
let proseRatio (text: string) =
    let isProse (c: Rune) = Rune.IsLetter c || (c.IsAscii && " ,.;:'\"-()".Contains(char c.Value))
    float (text.EnumerateRunes() |> Seq.filter isProse |> Seq.length) / float (length text)

/// The opening sentence(s) the importer would put on the card (OpeningSentence in Program.cs), or "".
let opening (url: string) =
    let paragraphs =
        try
            (parseXml (get (url + ":ocr"))).DescendantsAndSelf(XName.Get "p") |> Seq.map textOf |> List.ofSeq
        with _ ->
            []
    let readable (p: string) = length p >= 80 && proseRatio p >= 0.86
    match paragraphs |> List.map (fun p -> p.Trim()) |> List.tryFind readable with
    | None -> ""
    | Some para ->
        let cleaned = para.TrimStart(".*•'\"„-— ".ToCharArray())
        let first = findStop cleaned 0
        let snippet =
            if first > 30 then
                let second = findStop cleaned (first + 2)
                left ((if first < second && second < 200 then second else first) + 1) cleaned
            else
                cleaned
        if length snippet > 220 then (left 219 snippet).TrimEnd() + "…" else snippet

let resolver (urn: string) =
    if urn.StartsWith("http", StringComparison.Ordinal) then urn else "http://resolver.kb.nl/resolve?urn=" + urn

/// The article's identifier at the end of a resolver link.
let urnOf (url: string) = Array.last (url.Split("urn="))

// ---- the modes ---------------------------------------------------------------------------------

let listResults (query: string) (from: string) (until: string) (n: int) =
    let total, records = search query from until n
    print $"## {query} [{from} .. {until}]: %d{total} treffers"
    for r in records do
        print $"  {r.Date} {column 24 r.Paper} | {left 90 r.Headline} | {urnOf r.Url}"

let pick (source: string) (key: string) (query: string) (from: string) (until: string) (urns: string list) =
    let events = loadFile (Path.Combine(source, "events-delpher.json")) |> asList
    let q =
        match events |> List.tryFind (fun q -> getMember "key" q = Str key) with
        | Some q -> q
        | None -> failwith $"{key} is not a key in events-delpher.json"
    let _, records = search query from until 50
    let byUrn = records |> List.map (fun r -> urnOf r.Url, r) |> Map.ofList
    let path = Path.Combine(source, "news-delpher-events.json")
    let others = loadFile path |> asList |> List.filter (fun h -> getMember "Key" h <> Str key)
    // albumNrs and replaces of the query, [] when missing or null
    let listOf name = match tryMember name q with | None | Some Null -> Arr [] | Some value -> value
    let picked =
        [ for urn in urns do
              let r =
                  match Map.tryFind urn byUrn with
                  | Some r -> r
                  | None -> failwith $"{urn} is not among the first 50 results of that search"
              let snippet = opening r.Url
              if snippet = "" then
                  failwith $"{urn}: no readable opening sentence, and a card without one retires nothing"
              print $"{key}: {r.Date} {r.Paper} | {left 80 r.Headline}\n   > {snippet}"
              Obj [ "Key", Str key; "AlbumNrs", listOf "albumNrs"; "Replaces", listOf "replaces"
                    "Date", Str r.Date; "Headline", Str r.Headline; "Paper", Str r.Paper
                    "Url", Str r.Url; "Snippet", Str snippet ] ]
    let hits = (others @ picked) |> List.sortBy (fun h -> asString (getMember "Date" h))
    writeFile path { indented 2 with EnsureAscii = false } (Arr hits)

let private runMode (args: string list) =
    let source, args =
        match args with
        | "--source" :: dir :: rest -> Some dir, rest
        | _ -> None, args
    match args with
    | "list" :: query :: from :: until :: rest ->
        listResults query from until (match rest with n :: _ -> int n | [] -> 30)
        0
    | "ocr" :: urn :: _ ->
        print (opening (resolver urn))
        0
    | "pick" :: key :: query :: from :: until :: urns ->
        pick (source |> Option.defaultWith defaultSource) key query from until urns
        0
    | ("--help" | "-h") :: _ ->
        Console.Out.WriteLine(usage.ReplaceLineEndings())
        0
    | _ ->
        Console.Error.WriteLine(usage.ReplaceLineEndings())
        1

/// The subcommand delpher-pick. An error ends it with one line on stderr and exit code 1.
let run (args: string list) : int =
    try
        runMode args
    with
    | Failure message ->
        eprintfn "%s" message
        1
    | e ->
        eprintfn "%s: %s" (e.GetType().Name) (e.Message.ReplaceLineEndings " ")
        1
