using System.Globalization;
using System.Text.Json;
using CollectionKit.Core;
using CollectionKit.Processing;

// Beeld & Geluid MVP bundle builder (roadmap phase 1: curated albums + historical news context).
//
// Sources (all in --source dir):
//   albums.json           international canon (jazz demo set)
//   albums-nl.json        Dutch music history canon (levenslied → nederhop → dance)
//     Every album carries `nr` (the editorial number: unique across both files, never reused; the
//     other source files refer to an album by it) and ONE external key that becomes the bundle id:
//     `mbid` = MusicBrainz release-group → album:mb:<uuid>, else `muziekweb` = Muziekweb album id
//     (EBX0085) → album:mw:<id>, else `discogs` = Discogs master (m181126) or release (r8591)
//     → album:dc:<id>, else `key` = editorial slug → album:x:<slug>. `release` (optional) names
//     the MusicBrainz edition whose sleeve and year we show. See docs/stabiele-ids.md.
//   themalijnen.json      the ten theme lines of the editorial framework; albums carry "themalijn": key
//   timeline-events.json  parsed from the "Nederlandse Muziekgeschiedenis Tijdlijn" page:
//                         real news events (news_nl / news_intl) and music movements
//                         (music_nl / music_intl) with genre + key artists, 1951–2024. A movement may also
//                         name albums by their number (`albumNrs`): one album of an artist, not all of them.
//   eigen-stromingen.json movements we wrote ourselves (optional), in the same form, each with its own
//                         "bron" and the "thema" whose press the Explorer shows under it (Gothic & darkwave,
//                         Titus 28-11-2026).
//   discogs.config.json   {"token": "..."}: the personal access token of a Discogs account, for a sleeve
//                         that has to come from Discogs. Gitignored, never in git; without it Discogs
//                         refuses the call from 1 December 2026 (see Covers below).
//   verwante-genres.json  groups of related genres (optional, in git): "lijkt op" of an album or movement
//                         comes from its own and related genres (Titus 30-11-2026); see Similarity below.
//
// Item graph: albums link to their movement (artist match or album number, relation "part-of"). A newspaper article
// links to an album only on a ground, and the ground is the relation (source/koppelingen.json, in git,
// written by bg-tools koppelingen): "about" (the title is in the article), "about-artist" (the artist
// is, the title not) or "same-moment" (chosen with an event, no name in it); an editorial card about an
// album is "about". An article without a ground gets no album link, never the first albums of its year
// (Titus, 27-11-2026). News still links to the first two movements of its year ("context-of"). The
// timeline layout pins x to the date, so the result reads as the visual time-journey of the concept page.
//
// usage: --source <dir> --out <bundle dir> [--no-fetch]

var source = Arg("--source") ?? throw new ArgumentException("--source <dir> is required");
var output = Arg("--out") ?? throw new ArgumentException("--out <bundle dir> is required");
var fetchCovers = !args.Contains("--no-fetch");
// --albums-only: bundel met uitsluitend albums (geen nieuws/stromingen) — voor de juridische
// weergave richting rechtenorganisaties en als rechten-schone demovariant.
var albumsOnly = args.Contains("--albums-only");

var json = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
var albums = JsonSerializer.Deserialize<List<Album>>(File.ReadAllText(Path.Combine(source, "albums.json")), json)!;

// the album's fields; "belang" (0..1, the source's own weight: an iconic album) only when the source says so —
// the Explorer's guide and Density ranking read it
Dictionary<string, string> AlbumFields(Album album)
{
    var fields = new Dictionary<string, string> { ["themalijn"] = ThemeLabel(album), ["genre"] = album.Subgenre, ["jaar"] = album.Year.ToString() };
    if (album.Belang > 0f) fields["belang"] = album.Belang.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
    // a theme the album belongs to (gothic): the Explorer shows the theme's time line of the press under it
    if (album.Thema.Length > 0) fields["thema"] = album.Thema;
    return fields;
}
var albumsNlPath = Path.Combine(source, "albums-nl.json");
if (File.Exists(albumsNlPath))
    albums.AddRange(JsonSerializer.Deserialize<List<Album>>(File.ReadAllText(albumsNlPath), json)!);

// Identity before position (docs/stabiele-ids.md): the number is for people and for the other source
// files, the key is the id. Both must be unique, and every album needs a key — an album without one
// stops the build with the full list, it never falls back to something silent.
{
    var badNr = albums.Where(a => a.Nr <= 0).Select(a => $"{a.Artist} - {a.Title}").ToList();
    var dupNr = albums.GroupBy(a => a.Nr).Where(g => g.Count() > 1).Select(g => $"nr {g.Key}: {string.Join(" / ", g.Select(a => a.Title))}").ToList();
    var noKey = albums.Where(a => a.Mbid.Length == 0 && a.Muziekweb.Length == 0 && a.Discogs.Length == 0 && a.Key.Length == 0).Select(a => $"nr {a.Nr}: {a.Artist} - {a.Title}").ToList();
    var dupKey = albums.Where(a => a.Mbid.Length > 0 || a.Muziekweb.Length > 0 || a.Discogs.Length > 0 || a.Key.Length > 0)
        .GroupBy(AlbumKey).Where(g => g.Count() > 1).Select(g => $"{g.Key}: {string.Join(" / ", g.Select(a => $"nr {a.Nr}"))}").ToList();
    var problems = badNr.Select(p => "geen nr: " + p).Concat(dupNr.Select(p => "dubbel " + p))
        .Concat(noKey.Select(p => "geen sleutel (mbid, muziekweb, discogs of key): " + p)).Concat(dupKey.Select(p => "dubbele sleutel " + p)).ToList();
    if (problems.Count > 0)
        throw new InvalidDataException($"{problems.Count} albums zonder geldige identiteit:\n  " + string.Join("\n  ", problems));
    var editorial = albums.Where(a => a.Mbid.Length == 0 && a.Muziekweb.Length == 0 && a.Discogs.Length == 0).ToList();
    if (editorial.Count > 0)
        Console.WriteLine($"  let op: {editorial.Count} albums op een redactionele sleutel (geen MusicBrainz/Muziekweb/Discogs): "
            + string.Join(", ", editorial.Select(a => $"nr {a.Nr} {a.Title}")));
}
// Theme lines of the editorial framework (themalijnen.json): every album names one by key; the
// short label becomes the "themalijn" field, which the Explorer shows as its facet panel.
var themeLinesPath = Path.Combine(source, "themalijnen.json");
var themeLines = File.Exists(themeLinesPath)
    ? JsonSerializer.Deserialize<List<ThemeLine>>(File.ReadAllText(themeLinesPath), json)!.ToDictionary(t => t.Key)
    : [];
string ThemeLabel(Album album)
{
    if (themeLines.Count == 0 || string.IsNullOrEmpty(album.Themalijn))
        return "";
    return themeLines.TryGetValue(album.Themalijn, out var line)
        ? line.Kort
        : throw new InvalidDataException($"album nr {album.Nr} ({album.Title}): themalijn '{album.Themalijn}' staat niet in themalijnen.json");
}
var withoutLine = themeLines.Count == 0 ? 0 : albums.Count(a => string.IsNullOrEmpty(a.Themalijn));
if (withoutLine > 0)
    Console.WriteLine($"  let op: {withoutLine} albums zonder themalijn");

var events = JsonSerializer.Deserialize<List<TimelineEvent>>(File.ReadAllText(Path.Combine(source, "timeline-events.json")), json)!;
var news = albumsOnly ? [] : events.Where(e => e.Type.StartsWith("news")).ToList();
var movements = albumsOnly ? [] : events.Where(e => e.Type.StartsWith("music")).ToList();
// Our own movements (eigen-stromingen.json, in git) come after the timeline's: a news card of their year takes the
// timeline's movements as its context first.
var ownMovementsPath = Path.Combine(source, "eigen-stromingen.json");
if (!albumsOnly && File.Exists(ownMovementsPath))
    movements.AddRange(JsonSerializer.Deserialize<List<TimelineEvent>>(File.ReadAllText(ownMovementsPath), json)!);
Console.WriteLine($"{albums.Count} albums, {movements.Count} movements, {news.Count} news events");

// Related genres (verwante-genres.json, in git, optional): genre → every genre it shares a group with, itself
// included. Without the file "lijkt op" stays the distance rule for every item.
var relatedGenresPath = Path.Combine(source, "verwante-genres.json");
var relatedGenres = File.Exists(relatedGenresPath)
    ? JsonSerializer.Deserialize<GenreTable>(File.ReadAllText(relatedGenresPath), json)!.Groepen
        .SelectMany(g => g.Genres.SelectMany(a => g.Genres.Select(b => (a, b))))
        .ToLookup(p => p.a, p => p.b)
        .ToDictionary(l => l.Key, l => l.ToHashSet())
    : null;

// Real Delpher event articles (news-delpher-events.json, written by CollectionKit.Import.Delpher):
// loaded first, because an editorial card is retired the moment the real front page of that
// moment exists — one moment, one card, the words that were actually printed.
var eventHitsPath = Path.Combine(source, "news-delpher-events.json");
var eventHits = !albumsOnly && File.Exists(eventHitsPath)
    ? JsonSerializer.Deserialize<List<EventHit>>(File.ReadAllText(eventHitsPath), json)!
    : [];
var eventUrns = eventHits.Where(h => !IsNoiseHeadline(h.Headline)).Select(h => KbUrn(h.Url)).ToHashSet();
var replacedHeadlines = eventHits
    .Where(h => h.Snippet.Length > 0 && !IsNoiseHeadline(h.Headline))
    .SelectMany(h => h.Replaces ?? [])
    .Where(r => r.Length > 0)
    .Distinct()
    .ToList();
var retired = 0;
bool Replaced(string headline)
{
    var hit = replacedHeadlines.Any(r => headline.Contains(r, StringComparison.OrdinalIgnoreCase));
    if (hit) retired++;
    return hit;
}

