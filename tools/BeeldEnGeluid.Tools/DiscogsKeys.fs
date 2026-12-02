// Give albums in profiles/<p>/source/albums*.json a Discogs id, for the albums that MusicBrainz or Muziekweb
// does not have: `m<master id>` (the Discogs "master" groups the editions, like a MusicBrainz release-group)
// or, when Discogs has no master, `r<release id>`.
//
//     bg-tools discogs-keys profiles/beeldengeluid/source              # albums missing a MusicBrainz or Muziekweb id
//     bg-tools discogs-keys profiles/beeldengeluid/source --all        # every album
//     bg-tools discogs-keys profiles/beeldengeluid/source --apply      # patch "discogs" into the sources
//
// The bundle id becomes album:dc:m181126 when the album has neither a MusicBrainz nor a Muziekweb id, and
// the importer fetches the sleeve from Discogs when the Cover Art Archive and Muziekweb have none, so an
// album that does have a MusicBrainz key still benefits from a Discogs id (the sleeve, the album page).
// Judged like the other key tools: title >= 0.85, artist >= 0.80, year of a master within a year, year of
// a release not earlier than the album's; compilations never automatically. The rest is `twijfel` in
// dc-review.tsv (gitignored): put the right id in `discogs_voorstel`, `ok` = ja, run --apply.
//
// Discogs API (https://www.discogs.com/developers): from 1 December 2026 Discogs answers every call
// without authentication with 401 (https://www.discogs.com/forum/thread/1189875). The tool sends the
// personal access token of a Discogs account (https://www.discogs.com/settings/developers, "Generate
// token") when <source>/discogs.config.json has one: {"token": "..."}, gitignored, never in git. With a
// token 60 requests a minute; until that date a run without one still works, at 25 a minute. A call that
// Discogs refuses for lack of (valid) credentials stops the run and says so; the albums looked up so
// far stay in the review. An album that Discogs gives no answer for (no connection, a server error or
// "too many requests" after three tries, any other status than 200) is never written down as "niets
// gevonden": it stays out of the review, so that a later run asks again, and two such albums in a row
// end the run. Discogs data is CC0; the images are not — check the API terms before a public use.
//
// Usage: dotnet run --project tools/BeeldEnGeluid.Tools -c Release -- discogs-keys [args]
//    or: tools/BeeldEnGeluid.Tools/bin/Release/net10.0/bg-tools discogs-keys [args]   (the built program)
module DiscogsKeys

open System
open System.IO
open System.Text.RegularExpressions
open PyJson
open AlbumKeys

let private tool: Tool = { Prog = "bg-tools discogs-keys"; Source = "DiscogsKeys.fs" }

let API = "https://api.discogs.com"
let UA = "CollectionKit/1.0 +https://github.com/immersive-library-experience"
/// Where a Discogs account makes its personal access token.
let SETTINGS = "https://www.discogs.com/settings/developers"

/// The personal access token from discogs.config.json ("" without that file; never printed), the pause
/// after every answer (60 requests a minute with a token, 25 without) and where the token belongs.
type Discogs = { Token: string; Pause: float; Config: string }

/// The token in config and the pace that goes with it. A file that is there but holds no token stops
/// the run, saying what it should look like (without the file's text: it may hold the token).
let discogs (config: string) =
    let token =
        if not (Path.Exists config) then ""
        else
            let found =
                // File.ReadAllText: a file made by hand on Windows may be UTF-8 with a byte order mark or UTF-16
                try memberOf "token" (parse (File.ReadAllText config)) with JSONDecodeError _ -> None
            match found with
            | Some (Str token) when token.Trim() <> "" -> token.Trim()
            | _ -> failwithf "%s moet het Discogs-token bevatten als {\"token\": \"...\"}" (shown config)
    { Token = token; Pause = (if token <> "" then 1.1 else 2.6); Config = shown config }

