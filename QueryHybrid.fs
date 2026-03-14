/// Hybrid item verification queries — specialized analysis for objects that
/// reconstruct partial parent behavior across an inheritance chain.
///
/// Three queries:
///   1. hybrid-verify  — cross-validate child writes vs parent external contracts
///   2. (integrated)   — EPO prerequisite field expansion
///   3. event-flow     — cross-event define/use matrix
module GmlAnalyzer.QueryHybrid

open System.Collections.Generic
open Underanalyzer.Decompiler.AST
open GmlAnalyzer.Types
open GmlAnalyzer.AstCompare
open GmlAnalyzer.Fmt
open GmlAnalyzer.Graph

let private qualifyField field dsMapKey = QualifiedField.fmt (QualifiedField.ofAccess field dsMapKey)

/// Extract specific keys (not wildcard) for a handle field from a collection of qualified field strings.
let private extractKeysFor (handleField: string) (qfs: string seq) =
    qfs |> Seq.choose (fun s ->
        match QualifiedField.parse s with
        | Keyed(f, k) when f = handleField -> Some k
        | _ -> None)
open GmlAnalyzer.Query
open GmlAnalyzer.QueryEvents
open GmlAnalyzer.Select


// ═══════════════════════════════════════════════════════════════════
// 1. TYPES
// ═══════════════════════════════════════════════════════════════════

// ── hybrid-verify ────────────────────────────────────────────────

/// A field that external code reads from the parent but the child never writes.
type MissingField = {
    /// Field name (or "field[\"key\"]" for ds_map keys).
    QualifiedField: string
    /// Number of distinct external consumers that read this field on the parent.
    ConsumerCount: int
    /// Sample consumers (up to 5) for context.
    SampleConsumers: string list
    /// Which event(s) in the parent write this field.
    ParentWriteEvents: string list
    /// True when the parent itself never writes this field (external initialization only).
    /// These are NOT the child's responsibility to reconstruct.
    IsExternalOnly: bool
}

/// A field that the child writes but no external code reads from the parent.
type ExtraField = {
    QualifiedField: string
    /// Which event(s) in the child write this field.
    ChildWriteEvents: string list
}

// ── write-fidelity ───────────────────────────────────────────

/// Detailed write record for side-by-side fidelity comparison.
type WriteDetail = {
    QualifiedField: string
    EventName: string
    WrittenExpr: string option
    /// AST node of the assigned value (for AST-level comparison).
    WrittenAst: IExpressionNode option
    CodeEntryName: string
    /// True when the write happens inside a transitively-called script.
    ViaScript: bool
    /// If the write is conditional, the innermost if-condition.
    ConditionContext: string option
    /// 1-based line number in the decompiled GML source. 0 if unknown.
    SourceLine: int
}

/// How closely a child's write matches the parent's for the same field.
type FidelityLevel =
    /// At least one (event, expression) pair is identical.
    | Match
    /// Events overlap but every expression differs.
    | ExprDiffers
    /// Expressions match but written in different events (timing shift).
    | EventDiffers
    /// Both events and expressions differ.
    | FullDiverge

/// Per-field fidelity comparison between child and parent writes.
type WriteFidelityEntry = {
    QualifiedField: string
    ParentWrites: WriteDetail list
    ChildWrites: WriteDetail list
    Fidelity: FidelityLevel
}

// ── ds_map traversal ───────────────────────────────────────────

/// A ds_map field that external code traverses (reads all keys via
/// ds_map_find_first/next or ds_map_copy), meaning the child must
/// populate ALL keys the parent would have written.
type DsMapTraversal = {
    /// The handle field name (e.g. "data").
    HandleField: string
    /// External consumers that traverse this map (entry names).
    TraversalConsumers: string list
    /// All specific keys the parent writes to this map.
    ParentKeys: string list
    /// Keys the child is missing (subset of ParentKeys).
    MissingKeys: string list
}

/// A field required by an event_perform_object call — the called event's code
/// reads this field via Self, so the caller must have it set before the EPO.
type EpoPrerequisite = {
    /// The EPO call site description.
    EpoTarget: string
    EpoEventType: string
    EpoEventSubtype: string
    /// Code entry containing the EPO call.
    CallerEntry: string
    /// Fields read (Self) in the called event's code.
    RequiredFields: string list
    /// Fields the child has NOT written (subset of RequiredFields).
    MissingFields: string list
}

// ═══════════════════════════════════════════════════════════════════
// 2. HELPERS
// ═══════════════════════════════════════════════════════════════════