// The ground of every newspaper → album link (source/koppelingen.json, in git). bg-tools koppelingen
// writes it from the headline, the opening and the OCR on the machine that fetched the pages, and keeps
// what a person decided ("door": "hand"; "relatie": "weg" takes a link away). It also lists the album
// round's articles without a ground ("zonderBand": left out) and the same story in a second paper
// ("dubbel": left out, the other stays). Without the file the links are as they were: all "context-of",
// also the first three albums of the year.
var groundsPath = Path.Combine(source, "koppelingen.json");
var haveGrounds = !albumsOnly && File.Exists(groundsPath);
var grounds = new Dictionary<(string Urn, int Album), string>();   // the relation per article and album
var groundless = new HashSet<(string Urn, int Album)>();           // tested, no ground found: no link
var doubles = new Dictionary<string, string>();                     // urn → the urn of the same story that stays
if (haveGrounds)
{
    static string UrnOf(string id) => id.StartsWith("krant:kb:") ? id["krant:kb:".Length..] : id;
    using var groundsDoc = JsonDocument.Parse(File.ReadAllText(groundsPath));
    var root = groundsDoc.RootElement;
    foreach (var link in root.GetProperty("koppelingen").EnumerateArray())
        grounds[(UrnOf(link.GetProperty("artikel").GetString() ?? ""), link.GetProperty("album").GetInt32())] =
            link.GetProperty("relatie").GetString() ?? "";
    if (root.TryGetProperty("zonderBand", out var without))
        foreach (var link in without.EnumerateArray())
            groundless.Add((UrnOf(link.GetProperty("artikel").GetString() ?? ""), link.GetProperty("album").GetInt32()));
    if (root.TryGetProperty("dubbel", out var sameStory))
        foreach (var pair in sameStory.EnumerateArray())
            if (pair.GetProperty("zelfdeAls").GetString() is { Length: > 0 } keep)
                doubles[UrnOf(pair.GetProperty("artikel").GetString() ?? "")] = UrnOf(keep);
    Console.WriteLine($"{grounds.Count} koppelingen nieuws → album met hun grond uit {groundsPath}");
}
else if (!albumsOnly)
    Console.WriteLine($"  let op: {groundsPath} ontbreekt: de koppelingen nieuws → album zijn zoals vroeger, alle \"context-of\" " +
                      "en ook de eerste drie albums van het jaar. Maak het bestand met bg-tools koppelingen.");
var untested = new List<string>();   // links of articles the file does not know yet (new hits)
var groundlessSkipped = 0;
// The relation of an article's link to an album, from the file; null = no link. A link the file does
// not know: from an event it stays (the query chose the album), from the album round it waits for the test.
string? Relation(string urn, int albumNr, bool chosenWithEvent)
{
    if (!haveGrounds)
        return "context-of";
    if (grounds.TryGetValue((urn, albumNr), out var relation))
        return relation == "weg" ? null : relation;
    if (groundless.Contains((urn, albumNr)))
        return null;
    untested.Add($"krant:kb:{urn} album {albumNr}");
    return chosenWithEvent ? "same-moment" : null;
}

// ── Covers (Cover Art Archive by key, Muziekweb by album id, Discogs by master/release; cached in source/covers) ───────────
// The cache is keyed by the album key, so "exists → skip" can only ever hit the same album. No loose
// title search any more: that found someone else's sleeve 5 times in 29 — a key or no sleeve.
var coversDir = Path.Combine(source, "covers");
Directory.CreateDirectory(coversDir);

// ── The printed pages behind the Delpher articles (source/pages, written by CollectionKit.Import.Delpher
//    --pages): every article gets its page thumbnail (media/) and its page as an unreadable background
//    (media-backdrop/); an article free of rights also its own zones (media-hires/, field "zones").
//    The KB's rules below and in docs/beeldengeluid-mvp.md. ──────────────────────────────────────
var pagesDir = Path.Combine(source, "pages");
var pagesIndex = Path.Combine(pagesDir, "pages.json");
var pages = File.Exists(pagesIndex)
    ? JsonSerializer.Deserialize<List<PageEntry>>(File.ReadAllText(pagesIndex), json)!.ToDictionary(p => p.Urn)
    : new Dictionary<string, PageEntry>();
if (pages.Count > 0)
    Console.WriteLine($"{pages.Count} krantenpagina's uit {pagesIndex}");
// What the KB allows (its jurist's written answers, 12-11-2026): an article free of rights may be
// shown, but only the article itself readable (its zones, below); what stands around it on the page
// can still be protected. Free of rights for certain is an article older than 140 years: every year a
// whole volume more, which we may add ourselves without the KB checking it (none of ours, 1953-2004).
// After 70 years only an article whose rights lie with the PUBLISHER: no name of an author or
// photographer, no initials that can be traced to someone ("van onze verslaggever" is the publisher)
// and, until the KB has answered that, no press agency. That takes a check by hand per article, so
// between 70 and 140 years an article is free only when it stands in source/rechtenvrij-bevestigd.json,
// never by its year alone. Everything else is protected: a thumbnail of its page within 200 x 200 px
// and a snippet of at most 150 characters, with a link through to Delpher. Both terms run from the
// end of the year of publication: 70 years = free from 1 January of the 71st year, 140 = of the 141st.
// --as-of yyyy-mm-dd builds the bundle as it will stand on that day (previews for the KB).
var rightsAsOf = Arg("--as-of") is { } asOfText ? DateOnly.Parse(asOfText) : DateOnly.FromDateTime(DateTime.Now);
var confirmedPath = Path.Combine(source, "rechtenvrij-bevestigd.json");
var confirmedFree = ConfirmedFree(confirmedPath);
string Rights(string urn, DateOnly date)
{
    if (date.Year <= rightsAsOf.Year - 141)
        return "vrij";
    if (!confirmedFree.Contains(urn))
        return "beschermd";
    if (date.Year <= rightsAsOf.Year - 71)
        return "vrij";
    Console.WriteLine($"  let op: {urn} staat in {Path.GetFileName(confirmedPath)}, maar is pas vrij vanaf 1-1-{date.Year + 71}");
    return "beschermd";
}
// source/rechtenvrij-bevestigd.json: {"artikelen": [{"id": "krant:kb:<urn>", "gecontroleerd": "yyyy-mm-dd",
// "toelichting": "..."}]}, one entry per article someone has checked by hand
static HashSet<string> ConfirmedFree(string path)
{
    var set = new HashSet<string>();
    if (!File.Exists(path))
        return set;
    using var doc = JsonDocument.Parse(File.ReadAllText(path));
    if (doc.RootElement.TryGetProperty("artikelen", out var list))
        foreach (var entry in list.EnumerateArray())
            if (entry.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 } text)
                set.Add(text.StartsWith("krant:kb:") ? text["krant:kb:".Length..] : text);
    return set;
}
// What an article's page brings into the bundle (overleg KB 12-11-2026): every article its page
// thumbnail (media/, at most 200 x 200) and its page as an unreadable background (media-backdrop/,
// the 400 px rendition: below the resolution at which running text can be read; the Explorer
// blurs and dims it further, theme knobs pageBackdrop*); an article free of rights in addition
// its own zones readable (media-hires/, the hi-res page black everywhere else, field "zones").
// Delpher's article zones (pages.json, CollectionKit.Import.Delpher --pages --delpher-zones) only with
// --delpher-zones all|<urn,urn>: until the KB has agreed to that source, for the examples it is
// asked to validate. Without the flag no article is shown readable.
var zonesFor = Arg("--delpher-zones") is { } zonesArg
    ? (zonesArg == "all" ? null : zonesArg.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet())
    : new HashSet<string>();
bool UseZones(string urn) => zonesFor is null || zonesFor.Contains(urn);
string PageFile(string urn) =>
    pages.TryGetValue(urn, out var p) && File.Exists(Path.Combine(pagesDir, "thumb", p.File)) ? p.File : "";
