/// GML Analyzer CLI
///
/// Usage (run from datamine/gml_analyzer/):
///   gml_analyzer extract     <data.win>   [-o output/code_ir.json]
///   gml_analyzer query        <object>     [-i output/code_ir.json] [-o output/<object>.json] [--json] [--html]
///   gml_analyzer callers      <script>     [-i output/code_ir.json] [-o report.txt] [--json]
///   gml_analyzer field-writes <field>      [-i output/code_ir.json] [-o report.txt] [--json]
///
/// All -i/-o flags have convention-based defaults (output/code_ir.json; output/<name>.json/.html).
/// query --json/--html without -o auto-writes to output/<object>.json/.html.
module GmlAnalyzer.Program

open System
open System.IO
open System.Text.Json
open System.Text.Json.Serialization
open GmlAnalyzer.Types
open GmlAnalyzer.Extract
open GmlAnalyzer.Analysis
open GmlAnalyzer.AccessView
open GmlAnalyzer.Query
open GmlAnalyzer.QueryEvents
open GmlAnalyzer.QueryDiff
open GmlAnalyzer.QueryHybrid
open GmlAnalyzer.QueryProtocol
open GmlAnalyzer.Report

// ── JSON serialization ────────────────────────────────────────────

let private jsonOptions =
    let opts = JsonSerializerOptions(WriteIndented = true)
    opts.Converters.Add(JsonFSharpConverter(
        JsonUnionEncoding.InternalTag ||| JsonUnionEncoding.UnwrapFieldlessTags ||| JsonUnionEncoding.UnwrapOption
    ))
    opts

// ── Registry hints loading ────────────────────────────────────────

let private loadRegistryHints (hintsPath: string) : Map<string, RegistryHint> =
    if not (File.Exists hintsPath) then Map.empty
    else
        try
            let json = File.ReadAllText(hintsPath)
            let hints = JsonSerializer.Deserialize<RegistryHint list>(json, jsonOptions)
            hints |> List.map (fun h -> h.Accessor, h) |> Map.ofList
        with ex ->
            eprintfn $"Warning: failed to load registry hints from {hintsPath}: {ex.Message}"
            Map.empty

let private serializeIR (ir: CodeIR) (path: string) =
    // Serialize without ObjectIndex (transient)
    let dto = {|
        DataWinHash = ir.DataWinHash
        Objects = ir.Objects
        CodeEntries = ir.CodeEntries
        FieldDecls = ir.FieldDecls
        ObjectCodeMaps = ir.ObjectCodeMaps
    |}
    let json = JsonSerializer.Serialize(dto, jsonOptions)
    File.WriteAllText(path, json)

type private IRDto = {
    DataWinHash: string
    Objects: ObjectInfo list
    CodeEntries: CodeEntryIR list
    FieldDecls: FieldDecl list
    ObjectCodeMaps: ObjectCodeMap list
}

let private deserializeIR (path: string) : CodeIR =
    let json = File.ReadAllText(path)
    let dto = JsonSerializer.Deserialize<IRDto>(json, jsonOptions)
    {
        DataWinHash = dto.DataWinHash
        Objects = dto.Objects
        ObjectIndex = dto.Objects |> Seq.map (fun o -> o.Name, o.Index) |> Map.ofSeq
        CodeEntries = dto.CodeEntries
        FieldDecls = dto.FieldDecls
        ObjectCodeMaps = dto.ObjectCodeMaps
    }

// ── Factory hints loading ──────────────────────────────────────────

let private loadFactoryHints (hintsPath: string) : Map<string, int> =
    if not (File.Exists hintsPath) then Map.empty
    else
        try
            let json = File.ReadAllText(hintsPath)
            let hints = JsonSerializer.Deserialize<FactoryHint list>(json, jsonOptions)
            hints |> List.map (fun h -> h.Function, h.ObjectParam) |> Map.ofList
        with ex ->
            eprintfn $"Warning: failed to load factory hints from {hintsPath}: {ex.Message}"
            Map.empty

// ── Extract command ───────────────────────────────────────────────