/// Classify how closely a child's writes match the parent's for the same field.
/// Prefers AST structural comparison (via AstCompare); falls back to string
/// comparison when AST is unavailable.
let private classifyFidelity
    (parentWrites: WriteDetail list)
    (childWrites: WriteDetail list)
    : FidelityLevel =
    // Phase 1: AST-level comparison — check if any (event, AST) pair matches
    let hasAstMatch =
        parentWrites |> List.exists (fun pw ->
            pw.WrittenAst.IsSome &&
            childWrites |> List.exists (fun cw ->
                cw.WrittenAst.IsSome
                && pw.EventName = cw.EventName
                && astEqual pw.WrittenAst.Value cw.WrittenAst.Value))
    if hasAstMatch then Match
    else
    // Phase 2: string fallback for entries without AST
    let normExpr (e: string option) =
        match e with
        | Some s when s.StartsWith("via ") -> Some (s.Substring(4))
        | other -> other
    let parentPairs =
        parentWrites |> List.map (fun w -> w.EventName, normExpr w.WrittenExpr) |> Set.ofList
    let childPairs =
        childWrites |> List.map (fun w -> w.EventName, normExpr w.WrittenExpr) |> Set.ofList
    if Set.intersect parentPairs childPairs |> Set.isEmpty |> not then
        Match
    else
        let parentEvents = parentWrites |> List.map (fun w -> w.EventName) |> Set.ofList
        let childEvents  = childWrites  |> List.map (fun w -> w.EventName) |> Set.ofList
        let parentExprs  = parentWrites |> List.choose (fun w -> normExpr w.WrittenExpr) |> Set.ofList
        let childExprs   = childWrites  |> List.choose (fun w -> normExpr w.WrittenExpr) |> Set.ofList
        let eventsOverlap = Set.intersect parentEvents childEvents |> Set.isEmpty |> not
        let exprsOverlap  = Set.intersect parentExprs  childExprs  |> Set.isEmpty |> not
        match eventsOverlap, exprsOverlap with
        | true,  false -> ExprDiffers
        | false, true  -> EventDiffers
        | _            -> FullDiverge


// ═══════════════════════════════════════════════════════════════════
// 4. QUERY: event-flow
// ═══════════════════════════════════════════════════════════════════

/// Canonical event execution order for GML objects.
/// Create → PreCreate → Alarm → Step → Other → Draw → Destroy → CleanUp
let private eventOrder (eventName: string) =
    let parts = eventName.Split('_')
    let typePriority =
        match parts.[0] with
        | "PreCreate" -> 0
        | "Create"    -> 1
        | "Alarm"     -> 2
        | "Step"      -> 3
        | "Other"     -> 4
        | "Draw"      -> 5
        | "Mouse"     -> 6
        | "Keyboard"  -> 7
        | "KeyPress"  -> 8
        | "KeyRelease"-> 9
        | "Destroy"   -> 10
        | "CleanUp"   -> 11
        | _           -> 12
    let subPriority =
        if parts.Length >= 2 then
            match System.Int32.TryParse(parts.[parts.Length - 1]) with
            | true, n -> n
            | _ -> 0
        else 0
    (typePriority, subPriority)


// ═══════════════════════════════════════════════════════════════════
// ═══════════════════════════════════════════════════════════════════
// E4: simulate-inherit
// ═══════════════════════════════════════════════════════════════════

/// A single field that the child layer shadows (overwrites) from a parent layer.
type ShadowedField = {
    QualifiedField: string
    ParentExpr: string option
    ParentLine: int
    ParentObj: string
    ChildExpr: string option
    ChildLine: int
    ChildObj: string
}

/// A behavior (script call or event dispatch) lost by an OVR event.
type LostBehavior = {
    Description: string
    Kind: string   // "script_call" | "event_dispatch"
}

/// A field that may need to be restored by a child of this object.
type RestoreField = {
    QualifiedField: string
    Reason: string
    SuggestedExpr: string option
}

/// One layer in the event_inherited chain simulation.
type SimLayer = {
    ObjectName: string
    Kind: EventLayerKind
    WriteCount: int
    ShadowedFromPrior: ShadowedField list
    NewFieldCount: int
    ScriptCalls: string list
    EventDispatches: string list
}

/// Simulation result for a single event across the ancestor chain.
type InheritSimulation = {
    EventName: string
    Kind: EventLayerKind
    Layers: SimLayer list
    RestoreAdvice: RestoreField list
    LostBehaviors: LostBehavior list
}


// ═══════════════════════════════════════════════════════════════════
// IMPLEMENTATIONS — Graph + Select algebra
// ═══════════════════════════════════════════════════════════════════

// ── Helpers ───────────────────────────────────────────────────

