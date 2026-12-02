// The ground of every newspaper -> album link of the Fonos bundle, for the MusicNews importer.
//
//     bg-tools koppelingen <profile> [--pages <dir with the article OCR>]... [--uit <file>] [--review <file>]
//
// Titus chose on 27-11-2026 (content session) four kinds of link instead of one, and no fallback to the first three
// albums of the year ("Weglaten"). The test takes the Delpher articles exactly as the importer makes items of them
// (a headline that is noise is left out, an article in both rounds is the event's, one article is one item) and
// reads, for every album an article names, its headline, its opening and its OCR when that is in
// <profile>/source/pages/xml (or in each --pages dir: the gothic round keeps its OCR apart). The OCR is only on the
// machine that fetched it, which is why the outcome goes into a file in git: the bundle is then the same on every
// machine. A third source is source/receptie.json, the reception of a theme in the papers (gothic): its articles
// about a band are tested against that band's albums like the album round, but the importer keeps such an article
// without a ground, only without an album link.
//   about         the title is in the article. A title that is the artist's name, or a word of it, does not count.
//   about-artist  the artist is in it, the title not: a concert, another record, an interview.
//   same-moment   neither, but the event query chose the album (Kent State and Deja Vu, the car-free Sunday and
//                 Moontan): thematic, not "gaat over".
//   (none)        neither, from the album round: listed under "zonderBand", and the importer leaves the article out.
// The same story in two papers (the same headline within three days and, when both texts are here, largely the same
// words) is listed under "dubbel": the national paper stays, then the one with a page image, then the earlier one.
// A line with "door": "hand" is a person's decision and stays as it is: "relatie": "weg" takes a link away, and a
// "dubbel" line with an empty "zelfdeAls" says that two articles are not the same story. A line of the test is not
// replaced by a new test on a machine without the article's OCR, which could only find less.
// Also writes koppelingen-review.tsv next to the file (gitignored): one row per article and album, to read along.
module Koppelingen

open System
open System.Globalization
open System.IO
open System.Text
open System.Text.Json
open System.Text.Json.Nodes
open System.Text.RegularExpressions

let usage = "usage: bg-tools koppelingen <profile> [--pages <dir>]... [--uit <file>] [--review <file>]"

/// Lower case, without accents (the ij ligature as i and j), words of letters and digits separated by one space.
let norm (s: string) =
    let d = (if isNull s then "" else s).Normalize(NormalizationForm.FormKD)
    let b = StringBuilder()
    for ch in d do
        if CharUnicodeInfo.GetUnicodeCategory ch <> UnicodeCategory.NonSpacingMark then
            b.Append(if Char.IsLetterOrDigit ch then Char.ToLowerInvariant ch else ' ') |> ignore
    Regex.Replace(b.ToString(), " +", " ").Trim()

let private stop =
    let words =
        "de het een en van in op te met voor aan bij uit door over naar is the of and a an to from his her their live "
        + "vol volume deel part album suite songs music muziek hits best greatest"
    set (words.Split ' ')

/// A band's last word says little on its own ("Shocking Blue" -> "blue"): these never count as the artist.
let private generic =
    set [ "blue"; "band"; "boys"; "girls"; "group"; "quartet"; "quintet"; "sextet"; "trio"; "orchestra"; "orkest"
          "brothers"; "sisters"; "sound"; "sounds"; "music"; "stars"; "kids"; "singers"; "jazz"; "posse" ]

let private leading = set [ "the"; "his"; "her"; "their"; "de"; "het" ]

