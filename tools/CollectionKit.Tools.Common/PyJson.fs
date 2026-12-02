// Reads and writes JSON exactly like Python 3.11's json module, so that a tool ported
// from Python to F# reads what Python read and writes the same bytes as before.
//
//     Part of CollectionKit.Tools.Common; reference the project and 'open PyJson'.
//
//
// type Json = Null | Bool of bool | Int of bigint | Float of float | Str of string
//           | Arr of Json list | Obj of (string * Json) list
//     Obj keeps insertion order and acts as a Python dict: of a repeated key, parse and
//     dumps keep the first position and the last value. Keys are strings (Python writes
//     a dict key 5 as "5": convert such keys yourself).
// parse : string -> Json
//     json.loads(s). A number with '.', 'e' or 'E' becomes Float, otherwise Int; NaN,
//     Infinity and -Infinity are accepted. A syntax error raises JSONDecodeError with
//     Python's message, e.g. "Expecting value: line 1 column 1 (char 0)"; an int of more
//     than 4300 digits fails as in Python. json.loads(bytes) also accepts a UTF-8 BOM
//     and UTF-16/32: decode such bytes yourself before calling parse.
// loadFile : string -> Json
//     json.load(open(path, encoding='utf-8')): strict UTF-8, \r\n and \r read as \n, a
//     BOM is an error as in Python.
// type DumpOptions = { Indent: int option; EnsureAscii: bool; ItemSep: string;
//                      KeySep: string; SortKeys: bool }
// pythonDefaults : DumpOptions
//     json.dumps(obj): Indent None, EnsureAscii true, ItemSep ", ", KeySep ": ",
//     SortKeys false.
// indented : int -> DumpOptions
//     json.dumps(obj, indent=n), where Python's item separator becomes ",". Other
//     arguments go in with record syntax: json.dump(obj, f, ensure_ascii=False, indent=1)
//     is { indented 1 with EnsureAscii = false }, separators=(',', ':') is
//     { pythonDefaults with ItemSep = ","; KeySep = ":" }.
// dumps : DumpOptions -> Json -> string
//     json.dumps(obj, ...): floats as repr(float), NaN/Infinity/-Infinity as Python
//     writes them, sort_keys in code point order.
// writeFile : string -> DumpOptions -> Json -> unit
//     json.dump(obj, open(path, 'w', encoding='utf-8'), ...), and also
//     Path(path).write_text(json.dumps(obj, ...), encoding='utf-8'): UTF-8 without BOM,
//     every \n written as the platform newline (\r\n on Windows) as Python's text mode.
// writeFileRaw : string -> DumpOptions -> Json -> unit
//     The same for a file Python opens with newline='' or in binary mode: no translation.
//     For text after the JSON, as in write_text(json.dumps(obj) + "\n", encoding='utf-8'):
//         File.WriteAllText(path, (dumps o v + "\n").Replace("\n", Environment.NewLine),
//                           UTF8Encoding(false, true))
// getMember : string -> Json -> Json          d[key]; KeyNotFoundException when absent
//                                             ('member' itself is an F# keyword)
// tryMember : string -> Json -> Json option   d.get(key)
// asString, asInt (an int), asFloat (also of an Int, rounded as float(n)), asBool,
// asList (Json list), asObj ((string * Json) list): the content of that case, or
// InvalidOperationException for another kind of value. For a bigint, match Int n.
// exception JSONDecodeError of string         json.JSONDecodeError; Message is str(e)
//
// Where this differs from Python: Python gives up at about 990 nested levels with a
// RecursionError, this goes on until the stack runs low (1800 levels or more) and then
// raises InsufficientExecutionStackException. When writing fails (a lone surrogate with
// EnsureAscii = false, an int over 4300 digits) the file is left empty, where Python may
// already have written a first part. Not offered: an indent string such as '\t',
// allow_nan=False, skipkeys, default=, cls= and the object hooks.
module PyJson

open System
open System.Collections.Generic
open System.Globalization
open System.IO
open System.Runtime.CompilerServices
open System.Text

