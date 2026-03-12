/// Server (REPL) mode — keeps UndertaleData + AST cache in memory.
///
/// Usage: gml_analyzer server <data.win>
/// Reads commands from stdin, writes results to stdout, `---END---` after each.
module GmlAnalyzer.Server

open System
open System.IO
open GmlAnalyzer.Types
open GmlAnalyzer.Extract
open GmlAnalyzer.Analysis
open GmlAnalyzer.Query
open GmlAnalyzer.QueryEvents
open GmlAnalyzer.QueryDiff
open GmlAnalyzer.QueryHybrid
open GmlAnalyzer.QueryProtocol
open GmlAnalyzer.Report
open GmlAnalyzer.AccessView

let private sentinel = "---END---"

/// Write output lines then the sentinel.
let private respond (text: string) =
    Console.Out.Write(text)
    if not (text.EndsWith('\n')) then Console.Out.WriteLine()
    Console.Out.WriteLine(sentinel)
    Console.Out.Flush()

let private respondError (msg: string) =
    Console.Out.WriteLine($"ERROR: {msg}")
    Console.Out.WriteLine(sentinel)
    Console.Out.Flush()

let private requireObject (ctx: AnalysisContext) (name: string) =
    if not (ctx.ObjectByName.ContainsKey name) then
        let matches =
            ctx.Objects
            |> List.filter (fun o -> o.Name.Contains(name, StringComparison.OrdinalIgnoreCase))
            |> List.truncate 20
        let extra =
            if matches.IsEmpty then ""
            else
                let lines = matches |> List.map (fun o -> $"  {o.Name}") |> String.concat "\n"
                $"\nAvailable objects matching pattern:\n{lines}"
        failwith $"Object '{name}' not found.{extra}"

/// Process a single command line.
let private dispatch (ctx: AnalysisContext) (_serverData: ServerData) (parts: string list) : unit =
    // Disable markdown mode for server output
    Fmt.isMd <- false

    match parts with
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
        requireObject ctx objectName
        let a = analyzeFields ctx objectName maxDepth
        let text =
            if contracts then formatContracts a
            elif summary then formatFieldSummary a extOnly
            else a |> toPresentationModel ctx |> formatText
        respond text

    | "callers" :: queryName :: _ ->
        let r = analyzeCallers ctx queryName
        respond (formatCallers r)

    | "field-writes" :: fieldName :: _ ->
        let r = analyzeFieldWrites ctx fieldName
        respond (formatFieldWrites ctx r)

    | "effective-events" :: objectName :: _ ->
        requireObject ctx objectName
        respond (formatEffectiveEvents (analyzeEffectiveEvents ctx objectName))

    | "access-view" :: objectName :: _ ->
        requireObject ctx objectName
        respond (formatAccessView (buildAccessView ctx objectName))

    | "query-global" :: varName :: _ ->
        let r = analyzeGlobalAccesses ctx varName
        respond (formatGlobalAccesses r)

    | "diff-objects" :: obj1 :: obj2 :: _ ->
        requireObject ctx obj1
        requireObject ctx obj2
        respond (formatDiffObjects (analyzeDiffObjects ctx obj1 obj2))

    | "protocols" :: objectName :: _ ->
        requireObject ctx objectName
        respond (formatProtocols (analyzeProtocols ctx objectName))

    | "event-matrix" :: objectName :: _ ->
        requireObject ctx objectName
        respond (formatEventProtocol (analyzeEventProtocol ctx objectName))

    | "hybrid-verify" :: childObj :: parentObj :: _ ->
        requireObject ctx childObj
        requireObject ctx parentObj
        respond (formatHybridVerify (analyzeHybridVerify ctx childObj parentObj))

    | "event-flow" :: objectName :: rest ->
        requireObject ctx objectName
        let summary = rest |> List.contains "--summary"
        let r = analyzeEventFlow ctx objectName
        respond (if summary then formatEventFlowSummary r else formatEventFlow r)

    | "plan-verify" :: parentObj :: specFile :: _ ->
        requireObject ctx parentObj
        if not (File.Exists specFile) then
            respondError $"Spec file not found: {specFile}"
        else
            let lines = File.ReadAllLines(specFile) |> Array.toList
            respond (formatHybridVerify (analyzePlanVerify ctx parentObj lines))

    | "ping" :: _ ->
        respond "pong"

    | "help" :: _ | [] ->
        respond (String.concat "\n" [
            "Server mode commands:"
            "  query <object> [--depth N] [--summary] [--contracts] [--external-only]"
            "  callers <script>"
            "  field-writes <field>"
            "  effective-events <object>"
            "  access-view <object>"
            "  query-global <variable>"
            "  diff-objects <object1> <object2>"
            "  protocols <object>"
            "  event-matrix <object>"
            "  hybrid-verify <child> <parent>"
            "  event-flow <object> [--summary]"
            "  plan-verify <parent> <writes.txt>"
            "  ping"
            "  quit"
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

        eprintfn $"[{fmtElapsed()}] Building analysis context..."
        let ctx = build serverData.Objects serverData.CodeEntries serverData.FieldDecls serverData.ObjectCodeMaps
        let ctx = { ctx with RegistryHints = registryHints }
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
                        dispatch ctx serverData parts
                    with ex ->
                        respondError ex.Message
        0
