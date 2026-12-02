// Shared helpers of the album-key tools musicbrainz-keys, discogs-keys and muziekweb-keys (the F# versions
// of tools/*_keys.py, where discogs_keys.py and muziekweb_keys.py imported norm, ratio, read_tsv, write_tsv
// and FILES from musicbrainz_keys.py): the console and the command line, the album sources, how titles and
// names are compared, the review TSV, HTTP and patching a source.
//
// Usage: no subcommand of its own; the modules MusicbrainzKeys, DiscogsKeys and MuziekwebKeys open it.
module AlbumKeys

open System
open System.Collections.Generic
open System.Globalization
open System.IO
open System.Net.Http
open System.Text
open System.Text.RegularExpressions
open PyJson

// ---- console and errors

/// print(text): UTF-8, every \n as the platform's newline (Python's text mode).
let say (text: string) =
    Console.Out.Write((text + "\n").Replace("\n", Environment.NewLine))

/// A key tool as bg-tools runs it: how it is called ("bg-tools musicbrainz-keys") and its source file, whose
/// '//' lines at the top are its help (the file is embedded in the program for that).
type Tool = { Prog: string; Source: string }

/// Ends a tool's run with this exit code, once its message is out (the help: 0, a wrong command line: 2).
exception Exit of int

/// Runs a tool's main with its arguments. An error ends the run with one line on stderr and exit code 1.
let runTool (tool: Tool) (main: string list -> unit) (args: string list) : int =
    try
        main args
        0
    with
    | Exit code -> code
    | e ->
        eprintfn "%s: %s" tool.Prog e.Message
        1

// ---- the command line

/// A tool's command line: the source folder, --review ("" when not given) and the switches given.
type Args =
    { Source: string
      Review: string
      Switches: string list }

    member this.Has(switch: string) = List.contains switch this.Switches

/// The help text: the '//' lines at the top of the tool's source file.
let private header (tool: Tool) =
    use source = typeof<Tool>.Assembly.GetManifestResourceStream tool.Source
    use reader = new StreamReader(source)
    reader.ReadToEnd().ReplaceLineEndings("\n").Split('\n')
    |> Seq.takeWhile (fun line -> line.StartsWith("//", StringComparison.Ordinal))
    |> Seq.map (fun line -> line.Substring(min line.Length 3))
    |> String.concat "\n"

/// The command line as argparse read it: options before or after the source, "--review PATH" or
/// "--review=PATH", any unambiguous start of an option ("--rev"), -h or --help for the help.
/// options are ("--apply", help) and ("--review REVIEW", help). A mistake prints the usage and
/// ends the run with exit code 2, as argparse did.
let parseArgs (tool: Tool) (options: (string * string) list) (argv: string list) : Args =
    let names = "--help" :: [ for option, _ in options -> Array.head (option.Split ' ') ]
    let usage =
        let shown = [ for option, _ in options -> $"[{option}]" ]
        $"usage: {tool.Prog} [--help] source " + String.Join(" ", shown)
    let fail (message: string) : 'a =
        eprintfn "%s\n%s: error: %s" usage tool.Prog message
        raise (Exit 2)
    let help () : 'a =
        say (usage + "\n\n" + header tool + "\n\noptions:")
        let width = options |> List.map (fst >> String.length) |> List.max
        for option, text in options do
            say (("  " + option.PadRight width + "  " + text).TrimEnd())
        raise (Exit 0)
    let resolve (name: string) =
        if List.contains name names then Some name
        else
            match names |> List.filter (fun n -> n.StartsWith(name, StringComparison.Ordinal)) with
            | [ one ] -> Some one
            | [] -> None
            | many -> fail ($"ambiguous option: {name} could match " + String.Join(", ", many))
    let rec read (args: string list) (parsed: Args) (unknown: string list) =
        match args with
        | [] -> parsed, List.rev unknown
        | "-h" :: _ -> help ()
        | arg :: rest when arg.StartsWith("--", StringComparison.Ordinal) && arg.Length > 2 ->
            let name, value =
                match arg.IndexOf '=' with
                | -1 -> arg, None
                | i -> arg.Substring(0, i), Some(arg.Substring(i + 1))
            match resolve name, value, rest with
            | None, _, _ -> read rest parsed (arg :: unknown)
            | Some "--help", _, _ -> help ()
            | Some "--review", Some path, _ -> read rest { parsed with Review = path } unknown
            | Some "--review", None, path :: rest when not (path.StartsWith '-') -> read rest { parsed with Review = path } unknown
            | Some "--review", None, _ -> fail "argument --review: expected one argument"
            | Some option, Some v, _ -> fail $"argument {option}: ignored explicit argument '{v}'"
            | Some option, None, _ -> read rest { parsed with Switches = option :: parsed.Switches } unknown
        | arg :: rest when arg.StartsWith '-' && arg <> "-" -> read rest parsed (arg :: unknown)
        | arg :: rest when parsed.Source = null -> read rest { parsed with Source = arg } unknown
        | arg :: rest -> read rest parsed (arg :: unknown)
    match read argv { Source = null; Review = ""; Switches = [] } [] with
    | parsed, _ when isNull parsed.Source -> fail "the following arguments are required: source"
    | _, unknown when not unknown.IsEmpty -> fail ("unrecognized arguments: " + String.Join(" ", unknown))
    | parsed, _ -> parsed

