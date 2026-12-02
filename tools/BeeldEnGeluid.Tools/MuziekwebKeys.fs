// Give the albums in profiles/<p>/source/albums*.json their Muziekweb album id (EBX0085, JK52668), through
// the CDR web service of Muziekweb (api.cdr.nl, v3; account in <source>/muziekweb.config.json, IP-bound).
//
//     bg-tools muziekweb-keys profiles/beeldengeluid/source              # search, write mw-review.tsv
//     bg-tools muziekweb-keys profiles/beeldengeluid/source --apply      # patch "muziekweb" into the sources
//
// Every album is looked up (popular catalogue first, classical when that finds nothing or the album is
// classical): the id gives the album page (https://www.muziekweb.nl/Link/<id>) and the sleeve
// (https://media.cdr.nl/COVER/LARGE/FRONT/<id>.jpg), also for albums that have a MusicBrainz key.
// A hit is accepted when title, performer and year agree (same rules as musicbrainz-keys);
// compilations ("beste van") and box sets never automatically. The rest is `twijfel` in the review
// file; set `ok` to `ja` there and run --apply again. Sources are patched textually, so their hand
// formatting survives. Pacing: two requests per second at most, as the importer did.
//
// API documentation: https://www.muziekweb.nl/Muziekweb/Webservice/WebserviceAPI.php
//
// Usage: dotnet run --project tools/BeeldEnGeluid.Tools -c Release -- muziekweb-keys [args]
//    or: tools/BeeldEnGeluid.Tools/bin/Release/net10.0/bg-tools muziekweb-keys [args]   (the built program)
module MuziekwebKeys

open System
open System.IO
open System.Text
open System.Text.RegularExpressions
open System.Xml.Linq
open PyJson
open AlbumKeys

let private tool: Tool = { Prog = "bg-tools muziekweb-keys"; Source = "MuziekwebKeys.fs" }

let API = "https://api.cdr.nl"
let UA = "CollectionKit/1.0 ( https://github.com/immersive-library-experience )"
let PAUSE = 0.5

/// The CDR web service with the account from muziekweb.config.json (never printed).
type Cdr = { Auth: string }

/// The account in config; without that file the run stops and says how to get one.
let connect (config: string) : Cdr =
    if not (Path.Exists config) then
        eprintfn
            "geen %s: vraag een webservice-account aan via https://www.muziekweb.nl/Muziekweb/Webservice/Aanvragen en zet username/password in dat bestand (het staat in .gitignore)"
            (shown config)
        raise (Exit 1)
    let account = parse (readText config)
    let value name =
        match memberOf name account with
        | Some v -> text v
        | None -> failwithf "%s has no \"%s\"" (shown config) name
    { Auth = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(value "username" + ":" + value "password")) }

/// element.get(name)
let private attribute (name: string) (element: XElement) =
    match element.Attribute(XName.Get name) with
    | null -> None
    | a -> Some a.Value

/// GET path?query: the root element of the XML. Three tries: 10 s after a 429 or 503, 5 s after a
/// failure; None after an ErrorCode in the answer, another HTTP status or a third failure (printed).
let get (cdr: Cdr) (path: string) (query: (string * string) list) : XElement option =
    let url = $"{API}{path}?{urlencode query}"
    let rec attempt n =
        let failed (message: string) =
            if n < 2 then
                sleep 5.0
                attempt (n + 1)
            else
                say $"  CDR mislukt: {message}"
                None
        match httpGet url [ "User-Agent", UA; "Authorization", cdr.Auth ] with
        | Body (_, bytes) ->
            match (try Ok(XDocument.Load(new MemoryStream(bytes), LoadOptions.PreserveWhitespace).Root) with e -> Error e.Message) with
            | Error message -> failed message
            | Ok root ->
                match attribute "ErrorCode" root with
                | Some code when code <> "0" ->
                    let description = attribute "Description" root |> Option.defaultValue "None"
                    say $"  CDR: {code} {description} voor {url}"
                    None
                | _ -> Some root
        | Status code when (code = 429 || code = 503) && n < 2 ->
            sleep 10.0
            attempt (n + 1)
        | Status code ->
            say $"  CDR HTTP {code} voor {url}"
            None
        | Failed message -> failed message
    attempt 0

/// An album edition in a search result.
type Hit =
    { Id: string
      Title: string
      Performers: string list
      Date: string
      Catalogue: string
      BestOf: bool
      Collection: bool
      Cover: bool }