/// Get all Self writes from an object's events (field + dsMapKey → event names).
/// Follows script call chains from ALL events via Call edges.
let private collectObjectWrites (graph: Graph) (objName: string) =
    let writes = Dictionary<string, ResizeArray<string>>()
    let addWrite (qf: string) (evName: string) =
        match writes.TryGetValue qf with
        | true, lst ->
            if not (lst.Contains evName) then lst.Add(evName)
        | _ ->
            writes.[qf] <- ResizeArray<string>([evName])
    for ev in Graph.objectEvents graph objName do
        // Direct writes in the event code entry
        match graph.Entries.TryFind ev.CodeEntryName with
        | None -> ()
        | Some ce ->
            for va in ce.VarAccesses do
                if va.IsWrite && va.Kind = Self then
                    addWrite (qualifyField va.Field va.DsMapKey) ev.EventName
        // Transitively called scripts from this event
        for cur in Graph.bfsReachable Call Fwd [ev.CodeEntryName] graph do
            if cur <> ev.CodeEntryName then
                match graph.Entries.TryFind cur with
                | None -> ()
                | Some sce ->
                    for va in sce.VarAccesses do
                        if va.IsWrite && va.Kind = Self && va.TargetObj.IsNone then
                            addWrite (qualifyField va.Field va.DsMapKey) ev.EventName
    writes

/// Collect external reads on a target object (qualified field → consumer entries).
let private collectExternalReads (graph: Graph) (targetObj: string) =
    let chain = Graph.ancestorChain graph targetObj
    let lineage = Select.eval graph (Select.lineage targetObj)
    let _, _, extRefs = analyzeFields graph targetObj chain lineage System.Int32.MaxValue
    let reads = Dictionary<string, ResizeArray<string>>()
    for ref_ in extRefs do
        if not ref_.Va.IsWrite then
            let qf = qualifyField ref_.Va.Field ref_.Va.DsMapKey
            match reads.TryGetValue qf with
            | true, lst ->
                if not (lst.Contains ref_.EntryName) then
                    lst.Add(ref_.EntryName)
            | _ ->
                let lst = ResizeArray<string>()
                lst.Add(ref_.EntryName)
                reads.[qf] <- lst
    reads

/// Collect detailed write records from an object, traversing events
/// and their transitively-called scripts via BareCall edges.
/// Uses selfContextScope to bound BFS: only scripts whose self-context
/// is the target object's lineage are included.
let private collectObjectWriteDetails (graph: Graph) (objName: string) =
    let selfContext = eval graph (selfContextScope objName)
    let details = ResizeArray<WriteDetail>()
    for ev in Graph.objectEvents graph objName do
        match graph.Entries.TryFind ev.CodeEntryName with
        | None -> ()
        | Some ce ->
            for va in ce.VarAccesses do
                if va.IsWrite && va.Kind = Self then
                    details.Add({
                        QualifiedField = qualifyField va.Field va.DsMapKey
                        EventName = ev.EventName
                        WrittenExpr = va.WrittenExpr
                        WrittenAst = va.WrittenAst
                        CodeEntryName = ev.CodeEntryName
                        ViaScript = false
                        ConditionContext = va.ConditionContext
                        SourceLine = va.SourceLine
                    })
        // Transitively called scripts, bounded by selfContext
        for cur in Graph.bfsReachable BareCall Fwd [ev.CodeEntryName] graph do
            if cur <> ev.CodeEntryName && selfContext.Contains cur then
                match graph.Entries.TryFind cur with
                | None -> ()
                | Some sce ->
                    for va in sce.VarAccesses do
                        if va.IsWrite && va.Kind = Self && va.TargetObj.IsNone then
                            details.Add({
                                QualifiedField = qualifyField va.Field va.DsMapKey
                                EventName = ev.EventName
                                WrittenExpr = va.WrittenExpr
                                WrittenAst = va.WrittenAst
                                CodeEntryName = cur
                                ViaScript = true
                                ConditionContext = va.ConditionContext
                                SourceLine = va.SourceLine
                            })
    details

/// Resolve Self reads from a code entry denoted by an EPO target.
let private getEpoEventSelfReads
    (graph: Graph)
    (targetObj: string)
    (eventType: string)
    (eventSubtype: string)
    : string list =
    let matchingEntries =
        Graph.objectEvents graph targetObj
        |> List.filter (fun ev ->
            let evCandidates = EventAlgebra.matchCandidates ev.EventName
            evCandidates |> List.exists (fun (t, s) ->
                (t = eventType || "ev_" + t = eventType) &&
                (s = eventSubtype || "ev_user" + s = eventSubtype))
            ||
            (let parts = ev.EventName.Split('_')
             parts.Length >= 2 &&
             parts.[parts.Length - 1] = eventSubtype &&
             (EventAlgebra.eventTypeNames
              |> Array.tryFindIndex (fun n -> n = parts.[0])
              |> Option.map string
              |> Option.defaultValue "" = eventType)))
    matchingEntries
        |> List.collect (fun ev ->
            let allEntries = Graph.bfsReachable Call Fwd [ev.CodeEntryName] graph
            allEntries
            |> Seq.collect (fun entryName ->
                    match graph.Entries.TryFind entryName with
                    | None -> []
                    | Some entry ->
                        entry.VarAccesses
                        |> List.filter (fun va ->
                            not va.IsWrite && va.Kind = Self && va.TargetObj.IsNone
                            && not (isBuiltinVar va.Field))
                        |> List.map (fun va -> qualifyField va.Field va.DsMapKey))
                |> Seq.toList)
        |> List.distinct