/// The review file: --review, or the file of that name in the source folder.
let reviewFile (args: Args) (name: string) =
    if args.Review <> "" then args.Review else Path.Combine(args.Source, name)

/// A path as the tools print it, with the platform's separator (pathlib on Windows wrote \).
let shown (path: string) =
    path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)

// ---- files and the album sources

let private utf8 = UTF8Encoding(false, true)

/// A file's text as Python's read_text(encoding="utf-8") gives it: strict UTF-8, \r\n and \r as \n.
/// Opened shared, as Python opens it, so a file that Excel or an editor holds can still be read.
let readText (path: string) =
    use file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite ||| FileShare.Delete)
    use reader = new StreamReader(file, utf8, false)
    reader.ReadToEnd().Replace("\r\n", "\n").Replace('\r', '\n')

/// Writes text as UTF-8, as it is.
let writeRaw (path: string) (text: string) =
    let bytes = utf8.GetBytes text
    use file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite ||| FileShare.Delete)
    file.Write(bytes, 0, bytes.Length)

/// Path.write_text(text, encoding="utf-8"): every \n as the platform's newline.
let writeText (path: string) (text: string) =
    writeRaw path (text.Replace("\n", Environment.NewLine))

/// The album sources in a source folder: albums.json keeps one album per line, albums-nl.json one
/// field per line.
let FILES = [ "albums.json"; "albums-nl.json" ]

/// Every album in the source folder's album files, with the name of its file.
let albumsIn (source: string) : (string * Json) list =
    [ for name in FILES do
        let path = Path.Combine(source, name)
        if Path.Exists path then
            for album in asList (parse (readText path)) -> name, album ]

/// A JSON value as Python's str() and the csv module write it; null as "".
let text (value: Json) =
    match value with
    | Str s -> s
    | Null -> ""
    | Bool b -> if b then "True" else "False"
    | other -> dumps pythonDefaults other

/// o.get(name) for an object, None for anything else.
let memberOf (name: string) (o: Json) =
    match o with
    | Obj _ -> tryMember name o
    | _ -> None

/// o.get(name, "") as text.
let textOf (name: string) (o: Json) =
    memberOf name o |> Option.map text |> Option.defaultValue ""

/// o.get(name, []) as a list.
let listOf (name: string) (o: Json) =
    match memberOf name o with
    | Some (Arr items) -> items
    | _ -> []

/// Whether Python takes the value as true: not null, false, 0, "" or empty.
let truthy (value: Json) =
    match value with
    | Null -> false
    | Bool b -> b
    | Int n -> not n.IsZero
    | Float f -> f <> 0.0
    | Str s -> s <> ""
    | Arr items -> not items.IsEmpty
    | Obj pairs -> not pairs.IsEmpty

/// album[name]; an album without it stops the run.
let need (name: string) (album: Json) =
    match memberOf name album with
    | Some value -> value
    | None -> failwithf "an album in the source has no \"%s\"" name

/// album[name] as text.
let field (name: string) (album: Json) = text (need name album)

/// The album's number: its "nr", else its "id".
let nrOf (album: Json) =
    match memberOf "nr" album |> Option.orElse (memberOf "id" album) with
    | Some value -> text value
    | None -> failwith "an album in the source has neither \"nr\" nor \"id\""

/// (album.get(name) or "").strip(): an id, "" when there is none.
let idOf (name: string) (album: Json) = (textOf name album).Trim()

/// int(s): a whole number, white space around it allowed.
let toInt (s: string) =
    Int32.Parse(s, NumberStyles.Integer, CultureInfo.InvariantCulture)

