// Give every album in profiles/<p>/source/albums*.json a MusicBrainz release-group id: check the ids
// that are there, turn release ids into their release-group, search for the rest.
//
//     bg-tools musicbrainz-keys profiles/beeldengeluid/source              # check + search, write mb-review.tsv
//     bg-tools musicbrainz-keys profiles/beeldengeluid/source --apply      # patch the sources for the rows marked ok
//
// Statuses in the TSV (column `status`):
//     rg-ok        the stored mbid is a release-group and its title matches
//     release->rg  the stored mbid was a release; proposal = its release-group (release kept in `release`)
//     gevonden     no usable mbid; the search found a match that passes all checks (artist, title, year)
//     twijfel      the search found something, but one check is weak: look at it
//     geen         nothing found: the album needs a Muziekweb id or an editorial `key`
//
// `--apply` patches only rows whose `ok` column says `ja` (the check/search fills that in for rg-ok,
// release->rg and gevonden; edit the file to accept or reject others) and writes an editorial `key`
// for every album that still has no mbid and no muziekweb id, so the importer can build. The source
// files are patched textually, line by line, so their hand formatting survives.
//
// MusicBrainz asks for one request per second and a User-Agent with contact details.
//
// Usage: dotnet run --project tools/BeeldEnGeluid.Tools -c Release -- musicbrainz-keys [args]
//    or: tools/BeeldEnGeluid.Tools/bin/Release/net10.0/bg-tools musicbrainz-keys [args]   (the built program)
module MusicbrainzKeys

open System
open System.Collections.Generic
open System.IO
open System.Text.RegularExpressions
open PyJson
open AlbumKeys

let private tool: Tool = { Prog = "bg-tools musicbrainz-keys"; Source = "MusicbrainzKeys.fs" }

let UA = "CollectionKit/1.0 ( https://github.com/immersive-library-experience )"
let MB = "https://musicbrainz.org/ws/2"
let PAUSE = 1.1

/// GET a MusicBrainz URL: (status, JSON). Three tries: 10 s after a 503, 5 s after a failure or an
/// answer that is not JSON. Another HTTP status comes back as it is, -1 when nothing came.
let get (url: string) : int * Json option =
    let rec attempt n =
        let retry (wait: float) =
            if n < 2 then
                sleep wait
                attempt (n + 1)
            else -1, None
        match httpGet url [ "User-Agent", UA; "Accept", "application/json" ] with
        | Body (status, bytes) ->
            match readJson bytes with
            | Ok data -> status, Some data
            | Error _ -> retry 5.0
        | Status 503 when n < 2 -> retry 10.0 // the server asks for a breather
        | Status code -> code, None
        | Failed _ -> retry 5.0
    attempt 0

/// The JSON of a 200 answer to url, then the pause MusicBrainz asks for.
let private answer (url: string) =
    let status, data = get url
    sleep PAUSE
    if status = 200 then data else None

/// The artist names of a release-group: its whole credit as one line ("Stan Getz & João
/// Gilberto"), then the name of each artist in it.
let artistNames (rg: Json) : string list =
    let credit = listOf "artist-credit" rg |> List.filter (function Obj _ -> true | _ -> false)
    let joined = credit |> List.map (fun c -> textOf "name" c + textOf "joinphrase" c) |> String.concat ""
    let names = credit |> List.map (fun c -> memberOf "artist" c |> Option.map (textOf "name") |> Option.defaultValue "")
    joined :: names |> List.filter (fun name -> name <> "")

/// The year of the first release, when the date starts with one.
let yearOf (rg: Json) : int option =
    let date = textOf "first-release-date" rg
    if date.Length >= 4 && isDigits (date.Substring(0, 4)) then Some(toInt (date.Substring(0, 4))) else None

/// An album's title, artist and year, as the judge compares them.
type Wanted = { Title: string; Artist: string; Year: Json }