type Json =
    | Null
    | Bool of bool
    | Int of bigint
    | Float of float
    | Str of string
    | Arr of Json list
    | Obj of (string * Json) list

/// json.JSONDecodeError; Message is the text Python prints for str(e).
exception JSONDecodeError of string
    with override this.Message = this.Data0

type DumpOptions =
    { Indent: int option
      EnsureAscii: bool
      ItemSep: string
      KeySep: string
      SortKeys: bool }

/// The defaults of json.dumps and json.dump.
let pythonDefaults =
    { Indent = None; EnsureAscii = true; ItemSep = ", "; KeySep = ": "; SortKeys = false }

/// json.dumps(obj, indent=n): with an indent Python's item separator becomes ','.
let indented (n: int) = { pythonDefaults with Indent = Some n; ItemSep = "," }

/// sys.get_int_max_str_digits() in Python 3.11.
let private maxIntDigits = 4300

let private invariant = CultureInfo.InvariantCulture

/// Python dict semantics for pairs: a repeated key keeps its first position and its last value.
let private dictItems (pairs: (string * Json) list) =
    let seen = HashSet<string>(StringComparer.Ordinal)
    if pairs |> List.forall (fun (key, _) -> seen.Add key) then pairs
    else
        let last = Dictionary<string, Json>(StringComparer.Ordinal)
        for key, value in pairs do last[key] <- value
        let written = HashSet<string>(StringComparer.Ordinal)
        [ for key, _ in pairs do
            if written.Add key then key, last[key] ]

