/// Layer 2: Query engine — typed analysis functions + text formatters.
///
/// Analysis functions consume a Graph (pre-built from ServerData) and
/// return typed result records. Formatters render these as text.
module GmlAnalyzer.Query

open System
open System.Collections.Generic
open GmlAnalyzer.Types
open GmlAnalyzer.Graph
open GmlAnalyzer.Select

open GmlAnalyzer.Fmt
open GmlAnalyzer.AccessView

// ═══════════════════════════════════════════════════════════════════
// 1. QUERY: field analysis for a named object
// ═══════════════════════════════════════════════════════════════════

/// Canonical declaration of a field + any subclass overrides.
type FieldEntry = {
    Name: string
    Canonical: FieldDecl
    /// Subclass overrides: (objectName, defaultValue).
    Overrides: (string * string) list
}

/// Run a field analysis query for a target object via Graph + Select + Compute.
/// maxDepth: how many ancestor levels to include fields from (0 = own only, Int32.MaxValue = all).
/// Returns (fields, internalRefs, externalRefs).
let analyzeFields (graph: Graph) (targetObject: string) (chain: string list) (lineageSet: Set<string>) (maxDepth: int)
    : FieldEntry list * Compute.ScopedAccess list * Compute.ScopedAccess list =
    let ancestorList = chain
    let ancestorSet = Set.ofList ancestorList
    let descSet = Set.difference lineageSet ancestorSet

    // Depth-limited ancestor set for field collection.
    let fieldAncestorList =
        if maxDepth >= ancestorList.Length - 1 then ancestorList
        else ancestorList |> List.take (maxDepth + 1)
    let fieldAncestorSet = Set.ofList fieldAncestorList

    // Create-chain scripts: BFS from Create/PreCreate events via Call edges.
    let createChainScripts =
        let seeds =
            fieldAncestorSet |> Seq.collect (fun objName ->
                Graph.objectEvents graph objName
                |> List.choose (fun ev ->
                    if ev.EventName.StartsWith("Create") || ev.EventName.StartsWith("PreCreate")
                    then Some ev.CodeEntryName else None))
        Graph.bfsReachable Call Fwd seeds graph

    // Fields: depth-limited ancestor chain + implicit from Create-chain.
    let chainIndex =
        ancestorList |> List.mapi (fun i n -> n, i) |> Map.ofList

    let canonicalByName =
        graph.FieldDecls
        |> List.filter (fun fd -> fieldAncestorSet.Contains fd.DeclaredIn)
        |> List.groupBy (fun fd -> fd.Name)
        |> List.map (fun (name, decls) ->
            let canonical =
                decls
                |> List.sortBy (fun d ->
                    let isCreate =
                        d.DeclaredEvent.StartsWith("Create")
                        || d.DeclaredEvent.StartsWith("PreCreate")
                    let createPriority = if isCreate then 0 else 1
                    createPriority, (chainIndex |> Map.tryFind d.DeclaredIn |> Option.defaultValue 999))
                |> List.head
            name, canonical)
        |> Map.ofList

    let overridesByName =
        graph.FieldDecls
        |> List.filter (fun fd ->
            not (fieldAncestorSet.Contains fd.DeclaredIn)
            && descSet.Contains fd.DeclaredIn
            && canonicalByName.ContainsKey fd.Name)
        |> List.groupBy (fun fd -> fd.Name)
        |> Map.ofList

    let implicitByName =
        let firstSeen = Dictionary<string, string>()
        for ce in graph.Entries.Values do
            if createChainScripts.Contains ce.Name then
                for va in ce.VarAccesses do
                    if va.IsWrite && va.Kind = Self && va.TargetObj.IsNone
                       && not (canonicalByName.ContainsKey va.Field)
                       && not (firstSeen.ContainsKey va.Field) then
                        firstSeen.[va.Field] <- ce.Name
        firstSeen
        |> Seq.map (fun kv ->
            let fieldName = kv.Key
            let entryName = kv.Value
            let declaredIn =
                if entryName.StartsWith("gml_GlobalScript_") then entryName.["gml_GlobalScript_".Length..]
                elif entryName.StartsWith("gml_Script_") then entryName.["gml_Script_".Length..]
                else entryName
            fieldName,
            { Name          = fieldName
              DeclaredIn    = declaredIn
              DeclaredEvent = ""
              DefaultValue  = ""
              InferredType  = TUnknown })
        |> Map.ofSeq

    let fieldEntries =
        [ yield!
            canonicalByName
            |> Map.toList
            |> List.map (fun (name, canonical) ->
                let overrides =
                    overridesByName
                    |> Map.tryFind name
                    |> Option.defaultValue []
                    |> List.map (fun fd -> fd.DeclaredIn, fd.DefaultValue)
                    |> List.sortBy fst
                { Name = name; Canonical = canonical; Overrides = overrides })
          yield!
            implicitByName
            |> Map.toList
            |> List.map (fun (name, decl) ->
                { Name = name; Canonical = decl; Overrides = [] }) ]
        |> List.sortBy (fun fe -> fe.Name)

    let targetFieldNames =
        Set.union
            (canonicalByName |> Map.toSeq |> Seq.map fst |> Set.ofSeq)
            (implicitByName  |> Map.toSeq |> Seq.map fst |> Set.ofSeq)

    // Collect refs via Select + Compute.
    let reachable   = Select.eval graph (Select.reachableScope targetObject)
    let selfContext = Select.eval graph (Select.selfContextScope targetObject)
    let internalAccesses, externalAccesses =
        Compute.collectScopedAccesses graph targetObject lineageSet reachable selfContext targetFieldNames.Contains

    (fieldEntries, internalAccesses, externalAccesses)


