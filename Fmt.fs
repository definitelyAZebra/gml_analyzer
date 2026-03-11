/// Shared formatting primitives used by Query formatters and Report.
///
/// Single source of truth for:
///   • sanitizeStr      — escape control chars for report output
///   • escHtml          — HTML entity escaping
///   • fmtEntry         — code entry name → human-readable display
///   • eventSuffix      — extract event suffix from entry name
///   • extractObjName   — extract object name from entry name
///   • fmtReach         — ReachReason → display suffix
///   • provenance       — registry hint + return summary resolution
module GmlAnalyzer.Fmt

open GmlAnalyzer.Types
open GmlAnalyzer.Analysis


// ═══════════════════════════════════════════════════════════════════
// 1. STRING HELPERS
// ═══════════════════════════════════════════════════════════════════

/// Escape control characters so GML multi-line strings don't break report lines.
let sanitizeStr (s: string) =
    s.Replace("\\", "\\\\")
     .Replace("\n", "\\n")
     .Replace("\r", "\\r")
     .Replace("\t", "\\t")

/// HTML entity escaping.
let escHtml (s: string) =
    s.Replace("&", "&amp;")
     .Replace("<", "&lt;")
     .Replace(">", "&gt;")
     .Replace("\"", "&quot;")


// ═══════════════════════════════════════════════════════════════════
// 2. CODE ENTRY NAME PARSING
// ═══════════════════════════════════════════════════════════════════

/// GML event keywords used to split "gml_Object_o_player_Create_0" into
/// object part ("o_player") and event part ("Create_0").
let eventKeywords =
    [| "Create"; "Destroy"; "Step"; "Draw"; "Alarm"; "Other"
       "Async"; "PreCreate"; "CleanUp"; "RoomStart"; "RoomEnd"
       "AnimationEnd"; "AnimationUpdate"; "PathEnd"; "UserEvent" |]

/// Strip verbose GMS2 prefix for human-readable display:
///   "gml_Object_o_player_Create_0"   → "o_player :: Create_0"
///   "gml_GlobalScript_scr_loot_drop" → "scr_loot_drop"
let fmtEntry (entryName: string) =
    if entryName.StartsWith("gml_Object_") then
        let rest  = entryName.["gml_Object_".Length..]
        let parts = rest.Split('_')
        let mutable splitAt = parts.Length - 1
        for i in 1 .. parts.Length - 1 do
            if Array.contains parts.[i] eventKeywords then
                splitAt <- i
        let objPart   = parts.[0..splitAt-1] |> String.concat "_"
        let eventPart = parts.[splitAt..]    |> String.concat "_"
        $"{objPart} :: {eventPart}"
    elif entryName.StartsWith("gml_GlobalScript_") then
        entryName.["gml_GlobalScript_".Length..]
    elif entryName.StartsWith("gml_Script_") then
        entryName.["gml_Script_".Length..]
    else entryName

/// Extract the event suffix from a code entry name.
///   "gml_Object_o_player_Create_0" → "Create_0"
///   "gml_GlobalScript_scr_foo"     → ""
let eventSuffix (entryName: string) =
    if entryName.StartsWith("gml_Object_") then
        let rest  = entryName.["gml_Object_".Length..]
        let parts = rest.Split('_')
        let mutable splitAt = parts.Length - 1
        for i in 1 .. parts.Length - 1 do
            if Array.contains parts.[i] eventKeywords then
                splitAt <- i
        parts.[splitAt..] |> String.concat "_"
    else ""

/// Extract the object name from a code entry name.
///   "gml_Object_o_player_Create_0" → Some "o_player"
///   "gml_GlobalScript_scr_foo"     → None
let extractObjName (entryName: string) : string option =
    if entryName.StartsWith("gml_Object_") then
        let rest  = entryName.["gml_Object_".Length..]
        let parts = rest.Split('_')
        let mutable splitAt = parts.Length - 1
        for i in 1 .. parts.Length - 1 do
            if Array.contains parts.[i] eventKeywords then
                splitAt <- i
        if splitAt > 0 then Some (parts.[0..splitAt-1] |> String.concat "_")
        else None
    else None