let private cmdExtract (dataWinPath: string) (outputPath: string) (dumpGmlDir: string option) =
    if not (File.Exists dataWinPath) then
        eprintfn $"Error: data.win not found: {dataWinPath}"
        1
    else
        // Load factory hints from hints/ relative to executable or working directory
        let exeDir = Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location)
        let factoryHintsPath =
            let p = Path.Combine(exeDir, "hints", "factories.json")
            if File.Exists p then p
            else Path.Combine("hints", "factories.json")
        let factoryHints = loadFactoryHints factoryHintsPath
        if not factoryHints.IsEmpty then
            eprintfn $"Loaded {factoryHints.Count} factory hint(s)."

        let sw = System.Diagnostics.Stopwatch.StartNew()
        let fmtElapsed (ts: TimeSpan) = ts.ToString(@"mm\:ss")
        let ir = extractFromDataWin dataWinPath factoryHints dumpGmlDir (fun msg -> eprintfn $"[{fmtElapsed sw.Elapsed}] {msg}")
        sw.Stop()

        eprintfn $"[{fmtElapsed sw.Elapsed}] Serializing to {outputPath}..."
        serializeIR ir outputPath
        let sizeMB = float (FileInfo(outputPath).Length) / 1_048_576.0
        eprintfn $"[{fmtElapsed sw.Elapsed}] Done. IR size: {sizeMB:F1} MB"
        eprintfn $"  Objects: {ir.Objects.Length}"
        eprintfn $"  Code entries with data: {ir.CodeEntries.Length}"
        eprintfn $"  Field declarations: {ir.FieldDecls.Length}"
        0

// ── Query command ─────────────────────────────────────────────────

let private loadCtx (irPath: string) : AnalysisContext option =
    if not (File.Exists irPath) then
        eprintfn $"Error: IR file not found: {irPath}"
        eprintfn "Run 'extract' first to build the IR."
        None
    else
        eprintfn $"Loading IR from {irPath}..."
        let ir = deserializeIR irPath
        eprintfn $"  {ir.Objects.Length} objects, {ir.CodeEntries.Length} code entries, {ir.FieldDecls.Length} field decls"
        eprintfn "Building analysis context..."
        let ctx = Analysis.build ir

        // Load registry hints from hints/ relative to executable
        let exeDir = Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location)
        let hintsPath = Path.Combine(exeDir, "hints", "registries.json")
        // Also try relative to working directory (for development)
        let hintsPath =
            if File.Exists hintsPath then hintsPath
            else Path.Combine("hints", "registries.json")
        let hints = loadRegistryHints hintsPath
        let ctx = { ctx with RegistryHints = hints }
        if not hints.IsEmpty then
            eprintfn $"  Loaded {hints.Count} registry hint(s)."
        eprintfn "  Done."
        Some ctx

let private writeOutput (outputPath: string option) (text: string) =
    match outputPath with
    | Some path ->
        File.WriteAllText(path, text)
        eprintfn $"Report written to {path}"
    | None ->
        printfn "%s" text

// ── Query pipeline ─────────────────────────────────────────────────

exception QueryError of string

let private requireObject (ctx: AnalysisContext) (name: string) =
    if not (ctx.ObjectByName.ContainsKey name) then
        let matches =
            ctx.IR.Objects
            |> List.filter (fun o -> o.Name.Contains(name, StringComparison.OrdinalIgnoreCase))
            |> List.truncate 20
        let extra =
            if matches.IsEmpty then ""
            else
                let lines = matches |> List.map (fun o -> $"  {o.Name}") |> String.concat "\n"
                $"\nAvailable objects matching pattern:\n{lines}"
        raise (QueryError $"Object '{name}' not found in IR.{extra}")