/// Determine topological ordering of code entries within an event.
let private buildCallOrder (graph: Graph) (eventCodeEntry: string) : Map<string, int> =
    let order = Dictionary<string, int>()
    let visited = HashSet<string>()
    let queue = Queue<string>()
    let mutable idx = 0
    if visited.Add(eventCodeEntry) then
        order.[eventCodeEntry] <- idx
        idx <- idx + 1
        queue.Enqueue(eventCodeEntry)
    while queue.Count > 0 do
        let cur = queue.Dequeue()
        for callee in Graph.neighbors Call Fwd cur graph do
            if visited.Add(callee) then
                order.[callee] <- idx
                idx <- idx + 1
                queue.Enqueue(callee)
    order |> Seq.map (fun kv -> kv.Key, kv.Value) |> Map.ofSeq

// ── Queries ───────────────────────────────────────────────────

/// Analyze cross-event field define/use flow for an object.
let analyzeEventFlow (graph: Graph) (targetObj: string) (chain: string list) =

    // Collect events from the effective events (includes inherited chain)
    let events, _ = analyzeEffectiveEvents graph targetObj chain

    let entries = ResizeArray<_>()

    for ev in events do
        let ownLayer =
            ev.Layers |> List.tryFind (fun l -> l.ObjectName = targetObj)
        let entryName =
            match ownLayer with
            | Some l -> l.CodeEntryName
            | None ->
                match ev.Layers with
                | l :: _ -> l.CodeEntryName
                | [] -> ""

        if entryName <> "" then
            // BFS from this event into called scripts
            let allEntries = Graph.bfsReachable Call Fwd [entryName] graph

            let defines = ResizeArray<_>()
            let uses = ResizeArray<_>()

            for entry in allEntries do
                match graph.Entries.TryFind entry with
                | None -> ()
                | Some ce ->
                    for va in ce.VarAccesses do
                        if va.Kind = Self && va.TargetObj.IsNone
                           && not (isBuiltinVar va.Field) then
                            if va.IsWrite then
                                defines.Add({|
                                    FieldName = va.Field
                                    DsMapKey = va.DsMapKey
                                    WrittenExpr = va.WrittenExpr
                                    SourceLine = va.SourceLine
                                    CodeEntryName = entry
                                |})
                            else
                                uses.Add({|
                                    FieldName = va.Field
                                    DsMapKey = va.DsMapKey
                                    ReadContext = va.ReadContext
                                    SourceLine = va.SourceLine
                                    CodeEntryName = entry
                                |})

            entries.Add({|
                EventName = ev.EventName
                Defines =
                    defines |> Seq.toList
                    |> List.distinctBy (fun d -> d.FieldName, d.DsMapKey)
                Uses =
                    uses |> Seq.toList
                    |> List.distinctBy (fun u -> u.FieldName, u.DsMapKey)
            |})

    // Sort by event execution order
    let sortedEntries =
        entries
        |> Seq.toList
        |> List.sortBy (fun e -> eventOrder e.EventName)

    // Build define map: qualified field → first event that writes it
    let defineMap = Dictionary<string, string>()
    for entry in sortedEntries do
        for d in entry.Defines do
            let qf = qualifyField d.FieldName d.DsMapKey
            if not (defineMap.ContainsKey qf) then
                defineMap.[qf] <- entry.EventName

    // Build dependencies + unresolved
    let deps = ResizeArray<_>()
    let unresolved = HashSet<string>()

    for entry in sortedEntries do
        for u in entry.Uses do
            let qf = qualifyField u.FieldName u.DsMapKey
            match defineMap.TryGetValue qf with
            | true, producerEvent ->
                if producerEvent <> entry.EventName then
                    deps.Add({|
                        ConsumerEvent = entry.EventName
                        ProducerEvent = producerEvent
                        QualifiedField = qf
                    |})
            | _ ->
                match defineMap.TryGetValue u.FieldName with
                | true, producerEvent ->
                    if producerEvent <> entry.EventName then
                        deps.Add({|
                            ConsumerEvent = entry.EventName
                            ProducerEvent = producerEvent
                            QualifiedField = qf
                        |})
                | _ ->
                    unresolved.Add(qf) |> ignore

    sortedEntries,
    (deps |> Seq.toList
     |> List.distinctBy (fun d -> d.ConsumerEvent, d.QualifiedField)
     |> List.sortBy (fun d -> eventOrder d.ConsumerEvent, d.QualifiedField)),
    (unresolved |> Seq.toList |> List.sort)

