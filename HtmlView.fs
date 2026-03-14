/// Lightweight HTML view layer — renders analysis output as self-contained
/// HTML files with a clean, readable light theme.
///
/// Uses Giraffe.ViewEngine for type-safe HTML generation.  Each command
/// has a dedicated render function that takes raw analysis data (no
/// intermediate Result types) and produces a complete HTML string.
module GmlAnalyzer.HtmlView

open System
open System.IO
open Giraffe.ViewEngine
open GmlAnalyzer.Types
open GmlAnalyzer.Compute
open GmlAnalyzer.Graph
open GmlAnalyzer.Fmt
open GmlAnalyzer.EventAlgebra
open GmlAnalyzer.AccessView
open GmlAnalyzer.QueryEvents
open GmlAnalyzer.QueryProtocol
open GmlAnalyzer.QueryHybrid
open GmlAnalyzer.Query
open GmlAnalyzer.QueryDiff

open AngleSharp
open AngleSharp.Html.Parser
open AngleSharp.Html


// ═══════════════════════════════════════════════════════════════════
// 1. CSS THEME (light, readable)
// ═══════════════════════════════════════════════════════════════════

let private lightCss = """
:root {
  --bg: #ffffff;
  --bg-alt: #f8f9fa;
  --bg-hover: #f1f3f5;
  --text: #212529;
  --text-muted: #868e96;
  --heading: #343a40;
  --border: #dee2e6;
  --accent: #5c7cfa;
  --code-text: #6741d9;
  --empty: #adb5bd;
}
* { box-sizing: border-box; margin: 0; padding: 0; }
body {
  font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, sans-serif;
  color: var(--text);
  background: var(--bg);
  line-height: 1.6;
  padding: 2rem 3rem;
  max-width: 960px;
  margin: 0 auto;
}
h1 {
  font-size: 1.5rem;
  color: var(--heading);
  margin-bottom: 1.5rem;
  font-weight: 600;
  border-bottom: 2px solid var(--border);
  padding-bottom: 0.5rem;
}
h2 {
  font-size: 1.1rem;
  color: var(--heading);
  margin: 1.5rem 0 0.75rem;
  font-weight: 600;
}
.not-found {
  color: var(--text-muted);
  font-style: italic;
  padding: 1rem;
  background: var(--bg-alt);
  border-radius: 6px;
  border: 1px dashed var(--border);
}
.empty {
  color: var(--empty);
  font-style: italic;
  margin: 0.5rem 0;
}
.badge {
  display: inline-block;
  background: var(--bg-alt);
  border: 1px solid var(--border);
  border-radius: 999px;
  padding: 0.1rem 0.6rem;
  font-size: 0.85rem;
  color: var(--text-muted);
  margin-left: 0.5rem;
  font-weight: 400;
}
table {
  width: 100%;
  border-collapse: collapse;
  margin: 0.5rem 0 1rem;
  font-size: 0.9rem;
}
th {
  text-align: left;
  padding: 0.5rem 0.75rem;
  background: var(--bg-alt);
  border-bottom: 2px solid var(--border);
  font-weight: 600;
  color: var(--text-muted);
  font-size: 0.8rem;
  text-transform: uppercase;
  letter-spacing: 0.05em;
}
td {
  padding: 0.4rem 0.75rem;
  border-bottom: 1px solid var(--border);
}
tr:hover td { background: var(--bg-hover); }
.entry {
  color: var(--code-text);
  font-family: "Cascadia Code", "Fira Code", "JetBrains Mono", monospace;
  font-size: 0.85rem;
}
.event {
  color: var(--text-muted);
  font-size: 0.85rem;
}
.meta {
  color: var(--text-muted);
  font-size: 0.85rem;
  margin-bottom: 1rem;
}
footer {
  margin-top: 2rem;
  padding-top: 1rem;
  border-top: 1px solid var(--border);
  color: var(--text-muted);
  font-size: 0.75rem;
}
"""


// ═══════════════════════════════════════════════════════════════════
// 2. PAGE WRAPPER
// ═══════════════════════════════════════════════════════════════════

/// Re-parse and re-serialize HTML with AngleSharp's PrettyMarkupFormatter,
/// producing properly indented, human-readable output.
let private prettyPrintHtml (html: string) : string =
    let parser = HtmlParser()
    let document = parser.ParseDocument(html)
    let formatter = PrettyMarkupFormatter()
    formatter.Indentation <- "  "
    formatter.NewLine <- "\n"
    document.ToHtml(formatter)

/// Wrap content nodes in a complete HTML document with the light theme.
let private wrapPage (pageTitle: string) (content: XmlNode list) : string =
    html [] [
        head [] [
            meta [ _charset "utf-8" ]
            title [] [ str pageTitle ]
            style [] [ rawText lightCss ]
        ]
        body [] content
    ]
    |> RenderView.AsString.htmlDocument
    |> prettyPrintHtml


// ═══════════════════════════════════════════════════════════════════
// 3. FILE OUTPUT
// ═══════════════════════════════════════════════════════════════════

/// Sanitize a string so it is safe to use in a file name.
let private sanitizeForFilename (s: string) : string =
    s |> Seq.map (fun c -> if Char.IsLetterOrDigit c || c = '_' || c = '-' then c else '_') |> Seq.toArray |> System.String

/// Write HTML content to a file and return the absolute path.
/// - subject: the primary analysis target (object name, script name, etc.) — included in the filename.
/// - outDir: optional output directory override; defaults to the system temp gml_analyzer folder.
let writeHtml (prefix: string) (subject: string) (outDir: string option) (htmlContent: string) : string =
    let dir = outDir |> Option.defaultWith (fun () -> Path.Combine(Path.GetTempPath(), "gml_analyzer"))
    Directory.CreateDirectory(dir) |> ignore
    let ts = DateTime.Now.ToString("yyyyMMdd_HHmmss")
    let safe = sanitizeForFilename subject
    let filename = if safe = "" then $"{prefix}_{ts}.html" else $"{prefix}_{safe}_{ts}.html"
    let path = Path.Combine(dir, filename)
    File.WriteAllText(path, htmlContent, Text.Encoding.UTF8)
    path


// ═══════════════════════════════════════════════════════════════════
// 4. CALLERS VIEW
// ═══════════════════════════════════════════════════════════════════

/// Render the callers analysis as a self-contained HTML page.
let renderCallers
    (target: string)
    (found: bool)
    (directCallers: {| Entry: string; Owner: string option; Event: string option |} list)
    (transitiveCallers: {| Entry: string; Owner: string option; Event: string option |} list)
    : string =

    let callerRow (entryName: string) (eventName: string option) =
        tr [] [
            td [ _class "entry" ] [ str (fmtEntry entryName) ]
            td [ _class "event" ] [ str (eventName |> Option.defaultValue "\u2014") ]
        ]

    let callerSection (sectionTitle: string) (callers: {| Entry: string; Owner: string option; Event: string option |} list) =
        let sorted = callers |> List.sortBy (fun c -> c.Entry)
        div [] [
            h2 [] [
                str sectionTitle
                span [ _class "badge" ] [ str (string callers.Length) ]
            ]
            if callers.IsEmpty then
                p [ _class "empty" ] [ str "(none)" ]
            else
                table [] [
                    thead [] [
                        tr [] [
                            th [] [ str "Code Entry" ]
                            th [] [ str "Event" ]
                        ]
                    ]
                    tbody [] [
                        for c in sorted -> callerRow c.Entry c.Event
                    ]
                ]
        ]

    let targetDisplay = fmtEntry target
    let content =
        if not found then
            [ h1 [] [ str $"Callers of: {targetDisplay}" ]
              p [ _class "not-found" ] [ str $"'{target}' not found in IR." ] ]
        else
            [ h1 [] [ str $"Callers of: {targetDisplay}" ]
              callerSection "Direct Callers" directCallers
              callerSection "Transitive Callers" transitiveCallers ]

    wrapPage $"Callers \u2014 {targetDisplay}" content


// ═══════════════════════════════════════════════════════════════════
// 5. FIELD WRITES VIEW
// ═══════════════════════════════════════════════════════════════════

/// Render field-writes analysis as HTML.
/// Takes raw (entryName, VarAccess) pairs + graph ownership map.
let renderFieldWrites
    (graph: Graph)
    (fieldName: string)
    (writes: (string * VarAccess) list)
    (entryOwner: Map<string, string>)
    : string =
    let titleDisplay = escHtml fieldName
    if writes.IsEmpty then
        wrapPage $"Field Writes \u2014 {fieldName}" [
            h1 [] [ str $"Field Writes: {titleDisplay}" ]
            p [ _class "not-found" ] [ str $"Field '{fieldName}' not found in IR." ]
        ]
    else

    let sorted = writes |> List.sortBy fst
    let byOwner =
        sorted
        |> List.groupBy (fun (en, _) -> entryOwner.TryFind en |> Option.defaultValue "?")
        |> List.sortBy fst

    let ownerSection (owner: string) (rows: (string * VarAccess) list) =
        div [] [
            h2 [] [
                str owner
                span [ _class "badge" ] [ str (string rows.Length) ]
            ]
            table [] [
                thead [] [
                    tr [] [
                        th [] [ str "Code Entry" ]
                        th [] [ str "Target" ]
                        th [] [ str "Expression" ]
                    ]
                ]
                tbody [] [
                    for (en, va) in rows ->
                        let provenance = buildProvenance graph va.WrittenExpr
                        tr [] [
                            td [ _class "entry" ] [ str (fmtEntry en) ]
                            td [ _class "event" ] [
                                str (match va.Kind with AccessKind.DotAccess -> va.TargetObj |> Option.defaultValue "?" | _ -> "\u2014")
                            ]
                            td [] [
                                match va.WrittenExpr with
                                | Some e -> yield code [] [ str (escHtml (sanitizeStr e)) ]
                                | None   -> yield span [ _class "empty" ] [ str "\u2014" ]
                                for line in provenance do
                                    yield div [ _class "meta" ] [ str ("\u21aa " + escHtml line) ]
                            ]
                        ]
                ]
            ]
        ]

    wrapPage $"Field Writes \u2014 {fieldName}" [
        yield h1 [] [
            str $"Field Writes: {titleDisplay}"
            span [ _class "badge" ] [ str (string writes.Length) ]
        ]
        for owner, rows in byOwner do
            yield ownerSection owner rows
    ]


// ═══════════════════════════════════════════════════════════════════
// 6. GLOBAL ACCESS VIEW
// ═══════════════════════════════════════════════════════════════════