Dictionary<string, string> WithPage(Dictionary<string, string> fields, string urn, string rights)
{
    fields["rechten"] = rights;
    if (pages.TryGetValue(urn, out var p))
    {
        fields["pagina"] = p.Page;
        // readable only where Delpher itself says the article is: no zones, nothing readable
        if (rights == "vrij" && UseZones(urn) && p.Zones is { Length: > 0 } && File.Exists(Path.Combine(pagesDir, "zones", p.File)))
            fields["zones"] = string.Join(';', p.Zones.Select(z =>
                string.Join(' ', z.Select(v => v.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture)))));
    }
    return fields;
}
// the KB's snippet (overleg 12-11-2026): at most 150 characters INCLUDING the headline. The
// headline comes first, cut at a word when it alone is too long; the opening sentence gets what is
// left (one space for the break between them), and is dropped when that is too little to say anything.
const int SnippetMax = 150;
static string CutAt(string text, int max)
{
    if (text.Length <= max)
        return text;
    var cut = text.LastIndexOf(' ', Math.Max(0, max - 2));
    return text[..(cut > max / 2 ? cut : max - 1)].TrimEnd(',', ';', ':', ' ') + "\u2026";
}
// The 150 characters go to the news itself (Titus, 27-11-2026): a byline ("Van onze correspondent",
// "(Van een onzer verslaggevers)", "Door HESTER CARVALHO"), a dateline ("AMSTERDAM, 21 juli —",
// "SAN FRANCISCO (Reuter, AP) —", "MEMPHIS (Rtr.)") and the letters-page note at the start of an opening are
// dropped. Words in capitals that open a sentence ("ZATERDAGNACHT vond ...") stay. An opening that is nothing
// but such an intro becomes empty, and the card shows its headline alone.
static string StripIntro(string opening)
{
    const string caps = "A-ZÀ-ÖØ-Ý";
    const string place = "[" + caps + @"\\][" + caps + @"\\'.]+(?:[ /][" + caps + @"\\][" + caps + @"\\'.]+){0,2}";
    const string date = @",\s*(?:\d{1,2}\s+[a-z]{3,9}\.?|maandag|dinsdag|woensdag|donderdag|vrijdag|zaterdag|zondag)\.?";
    const string agency = @"\((?:AP|ANP|UPI|Reuter|Reuters|Rtr\.?|AFP|GPD|DPA)[^)]{0,16}\)?\.?";
    const string dash = @"(?:\s+-|\s*[—–])\s*";
    const string starters = "(?:De|Het|Een|In|Op|Aan|Bij|Uit|Met|Na|Naar|Voor|Door|Van|Er|Ook|Nu|Toen|Om|Tijdens|Volgens|Zij|Hij|Ze|Dat|Dit|Deze|Die|Wie|Wat)";
    const string role = @"\S*(?:redactie|verslaggevers?|verslaggeefster|medewerkers?|medewerkster|correspondent)";
    string[] rules =
    {
        @"^\(\s*(?:Van|Door)\s[^)»\]]{3,60}[)»\]]\.?\s*",                                        // (Van onze correspondent)
        @"^\(\s*Over ingezonden stukken[^)]*\)?\s*",                                               // the letters-page note
        @"^Door\s+(?:[" + caps + "][" + caps + @".'\-]+\s+){1,4}(?=[" + caps + "][a-zà-ÿ])",       // Door HESTER CARVALHO
        @"^(?:[A-Z][A-Z ]{2,14}\s+)?(?:Van\s+(?:onze|een\s+onzer)\s+(?:\S+\s+){0,2}?" + role
            + @"|Door\s+[" + caps + @"][\w.'-]*)[^.—–]{0,50}?" + dash,                              // Van onze redactie buitenland New York -
        @"^Van\s+(?:onze|een\s+onzer)\s+(?:\S+\s+){0,2}?" + role + @"\b(?:\s+(?:buitenland|binnenland))?\s*",
        "^" + place + "(?:" + date + @")?\s*(?:" + agency + @")?\.?" + dash,                       // AMSTERDAM, 21 juli —
        "^" + place + "(?:" + date + @")?\s*" + agency + @"\s+",                                   // MEMPHIS (Rtr.)
        "^" + place + date + @"\s*",                                                               // ROTTERDAM, 25 aug.
        "^" + place + @"(?:\.\s+(?=[" + caps + @"])|\s+(?=" + starters + @"\b))",                  // BOSTON. John / MOSKOU De
        @"^[a-z]\s+(?=[" + caps + "])",                                                            // a letter left by the OCR
    };
    var text = opening.Trim();
    for (var round = 0; round < 4; round++)
    {
        var before = text;
        foreach (var rule in rules)
        {
            var m = System.Text.RegularExpressions.Regex.Match(text, rule);
            if (m.Success && m.Length > 0)
                text = text[m.Length..].TrimStart();
        }
        if (text == before)
            break;
    }
    return text;
}
static (string Headline, string Opening) Snippet(string headline, string opening)
{
    var head = CutAt(headline.Trim(), SnippetMax);
    var room = SnippetMax - head.Length - 1;
    var rest = StripIntro(opening);
    if (rest.Length == 0 || room < 30)
        return (head, "");
    return (head, CutAt(rest, room));
}
foreach (var album in albums)
{
    // Transition (September 2026): sleeves cached under the old running number move to the key once
    var legacy = Path.Combine(coversDir, $"{album.Nr}.jpg");
    var target = Path.Combine(coversDir, CoverFile(album));
    if (File.Exists(legacy) && !File.Exists(target))
    {
        File.Move(legacy, target);
        Console.WriteLine($"  cover-cache: {album.Nr}.jpg → {CoverFile(album)}");
    }
}
var reminders = new List<string>();   // the last lines of the run: sleeves that a later build can still get
if (fetchCovers)
{
    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
    http.DefaultRequestHeaders.UserAgent.ParseAdd("CollectionKit-demo/1.0 (collection disclosure prototype)");
    List<byte[]>? muziekwebPlaceholders = null;
    // Discogs answers every API call without authentication with 401 from 1 December 2026 (its notice of
    // 2 November 2026, https://www.discogs.com/forum/thread/1189875). The personal access token of a
    // Discogs account is read from source/discogs.config.json ({"token": "..."}, gitignored; the file
    // bg-tools discogs-keys reads) the first time a sleeve has to come from Discogs. Once Discogs refuses
    // our call no further one is made in this run: those albums keep their placeholder, and the output
    // says why and what to do.
    var discogsConfig = Path.GetFullPath(Path.Combine(source, "discogs.config.json"));
    string? discogsToken = null;
    var discogsRefusal = "";
    var discogsRefused = new List<int>();
    // A source that gives no answer (no connection, nothing within the 30 s, a server error, an answer
    // that cannot be read) never stops the build, because a build that stops is a wall that does not
    // start: the album goes on to its next source, and its line names the source that was silent. What
    // costs time is waiting: a source that twice in a row kept a request waiting for more than ten
    // seconds without answering is not asked again in this run, so that a source that is down costs a
    // minute and not half a minute per album.
    var waits = new Dictionary<string, int>();   // source → requests in a row that waited long for no answer
    var notes = new List<string>();              // the album at hand: what its sources said instead of a sleeve
    var noAnswer = false;                        // the album at hand: a source gave no answer
    var unanswered = new List<int>();            // albums left without a sleeve after a source gave no answer
    async Task<Sleeve> Ask(string name, Func<Task<Sleeve>> request)
    {
        Sleeve sleeve;
        if (waits.GetValueOrDefault(name) >= 2)
            sleeve = new Sleeve(null, "in deze build niet meer gevraagd", Unanswered: true);
        else
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            sleeve = await request();
            if (!sleeve.Unanswered)
                waits[name] = 0;
            else if (clock.Elapsed.TotalSeconds > 10)
            {
                waits[name] = waits.GetValueOrDefault(name) + 1;
                if (waits[name] == 2)
                    Console.WriteLine($"  let op: {name} geeft twee keer achter elkaar geen antwoord ({sleeve.Problem}): in deze build wordt het niet meer gevraagd");
            }
        }
        if (sleeve.Unanswered)
        {
            noAnswer = true;
            var note = $"geen antwoord van {name}: {sleeve.Problem}";
            if (!notes.Contains(note))
                notes.Add(note);
        }
        return sleeve;
    }
    foreach (var album in albums)
    {
        var cachePath = Path.Combine(coversDir, CoverFile(album));
        if (File.Exists(cachePath))
            continue;
        notes.Clear();
        noAnswer = false;
        byte[]? image = null;
        var via = "";
        // "cover": false in the source: the Cover Art Archive has no sleeve of this album or only a wrong
        // one, or the sleeve does not belong in a shop window. Muziekweb (below) is still tried.
        if (album.Cover && album.Mbid.Length > 0)
        {
            if (album.Release.Length > 0)
                image = (await Ask("Cover Art Archive", () => TryGetSleeve(http, CoverArtUrl("release", album.Release)))).Bytes;
            image ??= (await Ask("Cover Art Archive", () => TryGetSleeve(http, CoverArtUrl("release-group", album.Mbid)))).Bytes;
            if (image is not null)
                via = "Cover Art Archive";
        }
        if (image is null && album.Muziekweb.Length > 0)
        {
            // Muziekweb serves the front sleeve on the album id alone; an unknown id gets a placeholder
            // image, recognised by comparing with the placeholder of an id that cannot exist.
            // Two placeholders exist: a cd (any unknown id, ZZZ0000) and a record for lp-type ids
            // (DA00000): an lp without a sleeve in the catalogue comes back as a drawing of a record.
            // While Muziekweb has not answered for both, a sleeve cannot be told from such a drawing:
            // Muziekweb is then left for this album, and the next one asks for the placeholders again.
            if (muziekwebPlaceholders is null)
            {
                var placeholders = new List<byte[]>();
                var answered = true;
                foreach (var id in new[] { "ZZZ0000", "DA00000" })
                {
                    var placeholder = await Ask("Muziekweb", () => TryGetSleeve(http, MuziekwebCoverUrl(id)));
                    if (placeholder.Bytes is not null)
                        placeholders.Add(placeholder.Bytes);
                    answered &= !placeholder.Unanswered;
                }
                if (answered)
                    muziekwebPlaceholders = placeholders;
            }
            if (muziekwebPlaceholders is not null
                && (await Ask("Muziekweb", () => TryGetSleeve(http, MuziekwebCoverUrl(album.Muziekweb)))).Bytes is { } bytes
                && !muziekwebPlaceholders.Any(ph => bytes.AsSpan().SequenceEqual(ph)))
            {
                image = bytes; via = "Muziekweb";
            }
        }
        if (image is null && album.Discogs.Length > 0)
        {
            // Discogs: the primary image of the master or release, through its API (with the token when
            // there is one; the images are not CC0, see docs/stabiele-ids.md)
            if (discogsRefusal.Length == 0)
            {
                var token = discogsToken ??= DiscogsToken(discogsConfig);
                var sleeve = await Ask("Discogs", () => TryFetchDiscogs(http, album.Discogs, token));
                if (sleeve.Bytes is not null)
                {
                    image = sleeve.Bytes; via = "Discogs";
                }
                else if (sleeve.Refused)
                    discogsRefusal = sleeve.Problem;
                else if (!sleeve.Unanswered)
                    notes.Add($"Discogs: {sleeve.Problem}");
            }
            if (discogsRefusal.Length > 0)
            {
                discogsRefused.Add(album.Nr);
                notes.Add("Discogs weigert de aanvraag: zie de melding onder de hoezen");
                noAnswer = false;   // counted once, with what Discogs refused
            }
        }
        if (image is not null)
            await File.WriteAllBytesAsync(cachePath, image);
        else if (noAnswer)
            unanswered.Add(album.Nr);
        // tools/start-wall.ps1 counts these lines by their words: "cover nr … via", "geen hoes", and on a
        // line without a sleeve first "Discogs weigert", then "geen antwoord van"
        var why = notes.Count > 0 ? $" ({string.Join("; ", notes)})" : "";
        Console.WriteLine(image is not null
            ? $"  cover nr {album.Nr} ({album.Title}) via {via}{why}"
            : $"  cover nr {album.Nr} ({album.Title}): geen hoes — placeholder{why}");
    }
    if (discogsRefused.Count > 0)
    {
        // plainly, once: what Discogs refused, which albums it leaves without a sleeve, and what to do
        var withToken = discogsToken is { Length: > 0 };
        Console.WriteLine($"  let op: Discogs weigert {(withToken ? $"het token uit {discogsConfig}" : "de aanvraag zonder token")} ({discogsRefusal}). "
            + $"{(discogsRefused.Count == 1 ? "1 hoes is" : $"{discogsRefused.Count} hoezen zijn")} daardoor niet opgehaald (nr {string.Join(", ", discogsRefused)}).");
        Console.WriteLine(withToken
            ? "          Maak een nieuw persoonlijk token op https://www.discogs.com/settings/developers en zet het in dat bestand; de volgende build haalt deze hoezen dan alsnog op."
            : "          Vanaf 1 december 2026 vraagt Discogs bij elke aanroep om authenticatie. Maak een persoonlijk token op https://www.discogs.com/settings/developers (Generate token) "
              + $"en zet het in {discogsConfig} als {{\"token\": \"...\"}} (het bestand staat in .gitignore); de volgende build haalt deze hoezen dan alsnog op.");
        reminders.Add($"  let op: {(discogsRefused.Count == 1 ? "1 hoes ontbreekt" : $"{discogsRefused.Count} hoezen ontbreken")} omdat Discogs "
            + $"{(withToken ? "het token" : "de aanvraag zonder token")} weigerde: zie \"let op: Discogs weigert\" hierboven");
    }
    if (unanswered.Count > 0)
    {
        var missing = unanswered.Count == 1 ? "1 hoes ontbreekt" : $"{unanswered.Count} hoezen ontbreken";
        Console.WriteLine($"  let op: {missing} omdat een bron geen antwoord gaf (welke bron staat op de regel van het album: \"geen antwoord van\"). De volgende build vraagt ze opnieuw.");
        reminders.Add($"  let op: {missing} omdat een bron geen antwoord gaf: zie \"geen antwoord van\" hierboven");
    }
}