/// What says a text is about this artist, in two kinds. Phrases count as they are: the name of more than one word
/// ("miles davis", also with "and" or "en" for "&"), and each person or group in it of more than one word
/// ("ella fitzgerald", "cannonball adderley" without "Quintet"). Single words count only when written as a name,
/// with a capital (see asName): the surname of such a part ("Coltrane"), a group of one word ("Focus", "Normaal"),
/// and a part of one word of six letters or more ("Garfunkel", "Concertgebouworkest"; not "Simon" of Nick & Simon).
/// So the adjective "groot" is not Boudewijn de Groot.
let artistKeys (artist: string) : string list * string list =
    let artist = if isNull artist then "" else artist
    let whole = norm artist
    let separators = [| "&"; " and "; " en "; ","; " with "; " met "; " featuring "; " feat. "; "+"; "/" |]
    let parts =
        [ for p in artist.Split(separators, StringSplitOptions.RemoveEmptyEntries) do
            let words = (norm p).Split(' ', StringSplitOptions.RemoveEmptyEntries) |> List.ofArray
            let bare = match words with | w :: more when leading.Contains w && not more.IsEmpty -> more | _ -> words
            let bare = bare |> List.rev |> List.skipWhile generic.Contains |> List.rev
            if not words.IsEmpty then yield words, (if bare.IsEmpty then words else bare) ]
    let phrases =
        [ if whole.Contains ' ' then
              yield whole
              if artist.Contains '&' then
                  yield norm (artist.Replace("&", " and "))
                  yield norm (artist.Replace("&", " en "))
          if parts.Length >= 2 || artist.Contains ' ' then
              for words, bare in parts do
                  if words.Length >= 2 then yield String.Join(" ", words)
                  if bare.Length >= 2 then yield String.Join(" ", bare) ]
    let names =
        [ if whole <> "" && not (whole.Contains ' ') && whole.Length >= 3 then yield whole
          for words, bare in parts do
              let last = List.last bare
              let enough =
                  if bare.Length >= 2 then last.Length >= 5
                  elif words.Length >= 2 then last.Length >= 4      // "The Beatles": the Dutch papers write "de Beatles"
                  else parts.Length >= 2 && last.Length >= 6
              if enough && not (stop.Contains last) && not (generic.Contains last) then yield last ]
    List.distinct phrases, names |> List.distinct |> List.filter (fun n -> not (List.contains n phrases))

/// The words of a text as written (accents off, case kept), to see whether a word is written as a name.
let private written (s: string) =
    let d = (if isNull s then "" else s).Normalize(NormalizationForm.FormKD)
    let b = StringBuilder()
    for ch in d do
        if CharUnicodeInfo.GetUnicodeCategory ch <> UnicodeCategory.NonSpacingMark then
            b.Append(if Char.IsLetterOrDigit ch then ch else ' ') |> ignore
    b.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)

/// Written as a name: with a capital, or in capitals in a headline.
let private asName (words: string[]) (key: string) =
    words |> Array.exists (fun w -> Char.IsUpper w[0] && w.ToLowerInvariant() = key)

/// What says a text is about this album and not just its maker, in two kinds: the title of more than one word as it
/// is, and single words (a title of one word, or a title's words of six letters or more), which the test counts only
/// when they are rare in the articles about other albums: "Mountains" and "Bollocks" are, "concert" (The Köln
/// Concert) and "andere" (Doris Day en andere stukken) are not. Of a longer title the test wants at least two such
/// words ("pepper", "lonely", "hearts"): one alone ("within" of Within the Realm of a Dying Sun) says little. A
/// title that is the artist's name, or a word that is also in the artist's name, does not count.
let titleKeys (title: string) (artist: string) : string list * string list =
    let t, a = norm title, norm artist
    let artistWords = set (a.Split(' ', StringSplitOptions.RemoveEmptyEntries))
    if t = "" || t = a then [], []
    elif not (t.Contains ' ') then [], (if t.Length >= 4 && not (artistWords.Contains t) then [ t ] else [])
    else
        (if t.Length >= 4 && not (a.Contains t) then [ t ] else []),
        [ for w in t.Split(' ', StringSplitOptions.RemoveEmptyEntries) do
            if w.Length >= 6 && not (stop.Contains w) && not (artistWords.Contains w) then yield w ]
        |> List.distinct