/// What to say when Discogs answers 401: it refuses a call without a token (every call, from
/// 1 December 2026), or it refuses the token we sent.
let refusal (dc: Discogs) =
    if dc.Token = "" then
        "Discogs weigert de aanvraag zonder token (HTTP 401). Vanaf 1 december 2026 vraagt Discogs bij elke aanroep om authenticatie: "
        + $"maak een persoonlijk token op {SETTINGS} (Generate token) en zet het in {dc.Config} als {{\"token\": \"...\"}} (het bestand staat in .gitignore)."
    else
        $"Discogs weigert het token uit {dc.Config} (HTTP 401). Maak een nieuw persoonlijk token op {SETTINGS} en zet het in dat bestand."

/// Discogs gave no answer to a question about an album; with what came instead.
exception NoAnswer of string

/// GET path?query: the JSON, then the pause. Three tries: 30 s after a 429, 5 s after a failure, a
/// server error or an answer that is not JSON. Only a 2xx answer in JSON counts as an answer: anything
/// else ends in NoAnswer, and a 401 ends the run with what `refusal` says. An album that Discogs did
/// not answer for must not go into the review as "niets gevonden", where a later run would take it
/// for looked up.
let get (dc: Discogs) (path: string) (query: (string * string) list) : Json =
    let url = API + path + (if query.IsEmpty then "" else "?" + urlencode query)
    let headers = ("User-Agent", UA) :: (if dc.Token <> "" then [ ("Authorization", "Discogs token=" + dc.Token) ] else [])
    let rec attempt n : Json =
        let again (wait: float) (problem: string) =
            if n < 2 then
                sleep wait
                attempt (n + 1)
            else raise (NoAnswer problem)
        match httpGet url headers with
        | Body (_, bytes) ->
            match readAnyJson bytes with
            | Ok data ->
                sleep dc.Pause
                data
            | Error _ -> again 5.0 "een antwoord dat geen JSON is"
        | Status 401 -> failwith (refusal dc)
        | Status 429 -> again 30.0 "HTTP 429, te veel aanvragen, ook na twee keer een halve minuut wachten"
        | Status code when code >= 500 -> again 5.0 $"HTTP {code}"
        | Status code -> raise (NoAnswer $"HTTP {code}")
        | Failed message -> again 5.0 message
    attempt 0

/// The hits of a database search for masters or releases, eight at most.
let search (dc: Discogs) (kind: string) (query: (string * string) list) : Json list =
    listOf "results" (get dc "/database/search" ([ "type", kind; "per_page", "8" ] @ query))

/// Discogs writes 'Artist - Title'; artists carry a '(2)' when the name is not unique.
let splitTitle (hit: Json) =
    let full = textOf "title" hit
    let artist, title =
        match full.IndexOf " - " with
        | -1 -> full, ""
        | i -> full.Substring(0, i), full.Substring(i + 3)
    Regex.Replace(artist, @"\s*\(\d+\)", "").Trim(), title.Trim()

/// The formats of a hit ("Vinyl", "LP", "Compilation", ...).
let formats (hit: Json) = listOf "format" hit |> List.map text

/// An album to look up.
type Album =
    { File: string
      Nr: string
      Title: string
      Artist: string
      Year: Json
      Classical: bool
      Discogs: string }

let judge (album: Album) (hit: Json) : string * string =
    let artist, title = splitTitle hit
    let ours = if album.Title.Contains(':') && album.Classical then afterColon album.Title else album.Title
    let t = max (ratio album.Title title) (ratio ours title)
    let a = ratio album.Artist artist
    let y = Some(textOf "year" hit) |> Option.filter isDigits |> Option.map toInt
    let reasons =
        [ if t < 0.85 then $"titel {fixed2 t}"
          if a < 0.80 then $"artiest {fixed2 a}"
          match y with
          | None -> "jaar onbekend"
          | Some y when textOf "type" hit = "master" && abs (y - yearNumber album.Year) > 1 -> $"jaar {y} vs {text album.Year}"
          | Some y when y < yearNumber album.Year - 1 -> $"jaar {y} ligt voor {text album.Year}"
          | Some _ -> ()
          if formats hit |> List.contains "Compilation" then "verzamelaar" ]
    match y with
    | Some y when reasons.IsEmpty ->
        let later = if y > yearNumber album.Year + 1 then " (latere uitgave)" else ""
        "ok", $"titel {fixed2 t} artiest {fixed2 a} jaar {y}{later}"
    | _ -> "twijfel", String.Join("; ", reasons)