/// Analyze field conflicts — fields written by 2+ distinct scripts in the same event.
let analyzeFieldConflicts (graph: Graph) (objName: string) (eventFilter: string option) =
    let details = collectObjectWriteDetails graph objName
    let filtered =
        match eventFilter with
        | Some ev -> details |> Seq.filter (fun d -> d.EventName = ev) |> Seq.toList
        | None -> details |> Seq.toList

    let conflicts =
        filtered
        |> List.groupBy (fun d -> d.EventName, d.QualifiedField)
        |> List.choose (fun ((ev, qf), writes) ->
            let distinctScripts = writes |> List.map (fun w -> w.CodeEntryName) |> List.distinct
            if distinctScripts.Length >= 2 then
                let eventRootEntry =
                    Graph.objectEvents graph objName
                    |> List.tryFind (fun e -> e.EventName = ev)
                    |> Option.map (fun e -> e.CodeEntryName)
                let callOrder =
                    match eventRootEntry with
                    | Some root -> buildCallOrder graph root
                    | None -> Map.empty
                let maxOrder = distinctScripts |> List.map (fun s -> callOrder |> Map.tryFind s |> Option.defaultValue 0) |> List.max
                let writers =
                    writes
                    |> List.map (fun w -> w.CodeEntryName, w)
                    |> List.distinctBy (fun (ce, _) -> ce)
                    |> List.sortBy (fun (ce, _) -> callOrder |> Map.tryFind ce |> Option.defaultValue 0)
                    |> List.map (fun (ce, w) ->
                        let ord = callOrder |> Map.tryFind ce |> Option.defaultValue 0
                        {| Script = ce; Expr = w.WrittenExpr; Line = w.SourceLine; IsWinner = (ord = maxOrder) |})
                Some {| QualifiedField = qf; EventName = ev; Writers = writers |}
            else None)
        |> List.sortBy (fun c -> c.EventName, c.QualifiedField)

    conflicts

// ── Shared pipeline helpers (used by both analyzeHybridVerify and analyzePlanVerify) ───────

/// Collect writes for `obj` and all ancestors in `chain`, merging into one map.
let private collectObjectWritesWithChain (graph: Graph) (obj: string) (chain: string list) =
    let writes = collectObjectWrites graph obj
    for ancestor in chain do
        if ancestor <> obj then
            let w = collectObjectWrites graph ancestor
            for kv in w do
                if not (writes.ContainsKey kv.Key) then
                    writes.[kv.Key] <- kv.Value
    writes

/// Compute missing fields: fields in `parentReadSet` not covered by `writeSet`.
let private computeMissingFields
    (parentReadSet: Set<string>)
    (writeSet: Set<string>)
    (parentReads: Dictionary<string, ResizeArray<string>>)
    (parentWrites: Dictionary<string, ResizeArray<string>>)
    : MissingField list =
    Set.difference parentReadSet writeSet
    |> Set.toList
    |> List.map (fun qf ->
        let consumers =
            match parentReads.TryGetValue qf with
            | true, lst -> lst |> Seq.toList
            | _ -> []
        let parentEvents =
            match parentWrites.TryGetValue qf with
            | true, lst -> lst |> Seq.toList |> List.distinct
            | _ -> []
        { QualifiedField = qf
          ConsumerCount = consumers.Length
          SampleConsumers = consumers |> List.truncate 5 |> List.map fmtEntry
          ParentWriteEvents = parentEvents
          IsExternalOnly = parentEvents.IsEmpty })
    |> List.sortBy (fun m -> m.IsExternalOnly, -m.ConsumerCount)

/// Compute extra fields: fields in `writeSet` not read by `parentReadSet`.
let private computeExtraFields
    (writeSet: Set<string>)
    (parentReadSet: Set<string>)
    (getEvents: string -> string list)
    : ExtraField list =
    Set.difference writeSet parentReadSet
    |> Set.toList
    |> List.map (fun qf -> { QualifiedField = qf; ChildWriteEvents = getEvents qf })
    |> List.sortBy (fun e -> e.QualifiedField)

