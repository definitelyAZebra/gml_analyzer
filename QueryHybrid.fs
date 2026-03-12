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
open GmlAnalyzer.Analysis
open GmlAnalyzer.AstCompare
open GmlAnalyzer.Fmt
open GmlAnalyzer.Query
open GmlAnalyzer.QueryEvents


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

type HybridVerifyResult = {
    ChildObject: string
    ParentObject: string
    ChildAncestorChain: string list
    ParentAncestorChain: string list
    /// Parent fields that external code reads but child never writes.
    MissingFields: MissingField list
    /// Child fields that no external code reads from the parent.
    ExtraFields: ExtraField list
    /// EPO prerequisite analysis.
    EpoPrerequisites: EpoPrerequisite list
    /// Write-fidelity: side-by-side expression comparison for overlapping fields.
    WriteFidelity: WriteFidelityEntry list
    /// ds_map traversal: fields where external code iterates all keys.
    DsMapTraversals: DsMapTraversal list
    /// Total external read-fields on parent.
    ParentExternalReadCount: int
    /// Total child write-fields.
    ChildWriteCount: int
    /// Coverage ratio: child writes ∩ parent external reads / parent external reads.
    CoverageRatio: float
}

// ── event-flow ───────────────────────────────────────────────────

/// A field defined (written) in an event.
type EventFieldDef = {
    FieldName: string
    DsMapKey: string option
    WrittenExpr: string option
    /// 1-based line number in the decompiled GML source. 0 if unknown.
    SourceLine: int
    /// Code entry where the write occurs (may be a called script).
    CodeEntryName: string
}

/// A field used (read) in an event.
type EventFieldUse = {
    FieldName: string
    DsMapKey: string option
    ReadContext: string option
    /// 1-based line number in the decompiled GML source. 0 if unknown.
    SourceLine: int
    /// Code entry where the read occurs (may be a called script).
    CodeEntryName: string
}

/// Cross-event dependency: an event reads a field that should have been
/// defined by a prior event.
type CrossEventDep = {
    /// Event that reads the field.
    ConsumerEvent: string
    /// Event that should define the field (or "(none)" if unresolved).
    ProducerEvent: string
    QualifiedField: string
}

/// One event's define/use summary.
type EventFlowEntry = {
    EventName: string
    CodeEntryName: string
    /// Fields written by this event.
    Defines: EventFieldDef list
    /// Fields read by this event.
    Uses: EventFieldUse list
}

type EventFlowResult = {
    TargetObject: string
    AncestorChain: string list
    Events: EventFlowEntry list
    /// Cross-event dependencies (reads that depend on prior writes).
    Dependencies: CrossEventDep list
    /// Fields read in some event but never written by any event of this object.
    Unresolved: string list
}


// ═══════════════════════════════════════════════════════════════════
// 2. HELPERS
// ═══════════════════════════════════════════════════════════════════

/// Qualify a field + optional ds_map key into display string.
let private qualifyField (field: string) (dsMapKey: string option) =
    match dsMapKey with
    | Some key -> field + "[\"" + key + "\"]"
    | None -> field

/// Get all Self writes from an object's events (field + dsMapKey → event names).
/// Follows script call chains from ALL events (not just Create) to capture
/// writes made through scripts like scr_weapon_generation → scr_inventory_weapon_get_params.
let private collectObjectWrites (ctx: AnalysisContext) (objName: string) =
    let writes = Dictionary<string, ResizeArray<string>>()
    let addWrite (qf: string) (evName: string) =
        match writes.TryGetValue qf with
        | true, lst ->
            if not (lst.Contains evName) then lst.Add(evName)
        | _ ->
            writes.[qf] <- ResizeArray<string>([evName])
    match ctx.ObjectCodeMapIndex.TryFind objName with
    | None -> writes
    | Some cm ->
        for ev in cm.Events do
            // Direct writes in the event code entry
            match ctx.EntryIndex.TryFind ev.CodeEntryName with
            | None -> ()
            | Some ce ->
                for va in ce.VarAccesses do
                    if va.IsWrite && va.Kind = Self then
                        addWrite (qualifyField va.Field va.DsMapKey) ev.EventName
            // BFS into transitively called scripts from this event
            let visited = HashSet<string>()
            visited.Add(ev.CodeEntryName) |> ignore
            let q = Queue<string>()
            match ctx.CallGraph.TryFind ev.CodeEntryName with
            | Some callees ->
                for callee in callees do
                    if visited.Add(callee) then q.Enqueue(callee)
            | None -> ()
            while q.Count > 0 do
                let cur = q.Dequeue()
                match ctx.EntryIndex.TryFind cur with
                | None -> ()
                | Some sce ->
                    for va in sce.VarAccesses do
                        if va.IsWrite && va.Kind = Self && va.TargetObj.IsNone then
                            addWrite (qualifyField va.Field va.DsMapKey) ev.EventName
                match ctx.CallGraph.TryFind cur with
                | Some callees ->
                    for callee in callees do
                        if visited.Add(callee) then q.Enqueue(callee)
                | None -> ()
        writes