/// int(year) for a year as a source or review has it: 1959, 1959.0 or "1959".
let yearNumber (year: Json) =
    match year with
    | Int n -> int n
    | Float f -> int f
    | other -> toInt (text other)

/// s.isdigit() for ASCII: not empty, digits only.
let isDigits (s: string) = s <> "" && String.forall Char.IsAsciiDigit s

/// The work in a title such as "Vivaldi: The Four Seasons": what follows the first ':'.
let afterColon (title: string) = title.Substring(title.IndexOf ':' + 1).Trim()

// ---- comparing titles and names

/// norm(s): NFKD, the ASCII part in lower case, '&' read as "and", every run of other characters
/// one space.
let norm (s: string) =
    let ascii = s.Normalize(NormalizationForm.FormKD) |> String.filter (fun c -> c < '\u0080')
    Regex.Replace(ascii.ToLowerInvariant().Replace("&", "and"), "[^a-z0-9]+", " ").Trim()

/// difflib.SequenceMatcher(None, a, b).ratio(): twice the matched characters over the total
/// length. The matches are the longest common block, then the longest blocks left and right of
/// it, and so on; of equally long blocks the first one found counts.
let similarity (a: string) (b: string) : float =
    // where each character occurs in b; in a b of 200 characters or more a character that fills
    // more than 1% of it starts no block (difflib's autojunk)
    let positions =
        b
        |> Seq.indexed
        |> Seq.groupBy snd
        |> Seq.map (fun (c, places) -> c, places |> Seq.map fst |> Array.ofSeq)
        |> Seq.filter (fun (_, places) -> b.Length < 200 || places.Length <= b.Length / 100 + 1)
        |> dict
    let longest alo ahi blo bhi =
        let mutable besti, bestj, bestk = alo, blo, 0
        // ending[j]: the length of the block that ends at the previous character of a and b[j]
        let mutable ending = Dictionary<int, int>()
        for i in alo .. ahi - 1 do
            let next = Dictionary<int, int>()
            match positions.TryGetValue a[i] with
            | true, places ->
                for j in places do
                    if j >= blo && j < bhi then
                        let k = (match ending.TryGetValue(j - 1) with | true, n -> n | _ -> 0) + 1
                        next[j] <- k
                        if k > bestk then
                            besti <- i - k + 1
                            bestj <- j - k + 1
                            bestk <- k
            | _ -> ()
            ending <- next
        // grow the block over equal characters that could not start one
        while besti > alo && bestj > blo && a[besti - 1] = b[bestj - 1] do
            besti <- besti - 1
            bestj <- bestj - 1
            bestk <- bestk + 1
        while besti + bestk < ahi && bestj + bestk < bhi && a[besti + bestk] = b[bestj + bestk] do
            bestk <- bestk + 1
        besti, bestj, bestk
    let rec matched alo ahi blo bhi =
        let i, j, k = longest alo ahi blo bhi
        if k = 0 then 0
        else
            k
            + (if alo < i && blo < j then matched alo i blo j else 0)
            + (if i + k < ahi && j + k < bhi then matched (i + k) ahi (j + k) bhi else 0)
    let total = a.Length + b.Length
    if total = 0 then 1.0 else 2.0 * float (matched 0 a.Length 0 b.Length) / float total

/// ratio(a, b): how alike two titles or names are after norm, from 0 to 1.
let ratio (a: string) (b: string) = similarity (norm a) (norm b)

/// slug(s): norm(s) with '-' between the words.
let slug (s: string) =
    Regex.Replace(norm s, "[^a-z0-9]+", "-").Trim('-')

/// f"{x:.2f}"
let fixed2 (x: float) = x.ToString("F2", CultureInfo.InvariantCulture)

/// The search of all key tools: the first candidate that the judge passes ("ok"), looking no
/// further than needed; else the first candidate seen ("twijfel"); None when nothing came.
/// searches are run in turn; judge gives (verdict, reason).
let firstMatch (judge: 'c -> string * string) (searches: (unit -> 'c list) list) =
    let rec next searches first =
        match searches with
        | [] -> first
        | search :: rest ->
            let judged = [ for c in search () -> let verdict, reason = judge c in verdict, reason, c ]
            match judged |> List.tryFind (fun (verdict, _, _) -> verdict = "ok") with
            | Some found -> Some found
            | None -> next rest (first |> Option.orElse (List.tryHead judged))
    next searches None

// ---- the review file

