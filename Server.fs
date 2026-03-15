/// Server (REPL) mode — keeps UndertaleData + AST cache in memory.
///
/// Usage: gml_analyzer server <data.win>
/// Reads commands from stdin, writes results to stdout, `---END---` after each.
module GmlAnalyzer.Server

open System
open System.IO
open GmlAnalyzer.Types
open GmlAnalyzer.Extract
open GmlAnalyzer.Graph
open GmlAnalyzer.Select
open GmlAnalyzer.Compute

open GmlAnalyzer.Fmt
open GmlAnalyzer.Query
open GmlAnalyzer.QueryEvents
open GmlAnalyzer.QueryDiff
open GmlAnalyzer.QueryHybrid
open GmlAnalyzer.QueryProtocol
open GmlAnalyzer.AccessView
open GmlAnalyzer.HtmlView

let private sentinel = "---END---"

/// Session-level output directory override (None = use system temp).
let private outputDir : string option ref = ref None

/// Write output lines then the sentinel.
let private respond (text: string) =
    Console.Out.Write(text)
    if not (text.EndsWith('\n')) then Console.Out.WriteLine()
    Console.Out.WriteLine(sentinel)
    Console.Out.Flush()

/// Write HTML to a file and respond with the file path.
/// subject identifies the primary analysis target and is embedded in the filename.
let private respondHtml (prefix: string) (subject: string) (html: string) =
    let path = writeHtml prefix subject !outputDir html
    respond path

let private respondError (msg: string) =
    Console.Out.WriteLine($"ERROR: {msg}")
    Console.Out.WriteLine(sentinel)
    Console.Out.Flush()

let private requireObject (graph: Graph) (name: string) =
    if not (graph.Objects.ContainsKey name) then
        let matches =
            graph.Objects
            |> Map.toList
            |> List.filter (fun (n, _) -> n.Contains(name, StringComparison.OrdinalIgnoreCase))
            |> List.truncate 20
        let extra =
            if matches.IsEmpty then ""
            else
                let lines = matches |> List.map (fun (n, _) -> $"  {n}") |> String.concat "\n"
                $"\nAvailable objects matching pattern:\n{lines}"
        failwith $"Object '{name}' not found.{extra}"