/// The id to propose: m<master id>, or r<release id> for a release without a master.
let proposal (hit: Json) =
    match textOf "type" hit, memberOf "master_id" hit with
    | "master", _ -> "m" + textOf "id" hit
    | _, Some masterId when truthy masterId -> "m" + text masterId
    | _ -> "r" + textOf "id" hit

/// Masters first, then releases; each with the artist and title fields, then as free text.
let bestHit (dc: Discogs) (album: Album) =
    let queries = [ [ "artist", album.Artist; "release_title", album.Title ]; [ ("q", $"{album.Artist} {album.Title}") ] ]
    firstMatch (judge album) [ for kind in [ "master"; "release" ] do for query in queries -> fun () -> search dc kind query ]

/// The review row of one album.
let private lookUp (dc: Discogs) (place: string) (al: Album) : Row =
    let verdict, reason, hit =
        match bestHit dc al with
        | Some (verdict, reason, hit) -> verdict, reason, Some hit
        | None -> "geen", "niets gevonden", None
    let artist, title = hit |> Option.map splitTitle |> Option.defaultValue ("", "")
    let ofHit (f: Json -> string) = hit |> Option.map f |> Option.defaultValue ""
    let ok = verdict = "ok"
    let r =
        row [ "file", al.File; "nr", al.Nr; "artist", al.Artist; "title", al.Title; "year", text al.Year
              "discogs_nu", al.Discogs
              "status", (if ok then "gevonden" else verdict)
              "ok", (if ok then "ja" else "")
              "discogs_voorstel", ofHit proposal
              "dc_titel", title
              "dc_artiest", artist
              "dc_jaar", ofHit (textOf "year")
              "dc_type", ofHit (textOf "type")
              "dc_formaat", ofHit (formats >> String.concat " ")
              "dc_land", ofHit (textOf "country")
              "reden", reason
              "url", ofHit (fun h -> "https://www.discogs.com/" + textOf "type" h + "/" + textOf "id" h) ]
    if al.Discogs <> "" && hit.IsSome && proposal hit.Value = al.Discogs then
        r["status"] <- "al-bekend"
        r["ok"] <- "ja"
        r["reden"] <- "bron had dit id al; " + reason
    let status, proposed, year, format = r["status"], r["discogs_voorstel"], r["dc_jaar"], r["dc_formaat"]
    say $"{place} nr {al.Nr,3} {al.Artist} - {al.Title} ({text al.Year}): {status} {proposed} {artist} - {title} ({year}, {format}) {reason}"
    r

/// The album's block with its "discogs" id set (after "muziekweb", else "mbid", else "key"); an
/// editorial key goes when neither an mbid nor a Muziekweb id is left. None without such a field.
let private withDiscogs (sep: string) (value: string) (block: string) =
    let set =
        if Regex.IsMatch(block, fieldPattern "discogs") then Some(replaceFirst (fieldPattern "discogs") $"\"discogs\": \"{value}\"" block)
        else
            [ "muziekweb"; "mbid"; "key" ]
            |> List.map (fun name -> Regex.Match(block, fieldPattern name))
            |> List.tryFind (fun m -> m.Success)
            |> Option.map (fun m -> block.Insert(m.Index + m.Length, sep + $"\"discogs\": \"{value}\""))
    set
    |> Option.map (fun text ->
        if Regex.IsMatch(text, filledPattern "mbid") || Regex.IsMatch(text, filledPattern "muziekweb") then text
        else replaceFirst (",\\s*" + fieldPattern "key") "" text)