/// (verdict, reason) for one candidate release-group against the album.
let judge (album: Wanted) (rg: Json) : string * string =
    let t = ratio album.Title (textOf "title" rg)
    let a = artistNames rg |> List.map (ratio album.Artist) |> List.fold max 0.0
    let y = yearOf rg
    let reasons =
        [ if t < 0.85 then $"titel {fixed2 t}"
          if a < 0.80 then $"artiest {fixed2 a}"
          match y with
          | None -> "jaar onbekend"
          | Some y when abs (y - yearNumber album.Year) > 1 -> $"jaar {y} vs {text album.Year}"
          | Some _ -> () ]
    match y with
    | Some y when reasons.IsEmpty -> "ok", $"titel {fixed2 t} artiest {fixed2 a} jaar {y}"
    | _ -> "twijfel", String.Join("; ", reasons)

/// An album as the source has it.
type Album =
    { File: string
      Nr: string
      Title: string
      Artist: string
      Year: Json
      Mbid: string
      Release: string
      Muziekweb: string
      Key: string }

let loadAlbums (source: string) : Album list =
    [ for file, a in albumsIn source ->
        { File = file
          Nr = nrOf a
          Title = field "title" a
          Artist = field "artist" a
          Year = need "year" a
          Mbid = idOf "mbid" a
          Release = idOf "release" a
          Muziekweb = idOf "muziekweb" a
          Key = idOf "key" a } ]

/// The review's columns about a release-group.
let private describe (r: Row) (rg: Json) =
    r["mb_titel"] <- textOf "title" rg
    r["mb_artiest"] <- artistNames rg |> List.tryHead |> Option.defaultValue ""
    r["mb_jaar"] <- yearOf rg |> Option.map string |> Option.defaultValue ""
    r["type"] <- textOf "primary-type" rg

/// The review row of one album: its stored mbid checked, else searched for.
let private lookUp (place: string) (al: Album) : Row =
    let wanted = { Title = al.Title; Artist = al.Artist; Year = al.Year }
    let r =
        row [ "file", al.File; "nr", al.Nr; "artist", al.Artist; "title", al.Title; "year", text al.Year
              "mbid_nu", al.Mbid; "status", ""; "ok", ""; "mbid_voorstel", ""; "release", al.Release
              "mb_titel", ""; "mb_artiest", ""; "mb_jaar", ""; "type", ""; "score", ""; "reden", ""
              "muziekweb", al.Muziekweb; "key", al.Key ]
    if al.Mbid <> "" then
        match answer $"{MB}/release-group/{al.Mbid}?inc=artist-credits&fmt=json" with
        | Some rg ->
            let verdict, reason = judge wanted rg
            let ok = verdict = "ok"
            r["status"] <- if ok then "rg-ok" else "twijfel"
            r["ok"] <- if ok then "ja" else ""
            r["mbid_voorstel"] <- al.Mbid
            describe r rg
            r["reden"] <- (if ok then "mbid is een release-group; " else "release-group met afwijking: ") + reason
        | None ->
            let status, release = get $"{MB}/release/{al.Mbid}?inc=release-groups+artist-credits&fmt=json"
            sleep PAUSE
            match status, release |> Option.bind (memberOf "release-group") with
            | 200, Some (Obj pairs as group) when truthy group ->
                // the group takes the release's credit when it has none of its own
                let credit = release.Value |> memberOf "artist-credit" |> Option.defaultValue Null
                let rg = if memberOf "artist-credit" group |> Option.isSome then group else Obj(pairs @ [ ("artist-credit", credit) ])
                let verdict, reason = judge wanted rg
                r["status"] <- "release->rg"
                r["ok"] <- if verdict = "ok" then "ja" else ""
                r["mbid_voorstel"] <- textOf "id" rg
                r["release"] <- al.Mbid
                describe r rg
                r["reden"] <- "mbid was een release; " + reason
            | _ -> r["reden"] <- $"mbid onbekend in MusicBrainz (release-group en release: {status}); "
    if r["status"] = "" then
        // strict first; then the title over all fields (that includes MusicBrainz aliases: Focus'
        // "Moving Waves" is "Focus II" there); then free text. The judge keeps wrong matches out.
        let groups (q: string) () =
            answer $"{MB}/release-group/?query={quote q}&fmt=json&limit=5" |> Option.map (listOf "release-groups") |> Option.defaultValue []
        let searches =
            [ groups $"releasegroup:\"{al.Title}\" AND artist:\"{al.Artist}\""
              groups $"\"{al.Title}\" AND artist:\"{al.Artist}\""
              groups $"{al.Title} {al.Artist}" ]
        match firstMatch (judge wanted) searches with
        | None ->
            r["status"] <- "geen"
            r["reden"] <- r["reden"] + "zoeken vond niets"
        | Some (verdict, reason, rg) ->
            let ok = verdict = "ok"
            r["status"] <- if ok then "gevonden" else "twijfel"
            r["ok"] <- if ok then "ja" else ""
            r["mbid_voorstel"] <- textOf "id" rg
            describe r rg
            r["score"] <- textOf "score" rg
            r["reden"] <- r["reden"] + "zoekresultaat: " + reason
    let status, reden = r["status"], r["reden"]
    say $"{place} nr {al.Nr,3} {al.Artist} - {al.Title} ({text al.Year}): {status} {reden}"
    r