// ── Items ────────────────────────────────────────────────────────────────────────────────────────
var items = new List<CollectionItem>();
var seenUrns = new HashSet<string>();   // one KB article, one item
var vectors = new List<float[]>();
var dutchCulture = CultureInfo.GetCultureInfo("nl-NL");

string MovementId(TimelineEvent movement) => $"movement:{movement.Year}:{Slug(movement.Title)}";

// Albums first (canonical order): they carry the real feature vectors
foreach (var album in albums)
{
    var movementLinks = movements
        .Where(m => InMovement(m, album))
        .Select(m => new ItemLink { TargetId = MovementId(m), Relation = "part-of" })
        .ToList();

    items.Add(new CollectionItem
    {
        Id = AlbumKey(album),
        Title = album.Title,
        Creator = album.Artist,
        Date = new DateOnly(album.Year, 1, 1),
        Kind = "album",
        Summary = album.Description,
        // Albums link out to Muziekweb: the album page when the id is known; else the Discogs page;
        // else the Muziekweb search for artist + title
        Url = album.Muziekweb.Length > 0
            ? $"https://www.muziekweb.nl/Link/{album.Muziekweb}/"
            : album.Discogs.Length > 0
                ? DiscogsUrl(album.Discogs)
                : $"https://www.muziekweb.nl/Muziekweb/Search?search={Uri.EscapeDataString(album.Artist + " " + album.Title)}",
        MediaFile = File.Exists(Path.Combine(coversDir, CoverFile(album))) ? CoverFile(album) : "",
        Fields = AlbumFields(album),
        Links = movementLinks,
    });
    vectors.Add(album.Features);
}

// Movements: era/genre cards; their vector is the average of their albums so similarity layouts
// place them amid their scene
foreach (var movement in movements)
{
    var linkedAlbums = albums.Where(a => InMovement(movement, a)).ToList();
    // The albums of the movement's own artists decide its theme line (and its fallback vector) when it has any: the
    // albums it names by number come from other lines (U2's politiek engagement holds Boudewijn de Groot, Peter Schat
    // and Kendrick Lamar, and stays rock; 28-11-2026)
    var ownAlbums = linkedAlbums.Where(a => MatchesArtist(movement, a.Artist)).ToList() is { Count: > 0 } byArtist
        ? byArtist
        : linkedAlbums;
    var linkedAlbumVectors = ownAlbums.Select(a => a.Features).ToList();
    // A movement belongs to the theme line most of its albums belong to
    var movementLine = ownAlbums
        .Select(ThemeLabel)
        .Where(label => label.Length > 0)
        .GroupBy(label => label)
        .OrderByDescending(group => group.Count())
        .Select(group => group.Key)
        .FirstOrDefault()
        // no album of ours in it (Woodstock, Nirvana, trip-hop): the line that names its genre
        ?? themeLines.Values.FirstOrDefault(line => (line.Stromingen ?? []).Contains(movement.Genre ?? ""))?.Kort
        ?? "";

    var movementFields = new Dictionary<string, string>
    {
        ["themalijn"] = movementLine,
        ["genre"] = movement.Genre ?? "",
        ["artiesten"] = string.Join(", ", movement.Artists ?? []),
        ["bron"] = movement.Bron ?? "Tijdlijn Nederlandse Muziekgeschiedenis (redactionele samenvatting)",
    };
    // a movement of a theme (gothic): the Explorer shows the theme's press under it, as under its albums
    if (movement.Thema is { Length: > 0 } movementTheme)
        movementFields["thema"] = movementTheme;
    items.Add(new CollectionItem
    {
        Id = MovementId(movement),
        Title = movement.Title,
        Date = new DateOnly(movement.Year, 7, 1),
        Kind = "movement",
        Summary = movement.Body,
        Fields = movementFields,
    });
    vectors.Add(Average(linkedAlbumVectors));
}

// News: real historical events anchoring the collection in its time
foreach (var article in news)
{
    if (Replaced(article.Head ?? ""))
        continue;
    var date = ParseDutchDate(article.Date, article.Year, dutchCulture);
    // the first albums of the year: still the card's place among them (its vector), no longer a link
    var sameYearAlbums = albums.Where(a => a.Year == article.Year).Take(3).ToList();
    var links = (haveGrounds ? new List<Album>() : sameYearAlbums)
        .Select(a => new ItemLink { TargetId = AlbumKey(a), Relation = "context-of" })
        .Concat(movements.Where(m => m.Year == article.Year).Take(2)
            .Select(m => new ItemLink { TargetId = MovementId(m), Relation = "context-of" }))
        .ToList();

    items.Add(new CollectionItem
    {
        Id = $"news:{article.Year}:{Slug(article.Head ?? "")}",
        Title = article.Head ?? "",
        Date = date,
        Kind = "news",
        Summary = article.Body,
        Fields = new()
        {
            ["tag"] = article.Tag ?? "",
            ["bron"] = "Publieke gebeurtenis — redactionele samenvatting (tijdlijn); te vervangen door Delpher-citaten",
        },
        Links = links,
    });
    vectors.Add(Average(sameYearAlbums.Select(a => a.Features).ToList()));
}

// Period-style music journalism per album (news.json): crafted in the voice of a 1950s–80s
// Dutch newspaper — the front-page cards of the wall. Each links to its album and shares its
// feature vector, so the article always hovers beside the record it reviews. This is also
// where the iconic album↔news pairings live (Kent State ↔ CSNY's "Ohio", the 1981 vredes-
// demonstratie ↔ Doe Maar, Venus at #1 in the US ↔ Shocking Blue, …).
var albumNewsPath = Path.Combine(source, "news.json");
if (!albumsOnly && File.Exists(albumNewsPath))
{
    var albumNews = JsonSerializer.Deserialize<List<AlbumNews>>(File.ReadAllText(albumNewsPath), json)!;
    var merged = 0;
    foreach (var article in albumNews)
    {
        if (Replaced(article.Headline))
            continue;
        var album = albums.FirstOrDefault(a => a.Nr == article.AlbumNr);
        if (album is null && article.AlbumNr != 0)
            Console.WriteLine($"  let op: albumnieuws '{article.Headline}' verwijst naar onbekend album nr {article.AlbumNr}");
        var date = DateOnly.Parse(article.Date);
        // albumId 0 = no single album owns the moment (Woodstock, Live Aid, gabber…):
        // link to that year's albums and movements instead, like the timeline news
        var yearAlbums = album is null ? albums.Where(a => a.Year == date.Year).Take(3).ToList() : [album];
        if (yearAlbums.Count == 0)
            continue;
        items.Add(new CollectionItem
        {
            Id = $"albumnews:{date.Year}:{Slug(article.Headline)}",
            Title = article.Headline,
            Date = date,
            Kind = "news",
            Summary = article.Snippet,
            Fields = new()
            {
                ["tag"] = "muziek",
                ["bron"] = "Redactionele samenvatting in krantenstijl — te vervangen door Delpher-citaat",
            },
            // a card written about its album is "about" it; a card of a year (albumNr 0) has no album
            Links = (album is null && haveGrounds ? new List<Album>() : yearAlbums)
                .Select(a => new ItemLink { TargetId = AlbumKey(a), Relation = album is not null && haveGrounds ? "about" : "context-of" })
                .Concat(album is null
                    ? movements.Where(m => m.Year == date.Year).Take(2)
                        .Select(m => new ItemLink { TargetId = MovementId(m), Relation = "context-of" })
                    : [])
                .ToList(),
        });
        vectors.Add(Average(yearAlbums.Select(a => a.Features).ToList()));
        merged++;
    }
    Console.WriteLine($"{merged} album news articles merged");
}

// Real Delpher newspaper headlines (produced by CollectionKit.Import.Delpher from the KB's
// public SRU endpoint): metadata + deep-link only — article text stays behind citaatrecht
// curation. Each headline links to its album and carries the paper name as provenance.
var delpherPath = Path.Combine(source, "news-delpher.json");
if (!albumsOnly && File.Exists(delpherPath))
{
    var delpherHits = JsonSerializer.Deserialize<List<DelpherHit>>(File.ReadAllText(delpherPath), json)!;
    var merged2 = 0;
    foreach (var hit in delpherHits)
    {
        var albumIndex = albums.FindIndex(a => a.Nr == hit.AlbumNr);
        if (albumIndex < 0)
        {
            Console.WriteLine($"  let op: Delpher-kop '{hit.Headline}' verwijst naar onbekend album nr {hit.AlbumNr}: overgeslagen");
            continue;
        }
        // Generic section headlines are noise on a wall of front pages
        if (IsNoiseHeadline(hit.Headline))
            continue;
        var urn = KbUrn(hit.Url);
        // The same article also chosen by a curated query: that one wins, it carries the opening
        // sentence and may be what retires an editorial card (one KB article, one item)
        if (eventUrns.Contains(urn))
            continue;
        // a hit of the album's query that names neither title nor artist is not about the album: no card
        if (Relation(urn, hit.AlbumNr, chosenWithEvent: false) is not { } relation)
        {
            groundlessSkipped++;
            continue;
        }
        if (!seenUrns.Add(urn))
        {
            Console.WriteLine($"  let op: Delpher-artikel {urn} zit al in de bundel: overgeslagen");
            continue;
        }
        var rights = Rights(urn, DateOnly.Parse(hit.Date));
        items.Add(new CollectionItem
        {
            Id = $"krant:kb:{urn}",
            Title = Snippet(hit.Headline, "").Headline,
            Creator = hit.Paper,
            Date = DateOnly.Parse(hit.Date),
            Kind = "news",
            // No filler body ("Krantenartikel uit…" reads as noise): the card is the headline,
            // the story panel carries source + deep link
            Summary = "",
            Url = hit.Url,
            MediaFile = PageFile(urn),
            Fields = WithPage(new() { ["bron"] = $"{hit.Paper} (Delpher, Koninklijke Bibliotheek)" }, urn, rights),
            Links = [new ItemLink { TargetId = AlbumKey(albums[albumIndex]), Relation = relation }],
        });
        vectors.Add(albums[albumIndex].Features);
        merged2++;
    }
    Console.WriteLine($"{merged2} Delpher headlines merged ({delpherHits.Count - merged2} skipped: noise, an event's article, or no ground)");
}