/// Render global-variable access analysis as HTML.
let renderGlobalAccesses
    (varName: string)
    (accesses: {| Entry: string; Owner: string; Event: string; Access: VarAccess |} list)
    : string =
    let titleDisplay = $"global.{escHtml varName}"
    if accesses.IsEmpty then
        wrapPage $"Global \u2014 {varName}" [
            h1 [] [ str $"Global Variable: {titleDisplay}" ]
            p [ _class "not-found" ] [ str $"Global variable '{varName}' not found (as Global access) in IR." ]
        ]
    else

    let reads  = accesses |> List.filter (fun a -> not a.Access.IsWrite)
    let writes = accesses |> List.filter (fun a -> a.Access.IsWrite)

    let accessTable (label: string) (rows: {| Entry: string; Owner: string; Event: string; Access: VarAccess |} list) (exprHeader: string) (exprFn: VarAccess -> string option) =
        if rows.IsEmpty then
            div [] []
        else
        let byOwner =
            rows
            |> List.groupBy (fun a -> a.Owner)
            |> List.sortBy fst

        div [] [
            yield h2 [] [
                str label
                span [ _class "badge" ] [ str (string rows.Length) ]
            ]
            for owner, ownerRows in byOwner do
                yield div [] [
                    h3 [] [
                        str owner
                        span [ _class "badge" ] [ str (string ownerRows.Length) ]
                    ]
                    table [] [
                        thead [] [
                            tr [] [
                                th [] [ str "Code Entry" ]
                                th [] [ str "Event" ]
                                th [] [ str "Key" ]
                                th [] [ str exprHeader ]
                            ]
                        ]
                        tbody [] [
                            for a in ownerRows ->
                                tr [] [
                                    td [ _class "entry" ] [ str (fmtEntry a.Entry) ]
                                    td [ _class "event" ] [ str (if a.Event <> "" then a.Event else "\u2014") ]
                                    td [] [ str (match a.Access.DsMapKey with Some k -> $"\"{k}\"" | None -> "\u2014") ]
                                    td [] [
                                        match exprFn a.Access with
                                        | Some e -> yield code [] [ str (escHtml (sanitizeStr e)) ]
                                        | None   -> yield span [ _class "empty" ] [ str "\u2014" ]
                                    ]
                                ]
                        ]
                    ]
                ]
        ]

    // ds_map key summary
    let keyedAccesses = accesses |> List.filter (fun a -> a.Access.DsMapKey.IsSome)
    let keySummary =
        if keyedAccesses.IsEmpty then div [] []
        else
            let byKey =
                keyedAccesses
                |> List.groupBy (fun a -> a.Access.DsMapKey.Value)
                |> List.sortBy fst
            div [] [
                h2 [] [ str "ds_map Keys" ]
                table [] [
                    thead [] [
                        tr [] [
                            th [] [ str "Key" ]
                            th [] [ str "Reads" ]
                            th [] [ str "Writes" ]
                            th [] [ str "Owners" ]
                        ]
                    ]
                    tbody [] [
                        for key, refs in byKey ->
                            let rCount = refs |> List.filter (fun a -> not a.Access.IsWrite) |> List.length
                            let wCount = refs |> List.filter (fun a -> a.Access.IsWrite) |> List.length
                            let owners = refs |> List.map (fun a -> a.Owner) |> List.distinct |> List.sort |> String.concat ", "
                            tr [] [
                                td [] [ str $"\"{key}\"" ]
                                td [] [ str (string rCount) ]
                                td [] [ str (string wCount) ]
                                td [ _class "meta" ] [ str owners ]
                            ]
                    ]
                ]
            ]

    let metaLine = p [ _class "meta" ] [ str $"Reads: {reads.Length}   Writes: {writes.Length}" ]

    wrapPage $"Global \u2014 {varName}" [
        h1 [] [ str $"Global Variable: {titleDisplay}" ]
        metaLine
        accessTable "Writes" writes "Expression" (fun va -> va.WrittenExpr)
        accessTable "Reads" reads "Context" (fun va -> va.ReadContext)
        keySummary
    ]


// ═══════════════════════════════════════════════════════════════════
// 5. DATA SOURCES
// ═══════════════════════════════════════════════════════════════════

/// Render data-sources analysis as HTML.
/// globalReads: (field, codeEntry, isDirect) list
/// selfWrites: (field, dsMapKey option, codeEntry) list
/// ancestorGuards: string list
let renderDataSources
    (targetEntry: string)
    (globalReads: (string * string * bool) list)
    (selfWrites: (string * string option * string) list)
    (ancestorGuards: string list)
    =

    let globalSection =
        if globalReads.IsEmpty then
            div [] [ h2 [] [ str "Reads Global"; span [ _class "badge" ] [ str "0" ] ] ]
        else
        let byField = globalReads |> List.groupBy (fun (f, _, _) -> f) |> List.sortBy fst
        div [] [
            h2 [] [ str "Reads Global"; span [ _class "badge" ] [ str (string globalReads.Length) ] ]
            table [] [
                thead [] [
                    tr [] [
                        th [] [ str "Global Field" ]
                        th [] [ str "Sources" ]
                        th [] [ str "Via" ]
                    ]
                ]
                tbody [] [
                    for field, refs in byField ->
                        let sources = refs |> List.map (fun (_, ce, _) -> fmtEntry ce) |> List.distinct |> String.concat ", "
                        let allDirect = refs |> List.forall (fun (_, _, d) -> d)
                        tr [] [
                            td [ _class "entry" ] [ str $"global.{field}" ]
                            td [] [ str sources ]
                            td [ _class "meta" ] [ str (if allDirect then "direct" else "indirect") ]
                        ]
                ]
            ]
        ]

    let selfSection =
        if selfWrites.IsEmpty then
            div [] [ h2 [] [ str "Sets Fields (Self)"; span [ _class "badge" ] [ str "0" ] ] ]
        else
        let distinctFields =
            selfWrites
            |> List.map (fun (f, k, _) -> QualifiedField.fmt (QualifiedField.ofAccess f k))
            |> List.distinct |> List.sort
        div [] [
            h2 [] [ str "Sets Fields (Self)"; span [ _class "badge" ] [ str (string distinctFields.Length) ] ]
            ul [] [
                for f in distinctFields -> li [] [ code [] [ str f ] ]
            ]
        ]

    let guardSection =
        if ancestorGuards.IsEmpty then div [] []
        else
        div [] [
            h2 [] [ str "Ancestor Guards"; span [ _class "badge" ] [ str (string ancestorGuards.Length) ] ]
            ul [] [
                for g in ancestorGuards ->
                    li [] [ code [] [ str $"object_is_ancestor(_, {g})" ] ]
            ]
        ]

    wrapPage $"Data Sources \u2014 {fmtEntry targetEntry}" [
        h1 [] [ str $"Data Sources: {fmtEntry targetEntry}" ]
        globalSection
        selfSection
        guardSection
    ]


// ═══════════════════════════════════════════════════════════════════
// 6. REACHABLE FILES
// ═══════════════════════════════════════════════════════════════════

/// Render reachable-files analysis as HTML.
/// Each entry has: Entry, Owner, Event, Lines, Reason, CalledFrom.
let renderReachableFiles
    (targetObjects: string list)
    (direct: {| Entry: string; Owner: string option; Event: string option; Lines: int; Reason: ReachReason; CalledFrom: string option |} list)
    (calledScripts: {| Entry: string; Owner: string option; Event: string option; Lines: int; Reason: ReachReason; CalledFrom: string option |} list)
    (externalActors: {| Entry: string; Owner: string option; Event: string option; Lines: int; Reason: ReachReason; CalledFrom: string option |} list)
    =

    let entryDisplay (e: {| Entry: string; Owner: string option; Event: string option; Lines: int; Reason: ReachReason; CalledFrom: string option |}) =
        let ctx =
            match e.Owner, e.Event with
            | Some o, Some ev -> $" ({o} / {ev})"
            | Some o, None -> $" ({o})"
            | _ -> ""
        $"{fmtEntry e.Entry}{ctx}"

    let mechanism (e: {| Entry: string; Owner: string option; Event: string option; Lines: int; Reason: ReachReason; CalledFrom: string option |}) =
        match e.Reason with
        | Direct -> "direct"
        | ViaWith target -> $"with({target})"
        | ViaEPO target -> $"epo({target})"
        | ViaCall _ -> e.CalledFrom |> Option.map (fun f -> $"\u2190 {f}") |> Option.defaultValue "\u2014"

    let sectionTable (label: string) (count: int) (rows: XmlNode list) =
        if count = 0 then div [] []
        else
        div [] [
            h2 [] [ str label; span [ _class "badge" ] [ str (string count) ] ]
            table [] [
                thead [] [
                    tr [] [
                        th [] [ str "Code Entry" ]
                        th [] [ str "~Lines" ]
                        th [] [ str "Via" ]
                    ]
                ]
                tbody [] rows
            ]
        ]

    let directRows =
        [ for e in direct ->
            tr [] [
                td [ _class "entry" ] [ str (entryDisplay e) ]
                td [] [ str (string e.Lines) ]
                td [ _class "meta" ] [ str "direct" ]
            ] ]

    let calledRows =
        [ for e in calledScripts ->
            tr [] [
                td [ _class "entry" ] [ str (fmtEntry e.Entry) ]
                td [] [ str (string e.Lines) ]
                td [ _class "meta" ] [ str (mechanism e) ]
            ] ]

    let externalRows =
        [ for e in externalActors ->
            tr [] [
                td [ _class "entry" ] [ str (entryDisplay e) ]
                td [] [ str (string e.Lines) ]
                td [ _class "meta" ] [ str (mechanism e) ]
            ] ]

    let targets = targetObjects |> String.concat ", "
    let total = direct.Length + calledScripts.Length + externalActors.Length

    wrapPage $"Reachable Files \u2014 {targets}" [
        h1 [] [ str $"Reachable Files: {targets}" ]
        p [ _class "meta" ] [
            str $"Direct: {direct.Length}   Called scripts: {calledScripts.Length}   External actors: {externalActors.Length}   Total: {total}"
        ]
        sectionTable $"Priority 1 \u2014 Direct (owned events)" direct.Length directRows
        sectionTable $"Priority 2 \u2014 Called Scripts" calledScripts.Length calledRows
        sectionTable $"Priority 3 \u2014 External Actors" externalActors.Length externalRows
    ]

// ═══════════════════════════════════════════════════════════════════
// 7. EFFECTIVE EVENTS
// ═══════════════════════════════════════════════════════════════════

/// Render effective-events analysis as HTML.
let renderEffectiveEvents
    (targetObject: string)
    (ancestorChain: string list)
    (events: {| EventName: string; Layers: EventLayer list |} list)
    (euNodes: {| EventName: string; CodeEntryName: string option
                 Callers: {| CodeEntry: string; OwnerObject: string option
                             EventName: string option; CallExpr: string |} list |} list)
    : string =
    let kindTag = function Defined -> "DEF" | Overrides -> "OVR" | Extends -> "EXT"
    let kindClass = function Defined -> "kind-def" | Overrides -> "kind-ovr" | Extends -> "kind-ext"

    let eventsSection =
        div [] [
            yield h2 [] [ str "Events"; span [ _class "badge" ] [ str (string events.Length) ] ]
            if events.IsEmpty then
                yield p [ _class "empty" ] [ str "(no events)" ]
            else
                yield table [] [
                    thead [] [
                        tr [] [
                            th [] [ str "Event" ]
                            th [] [ str "Layers" ]
                        ]
                    ]
                    tbody [] [
                        for ev in events ->
                            let layers =
                                ev.Layers
                                |> List.map (fun l -> $"{l.ObjectName}({kindTag l.Kind})")
                                |> String.concat " → "
                            tr [] [
                                td [ _class "entry" ] [ str ev.EventName ]
                                td [] [ str layers ]
                            ]
                    ]
                ]
            // Detail sections per event
            for ev in events do
                let hasDetail =
                    ev.Layers |> List.exists (fun l ->
                        not l.UserScriptCalls.IsEmpty
                        || not l.EventPerforms.IsEmpty
                        || not l.EventPerformObjects.IsEmpty)
                if hasDetail then
                    yield details [] [
                        summary [] [ str $"{ev.EventName} — layer details" ]
                        table [] [
                            thead [] [
                                tr [] [
                                    th [] [ str "Layer" ]
                                    th [] [ str "Kind" ]
                                    th [] [ str "Calls / Dispatches" ]
                                ]
                            ]
                            tbody [] [
                                for layer in ev.Layers do
                                    let items = [
                                        yield! layer.UserScriptCalls |> List.map (fun sc -> $"→ {fmtEntry sc}")
                                        yield! layer.EventPerforms |> List.map (fun ep ->
                                            $"event_perform({ep.EventType}, {ep.EventSubtype})")
                                        yield! layer.EventPerformObjects |> List.map (fun epo ->
                                            $"epo({epo.ObjectName}, {epo.EventType}, {epo.EventSubtype})")
                                    ]
                                    if not items.IsEmpty then
                                        yield tr [] [
                                            td [] [ str layer.ObjectName ]
                                            td [ _class (kindClass layer.Kind) ] [ str (kindTag layer.Kind) ]
                                            td [] [
                                                ul [ _style "margin:0;padding-left:1.2em" ] [
                                                    for item in items -> li [] [ str item ]
                                                ]
                                            ]
                                        ]
                            ]
                        ]
                    ]
        ]

    let euSection =
        if euNodes.IsEmpty then div [] []
        else
        div [] [
            h2 [] [ str "Event-User Dispatch Map"; span [ _class "badge" ] [ str (string euNodes.Length) ] ]
            table [] [
                thead [] [
                    tr [] [
                        th [] [ str "Event" ]
                        th [] [ str "Label" ]
                        th [] [ str "Implementation" ]
                        th [] [ str "Callers" ]
                    ]
                ]
                tbody [] [
                    for node in euNodes ->
                        let impl =
                            match node.CodeEntryName with
                            | Some ce -> fmtEntry ce
                            | None -> "(not implemented)"
                        let callerList =
                            if node.Callers.IsEmpty then "—"
                            else
                                node.Callers
                                |> List.sortBy (fun c -> c.CodeEntry)
                                |> List.map (fun c ->
                                    let ev = c.EventName |> Option.map (fun e -> $" [{e}]") |> Option.defaultValue ""
                                    $"{fmtEntry c.CodeEntry}{ev}")
                                |> String.concat "; "
                        tr [] [
                            td [ _class "entry" ] [ str node.EventName ]
                            td [ _class "meta" ] [ str (euLabel node.EventName) ]
                            td [ _class "entry" ] [ str impl ]
                            td [] [ str callerList ]
                        ]
                ]
            ]
        ]

    let chain = ancestorChain |> String.concat " → "
    wrapPage $"Effective Events — {targetObject}" [
        h1 [] [ str $"Effective Events: {targetObject}" ]
        p [ _class "meta" ] [
            str $"Ancestors ({ancestorChain.Length}): {chain}"
        ]
        eventsSection
        euSection
    ]