let inline private runQuery
    (irPath: string) (outputPath: string option) (fmt: OutputFormat)
    (analyze: AnalysisContext -> 'R)
    (formatText: AnalysisContext -> 'R -> string) : int =
    match loadCtx irPath with
    | None -> 1
    | Some ctx ->
        try
            // Set up markdown link path if --md
            if fmt = Md then
                Fmt.isMd <- true
                let outDir =
                    match outputPath with
                    | Some p -> System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(p))
                    | None -> System.IO.Directory.GetCurrentDirectory()
                // Find output/CodeEntries/ relative to the output directory
                let analyzerDir = System.IO.Directory.GetCurrentDirectory()
                let codeEntriesDir = System.IO.Path.Combine(analyzerDir, "output", "CodeEntries")
                let relPath = System.IO.Path.GetRelativePath(outDir, codeEntriesDir).Replace('\\', '/')
                Fmt.gmlRefPath <- if relPath.EndsWith('/') then relPath else relPath + "/"
            else
                Fmt.isMd <- false
                Fmt.gmlRefPath <- ""
            let sw = System.Diagnostics.Stopwatch.StartNew()
            let result = analyze ctx
            sw.Stop()
            eprintfn $"Query completed in {sw.ElapsedMilliseconds}ms"
            let output =
                if fmt = Json then JsonSerializer.Serialize(result, jsonOptions)
                else formatText ctx result
            writeOutput outputPath output
            Fmt.gmlRefPath <- ""
            0
        with QueryError msg ->
            Fmt.gmlRefPath <- ""
            eprintfn $"Error: {msg}"
            1

// ── Entry point ───────────────────────────────────────────────────

let private parseCommonArgs (rest: string list) =
    let mutable irPath  = "output/code_ir.json"
    let mutable outPath : string option = None
    let mutable fmt     = Text
    let rec loop = function
        | "-i" :: path :: tail -> irPath <- path;      loop tail
        | "-o" :: path :: tail -> outPath <- Some path; loop tail
        | "--json"     :: tail -> fmt <- Json;          loop tail
        | "--html"     :: tail -> fmt <- Html;          loop tail
        | "--md"       :: tail -> fmt <- Md;             loop tail
        | _ :: tail            -> loop tail
        | []                   -> ()
    loop rest
    irPath, outPath, fmt

[<EntryPoint>]
let main argv =
    match argv |> Array.toList with
    | "extract" :: dataWin :: rest ->
        let mutable output = "output/code_ir.json"
        let mutable dumpGml : string option = None
        let rec parseExtract = function
            | "-o" :: path :: tail -> output <- path; parseExtract tail
            | "--dump-gml" :: dir :: tail -> dumpGml <- Some dir; parseExtract tail
            | _ :: tail -> parseExtract tail
            | [] -> ()
        parseExtract rest
        cmdExtract dataWin output dumpGml

    | "query" :: objectName :: rest ->
        let irPath, outPath, fmt = parseCommonArgs rest
        let mutable maxDepth   = System.Int32.MaxValue
        let mutable summary    = false
        let mutable contracts  = false
        let mutable extOnly    = false
        let rec parseQ = function
            | "--depth" :: n :: tail ->
                match System.Int32.TryParse(n) with
                | true, v -> maxDepth <- v
                | _ -> eprintfn $"Warning: invalid --depth value '{n}', using all"
                parseQ tail
            | "--summary"       :: tail -> summary   <- true; parseQ tail
            | "--contracts"     :: tail -> contracts  <- true; parseQ tail
            | "--external-only" :: tail -> extOnly    <- true; parseQ tail
            | _ :: tail -> parseQ tail
            | [] -> ()
        parseQ rest
        let outPath =
            match outPath, fmt with
            | None, Json -> Some $"output/{objectName}.json"
            | None, Html -> Some $"output/{objectName}.html"
            | _ -> outPath
        runQuery irPath outPath fmt
            (fun ctx ->
                requireObject ctx objectName
                let a = analyzeFields ctx objectName maxDepth
                eprintfn $"  {a.Fields.Length} fields, {a.InternalRefs.Length} int refs, {a.ExternalRefs.Length} ext refs"
                a)
            (fun ctx a ->
                if contracts then formatContracts a
                elif summary then formatFieldSummary a extOnly
                elif fmt = Html then a |> toPresentationModel ctx |> formatHtml
                else a |> toPresentationModel ctx |> formatText)

    | "callers" :: queryName :: rest ->
        let irPath, outPath, fmt = parseCommonArgs rest
        runQuery irPath outPath fmt
            (fun ctx ->
                let r = analyzeCallers ctx queryName
                if not r.Found then eprintfn $"Warning: '{queryName}' not found in IR."
                r)
            (fun _ r -> formatCallers r)

    | "field-writes" :: fieldName :: rest ->
        let irPath, outPath, fmt = parseCommonArgs rest
        runQuery irPath outPath fmt
            (fun ctx ->
                let r = analyzeFieldWrites ctx fieldName
                if not r.Found then eprintfn $"Warning: field '{fieldName}' not found in IR."
                r)
            (fun ctx r -> formatFieldWrites ctx r)

    | "effective-events" :: objectName :: rest ->
        let irPath, outPath, fmt = parseCommonArgs rest
        runQuery irPath outPath fmt
            (fun ctx -> requireObject ctx objectName; analyzeEffectiveEvents ctx objectName)
            (fun _ r -> formatEffectiveEvents r)

    | "access-view" :: objectName :: rest ->
        let irPath, outPath, fmt = parseCommonArgs rest
        runQuery irPath outPath fmt
            (fun ctx -> requireObject ctx objectName; buildAccessView ctx objectName)
            (fun _ r -> formatAccessView r)

    | "query-global" :: varName :: rest ->
        let irPath, outPath, fmt = parseCommonArgs rest
        runQuery irPath outPath fmt
            (fun ctx ->
                let r = analyzeGlobalAccesses ctx varName
                if not r.Found then eprintfn $"Warning: global.{varName} not found (as Global access) in IR."
                r)
            (fun _ r -> formatGlobalAccesses r)

    | "diff-objects" :: obj1 :: obj2 :: rest ->
        let irPath, outPath, fmt = parseCommonArgs rest
        runQuery irPath outPath fmt
            (fun ctx ->
                requireObject ctx obj1
                requireObject ctx obj2
                analyzeDiffObjects ctx obj1 obj2)
            (fun _ r -> formatDiffObjects r)

    | "protocols" :: objectName :: rest ->
        let irPath, outPath, fmt = parseCommonArgs rest
        runQuery irPath outPath fmt
            (fun ctx ->
                requireObject ctx objectName
                let r = analyzeProtocols ctx objectName
                eprintfn $"  {r.Protocols.Length} protocols from {r.ResolvedSites} resolved sites"
                r)
            (fun _ r -> formatProtocols r)

    | "event-matrix" :: objectName :: rest ->
        let irPath, outPath, fmt = parseCommonArgs rest
        runQuery irPath outPath fmt
            (fun ctx ->
                requireObject ctx objectName
                let r = analyzeEventProtocol ctx objectName
                eprintfn $"  {r.Events.Length} events"
                r)
            (fun _ r -> formatEventProtocol r)

    | "hybrid-verify" :: childObj :: parentObj :: rest ->
        let irPath, outPath, fmt = parseCommonArgs rest
        runQuery irPath outPath fmt
            (fun ctx ->
                requireObject ctx childObj
                requireObject ctx parentObj
                let r = analyzeHybridVerify ctx childObj parentObj
                let pct = r.CoverageRatio * 100.0
                eprintfn "  Coverage: %.1f%% — %d missing, %d extra" pct r.MissingFields.Length r.ExtraFields.Length
                r)
            (fun _ r -> formatHybridVerify r)

    | "event-flow" :: objectName :: rest ->
        let irPath, outPath, fmt = parseCommonArgs rest
        let mutable summary = false
        let rec parseEF = function
            | "--summary" :: tail -> summary <- true; parseEF tail
            | _ :: tail -> parseEF tail
            | [] -> ()
        parseEF rest
        runQuery irPath outPath fmt
            (fun ctx ->
                requireObject ctx objectName
                let r = analyzeEventFlow ctx objectName
                eprintfn $"  {r.Events.Length} events, {r.Dependencies.Length} deps, {r.Unresolved.Length} unresolved"
                r)
            (fun _ r -> if summary then formatEventFlowSummary r else formatEventFlow r)

    | "plan-verify" :: parentObj :: specFile :: rest ->
        let irPath, outPath, fmt = parseCommonArgs rest
        if not (System.IO.File.Exists specFile) then
            eprintfn $"Error: spec file not found: {specFile}"
            1
        else
            let lines = System.IO.File.ReadAllLines(specFile) |> Array.toList
            runQuery irPath outPath fmt
                (fun ctx ->
                    requireObject ctx parentObj
                    let r = analyzePlanVerify ctx parentObj lines
                    let pct = r.CoverageRatio * 100.0
                    eprintfn "  Coverage: %.1f%% — %d missing, %d extra" pct r.MissingFields.Length r.ExtraFields.Length
                    r)
                (fun _ r -> formatHybridVerify r)

    | "server" :: dataWin :: _ ->
        Server.run dataWin

    | _ ->
        eprintfn "GML Analyzer - Code Intelligence IR Tool"
        eprintfn ""
        eprintfn "Usage:"
        eprintfn "  gml_analyzer extract              <data.win>  [-o output/code_ir.json] [--dump-gml <dir>]"
        eprintfn "  gml_analyzer server               <data.win>  — REPL mode (keeps AST cache in memory)"
        eprintfn "  gml_analyzer query                 <object>   [-i ir.json] [-o out] [--json/--html] [--depth N] [--summary] [--contracts] [--external-only]"
        eprintfn "  gml_analyzer callers               <script>   [-i ir.json] [-o out] [--json]"
        eprintfn "  gml_analyzer field-writes           <field>    [-i ir.json] [-o out] [--json]"
        eprintfn "  gml_analyzer effective-events       <object>   [-i ir.json] [-o out] [--json]"
        eprintfn "  gml_analyzer access-view            <object>   [-i ir.json] [-o out] [--json]"
        eprintfn "  gml_analyzer query-global            <variable> [-i ir.json] [-o out] [--json]"
        eprintfn "  gml_analyzer diff-objects             <object1> <object2> [-i ir.json] [-o out] [--json]"
        eprintfn "  gml_analyzer protocols               <object>   [-i ir.json] [-o out] [--json]"
        eprintfn "  gml_analyzer event-matrix             <object>   [-i ir.json] [-o out] [--json]"
        eprintfn "  gml_analyzer hybrid-verify             <child> <parent> [-i ir.json] [-o out] [--json]"
        eprintfn "  gml_analyzer event-flow                <object>   [-i ir.json] [-o out] [--json]"
        eprintfn "  gml_analyzer plan-verify               <parent> <writes.txt> [-i ir.json] [-o out] [--json]"
        eprintfn ""
        eprintfn "Commands:"
        eprintfn "  extract              Load data.win, decompile all ASTs, extract facts to IR"
        eprintfn "  query                Field analysis for a target object (--depth 0 = own only, --summary = compact, --contracts = external contract view with obligations)"
        eprintfn "  callers              Who calls a script? (direct + transitive callers)"
        eprintfn "  field-writes         Where is a field written across the entire codebase?"
        eprintfn "  effective-events     Merged event table along ancestor chain (DEF/OVR/EXT per layer) + EU dispatch map"
        eprintfn "  access-view          Unified lineage reference view: with-blocks, dot-access, EPO, ancestor-checks"
        eprintfn "  query-global         Who reads/writes a global variable? (with ds_map key breakdown)"
        eprintfn "  diff-objects         Compare two objects' fields, events, dispatch surface"
        eprintfn "  protocols           Extract implicit structural interfaces from with/dot-access patterns"
        eprintfn "  event-matrix        Classify events as PUBLIC/PRIVATE/ABSTRACT/VIRTUAL/LEAF"
        eprintfn "  hybrid-verify        <child> <parent> — Verify child reconstructs parent's external contracts"
        eprintfn "  event-flow           <object> — Cross-event field define/use flow analysis"
        eprintfn "  plan-verify          <parent> <writes.txt> — Verify planned writes against parent contracts"
        1