// Curated event articles (news-delpher-events.json): the REAL front page of the iconic
// moments — actual headline, paper and first OCR sentence from Delpher, deep-linked
if (eventHits.Count > 0)
{
    foreach (var hit in eventHits)
    {
        if (IsNoiseHeadline(hit.Headline))
            continue;
        var date = DateOnly.Parse(hit.Date);
        var unknownNrs = hit.AlbumNrs.Where(nr => albums.All(a => a.Nr != nr)).ToList();
        if (unknownNrs.Count > 0)
            Console.WriteLine($"  let op: gebeurtenis '{hit.Key}' verwijst naar onbekende albums nr {string.Join(", ", unknownNrs)}");
        // the albums the query chose; without them the first albums of the year, for the card's place
        // (its vector) only: those are no link any more
        var linkedAlbums = hit.AlbumNrs.Length > 0
            ? albums.Where(a => hit.AlbumNrs.Contains(a.Nr)).ToList()
            : albums.Where(a => a.Year == date.Year).Take(3).ToList();
        var urn = KbUrn(hit.Url);
        if (!seenUrns.Add(urn))
        {
            Console.WriteLine($"  let op: Delpher-artikel {urn} zit al in de bundel: overgeslagen");
            continue;
        }
        var albumLinks = new List<ItemLink>();
        if (hit.AlbumNrs.Length > 0 || !haveGrounds)
            foreach (var album in linkedAlbums)
                if (Relation(urn, album.Nr, chosenWithEvent: true) is { } relation)
                    albumLinks.Add(new ItemLink { TargetId = AlbumKey(album), Relation = relation });
        var rights = Rights(urn, date);
        var (snippetHead, snippetOpening) = Snippet(hit.Headline, hit.Snippet);
        items.Add(new CollectionItem
        {
            Id = $"krant:kb:{urn}",
            Title = snippetHead,
            Creator = hit.Paper,
            Date = date,
            Kind = "news",
            Summary = snippetOpening,
            Url = hit.Url,
            MediaFile = PageFile(urn),
            Fields = WithPage(new()
            {
                ["tag"] = hit.Key.Replace('-', ' '),
                ["bron"] = $"{hit.Paper} (Delpher, Koninklijke Bibliotheek — originele kop en openingszin)",
            }, urn, rights),
            Links = albumLinks,
        });
        vectors.Add(Average(linkedAlbums.Select(a => a.Features).ToList()));
    }
    Console.WriteLine($"{eventHits.Count} Delpher event articles merged; {retired} editorial cards retired in their favour");
}
// The reception of a theme in the papers (source/receptie.json, in git; the gothic round of 27-11-2026). Per
// article the tone of the writer about a band: a first estimate by a local language model (gemma4:12b) that a
// person corrects ("hand": true), with a literal quote that keeps to 150 characters with the headline (the KB's
// rule, for the Fonos building only). An article about the band becomes a newspaper card with the fields the
// Explorer's time line reads: toon ("-2".."2"), toon_door ("model" or "hand"), thema, landelijk ("ja"/"nee"), and
// agenda ("ja") for a tip that a person counts as presence. One card per article: the records Delpher cut off at a
// subheading ("delen") and the same piece in other editions ("edities") are in it already. It links to the band's
// albums on a ground from koppelingen.json; an article that names none of our albums links to none and stays on the
// time line. An article that is already a card gets the fields on that card.
var receptionPath = Path.Combine(source, "receptie.json");
if (!albumsOnly && File.Exists(receptionPath))
{
    using var receptionDoc = JsonDocument.Parse(File.ReadAllText(receptionPath));
    var receptionArticles = receptionDoc.RootElement.GetProperty("artikelen").EnumerateArray().ToList();
    static string Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    static List<int> Numbers(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().Select(n => n.GetInt32()).ToList() : [];
    // the albums of a theme, for the place of an article that names none of them
    var themeAlbums = albums.Where(a => a.Thema.Length > 0).GroupBy(a => a.Thema).ToDictionary(g => g.Key, g => g.ToList());
    var index = items.Select((item, i) => (item.Id, i)).ToDictionary(p => p.Id, p => p.i);
    int added = 0, onCard = 0, withoutAlbum = 0;
    foreach (var article in receptionArticles)
    {
        if (Text(article, "over") != "band")
            continue;
        var urn = Text(article, "urn");
        var theme = Text(article, "thema");
        var fields = new Dictionary<string, string> { ["thema"] = theme, ["landelijk"] = Text(article, "landelijk") };
        if (article.TryGetProperty("toon", out var tone) && tone.ValueKind == JsonValueKind.Number)
        {
            fields["toon"] = tone.GetInt32().ToString(CultureInfo.InvariantCulture);
            fields["toon_door"] = article.TryGetProperty("hand", out var hand) && hand.ValueKind == JsonValueKind.True ? "hand" : "model";
        }
        // a tip or announcement that a person counts as presence, not as an opinion: a dash on the time line, no tone
        if (article.TryGetProperty("agenda", out var asListing) && asListing.ValueKind == JsonValueKind.True)
            fields["agenda"] = "ja";
        if (index.TryGetValue($"krant:kb:{urn}", out var at))
        {
            foreach (var (key, value) in fields)
                items[at].Fields[key] = value;
            onCard++;
            continue;
        }
        if (!seenUrns.Add(urn))
            continue;
        var date = DateOnly.Parse(Text(article, "datum"));
        var named = albums.Where(a => Numbers(article, "albums").Contains(a.Nr)).ToList();
        var links = new List<ItemLink>();
        foreach (var album in named)
            if (Relation(urn, album.Nr, chosenWithEvent: false) is { } relation)
                links.Add(new ItemLink { TargetId = AlbumKey(album), Relation = relation });
        if (links.Count == 0)
            withoutAlbum++;
        var place = named.Count > 0 ? named : themeAlbums.GetValueOrDefault(theme, []);
        var (head, quote) = Snippet(Text(article, "kop"), Text(article, "citaat"));
        var paper = Text(article, "krant");
        fields["bron"] = $"{paper} (Delpher, Koninklijke Bibliotheek)";
        fields["tag"] = "muziek";
        items.Add(new CollectionItem
        {
            Id = $"krant:kb:{urn}",
            Title = head,
            Creator = paper,
            Date = date,
            Kind = "news",
            Summary = quote,
            Url = $"http://resolver.kb.nl/resolve?urn={urn}",
            MediaFile = PageFile(urn),
            Fields = WithPage(fields, urn, Rights(urn, date)),
            Links = links,
        });
        vectors.Add(Average(place.Select(a => a.Features).ToList()));
        index[$"krant:kb:{urn}"] = items.Count - 1;
        added++;
    }
    // the listings (agenda's: a band played, no tone): no cards, only their dates on the band's albums
    var agenda = new Dictionary<int, SortedSet<string>>();
    if (receptionDoc.RootElement.TryGetProperty("agenda", out var listings))
        foreach (var listing in listings.EnumerateArray())
            foreach (var nr in Numbers(listing, "albums"))
                (agenda.TryGetValue(nr, out var dates) ? dates : agenda[nr] = new SortedSet<string>(StringComparer.Ordinal)).Add(Text(listing, "datum"));
    foreach (var (nr, dates) in agenda)
        if (albums.FirstOrDefault(a => a.Nr == nr) is { } album && index.TryGetValue(AlbumKey(album), out var albumAt))
            items[albumAt].Fields["agenda_data"] = string.Join(";", dates);
    Console.WriteLine($"receptie: {added} krantenartikelen erbij ({withoutAlbum} zonder album van ons), {onCard} keer de toon op een bestaande kaart; " +
                      $"agenda's op {agenda.Count} albums");
}
// Schakels (source/schakels.json, in git): the people, groups, places and labels that connect albums, for the
// dwaal only; the Explorer never hangs them on the wall (afspraak met de hoofd-styling, 27-11-2026). An album links
// to a schakel ("tekst", "muziek", "productie", "lid", "label"), a schakel to a schakel ("lid-van",
// "kwam-voort-uit"); every link has a ground in the file. A schakel stands in the time line at the year of the first
// album of ours that reaches it, and its vector is the average of those albums, so the layouts give it a place.
var schakelsPath = Path.Combine(source, "schakels.json");
if (!albumsOnly && File.Exists(schakelsPath))
{
    using var schakelsDoc = JsonDocument.Parse(File.ReadAllText(schakelsPath));
    var schakelRoot = schakelsDoc.RootElement;
    static string SText(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    var byNr = albums.ToDictionary(a => a.Nr);
    var at = items.Select((item, i) => (item.Id, i)).ToDictionary(p => p.Id, p => p.i);
    var reach = new Dictionary<string, List<Album>>();          // schakel id → the albums of ours that reach it
    var between = new List<(string From, string To, string Relation)>();
    var albumToSchakel = 0;
    foreach (var link in schakelRoot.GetProperty("koppelingen").EnumerateArray())
    {
        var relation = SText(link, "relatie");
        if (relation is "" or "weg")
            continue;
        if (link.TryGetProperty("album", out var nr) && nr.ValueKind == JsonValueKind.Number)
        {
            if (!byNr.TryGetValue(nr.GetInt32(), out var album))
            {
                Console.WriteLine($"  let op: schakel {SText(link, "schakel")} noemt onbekend album nr {nr.GetInt32()}");
                continue;
            }
            var target = SText(link, "schakel");
            items[at[AlbumKey(album)]].Links.Add(new ItemLink { TargetId = target, Relation = relation });
            (reach.TryGetValue(target, out var list) ? list : reach[target] = []).Add(album);
            albumToSchakel++;
        }
        else
            between.Add((SText(link, "van"), SText(link, "naar"), relation));
    }
    // two steps at most: what a schakel reaches, a schakel it links to reaches too
    for (var round = 0; round < 2; round++)
        foreach (var (from, to, _) in between)
            if (reach.TryGetValue(from, out var fromAlbums))
                foreach (var album in fromAlbums)
                    if (!(reach.TryGetValue(to, out var toAlbums) ? toAlbums : reach[to] = []).Contains(album))
                        reach[to].Add(album);
    var schakelCount = 0;
    foreach (var card in schakelRoot.GetProperty("schakels").EnumerateArray())
    {
        var id = SText(card, "id");
        var reached = reach.GetValueOrDefault(id, []);
        if (reached.Count == 0)
        {
            Console.WriteLine($"  let op: schakel {id} ({SText(card, "naam")}) hangt aan geen album van ons: overgeslagen");
            continue;
        }
        items.Add(new CollectionItem
        {
            Id = id,
            Title = SText(card, "naam"),
            Date = new DateOnly(reached.Min(a => a.Year), 1, 1),
            Kind = "schakel",
            Summary = SText(card, "uitleg"),
            Url = SText(card, "bron_url"),
            Fields = new()
            {
                ["soort"] = SText(card, "soort"),
                ["bron"] = SText(card, "bron"),
                ["bron_url"] = SText(card, "bron_url"),
            },
            Links = between.Where(b => b.From == id).Select(b => new ItemLink { TargetId = b.To, Relation = b.Relation }).ToList(),
        });
        vectors.Add(Average(reached.Select(a => a.Features).ToList()));
        at[id] = items.Count - 1;
        schakelCount++;
    }
    Console.WriteLine($"schakels: {schakelCount} kaarten, {albumToSchakel} links van een album, {between.Count} tussen schakels");
}
// The same story in a second paper (koppelingen.json, "dubbel"): one card, the one that stays, when it is here
var doublesDropped = 0;
if (doubles.Count > 0)
{
    var present = items.Select(i => i.Id).ToHashSet();
    for (var i = items.Count - 1; i >= 0; i--)
    {
        var id = items[i].Id;
        if (id.StartsWith("krant:kb:") && doubles.TryGetValue(id["krant:kb:".Length..], out var keep) && present.Contains($"krant:kb:{keep}"))
        {
            Console.WriteLine($"  dubbel: {id} ({items[i].Creator}) weggelaten, hetzelfde stuk als krant:kb:{keep}");
            items.RemoveAt(i);
            vectors.RemoveAt(i);
            present.Remove(id);   // two that name each other: one stays
            doublesDropped++;
        }
    }
}
if (!albumsOnly)
{
    var perRelation = items.Where(i => i.Kind == "news").SelectMany(i => i.Links).Where(l => l.TargetId.StartsWith("album:"))
        .GroupBy(l => l.Relation).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key} {g.Count()}");
    Console.WriteLine($"koppelingen nieuws → album: {string.Join(", ", perRelation)}" +
                      (haveGrounds ? $"; weggelaten: zonder grond of met de hand weg {groundlessSkipped}, dubbel {doublesDropped}" : ""));
    if (untested.Count > 0)
        Console.WriteLine($"  let op: {untested.Count} koppelingen staan niet in {Path.GetFileName(groundsPath)} (nieuwe treffers): " +
                          $"een treffer van de albumronde wacht, een gebeurtenis heet same-moment. Draai bg-tools koppelingen. " +
                          string.Join("; ", untested.Take(8)) + (untested.Count > 8 ? "; …" : ""));
}
// the articles old enough for the 70-year rule that nobody has checked by hand yet: protected until they are
var toCheck = items.Where(i => i.Id.StartsWith("krant:kb:") && i.Fields.GetValueOrDefault("rechten") == "beschermd"
                               && i.Date is { } d && d.Year <= rightsAsOf.Year - 71).ToList();
if (toCheck.Count > 0)
{
    Console.WriteLine($"{toCheck.Count} krantenartikelen zijn ouder dan 70 jaar maar niet met de hand nagelopen " +
                      $"(beschermd tot ze in {Path.GetFileName(confirmedPath)} staan):");
    foreach (var i in toCheck)
        Console.WriteLine($"  {i.Id}  {i.Date:yyyy-MM-dd}  {i.Title}");
}

// ── Vectors: e5 text embeddings over title/creator/genre/period/description (same pipeline as
//    the Rijksmuseum profile — cached per item id AND the hash of the embedded text, so a changed
//    description is embedded again; --compact drops superseded rows and ids that left the set),
//    with the hand-tuned 8-dim feature vectors as fallback when the model isn't on disk. e5 buurten zijn semantisch:
//    "Ohio" schuift naast álle protestmuziek, niet alleen naast folkrock. ─────────────────────
if (!args.Contains("--no-embed") && CollectionKit.Embeddings.E5Embedder.IsModelAvailable())
{
    var store = CollectionKit.Embeddings.EmbeddingStore.Open(Path.Combine(source, "embeddings-e5"));
    var texts = items.Select(item =>
    {
        var year = item.Date?.Year ?? 1970;
        var parts = new[]
        {
            item.Title, item.Creator,
            item.Fields.GetValueOrDefault("genre", ""), item.Fields.GetValueOrDefault("tag", ""),
            $"{(year - 1) / 10 * 10}s", item.Summary,
        };
        return string.Join(". ", parts.Where(p => p.Length > 0));
    }).ToList();
    var hashes = texts.Select(CollectionKit.Embeddings.EmbeddingStore.HashOf).ToList();
    vectors = new List<float[]>(items.Count);
    var missing = 0;
    CollectionKit.Embeddings.E5Embedder? embedder = null;
    try
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (!store.TryGet(items[i].Id, hashes[i], out var vector))
            {
                embedder ??= await CollectionKit.Embeddings.E5Embedder.CreateAsync(progress: new Progress<string>(Console.WriteLine));
                vector = embedder.Embed(texts[i]);
                store.Put(items[i].Id, hashes[i], vector);
                missing++;
            }
            vectors.Add(vector);
        }
    }
    finally
    {
        embedder?.Dispose();
    }
    Console.WriteLine($"e5: {items.Count} vectors ({missing} newly embedded; store {store.Distinct} ids in {store.Count} rows)");
    if (args.Contains("--compact"))
    {
        // only a full build knows the whole set: an albums-only build would drop the news vectors
        if (albumsOnly)
            Console.WriteLine("e5: --compact overgeslagen bij --albums-only (de nieuwsvectoren horen ook in de store)");
        else
            Console.WriteLine($"e5: compact — {store.Compact(items.Select(item => item.Id))} rijen weg, {store.Count} over");
    }
}