/// Collect external reads on a target object (qualified field → consumer entries).
let private collectExternalReads (ctx: AnalysisContext) (targetObj: string) =
    let fa = analyzeFields ctx targetObj System.Int32.MaxValue
    let reads = Dictionary<string, ResizeArray<string>>()
    for ref_ in fa.ExternalRefs do
        if not ref_.IsWrite then
            let qf = qualifyField ref_.Field ref_.DsMapKey
            match reads.TryGetValue qf with
            | true, lst ->
                if not (lst.Contains ref_.CodeEntry) then
                    lst.Add(ref_.CodeEntry)
            | _ ->
                let lst = ResizeArray<string>()
                lst.Add(ref_.CodeEntry)
                reads.[qf] <- lst
    reads

/// Collect detailed write records (field + event + expression) from an object,
/// traversing all events and their transitively-called scripts.
let private collectObjectWriteDetails (ctx: AnalysisContext) (objName: string) =
    let details = ResizeArray<WriteDetail>()
    match ctx.ObjectCodeMapIndex.TryFind objName with
    | None -> ()
    | Some cm ->
        for ev in cm.Events do
            match ctx.EntryIndex.TryFind ev.CodeEntryName with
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
            // BFS into transitively called scripts
            let visited = HashSet<string>()
            visited.Add(ev.CodeEntryName) |> ignore
            let q = Queue<string>()
            match ctx.CallGraph.TryFind ev.CodeEntryName with
            | Some callees ->
                for callee in callees do
                    if visited.Add(callee) then q.Enqueue(callee)
            | None -> ()
            while q.Count > 0 do
                let cur = q.Dequeue()
                match ctx.EntryIndex.TryFind cur with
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
                match ctx.CallGraph.TryFind cur with
                | Some callees ->
                    for callee in callees do
                        if visited.Add(callee) then q.Enqueue(callee)
                | None -> ()
    details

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

/// Resolve Self reads from a code entry denoted by an EPO target.
let private getEpoEventSelfReads
    (ctx: AnalysisContext)
    (targetObj: string)
    (eventType: string)
    (eventSubtype: string)
    : string list =
    // Find the code entry for targetObj's matching event
    let candidates = EventAlgebra.matchCandidates $"Other_{eventSubtype}"
    // Also try direct numeric matching
    let allCandidates =
        candidates @
        (match ctx.ObjectCodeMapIndex.TryFind targetObj with
         | Some cm ->
            cm.Events
            |> List.filter (fun ev ->
                let parts = ev.EventName.Split('_')
                if parts.Length >= 2 then
                    // Match eventType+subtype literally
                    let evTypeName = parts.[0]
                    let evSub = parts.[parts.Length - 1]
                    (evSub = eventSubtype) &&
                    (EventAlgebra.eventTypeNames
                     |> Array.tryFindIndex (fun n -> n = evTypeName)
                     |> Option.map string
                     |> Option.defaultValue "" = eventType
                     || evTypeName.ToLowerInvariant() = eventType.Replace("ev_", ""))
                else false)
            |> List.map (fun ev -> ev.EventName, "")  // dummy pair
         | None -> [])
        |> List.map fst
        |> List.distinct

    // Simpler approach: scan the object's events for matching type/subtype
    match ctx.ObjectCodeMapIndex.TryFind targetObj with
    | None -> []
    | Some cm ->
        let matchingEntries =
            cm.Events
            |> List.filter (fun ev ->
                let evCandidates = EventAlgebra.matchCandidates ev.EventName
                // Check if any candidate pair matches the EPO's type+subtype
                evCandidates |> List.exists (fun (t, s) ->
                    (t = eventType || "ev_" + t = eventType) &&
                    (s = eventSubtype || "ev_user" + s = eventSubtype))
                ||
                // Direct name match for common patterns
                (let parts = ev.EventName.Split('_')
                 parts.Length >= 2 &&
                 parts.[parts.Length - 1] = eventSubtype &&
                 (EventAlgebra.eventTypeNames
                  |> Array.tryFindIndex (fun n -> n = parts.[0])
                  |> Option.map string
                  |> Option.defaultValue "" = eventType)))
        matchingEntries
        |> List.collect (fun ev ->
            match ctx.EntryIndex.TryFind ev.CodeEntryName with
            | None -> []
            | Some ce ->
                // Also BFS into called scripts for Self reads
                let allEntries = HashSet<string>()
                let q = Queue<string>()
                allEntries.Add(ce.Name) |> ignore
                q.Enqueue(ce.Name)
                while q.Count > 0 do
                    let cur = q.Dequeue()
                    match ctx.CallGraph.TryFind cur with
                    | Some callees ->
                        for callee in callees do
                            if allEntries.Add(callee) then q.Enqueue(callee)
                    | None -> ()
                allEntries
                |> Seq.collect (fun entryName ->
                    match ctx.EntryIndex.TryFind entryName with
                    | None -> []
                    | Some entry ->
                        entry.VarAccesses
                        |> List.filter (fun va ->
                            not va.IsWrite && va.Kind = Self && va.TargetObj.IsNone
                            && not (isBuiltinVar va.Field))
                        |> List.map (fun va -> qualifyField va.Field va.DsMapKey))
                |> Seq.toList)
        |> List.distinct