/// The text of the element's first child of that name, "" without one.
let private childText (name: string) (element: XElement) =
    match element.Element(XName.Get name) with
    | null -> ""
    | child -> child.Value

/// The first five albums that a search in one catalogue ("popular", "classical") finds, then the pause.
let albums (cdr: Cdr) (q: string) (catalogue: string) : Hit list =
    let root = get cdr "/Search/v3/SingleSearch/SingleSearch-Paging.xml" [ "q", q; "searchFilter", catalogue + "album"; "rangeStart", "1"; "rangeEnd", "5" ]
    sleep PAUSE
    match root with
    | None -> []
    | Some root ->
        [ for al in root.DescendantsAndSelf(XName.Get "Album") ->
            { Id = childText "AlbumID" al
              Title = childText "AlbumTitle" al
              Performers = [ for p in al.Descendants(XName.Get "Performer") -> childText "PresentationName" p ]
              Date = childText "ReleaseDate" al
              Catalogue = (match childText "Catalogue" al with "" -> catalogue.ToUpperInvariant() | c -> c)
              BestOf = childText "IsBestOf" al = "1"
              Collection = childText "IsCollection" al = "1"
              Cover = (match al.Element(XName.Get "Cover") with null -> false | cover -> attribute "HasCover" cover = Some "1") } ]

/// An album to look up.
type Album =
    { File: string
      Nr: string
      Title: string
      Artist: string
      Year: Json
      Subgenre: string
      Themalijn: string
      Muziekweb: string }

/// Muziekweb lists EDITIONS: the date is that of the CD or LP in the catalogue, so a later year is a
/// reissue (fine for page and sleeve), an earlier one cannot be this album. A subtitle after " : "
/// ("Deluxe edition") does not count against the title.
let judge (album: Album) (hit: Hit) : string * string =
    let title = Regex.Replace(Array.head (hit.Title.Split " : "), @"\s*[\[(][^\])]*[\])]", "") // "[+ extra tracks]", "(remastered)"
    let ours =
        if album.Title.Contains(':') && hit.Catalogue.StartsWith("CLASSICAL", StringComparison.Ordinal) then
            afterColon album.Title // "Vivaldi: The Four Seasons" -> the work
        else album.Title
    let t = max (ratio album.Title title) (ratio ours title)
    let performers = hit.Performers |> List.map (fun p -> Regex.Replace(p, @"\s*\[[^\]]*\]", "")) // "Ali B [NL]"
    let names =
        match performers with
        | first :: second :: _ -> performers @ [ $"{first} & {second}"; $"{first} and {second}"; $"{second} & {first}" ]
        | _ -> performers
    let a = names |> List.map (ratio album.Artist) |> List.fold max 0.0
    let y = Some(hit.Date.Substring(0, min 4 hit.Date.Length)) |> Option.filter isDigits |> Option.map toInt
    let reasons =
        [ if t < 0.85 then $"titel {fixed2 t}"
          if a < 0.80 then $"artiest {fixed2 a}"
          match y with
          | None -> "jaar onbekend"
          | Some y when y < yearNumber album.Year - 1 -> $"jaar {y} ligt voor {text album.Year}"
          | Some _ -> ()
          if hit.BestOf || hit.Collection then "verzamelaar" ]
    match y with
    | Some y when reasons.IsEmpty ->
        let reissue = if y > yearNumber album.Year + 1 then " (heruitgave)" else ""
        "ok", $"titel {fixed2 t} artiest {fixed2 a} uitgave {y}{reissue}"
    | _ -> "twijfel", String.Join("; ", reasons)

/// Both catalogues (the classical one first for a classical album), each with "artist title" and
/// then the title alone.
let bestHit (cdr: Cdr) (album: Album) =
    let classical = album.Subgenre = "klassiek" || album.Subgenre = "classical" || album.Themalijn = "klassiek"
    let order = if classical then [ "classical"; "popular" ] else [ "popular"; "classical" ]
    firstMatch (judge album) [ for catalogue in order do for q in [ $"{album.Artist} {album.Title}"; album.Title ] -> fun () -> albums cdr q catalogue ]