var bundle = new CollectionBundle
{
    Manifest = new BundleManifest
    {
        Name = "Muziek & context — Nederlandse muziekgeschiedenis (MVP)",
        Description = "Beeld & Geluid roadmap fase 1: gecureerde albums (NL + internationaal) verbonden met " +
                      "muziekstromingen en echt nieuws uit hun tijd, 1951–2024.",
        Source = $"musicnews importer ← {source} + Tijdlijn Nederlandse Muziekgeschiedenis",
        DataLicense = "Albummetadata via MusicBrainz; hoezen via Cover Art Archive; nieuws- en stromingsteksten " +
                      "zijn redactionele samenvattingen van publieke gebeurtenissen (bron: Synthense tijdlijn). " +
                      "Delpher-krantencitaten volgen in fase 1-curatie.",
        // which source this bundle is of: demo.ps1 -Update recomputes this over its source\ and says when they differ
        SourceHash = CollectionBundle.ComputeSourceHash(source),
    },
    Items = items,
    Vectors = vectors.ToArray(),
};

// ── Similarity + layouts via the open providers ──────────────────────────────────────────────────
var similarity = await new CosineSimilarityProvider().ComputeAsync(bundle, topK: 6, new Progress<string>(Console.WriteLine));
bundle.Neighbors = similarity.Neighbors;
// "Lijkt op" for an album comes from albums and movements: a newspaper card sits on the vector of the albums it is
// about, so its own press would otherwise be all six (First and Last and Always: 6 of 6, hoofd-styling 28-11-2026).
// A schakel is nobody's neighbour and has none: it lives in the dwaal only. The others keep their own six, without
// schakels (the same order as the provider's: by distance, ties by index).
// Stricter since 28-11-2026 (Titus: "Beide"), so that "lijkt op" no longer fills up with far-off albums:
// (a) Not from the own movement: the dwaal shows that apart ("zelfde stroming", "uit deze stroming"). For an album that is
//     every movement it is part of (Pornography is in two) and their albums; for a movement, its albums. News has no
//     movement: only (c).
// (b) Albums and movements, since 30-11-2026 (Titus: "akkoord" on the genre proposal), when verwante-genres.json is
//     there: only albums and movements of the same genre or a related one (sharing a group in that file). The same
//     genre first, then the related ones; within each the nearest year first (Titus 30-11-2026: "dichtste jaar
//     eerst", so that 1969 nederpop is like 1960s nederpop and not like BLØF, and Woodstock like 1960s rock and not
//     like Metallica), e5 only on an equal distance. No distance bound: the genre decides what may come. A row can
//     still end short or empty (all of the genre in the own movement, a genre in no group).
// (c) News, and every item when the file is missing: not further than LikeDistance (1 - cosine of the e5 vectors), one
//     bound for the whole bundle. A row can end short or empty; the dwaal then fills its swarm from its other sources.
// Why the genre: a distance bound on e5 alone, calibrated on the hoofd-styling's cases of 28-11-2026 (Headhunterz by
// Pornography 0.1403, Alice Deejay by Unknown Pleasures 0.146 and by First and Last and Always 0.152), still let
// "also Dutch" through (Spinvis by Clan of Xymox, 0.129): the descriptions say "Dutch" louder than "sounds like".
const float LikeDistance = 0.139f;
if (similarity.Distances is { } distances)
{
    var kinds = items.Select(i => i.Kind).ToArray();
    var indexOf = items.Select((item, k) => (item.Id, k)).ToDictionary(p => p.Id, p => p.k);
    var movementsOf = items
        .Select(item => item.Links
            .Where(l => l.Relation == "part-of" && indexOf.TryGetValue(l.TargetId, out var m) && kinds[m] == "movement")
            .Select(l => indexOf[l.TargetId])
            .ToArray())
        .ToArray();
    var albumsOf = Enumerable.Range(0, items.Count)
        .Where(k => kinds[k] == "album")
        .SelectMany(k => movementsOf[k].Select(m => (Movement: m, Album: k)))
        .ToLookup(p => p.Movement, p => p.Album);
    HashSet<int> Own(int i) => kinds[i] switch
    {
        "album" => new HashSet<int>(movementsOf[i].Concat(movementsOf[i].SelectMany(m => albumsOf[m]))),
        "movement" => new HashSet<int>(albumsOf[i]),
        _ => new HashSet<int>(),
    };
    bool Candidate(int i, int j) =>
        j != i && kinds[j] != "schakel" && (kinds[i] != "album" || kinds[j] is "album" or "movement");
    string GenreOf(int k) => items[k].Fields.GetValueOrDefault("genre", "");
    int YearOf(int k) => items[k].Date is { } date ? date.Year : 0;
    bool AlbumOrMovement(int k) => kinds[k] is "album" or "movement";
    bundle.Neighbors = Enumerable.Range(0, items.Count)
        .Select(i =>
        {
            if (kinds[i] == "schakel")
                return Array.Empty<int>();
            var own = Own(i);
            if (relatedGenres is not null && AlbumOrMovement(i))
            {
                var genre = GenreOf(i);
                if (genre.Length == 0)
                    return Array.Empty<int>();
                var related = relatedGenres.TryGetValue(genre, out var group) ? group : new HashSet<string> { genre };
                return Enumerable.Range(0, items.Count)
                    .Where(j => j != i && AlbumOrMovement(j) && !own.Contains(j) && related.Contains(GenreOf(j)))
                    .OrderBy(j => GenreOf(j) == genre ? 0 : 1)
                    .ThenBy(j => Math.Abs(YearOf(j) - YearOf(i)))
                    .ThenBy(j => distances[i][j])
                    .Take(6)
                    .ToArray();
            }
            return Enumerable.Range(0, items.Count)
                .Where(j => Candidate(i, j) && !own.Contains(j) && distances[i][j] <= LikeDistance)
                .OrderBy(j => distances[i][j])
                .Take(6)
                .ToArray();
        })
        .ToArray();
    string Rows(string kind)
    {
        var rows = Enumerable.Range(0, items.Count).Where(k => kinds[k] == kind).Select(k => bundle.Neighbors[k].Length).ToList();
        return $"0 buren {rows.Count(c => c == 0)}, 1 {rows.Count(c => c == 1)}, 2 of meer {rows.Count(c => c >= 2)}";
    }
    Console.WriteLine((relatedGenres is null ? $"lijkt op (grens {LikeDistance})" : $"lijkt op (genre; nieuws grens {LikeDistance})") +
                      $": albums {Rows("album")}; stromingen {Rows("movement")}; nieuws {Rows("news")}");
    if (relatedGenres is not null)
    {
        var used = Enumerable.Range(0, items.Count).Where(AlbumOrMovement).Select(GenreOf).Where(g => g.Length > 0).ToHashSet();
        var loose = used.Where(g => !relatedGenres.ContainsKey(g)).Order().ToList();
        var unknown = relatedGenres.Keys.Where(g => !used.Contains(g)).Order().ToList();
        if (loose.Count > 0)
            Console.WriteLine($"  let op: genres in geen groep van verwante-genres.json (verwant alleen met zichzelf): {string.Join(", ", loose)}");
        if (unknown.Count > 0)
            Console.WriteLine($"  let op: verwante-genres.json noemt genres die geen album of stroming heeft: {string.Join(", ", unknown)}");
    }
}

