// Everything the bundle links to each album sleeve, as a workbook for a rights assessment.
//
//     bg-tools hoes-koppelingen profiles/beeldengeluid <out.xlsx>
//
// Reads <profile>/data (items.json, manifest.json) and <profile>/source (albums*.json for the editorial
// number, covers/ for the image size). Three sheets: Leeswijzer, Hoezen (one row per sleeve),
// Koppelingen (one row per sleeve x linked item). The counts on Hoezen are formulas over Koppelingen.
//
// The F# version of tools/hoes_koppelingen.py, a subcommand of bg-tools:
//     dotnet run --project tools/BeeldEnGeluid.Tools -c Release -- hoes-koppelingen <profile> <out.xlsx>
//     tools/BeeldEnGeluid.Tools/bin/Release/net10.0/bg-tools hoes-koppelingen <profile> <out.xlsx>
// The same workbook, written with ClosedXML instead of openpyxl, with the image sizes read by SkiaSharp
// instead of PIL.
module HoesKoppelingen

open System
open System.Globalization
open System.IO
open System.Text
open System.Text.Json
open ClosedXML.Excel
open SkiaSharp

let usage = "usage: bg-tools hoes-koppelingen <profile> <out.xlsx>"

// ---- the bundle ---------------------------------------------------------------------------------------

/// An item of items.json; Links holds the ids the item links to, Relations the relation of each link
type Item =
    { Id: string; Kind: string; Title: string; Creator: string; Date: string; Summary: string; Url: string
      MediaFile: string; Fields: Map<string, string>; Links: string list; Relations: Map<string, string> }

/// A cell of the workbook
type Cell =
    | Str of string
    | Num of float
    | Formula of string