/// Process a single command line.
let private dispatch (_serverData: ServerData) (graph: Graph) (parts: string list) : unit =
    match parts with
    | "callers" :: queryName :: _ ->
        let resolvedTarget =
            Graph.resolveCallee graph.Entries queryName
            |> Option.orElse (if graph.Entries.ContainsKey queryName then Some queryName else None)
        match resolvedTarget with
        | None ->
            respondHtml "callers" queryName (renderCallers queryName false [] [])
        | Some target ->
            let directSet = Select.eval graph (Select.directCallers target)
            let transitiveSet = Select.eval graph (Diff(Select.allCallers target, From target))
            let mkEntry name =
                let ow, ev = Graph.resolveEntryInfo graph name
                {| Entry = name; Owner = ow; Event = ev |}
            respondHtml "callers" target (renderCallers target true
                (directSet |> Set.toList |> List.map mkEntry)
                (transitiveSet |> Set.toList |> List.map mkEntry))

    | "field-writes" :: fieldName :: _ ->
        let writes =
            graph.FieldWriteIndex
            |> Map.tryFind fieldName
            |> Option.defaultValue []
            |> List.sortBy fst
        respondHtml "field_writes" fieldName (renderFieldWrites graph fieldName writes graph.EntryOwner)

    | "query-global" :: varName :: _ ->
        let collect (index: Map<string, (string * VarAccess) list>) =
            index
            |> Map.tryFind varName
            |> Option.defaultValue []
            |> List.choose (fun (en, va) ->
                if va.Kind <> AccessKind.Global then None
                else
                    let owner, evName = Graph.resolveEntryInfo graph en
                    Some {| Entry = en;
                            Owner = owner |> Option.defaultValue "script";
                            Event = evName |> Option.defaultValue "";
                            Access = va |})
            |> List.sortBy (fun a -> a.Entry)
        let accesses = collect graph.FieldReadIndex @ collect graph.FieldWriteIndex
        respondHtml "global" varName (renderGlobalAccesses varName accesses)

    | "query" :: objectName :: rest ->
        let mutable maxDepth = Int32.MaxValue
        let mutable summary = false
        let mutable contracts = false
        let mutable extOnly = false
        let rec parseQ = function
            | "--depth" :: n :: tail ->
                match Int32.TryParse(n) with
                | true, v -> maxDepth <- v
                | _ -> ()
                parseQ tail
            | "--summary" :: tail -> summary <- true; parseQ tail
            | "--contracts" :: tail -> contracts <- true; parseQ tail
            | "--external-only" :: tail -> extOnly <- true; parseQ tail
            | _ :: tail -> parseQ tail
            | [] -> ()
        parseQ rest
        requireObject graph objectName
        let chain = Graph.ancestorChain graph objectName
        let lineageSet = Select.eval graph (Select.lineage objectName)
        let fields, intRefs, extRefs = analyzeFields graph objectName chain lineageSet maxDepth
        if summary then respondHtml "summary" objectName (renderFieldSummary objectName chain lineageSet.Count fields intRefs extRefs extOnly)
        elif contracts then respondHtml "contracts" objectName (renderContracts objectName lineageSet intRefs extRefs)
        else
            respondHtml "query" objectName (renderQuery graph objectName chain lineageSet.Count fields intRefs extRefs)

    | "effective-events" :: objectName :: _ ->
        requireObject graph objectName
        let chain = Graph.ancestorChain graph objectName
        let events, euNodes = analyzeEffectiveEvents graph objectName chain
        respondHtml "effective_events" objectName (renderEffectiveEvents objectName chain events euNodes)

    | "protocols" :: objectName :: _ ->
        requireObject graph objectName
        respondHtml "protocols" objectName (renderProtocols objectName (analyzeProtocols graph objectName))

    | "event-matrix" :: objectName :: _ ->
        requireObject graph objectName
        let chain = Graph.ancestorChain graph objectName
        let events = analyzeEventProtocol graph objectName chain
        respondHtml "event_matrix" objectName (renderEventProtocol objectName chain events)

    | "diff-objects" :: obj1 :: obj2 :: _ ->
        requireObject graph obj1
        requireObject graph obj2
        let anc = diffAncestry graph obj1 obj2
        let fld = diffFields graph obj1 obj2
        let evt = diffEvents graph obj1 obj2 fld.Fields1 fld.Fields2
        let act = diffActorImpact fld.ExtRefs1 fld.ExtRefs2 evt.FieldWrites
        let dsp = diffDispatches graph anc.Gained anc.Lost fld.Lineage2
        let idd = detectIdentityDispatches graph obj1 obj2
        let fldView = {| OnlyIn1 = fld.OnlyIn1; OnlyIn2 = fld.OnlyIn2
                         ValueDiffs = fld.ValueDiffs; CommonCount = fld.CommonCount |}
        respondHtml "diff" $"{obj1}_vs_{obj2}" (renderDiffObjects obj1 obj2 anc fldView evt act dsp idd)

    | "data-sources" :: entryName :: _ ->
        let r = analyzeDataSources graph entryName
        respondHtml "data_sources" entryName (renderDataSources r.TargetEntry r.GlobalReads r.SelfWrites r.AncestorGuards)

    | "reachable-files" :: objNames when not objNames.IsEmpty ->
        for o in objNames do
            if not (graph.Objects.ContainsKey o) then
                failwith $"Object '{o}' not found."
        let r = analyzeReachableFiles graph objNames
        let subject = objNames |> String.concat "_"
        respondHtml "reachable_files" subject (renderReachableFiles r.TargetObjects r.Direct r.CalledScripts r.ExternalActors)

    | "event-flow" :: objectName :: rest ->
        requireObject graph objectName
        let summary = rest |> List.contains "--summary"
        let chain = Graph.ancestorChain graph objectName
        let events, deps, unresolved = analyzeEventFlow graph objectName chain
        respondHtml "event_flow" objectName (renderEventFlow objectName chain events deps unresolved summary)

    | "field-conflicts" :: objectName :: rest ->
        requireObject graph objectName
        let eventFilter = rest |> List.tryHead
        let conflicts = analyzeFieldConflicts graph objectName eventFilter
        respondHtml "field_conflicts" objectName (renderFieldConflicts objectName eventFilter conflicts)

    | "hybrid-verify" :: childObj :: parentObj :: _ ->
        requireObject graph childObj
        requireObject graph parentObj
        let childChain = Graph.ancestorChain graph childObj
        let parentChain = Graph.ancestorChain graph parentObj
        let r = analyzeHybridVerify graph childObj parentObj
        respondHtml "hybrid_verify" $"{childObj}_vs_{parentObj}" (renderHybridVerify childObj parentObj childChain parentChain r)

    | "simulate-inherit" :: parentObj :: rest ->
        requireObject graph parentObj
        let eventFilter = rest |> List.tryHead
        let chain = Graph.ancestorChain graph parentObj
        let sims = analyzeSimulateInherit graph parentObj eventFilter
        respondHtml "simulate_inherit" parentObj (renderSimulateInherit parentObj chain eventFilter sims)

    | "plan-verify" :: parentObj :: specFile :: _ ->
        requireObject graph parentObj
        if not (File.Exists specFile) then
            respondError $"Spec file not found: {specFile}"
        else
            let lines = File.ReadAllLines(specFile) |> Array.toList
            let parentChain = Graph.ancestorChain graph parentObj
            let r = analyzePlanVerify graph parentObj lines
            respondHtml "plan_verify" parentObj (renderHybridVerify "(planned)" parentObj ["(planned)"] parentChain r)

    | "ping" :: _ ->
        respond "pong"

    | "set-output-dir" :: pathParts ->
        let path = String.concat " " pathParts
        if path = "" then
            match !outputDir with
            | None -> respond "Output directory: (default temp folder)"
            | Some d -> respond $"Output directory: {d}"
        elif path = "default" || path = "temp" then
            outputDir := None
            respond "Output directory reset to default temp folder."
        else
            try
                Directory.CreateDirectory(path) |> ignore
                outputDir := Some path
                respond $"Output directory set to: {path}"
            with ex ->
                respondError $"Cannot create output directory '{path}': {ex.Message}"

    | "help" :: _ | [] ->
        respond (String.concat "\n" [
            "Server mode commands"
            "Each command outputs an HTML file; the response is the file path."
            ""
            "── Object Analysis ─────────────────────────────────────────────────────────────"
            "  query <object> [opts]         Per-field table: where each field is written (lineage),"
            "                                who reads it internally (within lineage), and who"
            "                                reads/writes it externally (with() blocks, scripts)."
            "    --summary                     Compact: field list + internal/external reader counts."
            "    --contracts                   Fields externally consumed — the object's public API."
            "    --external-only               Filter to fields with external access."
            "                                  NOTE: only effective combined with --summary."
            "    --depth N                     Limit ancestor traversal depth."
            ""
            "  effective-events <object>     Per-event layer table along the ancestor chain. Each"
            "                                layer is tagged DEF (first definition), EXT (calls"
            "                                event_inherited — extends parent), or OVR (overrides"
            "                                without inheriting). Shows user scripts called and"
            "                                EPO dispatches per layer. Also shows the EU dispatch"
            "                                map: which event_user slots exist and who triggers them."
            ""
            "  event-flow <object> [--summary]"
            "                                Cross-event field dependency matrix: for each event,"
            "                                what fields it writes (Defines) and reads (Uses), and"
            "                                which earlier event produced each field a later event"
            "                                consumes. Also flags fields read but never written by"
            "                                any event (unresolved — likely set externally before"
            "                                the event fires)."
            ""
            ""
            "  protocols <object>            Implicit duck-type protocols: field clusters that are"
            "                                read together by external consumers."
            ""
            "  event-matrix <object>         Compact event × script matrix across the full lineage."
            ""
            "── Diff & Hybrid ───────────────────────────────────────────────────────────────"
            "  diff-objects <obj1> <obj2>    Field/event diff between two objects; highlights"
            "                                shadowed writes (fields overridden in child Create)"
            "                                and identity dispatch blocks (object_index guards)."
            ""
            "  hybrid-verify <child> <parent>"
            "                                Contract coverage check: does the child write everything"
            "                                that external code reads from the parent?"
            "                                Reports: (1) MissingFields — parent's external read"
            "                                contracts the child has not written; (2) ExtraFields —"
            "                                fields the child writes that nobody reads on the parent;"
            "                                (3) EpoPrerequisites — fields that must be set before"
            "                                an EPO the child dispatches; (4) WriteFidelity —"
            "                                Match/ExprDiffers/EventDiffers/FullDiverge per overlap"
            "                                field; (5) DsMapTraversal — are all map keys covered;"
            "                                (6) overall coverage ratio."
            "                                Compare with diff-objects (symmetric peer diff) and"
            "                                simulate-inherit (what you get per event if you inherit)."
            ""
            "  simulate-inherit <parent> [event]"
            "                                Shows what a NEW child would get per event if it"
            "                                called event_inherited() vs if it overrode without it."
            "                                Use to plan CREATE/OTHER handlers for a hybrid object."
            ""
            "  plan-verify <parent> <spec.txt>"
            "                                Same coverage analysis as hybrid-verify, but the child"
            "                                is a planned spec file instead of a real object."
            "                                Format: one field name per line. Optional event prefix:"
            "                                'Create: field_name'. Lines starting with # are ignored."
            ""
            "  field-conflicts <object> [event]"
            "                                Fields written by 2+ distinct scripts within the same"
            "                                event; scripts ranked by call order (BFS from event"
            "                                root), last write wins. Use to understand which Create"
            "                                handler's value survives when multiple ancestors set"
            "                                the same field."
            ""
            "── Script / Field Queries ──────────────────────────────────────────────────────"
            "  callers <script>              Direct and transitive callers of a script."
            ""
            "  data-sources <entry>          For a script/event: which global.* vars it reads,"
            "                                which self.* fields it sets, ancestor guards"
            "                                (object_is_ancestor checks that gate its logic)."
            "                                BFS follows BareCall edges only (same-context calls);"
            "                                does NOT cross with() boundaries."
            ""
            "  field-writes <field>          Global index lookup: every object/event that writes"
            "                                this field name anywhere in the codebase."
            "                                NOTE: 'query --external-only' already shows external"
            "                                writes TO a specific object's fields; field-writes is"
            "                                for cross-object discovery (e.g. who sets can_equip)."
            ""
            "  query-global <variable>       All read and write sites of a global.* variable."
            ""
            "── File / Scope ────────────────────────────────────────────────────────────────"
            "  reachable-files <obj...>      Priority-ordered GML file list for these objects:"
            "                                (1) Direct — own events; (2) CalledScripts — BFS via"
            "                                Call edges; (3) ExternalActors — code that accesses"
            "                                these objects via with() or event_perform_object()."
            ""
            "── Utility ─────────────────────────────────────────────────────────────────────"
            "  set-output-dir [<path>|default]  Set/show HTML output directory (default: temp)."
            "  ping                             Liveness check → 'pong'."
            "  quit                             Exit server."
        ])

    | cmd :: _ ->
        respondError $"Unknown command: {cmd}"