// ═══════════════════════════════════════════════════════════════════
// 8. EVENT FLOW
// ═══════════════════════════════════════════════════════════════════

let private qualifyField field dsMapKey = QualifiedField.fmt (QualifiedField.ofAccess field dsMapKey)

/// Render event-flow analysis as HTML. If summary=true, show compact view.
let renderEventFlow
    (targetObject: string)
    (ancestorChain: string list)
    (events: {| EventName: string
                Defines: {| FieldName: string; DsMapKey: string option
                            WrittenExpr: string option; SourceLine: int
                            CodeEntryName: string |} list
                Uses: {| FieldName: string; DsMapKey: string option
                         ReadContext: string option; SourceLine: int
                         CodeEntryName: string |} list |} list)
    (dependencies: {| ConsumerEvent: string; ProducerEvent: string
                      QualifiedField: string |} list)
    (unresolved: string list)
    (summary: bool)
    : string =
    let titleLabel = if summary then "Event Flow Summary" else "Event Flow"

    let eventDetailSection =
        if summary then
            // Compact event table
            div [] [
                h2 [] [ str "Events" ]
                table [] [
                    thead [] [
                        tr [] [
                            th [] [ str "Event" ]
                            th [] [ str "Defines" ]
                            th [] [ str "Uses" ]
                        ]
                    ]
                    tbody [] [
                        for ev in events ->
                            tr [] [
                                td [ _class "entry" ] [ str ev.EventName ]
                                td [] [ str (string ev.Defines.Length) ]
                                td [] [ str (string ev.Uses.Length) ]
                            ]
                    ]
                ]
            ]
        else
            // Per-event define/use details
            div [] [
                for ev in events do
                    yield h2 [] [
                        str ev.EventName
                        span [ _class "badge" ] [ str $"W:{ev.Defines.Length}  R:{ev.Uses.Length}" ]
                    ]
                    if not ev.Defines.IsEmpty then
                        yield h3 [] [ str "DEFINES" ]
                        yield table [] [
                            thead [] [
                                tr [] [
                                    th [] [ str "" ]
                                    th [] [ str "Field" ]
                                    th [] [ str "Expression" ]
                                    th [] [ str "Source" ]
                                ]
                            ]
                            tbody [] [
                                for d in ev.Defines |> List.sortBy (fun d -> d.FieldName) ->
                                    let qf = qualifyField d.FieldName d.DsMapKey
                                    tr [] [
                                        td [ _class "meta" ] [ str "W" ]
                                        td [ _class "entry" ] [ str qf ]
                                        td [] [
                                            match d.WrittenExpr with
                                            | Some e -> code [] [ str (escHtml (sanitizeStr e)) ]
                                            | None -> span [ _class "empty" ] [ str "—" ]
                                        ]
                                        td [ _class "meta" ] [
                                            if d.SourceLine > 0 then str $"{fmtEntry d.CodeEntryName}:{d.SourceLine}"
                                        ]
                                    ]
                            ]
                        ]
                    if not ev.Uses.IsEmpty then
                        yield h3 [] [ str "USES" ]
                        yield table [] [
                            thead [] [
                                tr [] [
                                    th [] [ str "" ]
                                    th [] [ str "Field" ]
                                    th [] [ str "Source" ]
                                ]
                            ]
                            tbody [] [
                                for u in ev.Uses |> List.sortBy (fun u -> u.FieldName) ->
                                    let qf = qualifyField u.FieldName u.DsMapKey
                                    tr [] [
                                        td [ _class "meta" ] [ str "R" ]
                                        td [ _class "entry" ] [ str qf ]
                                        td [ _class "meta" ] [
                                            if u.SourceLine > 0 then str $"{fmtEntry u.CodeEntryName}:{u.SourceLine}"
                                        ]
                                    ]
                            ]
                        ]
            ]

    let depsSection =
        if dependencies.IsEmpty then div [] []
        else
        let byConsumer =
            dependencies
            |> List.groupBy (fun d -> d.ConsumerEvent)
            |> List.sortBy fst
        div [] [
            h2 [] [
                str "Cross-Event Dependencies"
                span [ _class "badge" ] [ str (string dependencies.Length) ]
            ]
            if summary then
                // Compact: one line per consumer
                ul [] [
                    for evName, deps in byConsumer ->
                        let producers = deps |> List.map (fun d -> d.ProducerEvent) |> List.distinct |> String.concat ", "
                        let fields = deps |> List.map (fun d -> d.QualifiedField) |> List.distinct
                        li [] [ str $"{evName} ← {producers}  ({fields.Length} fields)" ]
                ]
            else
                table [] [
                    thead [] [
                        tr [] [
                            th [] [ str "Consumer" ]
                            th [] [ str "Field" ]
                            th [] [ str "← Producer" ]
                        ]
                    ]
                    tbody [] [
                        for evName, deps in byConsumer do
                            for d in deps ->
                                tr [] [
                                    td [ _class "entry" ] [ str d.ConsumerEvent ]
                                    td [ _class "entry" ] [ str d.QualifiedField ]
                                    td [] [ str d.ProducerEvent ]
                                ]
                    ]
                ]
        ]

    let unresolvedSection =
        if unresolved.IsEmpty then div [] []
        else
        div [] [
            h2 [] [
                str "Unresolved Reads"
                span [ _class "badge" ] [ str (string unresolved.Length) ]
            ]
            p [ _class "meta" ] [ str "Read in some event but never written by any event of this object" ]
            ul [] [
                for f in unresolved -> li [ _class "entry" ] [ str f ]
            ]
        ]

    let ancestors = ancestorChain |> String.concat " → "
    wrapPage $"{titleLabel} — {targetObject}" [
        h1 [] [ str $"{titleLabel}: {targetObject}" ]
        p [ _class "meta" ] [
            str $"Ancestors: {ancestors}   Events: {events.Length}   Dependencies: {dependencies.Length}   Unresolved: {unresolved.Length}"
        ]
        eventDetailSection
        depsSection
        unresolvedSection
    ]


// ═══════════════════════════════════════════════════════════════════
// 9. FIELD CONFLICTS
// ═══════════════════════════════════════════════════════════════════

/// Render field-conflicts analysis as HTML.
let renderFieldConflicts
    (targetObject: string)
    (eventFilter: string option)
    (conflicts: {| QualifiedField: string; EventName: string
                   Writers: {| Script: string; Expr: string option
                               Line: int; IsWinner: bool |} list |} list)
    : string =
    let title =
        match eventFilter with
        | Some ev -> $"Field Conflicts: {targetObject} :: {ev}"
        | None -> $"Field Conflicts: {targetObject}"

    if conflicts.IsEmpty then
        wrapPage $"Field Conflicts — {targetObject}" [
            h1 [] [ str title ]
            p [ _class "empty" ] [ str "No field conflicts detected." ]
        ]
    else

    let byEvent = conflicts |> List.groupBy (fun c -> c.EventName)

    wrapPage $"Field Conflicts — {targetObject}" [
        yield h1 [] [ str title ]
        yield p [ _class "meta" ] [ str $"{conflicts.Length} field(s) with conflicting writes" ]
        for ev, evConflicts in byEvent do
            yield h2 [] [ str $"Event: {ev}" ]
            for c in evConflicts do
                let winner =
                    c.Writers
                    |> List.tryFind (fun w -> w.IsWinner)
                    |> Option.map (fun w -> fmtEntry w.Script)
                    |> Option.defaultValue "?"
                yield h3 [] [
                    str c.QualifiedField
                    span [ _class "badge" ] [ str $"{c.Writers.Length} writers, winner: {winner}" ]
                ]
                yield table [] [
                    thead [] [
                        tr [] [
                            th [] [ str "#" ]
                            th [] [ str "Script" ]
                            th [] [ str "Line" ]
                            th [] [ str "Expression" ]
                            th [] [ str "" ]
                        ]
                    ]
                    tbody [] [
                        for i, w in c.Writers |> List.mapi (fun i w -> i, w) ->
                            let exprStr =
                                match w.Expr with
                                | Some e -> sanitizeStr e |> fun s -> if s.Length > 80 then s.Substring(0, 80) + "…" else s
                                | None -> ""
                            tr [] [
                                td [ _class "meta" ] [ str (string (i + 1)) ]
                                td [ _class "entry" ] [ str (fmtEntry w.Script) ]
                                td [] [ str (string w.Line) ]
                                td [] [
                                    if exprStr <> "" then code [] [ str (escHtml exprStr) ]
                                    else span [ _class "empty" ] [ str "—" ]
                                ]
                                td [ _class "meta" ] [ if w.IsWinner then str "← WINNER" ]
                            ]
                    ]
                ]
    ]


// ═══════════════════════════════════════════════════════════════════
// 10. ACCESS VIEW
// ═══════════════════════════════════════════════════════════════════

/// Render access-view analysis as HTML.
let renderAccessView
    (targetObject: string)
    (lineage: Set<string>)
    (accesses: ClassifiedAccess list)
    : string =
    let ext = accesses |> List.filter (fun a -> not a.IsInternal)
    let int_ = accesses |> List.filter (fun a -> a.IsInternal)

    let mechLabel = function
        | AccessMechanism.WithBlock -> "with()"
        | AccessMechanism.DotRead -> "R"
        | AccessMechanism.DotWrite -> "W"
        | AccessMechanism.EventPerform (et, es) -> $"epo({et}, {es})"
        | AccessMechanism.AncestorCheck -> "ancestor_check"

    let mechCategory = function
        | AccessMechanism.WithBlock -> "with"
        | AccessMechanism.DotRead | AccessMechanism.DotWrite -> "dot"
        | AccessMechanism.EventPerform _ -> "epo"
        | AccessMechanism.AncestorCheck -> "ancestor"

    let accessSection (label: string) (filterFn: ClassifiedAccess -> bool) =
        let items = accesses |> List.filter filterFn
        if items.IsEmpty then div [] []
        else
        let extCount = items |> List.filter (fun a -> not a.IsInternal) |> List.length
        let byTarget = items |> List.groupBy (fun a -> a.TargetObject) |> List.sortBy fst
        div [] [
            yield h2 [] [
                str label
                span [ _class "badge" ] [ str $"{items.Length} ({extCount} external)" ]
            ]
            for target, accesses in byTarget do
                yield h3 [] [ str target; span [ _class "badge" ] [ str (string accesses.Length) ] ]
                yield table [] [
                    thead [] [
                        tr [] [
                            th [] [ str "" ]
                            th [] [ str "Code Entry" ]
                            th [] [ str "R/W" ]
                            th [] [ str "Detail" ]
                        ]
                    ]
                    tbody [] [
                        for a in accesses |> List.sortBy (fun a -> a.CodeEntry) ->
                            let pfx = if a.IsInternal then "" else "▸"
                            let ctx = fmtEntryCtx a.CodeEntry a.OwnerObject a.EventName
                            tr [] [
                                td [ _class "meta" ] [ str pfx ]
                                td [ _class "entry" ] [ str ctx ]
                                td [ _class "meta" ] [ str (mechLabel a.Mechanism) ]
                                td [] [ str (escHtml a.Detail) ]
                            ]
                    ]
                ]
        ]

    wrapPage $"Access View — {targetObject}" [
        h1 [] [ str $"Access View: {targetObject}" ]
        p [ _class "meta" ] [
            str $"Lineage: {lineage.Count} objects   Total: {accesses.Length}  (internal: {int_.Length}, external: {ext.Length})"
        ]
        accessSection "with() Blocks" (fun a -> mechCategory a.Mechanism = "with")
        accessSection "Dot Access (field read/write)" (fun a -> mechCategory a.Mechanism = "dot")
        accessSection "event_perform_object" (fun a -> mechCategory a.Mechanism = "epo")
        accessSection "object_is_ancestor" (fun a -> mechCategory a.Mechanism = "ancestor")
    ]


