// bg-tools: the Beeld & Geluid tools of CollectionKit in one program, a subcommand per former script
// (tools/<name>.py), each with the options, help text, output files and console output it had as a script.
//
//     dotnet run --project tools/BeeldEnGeluid.Tools -c Release -- <subcommand> [arguments]
//     tools/BeeldEnGeluid.Tools/bin/Release/net10.0/bg-tools <subcommand> [arguments]   (the built program)
//
// Without a subcommand, or with one it does not know, it lists the subcommands (exit code 1);
// "bg-tools <subcommand> --help" gives the help of one.
module Program

open System

/// The subcommands: name, what it does, and its run (arguments after the name -> exit code).
let private subcommands: (string * string * (string list -> int)) list =
    [ "musicbrainz-keys", "MusicBrainz release-group ids for the albums of a source folder (was tools/musicbrainz_keys.py)", MusicbrainzKeys.run
      "discogs-keys", "Discogs ids for albums that MusicBrainz or Muziekweb does not have (was tools/discogs_keys.py)", DiscogsKeys.run
      "muziekweb-keys", "Muziekweb album ids through the CDR web service (was tools/muziekweb_keys.py)", MuziekwebKeys.run
      "delpher-pick", "hand-pick Delpher articles as the hits of an event key (was tools/delpher_pick.py)", DelpherPick.run
      "hoes-koppelingen", "everything the bundle links to each album sleeve, as a workbook (was tools/hoes_koppelingen.py)", HoesKoppelingen.run
      "check-bundle-ids", "does a bundle keep its promises about identity? docs/stabiele-ids.md (was tools/check_bundle_ids.py)", CheckBundleIds.run
      "koppelingen", "the ground of every newspaper -> album link (about, about-artist, same-moment) -> source/koppelingen.json", Koppelingen.run ]

let private usage () =
    let width = subcommands |> List.map (fun (name, _, _) -> name.Length) |> List.max
    [ yield "usage: bg-tools <subcommand> [arguments]      (bg-tools <subcommand> --help: the help of one)"
      yield ""
      yield "subcommands:"
      for name, about, _ in subcommands -> "  " + name.PadRight width + "  " + about ]
    |> String.concat Environment.NewLine

[<EntryPoint>]
let main argv =
    ConsoleCodePages.restoreAtExit ()
    Repo.useUtf8Console ()
    match List.ofArray argv with
    | name :: rest when subcommands |> List.exists (fun (n, _, _) -> n = name) ->
        let _, _, run = subcommands |> List.find (fun (n, _, _) -> n = name)
        run rest
    | ("-h" | "--help") :: _ ->
        Console.Out.WriteLine(usage ())
        0
    | _ ->
        Console.Error.WriteLine(usage ())
        1