/// A row of a review file: its cells by column, in column order (Python's dict).
type Row = OrderedDictionary<string, string>

let row (cells: (string * string) list) =
    let r = Row()
    for name, value in cells do
        r[name] <- value
    r

/// r["ok"].strip().lower() == "ja"
let isJa (r: Row) = r["ok"].Trim().ToLowerInvariant() = "ja"

/// The lines of tab-separated text, split into cells as csv's excel dialect reads them: a cell in
/// quotes may hold tabs, line breaks and doubled quotes. An empty line gives an empty list.
let private records (text: string) : string list list =
    let lines = ResizeArray<string list>()
    let cells = ResizeArray<string>()
    let cell = StringBuilder()
    let mutable quoted, started, i = false, false, 0
    let endCell () =
        cells.Add(cell.ToString())
        cell.Clear() |> ignore
    let endLine () =
        if started then endCell ()
        lines.Add(List.ofSeq cells)
        cells.Clear()
        started <- false
    while i < text.Length do
        let c = text[i]
        if quoted then
            if c = '"' && i + 1 < text.Length && text[i + 1] = '"' then
                cell.Append c |> ignore
                i <- i + 1
            elif c = '"' then quoted <- false
            else cell.Append c |> ignore
        elif c = '\n' then endLine ()
        elif c = '\t' then endCell ()
        elif c = '"' && cell.Length = 0 then quoted <- true
        else cell.Append c |> ignore
        if c <> '\n' then started <- true
        i <- i + 1
    if started then endLine ()
    List.ofSeq lines

/// read_tsv: the rows of a review file under the names in its first line (csv.DictReader); empty
/// lines are skipped, cells missing at the end of a line read as "", cells beyond the header are
/// left out.
let readTsv (path: string) : Row list =
    match records (readText path) with
    | [] -> []
    | header :: lines ->
        [ for cells in lines do
            if not cells.IsEmpty then
                let padded = cells @ List.replicate (max 0 (header.Length - cells.Length)) ""
                row (List.zip header (List.truncate header.Length padded)) ]

/// write_tsv: the columns of the first row as header, then every row; a cell with a tab, quote
/// or line break in quotes, every line ending in \r\n (csv's excel dialect, where a line of one
/// empty cell is "" so that it does not read as an empty line).
let writeTsv (rows: Row list) (path: string) =
    match rows with
    | [] -> failwith "no albums: there is nothing to write in the review file"
    | first :: _ ->
        let columns = List.ofSeq first.Keys
        let quote (cell: string) =
            if cell.IndexOfAny [| '\t'; '"'; '\r'; '\n' |] < 0 then cell
            else "\"" + cell.Replace("\"", "\"\"") + "\""
        let line (cells: string list) =
            (if cells = [ "" ] then "\"\"" else String.Join("\t", List.map quote cells)) + "\r\n"
        let cellsOf (r: Row) = [ for c in columns -> if r.ContainsKey c then r[c] else "" ]
        writeRaw path (line columns + String.concat "" (List.map (cellsOf >> line) rows))

/// repr(s) as Python prints a plain string: in single quotes, or in double quotes when it holds
/// a ' and no ".
let repr (s: string) =
    let quote = if s.Contains '\'' && not (s.Contains '"') then '"' else '\''
    let escape (c: char) =
        match c with
        | '\\' -> "\\\\"
        | '\n' -> "\\n"
        | '\r' -> "\\r"
        | '\t' -> "\\t"
        | c when c = quote -> "\\" + string c
        | c when c < ' ' || c = '\u007f' -> $"\\x{int c:x2}"
        | c -> string c
    string quote + String.collect escape s + string quote

/// A dict of counts as Python prints it: {'gevonden': 3, 'geen': 1}.
let pyDict (counts: (string * int) list) =
    "{" + String.Join(", ", [ for key, n in counts -> $"{repr key}: {n}" ]) + "}"

/// How often each status occurs, in the order they first occur.
let tally (statuses: string list) =
    pyDict [ for s in List.distinct statuses -> s, statuses |> List.filter ((=) s) |> List.length ]