/// Load factory + registry hints from hints/ directory.
let private loadHints () =
    let exeDir = Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location)
    let resolve name =
        let p = Path.Combine(exeDir, "hints", name)
        if File.Exists p then p else Path.Combine("hints", name)

    let factoryHints =
        let path = resolve "factories.json"
        if File.Exists path then
            try
                let json = File.ReadAllText(path)
                let opts = System.Text.Json.JsonSerializerOptions()
                opts.Converters.Add(System.Text.Json.Serialization.JsonFSharpConverter())
                let hints = System.Text.Json.JsonSerializer.Deserialize<FactoryHint list>(json, opts)
                hints |> List.map (fun h -> h.Function, h.ObjectParam) |> Map.ofList
            with _ -> Map.empty
        else Map.empty

    let registryHints =
        let path = resolve "registries.json"
        if File.Exists path then
            try
                let json = File.ReadAllText(path)
                let opts = System.Text.Json.JsonSerializerOptions()
                opts.Converters.Add(System.Text.Json.Serialization.JsonFSharpConverter(
                    System.Text.Json.Serialization.JsonUnionEncoding.InternalTag
                    ||| System.Text.Json.Serialization.JsonUnionEncoding.UnwrapFieldlessTags
                    ||| System.Text.Json.Serialization.JsonUnionEncoding.UnwrapOption))
                let hints = System.Text.Json.JsonSerializer.Deserialize<RegistryHint list>(json, opts)
                hints |> List.map (fun h -> h.Accessor, h) |> Map.ofList
            with _ -> Map.empty
        else Map.empty

    factoryHints, registryHints