/// Format entry context: "entry_display  (owner [event])".
///   fmtEntryCtx "gml_Object_o_player_Create_0" (Some "o_player") (Some "Create_0")
///   → "o_player :: Create_0  (o_player [Create_0])"
let fmtEntryCtx (entryName: string) (ownerObj: string option) (eventName: string option) =
    let owner = ownerObj |> Option.defaultValue "?"
    let ev = eventName |> Option.map (fun e -> $" [{e}]") |> Option.defaultValue ""
    $"{fmtEntry entryName}  ({owner}{ev})"

/// Relative path prefix from the output file to `output/CodeEntries/`.
/// When non-empty, fmtSourceRef emits markdown links instead of plain text.
/// Set by Program.fs when --md is used.
let mutable gmlRefPath = ""

/// Whether the current output is markdown format.
let mutable isMd = false

/// Markdown heading level 1.
let fmtH1 (s: string) = if isMd then $"# {s}" else $"═══ {s} ═══"
/// Markdown heading level 2.
let fmtH2 (s: string) = if isMd then $"## {s}" else $"── {s} ──"
/// Markdown heading level 3, or 2-space indent in plain text.
let fmtH3 (s: string) = if isMd then $"### {s}" else $"  {s}"
/// Markdown bullet item with `- ` prefix, or plain `  ` prefix.
let fmtItem (s: string) = if isMd then $"- {s}" else $"  {s}"
/// Markdown sub-bullet with `  - ` prefix, or plain `    ` prefix.
let fmtSubItem (s: string) = if isMd then $"  - {s}" else $"    {s}"
/// Markdown sub-sub-bullet with `    - ` prefix, or plain `      ` prefix.
let fmtSubSubItem (s: string) = if isMd then $"    - {s}" else $"      {s}"
/// Bold label in md, or 2-space indent in plain text.
let fmtLabel (s: string) = if isMd then $"**{s}**" else $"  {s}"
/// Metadata line: bullet in md, no indent in plain text.
let fmtMeta (s: string) = if isMd then $"- {s}" else s

/// Format a source reference: "script_name:42" or "o_obj :: Event_0:42".
/// Returns empty string when SourceLine is 0 (unknown).
/// When gmlRefPath is set, emits a markdown link to the GML source file.
let fmtSourceRef (codeEntryName: string) (sourceLine: int) =
    if sourceLine <= 0 then ""
    elif gmlRefPath.Length > 0 then
        let display = $"{fmtEntry codeEntryName}:{sourceLine}"
        let target = $"{gmlRefPath}{codeEntryName}.gml#L{sourceLine}"
        $" ([{display}]({target}))"
    else $" ({fmtEntry codeEntryName}:{sourceLine})"


// ═══════════════════════════════════════════════════════════════════
// 3. REACH REASON FORMATTING
// ═══════════════════════════════════════════════════════════════════

/// Format a ReachReason for display.
///   isExternal=false → suppress Direct (it's the default for internal refs).
///   isExternal=true  → always show reason.
let fmtReach (r: ReachReason) (isExternal: bool) : string =
    match r with
    | Direct      -> if isExternal then "direct" else ""
    | ViaWith obj -> $"with({obj})"
    | ViaEPO  obj -> $"epo({obj})"
    | ViaCall chain ->
        let immediate = chain |> List.head |> fmtEntry
        if chain.Length = 1 then $"\u2190 {immediate}"
        else $"\u2190 {immediate} \u2190 \u2026 \u2190 {chain |> List.last |> fmtEntry}"

/// Format reach reason for internal refs (legacy format with brackets).
let fmtReachInternal (r: ReachReason) =
    match r with
    | Direct      -> ""
    | ViaWith obj -> $"  [with({obj})]"
    | ViaEPO  obj -> $"  [epo({obj})]"
    | ViaCall chain ->
        let immediate = chain |> List.head |> fmtEntry
        if chain.Length = 1 then $"  [\u2190 {immediate}]"
        else
            let root = chain |> List.last |> fmtEntry
            $"  [\u2190 {immediate} \u2190 \u2026 \u2190 {root}]"

/// Format reach reason for external refs (legacy format with brackets).
let fmtReachExternal (r: ReachReason) =
    match r with
    | Direct      -> "  [direct]"
    | ViaWith obj -> $"  [with({obj})]"
    | ViaEPO  obj -> $"  [epo({obj})]"
    | ViaCall chain ->
        let immediate = chain |> List.head |> fmtEntry
        if chain.Length = 1 then $"  [call \u2190 {immediate}]"
        else
            let root = chain |> List.last |> fmtEntry
            $"  [call \u2190 {immediate} \u2190 \u2026 \u2190 {root}]"