/// The rows of a check: those already in the review (finished), then a row for every album that
/// is not among them by file and nr. lookUp makes the row and prints its line, starting with the
/// album's place ("[3/281]"), or gives None for an album that could not be looked up: that album
/// stays out of the review, so that a later run looks it up again. save gets the rows after every
/// album that has one, so a run that stops halfway keeps what it had.
let checkEach (finished: Row list) (save: Row list -> unit) (fileAndNr: 'a -> string * string) (lookUp: string -> 'a -> Row option) (albums: 'a list) =
    let rows = ResizeArray finished
    let seen = HashSet [ for r in finished -> r["file"], r["nr"] ]
    albums
    |> List.iteri (fun i album ->
        if not (seen.Contains(fileAndNr album)) then
            match lookUp $"[{i + 1}/{albums.Length}]" album with
            | Some r ->
                rows.Add r
                save (List.ofSeq rows)
            | None -> ())
    List.ofSeq rows

/// checkEach for a lookUp that has a row for every album.
let checkAll (finished: Row list) (save: Row list -> unit) (fileAndNr: 'a -> string * string) (lookUp: string -> 'a -> Row) (albums: 'a list) =
    checkEach finished save fileAndNr (fun place album -> Some(lookUp place album)) albums

/// The last lines of a check: the statuses, and where the review is.
let report (rows: Row list) (review: string) =
    say ("\nuitkomst: " + tally [ for r in rows -> r["status"] ])
    say $"review: {shown review}  (kolom ok = ja wordt toegepast met --apply)"

// ---- HTTP

/// The outcome of one GET: the body of a 2xx answer, another status (urllib's HTTPError), or no
/// answer at all (no connection, a timeout, ...).
type Reply =
    | Body of status: int * bytes: byte[]
    | Status of int
    | Failed of string

let private client = new HttpClient(Timeout = TimeSpan.FromSeconds 30.0)

/// One GET with these headers, on a connection of its own ("Connection: close", as urllib).
let httpGet (url: string) (headers: (string * string) list) : Reply =
    try
        use request = new HttpRequestMessage(HttpMethod.Get, url)
        for name, value in headers do
            request.Headers.TryAddWithoutValidation(name, value) |> ignore
        request.Headers.ConnectionClose <- Nullable true
        use response = client.Send request
        let status = int response.StatusCode
        if status < 200 || status > 299 then Status status
        else
            use body = new MemoryStream()
            response.Content.ReadAsStream().CopyTo body
            Body(status, body.ToArray())
    with e -> Failed e.Message

/// The JSON of an answer's body in UTF-8, or why it is none (MusicBrainz: body.decode("utf-8")).
let readJson (bytes: byte[]) : Result<Json, string> =
    try Ok(parse (utf8.GetString bytes)) with e -> Error e.Message

/// The same for a body that may also be UTF-16 or UTF-32 with a byte order mark (Discogs:
/// json.loads(body)).
let readAnyJson (bytes: byte[]) : Result<Json, string> =
    try
        use reader = new StreamReader(new MemoryStream(bytes), utf8, true)
        Ok(parse (reader.ReadToEnd()))
    with e -> Error e.Message

/// urllib.parse.quote(s): UTF-8, everything but letters, digits, "_.-~" and "/" as %XX.
let quote (s: string) = Uri.EscapeDataString(s).Replace("%2F", "/")

/// urllib.parse.urlencode(pairs): name=value joined by '&', a space as '+'.
let urlencode (pairs: (string * string) list) =
    let plus (s: string) = Uri.EscapeDataString(s).Replace("%20", "+")
    String.Join("&", [ for name, value in pairs -> plus name + "=" + plus value ])

let sleep (seconds: float) = Threading.Thread.Sleep(TimeSpan.FromSeconds seconds)

// ---- patching a source in place

/// Where the album's own part of a source text is: from after its "nr": N, field up to the next
/// album's (withId: an "id" field counts as well).
let albumBlock (withId: bool) (nr: int) (text: string) : (int * int) option =
    let key = if withId then "(?:nr|id)" else "nr"
    let m = Regex.Match(text, $"\"{key}\":\\s*{nr}\\s*,")
    if not m.Success then None
    else
        let start = m.Index + m.Length
        let next = Regex($"\"{key}\":\\s*\\d+\\s*,").Match(text, start)
        Some(start, (if next.Success then next.Index else text.Length))

/// re.sub(pattern, replacement, text, count=1), with the replacement taken as it is.
let replaceFirst (pattern: string) (replacement: string) (text: string) =
    Regex(pattern).Replace(text, (fun (_: Match) -> replacement), 1)

/// A "name": "..." field in a source (filled: with a value that is not empty).
let fieldPattern (name: string) = $"\"{name}\":\\s*\"[^\"]*\""
let filledPattern (name: string) = $"\"{name}\":\\s*\"[^\"]+\""