var layoutInput = LayoutInput.FromBundle(bundle, similarity.Distances);
bundle.Layouts["swarm"] = await new ForceDirectedLayoutProvider().ComputeLayoutAsync(layoutInput, 2, new Progress<string>(Console.WriteLine));
// Wider time axis = breathing room between the cards (readability over density). The covers are
// the wall: they keep their place, the cards yield and fill the gaps (CardMass), and busy years
// take more of the axis than empty ones (DensityWarp).
bundle.Layouts["timeline"] = await new TimeHybridLayoutProvider
{
    TimeAxisWidth = 5600f,
    CoverRadius = 60f,
    CardRadiusShare = 0.55f,
    CardMass = 0.25f,
    DensityWarp = 0.85f,
}.ComputeLayoutAsync(layoutInput, 2, new Progress<string>(Console.WriteLine));
// 3D music space: UMAP in three dimensions over the e5 vectors; the Skia host renders it with
// a static perspective (depth = size/draw order), TouchDesigner gets the full xyz via the TSV
bundle.Layouts["ruimte3d"] = await new UmapLayoutProvider().ComputeLayoutAsync(layoutInput, 3, new Progress<string>(Console.WriteLine));

bundle.Save(output);
// the page renditions are rebuilt from scratch: what was allowed last time need not be allowed now
foreach (var dirName in new[] { "media-hires", "media-backdrop" })
    if (Directory.Exists(Path.Combine(output, dirName)))
        Directory.Delete(Path.Combine(output, dirName), recursive: true);
foreach (var item in bundle.Items.Where(i => i.MediaFile.Length > 0))
{
    // a sleeve from the covers cache, or a newspaper page from the pages cache
    var cover = Path.Combine(coversDir, item.MediaFile);
    if (File.Exists(cover) || !item.Fields.ContainsKey("rechten"))
    {
        File.Copy(cover, Path.Combine(output, "media", item.MediaFile), overwrite: true);
        continue;
    }
    // a newspaper page (see PageFile): thumbnail, unreadable background, and only for an article
    // free of rights with known zones the hi-res page masked to them
    File.Copy(Path.Combine(pagesDir, "thumb", item.MediaFile), Path.Combine(output, "media", item.MediaFile), overwrite: true);
    var backdrop = Path.Combine(pagesDir, item.MediaFile);
    if (File.Exists(backdrop))
    {
        Directory.CreateDirectory(Path.Combine(output, "media-backdrop"));
        File.Copy(backdrop, Path.Combine(output, "media-backdrop", item.MediaFile), overwrite: true);
    }
    var zonesOnly = Path.Combine(pagesDir, "zones", item.MediaFile);
    if (item.Fields.ContainsKey("zones") && File.Exists(zonesOnly))
    {
        Directory.CreateDirectory(Path.Combine(output, "media-hires"));
        File.Copy(zonesOnly, Path.Combine(output, "media-hires", item.MediaFile), overwrite: true);
    }
}
Console.WriteLine($"TouchDesigner export → {TdExport.WriteTsv(bundle, output)}");

Console.WriteLine($"Bundle written to {output} ({bundle.Items.Count} items: {albums.Count} albums, " +
                  $"{movements.Count} movements, {news.Count} news; " +
                  $"{bundle.Items.Count(i => i.MediaFile.Length > 0)} covers; layouts: {string.Join(", ", bundle.Layouts.Keys)})");
// once more as the last line, where it is read: sleeves are missing because Discogs refused, not for want of one
foreach (var reminder in reminders)
    Console.WriteLine(reminder);
return 0;

string? Arg(string name)
{
    var index = Array.IndexOf(args, name);
    return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
}

// An album is in a movement by its artist, or by its number in the movement's `albumNrs`: an album of an artist
// whose other albums are not (Peter Schat's To You / Canto General in "politiek engagement", not his Houdini;
// Titus, 28-11-2026)
static bool InMovement(TimelineEvent movement, Album album) =>
    MatchesArtist(movement, album.Artist) || (movement.AlbumNrs?.Contains(album.Nr) ?? false);

// Artist match between an album and a movement's artist list: forgiving on both sides so
// "Shocking Blue" matches "The Shocking Blue (vroeg)" and "Golden Earring" matches exactly.
// Whole names, never pieces of text (27-11-2026: "Can", in Kraftwerk's movement, hung Dead Can Dance, Cannonball
// Adderley, Candy Dulfer and Duncan Laurence on it; "Beck" Dave Brubeck on Radiohead, "The Ex" Extince and Solex on
// Dutch punk). A name matches when it is the same; when the shorter of the two, of two words or more, begins the
// longer ("Bill Evans" and "Bill Evans Trio", "DJ Paul" and "DJ Paul Elstak"); or when a credit part of two words or
// more does ("Ronnie Flex" in "Lil' Kleine & Ronnie Flex"). A first name alone ("Simon" of Nick & Simon) never.
static bool MatchesArtist(TimelineEvent movement, string albumArtist)
{
    if (movement.Artists is null)
        return false;
    var album = Names(albumArtist);
    return movement.Artists.Any(m => Names(m).Any(x => album.Any(y => Same(x, y))));

    static bool Same(string[] a, string[] b)
    {
        if (a.SequenceEqual(b))
            return true;
        var (shorter, longer) = a.Length < b.Length ? (a, b) : (b, a);
        return shorter.Length >= 2 && longer.Take(shorter.Length).SequenceEqual(shorter);
    }

    // the whole name, and each credit part of two words or more, as words
    static List<string[]> Names(string name)
    {
        var names = new List<string[]> { Words(name) };
        var parts = System.Text.RegularExpressions.Regex.Split(name,
            @"\s*(?:&|\+|/|,|\band\b|\ben\b|\bwith\b|\bmet\b|\bfeaturing\b|\bfeat\.)\s*",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (parts.Length > 1)
            names.AddRange(parts.Select(Words).Where(w => w.Length >= 2));
        return names.Where(w => w.Length > 0).ToList();
    }

    // lower case, without what stands in parentheses ("Doe Maar (vroeg)") and without a leading "the"
    static string[] Words(string name)
    {
        var trimmed = name.ToLowerInvariant();
        var parenthesis = trimmed.IndexOf('(');
        if (parenthesis > 0)
            trimmed = trimmed[..parenthesis];
        var words = System.Text.RegularExpressions.Regex.Replace(trimmed, @"[^\w\s']", " ")
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length > 0 && words[0] == "the" ? words[1..] : words;
    }
}

static DateOnly ParseDutchDate(string? text, int year, CultureInfo culture)
{
    if (!string.IsNullOrWhiteSpace(text) &&
        DateOnly.TryParse(text, culture, DateTimeStyles.None, out var parsed))
        return parsed;
    return new DateOnly(year, 6, 15); // mid-year when only the year is known
}

static float[] Average(List<float[]> vectors)
{
    if (vectors.Count == 0)
        return new float[8];
    var result = new float[vectors[0].Length];
    foreach (var vector in vectors)
        for (var i = 0; i < result.Length; i++)
            result[i] += vector[i] / vectors.Count;
    return result;
}

static string Slug(string text) =>
    new(text.ToLowerInvariant().Where(char.IsLetterOrDigit).Take(24).ToArray());

/// <summary>The bundle id of an album: its permanent key in the outside world, never its number.</summary>
static string AlbumKey(Album album) =>
    album.Mbid.Length > 0 ? $"album:mb:{album.Mbid}"
    : album.Muziekweb.Length > 0 ? $"album:mw:{album.Muziekweb}"
    : album.Discogs.Length > 0 ? $"album:dc:{album.Discogs}"
    : album.Key.Length > 0 ? $"album:x:{album.Key}"
    : throw new InvalidDataException($"album nr {album.Nr} ({album.Artist} - {album.Title}) heeft geen sleutel");

/// <summary>Sleeve cache file, keyed like the album so a cached sleeve can only ever belong to it.</summary>
static string CoverFile(Album album) => AlbumKey(album)["album:".Length..].Replace(':', '-') + ".jpg";

/// <summary>The KB's permanent article identifier out of a Delpher resolver link
/// (http://resolver.kb.nl/resolve?urn=MMSARO02:164906050:mpeg21:a00116 → MMSARO02:164906050:mpeg21:a00116).</summary>
static string KbUrn(string url)
{
    var i = url.IndexOf("urn=", StringComparison.Ordinal);
    if (i < 0)
        throw new InvalidDataException($"Delpher-link zonder urn: {url}");
    var urn = url[(i + 4)..];
    var amp = urn.IndexOf('&');
    return amp < 0 ? urn : urn[..amp];
}

static string MuziekwebCoverUrl(string albumId) => $"https://media.cdr.nl/COVER/LARGE/FRONT/{albumId}.jpg";   // 400 px, per the API documentation

/// <summary>Discogs page of a master (m181126) or release (r8591).</summary>
static string DiscogsUrl(string discogs) =>
    $"https://www.discogs.com/{(discogs[0] == 'm' ? "master" : "release")}/{discogs[1..]}";

/// <summary>The personal access token of a Discogs account, from discogs.config.json ({"token": "..."},
/// gitignored; the file bg-tools discogs-keys reads): "" without that file. A file that is there but
/// gives no token is said so, and the build goes on without one: a sleeve less is a placeholder, a
/// build that stops is a wall that does not start. The token is never printed.</summary>
static string DiscogsToken(string config)
{
    if (!File.Exists(config))
        return "";
    try
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(config));
        if (doc.RootElement.ValueKind == JsonValueKind.Object
            && doc.RootElement.TryGetProperty("token", out var value) && value.ValueKind == JsonValueKind.String
            && value.GetString()!.Trim() is { Length: > 0 } token)
            return token;
    }
    catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
    {
        // said below, without the file's text: it may hold the token
    }
    Console.WriteLine($"  let op: {config} geeft geen token (het moet er zo uitzien: {{\"token\": \"...\"}}); Discogs wordt zonder token gevraagd");
    return "";
}