// ═══════════════════════════════════════════════════════════════════
// 4. PROVENANCE RESOLUTION
// ═══════════════════════════════════════════════════════════════════

/// Extract the callee name from a function-call-shaped expression string.
///   "scr_item_get_asset(data, \"Name\")" → Some "scr_item_get_asset"
///   "via ds_map_replace(data, ...)"      → Some "ds_map_replace"
let tryExtractCallee (expr: string) : string option =
    let expr' = if expr.StartsWith("via ") then expr.[4..] else expr
    let idx = expr'.IndexOf('(')
    if idx > 0 then
        let name = expr'.[..idx-1].Trim()
        if name.Length > 0 && not (name.Contains(' ')) then Some name
        else None
    else None

/// Split a call expression's argument list, respecting nested parens.
let splitArgs (argsStr: string) : string list =
    let mutable depth = 0
    let mutable start = 0
    let result = ResizeArray<string>()
    for i in 0 .. argsStr.Length - 1 do
        match argsStr.[i] with
        | '(' -> depth <- depth + 1
        | ')' -> depth <- depth - 1
        | ',' when depth = 0 ->
            result.Add(argsStr.[start..i-1].Trim())
            start <- i + 1
        | _ -> ()
    result.Add(argsStr.[start..].Trim())
    result |> Seq.toList

/// Try to extract a string literal value: "\"foo\"" → Some "foo".
let tryUnquote (s: string) : string option =
    if s.Length >= 2 && s.[0] = '"' && s.[s.Length - 1] = '"' then
        Some (s.[1..s.Length-2])
    else None

let private maxReturnDisplay = 8

/// Build provenance annotation lines for a write expression.
/// Tries registry hints first, then falls back to return summary.
let buildProvenance (ctx: AnalysisContext) (exprOpt: string option) : string list =
    match exprOpt with
    | None -> []
    | Some expr ->
        // Try registry hint first
        let regResult =
            match tryExtractCallee expr with
            | None -> None
            | Some calleeName ->
                let baseName =
                    if calleeName.StartsWith("gml_GlobalScript_") then calleeName.["gml_GlobalScript_".Length..]
                    elif calleeName.StartsWith("gml_Script_") then calleeName.["gml_Script_".Length..]
                    else calleeName
                let hintOpt =
                    ctx.RegistryHints.TryFind baseName
                    |> Option.orElse (ctx.RegistryHints.TryFind calleeName)
                match hintOpt with
                | None -> None
                | Some hint ->
                    let openParen = expr.IndexOf('(')
                    let closeParen = expr.LastIndexOf(')')
                    if openParen > 0 && closeParen > openParen then
                        let args = splitArgs expr.[openParen+1..closeParen-1]
                        if args.Length > hint.LookupParam then
                            match tryUnquote args.[hint.LookupParam] with
                            | Some lookupKey ->
                                match hint.Entries.TryFind lookupKey with
                                | Some template ->
                                    let mutable result = template
                                    for i in 0 .. args.Length - 1 do
                                        result <- result.Replace($"{{{i}}}", args.[i])
                                    Some [ $"\u21aa registry: {sanitizeStr result}"
                                           $"  via {hint.BackingStore} \u2190 {hint.Initializer}" ]
                                | None -> None
                            | None -> None
                        else None
                    else None
        match regResult with
        | Some lines -> lines
        | None ->
            // Fall back to return summary
            match tryExtractCallee expr with
            | None -> []
            | Some calleeName ->
                match resolveCallee ctx.EntryIndex calleeName with
                | None -> []
                | Some resolved ->
                    match ctx.ScriptReturnIndex.TryFind resolved with
                    | None | Some [] -> []
                    | Some retExprs ->
                        [ for e in retExprs |> List.truncate maxReturnDisplay ->
                            $"\u21aa returns: {sanitizeStr e}"
                          if retExprs.Length > maxReturnDisplay then
                            yield $"\u21aa ... +{retExprs.Length - maxReturnDisplay} more" ]

/// Format provenance with a custom indent prefix.
/// Legacy wrapper used by Query.fs formatReport.
let fmtWriteProvenance (ctx: AnalysisContext) (indent: string) (exprOpt: string option) : string list =
    buildProvenance ctx exprOpt
    |> List.map (fun line -> indent + line)