/// The release-group search ranks later editions and compilations above the original; the release
/// index carries the date, so ask for a release of the album's own year and take its group.
let viaReleases (r: Row) =
    let nr, title, artist = r["nr"], r["title"], r["artist"]
    let wanted = { Title = title; Artist = artist; Year = Str r["year"] }
    let year = toInt r["year"]
    let seen = HashSet<string>()
    let releases (y: int) =
        let q = $"release:\"{title}\" AND date:{y} AND artist:\"{artist}\""
        answer $"{MB}/release/?query={quote q}&fmt=json&limit=10" |> Option.map (listOf "releases") |> Option.defaultValue []
    // whether the release's group passes; every group looked at is printed
    let accepts (rel: Json) =
        let rgid = memberOf "release-group" rel |> Option.map (textOf "id") |> Option.defaultValue ""
        if rgid = "" || seen.Contains rgid || ratio title (textOf "title" rel) < 0.85 then false
        else
            seen.Add rgid |> ignore
            match answer $"{MB}/release-group/{rgid}?inc=artist-credits&fmt=json" with
            | None -> false
            | Some rg ->
                let verdict, reason = judge wanted rg
                let rgTitle, date = textOf "title" rg, textOf "date" rel
                let name = artistNames rg |> List.tryHead |> Option.defaultValue ""
                let rgYear = yearOf rg |> Option.map string |> Option.defaultValue "None"
                say $"  nr {nr} {artist} - {title} ({year}): {rgTitle} / {name} / {rgYear} -> {verdict} ({reason})"
                if verdict = "ok" then
                    r["status"] <- "gevonden"
                    r["ok"] <- "ja"
                    r["mbid_voorstel"] <- textOf "id" rg
                    r["release"] <- textOf "id" rel
                    describe r rg
                    r["reden"] <- $"via de release van {date}: " + reason
                verdict = "ok"
    if not ([ year; year - 1; year + 1 ] |> List.exists (fun y -> releases y |> List.exists accepts)) then
        say $"  nr {nr} {artist} - {title} ({year}): geen release van {year - 1}-{year + 1} met deze titel"