/// json.loads, following the C scanner of CPython 3.11 (Modules/_json.c).
module private Decode =

    /// Python counts string positions in code points, .NET in UTF-16 units.
    let private codePointIndex (s: string) (pos: int) =
        let pairs = seq { 1 .. pos - 1 } |> Seq.filter (fun i -> Char.IsLowSurrogate s[i] && Char.IsHighSurrogate s[i - 1])
        pos - Seq.length pairs

    /// Raise JSONDecodeError with Python's "msg: line L column C (char P)".
    let fail (s: string) (msg: string) (pos: int) : 'a =
        let lineStart = if pos = 0 then -1 else s.LastIndexOf('\n', pos - 1)
        let line = (seq { 0 .. pos - 1 } |> Seq.filter (fun i -> s[i] = '\n') |> Seq.length) + 1
        let column = codePointIndex s pos - (if lineStart < 0 then -1 else codePointIndex s lineStart)
        raise (JSONDecodeError(sprintf "%s: line %d column %d (char %d)" msg line column (codePointIndex s pos)))

    let private isWhitespace c = c = ' ' || c = '\t' || c = '\n' || c = '\r'

    let rec skipWhitespace (s: string) i =
        if i < s.Length && isWhitespace s[i] then skipWhitespace s (i + 1) else i

    let private isDigit c = c >= '0' && c <= '9'

    let private hexValue c =
        if isDigit c then int c - int '0'
        elif c >= 'a' && c <= 'f' then int c - int 'a' + 10
        elif c >= 'A' && c <= 'F' then int c - int 'A' + 10
        else -1

    /// Four hex digits from i on; Python reports a bad digit at the 'u' before them.
    let private hex4 (s: string) (i: int) =
        let digits = [ for j in i .. i + 3 -> hexValue s[j] ]
        if List.contains (-1) digits then fail s "Invalid \\uXXXX escape" (i - 1)
        else digits |> List.fold (fun acc d -> acc * 16 + d) 0

    let private isHigh c = c >= 0xD800 && c <= 0xDBFF
    let private isLow c = c >= 0xDC00 && c <= 0xDFFF

    /// \uXXXX with hex the index of the first digit: appends the character(s) and returns the
    /// index after the escape. A high surrogate takes a directly following \uDC00-\uDFFF along.
    let private unicodeEscape (s: string) (text: StringBuilder) (hex: int) =
        let after = hex + 4
        if after >= s.Length then fail s "Invalid \\uXXXX escape" (hex - 1)
        let c = hex4 s hex
        let c2 =
            if isHigh c && after + 6 < s.Length && s[after] = '\\' && s[after + 1] = 'u' then hex4 s (after + 2)
            else -1
        if isLow c2 then
            text.Append(char c).Append(char c2) |> ignore
            after + 6
        else
            text.Append(char c) |> ignore
            after

    /// The escape whose letter is at index e (just after the backslash): appends it and returns the index after it.
    let private escape (s: string) (text: StringBuilder) (e: int) =
        let simple (c: char) =
            text.Append(c) |> ignore
            e + 1
        match s[e] with
        | 'u' -> unicodeEscape s text (e + 1)
        | '"' -> simple '"'
        | '\\' -> simple '\\'
        | '/' -> simple '/'
        | 'b' -> simple '\b'
        | 'f' -> simple '\f'
        | 'n' -> simple '\n'
        | 'r' -> simple '\r'
        | 't' -> simple '\t'
        | _ -> fail s "Invalid \\escape" (e - 1)

    /// scanstring: start is the index after the opening quote; returns the text and the index after the closing quote.
    let scanString (s: string) (start: int) : string * int =
        let quote = start - 1
        let text = StringBuilder()
        let rec findSpecial i =
            if i >= s.Length then i
            elif s[i] = '"' || s[i] = '\\' then i
            elif s[i] <= '\u001f' then fail s "Invalid control character at" i
            else findSpecial (i + 1)
        // Only self-recursion here, which F# always compiles to a loop: a string may hold millions of escapes.
        let rec chunk from =
            let i = findSpecial from
            if i >= s.Length then fail s "Unterminated string starting at" quote
            text.Append(s, from, i - from) |> ignore
            if s[i] = '"' then text.ToString(), i + 1
            elif i + 1 = s.Length then fail s "Unterminated string starting at" quote
            else chunk (escape s text (i + 1))
        chunk start

    let private intFromDigits (text: string) =
        let digits = if text.StartsWith('-') then text.Length - 1 else text.Length
        if digits > maxIntDigits then
            failwithf "Exceeds the limit (%d digits) for integer string conversion: value has %d digits; use sys.set_int_max_str_digits() to increase the limit" maxIntDigits digits
        Int(bigint.Parse(text, invariant))

    /// _match_number_unicode: ASCII digits only, backtracks over a bare '.', 'e' or 'e+'.
    let private matchNumber (s: string) (start: int) : Json * int =
        let last = s.Length - 1
        let rec digits i = if i <= last && isDigit s[i] then digits (i + 1) else i
        let i =
            if s[start] = '-' then
                if start + 1 > last then fail s "Expecting value" start
                start + 1
            else start
        let i =
            if s[i] >= '1' && s[i] <= '9' then digits (i + 1)
            elif s[i] = '0' then i + 1
            else fail s "Expecting value" start
        let isFraction = i < last && s[i] = '.' && isDigit s[i + 1]
        let i = if isFraction then digits (i + 2) else i
        let i, isExponent =
            if i < last && (s[i] = 'e' || s[i] = 'E') then
                let j = if i + 1 < last && (s[i + 1] = '-' || s[i + 1] = '+') then i + 2 else i + 1
                let j = digits j
                if isDigit s[j - 1] then j, true else i, false
            else i, false
        let text = s.Substring(start, i - start)
        if isFraction || isExponent then Float(Double.Parse(text, NumberStyles.Float, invariant)), i
        else intFromDigits text, i

    let private startsAt (s: string) (i: int) (word: string) =
        i + word.Length <= s.Length && String.CompareOrdinal(s, i, word, 0, word.Length) = 0

    /// scan_once: one value at index i; returns it with the index after it.
    /// Nesting recurses; where Python raises RecursionError (about 990 levels) this goes on
    /// until the stack runs low and then raises InsufficientExecutionStackException.
    let rec scanOnce (s: string) (i: int) : Json * int =
        if i >= s.Length then fail s "Expecting value" i
        match s[i] with
        | '"' ->
            let text, next = scanString s (i + 1)
            Str text, next
        | '{' ->
            RuntimeHelpers.EnsureSufficientExecutionStack()
            parseObject s (i + 1)
        | '[' ->
            RuntimeHelpers.EnsureSufficientExecutionStack()
            parseArray s (i + 1)
        | 'n' when startsAt s i "null" -> Null, i + 4
        | 't' when startsAt s i "true" -> Bool true, i + 4
        | 'f' when startsAt s i "false" -> Bool false, i + 5
        | 'N' when startsAt s i "NaN" -> Float nan, i + 3
        | 'I' when startsAt s i "Infinity" -> Float infinity, i + 8
        | '-' when startsAt s i "-Infinity" -> Float(-infinity), i + 9
        | _ -> matchNumber s i

    and parseObject (s: string) (start: int) : Json * int =
        let rec members i acc =
            if i >= s.Length || s[i] <> '"' then fail s "Expecting property name enclosed in double quotes" i
            let key, i = scanString s (i + 1)
            let i = skipWhitespace s i
            if i >= s.Length || s[i] <> ':' then fail s "Expecting ':' delimiter" i
            let value, i = scanOnce s (skipWhitespace s (i + 1))
            let acc = (key, value) :: acc
            let i = skipWhitespace s i
            if i < s.Length && s[i] = '}' then List.rev acc, i + 1
            elif i >= s.Length || s[i] <> ',' then fail s "Expecting ',' delimiter" i
            else members (skipWhitespace s (i + 1)) acc
        let i = skipWhitespace s start
        if i < s.Length && s[i] = '}' then Obj [], i + 1
        else
            let pairs, next = members i []
            Obj(dictItems pairs), next

    and parseArray (s: string) (start: int) : Json * int =
        let rec items i acc =
            let value, i = scanOnce s i
            let acc = value :: acc
            let i = skipWhitespace s i
            if i < s.Length && s[i] = ']' then List.rev acc, i + 1
            elif i >= s.Length || s[i] <> ',' then fail s "Expecting ',' delimiter" i
            else items (skipWhitespace s (i + 1)) acc
        let i = skipWhitespace s start
        if i < s.Length && s[i] = ']' then Arr [], i + 1
        else
            let values, next = items i []
            Arr values, next