/// Main REPL entry point.
let run (dataWinPath: string) : int =
    if not (File.Exists dataWinPath) then
        eprintfn $"Error: data.win not found: {dataWinPath}"
        1
    else
        let factoryHints, registryHints = loadHints()
        if not factoryHints.IsEmpty then
            eprintfn $"Loaded {factoryHints.Count} factory hint(s)."

        let sw = System.Diagnostics.Stopwatch.StartNew()
        let fmtElapsed () = sw.Elapsed.ToString(@"mm\:ss")

        eprintfn $"[{fmtElapsed()}] Initializing server mode..."
        let serverData = serverInit dataWinPath factoryHints (fun msg -> eprintfn $"[{fmtElapsed()}] {msg}")

        eprintfn $"[{fmtElapsed()}] Building graph..."
        let graph = buildGraph serverData.Objects serverData.CodeEntries serverData.FieldDecls serverData.ObjectCodeMaps
        let graph = { graph with RegistryHints = registryHints }
        if not registryHints.IsEmpty then
            eprintfn $"  Loaded {registryHints.Count} registry hint(s)."

        sw.Stop()
        eprintfn $"[{fmtElapsed()}] Server ready. {serverData.AstCache.Count} ASTs cached."
        eprintfn $"  Objects: {serverData.Objects.Length}"
        eprintfn $"  Code entries: {serverData.CodeEntries.Length}"
        eprintfn $"  Field decls: {serverData.FieldDecls.Length}"
        // Signal readiness
        Console.Out.WriteLine(sentinel)
        Console.Out.Flush()

        // REPL loop
        let mutable running = true
        while running do
            let line = Console.In.ReadLine()
            if isNull line then
                running <- false
            else
                let trimmed = line.Trim()
                if trimmed = "" then
                    ()  // ignore blank lines
                elif trimmed = "quit" || trimmed = "exit" then
                    respond "bye"
                    running <- false
                else
                    let parts =
                        trimmed.Split([| ' '; '\t' |], StringSplitOptions.RemoveEmptyEntries)
                        |> Array.toList
                    try
                        dispatch serverData graph parts
                    with ex ->
                        respondError ex.Message
        0