let private has (text: string) (key: string) = (" " + text + " ").Contains(" " + key + " ")

/// The importer's IsNoiseHeadline: a section heading, not an article.
let private noise (headline: string) =
    let t = (if isNull headline then "" else headline).Trim()
    let headings = [ "Advertentie"; "Familiebericht"; "Weerbericht"; "Radioprogramma"; "PROGRAMMA"; "Programma"; "Agenda"; "Officiële publicaties" ]
    t.Length < 8 || headings |> List.exists (fun h -> t.StartsWith(h, StringComparison.OrdinalIgnoreCase))

/// The national dailies (as in Rendering/Density.fs, nationalPapers, with the old spelling of the NRC).
let private nationalPapers =
    [ "telegraaf"; "volkskrant"; "parool"; "trouw"; "algemeen dagblad"; "vrije volk"; "nieuwe rotterdamse courant"
      "nieuwe rotterdamsche courant"; "nrc"; "algemeen handelsblad"; "tijd"; "waarheid"; "vaderland" ]

/// A national daily: its name without "de" or "het" starts with one of those names. "Het Parool" is one;
/// "Het Rotterdamsch parool" is a regional edition.
let isNational (paper: string) =
    let p = norm paper
    let p = if p.StartsWith "het " then p.Substring 4 elif p.StartsWith "de " then p.Substring 3 else p
    nationalPapers |> List.exists (fun k -> p = k || p.StartsWith(k + " "))

/// The share of words (of four letters or more) two texts have in common, when both are there.
let private similarity (a: string) (b: string) =
    let words (s: string) = (norm s).Split(' ', StringSplitOptions.RemoveEmptyEntries) |> Array.filter (fun w -> w.Length >= 4) |> set
    let wa, wb = words a, words b
    if wa.IsEmpty || wb.IsEmpty then None
    else Some(float (Set.intersect wa wb).Count / float (Set.union wa wb).Count)

/// An article as the importer makes an item of it: its id, date, paper, headline, opening, and the albums it names.
/// Parts: the records Delpher cut off at a subheading (receptie.json, "delen"): their OCR is part of the text.
type Article =
    { Id: string; Urn: string; Date: string; Paper: string; Head: string; Opening: string; Albums: int list; Event: bool
      Parts: string list }

/// A link as the file holds it.
type Link = { Artikel: string; Album: int; Relatie: string; Grond: string; Door: string }

let private urnOf (url: string) =
    let m = Regex.Match((if isNull url then "" else url), @"urn=([^&]+)")
    if m.Success then m.Groups[1].Value else ""

let private str (e: JsonElement) (name: string) =
    match e.TryGetProperty name with
    | true, v when v.ValueKind = JsonValueKind.String -> v.GetString() |> Option.ofObj |> Option.defaultValue ""
    | _ -> ""

let private strs (e: JsonElement) (name: string) =
    match e.TryGetProperty name with
    | true, v when v.ValueKind = JsonValueKind.Array -> [ for x in v.EnumerateArray() -> x.GetString() |> Option.ofObj |> Option.defaultValue "" ]
    | _ -> []

let private flag (e: JsonElement) (name: string) =
    match e.TryGetProperty name with
    | true, v -> v.ValueKind = JsonValueKind.True
    | _ -> false

let private ints (e: JsonElement) (name: string) =
    match e.TryGetProperty name with
    | true, v when v.ValueKind = JsonValueKind.Array -> [ for x in v.EnumerateArray() -> x.GetInt32() ]
    | true, v when v.ValueKind = JsonValueKind.Number -> [ v.GetInt32() ]
    | _ -> []

let private load (path: string) =
    use doc = JsonDocument.Parse(File.ReadAllText path)
    [ for e in doc.RootElement.EnumerateArray() -> e.Clone() ]