/// json.dumps, following json/encoder.py of CPython 3.11.
module private Encode =

    /// Shortest round-trip digits of a positive finite float, without leading or
    /// trailing zeros, and decpt such that the value is 0.DIGITS times 10^decpt.
    let private shortestDigits (f: float) =
        let r = f.ToString("R", invariant)
        let mantissa, exponent =
            match r.IndexOf 'E' with
            | -1 -> r, 0
            | e -> r.Substring(0, e), Int32.Parse(r.Substring(e + 1), invariant)
        let whole, fraction =
            match mantissa.IndexOf '.' with
            | -1 -> mantissa, ""
            | p -> mantissa.Substring(0, p), mantissa.Substring(p + 1)
        let all = whole + fraction
        let significant = all.TrimStart '0'
        significant.TrimEnd '0', whole.Length + exponent - (all.Length - significant.Length)

    /// repr(float): positional for decimal exponents -4..15 (with '.0' when integral),
    /// otherwise 1e-05 / 1.5e+16 style.
    let floatRepr (f: float) =
        if Double.IsNaN f then "NaN"
        elif Double.IsPositiveInfinity f then "Infinity"
        elif Double.IsNegativeInfinity f then "-Infinity"
        elif f = 0.0 then (if Double.IsNegative f then "-0.0" else "0.0")
        else
            let digits, decpt = shortestDigits (abs f)
            let n = digits.Length
            let body =
                if decpt <= -4 || decpt > 16 then
                    let mantissa = if n = 1 then digits else digits.Substring(0, 1) + "." + digits.Substring 1
                    let e = decpt - 1
                    mantissa + (if e < 0 then "e-" else "e+") + (abs e).ToString("00", invariant)
                elif decpt <= 0 then "0." + String('0', -decpt) + digits
                elif decpt >= n then digits + String('0', decpt - n) + ".0"
                else digits.Substring(0, decpt) + "." + digits.Substring decpt
            (if f < 0.0 then "-" else "") + body

    let intRepr (n: bigint) =
        let text = n.ToString(invariant)
        let digits = if n.Sign < 0 then text.Length - 1 else text.Length
        if digits > maxIntDigits then
            failwithf "Exceeds the limit (%d digits) for integer string conversion; use sys.set_int_max_str_digits() to increase the limit" maxIntDigits
        text

    let private escapes =
        dict [ '"', "\\\""; '\\', "\\\\"; '\n', "\\n"; '\r', "\\r"; '\t', "\\t"; '\b', "\\b"; '\f', "\\f" ]

    /// encode_basestring(_ascii): with ensureAscii every character outside ' '..'~' is
    /// escaped (astral ones as a surrogate pair), without it only control characters.
    let appendString (out: StringBuilder) (ensureAscii: bool) (s: string) =
        out.Append('"') |> ignore
        for c in s do
            match escapes.TryGetValue c with
            | true, escape -> out.Append(escape) |> ignore
            | _ when c < ' ' || (ensureAscii && c > '~') -> out.Append("\\u").Append((int c).ToString("x4", invariant)) |> ignore
            | _ -> out.Append(c) |> ignore
        out.Append('"') |> ignore

    /// Python compares str by code point; .NET's ordinal order differs for astral characters.
    let private codePoints (s: string) =
        let rec go i acc =
            if i >= s.Length then List.rev acc
            elif Char.IsSurrogatePair(s, i) then go (i + 2) (Char.ConvertToUtf32(s[i], s[i + 1]) :: acc)
            else go (i + 1) (int s[i] :: acc)
        go 0 []

    /// sorted(d.items()) for unique keys: lists of code points compare lexicographically.
    let sortByKey (pairs: (string * Json) list) =
        pairs
        |> List.map (fun pair -> codePoints (fst pair), pair)
        |> List.sortWith (fun (a, _) (b, _) -> compare a b)
        |> List.map snd

    let rec write (o: DumpOptions) (out: StringBuilder) (level: int) (value: Json) =
        // Opens a non-empty container and returns the separator between its items.
        let openWith (bracket: char) =
            out.Append(bracket) |> ignore
            match o.Indent with
            | Some n ->
                let newline = "\n" + String(' ', max n 0 * (level + 1))
                out.Append(newline) |> ignore
                o.ItemSep + newline
            | None -> o.ItemSep
        let closeWith (bracket: char) =
            match o.Indent with
            | Some n -> out.Append('\n').Append(' ', max n 0 * level) |> ignore
            | None -> ()
            out.Append(bracket) |> ignore
        match value with
        | Null -> out.Append("null") |> ignore
        | Bool true -> out.Append("true") |> ignore
        | Bool false -> out.Append("false") |> ignore
        | Int n -> out.Append(intRepr n) |> ignore
        | Float f -> out.Append(floatRepr f) |> ignore
        | Str s -> appendString out o.EnsureAscii s
        | Arr [] -> out.Append("[]") |> ignore
        | Arr items ->
            RuntimeHelpers.EnsureSufficientExecutionStack()
            let separator = openWith '['
            items |> List.iteri (fun i item ->
                if i > 0 then out.Append(separator) |> ignore
                write o out (level + 1) item)
            closeWith ']'
        | Obj [] -> out.Append("{}") |> ignore
        | Obj pairs ->
            RuntimeHelpers.EnsureSufficientExecutionStack()
            let pairs = if o.SortKeys then sortByKey (dictItems pairs) else dictItems pairs
            let separator = openWith '{'
            pairs |> List.iteri (fun i (key, item) ->
                if i > 0 then out.Append(separator) |> ignore
                appendString out o.EnsureAscii key
                out.Append(o.KeySep) |> ignore
                write o out (level + 1) item)
            closeWith '}'