/// Compute ds_map traversal gaps: wildcard reads in parent that missing keys in `writeSet`.
let private computeDsMapTraversals
    (graph: Graph)
    (parentObj: string)
    (parentWrites: Dictionary<string, ResizeArray<string>>)
    (writeSet: Set<string>)
    : DsMapTraversal list =
    let wildcardReads = Dictionary<string, ResizeArray<string>>()
    let parentChain_ = Graph.ancestorChain graph parentObj
    let parentLineage_ = Select.eval graph (Select.lineage parentObj)
    let _, _, parentExtRefs_ = analyzeFields graph parentObj parentChain_ parentLineage_ System.Int32.MaxValue
    for ref_ in parentExtRefs_ do
        if not ref_.Va.IsWrite && ref_.Va.DsMapKey = Some "*" then
            match wildcardReads.TryGetValue ref_.Va.Field with
            | true, lst ->
                if not (lst.Contains ref_.EntryName) then lst.Add(ref_.EntryName)
            | _ ->
                let lst = ResizeArray<string>()
                lst.Add(ref_.EntryName)
                wildcardReads.[ref_.Va.Field] <- lst
    wildcardReads
    |> Seq.toList
    |> List.map (fun kv ->
        let handleField = kv.Key
        let consumers = kv.Value |> Seq.toList |> List.map fmtEntry
        let parentKeys =
            extractKeysFor handleField parentWrites.Keys
            |> Seq.toList |> List.distinct |> List.sort
        let childKeys =
            extractKeysFor handleField writeSet |> Set.ofSeq
        let missingKeys =
            parentKeys |> List.filter (fun k -> not (childKeys.Contains k))
        { HandleField = handleField
          TraversalConsumers = consumers
          ParentKeys = parentKeys
          MissingKeys = missingKeys })
    |> List.sortByDescending (fun t -> t.MissingKeys.Length)

/// Verify that a child object's field writes satisfy the external read
/// contracts of a parent object it partially reconstructs.
let analyzeHybridVerify
    (graph: Graph)
    (childObj: string)
    (parentObj: string)
    =

    let childChain = Graph.ancestorChain graph childObj
    let parentChain = Graph.ancestorChain graph parentObj

    // 1. Collect child writes (all events)
    let childWrites = collectObjectWritesWithChain graph childObj childChain
    let childWriteSet = childWrites.Keys |> Set.ofSeq

    // 2. Collect parent external reads
    let parentReads = collectExternalReads graph parentObj
    let parentReadSet = parentReads.Keys |> Set.ofSeq

    // 3. Collect parent writes (for provenance)
    let parentWrites = collectObjectWritesWithChain graph parentObj parentChain

    // 4. Missing fields
    let missingFields = computeMissingFields parentReadSet childWriteSet parentReads parentWrites

    // 5. Extra fields
    let extraFields =
        computeExtraFields childWriteSet parentReadSet (fun qf ->
            match childWrites.TryGetValue qf with
            | true, lst -> lst |> Seq.toList |> List.distinct
            | _ -> [])

    // 6. EPO prerequisite analysis
    let epoPrereqs =
        Graph.objectEvents graph childObj
        |> List.collect (fun ev ->
            match graph.Entries.TryFind ev.CodeEntryName with
            | None -> []
            | Some ce ->
                ce.EventPerformObjects
                |> List.map (fun epo ->
                    let selfReads =
                        getEpoEventSelfReads graph epo.ObjectName epo.EventType epo.EventSubtype
                    let missing =
                        selfReads
                        |> List.filter (fun f -> not (childWriteSet.Contains f))
                    { EpoTarget = epo.ObjectName
                      EpoEventType = epo.EventType
                      EpoEventSubtype = epo.EventSubtype
                      CallerEntry = ev.CodeEntryName
                      RequiredFields = selfReads
                      MissingFields = missing })
                |> List.filter (fun p -> not p.RequiredFields.IsEmpty))

    // 7. Write-fidelity analysis
    let overlappingFields = Set.intersect childWriteSet (parentWrites.Keys |> Set.ofSeq)
    let parentWriteDetails = collectObjectWriteDetails graph parentObj
    for ancestor in parentChain do
        if ancestor <> parentObj then
            parentWriteDetails.AddRange(collectObjectWriteDetails graph ancestor)
    let childWriteDetails = collectObjectWriteDetails graph childObj
    for ancestor in childChain do
        if ancestor <> childObj then
            childWriteDetails.AddRange(collectObjectWriteDetails graph ancestor)
    let writeFidelity =
        overlappingFields
        |> Set.toList
        |> List.map (fun qf ->
            let pWrites =
                parentWriteDetails
                |> Seq.filter (fun w -> w.QualifiedField = qf)
                |> Seq.toList
                |> List.distinctBy (fun w -> w.EventName, w.WrittenExpr)
            let cWrites =
                childWriteDetails
                |> Seq.filter (fun w -> w.QualifiedField = qf)
                |> Seq.toList
                |> List.distinctBy (fun w -> w.EventName, w.WrittenExpr)
            { QualifiedField = qf
              ParentWrites = pWrites
              ChildWrites = cWrites
              Fidelity = classifyFidelity pWrites cWrites })
        |> List.sortBy (fun e ->
            match e.Fidelity with
            | FullDiverge  -> 0
            | ExprDiffers  -> 1
            | EventDiffers -> 2
            | Match        -> 3
            , e.QualifiedField)

    // 8. ds_map traversal analysis
    let dsMapTraversals = computeDsMapTraversals graph parentObj parentWrites childWriteSet

    // 9. Coverage ratio
    let covered = Set.intersect childWriteSet parentReadSet
    let coverageRatio =
        if parentReadSet.IsEmpty then 1.0
        else float covered.Count / float parentReadSet.Count

    {| MissingFields = missingFields
       ExtraFields = extraFields
       EpoPrerequisites = epoPrereqs
       WriteFidelity = writeFidelity
       DsMapTraversals = dsMapTraversals
       ParentExternalReadCount = parentReadSet.Count
       ChildWriteCount = childWriteSet.Count
       CoverageRatio = coverageRatio |}