// ═══════════════════════════════════════════════════════════════════
// 11. PROTOCOLS VIEW
// ═══════════════════════════════════════════════════════════════════

/// Render implicit protocol analysis as HTML.
let renderProtocols
    (targetObject: string)
    (protocols: ImplicitProtocol list)
    : string =
    let layerLabel = function
        | Base -> "BASE"
        | Subclass objs -> "SUB: " + (objs |> List.truncate 3 |> String.concat ", ")

    let baseProtos = protocols |> List.filter (fun p -> p.Layer = Base)
    let subProtos = protocols |> List.filter (fun p -> p.Layer <> Base)

    let protoSection (label: string) (protos: ImplicitProtocol list) =
        if protos.IsEmpty then div [] []
        else
        div [] [
            yield h2 [] [ str label; span [ _class "badge" ] [ str (string protos.Length) ] ]
            for i, p in protos |> List.mapi (fun i p -> i, p) do
                let name = if p.Name = "" then $"Protocol #{i + 1}" else p.Name
                yield h3 [] [
                    str name
                    span [ _class "badge" ] [ str (layerLabel p.Layer) ]
                    span [ _class "badge" ] [ str $"{p.Fields.Length} fields" ]
                    span [ _class "badge" ] [ str $"{p.Consumers.Length} consumers" ]
                ]
                yield table [] [
                    thead [] [
                        tr [] [
                            th [] [ str "Field" ]
                            th [] [ str "R" ]
                            th [] [ str "W" ]
                            th [] [ str "Origin" ]
                        ]
                    ]
                    tbody [] [
                        for f in p.Fields ->
                            let origin =
                                p.FieldOrigins
                                |> List.tryFind (fun (name, _) -> name = f.Field)
                                |> Option.map snd
                                |> Option.defaultValue "(?)"
                            tr [] [
                                td [ _class "entry" ] [ str f.Field ]
                                td [] [ str (if f.HasRead then "✓" else "") ]
                                td [] [ str (if f.HasWrite then "✓" else "") ]
                                td [ _class "meta" ] [ str origin ]
                            ]
                    ]
                ]
                if not p.Consumers.IsEmpty then
                    yield details [] [
                        summary [] [ str "Consumers" ]
                        ul [ _style "margin:0;padding-left:1.2em" ] [
                            for c in p.Consumers -> li [ _class "entry" ] [ str (fmtEntry c) ]
                        ]
                    ]
        ]

    // Field frequency summary
    let fieldFreq =
        protocols
        |> List.collect (fun p -> p.Fields |> List.map (fun f -> f.Field))
        |> List.countBy id
        |> List.sortByDescending snd
        |> List.truncate 20

    let freqSection =
        if fieldFreq.IsEmpty then div [] []
        else
        div [] [
            h2 [] [ str "Top Field Frequency" ]
            table [] [
                thead [] [
                    tr [] [
                        th [] [ str "Field" ]
                        th [] [ str "Protocols" ]
                    ]
                ]
                tbody [] [
                    for name, count in fieldFreq ->
                        tr [] [
                            td [ _class "entry" ] [ str name ]
                            td [] [ str (string count) ]
                        ]
                ]
            ]
        ]

    wrapPage $"Protocols — {targetObject}" [
        h1 [] [ str $"Implicit Protocols: {targetObject}" ]
        p [ _class "meta" ] [
            str $"Total protocols: {protocols.Length}  (base: {baseProtos.Length}, subclass: {subProtos.Length})"
        ]
        protoSection "Base Layer Protocols" baseProtos
        protoSection "Subclass Layer Protocols" subProtos
        freqSection
    ]


// ═══════════════════════════════════════════════════════════════════
// 12. EVENT PROTOCOL MATRIX VIEW
// ═══════════════════════════════════════════════════════════════════

/// Render event protocol matrix as HTML.
let renderEventProtocol
    (targetObject: string)
    (ancestorChain: string list)
    (events: EventProtocolEntry list)
    : string =
    let roleStr = function
        | PublicAPI  -> "PUBLIC"
        | Private   -> "PRIVATE"
        | Abstract  -> "ABSTRACT"
        | Virtual   -> "VIRTUAL"
        | Leaf      -> "LEAF"
        | Inherited -> "INHERITED"

    let roleClass = function
        | PublicAPI  -> "role-public"
        | Private   -> "role-private"
        | Abstract  -> "role-abstract"
        | Virtual   -> "role-virtual"
        | Leaf      -> "role-leaf"
        | Inherited -> "role-inherited"

    let mainTable =
        if events.IsEmpty then
            p [ _class "empty" ] [ str "(no events)" ]
        else
        table [] [
            thead [] [
                tr [] [
                    th [] [ str "Event" ]
                    th [] [ str "Role" ]
                    th [] [ str "Defined In" ]
                    th [] [ str "Int EP" ]
                    th [] [ str "Ext EPO" ]
                    th [] [ str "Inh?" ]
                    th [] [ str "Overrides" ]
                ]
            ]
            tbody [] [
                for ev in events ->
                    let ovStr =
                        if ev.Overrides.IsEmpty then "—"
                        else
                            ev.Overrides
                            |> List.truncate 5
                            |> String.concat ", "
                            |> fun s ->
                                if ev.Overrides.Length > 5
                                then s + $" +{ev.Overrides.Length - 5}"
                                else s
                    let defStr =
                        if ev.DefinedIn = targetObject then "(self)"
                        else ev.DefinedIn
                    tr [] [
                        td [ _class "entry" ] [ str ev.EventName ]
                        td [ _class (roleClass ev.Role) ] [ str (roleStr ev.Role) ]
                        td [] [ str defStr ]
                        td [] [ str (string ev.InternalCallers.Length) ]
                        td [] [ str (string ev.ExternalCallers.Length) ]
                        td [] [ str (if ev.CallsInherited then "yes" else "") ]
                        td [ _class "meta" ] [ str ovStr ]
                    ]
            ]
        ]

    let publicEvents = events |> List.filter (fun e -> e.Role = PublicAPI)
    let publicSection =
        if publicEvents.IsEmpty then div [] []
        else
        div [] [
            yield h2 [] [ str "Public API Events"; span [ _class "badge" ] [ str (string publicEvents.Length) ] ]
            for ev in publicEvents ->
                details [] [
                    summary [] [ str ev.EventName ]
                    ul [ _style "margin:0;padding-left:1.2em" ] [
                        for c in ev.ExternalCallers -> li [ _class "entry" ] [ str (fmtEntry c) ]
                    ]
                ]
        ]

    let dispatched = events |> List.filter (fun e -> not e.InternalCallers.IsEmpty)
    let dispatchSection =
        if dispatched.IsEmpty then div [] []
        else
        div [] [
            h2 [] [ str "Internally Dispatched Events"; span [ _class "badge" ] [ str (string dispatched.Length) ] ]
            table [] [
                thead [] [
                    tr [] [
                        th [] [ str "Event" ]
                        th [] [ str "Called By" ]
                    ]
                ]
                tbody [] [
                    for ev in dispatched ->
                        let callerStr = ev.InternalCallers |> List.map fmtEntry |> String.concat ", "
                        tr [] [
                            td [ _class "entry" ] [ str ev.EventName ]
                            td [] [ str callerStr ]
                        ]
                ]
            ]
        ]

    let chain = ancestorChain |> String.concat " → "
    wrapPage $"Event Protocol Matrix — {targetObject}" [
        h1 [] [ str $"Event Protocol Matrix: {targetObject}" ]
        p [ _class "meta" ] [
            str $"Ancestors ({ancestorChain.Length}): {chain}   Events: {events.Length}"
        ]
        mainTable
        publicSection
        dispatchSection
    ]


// ═══════════════════════════════════════════════════════════════════
// 13. SIMULATE INHERIT VIEW
// ═══════════════════════════════════════════════════════════════════

/// Render simulate-inherit analysis as HTML.
let renderSimulateInherit
    (parentObject: string)
    (ancestorChain: string list)
    (eventFilter: string option)
    (simulations: InheritSimulation list)
    : string =
    let kindTag = function Defined -> "DEF" | Overrides -> "OVR" | Extends -> "EXT"

    let simSections =
        simulations
        |> List.map (fun sim ->
            let simKindLabel =
                match sim.Kind with
                | Defined -> "DEF"
                | Overrides -> "OVR — no event_inherited"
                | Extends -> "EXT — calls event_inherited"

            div [] [
                yield h2 [] [ str $"{parentObject} :: {sim.EventName}"; span [ _class "badge" ] [ str simKindLabel ] ]

                // Layer table
                yield table [] [
                    thead [] [
                        tr [] [
                            th [] [ str "#" ]
                            th [] [ str "Object" ]
                            th [] [ str "Kind" ]
                            th [] [ str "Writes" ]
                            th [] [ str "Shadowed" ]
                            th [] [ str "New" ]
                            th [] [ str "Calls / Dispatches" ]
                        ]
                    ]
                    tbody [] [
                        for i, layer in sim.Layers |> List.mapi (fun i l -> i, l) ->
                            let callsAndDispatches =
                                [ yield! layer.ScriptCalls |> List.map (fun s -> $"{s}()")
                                  yield! layer.EventDispatches ]
                            let cdStr = if callsAndDispatches.IsEmpty then "—" else callsAndDispatches |> String.concat ", "
                            tr [] [
                                td [ _class "meta" ] [ str (string (i + 1)) ]
                                td [ _class "entry" ] [ str layer.ObjectName ]
                                td [] [ str (kindTag layer.Kind) ]
                                td [] [ str (string layer.WriteCount) ]
                                td [] [ str (string layer.ShadowedFromPrior.Length) ]
                                td [] [ str (string layer.NewFieldCount) ]
                                td [ _class "meta" ] [ str cdStr ]
                            ]
                    ]
                ]

                // Shadow details (collapsible)
                let shadowedLayers = sim.Layers |> List.indexed |> List.filter (fun (_, l) -> not l.ShadowedFromPrior.IsEmpty)
                if not shadowedLayers.IsEmpty then
                    yield details [] [
                        yield summary [] [ str "Shadowed field details" ]
                        for idx, layer in shadowedLayers do
                            yield h3 [] [ str $"Layer {idx + 1}: {layer.ObjectName}"; span [ _class "badge" ] [ str $"{layer.ShadowedFromPrior.Length} shadowed" ] ]
                            yield table [] [
                                thead [] [
                                    tr [] [
                                        th [] [ str "Field" ]
                                        th [] [ str "Parent Expr" ]
                                        th [] [ str "Child Expr" ]
                                    ]
                                ]
                                tbody [] [
                                    for sf in layer.ShadowedFromPrior |> List.truncate 20 ->
                                        let pExpr =
                                            match sf.ParentExpr with
                                            | Some e -> escHtml (sanitizeStr e)
                                            | None -> "?"
                                        let cExpr =
                                            match sf.ChildExpr with
                                            | Some e -> escHtml (sanitizeStr e)
                                            | None -> "?"
                                        tr [] [
                                            td [ _class "entry" ] [ str sf.QualifiedField ]
                                            td [] [ code [] [ str pExpr ] ]
                                            td [] [ code [] [ str cExpr ] ]
                                        ]
                                ]
                            ]
                    ]

                // Lost behaviors
                if not sim.LostBehaviors.IsEmpty then
                    yield div [] [
                        h3 [] [ str "⚠ Parent Behavior Lost"; span [ _class "badge" ] [ str (string sim.LostBehaviors.Length) ] ]
                        ul [ _style "margin:0;padding-left:1.2em" ] [
                            for lb in sim.LostBehaviors -> li [] [ str lb.Description ]
                        ]
                    ]

                // Restore advice
                if not sim.RestoreAdvice.IsEmpty then
                    yield div [] [
                        h3 [] [ str "⚠ Restore Advice"; span [ _class "badge" ] [ str (string sim.RestoreAdvice.Length) ] ]
                        table [] [
                            thead [] [
                                tr [] [
                                    th [] [ str "Field" ]
                                    th [] [ str "Reason" ]
                                    th [] [ str "Suggested" ]
                                ]
                            ]
                            tbody [] [
                                for rf in sim.RestoreAdvice ->
                                    let suggested =
                                        match rf.SuggestedExpr with
                                        | Some e -> escHtml (sanitizeStr e)
                                        | None -> "—"
                                    tr [] [
                                        td [ _class "entry" ] [ str rf.QualifiedField ]
                                        td [] [ str rf.Reason ]
                                        td [] [ code [] [ str suggested ] ]
                                    ]
                            ]
                        ]
                    ]
            ])

    let title =
        match eventFilter with
        | Some ev -> $"Simulate Inherit: {parentObject} :: {ev}"
        | None -> $"Simulate Inherit: {parentObject}"
    let chain = ancestorChain |> String.concat " → "
    wrapPage title [
        h1 [] [ str title ]
        p [ _class "meta" ] [
            str $"Ancestors: {chain}   Simulations: {simulations.Length}"
        ]
        yield! simSections
    ]