/// Set "discogs" on the album's own lines (after "muziekweb", else "mbid", else "key"), only for rows marked ok.
/// An editorial key that only served while no database had the album goes when the Discogs id takes over.
let patchSource (source: string) (rows: Row list) =
    let patchFile (name: string) =
        let path = Path.Combine(source, name)
        let sep = if name = "albums.json" then ", " else ",\n    "
        let mutable changed = 0
        if Path.Exists path then
            let mutable text = readText path
            for r in rows |> List.filter (fun r -> r["file"] = name && isJa r && r["discogs_voorstel"] <> "") do
                let nr, value = toInt r["nr"], r["discogs_voorstel"].Trim()
                if not (Regex.IsMatch(value, @"\A[mr]\d+\z")) then say $"  nr {nr}: discogs_voorstel {repr value} is geen m<id> of r<id>"
                else
                    match albumBlock false nr text with
                    | None -> say $"  nr {nr}: niet gevonden in {name}"
                    | Some (start, stop) ->
                        let block = text.Substring(start, stop - start)
                        match withDiscogs sep value block with
                        | None -> say $"  nr {nr}: geen muziekweb-, mbid- of key-veld om achter te zetten"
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
              "--all", "look every album up, not only those without a MusicBrainz or Muziekweb id"
              "--review REVIEW", "review TSV (default <source>/dc-review.tsv)"
              "--fresh", "look every selected album up again" ]
            argv
    let review = reviewFile args "dc-review.tsv"
    if args.Has "--apply" then
        say ("aangepast: " + pyDict (patchSource args.Source (readTsv review)))
    else
        let dc = discogs (Path.Combine(args.Source, "discogs.config.json"))
        let albums =
            [ for file, x in albumsIn args.Source do
                if args.Has "--all" || idOf "mbid" x = "" || idOf "muziekweb" x = "" then
                    let subgenre = textOf "subgenre" x
                    { File = file
                      Nr = nrOf x
                      Title = field "title" x
                      Artist = field "artist" x
                      Year = need "year" x
                      Classical = subgenre = "klassiek" || subgenre = "classical" || textOf "themalijn" x = "klassiek"
                      Discogs = idOf "discogs" x } ]
        let finished = if Path.Exists review && not (args.Has "--fresh") then readTsv review else []
        if not finished.IsEmpty then
            say $"{finished.Length} albums al opgezocht in {Path.GetFileName review}; alleen de rest"
        let token = if dc.Token <> "" then "met token" else "zonder token, 25 per minuut"
        say $"{albums.Length} albums opzoeken bij Discogs ({token})"
        if dc.Token = "" then
            say $"  let op: vanaf 1 december 2026 weigert Discogs elke aanroep zonder token; zet er een in {dc.Config} ({{\"token\": \"...\"}}, maak het op {SETTINGS})"
        // An album that Discogs gave no answer for gets a line and no row: a row would say "niets gevonden"
        // and make a later run skip the album. Two such albums in a row: Discogs cannot be reached now,
        // and the run ends.
        let unanswered = ResizeArray<string>()
        let inARow = ref 0
        let lookUpOrLeave (place: string) (al: Album) =
            try
                let r = lookUp dc place al
                inARow.Value <- 0
                Some r
            with NoAnswer problem ->
                say $"{place} nr {al.Nr,3} {al.Artist} - {al.Title} ({text al.Year}): niet opgezocht, Discogs gaf geen antwoord ({problem})"
                unanswered.Add al.Nr
                inARow.Value <- inARow.Value + 1
                if inARow.Value >= 2 then
                    let kept = if Path.Exists review then $" Wat al opgezocht is staat in {shown review}." else ""
                    failwith $"Discogs geeft geen antwoord ({problem}): twee albums achter elkaar zijn niet opgezocht, de run stopt hier.{kept} Een volgende run gaat verder met de rest."
                None
        let rows = albums |> checkEach finished (fun rows -> writeTsv rows review) (fun a -> a.File, a.Nr) lookUpOrLeave
        if not rows.IsEmpty || unanswered.Count = 0 then
            writeTsv rows review
            report rows review
        if unanswered.Count > 0 then
            let numbers = String.Join(", ", unanswered)
            if unanswered.Count = 1 then
                say $"let op: 1 album is niet opgezocht omdat Discogs geen antwoord gaf (nr {numbers}); het staat niet in de review, een volgende run zoekt het alsnog op"
            else
                say $"let op: {unanswered.Count} albums zijn niet opgezocht omdat Discogs geen antwoord gaf (nr {numbers}); ze staan niet in de review, een volgende run zoekt ze alsnog op"
            raise (Exit 1)

/// The subcommand discogs-keys.
let run (args: string list) : int = runTool tool main args