/// <summary>What Discogs says in the body of a refusal ({"message": "..."}), as ": ..." to put after the
/// status; "" when it says nothing. Should Discogs repeat the token, it is left out.</summary>
static string DiscogsSays(byte[] body, string token)
{
    try
    {
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.ValueKind == JsonValueKind.Object
            && doc.RootElement.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String)
        {
            var said = message.GetString()!.Trim();
            if (token.Length > 0)
                said = said.Replace(token, "(token)");
            return said.Length > 0 ? $": {said}" : "";
        }
    }
    catch (JsonException)
    {
        // no JSON: the status alone
    }
    return "";
}

/// <summary>The primary image of a Discogs master or release, via api.discogs.com (JSON with signed
/// image links). The token, when there is one, goes to api.discogs.com only, in the Authorization
/// header: never in a URL and never to the image host. Paced at 24 calls a minute, under the 25 that
/// Discogs allows without a token (60 with one). No sleeve comes with the reason; Refused = Discogs
/// answered 401, it wants (other) credentials; Unanswered = no answer, or one that cannot be read.</summary>
static async Task<Sleeve> TryFetchDiscogs(HttpClient http, string discogs, string token)
{
    if (discogs.Length < 2 || (discogs[0] != 'm' && discogs[0] != 'r') || !discogs[1..].All(char.IsDigit))
        throw new InvalidDataException($"discogs-id {discogs} is geen m<master> of r<release>");
    var kind = discogs[0] == 'm' ? "masters" : "releases";
    var (status, body, problem) = await Get(http, $"https://api.discogs.com/{kind}/{discogs[1..]}", token.Length > 0 ? $"Discogs token={token}" : "");
    if (status == 401)
        return new Sleeve(null, "HTTP 401" + DiscogsSays(body, token), Refused: true);
    await Task.Delay(2500);
    if (status == 0)
        return new Sleeve(null, problem, Unanswered: true);
    if (status is < 200 or > 299)
        return new Sleeve(null, $"HTTP {status}", Unanswered: NotNow(status));
    string? uri = null;
    try
    {
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.ValueKind == JsonValueKind.Object
            && doc.RootElement.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Array)
            foreach (var image in images.EnumerateArray())
            {
                var u = image.TryGetProperty("uri", out var v) ? v.GetString() : null;
                if (!Uri.TryCreate(u, UriKind.Absolute, out var link) || (link.Scheme != Uri.UriSchemeHttps && link.Scheme != Uri.UriSchemeHttp))
                    continue;
                uri ??= u;
                if (image.TryGetProperty("type", out var type) && type.GetString() == "primary")
                {
                    uri = u;
                    break;
                }
            }
    }
    catch (Exception e) when (e is JsonException or InvalidOperationException)
    {
        // not JSON, or not shaped like a master or release: no answer to our question
        return new Sleeve(null, "het antwoord is niet te lezen", Unanswered: true);
    }
    if (uri is null)
        return new Sleeve(null, "geen afbeelding in het antwoord");
    // the image itself: a signed link on Discogs' image host, fetched without the token
    var sleeve = await TryGetSleeve(http, uri);
    return sleeve.Bytes is not null ? sleeve : sleeve with { Problem = $"de afbeelding is niet opgehaald ({sleeve.Problem})" };
}

/// <summary>A sleeve by its URL. No connection, nothing in time and a status that says "not now" are
/// Unanswered; another status than 2xx, or an empty answer, means the source has none.</summary>
static async Task<Sleeve> TryGetSleeve(HttpClient http, string url)
{
    var (status, body, problem) = await Get(http, url);
    if (status == 0)
        return new Sleeve(null, problem, Unanswered: true);
    if (status is < 200 or > 299)
        return new Sleeve(null, $"HTTP {status}", Unanswered: NotNow(status));
    return body.Length > 0 ? new Sleeve(body) : new Sleeve(null, "een leeg antwoord");
}

/// <summary>A status that says "not now" rather than "no": request timeout, too many requests, a server
/// error. Asking again later can give another answer.</summary>
static bool NotNow(int status) => status is 408 or 429 or >= 500;

/// <summary>One GET that does not throw for what the network or the other side does: the status and the
/// body, or status 0 and why no answer came (no connection, nothing within HttpClient.Timeout, an answer
/// that broke off). The Authorization header only when one is given.</summary>
static async Task<(int Status, byte[] Body, string Problem)> Get(HttpClient http, string url, string authorization = "")
{
    try
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (authorization.Length > 0)
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        using var answer = await http.SendAsync(request);
        return ((int)answer.StatusCode, await answer.Content.ReadAsByteArrayAsync(), "");
    }
    catch (OperationCanceledException)
    {
        // nobody cancels these requests, so this is HttpClient.Timeout running out
        return (0, Array.Empty<byte>(), $"niets binnen {http.Timeout.TotalSeconds:0} s");
    }
    catch (Exception e) when (e is HttpRequestException or IOException)
    {
        return (0, Array.Empty<byte>(), e.Message.Length > 0 ? e.Message : "geen verbinding");
    }
}

// Rubriekskoppen zonder nieuwswaarde — ruis op een wand van voorpagina's
static bool IsNoiseHeadline(string headline)
{
    var trimmed = headline.Trim();
    string[] noise = ["Advertentie", "Familiebericht", "Weerbericht", "Radioprogramma",
        "PROGRAMMA", "Programma", "Agenda", "Officiële publicaties"];
    return noise.Any(n => trimmed.StartsWith(n, StringComparison.OrdinalIgnoreCase))
           || trimmed.Length < 8;
}

/// <summary>The front sleeve (250 px) of a MusicBrainz release or release-group at the Cover Art Archive.</summary>
static string CoverArtUrl(string kind, string mbid) => $"https://coverartarchive.org/{kind}/{mbid}/front-250";

/// <summary>One album of the editorial source. Nr = the editorial number (unique, never reused; the other
/// source files refer to it), Mbid = MusicBrainz release-group (the key), Release = the edition shown,
/// Muziekweb = Muziekweb album id, Discogs = Discogs master (m…) or release (r…), Key = editorial slug
/// when no database has the album.</summary>
sealed record Album(int Nr, string Title, string Artist, int Year, string Subgenre, string Mbid,
    float[] Features, string Description, string? Themalijn = null, bool Cover = true,
    string Release = "", string Muziekweb = "", string Discogs = "", string Key = "", float Belang = 0f,
    string Thema = "");

/// <summary>What a sleeve source gave for one request: the image, or why there is none. Unanswered: the
/// source did not answer the question (no connection, nothing in time, "not now", an answer that cannot
/// be read), so a later build may still get the sleeve. Refused: Discogs answered 401, it wants (other)
/// credentials and asking again in this run is pointless. Neither: the source answered, and has none.</summary>
readonly record struct Sleeve(byte[]? Bytes, string Problem = "", bool Unanswered = false, bool Refused = false);

/// <summary>One theme line of the editorial framework (themalijnen.json): the key albums refer to, the
/// framework's own name, a short label for the facet panel, its illustrative examples, and the genres of
/// movement cards that fall under it when none of our albums ties them to a line.</summary>
sealed record ThemeLine(string Key, string Naam, string Kort, string[] Voorbeelden, string[]? Stromingen = null);

/// <summary>One entry of the timeline page's events array (parsed to timeline-events.json), or one of our own movements
/// (eigen-stromingen.json): those name their own source (Bron) and the theme they belong to (Thema). AlbumNrs: albums
/// that belong to the movement apart from its artists (editorial numbers, as in the other source files).</summary>
sealed record TimelineEvent(int Year, string Type, string? Genre, string? Tag, string? Date,
    string? Head, string? Title, string Body, string[]? Artists, string? Bron = null, string? Thema = null,
    int[]? AlbumNrs = null);

/// <summary>verwante-genres.json: groups of genres that count as related for "lijkt op" (a genre may sit in more
/// than one group).</summary>
sealed record GenreTable(List<GenreGroup> Groepen);
sealed record GenreGroup(string Naam, List<string> Genres);

/// <summary>One harvested newspaper headline (news-delpher.json, written by CollectionKit.Import.Delpher).</summary>
sealed record DelpherHit(int AlbumNr, string Date, string Headline, string Paper, string Url);

/// <summary>One printed page behind a Delpher article (pages/pages.json, written by CollectionKit.Import.Delpher
/// --pages): the page's KB id, its JPEG in the pages cache, and the article's rectangle on it (x y w h as fractions).</summary>
sealed record PageEntry(string Urn, string Page, string File, float[]? Rect, float[][]? Zones = null);

/// <summary>One crafted period-style article (news.json), linked to its album (0 = link by year).</summary>
sealed record AlbumNews(string Date, int AlbumNr, string Headline, string Snippet);

/// <summary>One curated Delpher event hit (news-delpher-events.json): real headline + first
/// OCR sentence, written by CollectionKit.Import.Delpher's events mode.</summary>
sealed record EventHit(string Key, int[] AlbumNrs, string[]? Replaces, string Date, string Headline, string Paper,
    string Url, string Snippet);