// ═══════════════════════════════════════════════════════════════════
// §14  hybrid-verify / plan-verify
// ═══════════════════════════════════════════════════════════════════

let renderHybridVerify
    (childObject: string)
    (parentObject: string)
    (childChain: string list)
    (parentChain: string list)
    (r: {| MissingFields: MissingField list
           ExtraFields: ExtraField list
           EpoPrerequisites: EpoPrerequisite list
           WriteFidelity: WriteFidelityEntry list
           DsMapTraversals: DsMapTraversal list
           ParentExternalReadCount: int
           ChildWriteCount: int
           CoverageRatio: float |})
    : string =
    let trueMissing = r.MissingFields |> List.filter (fun m -> not m.IsExternalOnly)
    let externalOnly = r.MissingFields |> List.filter (fun m -> m.IsExternalOnly)
    let covered = r.ParentExternalReadCount - r.MissingFields.Length
    let pct = r.CoverageRatio * 100.0

    let fidelityTag = function
        | Match -> "MATCH"
        | ExprDiffers -> "EXPR"
        | EventDiffers -> "EVENT"
        | FullDiverge -> "FULL"

    // ── summary section ──────────────────────────────────────────
    let childChainStr = childChain |> String.concat " \u2192 "
    let parentChainStr = parentChain |> String.concat " \u2192 "
    let summarySection =
        div [] [
            p [ _class "meta" ] [
                str $"Child chain: {childChainStr}"
            ]
            p [ _class "meta" ] [
                str $"Parent chain: {parentChainStr}"
            ]
            p [ _class "meta" ] [
                str (sprintf "Coverage: %.1f%%  (%d child writes, %d parent external reads)" pct r.ChildWriteCount r.ParentExternalReadCount)
            ]
            p [ _class "meta" ] [
                str $"Covered: {covered}   Missing: {trueMissing.Length}   External-only: {externalOnly.Length}   Extra: {r.ExtraFields.Length}"
            ]
        ]

    // ── true missing fields ──────────────────────────────────────
    let trueMissingSection =
        if trueMissing.IsEmpty then []
        else
            [ h2 [] [ str "True Missing"; span [ _class "badge" ] [ str (string trueMissing.Length) ] ]
              p [ _class "meta" ] [ str "Parent writes these fields AND external code reads them — child MUST reconstruct" ]
              table [] [
                  thead [] [
                      tr [] [
                          th [] [ str "Field" ]
                          th [] [ str "Consumers" ]
                          th [] [ str "Parent Write Events" ]
                      ]
                  ]
                  tbody [] [
                      for m in trueMissing ->
                          let parentSrc = m.ParentWriteEvents |> String.concat ", "
                          let samples = m.SampleConsumers |> String.concat ", "
                          tr [] [
                              td [ _class "entry" ] [ str m.QualifiedField ]
                              td [] [ str $"{m.ConsumerCount}"; span [ _class "meta" ] [ str $" ({samples})" ] ]
                              td [ _class "meta" ] [ str parentSrc ]
                          ]
                  ]
              ] ]

    // ── external-only missing fields ─────────────────────────────
    let externalOnlySection =
        if externalOnly.IsEmpty then []
        else
            [ h2 [] [ str "External Only"; span [ _class "badge" ] [ str (string externalOnly.Length) ] ]
              p [ _class "meta" ] [ str "External code reads these from parent, but parent itself never writes them — NOT child's responsibility" ]
              table [] [
                  thead [] [
                      tr [] [
                          th [] [ str "Field" ]
                          th [] [ str "Consumers" ]
                      ]
                  ]
                  tbody [] [
                      for m in externalOnly ->
                          let samples = m.SampleConsumers |> String.concat ", "
                          tr [] [
                              td [ _class "entry" ] [ str m.QualifiedField ]
                              td [] [ str $"{m.ConsumerCount}"; span [ _class "meta" ] [ str $" ({samples})" ] ]
                          ]
                  ]
              ] ]

    let noMissingSection =
        if r.MissingFields.IsEmpty then [ p [ _class "empty" ] [ str "No missing fields" ] ]
        else []

    // ── extra fields ─────────────────────────────────────────────
    let extraSection =
        if r.ExtraFields.IsEmpty then []
        else
            [ h2 [] [ str "Extra Fields"; span [ _class "badge" ] [ str (string r.ExtraFields.Length) ] ]
              p [ _class "meta" ] [ str "Child writes but no parent external reader — may be intentional" ]
              table [] [
                  thead [] [
                      tr [] [
                          th [] [ str "Field" ]
                          th [] [ str "Written In" ]
                      ]
                  ]
                  tbody [] [
                      for e in r.ExtraFields ->
                          let events = e.ChildWriteEvents |> String.concat ", "
                          tr [] [
                              td [ _class "entry" ] [ str e.QualifiedField ]
                              td [ _class "meta" ] [ str events ]
                          ]
                  ]
              ] ]

    // ── EPO prerequisites ────────────────────────────────────────
    let epoSection =
        if r.EpoPrerequisites.IsEmpty then []
        else
            [ h2 [] [ str "EPO Prerequisites"; span [ _class "badge" ] [ str $"{r.EpoPrerequisites.Length} calls" ] ]
              p [ _class "meta" ] [ str "Fields read by event_perform_object target — child must set these" ]
              table [] [
                  thead [] [
                      tr [] [
                          th [] [ str "Caller" ]
                          th [] [ str "EPO Target" ]
                          th [] [ str "Required" ]
                          th [] [ str "Missing" ]
                      ]
                  ]
                  tbody [] [
                      for ep in r.EpoPrerequisites ->
                          let reqStr = ep.RequiredFields |> List.truncate 20 |> String.concat ", "
                          let missStr =
                              if ep.MissingFields.IsEmpty then "—"
                              else ep.MissingFields |> String.concat ", "
                          tr [] [
                              td [ _class "entry" ] [ str (fmtEntry ep.CallerEntry) ]
                              td [] [ str $"epo({ep.EpoTarget}, {ep.EpoEventType}, {ep.EpoEventSubtype})" ]
                              td [ _class "meta" ] [ str $"{ep.RequiredFields.Length}: {reqStr}" ]
                              td [] [ str missStr ]
                          ]
                  ]
              ] ]

    // ── write fidelity ───────────────────────────────────────────
    let fidelitySection =
        if r.WriteFidelity.IsEmpty then []
        else
            let countMatch       = r.WriteFidelity |> List.filter (fun e -> e.Fidelity = Match) |> List.length
            let countExprDiff    = r.WriteFidelity |> List.filter (fun e -> e.Fidelity = ExprDiffers) |> List.length
            let countEventDiff   = r.WriteFidelity |> List.filter (fun e -> e.Fidelity = EventDiffers) |> List.length
            let countFullDiverge = r.WriteFidelity |> List.filter (fun e -> e.Fidelity = FullDiverge) |> List.length
            let diverged = r.WriteFidelity |> List.filter (fun e -> e.Fidelity <> Match)
            let matched = r.WriteFidelity |> List.filter (fun e -> e.Fidelity = Match)
            [
                yield h2 [] [ str "Write Fidelity"; span [ _class "badge" ] [ str $"{r.WriteFidelity.Length} fields" ] ]
                yield p [ _class "meta" ] [
                    str $"Match: {countMatch}   ExprDiffers: {countExprDiff}   EventDiffers: {countEventDiff}   FullDiverge: {countFullDiverge}"
                ]
                if not diverged.IsEmpty then
                    yield table [] [
                        thead [] [
                            tr [] [
                                th [] [ str "Field" ]
                                th [] [ str "Fidelity" ]
                                th [] [ str "Parent Writes" ]
                                th [] [ str "Child Writes" ]
                            ]
                        ]
                        tbody [] [
                            for entry in diverged ->
                                let fmtWrite (w: WriteDetail) =
                                    let expr = w.WrittenExpr |> Option.map sanitizeStr |> Option.defaultValue "(?)"
                                    let via = if w.ViaScript then $" (via {fmtEntry w.CodeEntryName})" else ""
                                    let cond = w.ConditionContext |> Option.map (fun c -> $" [if {sanitizeStr c}]") |> Option.defaultValue ""
                                    $"{w.EventName} := {expr}{via}{cond}"
                                let pLines = entry.ParentWrites |> List.map fmtWrite
                                let cLines = entry.ChildWrites |> List.map fmtWrite
                                tr [] [
                                    td [ _class "entry" ] [ str entry.QualifiedField ]
                                    td [] [ span [ _class "badge" ] [ str (fidelityTag entry.Fidelity) ] ]
                                    td [] [ for l in pLines -> div [] [ code [] [ str (escHtml l) ] ] ]
                                    td [] [ for l in cLines -> div [] [ code [] [ str (escHtml l) ] ] ]
                                ]
                        ]
                    ]
                if not matched.IsEmpty then
                    let matchNames = matched |> List.map (fun e -> e.QualifiedField) |> String.concat ", "
                    yield p [ _class "meta" ] [ str $"Matching fields: {matchNames}" ]
            ]

    // ── ds_map traversals ────────────────────────────────────────
    let dsMapSection =
        if r.DsMapTraversals.IsEmpty then []
        else
            [ h2 [] [ str "DS Map Traversals"; span [ _class "badge" ] [ str $"{r.DsMapTraversals.Length} maps" ] ]
              p [ _class "meta" ] [ str "External code iterates ALL keys via ds_map_find_first/next or ds_map_copy" ]
              table [] [
                  thead [] [
                      tr [] [
                          th [] [ str "Handle Field" ]
                          th [] [ str "Status" ]
                          th [] [ str "Traversed By" ]
                          th [] [ str "Parent Keys" ]
                          th [] [ str "Missing Keys" ]
                      ]
                  ]
                  tbody [] [
                      for t in r.DsMapTraversals ->
                          let status =
                              if t.MissingKeys.IsEmpty then "All covered"
                              else $"{t.MissingKeys.Length}/{t.ParentKeys.Length} missing"
                          let consumers = t.TraversalConsumers |> List.truncate 5 |> String.concat ", "
                          let keys = t.ParentKeys |> List.truncate 30 |> String.concat ", "
                          let missing = if t.MissingKeys.IsEmpty then "—" else t.MissingKeys |> String.concat ", "
                          tr [] [
                              td [ _class "entry" ] [ str t.HandleField ]
                              td [] [ str status ]
                              td [ _class "meta" ] [ str consumers ]
                              td [ _class "meta" ] [ str $"{t.ParentKeys.Length}: {keys}" ]
                              td [] [ str missing ]
                          ]
                  ]
              ] ]

    let title = $"Hybrid Verify: {childObject} reconstructs {parentObject}"
    wrapPage title [
        h1 [] [ str title ]
        yield! [ summarySection ]
        yield! trueMissingSection
        yield! externalOnlySection
        yield! noMissingSection
        yield! extraSection
        yield! epoSection
        yield! fidelitySection
        yield! dsMapSection
    ]


// ═══════════════════════════════════════════════════════════════════
// 15. DIFF-OBJECTS VIEW
// ═══════════════════════════════════════════════════════════════════