// ═══════════════════════════════════════════════════════════════════
// 3. QUERY: hybrid-verify
// ═══════════════════════════════════════════════════════════════════

/// Verify that a child object's field writes satisfy the external read
/// contracts of a parent object it partially reconstructs.
let analyzeHybridVerify
    (ctx: AnalysisContext)
    (childObj: string)
    (parentObj: string)
    : HybridVerifyResult =

    let childScope = buildTargetScope ctx childObj
    let parentScope = buildTargetScope ctx parentObj

    // 1. Collect child writes (all events)
    let childWrites = collectObjectWrites ctx childObj
    // Also include fields inherited via event_inherited from child's ancestors
    for ancestor in childScope.AncestorChain do
        if ancestor <> childObj then
            let ancestorWrites = collectObjectWrites ctx ancestor
            for kv in ancestorWrites do
                if not (childWrites.ContainsKey kv.Key) then
                    childWrites.[kv.Key] <- kv.Value

    let childWriteSet = childWrites.Keys |> Set.ofSeq

    // 2. Collect parent external reads
    let parentReads = collectExternalReads ctx parentObj
    let parentReadSet = parentReads.Keys |> Set.ofSeq

    // 3. Collect parent writes (for provenance)
    let parentWrites = collectObjectWrites ctx parentObj
    for ancestor in parentScope.AncestorChain do
        if ancestor <> parentObj then
            let w = collectObjectWrites ctx ancestor
            for kv in w do
                if not (parentWrites.ContainsKey kv.Key) then
                    parentWrites.[kv.Key] <- kv.Value

    // 4. Missing fields: parent externally read, child not written
    let missingFieldNames = Set.difference parentReadSet childWriteSet
    let missingFields =
        missingFieldNames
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

    // 5. Extra fields: child writes, no parent external reader
    let extraFieldNames = Set.difference childWriteSet parentReadSet
    let extraFields =
        extraFieldNames
        |> Set.toList
        |> List.map (fun qf ->
            let events =
                match childWrites.TryGetValue qf with
                | true, lst -> lst |> Seq.toList |> List.distinct
                | _ -> []
            { QualifiedField = qf; ChildWriteEvents = events })
        |> List.sortBy (fun e -> e.QualifiedField)

    // 6. EPO prerequisite analysis
    let epoPrereqs =
        match ctx.ObjectCodeMapIndex.TryFind childObj with
        | None -> []
        | Some cm ->
            cm.Events
            |> List.collect (fun ev ->
                match ctx.EntryIndex.TryFind ev.CodeEntryName with
                | None -> []
                | Some ce ->
                    ce.EventPerformObjects
                    |> List.map (fun epo ->
                        let selfReads =
                            getEpoEventSelfReads ctx epo.ObjectName epo.EventType epo.EventSubtype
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

    // 7. Write-fidelity analysis: side-by-side comparison for overlapping fields
    let overlappingFields = Set.intersect childWriteSet (parentWrites.Keys |> Set.ofSeq)
    let parentWriteDetails = collectObjectWriteDetails ctx parentObj
    // Include ancestor write details for parent
    for ancestor in parentScope.AncestorChain do
        if ancestor <> parentObj then
            parentWriteDetails.AddRange(collectObjectWriteDetails ctx ancestor)
    let childWriteDetails = collectObjectWriteDetails ctx childObj
    for ancestor in childScope.AncestorChain do
        if ancestor <> childObj then
            childWriteDetails.AddRange(collectObjectWriteDetails ctx ancestor)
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
            // Sort: FullDiverge first, then ExprDiffers, then EventDiffers, then Match
            match e.Fidelity with
            | FullDiverge  -> 0
            | ExprDiffers  -> 1
            | EventDiffers -> 2
            | Match        -> 3
            , e.QualifiedField)

    // 8. ds_map traversal analysis: find wildcard reads and check key coverage
    let dsMapTraversals =
        // Find external reads with DsMapKey = "*" (wildcard) on the parent
        let wildcardReads = Dictionary<string, ResizeArray<string>>()
        let fa = analyzeFields ctx parentObj System.Int32.MaxValue
        for ref_ in fa.ExternalRefs do
            if not ref_.IsWrite && ref_.DsMapKey = Some "*" then
                match wildcardReads.TryGetValue ref_.Field with
                | true, lst ->
                    if not (lst.Contains ref_.CodeEntry) then lst.Add(ref_.CodeEntry)
                | _ ->
                    let lst = ResizeArray<string>()
                    lst.Add(ref_.CodeEntry)
                    wildcardReads.[ref_.Field] <- lst
        // For each traversed map field, collect parent's specific keys and check child coverage
        wildcardReads
        |> Seq.toList
        |> List.map (fun kv ->
            let handleField = kv.Key
            let consumers = kv.Value |> Seq.toList |> List.map fmtEntry
            // Parent's specific keys for this handle
            let parentKeys =
                parentWrites.Keys
                |> Seq.filter (fun qf ->
                    qf.StartsWith(handleField + "[\"") && qf <> handleField + "[\"*\"]")
                |> Seq.map (fun qf ->
                    // Extract key from qualified field: data["key"] → key
                    let start = handleField.Length + 2
                    let endIdx = qf.Length - 2
                    if endIdx > start then qf.[start..endIdx] else qf)
                |> Seq.toList
                |> List.distinct
                |> List.sort
            // Child's specific keys for this handle
            let childKeys =
                childWriteSet
                |> Set.filter (fun qf ->
                    qf.StartsWith(handleField + "[\"") && qf <> handleField + "[\"*\"]")
                |> Set.map (fun qf ->
                    let start = handleField.Length + 2
                    let endIdx = qf.Length - 2
                    if endIdx > start then qf.[start..endIdx] else qf)
            let missingKeys =
                parentKeys |> List.filter (fun k -> not (childKeys.Contains k))
            { HandleField = handleField
              TraversalConsumers = consumers
              ParentKeys = parentKeys
              MissingKeys = missingKeys })
        |> List.sortByDescending (fun t -> t.MissingKeys.Length)

    // 9. Coverage ratio
    let covered = Set.intersect childWriteSet parentReadSet
    let coverageRatio =
        if parentReadSet.IsEmpty then 1.0
        else float covered.Count / float parentReadSet.Count

    { ChildObject = childObj
      ParentObject = parentObj
      ChildAncestorChain = childScope.AncestorChain
      ParentAncestorChain = parentScope.AncestorChain
      MissingFields = missingFields
      ExtraFields = extraFields
      EpoPrerequisites = epoPrereqs
      WriteFidelity = writeFidelity
      DsMapTraversals = dsMapTraversals
      ParentExternalReadCount = parentReadSet.Count
      ChildWriteCount = childWriteSet.Count
      CoverageRatio = coverageRatio }


// ═══════════════════════════════════════════════════════════════════
// 3b. QUERY: plan-verify (virtual object simulation)
// ═══════════════════════════════════════════════════════════════════

/// Verify a planned (not-yet-generated) hybrid's field list against a
/// parent object's external contracts — before any code is generated.
///
/// Input: a list of planned writes, each line is one of:
///   - bare field:          "slot"
///   - ds_map keyed field:  "data[\"MaxDuration\"]"
///   - with event prefix:   "Create_0:slot"  /  "Alarm_0:data[\"Name\"]"
///
/// Lines starting with '#' are comments, blank lines are ignored.
let analyzePlanVerify
    (ctx: AnalysisContext)
    (parentObj: string)
    (plannedWriteLines: string list)
    : HybridVerifyResult =

    let parentScope = buildTargetScope ctx parentObj

    // Parse planned writes
    let parseLine (line: string) : (string option * string) option =
        let trimmed = line.Trim()
        if trimmed = "" || trimmed.StartsWith("#") then None
        else
            // "Event:field" or just "field"
            let colonIdx = trimmed.IndexOf(':')
            if colonIdx > 0 && not (trimmed.[colonIdx - 1] = '"') then
                // Has event prefix — but only if colon is NOT inside a ds_map key like data["x"]
                let beforeColon = trimmed.[..colonIdx - 1]
                // Simple heuristic: event names start with uppercase (Create, Alarm, Step, Other, Draw)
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
    let parentReads = collectExternalReads ctx parentObj
    let parentReadSet = parentReads.Keys |> Set.ofSeq

    // Parent writes (for provenance)
    let parentWrites = collectObjectWrites ctx parentObj
    for ancestor in parentScope.AncestorChain do
        if ancestor <> parentObj then
            let w = collectObjectWrites ctx ancestor
            for kv in w do
                if not (parentWrites.ContainsKey kv.Key) then
                    parentWrites.[kv.Key] <- kv.Value

    // Missing fields
    let missingFieldNames = Set.difference parentReadSet plannedWriteSet
    let missingFields =
        missingFieldNames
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

    // Extra fields
    let extraFieldNames = Set.difference plannedWriteSet parentReadSet
    let extraFields =
        extraFieldNames
        |> Set.toList
        |> List.map (fun qf ->
            let events =
                match plannedWritesByField.TryGetValue qf with
                | true, lst -> lst |> Seq.toList |> List.distinct
                | _ -> []
            { QualifiedField = qf; ChildWriteEvents = events })
        |> List.sortBy (fun e -> e.QualifiedField)

    // ds_map traversal analysis
    let dsMapTraversals =
        let wildcardReads = Dictionary<string, ResizeArray<string>>()
        let fa = analyzeFields ctx parentObj System.Int32.MaxValue
        for ref_ in fa.ExternalRefs do
            if not ref_.IsWrite && ref_.DsMapKey = Some "*" then
                match wildcardReads.TryGetValue ref_.Field with
                | true, lst ->
                    if not (lst.Contains ref_.CodeEntry) then lst.Add(ref_.CodeEntry)
                | _ ->
                    let lst = ResizeArray<string>()
                    lst.Add(ref_.CodeEntry)
                    wildcardReads.[ref_.Field] <- lst
        wildcardReads
        |> Seq.toList
        |> List.map (fun kv ->
            let handleField = kv.Key
            let consumers = kv.Value |> Seq.toList |> List.map fmtEntry
            let parentKeys =
                parentWrites.Keys
                |> Seq.filter (fun qf ->
                    qf.StartsWith(handleField + "[\"") && qf <> handleField + "[\"*\"]")
                |> Seq.map (fun qf ->
                    let start = handleField.Length + 2
                    let endIdx = qf.Length - 2
                    if endIdx > start then qf.[start..endIdx] else qf)
                |> Seq.toList |> List.distinct |> List.sort
            let childKeys =
                plannedWriteSet
                |> Set.filter (fun qf ->
                    qf.StartsWith(handleField + "[\"") && qf <> handleField + "[\"*\"]")
                |> Set.map (fun qf ->
                    let start = handleField.Length + 2
                    let endIdx = qf.Length - 2
                    if endIdx > start then qf.[start..endIdx] else qf)
            let missingKeys =
                parentKeys |> List.filter (fun k -> not (childKeys.Contains k))
            { HandleField = handleField
              TraversalConsumers = consumers
              ParentKeys = parentKeys
              MissingKeys = missingKeys })
        |> List.sortByDescending (fun t -> t.MissingKeys.Length)

    // Coverage
    let covered = Set.intersect plannedWriteSet parentReadSet
    let coverageRatio =
        if parentReadSet.IsEmpty then 1.0
        else float covered.Count / float parentReadSet.Count

    { ChildObject = "(planned)"
      ParentObject = parentObj
      ChildAncestorChain = ["(planned)"]
      ParentAncestorChain = parentScope.AncestorChain
      MissingFields = missingFields
      ExtraFields = extraFields
      EpoPrerequisites = []    // No EPO analysis for virtual objects
      WriteFidelity = []       // No expression comparison for virtual objects
      DsMapTraversals = dsMapTraversals
      ParentExternalReadCount = parentReadSet.Count
      ChildWriteCount = plannedWriteSet.Count
      CoverageRatio = coverageRatio }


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

/// Analyze cross-event field define/use flow for an object.
let analyzeEventFlow (ctx: AnalysisContext) (targetObj: string) : EventFlowResult =
    let scope = buildTargetScope ctx targetObj

    // Collect events from the effective events (includes inherited chain)
    let ee = analyzeEffectiveEvents ctx targetObj

    let entries = ResizeArray<EventFlowEntry>()

    for ev in ee.Events do
        // Get the code entry for this object's layer (if it owns one)
        let ownLayer =
            ev.Layers |> List.tryFind (fun l -> l.ObjectName = targetObj)
        let entryName =
            match ownLayer with
            | Some l -> l.CodeEntryName
            | None ->
                // Use the first available layer (closest ancestor)
                match ev.Layers with
                | l :: _ -> l.CodeEntryName
                | [] -> ""

        if entryName <> "" then
            // BFS from this event into called scripts
            let allEntries = HashSet<string>()
            let q = Queue<string>()
            allEntries.Add(entryName) |> ignore
            q.Enqueue(entryName)
            while q.Count > 0 do
                let cur = q.Dequeue()
                match ctx.CallGraph.TryFind cur with
                | Some callees ->
                    for callee in callees do
                        if allEntries.Add(callee) then q.Enqueue(callee)
                | None -> ()

            let defines = ResizeArray<EventFieldDef>()
            let uses = ResizeArray<EventFieldUse>()

            for entry in allEntries do
                match ctx.EntryIndex.TryFind entry with
                | None -> ()
                | Some ce ->
                    for va in ce.VarAccesses do
                        if va.Kind = Self && va.TargetObj.IsNone
                           && not (isBuiltinVar va.Field) then
                            if va.IsWrite then
                                defines.Add({
                                    FieldName = va.Field
                                    DsMapKey = va.DsMapKey
                                    WrittenExpr = va.WrittenExpr
                                    SourceLine = va.SourceLine
                                    CodeEntryName = entry
                                })
                            else
                                uses.Add({
                                    FieldName = va.Field
                                    DsMapKey = va.DsMapKey
                                    ReadContext = va.ReadContext
                                    SourceLine = va.SourceLine
                                    CodeEntryName = entry
                                })

            entries.Add({
                EventName = ev.EventName
                CodeEntryName = entryName
                Defines =
                    defines |> Seq.toList
                    |> List.distinctBy (fun d -> d.FieldName, d.DsMapKey)
                Uses =
                    uses |> Seq.toList
                    |> List.distinctBy (fun u -> u.FieldName, u.DsMapKey)
            })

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
    let deps = ResizeArray<CrossEventDep>()
    let unresolved = HashSet<string>()

    for entry in sortedEntries do
        for u in entry.Uses do
            let qf = qualifyField u.FieldName u.DsMapKey
            match defineMap.TryGetValue qf with
            | true, producerEvent ->
                if producerEvent <> entry.EventName then
                    deps.Add({
                        ConsumerEvent = entry.EventName
                        ProducerEvent = producerEvent
                        QualifiedField = qf
                    })
            | _ ->
                // Also check bare field (without key) as producer
                match defineMap.TryGetValue u.FieldName with
                | true, producerEvent ->
                    if producerEvent <> entry.EventName then
                        deps.Add({
                            ConsumerEvent = entry.EventName
                            ProducerEvent = producerEvent
                            QualifiedField = qf
                        })
                | _ ->
                    unresolved.Add(qf) |> ignore

    { TargetObject = targetObj
      AncestorChain = scope.AncestorChain
      Events = sortedEntries
      Dependencies =
        deps |> Seq.toList
        |> List.distinctBy (fun d -> d.ConsumerEvent, d.QualifiedField)
        |> List.sortBy (fun d -> eventOrder d.ConsumerEvent, d.QualifiedField)
      Unresolved = unresolved |> Seq.toList |> List.sort }


// ═══════════════════════════════════════════════════════════════════
// 5. FORMATTERS
// ═══════════════════════════════════════════════════════════════════

let formatHybridVerify (result: HybridVerifyResult) : string =
    let sb = System.Text.StringBuilder()
    let ln (s: string) = sb.AppendLine(s) |> ignore
    let blank () = sb.AppendLine("") |> ignore

    ln (fmtH1 $"Hybrid Verify: {result.ChildObject} reconstructs {result.ParentObject}")
    blank ()

    let childChain = result.ChildAncestorChain |> String.concat " → "
    let parentChain = result.ParentAncestorChain |> String.concat " → "
    ln (fmtMeta $"Child chain:  {childChain}")
    ln (fmtMeta $"Parent chain: {parentChain}")
    blank ()

    let pct = result.CoverageRatio * 100.0
    let coverageLine = sprintf "Coverage: %.1f%%  (%d child writes, %d parent external reads)" pct result.ChildWriteCount result.ParentExternalReadCount
    ln (fmtMeta coverageLine)
    let covered = result.ParentExternalReadCount - result.MissingFields.Length
    let trueMissing = result.MissingFields |> List.filter (fun m -> not m.IsExternalOnly)
    let externalOnly = result.MissingFields |> List.filter (fun m -> m.IsExternalOnly)
    ln (fmtItem $"Covered: {covered}   Missing: {trueMissing.Length}   External-only: {externalOnly.Length}   Extra: {result.ExtraFields.Length}")
    blank ()

    // True missing fields — parent writes these, child must reconstruct
    if not trueMissing.IsEmpty then
        ln (fmtH2 $"TRUE MISSING ({trueMissing.Length})")
        ln (fmtItem "(Parent writes these fields AND external code reads them — child MUST reconstruct)")
        blank ()
        for m in trueMissing do
            let parentSrc = m.ParentWriteEvents |> String.concat ", "
            ln (fmtItem $"{m.QualifiedField}  ({m.ConsumerCount} consumers, parent writes in: {parentSrc})")
            for c in m.SampleConsumers do
                ln (fmtSubItem $"← {c}")
        blank ()

    // External-only missing fields — parent itself doesn't write these
    if not externalOnly.IsEmpty then
        ln (fmtH2 $"EXTERNAL ONLY ({externalOnly.Length})")
        ln (fmtItem "(External code reads these from parent, but parent itself never writes them.")
        ln (fmtItem " Populated by external scripts via with(instance)/dot-access — NOT child's responsibility)")
        blank ()
        for m in externalOnly do
            ln (fmtItem $"{m.QualifiedField}  ({m.ConsumerCount} consumers)")
            for c in m.SampleConsumers do
                ln (fmtSubItem $"← {c}")
        blank ()

    if result.MissingFields.IsEmpty then
        ln (fmtH2 "No missing fields")
        blank ()

    // Extra fields
    if not result.ExtraFields.IsEmpty then
        ln (fmtH2 $"EXTRA FIELDS ({result.ExtraFields.Length})")
        ln (fmtItem "(Child writes but no parent external reader — may be intentional)")
        blank ()
        for e in result.ExtraFields do
            let events = e.ChildWriteEvents |> String.concat ", "
            ln (fmtItem $"{e.QualifiedField}  (written in: {events})")
        blank ()

    // EPO prerequisites
    if not result.EpoPrerequisites.IsEmpty then
        ln (fmtH2 $"EPO PREREQUISITES ({result.EpoPrerequisites.Length} calls)")
        ln (fmtItem "(Fields read by event_perform_object target — child must set these)")
        blank ()
        for p in result.EpoPrerequisites do
            let caller = fmtEntry p.CallerEntry
            ln (fmtItem $"{caller} → epo({p.EpoTarget}, {p.EpoEventType}, {p.EpoEventSubtype})")
            let reqStr = p.RequiredFields |> List.truncate 20 |> String.concat ", "
            ln (fmtSubItem $"Required ({p.RequiredFields.Length}): {reqStr}")
            if not p.MissingFields.IsEmpty then
                let missStr = p.MissingFields |> String.concat ", "
                ln (fmtSubItem $"⚠ MISSING ({p.MissingFields.Length}): {missStr}")
            else
                ln (fmtSubItem "✓ All prerequisites satisfied")
        blank ()

    // Write fidelity
    if not result.WriteFidelity.IsEmpty then
        let countMatch       = result.WriteFidelity |> List.filter (fun e -> e.Fidelity = Match)       |> List.length
        let countExprDiff    = result.WriteFidelity |> List.filter (fun e -> e.Fidelity = ExprDiffers) |> List.length
        let countEventDiff   = result.WriteFidelity |> List.filter (fun e -> e.Fidelity = EventDiffers)|> List.length
        let countFullDiverge = result.WriteFidelity |> List.filter (fun e -> e.Fidelity = FullDiverge) |> List.length
        ln (fmtH2 $"WRITE FIDELITY ({result.WriteFidelity.Length} overlapping fields)")
        ln (fmtItem "(Side-by-side comparison of child vs parent write expressions)")
        ln (fmtItem $"✓ Match: {countMatch}   ⚠ ExprDiffers: {countExprDiff}   ⏱ EventDiffers: {countEventDiff}   ✗ FullDiverge: {countFullDiverge}")
        // Conditional write summary
        let allWrites = result.WriteFidelity |> List.collect (fun e -> e.ParentWrites @ e.ChildWrites)
        let conditionalCount = allWrites |> List.filter (fun w -> w.ConditionContext.IsSome) |> List.length
        if conditionalCount > 0 then
            ln (fmtItem $"⑂ Conditional writes: {conditionalCount}/{allWrites.Length}")
        blank ()

        // Show non-Match entries in detail
        let diverged = result.WriteFidelity |> List.filter (fun e -> e.Fidelity <> Match)
        if not diverged.IsEmpty then
            ln (fmtH3 "Diverged fields:")
            blank ()
            for entry in diverged do
                let tag =
                    match entry.Fidelity with
                    | ExprDiffers  -> "⚠ EXPR"
                    | EventDiffers -> "⏱ EVENT"
                    | FullDiverge  -> "✗ FULL"
                    | Match        -> "✓"
                ln (fmtItem $"[{tag}] {entry.QualifiedField}")
                for pw in entry.ParentWrites do
                    let expr = pw.WrittenExpr |> Option.map sanitizeStr |> Option.defaultValue "(?)"
                    let via = if pw.ViaScript then $" (via {fmtEntry pw.CodeEntryName})" else ""
                    let cond = pw.ConditionContext |> Option.map (fun c -> $" [if {sanitizeStr c}]") |> Option.defaultValue ""
                    let src = fmtSourceRef pw.CodeEntryName pw.SourceLine
                    ln (fmtSubItem $"parent: {pw.EventName} := {expr}{via}{cond}{src}")
                for cw in entry.ChildWrites do
                    let expr = cw.WrittenExpr |> Option.map sanitizeStr |> Option.defaultValue "(?)"
                    let via = if cw.ViaScript then $" (via {fmtEntry cw.CodeEntryName})" else ""
                    let cond = cw.ConditionContext |> Option.map (fun c -> $" [if {sanitizeStr c}]") |> Option.defaultValue ""
                    let src = fmtSourceRef cw.CodeEntryName cw.SourceLine
                    ln (fmtSubItem $"child:  {cw.EventName} := {expr}{via}{cond}{src}")
                blank ()

        // Summary of matching fields (compact)
        let matched = result.WriteFidelity |> List.filter (fun e -> e.Fidelity = Match)
        if not matched.IsEmpty then
            let matchNames = matched |> List.map (fun e -> e.QualifiedField) |> String.concat ", "
            ln (fmtItem $"Matching fields: {matchNames}")
            blank ()

    // ds_map traversals
    if not result.DsMapTraversals.IsEmpty then
        ln (fmtH2 $"DS_MAP TRAVERSALS ({result.DsMapTraversals.Length} maps)")
        ln (fmtItem "(External code iterates ALL keys via ds_map_find_first/next or ds_map_copy)")
        blank ()
        for t in result.DsMapTraversals do
            let status =
                if t.MissingKeys.IsEmpty then "✓ All keys covered"
                else sprintf "⚠ %d/%d keys missing" t.MissingKeys.Length t.ParentKeys.Length
            ln (fmtItem $"{t.HandleField}  ({status})")
            for c in t.TraversalConsumers |> List.truncate 5 do
                ln (fmtSubItem $"← traversed by: {c}")
            if not t.ParentKeys.IsEmpty then
                let keyStr = t.ParentKeys |> List.truncate 30 |> String.concat ", "
                ln (fmtSubItem $"Parent keys ({t.ParentKeys.Length}): {keyStr}")
            if not t.MissingKeys.IsEmpty then
                let missStr = t.MissingKeys |> String.concat ", "
                ln (fmtSubItem $"⚠ Child missing: {missStr}")
            blank ()

    sb.ToString()


let formatEventFlow (result: EventFlowResult) : string =
    let sb = System.Text.StringBuilder()
    let ln (s: string) = sb.AppendLine(s) |> ignore
    let blank () = sb.AppendLine("") |> ignore

    ln (fmtH1 $"Event Flow: {result.TargetObject}")
    blank ()
    let ancestors = result.AncestorChain |> String.concat " → "
    ln (fmtMeta $"Ancestors: {ancestors}")
    ln (fmtMeta $"Events: {result.Events.Length}   Dependencies: {result.Dependencies.Length}   Unresolved: {result.Unresolved.Length}")
    blank ()

    // Per-event define/use
    for ev in result.Events do
        let defCount = ev.Defines.Length
        let useCount = ev.Uses.Length
        ln (fmtH2 $"{ev.EventName}  (defines: {defCount}, uses: {useCount})")
        blank ()

        if not ev.Defines.IsEmpty then
            ln (fmtH3 "DEFINES:")
            for d in ev.Defines |> List.sortBy (fun d -> d.FieldName) do
                let qf = qualifyField d.FieldName d.DsMapKey
                let expr =
                    d.WrittenExpr
                    |> Option.map (fun e -> " := " + sanitizeStr e)
                    |> Option.defaultValue ""
                let src = fmtSourceRef d.CodeEntryName d.SourceLine
                ln (fmtSubItem $"W  {qf}{expr}{src}")

        if not ev.Uses.IsEmpty then
            ln (fmtH3 "USES:")
            for u in ev.Uses |> List.sortBy (fun u -> u.FieldName) do
                let qf = qualifyField u.FieldName u.DsMapKey
                let src = fmtSourceRef u.CodeEntryName u.SourceLine
                ln (fmtSubItem $"R  {qf}{src}")

        blank ()

    // Cross-event dependencies
    if not result.Dependencies.IsEmpty then
        ln (fmtH2 $"CROSS-EVENT DEPENDENCIES ({result.Dependencies.Length})")
        blank ()
        let byConsumer =
            result.Dependencies
            |> List.groupBy (fun d -> d.ConsumerEvent)
            |> List.sortBy (fun (ev, _) -> eventOrder ev)
        for evName, deps in byConsumer do
            ln (fmtLabel $"{evName} requires:")
            for d in deps do
                ln (fmtSubItem $"{d.QualifiedField}  ← {d.ProducerEvent}")
        blank ()

    // Unresolved
    if not result.Unresolved.IsEmpty then
        ln (fmtH2 $"UNRESOLVED READS ({result.Unresolved.Length})")
        ln (fmtItem "(Read in some event but never written by any event of this object)")
        for f in result.Unresolved do
            ln (fmtSubItem $"{f}")
        blank ()

    sb.ToString()


let formatEventFlowSummary (result: EventFlowResult) : string =
    let sb = System.Text.StringBuilder()
    let ln (s: string) = sb.AppendLine(s) |> ignore
    let blank () = sb.AppendLine("") |> ignore

    ln (fmtH1 $"Event Flow Summary: {result.TargetObject}")
    blank ()
    let ancestors = result.AncestorChain |> String.concat " → "
    ln (fmtMeta $"Ancestors: {ancestors}")
    ln (fmtMeta $"Events: {result.Events.Length}   Dependencies: {result.Dependencies.Length}   Unresolved: {result.Unresolved.Length}")
    blank ()

    // Compact event table
    ln (fmtH2 "EVENTS")
    blank ()
    if isMd then
        ln "| Event | Defines | Uses |"
        ln "|-------|---------|------|"
        for ev in result.Events do
            ln $"| {ev.EventName} | {ev.Defines.Length} | {ev.Uses.Length} |"
    else
        ln "  Event                Defines  Uses"
        ln "  ───────────────────  ───────  ────"
        for ev in result.Events do
            let name = ev.EventName.PadRight(21)
            let defs = (string ev.Defines.Length).PadLeft(7)
            let uses = (string ev.Uses.Length).PadLeft(5)
            ln $"  {name}{defs}{uses}"
    blank ()

    // Cross-event dependencies (compact)
    if not result.Dependencies.IsEmpty then
        ln (fmtH2 $"CROSS-EVENT DEPENDENCIES ({result.Dependencies.Length})")
        blank ()
        let byConsumer =
            result.Dependencies
            |> List.groupBy (fun d -> d.ConsumerEvent)
            |> List.sortBy (fun (ev, _) -> eventOrder ev)
        for evName, deps in byConsumer do
            let fields = deps |> List.map (fun d -> d.QualifiedField) |> List.distinct
            let producers = deps |> List.map (fun d -> d.ProducerEvent) |> List.distinct |> String.concat ", "
            ln (fmtItem $"{evName} ← {producers}  ({fields.Length} fields)")
        blank ()

    // Unresolved (always show)
    if not result.Unresolved.IsEmpty then
        ln (fmtH2 $"UNRESOLVED READS ({result.Unresolved.Length})")
        for f in result.Unresolved do
            ln (fmtSubItem $"{f}")
        blank ()

    sb.ToString()