// ═══════════════════════════════════════════════════════════════════
// 2–3. (Callers / FieldWrites types removed — rendered directly by HtmlView)
// ═══════════════════════════════════════════════════════════════════

// ── formatFieldSummary / formatContracts removed — now renderFieldSummary / renderContracts in HtmlView ───


// ── formatFieldSummary / formatContracts / formatCallers / formatFieldWrites: all moved to HtmlView ───

// ═══════════════════════════════════════════════════════════════════
// 6. QUERY: access-view — unified lineage reference view
// ═══════════════════════════════════════════════════════════════════
//
// Replaces the former with-consumers, ancestor-dispatchers, and
// event-perform-cross commands.  All three were thin projections of
// the same AccessView.buildAccessView result.

/// Format the complete access view as readable text.
/// Groups accesses by mechanism: with(), DotAccess, EPO, AncestorCheck.
// ═══════════════════════════════════════════════════════════════════
// 10. (GlobalAccess types + formatGlobalAccesses removed — now in HtmlView)
// ═══════════════════════════════════════════════════════════════════


// ═══════════════════════════════════════════════════════════════════
// 5. QUERY: reachable-files (E3)
// ═══════════════════════════════════════════════════════════════════

// ── reachable-files via Graph edges ──

/// Compute reachable files using Graph edges.
let analyzeReachableFiles (graph: Graph) (objNames: string list) =
    // Focused lineage: target objects + their ancestors (excludes descendants)
    let focusedLineage =
        objNames
        |> List.collect (fun objName -> Graph.ancestorChain graph objName)
        |> Set.ofList

    // Sort lineage objects by data.win index to match V1's ObjectCodeMaps iteration order
    let sortedLineage =
        focusedLineage
        |> Seq.choose (fun name ->
            graph.Objects.TryFind name |> Option.map (fun o -> o.Index, name))
        |> Seq.sortBy fst
        |> Seq.map snd
        |> Seq.toList

    // Replicate findReachable using Graph edges
    let result  = Dictionary<string, ReachReason>()
    let chainOf = Dictionary<string, string list>()

    // Phase 1: Direct — entries owned by lineage members (index order)
    for objName in sortedLineage do
        for entryName in Graph.neighbors Owner Fwd objName graph do
            if result.TryAdd(entryName, Direct) then
                chainOf.[entryName] <- []

    // Phase 2: ViaWith — entries that with() into lineage members
    for objName in focusedLineage do
        for entryName in Graph.neighbors With Rev objName graph do
            if not (result.ContainsKey entryName) then
                result.TryAdd(entryName, ViaWith objName) |> ignore
                chainOf.[entryName] <- []

    // Phase 3: ViaEPO — event_perform_object targeting lineage members
    for objName in focusedLineage do
        for entryName in Graph.neighbors EPO Rev objName graph do
            if not (result.ContainsKey entryName) then
                result.TryAdd(entryName, ViaEPO objName) |> ignore
                chainOf.[entryName] <- []

    // Phase 4: BFS via Call edges
    let bfsQueue = Queue<string>()
    for kv in result do bfsQueue.Enqueue(kv.Key)

    while bfsQueue.Count > 0 do
        let current = bfsQueue.Dequeue()
        let currentChain = chainOf.[current]
        for callee in Graph.neighbors Call Fwd current graph do
            if graph.Entries.ContainsKey callee && not (result.ContainsKey callee) then
                let chain = current :: currentChain
                result.[callee] <- ViaCall chain
                chainOf.[callee] <- chain
                bfsQueue.Enqueue(callee)

    // Build result entries
    let mkEntry (entryName: string) (reason: ReachReason) =
        let owner, eventName = Graph.resolveEntryInfo graph entryName
        let lineCount =
            match graph.Entries.TryFind entryName with
            | Some ce ->
                if ce.VarAccesses.IsEmpty then 1
                else ce.VarAccesses |> List.map (fun va -> va.SourceLine) |> List.max
            | None -> 0
        let calledFrom =
            match reason with
            | ViaCall chain -> chain |> List.tryHead |> Option.map fmtEntry
            | _ -> None
        {| Entry = entryName; Owner = owner; Event = eventName
           Reason = reason; Lines = lineCount; CalledFrom = calledFrom |}

    let direct = ResizeArray<_>()
    let called = ResizeArray<_>()
    let external_ = ResizeArray<_>()

    for kv in result do
        let entry = mkEntry kv.Key kv.Value
        match kv.Value with
        | Direct -> direct.Add(entry)
        | ViaCall _ -> called.Add(entry)
        | ViaWith _ | ViaEPO _ -> external_.Add(entry)

    {| TargetObjects = objNames
       Direct = direct |> Seq.toList |> List.sortBy (fun e -> e.Owner, e.Event)
       CalledScripts = called |> Seq.toList |> List.sortBy (fun e -> e.Entry)
       ExternalActors = external_ |> Seq.toList |> List.sortBy (fun e -> e.Entry) |}