/// json.loads(s) for a str.
let parse (s: string) : Json =
    if s.Length > 0 && s[0] = char 0xFEFF then Decode.fail s "Unexpected UTF-8 BOM (decode using utf-8-sig)" 0
    let value, next = Decode.scanOnce s (Decode.skipWhitespace s 0)
    let rest = Decode.skipWhitespace s next
    if rest <> s.Length then Decode.fail s "Extra data" rest
    value

/// json.dumps(obj, indent=..., ensure_ascii=..., separators=..., sort_keys=...).
let dumps (options: DumpOptions) (value: Json) : string =
    let out = StringBuilder()
    Encode.write options out 0 value
    out.ToString()

/// Python's 'utf-8' codec: no BOM, and invalid input raises instead of becoming U+FFFD.
let private utf8 = UTF8Encoding(false, true)

/// Like open(path, 'w'), the file is emptied before anything is encoded, so a failure
/// (a lone surrogate with EnsureAscii = false, an int over 4300 digits) leaves it empty.
let private writeJson (path: string) (newline: string) (options: DumpOptions) (value: Json) =
    use file = File.Create path
    let bytes = utf8.GetBytes((dumps options value).Replace("\n", newline))
    file.Write(bytes, 0, bytes.Length)

/// json.dump(obj, open(path, 'w', encoding='utf-8'), ...): text mode writes every \n as the platform newline.
let writeFile (path: string) (options: DumpOptions) (value: Json) =
    writeJson path Environment.NewLine options value