/// Reads a JSON file (strict UTF-8) with `read`; an error names the file
let readJson (path: string) (read: JsonElement -> 'T) =
    try
        use doc = JsonDocument.Parse(File.ReadAllText(path, UTF8Encoding(false, true)))
        read doc.RootElement
    with
    | :? FileNotFoundException
    | :? DirectoryNotFoundException -> failwithf "%s: no such file" path
    | e -> failwithf "%s: %s" path e.Message

/// A member as text: "" when it is missing or null, the JSON text of a number
let text (name: string) (e: JsonElement) =
    match e.TryGetProperty name with
    | true, value -> value.ToString()
    | _ -> ""

/// The same for a member that every entry has
let required (name: string) (e: JsonElement) =
    if fst (e.TryGetProperty name) then text name e else failwithf "an entry without '%s'" name

/// An item. The bundle leaves out what is unknown (a date, say), so only the id, the kind and link targets
/// have to be there.
let readItem (e: JsonElement) =
    let fields =
        match e.TryGetProperty "fields" with
        | true, f when f.ValueKind <> JsonValueKind.Null -> Map [ for p in f.EnumerateObject() -> p.Name, p.Value.ToString() ]
        | _ -> Map.empty
    let links =
        match e.TryGetProperty "links" with
        | true, l when l.ValueKind <> JsonValueKind.Null -> [ for link in l.EnumerateArray() -> required "targetId" link, text "relation" link ]
        | _ -> []
    { Id = required "id" e; Kind = required "kind" e; Title = text "title" e; Creator = text "creator" e; Date = text "date" e
      Summary = text "summary" e; Url = text "url" e; MediaFile = text "mediaFile" e; Fields = fields
      Links = List.map fst links; Relations = Map.ofList links }

/// A field of an item, "" when it has none
let field (name: string) (item: Item) =
    item.Fields.TryFind name |> Option.defaultValue ""

/// Artist and title as the editorial lists and the bundle both have them, apart from case and outer spaces
let titleKey (artist: string) (title: string) =
    artist.Trim().ToLowerInvariant(), title.Trim().ToLowerInvariant()

/// The editorial number of every album (source/albums*.json), by artist + title; albums-nl.json wins
let readNumbers (profile: string) =
    let read (albums: JsonElement) =
        [ for a in albums.EnumerateArray() ->
              let nr =
                  match a.TryGetProperty "nr" with
                  | true, n when n.ValueKind = JsonValueKind.Number -> Num(n.GetDouble())
                  | _ -> Str(required "nr" a)
              titleKey (required "artist" a) (required "title" a), nr ]
    [ "albums.json"; "albums-nl.json" ]
    |> List.map (fun name -> Path.Combine(profile, "source", name))
    |> List.filter File.Exists
    |> List.collect (fun path -> readJson path read)
    |> Map.ofList

// ---- what the workbook says about an item -------------------------------------------------------------

let startsWith (prefix: string) (s: string) = s.StartsWith(prefix, StringComparison.Ordinal)

/// What a linked item is, in the words a lawyer needs: a real quotation or an editorial text.
let kindOf (item: Item) =
    let bron = field "bron" item
    if item.Kind = "movement" then "Stroming (redactionele tekst)"
    elif item.Kind = "schakel" then "Medewerker of groep (redactionele zin)"
    elif startsWith "krant:kb:" item.Id then "Krantenartikel (Delpher, KB)"
    elif startsWith "Redactionele samenvatting in krantenstijl" bron then "Redactionele nieuwskaart (geen citaat)"
    elif startsWith "Publieke gebeurtenis" bron then "Tijdlijn-gebeurtenis (redactionele samenvatting)"
    else "Nieuws (overig)"

/// The relation of the link between an album and a linked item, whichever of the two holds it
let relationOf (album: Item) (item: Item) =
    match album.Relations.TryFind item.Id with
    | Some r -> r
    | None -> item.Relations.TryFind album.Id |> Option.defaultValue ""

/// What a link says, in words. Since 27-11-2026 a news item links to an album only on a ground
/// (source/koppelingen.json, bg-tools koppelingen); an album links to a person or group (a "schakel")
/// by the role in source/schakels.json.
let relationLabel (relation: string) =
    match relation with
    | "part-of" -> "stroming van dit album"
    | "about" -> "gaat over dit album"
    | "about-artist" -> "over de artiest"
    | "same-moment" -> "rond dit moment (bij een gebeurtenis gekozen)"
    | "context-of" -> "context (oude koppeling, ook op alleen het jaar)"
    | "tekst" -> "schreef tekst op dit album"
    | "muziek" -> "schreef muziek op dit album"
    | "productie" -> "producent van dit album"
    | "lid" -> "lid van de groep die dit album maakte"
    | "label" -> "platenlabel van dit album"
    | r -> r

/// "album:mb:<key>" gives ("mb", "<key>")
let idParts (album: Item) =
    match album.Id.Split(':', 3) with
    | [| _; kind; rest |] -> kind, rest
    | [| _; kind |] -> kind, ""
    | _ -> "", ""

/// The source key in an album id, as the column Sleutel names it
let keyOf (album: Item) =
    let kind, rest = idParts album
    let labels = Map [ "mb", "MusicBrainz release-group "; "mw", "Muziekweb "; "dc", "Discogs "; "x", "eigen sleutel " ]
    defaultArg (labels.TryFind kind) "" + rest

/// Width and height from the image header
let imageSize (path: string) =
    use codec = SKCodec.Create path
    if isNull codec then failwithf "%s: not an image that SkiaSharp can read" path
    codec.Info.Width, codec.Info.Height

/// Where the sleeve image came from. The importer does not record it; it tries the Cover Art Archive
/// (always 250 px wide), then Muziekweb (400 px), then Discogs, so the id type and the width tell.
/// Also the size as the workbook shows it.
let coverSource (profile: string) (album: Item) =
    let path = Path.Combine(profile, "source", "covers", album.MediaFile)
    let w, h = if File.Exists path then imageSize path else (0, 0)
    let source =
        match fst (idParts album), w with
        | "mw", _ -> "Muziekweb"
        | "dc", _ -> "Discogs"
        | _, 250 -> "Cover Art Archive (MusicBrainz)"
        | _, 400 -> "Muziekweb"
        | _ -> "Discogs of handmatig (afgeleid)"
    source, $"{w} × {h}"

/// The year the date starts with
let year (album: Item) =
    match Int32.TryParse(album.Date[..3], NumberStyles.Integer, CultureInfo.InvariantCulture) with
    | true, y -> Num(float y)
    | _ -> failwithf "%s: the date '%s' does not start with a year" album.Id album.Date

/// The text the screen shows for a linked item
let screenText (item: Item) =
    let text = if startsWith "krant:kb:" item.Id && item.Summary = "" then "(alleen de kop)" else item.Summary
    let artists = field "artiesten" item
    if item.Kind = "movement" && artists <> "" then text + " — Artiesten: " + artists else text

/// Whether the screen shows the newspaper page as an image
let pageImage (item: Item) =
    if field "pagina" item = "" then "nee"
    elif field "rechten" item = "vrij" then "hele pagina"
    else "thumbnail"

/// The items linked to an album: what the album links to (its movement), then the items that link to the
/// album (news), each in bundle order
let linkedItems (items: Item list) (albums: Item list) =
    let byId = items |> List.map (fun i -> i.Id, i) |> Map.ofList
    let albumIds = albums |> List.map (fun a -> a.Id) |> set
    let pairs =
        [ for a in albums do
              for target in a.Links do
                  match byId.TryFind target with
                  | Some item -> a.Id, item
                  | None -> ()
          for item in items do
              if item.Kind <> "album" then
                  for target in item.Links do
                      if albumIds.Contains target then target, item ]
    let byAlbum = pairs |> List.groupBy fst |> Map.ofList
    fun (album: Item) -> byAlbum.TryFind album.Id |> Option.map (List.map snd) |> Option.defaultValue []

// ---- the workbook -------------------------------------------------------------------------------------

let font (size: float) (bold: bool) (c: IXLCell) =
    c.Style.Font.FontName <- "Arial"
    c.Style.Font.FontSize <- size
    c.Style.Font.Bold <- bold

let wrap (c: IXLCell) =
    c.Style.Alignment.WrapText <- true
    c.Style.Alignment.Vertical <- XLAlignmentVerticalValues.Top

/// Arial 10, wrapped at the top of the cell: all text below the headers
let body (bold: bool) (c: IXLCell) =
    font 10.0 bold c
    wrap c

/// Bold white Arial on blue
let header (c: IXLCell) =
    font 10.0 true c
    c.Style.Font.FontColor <- XLColor.FromHtml "#FFFFFF"
    c.Style.Fill.BackgroundColor <- XLColor.FromHtml "#2433F0"

/// The width as the file stores it; ClosedXML adds 0.710625 when it saves
let setWidth (ws: IXLWorksheet) (column: int) (width: float) = ws.Column(column).Width <- width - 0.710625

/// An empty text leaves the cell empty. ClosedXML takes a leading ' the way Excel's input line does (it drops
/// it and sets a quote prefix), so a text such as "'Radar Love' van ..." gets an extra quote to drop.
let write (c: IXLCell) (value: Cell) =
    match value with
    | Str "" -> ()
    | Str s when s.StartsWith '\'' ->
        let quoted = "'" + s
        c.Value <- quoted
        c.Style.IncludeQuotePrefix <- false
    | Str s -> c.Value <- s
    | Num n -> c.Value <- n
    | Formula f -> c.FormulaA1 <- f

/// A sheet with its header row in white on blue, the column widths and the first row frozen
let addSheet (wb: XLWorkbook) (name: string) (columns: (string * float) list) =
    let ws = wb.Worksheets.Add name
    columns
    |> List.iteri (fun i (title, width) ->
        let c = ws.Cell(1, i + 1)
        write c (Str title)
        header c
        wrap c
        setWidth ws (i + 1) width)
    ws.SheetView.FreezeRows 1
    ws

/// The rows from row 2 on, in Arial and wrapped, and an auto-filter over the table
let addRows (ws: IXLWorksheet) (columns: int) (rows: Cell list list) =
    rows |> List.iteri (fun r row -> row |> List.iteri (fun col value -> write (ws.Cell(r + 2, col + 1)) value))
    for r in 2 .. rows.Length + 1 do
        for col in 1..columns do
            body false (ws.Cell(r, col))
    ws.Range(1, 1, rows.Length + 1, columns).SetAutoFilter() |> ignore

// ---- the sheets ---------------------------------------------------------------------------------------

/// Hoezen: one row per sleeve; the counts are formulas over the rows of Koppelingen
let addHoezen (wb: XLWorkbook) (nr: Item -> Cell) (linked: Item -> Item list) (albums: Item list) covers linkCount =
    let ws =
        addSheet wb "Hoezen"
            [ "Nr", 6.0; "Artiest", 24.0; "Album", 30.0; "Jaar", 7.0; "Themalijn", 22.0; "Genre", 16.0
              "Tekst bij de hoes (op het scherm)", 60.0; "Doorklik / QR", 34.0; "Sleutel", 34.0; "Bron hoesafbeelding", 26.0
              "Afbeelding (px)", 12.0; "Stromingen waar de hoes bij hoort", 34.0; "Krantenartikelen (Delpher)", 14.0
              "Redactionele nieuwskaarten", 14.0; "Tijdlijn-gebeurtenissen", 14.0; "Totaal gekoppeld", 10.0 ]
    let idHeader = ws.Cell(1, 17) // added last, without the wrapping of the other headers
    write idHeader (Str "Item-id")
    header idHeader
    setWidth ws 17 46.0
    let aboutHeader = ws.Cell(1, 18) // after the id, so that the formulas of the other columns stay as they were
    write aboutHeader (Str "Waarvan over dit album")
    header aboutHeader
    wrap aboutHeader
    setWidth ws 18 14.0
    let last = linkCount + 1
    let aboutLabel = relationLabel "about"
    addRows ws 18
        [ for i, (a, (source, size)) in List.indexed (List.zip albums covers) ->
              let r = i + 2
              let countIfs label =
                  Formula $"=COUNTIFS(Koppelingen!$L$2:$L${last},$Q{r},Koppelingen!$E$2:$E${last},\"{label}\")"
              // an album can belong to more than one movement (Pornography: Gothic & darkwave and U2)
              let movements = linked a |> List.filter (fun l -> l.Kind = "movement") |> List.map _.Title |> String.concat "; "
              [ nr a; Str a.Creator; Str a.Title; year a; Str(field "themalijn" a); Str(field "genre" a); Str a.Summary
                Str a.Url; Str(keyOf a); Str source; Str size; Str movements
                countIfs "Krantenartikel (Delpher, KB)"; countIfs "Redactionele nieuwskaart (geen citaat)"
                countIfs "Tijdlijn-gebeurtenis (redactionele samenvatting)"
                Formula $"=COUNTIF(Koppelingen!$L$2:$L${last},$Q{r})"; Str a.Id
                Formula $"=COUNTIFS(Koppelingen!$L$2:$L${last},$Q{r},Koppelingen!$N$2:$N${last},\"{aboutLabel}\")" ] ]

/// Koppelingen: one row per sleeve x linked item
let addKoppelingen (wb: XLWorkbook) (nr: Item -> Cell) (links: (Item * Item) list) =
    let ws =
        addSheet wb "Koppelingen"
            [ "Nr", 6.0; "Artiest", 24.0; "Album", 30.0; "Jaar", 7.0; "Soort gekoppelde informatie", 30.0; "Datum", 12.0
              "Kop / titel", 44.0; "Tekst op het scherm", 70.0; "Bron (zoals vermeld)", 40.0; "Link", 44.0
              "Krantenpagina als beeld", 12.0; "Item-id van de hoes", 46.0; "Item-id van het gekoppelde item", 46.0
              "Relatie (wat de koppeling zegt)", 30.0 ]
    addRows ws 14
        [ for a, item in links ->
              [ nr a; Str a.Creator; Str a.Title; year a; Str(kindOf item); Str item.Date; Str item.Title
                Str(screenText item); Str(field "bron" item); Str item.Url; Str(pageImage item); Str a.Id; Str item.Id
                Str(relationLabel (relationOf a item)) ] ]

/// Leeswijzer, the first sheet: per line a bold label and its text
let addLeeswijzer (wb: XLWorkbook) (created, itemCount) (items: Item list) (albums: Item list) links covers =
    let itemsOf kind = items |> List.filter (fun i -> i.Kind = kind) |> List.length
    let movements, news = itemsOf "movement", itemsOf "news"
    // a kind of linked information, with its count
    let kindLine kind text =
        kind, $"{links |> List.filter (fun (_, item) -> kindOf item = kind) |> List.length} koppelingen. " + text
    let sources = covers |> List.countBy fst |> List.sortByDescending snd
    let origins = sources |> List.map (fun (s, n) -> $"{s}: {n}") |> String.concat "; "
    let themalijnen = albums |> List.map (field "themalijn") |> List.distinct |> List.length
    let relations = links |> List.map (fun (a, item) -> relationOf a item)
    let grounded = relations |> List.exists (fun r -> r = "about" || r = "about-artist" || r = "same-moment")
    let relationCounts =
        relations
        |> List.countBy relationLabel
        |> List.sortByDescending snd
        |> List.map (fun (label, n) -> $"{label}: {n}")
        |> String.concat "; "
    let lines =
        [ "Interactieve installatie Fonos — wat er aan elke platenhoes is gekoppeld", ""
          "Stand",
          $"Databundel van {created} ({itemCount} items: {albums.Length} hoezen, {movements} stromingen, {news} nieuwsitems). "
          + "Dit is de demo-inhoud; de definitieve selectie volgt uit de curatie."
          "", ""
          "Wat een bezoeker bij een hoes ziet",
          "De hoes zelf op de tijdlijn, klein. Na aantikken tilt de hoes uit de wand met titel, artiest, jaar en de tekst uit de kolom 'Tekst bij de hoes'. "
          + "Daaromheen verschijnt 'de dwaal': hoogstens acht kaarten en hoezen, elk met een lijn naar de hoes en een woord dat zegt waarom ze erbij horen "
          + "(bijvoorbeeld STROMING, GAAT OVER, OVER ANDRÉ HAZES, ZELFDE STROMING, LIJKT OP, OOK UIT 1959). De rest van de wand ligt dan onder een sluier. "
          + "Wat erbij komt, is van twee soorten. Ten eerste de gekoppelde items van het tabblad Koppelingen: krantenstukken met kop en datum, de stroming met haar tekst, medewerkers. "
          + "Ten tweede wat de installatie bij het tonen kiest en dat dus niet op dat tabblad staat: andere hoezen uit dezelfde stroming of uit hetzelfde jaar, "
          + "en hoezen of stromingen van hetzelfde of een verwant genre (LIJKT OP). Zo'n andere hoes staat er klein bij, met alleen dat ene woord eronder. "
          + "Een hoes zonder koppelingen krijgt alleen de tweede soort. Een tik op een kaart of hoes maakt die het nieuwe midden. "
          + "Nog een tik op de opgetilde hoes geeft de volledige weergave: de hoes schermvullend, met themalijn, genre, tekst en een QR-code naar de pagina van het album "
          + "bij Muziekweb of Discogs (kolom 'Doorklik / QR'). De gekoppelde items staan daarnaast zelf op dezelfde tijdlijn, bij hun eigen datum; "
          + "een aangetikt krantenstuk toont krant en datum."
          "Tabblad Hoezen",
          $"Eén regel per hoes ({albums.Length}). De telkolommen zijn formules over het tabblad Koppelingen. 'Waarvan over dit album' "
          + "telt de koppelingen die volgens hun grond over het album zelf gaan (kolom Relatie op het tabblad Koppelingen)."
          "Tabblad Koppelingen",
          $"Eén regel per koppeling tussen een hoes en een ander item ({links.Length} regels). Een hoes zonder regels heeft alleen zijn eigen tekst."
          "", ""
          "Soorten gekoppelde informatie", ""
          kindLine "Stroming (redactionele tekst)" "Eigen samenvatting van een muziekstroming, naar de Tijdlijn Nederlandse Muziekgeschiedenis of zelf geschreven (Gothic & darkwave; het veld bron zegt welke). Geen citaat."
          kindLine "Krantenartikel (Delpher, KB)" ("Echte krantenkop uit Delpher, met krant en datum en een link naar de KB. "
              + "Uitzondering: bij een stuk uit een rubriek (een lijst met recensies of tips) is de kop van ons, 'Uit een rubriek: <band>'; het citaat eronder komt uit de krant. "
              + "Volgens het antwoord van de jurist van de KB (19-10-2026): een beschermd artikel met kop, tekst tot 150 tekens en een thumbnail van de pagina tot 200 x 200 pixels, een rechtenvrij artikel met de hele pagina. Daarvoor is een standaardcontract tussen Beeld & Geluid en de KB nodig.")
          kindLine "Redactionele nieuwskaart (geen citaat)" ("Door ons geschreven kop en korte tekst in krantenstijl over het album. "
              + "Dit is GEEN citaat uit een bestaande krant; op het scherm staat als bron 'Redactionele samenvatting in krantenstijl — te vervangen door Delpher-citaat'. Bedoeld om te vervangen door echte Delpher-artikelen.")
          kindLine "Tijdlijn-gebeurtenis (redactionele samenvatting)" "Publieke gebeurtenis uit het jaar van het album, in eigen woorden samengevat."
          kindLine "Medewerker of groep (redactionele zin)" ("Een persoon of groep die aan het album meewerkte (tekst, muziek, productie, lid, label), met één zin van ons, nagekeken tegen de bron. "
              + "Naam, rol en lidmaatschap zijn feitelijke gegevens uit MusicBrainz of Wikidata (CC0). Geen citaat. Zo'n kaart staat niet op de wand, alleen in de dwaal; "
              + "zijn drie of meer medewerkers met dezelfde rol lid van één groep, dan toont de dwaal één kaart van die groep (bijvoorbeeld 'MUZIEK: VIJF LEDEN').")
          "", ""
          "Herkomst van de hoesafbeeldingen",
          origins + ". De importer legt de bron niet per hoes vast; "
          + "de kolom is afgeleid uit de sleutel en de afmeting (Cover Art Archive levert 250 px breed, Muziekweb 400 px). De bestanden zijn klein (kolom 'Afbeelding (px)'), maar in de volledige weergave wordt de hoes vergroot tot de hoogte van het scherm."
          "Hoe de koppelingen ontstaan",
          (if grounded then
               "Stroming: redactioneel toegewezen per album. Nieuws: alleen met een grond, die in de kolom Relatie op het tabblad Koppelingen staat: "
               + "'gaat over dit album' (de titel staat in het artikel), 'over de artiest' (de artiest wel, de titel niet: een concert, een andere plaat) "
               + "of 'rond dit moment' (bij een gebeurtenis gekozen, zonder naam in het artikel). De grond komt uit kop, opening en tekst van het "
               + "artikel (bg-tools koppelingen) en is met de hand bij te sturen. Sinds 27-11-2026 is er geen koppeling meer op alleen het jaar. "
               + "Medewerkers: uit de credits van een uitgave in MusicBrainz, elk met een grond (source/schakels.json)."
           else
               "Stroming: redactioneel toegewezen per album. Nieuws: gekoppeld aan het album waar het over gaat (Delpher-zoekactie op artiest en titel rond de "
               + "releasedatum, automatisch gefilterd op ruis; redactionele kaarten per album geschreven) of aan albums uit hetzelfde jaar (tijdlijn-gebeurtenissen).")
          "Relaties", relationCounts
          "Nog niet in dit overzicht",
          $"De {themalijnen} themalijnen (verhaallijnen door de collectie) en de stromingen zelf hebben geen eigen afbeelding. "
          + "De hoezen en stromingen die de dwaal bij het tonen kiest (zelfde stroming, lijkt op, ook uit een jaar) staan niet op het tabblad Koppelingen."
          // the workbook keeps naming the Python script, as before
          "Gemaakt met", "bg-tools hoes-koppelingen (tools/BeeldEnGeluid.Tools) in de CollectionKit-repository; opnieuw te maken bij elke nieuwe bundel." ]
    let ws = wb.Worksheets.Add "Leeswijzer"
    setWidth ws 1 34.0
    setWidth ws 2 110.0
    lines
    |> List.iteri (fun i (label, text) ->
        write (ws.Cell(i + 1, 1)) (Str label)
        write (ws.Cell(i + 1, 2)) (Str text)
        body true (ws.Cell(i + 1, 1))
        body false (ws.Cell(i + 1, 2)))
    font 13.0 true (ws.Cell(1, 1))

// ---- the run ------------------------------------------------------------------------------------------

/// Counts as the original printed them, a Python dict: {'a': 1, 'b': 2}
let showCounts (counts: (string * int) list) =
    counts |> List.map (fun (k, n) -> $"'{k}': {n}") |> String.concat ", " |> sprintf "{%s}"

let writeWorkbook (profile: string) (out: string) =
    let items =
        readJson (Path.Combine(profile, "data", "items.json")) (fun root -> [ for e in root.EnumerateArray() -> readItem e ])
    let manifest =
        readJson (Path.Combine(profile, "data", "manifest.json")) (fun m -> (required "created" m)[..9], required "itemCount" m)
    let numbers = readNumbers profile
    let nr (album: Item) = numbers.TryFind(titleKey album.Creator album.Title) |> Option.defaultValue (Str "")
    let linked = linkedItems items (items |> List.filter (fun i -> i.Kind = "album"))
    let albums = items |> List.filter (fun i -> i.Kind = "album") |> List.sortBy (fun a -> a.Date, a.Creator, a.Title)
    let covers = albums |> List.map (coverSource profile)
    // one link per album x linked item: movements first, then by date
    let links =
        [ for a in albums do
              for item in linked a |> List.sortBy (fun i -> i.Kind <> "movement", i.Date) -> a, item ]

    use wb = new XLWorkbook()
    wb.FullCalculationOnLoad <- true // Excel computes the counts when it opens the file
    // printed as before: A4 (ClosedXML would write Letter) with openpyxl's margins
    wb.PageOptions.PaperSize <- XLPaperSize.A4Paper
    wb.PageOptions.Margins.SetTop(1.0).SetBottom(1.0).SetHeader(0.5).SetFooter(0.5) |> ignore
    addLeeswijzer wb manifest items albums links covers
    addHoezen wb nr linked albums covers links.Length
    addKoppelingen wb nr links
    do
        use file = File.Create out // like the original, this makes no missing folders
        wb.SaveAs file

    let kinds = links |> List.countBy (snd >> kindOf)
    let sources = covers |> List.countBy fst
    let withoutNr = albums |> List.filter (fun a -> nr a = Str "") |> List.length
    let relations = links |> List.countBy (fun (a, item) -> relationOf a item)
    printfn $"saved {out} | hoezen {albums.Length} | koppelingen {links.Length} {showCounts kinds} | relaties {showCounts relations} | zonder nr: {withoutNr} | bronnen {showCounts sources}"

/// The subcommand hoes-koppelingen. An error ends it with one line on stderr and exit code 1.
let run (args: string list) : int =
    try
        match args with
        | ("-h" | "--help") :: _ -> printfn "%s" usage; 0
        | profile :: out :: _ -> writeWorkbook profile out; 0
        | _ -> eprintfn "%s" usage; 1
    with e ->
        eprintfn "bg-tools hoes-koppelingen: %s" e.Message
        1