let private text (x: JsonNode) (name: string) =
    match x[name] with
    | null -> ""
    | v -> v.ToString()

let private number (x: JsonNode) (name: string) =
    match x[name] with
    | null -> 0
    | v -> v.GetValue<int>()

/// The OCR text of an article, if it was fetched on this machine: the first of the dirs that has it.
let private ocrText (pages: string list) (urn: string) =
    match pages |> List.map (fun d -> Path.Combine(d, urn.Replace(':', '-') + ".ocr.xml")) |> List.tryFind File.Exists with
    | Some path -> Net.WebUtility.HtmlDecode(Regex.Replace(File.ReadAllText path, "<[^>]+>", " "))
    | None -> ""

let private cell (s: string) = Regex.Replace((if isNull s then "" else s), @"[\t\r\n]+", " ")

let private dirOf (path: string) =
    Path.GetDirectoryName(Path.GetFullPath path) |> Option.ofObj |> Option.defaultValue "."

let run (args: string list) : int =
    match args with
    | [] | ("-h" | "--help") :: _ ->
        printfn "%s" usage
        if args.IsEmpty then 1 else 0
    | profile :: rest ->
        let option name =
            match List.tryFindIndex ((=) name) rest with
            | Some i when i + 1 < rest.Length -> Some rest[i + 1]
            | _ -> None
        let source = Path.Combine(profile, "source")
        let pages =
            match [ for i in 0 .. rest.Length - 2 do if rest[i] = "--pages" then yield rest[i + 1] ] with
            | [] -> [ Path.Combine(source, "pages", "xml") ]
            | dirs -> dirs
        let pagesRoot = dirOf pages.Head
        let outPath = option "--uit" |> Option.defaultValue (Path.Combine(source, "koppelingen.json"))
        let reviewPath = option "--review" |> Option.defaultValue (Path.Combine(dirOf outPath, "koppelingen-review.tsv"))
        let albums =
            [ for f in [ "albums.json"; "albums-nl.json" ] do
                for a in load (Path.Combine(source, f)) -> (a.GetProperty "nr").GetInt32(), (str a "title", str a "artist") ]
            |> Map.ofList
        let known nrs = nrs |> List.filter albums.ContainsKey
        // the articles as the importer takes them: events first (they win), then the album round, one item per article
        let events = load (Path.Combine(source, "news-delpher-events.json")) |> List.filter (fun h -> not (noise (str h "Headline")))
        let eventUrns = events |> List.map (fun h -> urnOf (str h "Url")) |> set
        let articles =
            [ for h in events do
                let urn = urnOf (str h "Url")
                yield { Id = "krant:kb:" + urn; Urn = urn; Date = str h "Date"; Paper = str h "Paper"; Head = str h "Headline"
                        Opening = str h "Snippet"; Albums = known (ints h "AlbumNrs"); Event = true; Parts = [] }
              for h in load (Path.Combine(source, "news-delpher.json")) do
                let urn = urnOf (str h "Url")
                let nrs = known (ints h "AlbumNr")
                if not nrs.IsEmpty && not (noise (str h "Headline")) && not (eventUrns.Contains urn) then
                    yield { Id = "krant:kb:" + urn; Urn = urn; Date = str h "Date"; Paper = str h "Paper"; Head = str h "Headline"
                            Opening = ""; Albums = nrs; Event = false; Parts = [] }
              // the reception of a theme: an article about a band, tested against the band's albums
              let receptie = Path.Combine(source, "receptie.json")
              if File.Exists receptie then
                  use doc = JsonDocument.Parse(File.ReadAllText receptie)
                  for a in doc.RootElement.GetProperty("artikelen").EnumerateArray() do
                      let nrs = known (ints a "albums")
                      if str a "over" = "band" && not nrs.IsEmpty then
                          // a neutral headline of ours ("Uit een rubriek: ...") is no evidence of anything
                          yield { Id = "krant:kb:" + str a "urn"; Urn = str a "urn"; Date = str a "datum"; Paper = str a "krant"
                                  Head = (if flag a "kop_neutraal" then "" else str a "kop"); Opening = ""; Albums = nrs
                                  Event = false; Parts = strs a "delen" } ]
            |> List.distinctBy (fun a -> a.Urn)
        let ocrOf =
            articles
            |> List.map (fun a -> a.Id, String.Join(" ", (a.Urn :: a.Parts) |> List.map (ocrText pages)).Trim())
            |> Map.ofList
        let withOcr = ocrOf |> Map.filter (fun _ t -> t <> "") |> Map.count
        // what the file said so far: the person's decisions, and the test's lines
        let earlier = if File.Exists outPath then JsonNode.Parse(File.ReadAllText outPath) |> Option.ofObj else None
        let section (name: string) : JsonNode list =
            match earlier |> Option.bind (fun (n: JsonNode) -> n[name] |> Option.ofObj) with
            | Some(arr: JsonNode) -> [ for x in arr.AsArray() do match x with | null -> () | x -> yield x ]
            | None -> []
        let earlierLinks =
            [ for x in section "koppelingen" ->
                { Artikel = text x "artikel"; Album = number x "album"; Relatie = text x "relatie"; Grond = text x "grond"; Door = text x "door" } ]
        let handLinks = earlierLinks |> List.filter (fun l -> l.Door = "hand")
        let earlierTest = earlierLinks |> List.filter (fun l -> l.Door = "toets") |> List.map (fun l -> (l.Artikel, l.Album), l) |> Map.ofList
        let handDoubles = [ for x in section "dubbel" do if text x "door" = "hand" then yield text x "artikel", text x "zelfdeAls", text x "grond" ]
        let isHand (id: string) (nr: int) = handLinks |> List.exists (fun l -> l.Artikel = id && l.Album = nr)
        // a single word of a title counts only when it is rare in the articles about other albums: in at most 1 in 50
        let wordsOf =
            articles
            |> List.map (fun a -> a.Id, set ((norm (a.Head + " " + a.Opening + " " + Map.find a.Id ocrOf)).Split(' ', StringSplitOptions.RemoveEmptyEntries)))
            |> Map.ofList
        let rare (nr: int) (word: string) =
            let elsewhere = articles |> List.filter (fun b -> not (List.contains nr b.Albums) && (Map.find b.Id wordsOf).Contains word) |> List.length
            float elsewhere <= max 2.0 (0.02 * float articles.Length)
        let test (art: Article) (ocr: string) (nr: int) =
            let title, artist = albums[nr]
            let short = norm (art.Head + " " + art.Opening)
            let full = norm (art.Head + " " + art.Opening + " " + ocr)
            let shortWords = written (art.Head + " " + art.Opening)
            let fullWords = written (art.Head + " " + art.Opening + " " + ocr)
            let found keys = keys |> List.filter (has full)
            let phrases, names = artistKeys artist
            let artistFound = found phrases @ (names |> List.filter (asName fullWords))
            let titlePhrases, titleWords = titleKeys title artist
            // one word of a longer title says little on its own ("within", "unknown", "theatre"): it takes two of them
            let wordsFound = found titleWords |> List.filter (rare nr)
            let wordsFound = if (norm title).Contains ' ' && List.length wordsFound < 2 then [] else wordsFound
            let titleFound = found titlePhrases @ wordsFound
            let label kind (keys: string list) =
                let inShort k = has short k && (List.contains k phrases || not (List.contains k names) || asName shortWords k)
                let where = if keys |> List.exists inShort then "kop of opening" else "OCR"
                sprintf "%s in %s: %s" kind where (String.Join(", ", keys))
            let link relation ground = Ok { Artikel = art.Id; Album = nr; Relatie = relation; Grond = ground; Door = "toets" }
            match titleFound, artistFound with
            | (_ :: _ as t), _ -> link "about" (label "titel" t)
            | [], (_ :: _ as a) -> link "about-artist" (label "artiest" a)
            | [], [] when art.Event ->
                link "same-moment" ("gekozen bij de gebeurtenis; titel en artiest niet in het stuk" + (if ocr = "" then " (geen OCR hier)" else ""))
            | [], [] -> Error(if ocr = "" then "titel en artiest niet in de kop, en geen OCR hier" else "titel en artiest niet in kop, opening of OCR")
        let results =
            [ for art in articles do
                let ocr = Map.find art.Id ocrOf
                for nr in art.Albums do
                    if not (isHand art.Id nr) then
                        match earlierTest.TryFind((art.Id, nr)) with
                        | Some e when ocr = "" -> yield art, nr, Ok e
                        | _ -> yield art, nr, test art ocr nr ]
        let links =
            handLinks @ [ for _, _, r in results do match r with | Ok l -> yield l | Error _ -> () ]
            |> List.sortBy (fun l -> l.Artikel, l.Album)
        let without = [ for art, nr, r in results do match r with | Error why -> yield art, nr, why | Ok _ -> () ]
        // the same story in two papers
        let pageImage (urn: string) = File.Exists(Path.Combine(pagesRoot, urn.Replace(':', '-') + ".jpg"))
        let dateOf (a: Article) = DateTime.Parse(a.Date, CultureInfo.InvariantCulture)
        let clusters (group: Article list) =
            match group |> List.sortBy (fun a -> a.Date, a.Id) with
            | [] -> []
            | first :: others ->
                others
                |> List.fold (fun (acc: Article list list) a ->
                    match acc with
                    | (last :: _ as current) :: older when (dateOf a - dateOf last).TotalDays <= 3.0 -> (a :: current) :: older
                    | _ -> [ a ] :: acc) [ [ first ] ]
        let doubles =
            articles
            |> List.filter (fun a -> (norm a.Head).Length >= 8)
            |> List.groupBy (fun a -> norm a.Head)
            |> List.collect (fun (_, group) ->
                [ for cluster in clusters group do
                    if cluster.Length >= 2 then
                        let keep = cluster |> List.minBy (fun a -> not (isNational a.Paper), not (pageImage a.Urn), a.Date, a.Id)
                        for a in cluster do
                            if a.Id <> keep.Id then
                                let sim = similarity (Map.find a.Id ocrOf) (Map.find keep.Id ocrOf)
                                if sim |> Option.forall (fun s -> s >= 0.3) then
                                    let share = match sim with | Some s -> sprintf ", %.0f%% van de woorden gelijk" (100.0 * s) | None -> ""
                                    let why =
                                        if isNational keep.Paper && not (isNational a.Paper) then "de landelijke krant"
                                        elif pageImage keep.Urn && not (pageImage a.Urn) then "die met een paginabeeld"
                                        else "de eerste"
                                    yield a.Id, keep.Id, sprintf "zelfde kop als %s van %s%s; blijft: %s" keep.Paper keep.Date share why ])
            |> List.filter (fun (d, _, _) -> not (handDoubles |> List.exists (fun (h, _, _) -> h = d)))
        let allDoubles = (handDoubles |> List.map (fun (d, k, g) -> d, k, g, "hand")) @ (doubles |> List.map (fun (d, k, g) -> d, k, g, "toets")) |> List.sort
        // the file, in a fixed order, so that a run without changes leaves it as it was
        let root = JsonObject()
        root["toelichting"] <- JsonValue.Create(
            "De grond van elke koppeling krantenartikel -> album in de Fonos-bundel, gemaakt door bg-tools koppelingen " +
            "(door: toets) of door een mens (door: hand; die blijven staan, ook als de toets opnieuw draait). " +
            "about = gaat over het album (de titel staat erin), about-artist = over de artiest (de titel niet), " +
            "same-moment = bij een gebeurtenis gekozen, rond dit moment; weg = met de hand weggehaald. Titus, 27-11-2026: " +
            "geen terugval naar de eerste drie albums van het jaar. zonderBand: uit de albumronde, titel en artiest niet " +
            "gevonden; de importer laat die artikelen weg, net als het tweede van een dubbel.")
        let arr = JsonArray()
        for l in links do
            let o = JsonObject()
            o["artikel"] <- JsonValue.Create l.Artikel
            o["album"] <- JsonValue.Create l.Album
            o["relatie"] <- JsonValue.Create l.Relatie
            o["grond"] <- JsonValue.Create l.Grond
            o["door"] <- JsonValue.Create l.Door
            arr.Add o
        root["koppelingen"] <- arr
        let dub = JsonArray()
        for d, k, g, door in allDoubles do
            let o = JsonObject()
            o["artikel"] <- JsonValue.Create d
            o["zelfdeAls"] <- JsonValue.Create k
            o["grond"] <- JsonValue.Create g
            o["door"] <- JsonValue.Create door
            dub.Add o
        root["dubbel"] <- dub
        let zb = JsonArray()
        for art, nr, why in without |> List.sortBy (fun (a, n, _) -> a.Id, n) do
            let o = JsonObject()
            o["artikel"] <- JsonValue.Create art.Id
            o["album"] <- JsonValue.Create nr
            o["kop"] <- JsonValue.Create art.Head
            o["reden"] <- JsonValue.Create why
            zb.Add o
        root["zonderBand"] <- zb
        let options =
            JsonSerializerOptions(WriteIndented = true, NewLine = "\n", Encoder = Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping)
        File.WriteAllText(outPath, root.ToJsonString options + "\n", UTF8Encoding false)
        // the table to read along
        let byId = articles |> List.map (fun a -> a.Id, a) |> Map.ofList
        let albumText nr = match albums.TryFind nr with | Some(t, ar) -> sprintf "%d %s - %s" nr ar t | None -> string nr
        let row (id: string) (album: string) (relation: string) (ground: string) (door: string) =
            let a = byId.TryFind id
            let get f = a |> Option.map f |> Option.defaultValue ""
            String.Join("\t", [ id; get (fun a -> a.Date); get (fun a -> a.Paper); get (fun a -> a.Head); album; relation; ground; door ] |> List.map cell)
        let lines =
            [ yield "artikel\tdatum\tkrant\tkop\talbum\trelatie\tgrond\tdoor"
              for l in links do
                  yield row l.Artikel (albumText l.Album) l.Relatie l.Grond l.Door
              for art, nr, why in without do
                  yield row art.Id (albumText nr) "(geen: weggelaten)" why "toets"
              for d, k, g, door in allDoubles do
                  yield row d "" ("dubbel van " + k) g door ]
        File.WriteAllLines(reviewPath, lines, UTF8Encoding true)
        let count rel = links |> List.filter (fun l -> l.Relatie = rel) |> List.length
        printfn "%d artikelen uit Delpher in de bundel (%d met OCR hier), %d koppelingen naar een album: about %d, about-artist %d, same-moment %d, weg %d (met de hand %d)"
            articles.Length withOcr links.Length (count "about") (count "about-artist") (count "same-moment") (count "weg") handLinks.Length
        printfn "zonder band: %d (de importer laat ze weg); dubbel: %d (de importer houdt er één kaart van over)" without.Length allDoubles.Length
        for art, nr, why in without do
            printfn "  zonder band: %s %s | %s | %s (%s)" art.Date art.Paper art.Head (albumText nr) why
        for d, _, g, door in allDoubles do
            printfn "  dubbel (%s): %s, %s" door d g
        printfn "geschreven: %s en %s" outPath reviewPath
        if withOcr = 0 then
            eprintfn "let op: geen OCR gevonden in %s: de toets las alleen koppen en openingen" (String.Join(", ", pages))
        0