let renderDiffObjects
    (obj1: string) (obj2: string)
    (anc: {| Chain1: string list; Chain2: string list; Shared: string list
             Gained: string list; Lost: string list |})
    (fld: {| OnlyIn1: Query.FieldEntry list; OnlyIn2: Query.FieldEntry list
             ValueDiffs: QueryDiff.FieldValueDiff list; CommonCount: int |})
    (evt: {| EventDiffs: QueryDiff.EventDiffEntry list
             Assignments: QueryDiff.EventFieldAssignment list
             LostAssignments: QueryDiff.EventFieldAssignment list
             ShadowedWrites: QueryDiff.ShadowedWriteEntry list |})
    (act: {| Gained: QueryDiff.ActorImpactEntry list
             Lost: QueryDiff.ActorImpactEntry list
             Affected: QueryDiff.ActorImpactEntry list |})
    (dispatches: QueryDiff.DispatchDiffRef list)
    (identityDispatches: QueryDiff.IdentityDispatchEntry list)
    : string =

    let arrow = "\u2192"
    let fmtChain (chain: string list) = chain |> String.concat $" {arrow} "

    // ── §1 Ancestry ──────────────────────────────────────────────
    let ancestrySection = [
        yield h2 [] [ str "Ancestry" ]
        yield div [] [
            p [ _class "meta" ] [ str $"{obj1} chain: {fmtChain anc.Chain1}" ]
            p [ _class "meta" ] [ str $"{obj2} chain: {fmtChain anc.Chain2}" ]
            p [ _class "meta" ] [ str $"Shared: {anc.Shared.Length}  Gained: {anc.Gained.Length}  Lost: {anc.Lost.Length}" ]
        ]
        if not anc.Gained.IsEmpty then
            let s = anc.Gained |> String.concat ", "
            yield p [] [ str $"Gained ancestors: {s}" ]
        if not anc.Lost.IsEmpty then
            let s = anc.Lost |> String.concat ", "
            yield p [] [ str $"Lost ancestors: {s}" ]
    ]

    // ── §2 Fields summary ────────────────────────────────────────
    let totalFields = fld.CommonCount + fld.OnlyIn1.Length + fld.OnlyIn2.Length + fld.ValueDiffs.Length
    let fieldSummarySection = [
        yield h2 [] [ str "Fields" ]
        let o1n = fld.OnlyIn1.Length
        let o2n = fld.OnlyIn2.Length
        let vdn = fld.ValueDiffs.Length
        yield p [ _class "meta" ] [
            str $"Total: {totalFields}  Common: {fld.CommonCount}  Only in {obj1}: {o1n}  Only in {obj2}: {o2n}  Value differs: {vdn}"
        ]
    ]

    // ── §2a/b Only in obj1 / Only in obj2 ───────────────────────
    let onlyInSection (label: string) (fields: Query.FieldEntry list) =
        if fields.IsEmpty then []
        else [
            yield h3 [] [ str $"Only in {label}" ]
            yield table [] [
                thead [] [ tr [] [ th [] [ str "Field" ]; th [] [ str "Declared in" ]; th [] [ str "Default" ] ] ]
                tbody [] [
                    for fe in fields do
                        yield tr [] [
                            td [ _class "entry" ] [ str fe.Name ]
                            td [] [ str fe.Canonical.DeclaredIn ]
                            td [ _class "meta" ] [ str (sanitizeStr fe.Canonical.DefaultValue) ]
                        ]
                ]
            ]
        ]
    let onlyIn1Section = onlyInSection obj1 fld.OnlyIn1
    let onlyIn2Section = onlyInSection obj2 fld.OnlyIn2

    // ── §2c Value changes ────────────────────────────────────────
    let valueDiffSection =
        if fld.ValueDiffs.IsEmpty then []
        else [
            yield h3 [] [ str "Value changes" ]
            yield table [] [
                thead [] [ tr [] [
                    th [] [ str "Field" ]
                    th [] [ str $"Declared ({obj1})" ]
                    th [] [ str $"Value ({obj1})" ]
                    th [] [ str $"Declared ({obj2})" ]
                    th [] [ str $"Value ({obj2})" ]
                ] ]
                tbody [] [
                    for vd in fld.ValueDiffs do
                        yield tr [] [
                            td [ _class "entry" ] [ str vd.FieldName ]
                            td [] [ str vd.DeclaredIn1 ]
                            td [ _class "meta" ] [ str (sanitizeStr vd.DefaultValue1) ]
                            td [] [ str vd.DeclaredIn2 ]
                            td [ _class "meta" ] [ str (sanitizeStr vd.DefaultValue2) ]
                        ]
                ]
            ]
        ]

    // ── §3 Events ────────────────────────────────────────────────
    let eventDiffSection =
        if evt.EventDiffs.IsEmpty then []
        else [
            yield h2 [] [ str "Event diffs" ]
            yield table [] [
                thead [] [ tr [] [
                    th [] [ str "Event" ]
                    th [] [ str "Side" ]
                    th [] [ str $"Kind ({obj1})" ]
                    th [] [ str $"Kind ({obj2})" ]
                ] ]
                tbody [] [
                    for ed in evt.EventDiffs do
                        let sideLabel =
                            match ed.Side with
                            | "1" -> $"only {obj1}"
                            | "2" -> $"only {obj2}"
                            | _ -> "both (changed)"
                        yield tr [] [
                            td [ _class "entry" ] [ str ed.EventName ]
                            td [] [ str sideLabel ]
                            td [ _class "meta" ] [ str (if ed.Kind1 = "" then "\u2014" else ed.Kind1) ]
                            td [ _class "meta" ] [ str (if ed.Kind2 = "" then "\u2014" else ed.Kind2) ]
                        ]
                ]
            ]
        ]

    // ── §3b Event field writes (new/changed) ─────────────────────
    let fmtAssignments (label: string) (items: QueryDiff.EventFieldAssignment list) =
        if items.IsEmpty then []
        else [
            yield h3 [] [ str label ]
            yield table [] [
                thead [] [ tr [] [
                    th [] [ str "Event" ]; th [] [ str "Code entry" ]
                    th [] [ str "Field" ]; th [] [ str "Key" ]; th [] [ str "Expression" ]
                ] ]
                tbody [] [
                    for a in items do
                        yield tr [] [
                            td [ _class "entry" ] [ str a.EventName ]
                            td [ _class "entry" ] [ str a.CodeEntry ]
                            td [] [ str a.FieldName ]
                            td [ _class "meta" ] [ str (a.DsMapKey |> Option.defaultValue "\u2014") ]
                            td [ _class "meta" ] [ str (a.WrittenExpr |> Option.map sanitizeStr |> Option.defaultValue "\u2014") ]
                        ]
                ]
            ]
        ]

    let newWritesSection = fmtAssignments $"New/changed event writes ({obj2})" evt.Assignments
    let lostWritesSection = fmtAssignments $"Lost event writes ({obj1})" evt.LostAssignments

    // ── §3c Shadowed writes ──────────────────────────────────────
    let shadowedSection =
        if evt.ShadowedWrites.IsEmpty then []
        else
            let realShadows = evt.ShadowedWrites |> List.filter (fun sw -> not (AstCompare.astEqualOpt sw.ParentAst sw.ChildAst))
            let noopShadows = evt.ShadowedWrites |> List.filter (fun sw -> AstCompare.astEqualOpt sw.ParentAst sw.ChildAst)
            [
                yield h3 [] [ str "Shadowed writes (EXT events)" ]
                if not realShadows.IsEmpty then
                    yield h4 [] [ str "Real shadows (different expression)" ]
                    yield table [] [
                        thead [] [ tr [] [
                            th [] [ str "Event" ]; th [] [ str "Field" ]; th [] [ str "Key" ]
                            th [] [ str "Parent expr" ]; th [] [ str "Child expr" ]
                        ] ]
                        tbody [] [
                            for sw in realShadows do
                                yield tr [] [
                                    td [ _class "entry" ] [ str sw.EventName ]
                                    td [] [ str sw.FieldName ]
                                    td [ _class "meta" ] [ str (sw.DsMapKey |> Option.defaultValue "\u2014") ]
                                    td [ _class "meta" ] [ str (sw.ParentExpr |> Option.map sanitizeStr |> Option.defaultValue "\u2014") ]
                                    td [ _class "meta" ] [ str (sw.ChildExpr |> Option.map sanitizeStr |> Option.defaultValue "\u2014") ]
                                ]
                        ]
                    ]
                if not noopShadows.IsEmpty then
                    yield h4 [] [ str $"Noop shadows (AST identical) \u2014 {noopShadows.Length} entries" ]
                    yield table [] [
                        thead [] [ tr [] [
                            th [] [ str "Event" ]; th [] [ str "Field" ]; th [] [ str "Key" ]
                            th [] [ str "Expression" ]
                        ] ]
                        tbody [] [
                            for sw in noopShadows do
                                yield tr [] [
                                    td [ _class "entry" ] [ str sw.EventName ]
                                    td [] [ str sw.FieldName ]
                                    td [ _class "meta" ] [ str (sw.DsMapKey |> Option.defaultValue "\u2014") ]
                                    td [ _class "meta" ] [ str (sw.ParentExpr |> Option.map sanitizeStr |> Option.defaultValue "\u2014") ]
                                ]
                        ]
                    ]
            ]

    // ── §4 Actor Impact ──────────────────────────────────────────
    let fmtActorTable (label: string) (actors: QueryDiff.ActorImpactEntry list) (showSources: bool) =
        if actors.IsEmpty then []
        else [
            yield h3 [] [ str $"{label} ({actors.Length})" ]
            for actor in actors do
                let ownerStr = actor.OwnerObject |> Option.defaultValue "(unknown)"
                yield div [ _class "subsection" ] [
                    yield h4 [] [ str $"{actor.CodeEntry}"; span [ _class "meta" ] [ str $" ({ownerStr})" ] ]
                    yield table [] [
                        thead [] [
                            tr [] [
                                yield th [] [ str "Field" ]
                                yield th [] [ str "Mode" ]
                                if showSources then
                                    yield th [] [ str "Write sources" ]
                            ]
                        ]
                        tbody [] [
                            for f in actor.Fields do
                                yield tr [] [
                                    yield td [ _class "entry" ] [ str f.QualifiedField ]
                                    yield td [] [ str f.AccessMode ]
                                    if showSources then
                                        yield td [ _class "meta" ] [ str (f.WriteSources |> String.concat ", ") ]
                                ]
                        ]
                    ]
                ]
        ]

    let gainedActorSection  = fmtActorTable "Gained actors" act.Gained false
    let lostActorSection    = fmtActorTable "Lost actors" act.Lost false
    let affectedActorSection = fmtActorTable "Affected actors" act.Affected true

    // ── §5 Dispatch diffs ────────────────────────────────────────
    let dispatchSection =
        if dispatches.IsEmpty then []
        else
            let byMech = dispatches |> List.groupBy (fun d -> d.Mechanism) |> List.sortBy fst
            [
                yield h2 [] [ str "Dispatch diffs" ]
                for mech, refs in byMech do
                    yield h3 [] [ str $"Mechanism: {mech}" ]
                    yield table [] [
                        thead [] [ tr [] [
                            th [] [ str "Dir" ]; th [] [ str "Target" ]
                            th [] [ str "Code entry" ]; th [] [ str "Owner" ]
                            th [] [ str "Event" ]; th [] [ str "Detail" ]
                        ] ]
                        tbody [] [
                            for r in refs do
                                yield tr [] [
                                    td [] [ str r.Direction ]
                                    td [ _class "entry" ] [ str r.TargetAncestor ]
                                    td [ _class "entry" ] [ str r.CodeEntry ]
                                    td [] [ str (r.OwnerObject |> Option.defaultValue "\u2014") ]
                                    td [] [ str (r.EventName |> Option.defaultValue "\u2014") ]
                                    td [ _class "meta" ] [ str r.Detail ]
                                ]
                        ]
                    ]
            ]

    // ── §6 Identity dispatches ───────────────────────────────────
    let identitySection =
        if identityDispatches.IsEmpty then []
        else [
            yield h2 [] [ str "Identity dispatches (object_index ==)" ]
            yield table [] [
                thead [] [ tr [] [
                    th [] [ str "Code entry" ]; th [] [ str "Owner" ]
                    th [] [ str "Event" ]; th [] [ str "Compared to" ]
                    th [] [ str "Line" ]; th [] [ str "Condition" ]
                ] ]
                tbody [] [
                    for d in identityDispatches do
                        yield tr [] [
                            td [ _class "entry" ] [ str d.CodeEntry ]
                            td [] [ str (d.OwnerObject |> Option.defaultValue "\u2014") ]
                            td [] [ str (d.EventName |> Option.defaultValue "\u2014") ]
                            td [ _class "entry" ] [ str d.ComparedTo ]
                            td [] [ str (string d.SourceLine) ]
                            td [ _class "meta" ] [ str d.Condition ]
                        ]
                ]
            ]
        ]

    let title = $"Diff Objects: {obj1} vs {obj2}"
    wrapPage title [
        yield h1 [] [ str title ]
        yield! ancestrySection
        yield! fieldSummarySection
        yield! onlyIn1Section
        yield! onlyIn2Section
        yield! valueDiffSection
        yield! eventDiffSection
        yield! newWritesSection
        yield! lostWritesSection
        yield! shadowedSection
        yield! gainedActorSection
        yield! lostActorSection
        yield! affectedActorSection
        yield! dispatchSection
        yield! identitySection
    ]