/// The review row of one album.
let private lookUp (cdr: Cdr) (place: string) (al: Album) : Row =
    let verdict, reason, hit =
        match bestHit cdr al with
        | Some (verdict, reason, hit) -> verdict, reason, Some hit
        | None -> "geen", "niets gevonden", None
    let ofHit (f: Hit -> string) = hit |> Option.map f |> Option.defaultValue ""
    let ok = verdict = "ok"
    let r =
        row [ "file", al.File; "nr", al.Nr; "artist", al.Artist; "title", al.Title; "year", text al.Year
              "muziekweb_nu", al.Muziekweb
              "status", (if ok then "gevonden" else verdict)
              "ok", (if ok then "ja" else "")
              "muziekweb_voorstel", ofHit (fun h -> h.Id)
              "mw_titel", ofHit (fun h -> h.Title)
              "mw_artiest", ofHit (fun h -> String.Join(" / ", List.truncate 2 h.Performers))
              "mw_jaar", ofHit (fun h -> h.Date.Substring(0, min 4 h.Date.Length))
              "catalogus", ofHit (fun h -> h.Catalogue)
              "hoes", ofHit (fun h -> if h.Cover then "ja" else "nee")
              "reden", reason ]
    if al.Muziekweb <> "" && hit.IsSome && hit.Value.Id = al.Muziekweb then
        r["status"] <- "al-bekend"
        r["ok"] <- "ja"
        r["reden"] <- "bron had dit id al; " + reason
    let status, proposed, artist, title, year = r["status"], r["muziekweb_voorstel"], r["mw_artiest"], r["mw_titel"], r["mw_jaar"]
    say $"{place} nr {al.Nr,3} {al.Artist} - {al.Title} ({text al.Year}): {status} {proposed} {artist} - {title} ({year}) {reason}"
    r

/// Set "muziekweb" on the album's own lines (after "mbid", else after "key"), only for rows marked ok.
let patchSource (source: string) (rows: Row list) =
    let patchFile (name: string) =
        let path = Path.Combine(source, name)
        let sep = if name = "albums.json" then ", " else ",\n    "
        let mutable changed = 0
        if Path.Exists path then
            let mutable text = readText path
            for r in rows |> List.filter (fun r -> r["file"] = name && isJa r && r["muziekweb_voorstel"] <> "") do
                let nr, value = toInt r["nr"], r["muziekweb_voorstel"]
                match albumBlock false nr text with
                | None -> say $"  nr {nr}: niet gevonden in {name}"
                | Some (start, stop) ->
                    let block = text.Substring(start, stop - start)
                    let anchor = [ "mbid"; "key" ] |> List.map (fun f -> Regex.Match(block, fieldPattern f)) |> List.tryFind (fun m -> m.Success)
                    let patched =
                        if Regex.IsMatch(block, fieldPattern "muziekweb") then Some(replaceFirst (fieldPattern "muziekweb") $"\"muziekweb\": \"{value}\"" block)
                        else anchor |> Option.map (fun m -> block.Insert(m.Index + m.Length, sep + $"\"muziekweb\": \"{value}\""))
                    match patched with
                    | None -> say $"  nr {nr}: geen mbid- of key-veld om achter te zetten"
                    | Some patched when patched <> block ->
                        text <- text.Substring(0, start) + patched + text.Substring stop
                        changed <- changed + 1
                    | Some _ -> ()
            writeText path text
            parse (readText path) |> ignore // must still parse
        name, changed
    List.map patchFile FILES

let main (argv: string list) =
    let args =
        parseArgs tool
            [ "--apply", ""
              "--review REVIEW", "review TSV (default <source>/mw-review.tsv)"
              "--fresh", "look every album up again" ]
            argv
    let review = reviewFile args "mw-review.tsv"
    if args.Has "--apply" then
        say ("aangepast: " + pyDict (patchSource args.Source (readTsv review)))
    else
        let cdr = connect (Path.Combine(args.Source, "muziekweb.config.json"))
        let albums =
            [ for file, x in albumsIn args.Source ->
                { File = file
                  Nr = nrOf x
                  Title = field "title" x
                  Artist = field "artist" x
                  Year = need "year" x
                  Subgenre = textOf "subgenre" x
                  Themalijn = textOf "themalijn" x
                  Muziekweb = idOf "muziekweb" x } ]
        let finished = if Path.Exists review && not (args.Has "--fresh") then readTsv review else []
        if not finished.IsEmpty then
            say $"{finished.Length} albums al opgezocht in {Path.GetFileName review}; alleen de rest"
        let rows = albums |> checkAll finished (fun rows -> writeTsv rows review) (fun a -> a.File, a.Nr) (lookUp cdr)
        writeTsv rows review
        report rows review

/// The subcommand muziekweb-keys.
let run (args: string list) : int = runTool tool main args