/// The album's block of a source text, patched for its review row.
let private patchBlock (name: string) (nr: int) (r: Row) (block: string) =
    let sep = if name = "albums.json" then ", " else ",\n    "
    let proposal, stored, release = r["mbid_voorstel"], r["mbid_nu"], r["release"]
    let accepted = isJa r && proposal <> ""
    let mutable text = block
    if accepted then
        text <- replaceFirst (fieldPattern "mbid") $"\"mbid\": \"{proposal}\"" text
        if release <> "" && not (text.Contains "\"release\"") then
            let field = $"\"mbid\": \"{proposal}\""
            text <- replaceFirst (Regex.Escape field) (field + sep + $"\"release\": \"{release}\"") text
    // a stored id that IS a release-group but matches weakly (artist credited as "The Miles Davis
    // Quintet") stays: the row is in the review, the key is at least a real album
    let keepExisting = r["status"] = "rg-ok" || r["reden"].StartsWith("release-group met afwijking", StringComparison.Ordinal)
    if not accepted && not keepExisting && stored <> "" && text.Contains $"\"mbid\": \"{stored}\"" then
        // a stored mbid that is not a matching release-group would become a wrong key: clear it,
        // the proposal stays in the review file for the human
        text <- replaceFirst (fieldPattern "mbid") "\"mbid\": \"\"" text
        let status, reden = r["status"], r["reden"]
        say $"  nr {nr}: mbid {stored} gewist ({status}: {reden.Substring(0, min 60 reden.Length)})"
    if accepted then // an editorial key that served meanwhile goes
        text <- replaceFirst (",\\s*" + fieldPattern "key") "" text
    // the key is a stand-in only while NO database has the album: read the other ids from the
    // source itself, the review row may predate a Muziekweb or Discogs id
    if not (accepted || keepExisting) && not (Regex.IsMatch(text, filledPattern "(?:muziekweb|discogs)")) && not (text.Contains "\"key\"") then
        let key = slug (String.Join(" ", r["artist"], r["title"], r["year"]))
        text <- Regex(fieldPattern "mbid").Replace(text, (fun (m: Match) -> m.Value + sep + $"\"key\": \"{key}\""), 1)
    text

/// Set mbid/release/key on the album's own lines. albums.json keeps one album per line; albums-nl.json
/// one field per line: both are handled by locating the album's `"nr": N` and editing the fields that
/// follow it, before the next album starts.
let patchSource (source: string) (rows: Row list) =
    let patchFile (name: string) =
        let path = Path.Combine(source, name)
        let mutable changed = 0
        if Path.Exists path then
            let mutable text = readText path
            for r in rows |> List.filter (fun r -> r["file"] = name) do
                let nr = toInt r["nr"]
                match albumBlock true nr text with
                | None -> say $"  nr {nr}: niet gevonden in {name}"
                | Some (start, stop) ->
                    let block = text.Substring(start, stop - start)
                    let patched = patchBlock name nr r block
                    if patched <> block then
                        text <- text.Substring(0, start) + patched + text.Substring stop
                        changed <- changed + 1
            writeText path text
        name, changed
    List.map patchFile FILES

let main (argv: string list) =
    let args =
        parseArgs tool
            [ "--apply", "patch the album sources from mb-review.tsv"
              "--review REVIEW", "path of the review TSV (default <source>/mb-review.tsv)"
              "--fresh", "check every album again instead of continuing an existing review file"
              "--via-releases", "for rows without ok: look for a release of the album's own year (+/-1) and take its release-group" ]
            argv
    let review = reviewFile args "mb-review.tsv"
    if args.Has "--via-releases" then
        let rows = readTsv review
        let todo = rows |> List.filter (isJa >> not)
        say $"{todo.Length} rijen zonder akkoord: zoeken via de releases van het jaar zelf"
        for r in todo do
            viaReleases r
            writeTsv rows review
        say ("uitkomst: " + tally [ for r in todo -> r["status"] ])
    elif args.Has "--apply" then
        let changed = patchSource args.Source (readTsv review)
        say ("aangepast: " + pyDict changed)
        // the sources must still parse
        for name in FILES do
            let path = Path.Combine(args.Source, name)
            if Path.Exists path then parse (readText path) |> ignore
        say "bronbestanden lezen nog als JSON"
    else
        let albums = loadAlbums args.Source
        let withMbid = albums |> List.filter (fun a -> a.Mbid <> "") |> List.length
        say $"{albums.Length} albums; {withMbid} met mbid"
        let finished = if Path.Exists review && not (args.Has "--fresh") then readTsv review else []
        if not finished.IsEmpty then
            say $"{finished.Length} albums al gecontroleerd in {Path.GetFileName review}; alleen de rest"
        let rows = albums |> checkAll finished (fun rows -> writeTsv rows review) (fun a -> a.File, a.Nr) lookUp
        writeTsv rows review
        report rows review

/// The subcommand musicbrainz-keys.
let run (args: string list) : int = runTool tool main args