// ═══════════════════════════════════════════════════════════════════
// 18. QUERY (FIELD ANALYSIS) VIEW
// ═══════════════════════════════════════════════════════════════════

/// Minimum identical writes (same value, same event type) to collapse into a batch row.
let private batchThreshold = 4

let private isBatchable (r: ScopedAccess) =
    r.Va.IsWrite && r.Va.WrittenExpr.IsSome && r.EntryName.StartsWith("gml_Object_")

/// Render the default --query analysis as a self-contained HTML page.
/// Consumes raw analysis data directly — no intermediate presentation model.
let renderQuery
    (graph: Graph)
    (targetObject: string)
    (chain: string list)
    (lineageCount: int)
    (fieldEntries: FieldEntry list)
    (internalRefs: ScopedAccess list)
    (externalRefs: ScopedAccess list)
    : string =

    // ── Ancestor chain ────────────────────────────────────────────
    let ancestorLine =
        if chain.Length <= 1 then []
        else
            [ p [ _class "meta" ] [
                str (chain |> List.map escHtml |> String.concat " \u2192 ")
                str $"  ({lineageCount} objects in lineage)"
              ] ]

    // ── Fields section ────────────────────────────────────────────
    let fieldRows =
        fieldEntries |> List.collect (fun fe ->
            let defVal = fe.Canonical.DefaultValue
            let typeStr = match fe.Canonical.InferredType with TUnknown -> "" | t -> string t
            let declIn  = if fe.Canonical.DeclaredIn = targetObject then "" else fe.Canonical.DeclaredIn

            // Deviant overrides (value differs from default)
            let deviant =
                fe.Overrides
                |> List.filter (fun (_, v) -> v <> defVal)
                |> List.groupBy snd
                |> List.sortByDescending (fun (_, pairs) -> pairs.Length)

            let sameCount = fe.Overrides |> List.filter (fun (_, v) -> v = defVal) |> List.length

            let mainRow =
                tr [] [
                    td [] [ str (escHtml fe.Name) ]
                    td [ _class "meta" ] [ str typeStr ]
                    td [] [
                        if defVal <> "" then yield code [] [ str (escHtml (sanitizeStr defVal)) ]
                        else                 yield span [ _class "empty" ] [ str "\u2014" ]
                    ]
                    td [ _class "meta" ] [ str declIn ]
                    td [ _class "meta" ] [
                        if deviant.Length > 0 then
                            yield str $"{deviant |> List.sumBy (fun (_, ps) -> ps.Length)} overrides"
                        if sameCount > 0 then
                            yield str (if deviant.Length > 0 then $", {sameCount} = default" else $"{sameCount} = default")
                    ]
                ]

            let detailRows =
                deviant |> List.collect (fun (value, pairs) ->
                    pairs |> List.map (fun (obj, _) ->
                        tr [ _class "detail-row" ] [
                            td [ _class "meta" ] [ str $"  \u21b3 {escHtml obj}" ]
                            td [] []
                            td [] [ code [] [ str (escHtml (sanitizeStr value)) ] ]
                            td [] []
                            td [] []
                        ]))

            mainRow :: detailRows
        )

    let fieldsSection =
        if fieldEntries.IsEmpty then
            [ p [ _class "empty" ] [ str "No fields found." ] ]
        else
            [ h2 [] [
                str "Fields"
                span [ _class "badge" ] [ str (string fieldEntries.Length) ]
              ]
              table [] [
                thead [] [
                    tr [] [
                        th [] [ str "Name" ]
                        th [] [ str "Type" ]
                        th [] [ str "Default" ]
                        th [] [ str "Declared In" ]
                        th [] [ str "Overrides" ]
                    ]
                ]
                tbody [] fieldRows
              ] ]

    // ── References section ────────────────────────────────────────
    let intByField = internalRefs |> List.groupBy (fun r -> r.Va.Field) |> Map.ofList
    let extByField = externalRefs |> List.groupBy (fun r -> r.Va.Field) |> Map.ofList

    let allFieldNames =
        Set.union
            (internalRefs |> List.map (fun r -> r.Va.Field) |> Set.ofList)
            (externalRefs |> List.map (fun r -> r.Va.Field) |> Set.ofList)
        |> Set.toList |> List.sort

    // Index table
    let refIndex =
        let rows =
            allFieldNames |> List.map (fun fld ->
                let ic = intByField |> Map.tryFind fld |> Option.defaultValue [] |> List.length
                let ec = extByField |> Map.tryFind fld |> Option.defaultValue [] |> List.length
                (fld, ic, ec))
            |> List.sortByDescending (fun (_, ic, ec) -> ic + ec)
        if rows.IsEmpty then []
        else
            [ table [] [
                thead [] [
                    tr [] [
                        th [] [ str "Field" ]
                        th [] [ str "Internal" ]
                        th [] [ str "External" ]
                    ]
                ]
                tbody [] [
                    for (fld, ic, ec) in rows ->
                        tr [] [
                            td [] [ str (escHtml fld) ]
                            td [] [ str (string ic) ]
                            td [] [ str (if ec > 0 then string ec else "") ]
                        ]
                ]
              ] ]

    let refLine (r: ScopedAccess) (isExt: bool) =
        let rw  = if r.Va.IsWrite then "W" else "R"
        let cls = if r.Va.IsWrite then "write" else "read"
        let exprStr =
            if r.Va.IsWrite then r.Va.WrittenExpr |> Option.map (fun e -> $":= {sanitizeStr e}") |> Option.defaultValue ""
            else                 r.Va.ReadContext  |> Option.map (fun c -> $"in {sanitizeStr c}")  |> Option.defaultValue ""
        let reachStr = fmtReach Direct isExt
        let provenance = if r.Va.IsWrite then buildProvenance graph r.Va.WrittenExpr else []
        tr [ _class (if isExt then $"{cls} ext-ref" else cls) ] [
            td [ _class "badge-cell" ] [ span [ _class $"badge {cls}" ] [ str rw ] ]
            td [ _class "entry" ] [ str (fmtEntry r.EntryName) ]
            td [] [
                if exprStr <> "" then yield code [] [ str (escHtml exprStr) ]
            ]
            td [ _class "meta" ] [ str reachStr ]
            td [ _class "meta" ] [
                for p in provenance do
                    yield div [] [ str ("\u21aa " + escHtml p) ]
            ]
        ]

    let buildFieldBlock (fieldName: string) =
        let intRefs' = intByField |> Map.tryFind fieldName |> Option.defaultValue [] |> List.sortBy (fun r -> r.EntryName)
        let extRefs' = extByField |> Map.tryFind fieldName |> Option.defaultValue [] |> List.sortBy (fun r -> r.EntryName)

        // Batch-collapse identical writes within internal refs
        let batchable, nonBatch = intRefs' |> List.partition isBatchable
        let grouped = batchable |> List.groupBy (fun r -> r.Va.WrittenExpr.Value, eventSuffix r.EntryName)
        let bigBatches, smallBatches = grouped |> List.partition (fun (_, g) -> g.Length >= batchThreshold)

        let singleInts =
            [ yield! nonBatch; yield! smallBatches |> List.collect snd ]
            |> List.sortBy (fun r -> r.EntryName)

        let batchRows =
            bigBatches |> List.map (fun ((expr, evSuffix), group) ->
                let objs = group |> List.choose (fun r -> extractObjName r.EntryName) |> List.sort
                tr [ _class "write batch" ] [
                    td [ _class "badge-cell" ] [ span [ _class "badge write" ] [ str "W" ] ]
                    td [ _class "meta" ] [ str $"{group.Length} objects :: {evSuffix}" ]
                    td [] [ code [] [ str (escHtml $":= {sanitizeStr expr}") ] ]
                    td [] []
                    td [ _class "meta" ] [ str (objs |> String.concat ", ") ]
                ])

        let intRows = singleInts |> List.map (fun r -> refLine r false)
        let extRows = extRefs'   |> List.map (fun r -> refLine r true)

        let totalInt = intRefs'.Length
        let totalExt = extRefs'.Length
        let cntStr =
            if   totalExt = 0 then string totalInt
            elif totalInt = 0 then $"{totalExt} ext"
            else $"{totalInt} + {totalExt} ext"

        div [] [
            h3 [] [
                str (escHtml fieldName)
                span [ _class "badge" ] [ str cntStr ]
            ]
            table [] [
                thead [] [
                    tr [] [
                        th [] [ str "" ]
                        th [] [ str "Code Entry" ]
                        th [] [ str "Expression" ]
                        th [] [ str "Reach" ]
                        th [] [ str "Provenance" ]
                    ]
                ]
                tbody [] [
                    yield! intRows
                    yield! batchRows
                    yield! extRows
                ]
            ]
        ]

    let refsSection =
        let totalRefs = internalRefs.Length + externalRefs.Length
        if totalRefs = 0 then
            [ p [ _class "empty" ] [ str "No references found." ] ]
        else
            [ yield h2 [] [
                str "References"
                span [ _class "badge" ] [ str (string totalRefs) ]
              ]
              yield! refIndex
              for fld in (allFieldNames |> List.sortByDescending (fun f ->
                  let ic = intByField |> Map.tryFind f |> Option.defaultValue [] |> List.length
                  let ec = extByField |> Map.tryFind f |> Option.defaultValue [] |> List.length
                  ic + ec)) do
                  yield buildFieldBlock fld ]

    let title = $"Query — {targetObject}"
    wrapPage title [
        yield h1 [] [ str title ]
        yield! ancestorLine
        yield! fieldsSection
        yield! refsSection
    ]


// ═══════════════════════════════════════════════════════════════════
// 19. FIELD SUMMARY
// ═══════════════════════════════════════════════════════════════════