// ═══════════════════════════════════════════════════════════════════
// 6. QUERY: data-sources (E6)
// ═══════════════════════════════════════════════════════════════════

// ── data-sources via Graph edges ──

/// Analyze data sources using Graph edges.
let analyzeDataSources (graph: Graph) (entryName: string) =
    let resolvedName =
        Graph.resolveCallee graph.Entries entryName
        |> Option.defaultValue entryName

    let visited = HashSet<string>()
    let queue = Queue<string>()
    if visited.Add(resolvedName) then queue.Enqueue(resolvedName)

    let globalReads = ResizeArray<string * string * bool>()
    let selfWrites = ResizeArray<string * string option * string>()
    let ancestorGuards = ResizeArray<string>()

    while queue.Count > 0 do
        let cur = queue.Dequeue()
        let isDirect = (cur = resolvedName)
        match graph.Entries.TryFind cur with
        | None -> ()
        | Some ce ->
            for va in ce.VarAccesses do
                if not va.IsWrite && va.Kind = Global then
                    globalReads.Add(va.Field, cur, isDirect)
                elif va.IsWrite && va.Kind = Self && va.TargetObj.IsNone then
                    selfWrites.Add(va.Field, va.DsMapKey, cur)
            for guard in ce.AncestorChecks do
                if not (ancestorGuards.Contains guard) then
                    ancestorGuards.Add(guard)
        // BFS via BareCall edges (self-context-preserving chains only)
        for callee in Graph.neighbors BareCall Fwd cur graph do
            if graph.Entries.ContainsKey callee && visited.Add(callee) then
                queue.Enqueue(callee)

    {| TargetEntry = resolvedName
       GlobalReads =
        globalReads |> Seq.toList
        |> List.distinctBy (fun (f, ce, _) -> f, ce)
        |> List.sortBy (fun (f, _, _) -> f)
       SelfWrites =
        selfWrites |> Seq.toList
        |> List.distinctBy (fun (f, k, ce) -> f, k, ce)
        |> List.sortBy (fun (f, _, _) -> f)
       AncestorGuards = ancestorGuards |> Seq.toList |> List.sort |}