/// Verify planned writes against parent contracts.
let analyzePlanVerify
    (graph: Graph)
    (parentObj: string)
    (plannedWriteLines: string list)
    =

    let parentChain = Graph.ancestorChain graph parentObj

    // Parse planned writes
    let parseLine (line: string) : (string option * string) option =
        let trimmed = line.Trim()
        if trimmed = "" || trimmed.StartsWith("#") then None
        else
            let colonIdx = trimmed.IndexOf(':')
            if colonIdx > 0 && not (trimmed.[colonIdx - 1] = '"') then
                let beforeColon = trimmed.[..colonIdx - 1]
                if System.Char.IsUpper(beforeColon.[0]) then
                    Some (Some beforeColon, trimmed.[colonIdx + 1..])
                else
                    Some (None, trimmed)
            else
                Some (None, trimmed)

    let parsedWrites =
        plannedWriteLines
        |> List.choose parseLine

    let plannedWriteSet =
        parsedWrites |> List.map snd |> Set.ofList

    let plannedWritesByField = Dictionary<string, ResizeArray<string>>()
    for (evOpt, field) in parsedWrites do
        let ev = evOpt |> Option.defaultValue "(unspecified)"
        match plannedWritesByField.TryGetValue field with
        | true, lst -> if not (lst.Contains ev) then lst.Add(ev)
        | _ ->
            let lst = ResizeArray<string>()
            lst.Add(ev)
            plannedWritesByField.[field] <- lst

    // Parent external reads
    let parentReads = collectExternalReads graph parentObj
    let parentReadSet = parentReads.Keys |> Set.ofSeq

    // Parent writes (for provenance)
    let parentWrites = collectObjectWritesWithChain graph parentObj parentChain

    // Missing fields
    let missingFields = computeMissingFields parentReadSet plannedWriteSet parentReads parentWrites

    // Extra fields
    let extraFields =
        computeExtraFields plannedWriteSet parentReadSet (fun qf ->
            match plannedWritesByField.TryGetValue qf with
            | true, lst -> lst |> Seq.toList |> List.distinct
            | _ -> [])

    // ds_map traversal analysis
    let dsMapTraversals = computeDsMapTraversals graph parentObj parentWrites plannedWriteSet

    // Coverage
    let covered = Set.intersect plannedWriteSet parentReadSet
    let coverageRatio =
        if parentReadSet.IsEmpty then 1.0
        else float covered.Count / float parentReadSet.Count

    {| MissingFields = missingFields
       ExtraFields = extraFields
       EpoPrerequisites = []
       WriteFidelity = []
       DsMapTraversals = dsMapTraversals
       ParentExternalReadCount = parentReadSet.Count
       ChildWriteCount = plannedWriteSet.Count
       CoverageRatio = coverageRatio |}