/// Render field-summary analysis as HTML.
/// HTML equivalent of Query.formatFieldSummary.
let renderFieldSummary
    (targetObject: string) (chain: string list) (lineageCount: int)
    (fields: FieldEntry list) (internalRefs: ScopedAccess list)
    (externalRefs: ScopedAccess list) (externalOnly: bool) : string =

    let intByField = internalRefs |> List.groupBy (fun r -> r.Va.Field) |> Map.ofList
    let extByField = externalRefs |> List.groupBy (fun r -> r.Va.Field) |> Map.ofList

    let fieldStats =
        fields
        |> List.map (fun fe ->
            let iRefs = intByField |> Map.tryFind fe.Name |> Option.defaultValue []
            let xRefs = extByField |> Map.tryFind fe.Name |> Option.defaultValue []
            let iR = iRefs |> List.filter (fun r -> not r.Va.IsWrite) |> List.length
            let iW = iRefs |> List.filter (fun r -> r.Va.IsWrite) |> List.length
            let xR = xRefs |> List.filter (fun r -> not r.Va.IsWrite) |> List.length
            let xW = xRefs |> List.filter (fun r -> r.Va.IsWrite) |> List.length
            fe, iR, iW, xR, xW)
        |> (if externalOnly then
                List.filter (fun (_, _, _, xR, xW) -> xR + xW > 0)
            else id)

    let ancestorIndex = chain |> List.mapi (fun i n -> n, i) |> Map.ofList

    let groups =
        fieldStats
        |> List.groupBy (fun (fe, _, _, _, _) -> fe.Canonical.DeclaredIn)
        |> List.sortBy (fun (src, _) ->
            ancestorIndex |> Map.tryFind src |> Option.defaultValue 999)

    let totalFields = fieldStats.Length
    let totalIR = fieldStats |> List.sumBy (fun (_, r, _, _, _) -> r)
    let totalIW = fieldStats |> List.sumBy (fun (_, _, w, _, _) -> w)
    let totalXR = fieldStats |> List.sumBy (fun (_, _, _, r, _) -> r)
    let totalXW = fieldStats |> List.sumBy (fun (_, _, _, _, w) -> w)

    let dot = "·"
    let numCell n = td [ _style "text-align:right" ] [ str (if n > 0 then string n else dot) ]

    let groupBlock (src: string) (rows: (FieldEntry * int * int * int * int) list) =
        let label =
            if   src = targetObject         then $"Own ({src})"
            elif chain |> List.contains src then $"Inherited from {src}"
            else                                 $"Implicit via {src}"
        div [] [
            h3 [] [ str (escHtml label); span [ _class "badge" ] [ str (string rows.Length) ] ]
            table [] [
                thead [] [
                    tr [] [
                        th [] [ str "Field" ]
                        th [] [ str "Default" ]
                        th [ _style "text-align:right" ] [ str "iR" ]
                        th [ _style "text-align:right" ] [ str "iW" ]
                        th [ _style "text-align:right" ] [ str "xR" ]
                        th [ _style "text-align:right" ] [ str "xW" ]
                    ]
                ]
                tbody [] [
                    for (fe, iR, iW, xR, xW) in rows |> List.sortBy (fun (fe, _, _, _, _) -> fe.Name) do
                        let defVal =
                            let d = fe.Canonical.DefaultValue
                            if d.Length > 20 then d.[..17] + ".." else d
                        yield tr [] [
                            td [ _class "entry" ] [ str (escHtml fe.Name) ]
                            td [ _class "meta"  ] [ str (escHtml defVal) ]
                            numCell iR; numCell iW; numCell xR; numCell xW
                        ]
                ]
            ]
        ]

    let chainStr =
        if chain.Length <= 8 then chain |> String.concat " → "
        else (chain |> List.truncate 8 |> String.concat " → ") + $" … (+{chain.Length - 8})"

    let title = $"Field Summary — {targetObject}"
    wrapPage title [
        yield h1 [] [ str title ]
        yield p [ _class "meta" ] [
            str $"Ancestors ({chain.Length}): {chainStr}   |   Code scope: {lineageCount} objects"
        ]
        yield p [ _class "meta" ] [
            str $"Total: {totalFields} fields   iR={totalIR} iW={totalIW} xR={totalXR} xW={totalXW}"
        ]
        for (src, rows) in groups do
            yield groupBlock src rows
    ]


// ═══════════════════════════════════════════════════════════════════
// 20. CONTRACTS VIEW
// ═══════════════════════════════════════════════════════════════════

/// Render external-contracts analysis as HTML.
/// HTML equivalent of Query.formatContracts.
let renderContracts
    (targetObject: string) (lineageSet: Set<string>)
    (internalRefs: ScopedAccess list) (externalRefs: ScopedAccess list) : string =

    let extRefs = externalRefs
    let allRefs = List.append internalRefs externalRefs

    let isInternal (r: ScopedAccess) =
        match r.OwnerObject with
        | Some obj -> lineageSet.Contains obj
        | None     -> false

    let extByField = extRefs |> List.groupBy (fun r -> r.Va.Field) |> Map.ofList
    let extByActor = extRefs |> List.groupBy (fun r -> r.EntryName) |> Map.ofList

    let fmtFieldList (refs: ScopedAccess list) =
        refs
        |> List.countBy (fun r -> r.Va.Field)
        |> List.sortByDescending snd
        |> List.map (fun (f, n) -> if n = 1 then escHtml f else $"{escHtml f} ×{n}")
        |> String.concat ", "

    let fmtActorList (refs: ScopedAccess list) =
        refs
        |> List.countBy (fun r -> r.EntryName)
        |> List.sortByDescending snd
        |> List.map (fun (ce, n) ->
            let name = escHtml (fmtEntry ce)
            if n = 1 then name else $"{name} ×{n}")
        |> String.concat ", "

    // ── §1 By Actor ──────────────────────────────────────────────
    let actorSection =
        let groups =
            extByActor
            |> Map.toList
            |> List.sortByDescending (fun (_, refs) -> refs.Length)
        if groups.IsEmpty then []
        else
        [ yield h2 [] [ str "By Actor"; span [ _class "badge" ] [ str (string groups.Length) ] ]
          yield table [] [
              thead [] [
                  tr [] [
                      th [] [ str "Actor" ]
                      th [] [ str "Mechanism" ]
                      th [] [ str "Reads" ]
                      th [] [ str "Writes" ]
                  ]
              ]
              tbody [] [
                  for actor, refs in groups do
                      let mechanisms = refs |> List.map (fun r -> r.Va.Kind) |> List.distinct
                      let mechStr =
                          match mechanisms with
                          | [Self]                -> "with"
                          | [AccessKind.DotAccess] -> "dot"
                          | [Other]               -> "other"
                          | _ when mechanisms.Length > 1 -> "mixed"
                          | _                     -> ""
                      let reads  = refs |> List.filter (fun r -> not r.Va.IsWrite)
                      let writes = refs |> List.filter (fun r -> r.Va.IsWrite)
                      yield tr [] [
                          td [ _class "entry" ] [ str (escHtml (fmtEntry actor)) ]
                          td [ _class "meta"  ] [ str mechStr ]
                          td [ _class "meta"  ] [ str (if reads.IsEmpty  then "—" else fmtFieldList reads) ]
                          td [ _class "meta"  ] [ str (if writes.IsEmpty then "—" else fmtFieldList writes) ]
                      ]
              ]
          ] ]

    // ── §2 By Field ──────────────────────────────────────────────
    let fieldSection =
        let groups =
            extByField
            |> Map.toList
            |> List.sortByDescending (fun (_, refs) -> refs.Length)
        if groups.IsEmpty then []
        else
        [ yield h2 [] [ str "By Field"; span [ _class "badge" ] [ str (string groups.Length) ] ]
          yield table [] [
              thead [] [
                  tr [] [
                      th [] [ str "Field" ]
                      th [ _style "text-align:right" ] [ str "xR" ]
                      th [ _style "text-align:right" ] [ str "xW" ]
                      th [] [ str "Readers" ]
                      th [] [ str "Writers" ]
                  ]
              ]
              tbody [] [
                  for field, refs in groups do
                      let reads  = refs |> List.filter (fun r -> not r.Va.IsWrite)
                      let writes = refs |> List.filter (fun r -> r.Va.IsWrite)
                      yield tr [] [
                          td [ _class "entry" ] [ str (escHtml field) ]
                          td [ _style "text-align:right" ] [ str (if reads.IsEmpty  then "·" else string reads.Length) ]
                          td [ _style "text-align:right" ] [ str (if writes.IsEmpty then "·" else string writes.Length) ]
                          td [ _class "meta" ] [ str (if reads.IsEmpty  then "—" else fmtActorList reads) ]
                          td [ _class "meta" ] [ str (if writes.IsEmpty then "—" else fmtActorList writes) ]
                      ]
              ]
          ] ]

    // ── §3 By ds_map Key ─────────────────────────────────────────
    let keyedRefs = allRefs |> List.filter (fun r -> r.Va.DsMapKey.IsSome)
    let dsMapSection =
        if keyedRefs.IsEmpty then []
        else
        let keyedByField = keyedRefs |> List.groupBy (fun r -> r.Va.Field)
        [ yield h2 [] [ str "By ds_map Key" ]
          for field, refs in keyedByField |> List.sortByDescending (fun (_, rs) -> rs.Length) do
              let dynamicCount =
                  allRefs |> List.filter (fun r -> r.Va.Field = field && r.Va.DsMapKey.IsNone) |> List.length
              yield h3 [] [
                  str (escHtml field)
                  span [ _class "badge" ] [ str $"{refs.Length} keyed, {dynamicCount} dynamic" ]
              ]
              let byKey =
                  refs
                  |> List.groupBy (fun r -> r.Va.DsMapKey.Value)
                  |> List.sortByDescending (fun (_, rs) -> rs.Length)
              yield table [] [
                  thead [] [
                      tr [] [
                          th [] [ str "Key" ]
                          th [ _style "text-align:right" ] [ str "R" ]
                          th [ _style "text-align:right" ] [ str "W" ]
                          th [ _style "text-align:right" ] [ str "Int" ]
                          th [ _style "text-align:right" ] [ str "Ext" ]
                      ]
                  ]
                  tbody [] [
                      for key, krefs in byKey do
                          let reads     = krefs |> List.filter (fun r -> not r.Va.IsWrite) |> List.length
                          let writes    = krefs |> List.filter (fun r -> r.Va.IsWrite) |> List.length
                          let intCount  = krefs |> List.filter isInternal |> List.length
                          let extCount  = krefs.Length - intCount
                          let c n = td [ _style "text-align:right" ] [ str (if n > 0 then string n else "·") ]
                          yield tr [] [
                              td [ _class "entry" ] [ str $"\"{escHtml key}\"" ]
                              c reads; c writes; c intCount; c extCount
                          ]
                  ]
              ] ]

    // ── §4 Field Obligations ─────────────────────────────────────
    let extKeyedRefs = allRefs |> List.filter (fun r -> r.Va.DsMapKey.IsSome && not (isInternal r))

    let mkObligation (displayName: string) (refs: ScopedAccess list) =
        let hardR =
            refs |> List.filter (fun r -> not r.Va.IsWrite && r.Va.Kind <> Unknown)
                 |> List.map (fun r -> r.EntryName) |> List.distinct |> List.length
        let dynR =
            refs |> List.filter (fun r -> not r.Va.IsWrite && r.Va.Kind = Unknown)
                 |> List.map (fun r -> r.EntryName) |> List.distinct |> List.length
        let writers =
            refs |> List.filter (fun r -> r.Va.IsWrite)
                 |> List.map (fun r -> r.EntryName) |> List.distinct |> List.length
        (displayName, hardR, dynR, writers)

    let fieldObligations =
        extRefs
        |> List.groupBy (fun r -> r.Va.Field)
        |> List.map (fun (f, refs) -> mkObligation f refs)

    let keyObligations =
        extKeyedRefs
        |> List.groupBy (fun r -> (r.Va.Field, r.Va.DsMapKey.Value))
        |> List.map (fun ((mapField, key), refs) ->
            mkObligation (QualifiedField.fmt (Keyed(mapField, key))) refs)

    let allObligations =
        List.append fieldObligations keyObligations
        |> List.sortByDescending (fun (_, h, d, w) -> h + d + w)

    let obligationsSection =
        if allObligations.IsEmpty then []
        else
        [ yield h2 [] [ str "Field Obligations" ]
          yield table [] [
              thead [] [
                  tr [] [
                      th [] [ str "Contract Field" ]
                      th [ _style "text-align:right" ] [ str "Hard" ]
                      th [ _style "text-align:right" ] [ str "Dyn?" ]
                      th [ _style "text-align:right" ] [ str "Write" ]
                      th [] [ str "Verdict" ]
                  ]
              ]
              tbody [] [
                  for (name, hardR, dynR, writers) in allObligations do
                      let verdict =
                          if   hardR > 0 && writers > 0 then "REQUIRED+MUT"
                          elif hardR > 0                then "REQUIRED"
                          elif writers > 0 && dynR = 0  then "WRITE-ONLY"
                          elif writers > 0              then "WRITE+DYN"
                          elif dynR > 0                 then "DYNAMIC"
                          else                               "?"
                      let c n = td [ _style "text-align:right" ] [ str (if n > 0 then string n else "·") ]
                      yield tr [] [
                          td [ _class "entry" ] [ str (escHtml name) ]
                          c hardR; c dynR; c writers
                          td [] [ str verdict ]
                      ]
              ]
          ] ]

    let title = $"Contracts — {targetObject}"
    wrapPage title [
        yield h1 [] [ str title ]
        yield p [ _class "meta" ] [
            str $"{extByField.Count} fields, {extByActor.Count} actors, {extRefs.Length} external refs"
        ]
        yield! actorSection
        yield! fieldSection
        yield! dsMapSection
        yield! obligationsSection
    ]