/// json.dump to a file opened with newline='' (or json.dumps(...).encode() in binary mode).
let writeFileRaw (path: string) (options: DumpOptions) (value: Json) =
    writeJson path "\n" options value

/// json.load(open(path, encoding='utf-8')): universal newlines, and a BOM is an error as in Python.
let loadFile (path: string) : Json =
    let text = utf8.GetString(File.ReadAllBytes path)
    parse (text.Replace("\r\n", "\n").Replace('\r', '\n'))

let private kindOf (value: Json) =
    match value with
    | Null -> "None"
    | Bool _ -> "bool"
    | Int _ -> "int"
    | Float _ -> "float"
    | Str _ -> "str"
    | Arr _ -> "list"
    | Obj _ -> "dict"

let private wrongKind (expected: string) (value: Json) : 'a =
    raise (InvalidOperationException(sprintf "expected %s, got %s" expected (kindOf value)))

/// d.get(key): the value of the key in an object, None when it is absent.
let tryMember (key: string) (value: Json) : Json option =
    match value with
    | Obj pairs -> pairs |> List.tryFindBack (fun (k, _) -> k = key) |> Option.map snd
    | other -> wrongKind "dict" other

/// d[key] ('member' is an F# keyword).
let getMember (key: string) (value: Json) : Json =
    match tryMember key value with
    | Some found -> found
    | None -> raise (KeyNotFoundException(sprintf "'%s'" key))

let asString (value: Json) : string =
    match value with
    | Str s -> s
    | other -> wrongKind "str" other

let asInt (value: Json) : int =
    match value with
    | Int n -> int n
    | other -> wrongKind "int" other

/// A Float, or an Int converted like Python's float(n): correctly rounded, OverflowException when too large.
let asFloat (value: Json) : float =
    match value with
    | Float f -> f
    | Int n ->
        let f = Double.Parse(n.ToString(invariant), NumberStyles.Float, invariant)
        if Double.IsInfinity f then raise (OverflowException "int too large to convert to float") else f
    | other -> wrongKind "float" other

let asBool (value: Json) : bool =
    match value with
    | Bool b -> b
    | other -> wrongKind "bool" other

let asList (value: Json) : Json list =
    match value with
    | Arr items -> items
    | other -> wrongKind "list" other

/// The pairs of an object in dict order (a repeated key: first position, last value).
let asObj (value: Json) : (string * Json) list =
    match value with
    | Obj pairs -> dictItems pairs
    | other -> wrongKind "dict" other