/// Simulate what inheriting from `parentObj` would look like for each event.
let analyzeSimulateInherit (graph: Graph) (parentObj: string) (eventFilter: string option) : InheritSimulation list =
    let chain = Graph.ancestorChain graph parentObj
    let events, _ = analyzeEffectiveEvents graph parentObj chain

    let targetEvents =
        match eventFilter with
        | Some ev -> events |> List.filter (fun e -> e.EventName = ev)
        | None -> events

    let simulations =
        targetEvents
        |> List.map (fun ev ->
            let parentLayerOpt = ev.Layers |> List.tryFind (fun l -> l.ObjectName = parentObj)
            let kind = parentLayerOpt |> Option.map (fun l -> l.Kind) |> Option.defaultValue Defined

            let layers =
                ev.Layers
                |> List.map (fun layer ->
                    let details = collectObjectWriteDetails graph layer.ObjectName
                    let evDetails = details |> Seq.filter (fun d -> d.EventName = ev.EventName) |> Seq.toList

                    let scriptCalls =
                        match graph.Entries.TryFind layer.CodeEntryName with
                        | Some ce -> ce.ScriptCalls |> List.map (fun sc -> sc.CalleeName) |> List.distinct
                        | None -> []

                    let dispatches =
                        match graph.Entries.TryFind layer.CodeEntryName with
                        | Some ce ->
                            ce.EventPerforms
                            |> List.map (fun ep ->
                                match System.Int32.TryParse(ep.EventSubtype) with
                                | true, n -> $"event_user({n}) \u2192 Other_{n + 10}"
                                | _ -> $"event_perform({ep.EventType}, {ep.EventSubtype})")
                        | None -> []

                    { ObjectName = layer.ObjectName
                      Kind = layer.Kind
                      WriteCount = evDetails.Length
                      ShadowedFromPrior = []
                      NewFieldCount = 0
                      ScriptCalls = scriptCalls
                      EventDispatches = dispatches })

            let mutable layersMut = layers |> List.toArray
            for i in 1 .. layersMut.Length - 1 do
                if layersMut.[i].Kind = Extends then
                    let priorObj = layersMut.[i-1].ObjectName
                    let curObj = layersMut.[i].ObjectName
                    let priorDetails = collectObjectWriteDetails graph priorObj |> Seq.filter (fun d -> d.EventName = ev.EventName) |> Seq.toList
                    let curDetails = collectObjectWriteDetails graph curObj |> Seq.filter (fun d -> d.EventName = ev.EventName) |> Seq.toList
                    let priorFields = priorDetails |> List.map (fun d -> d.QualifiedField) |> Set.ofList
                    let curFields = curDetails |> List.map (fun d -> d.QualifiedField) |> Set.ofList
                    let shadowed =
                        Set.intersect priorFields curFields
                        |> Set.toList
                        |> List.choose (fun qf ->
                            let pw = priorDetails |> List.tryFind (fun d -> d.QualifiedField = qf)
                            let cw = curDetails |> List.tryFind (fun d -> d.QualifiedField = qf)
                            match pw, cw with
                            | Some p, Some c ->
                                Some { QualifiedField = qf
                                       ParentExpr = p.WrittenExpr; ParentLine = p.SourceLine; ParentObj = priorObj
                                       ChildExpr = c.WrittenExpr; ChildLine = c.SourceLine; ChildObj = curObj }
                            | _ -> None)
                    let newCount = (curFields - priorFields).Count
                    layersMut.[i] <- { layersMut.[i] with ShadowedFromPrior = shadowed; NewFieldCount = newCount }

            let lostBehaviors =
                if kind = Overrides then
                    let parentIdx = ev.Layers |> List.tryFindIndex (fun l -> l.ObjectName = parentObj)
                    match parentIdx with
                    | Some pi when pi > 0 ->
                        let priorLayer = ev.Layers.[pi - 1]
                        match graph.Entries.TryFind priorLayer.CodeEntryName with
                        | Some ce ->
                            let scriptLost = ce.ScriptCalls |> List.map (fun sc ->
                                { Description = $"{sc.CalleeName}()"; Kind = "script_call" })
                            let dispatchLost = ce.EventPerforms |> List.map (fun ep ->
                                let desc =
                                    match System.Int32.TryParse(ep.EventSubtype) with
                                    | true, n -> $"event_user({n}) \u2192 Other_{n + 10}"
                                    | _ -> $"event_perform({ep.EventType}, {ep.EventSubtype})"
                                { Description = desc; Kind = "event_dispatch" })
                            scriptLost @ dispatchLost
                        | None -> []
                    | _ -> []
                else []

            let restoreAdvice =
                if kind = Extends then
                    let lastLayer = layersMut |> Array.tryLast
                    match lastLayer with
                    | Some l when l.Kind = Extends ->
                        l.ShadowedFromPrior
                        |> List.map (fun sf ->
                            { QualifiedField = sf.QualifiedField
                              Reason =
                                let wasExpr = sf.ParentExpr |> Option.defaultValue "?"
                                $"shadowed by {sf.ChildObj} (was {wasExpr} in {sf.ParentObj})"
                              SuggestedExpr = sf.ParentExpr })
                    | _ -> []
                else []

            { EventName = ev.EventName
              Kind = kind
              Layers = layersMut |> Array.toList
              RestoreAdvice = restoreAdvice
              LostBehaviors = lostBehaviors })

    simulations
