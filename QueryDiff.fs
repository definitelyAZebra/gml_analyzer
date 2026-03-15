/// Compare two objects' fields, events, and external dispatch surface.
module GmlAnalyzer.QueryDiff

open System
open System.Collections.Generic
open Underanalyzer.Decompiler.AST
open GmlAnalyzer.Types
open GmlAnalyzer.Graph
open GmlAnalyzer.Select
open GmlAnalyzer.AstCompare
open GmlAnalyzer.Fmt
open GmlAnalyzer.Query
open GmlAnalyzer.QueryEvents

// 10. QUERY: diff-objects — compare two objects' fields, events, and
//     external dispatch surface.  Reuses analyzeFields and
//     analyzeEffectiveEvents.  Dispatch diff uses ancestor-chain
//     delta (gained/lost ancestors) rather than full lineage.
//     Actor impact uses a unified by-actor view: value changes are
//     treated as Create_0 writes, ds_map keys as separate fields.
// ═══════════════════════════════════════════════════════════════════

/// A field present in both objects whose canonical default value differs.
type FieldValueDiff = {
    FieldName: string
    DeclaredIn1: string
    DeclaredIn2: string
    DefaultValue1: string
    DefaultValue2: string
}

/// Summary of an effective event that differs between two objects.
type EventDiffEntry = {
    EventName: string
    /// "1" = only in obj1, "2" = only in obj2, "both" = in both but layers differ
    Side: string
    Kind1: string
    Kind2: string
}


/// Per-field entry within an actor's impact card.
type ActorFieldEntry = {
    /// Qualified field name, e.g., "data" or "data[\"Duration\"]"
    QualifiedField: string
    /// "R", "W", or "RW"
    AccessMode: string
    /// Which events produce write changes for this field
    WriteSources: string list
}

/// Per-external-actor impact summary.
type ActorImpactEntry = {
    CodeEntry: string
    OwnerObject: string option
    Fields: ActorFieldEntry list
}

/// A dispatch reference targeting a specific gained/lost ancestor.
type DispatchDiffRef = {
    /// "gained" or "lost"
    Direction: string
    /// The specific ancestor object this dispatch targets
    TargetAncestor: string
    CodeEntry: string
    OwnerObject: string option
    EventName: string option
    /// "with", "object_is_ancestor", "DotAccess(R)", "DotAccess(W)", "epo"
    Mechanism: string
    Detail: string
}

/// An identity dispatch: code that branches on `object_index == <asset>`.
/// These branches are NOT inheritance-safe — a child's object_index differs.
type IdentityDispatchEntry = {
    /// Code entry containing the identity check.
    CodeEntry: string
    OwnerObject: string option
    EventName: string option
    /// The object asset being compared to (e.g. "o_inv_slot").
    ComparedTo: string
    /// First source line where this pattern appears.
    SourceLine: int
    /// The full condition string (e.g. "(object_index == o_inv_slot)").
    Condition: string
}

// ═══════════════════════════════════════════════════════════════════
// FIELD-CENTRIC WRITE PROFILING
// ═══════════════════════════════════════════════════════════════════

/// How a field's write set differs between two objects.
type FieldDiffKind = New | Changed | Lost

/// A single write to a field: which event, from which layer, what expression.
type FieldWriteEntry = {
    EventName: string
    /// Which object's code entry produced this write (e.g. "o_inv_slot").
    LayerSource: string
    Expr: string option
}

/// Per-field comparison of write sets between obj1 and obj2.
type FieldWriteProfile = {
    /// Qualified field name, e.g. "data" or "data[\"Duration\"]"
    QualifiedField: string
    /// Base field name (for actor impact lookup)
    RawField: string
    /// DsMapKey (for actor impact lookup)
    DsMapKey: string option
    /// Writes from obj1
    Writes1: FieldWriteEntry list
    /// Writes from obj2
    Writes2: FieldWriteEntry list
    Kind: FieldDiffKind
}

/// Collect all Self writes from all effective event layers for an object.
/// Adds synthetic Create_0 entries only for fields whose canonical default
/// is non-empty and that have no actual Create_0 writes from the event scan.
let collectObjectWrites
    (graph: Graph)
    (objName: string)
    (chain: string list)
    (fields: Query.FieldEntry list)
    : Map<string, (string * FieldWriteEntry list)> =   // QualifiedField → (rawField, writes)

    let result = Dictionary<string, string * ResizeArray<FieldWriteEntry>>()

    let addWrite (qfStr: string) (rawField: string) (entry: FieldWriteEntry) =
        match result.TryGetValue qfStr with
        | true, (_, bag) -> bag.Add entry
        | false, _ ->
            let bag = ResizeArray()
            bag.Add entry
            result.[qfStr] <- (rawField, bag)

    // 1) Self writes from all effective event layers + transitively called scripts
    let events, _ = analyzeEffectiveEvents graph objName chain
    for ee in events do
        for layer in ee.Layers do
            // BFS via BareCall edges (self-context-preserving) — same rationale as
            // analyzeDataSources: won't cross with() boundaries, so scripts called
            // from inside a with-block are excluded (their self ≠ this object).
            let reachable = Graph.bfsReachable BareCall Fwd [layer.CodeEntryName] graph
            for entryName in reachable do
                match graph.Entries.TryFind entryName with
                | None -> ()
                | Some ce ->
                    for va in ce.VarAccesses do
                        if va.IsWrite && va.Kind = Self && va.TargetObj.IsNone then
                            let qf = QualifiedField.ofAccess va.Field va.DsMapKey
                            let qfStr = QualifiedField.fmt qf
                            addWrite qfStr va.Field { EventName = ee.EventName; LayerSource = layer.ObjectName; Expr = va.WrittenExpr }

    // 2) Synthetic Create_0 for fields with canonical defaults but no actual Create_0 write
    for fe in fields do
        if fe.Canonical.DefaultValue <> "" then
            let qfStr = fe.Name
            let hasCreate0 =
                match result.TryGetValue qfStr with
                | true, (_, bag) -> bag |> Seq.exists (fun w -> w.EventName = "Create_0")
                | false, _ -> false
            if not hasCreate0 then
                addWrite qfStr fe.Name { EventName = "Create_0"; LayerSource = fe.Canonical.DeclaredIn; Expr = Some fe.Canonical.DefaultValue }

    result
    |> Seq.map (fun kv -> kv.Key, (fst kv.Value, kv.Value |> snd |> Seq.distinctBy (fun w -> w.EventName, w.LayerSource, w.Expr) |> Seq.toList))
    |> Map.ofSeq

/// Compare two objects' write maps and classify each field.
let diffFieldWrites
    (writes1: Map<string, (string * FieldWriteEntry list)>)
    (writes2: Map<string, (string * FieldWriteEntry list)>)
    : FieldWriteProfile list =

    let allFields =
        Set.union
            (writes1 |> Map.toSeq |> Seq.map fst |> Set.ofSeq)
            (writes2 |> Map.toSeq |> Seq.map fst |> Set.ofSeq)

    let toComparable (entries: FieldWriteEntry list) =
        entries |> List.map (fun e -> e.EventName, e.Expr) |> List.sort

    let parseKey (qfStr: string) =
        match QualifiedField.parse qfStr with
        | QualifiedField.Keyed(_, k) -> Some k
        | _ -> None

    let getRawField (qfStr: string) (m1: Map<string, (string * FieldWriteEntry list)>) (m2: Map<string, (string * FieldWriteEntry list)>) =
        match m2.TryFind qfStr with
        | Some(raw, _) -> raw
        | None ->
            match m1.TryFind qfStr with
            | Some(raw, _) -> raw
            | None -> QualifiedField.parse qfStr |> QualifiedField.rawField

    allFields
    |> Set.toList
    |> List.choose (fun qf ->
        let w1 = writes1 |> Map.tryFind qf |> Option.map snd |> Option.defaultValue []
        let w2 = writes2 |> Map.tryFind qf |> Option.map snd |> Option.defaultValue []
        let in1 = writes1.ContainsKey qf
        let in2 = writes2.ContainsKey qf
        match in1, in2 with
        | true, true when toComparable w1 = toComparable w2 -> None  // Unchanged
        | _ ->
            let kind =
                match in1, in2 with
                | false, true  -> New
                | true,  false -> Lost
                | _            -> Changed
            Some { QualifiedField = qf
                   RawField = getRawField qf writes1 writes2
                   DsMapKey = parseKey qf
                   Writes1 = w1; Writes2 = w2; Kind = kind })
    |> List.sortBy (fun p -> p.Kind, p.QualifiedField)

/// Get Self writes from a specific event's code entry via Graph.


// ═══════════════════════════════════════════════════════════════════
// SPLIT ANALYSIS FUNCTIONS
// ═══════════════════════════════════════════════════════════════════

/// Format EventLayer list as display string  (e.g. "obj(DEF) \u2192 obj2(EXT)").
let private kindStr (layers: EventLayer list) =
    layers
    |> List.map (fun l ->
        let tag = match l.Kind with Defined -> "DEF" | Overrides -> "OVR" | Extends -> "EXT"
        $"{l.ObjectName}({tag})")
    |> String.concat " \u2192 "

/// Ancestor chain delta between two objects.
let diffAncestry (graph: Graph) (obj1: string) (obj2: string) =
    let chain1 = Graph.ancestorChain graph obj1
    let chain2 = Graph.ancestorChain graph obj2
    let rev1 = List.rev chain1
    let rev2 = List.rev chain2
    let shared =
        Seq.zip rev1 rev2
        |> Seq.takeWhile (fun (a, b) -> a = b)
        |> Seq.map fst
        |> Seq.toList
        |> List.rev
    let ancSet1 = Set.ofList chain1
    let ancSet2 = Set.ofList chain2
    let gained = Set.difference ancSet2 ancSet1 |> Set.toList |> List.sort
    let lost   = Set.difference ancSet1 ancSet2 |> Set.toList |> List.sort
    {| Chain1 = chain1; Chain2 = chain2; Shared = shared; Gained = gained; Lost = lost |}

/// Field comparison: only-in, value diffs, external refs for actor impact, lineage for dispatch.
let diffFields (graph: Graph) (obj1: string) (obj2: string) =
    let chain1 = Graph.ancestorChain graph obj1
    let chain2 = Graph.ancestorChain graph obj2
    // Use ancestor-chain-only scope for external ref collection:
    // the diff should only consider writes that obj1/obj2 themselves
    // can receive, not writes targeting their descendants.
    let chainSet1 = Set.ofList chain1
    let chainSet2 = Set.ofList chain2
    let lineage2 = Select.eval graph (Select.lineage obj2)
    let fields1, _, extRefs1 = analyzeFields graph obj1 chain1 chainSet1 Int32.MaxValue
    let fields2, _, extRefs2 = analyzeFields graph obj2 chain2 chainSet2 Int32.MaxValue

    let fieldMap1 = fields1 |> List.map (fun fe -> fe.Name, fe) |> Map.ofList
    let fieldMap2 = fields2 |> List.map (fun fe -> fe.Name, fe) |> Map.ofList
    let allFieldNames =
        Set.union
            (fieldMap1 |> Map.toSeq |> Seq.map fst |> Set.ofSeq)
            (fieldMap2 |> Map.toSeq |> Seq.map fst |> Set.ofSeq)

    let onlyIn1 = ResizeArray<FieldEntry>()
    let onlyIn2 = ResizeArray<FieldEntry>()
    let valueDiffs = ResizeArray<FieldValueDiff>()
    let mutable commonCount = 0

    for name in allFieldNames do
        match fieldMap1.TryFind name, fieldMap2.TryFind name with
        | Some fe1, Some fe2 ->
            if fe1.Canonical.DefaultValue <> fe2.Canonical.DefaultValue then
                valueDiffs.Add {
                    FieldName = name
                    DeclaredIn1 = fe1.Canonical.DeclaredIn
                    DeclaredIn2 = fe2.Canonical.DeclaredIn
                    DefaultValue1 = fe1.Canonical.DefaultValue
                    DefaultValue2 = fe2.Canonical.DefaultValue }
            else commonCount <- commonCount + 1
        | Some fe1, None -> onlyIn1.Add fe1
        | None, Some fe2 -> onlyIn2.Add fe2
        | None, None -> ()

    {| OnlyIn1 = onlyIn1 |> Seq.toList |> List.sortBy (fun fe -> fe.Name)
       OnlyIn2 = onlyIn2 |> Seq.toList |> List.sortBy (fun fe -> fe.Name)
       ValueDiffs = valueDiffs |> Seq.toList |> List.sortBy (fun vd -> vd.FieldName)
       CommonCount = commonCount
       ExtRefs1 = extRefs1; ExtRefs2 = extRefs2; Lineage2 = lineage2
       Fields1 = fields1; Fields2 = fields2 |}

/// Event comparison + field-centric write profiling.
let diffEvents
    (graph: Graph) (obj1: string) (obj2: string)
    (fields1: Query.FieldEntry list) (fields2: Query.FieldEntry list)
    =
    let chain1 = Graph.ancestorChain graph obj1
    let chain2 = Graph.ancestorChain graph obj2
    let events1, _ = analyzeEffectiveEvents graph obj1 chain1
    let events2, _ = analyzeEffectiveEvents graph obj2 chain2

    let eventMap1 = events1 |> List.map (fun e -> e.EventName, e) |> Map.ofList
    let eventMap2 = events2 |> List.map (fun e -> e.EventName, e) |> Map.ofList
    let allEventNames =
        Set.union
            (eventMap1 |> Map.toSeq |> Seq.map fst |> Set.ofSeq)
            (eventMap2 |> Map.toSeq |> Seq.map fst |> Set.ofSeq)

    let eventDiffs = ResizeArray<EventDiffEntry>()
    for evName in allEventNames do
        match eventMap1.TryFind evName, eventMap2.TryFind evName with
        | Some ev1, None ->
            eventDiffs.Add { EventName = evName; Side = "1"; Kind1 = kindStr ev1.Layers; Kind2 = "" }
        | None, Some ev2 ->
            eventDiffs.Add { EventName = evName; Side = "2"; Kind1 = ""; Kind2 = kindStr ev2.Layers }
        | Some ev1, Some ev2 ->
            let k1 = kindStr ev1.Layers
            let k2 = kindStr ev2.Layers
            if k1 <> k2 then
                eventDiffs.Add { EventName = evName; Side = "both"; Kind1 = k1; Kind2 = k2 }
        | None, None -> ()

    // Field-centric write profiling: collect ALL writes from both objects, diff by field
    let writes1 = collectObjectWrites graph obj1 chain1 fields1
    let writes2 = collectObjectWrites graph obj2 chain2 fields2
    let fieldWrites = diffFieldWrites writes1 writes2

    {| EventDiffs = eventDiffs |> Seq.toList |> List.sortBy (fun ed -> ed.EventName)
       FieldWrites = fieldWrites |}

/// By-actor impact: who gains/loses/is affected by the parent\u2192child transition.
let diffActorImpact
    (extRefs1: Compute.ScopedAccess list)
    (extRefs2: Compute.ScopedAccess list)
    (fieldWrites: FieldWriteProfile list)
    =
    let writeChangeMap = Dictionary<string * string option, Set<string>>()
    let addWriteSource field key eventName =
        let k = (field, key)
        let existing = if writeChangeMap.ContainsKey k then writeChangeMap.[k] else Set.empty
        writeChangeMap.[k] <- existing |> Set.add eventName
    for p in fieldWrites do
        for w in p.Writes1 do addWriteSource p.RawField p.DsMapKey w.EventName
        for w in p.Writes2 do addWriteSource p.RawField p.DsMapKey w.EventName
    let changedFields = fieldWrites |> List.map (fun p -> p.RawField) |> Set.ofList
    let profileMap = fieldWrites |> List.map (fun p -> p.QualifiedField, p) |> Map.ofList

    let actorEntries1 = extRefs1 |> List.map (fun r -> r.EntryName) |> Set.ofList
    let actorEntries2 = extRefs2 |> List.map (fun r -> r.EntryName) |> Set.ofList
    let lostActorSet   = Set.difference actorEntries1 actorEntries2
    let gainedActorSet = Set.difference actorEntries2 actorEntries1
    let commonActorSet = Set.intersect actorEntries1 actorEntries2

    let buildActorList (externalRefs: Compute.ScopedAccess list) (filterSet: Set<string>) =
        externalRefs
        |> List.filter (fun r -> filterSet.Contains r.EntryName)
        |> List.groupBy (fun r -> r.EntryName, r.OwnerObject)
        |> List.map (fun ((ce, owner), refs) ->
            let fields =
                refs
                |> List.groupBy (fun r ->
                    QualifiedField.fmt (QualifiedField.ofAccess r.Va.Field r.Va.DsMapKey))
                |> List.map (fun (qf, hits) ->
                    let hasR = hits |> List.exists (fun r -> not r.Va.IsWrite)
                    let hasW = hits |> List.exists (fun r -> r.Va.IsWrite)
                    let mode = match hasR, hasW with true, true -> "RW" | true, false -> "R" | false, true -> "W" | _ -> "?"
                    { QualifiedField = qf; AccessMode = mode; WriteSources = [] })
                |> List.sortBy (fun f -> f.QualifiedField)
            { CodeEntry = ce; OwnerObject = owner; Fields = fields })
        |> List.sortBy (fun a -> a.CodeEntry)

    let gainedActors = buildActorList extRefs2 gainedActorSet
    let lostActors   = buildActorList extRefs1 lostActorSet

    // Affected actors: common actors that READ changed fields
    let actorHits = Dictionary<string * string option, ResizeArray<string * Set<string>>>()
    for ref_ in extRefs2 do
        if not ref_.Va.IsWrite && changedFields.Contains ref_.Va.Field && commonActorSet.Contains ref_.EntryName then
            let actorKey = (ref_.EntryName, ref_.OwnerObject)
            if not (actorHits.ContainsKey actorKey) then
                actorHits.[actorKey] <- ResizeArray()
            let qualField, sources =
                let qfStr = QualifiedField.fmt (QualifiedField.ofAccess ref_.Va.Field ref_.Va.DsMapKey)
                match ref_.Va.DsMapKey with
                | Some key ->
                    let sKey = (ref_.Va.Field, Some key)
                    let bKey = (ref_.Va.Field, (None: string option))
                    let s1 = if writeChangeMap.ContainsKey sKey then writeChangeMap.[sKey] else Set.empty
                    let s2 = if writeChangeMap.ContainsKey bKey then writeChangeMap.[bKey] else Set.empty
                    qfStr, Set.union s1 s2
                | None ->
                    let allSrc =
                        writeChangeMap
                        |> Seq.filter (fun kv -> fst kv.Key = ref_.Va.Field)
                        |> Seq.collect (fun kv -> kv.Value)
                        |> Set.ofSeq
                    qfStr, allSrc
            if not sources.IsEmpty then
                actorHits.[actorKey].Add (qualField, sources)

    let annotateSource qf (src: string) =
        if src = "Create_0" then
            match profileMap.TryFind qf with
            | Some p ->
                let expr1 = p.Writes1 |> List.tryFind (fun w -> w.EventName = "Create_0") |> Option.bind (fun w -> w.Expr)
                let expr2 = p.Writes2 |> List.tryFind (fun w -> w.EventName = "Create_0") |> Option.bind (fun w -> w.Expr)
                let v1 = match expr1 with Some e when e <> "" -> sanitizeStr e | _ -> "(unset)"
                let v2 = match expr2 with Some e when e <> "" -> sanitizeStr e | _ -> "(unset)"
                let arrow = "\u2192"
                "Create_0 (value: " + v1 + " " + arrow + " " + v2 + ")"
            | None -> src
        else src

    let affectedActors =
        actorHits
        |> Seq.map (fun kv ->
            let ce, owner = kv.Key
            let fields =
                kv.Value |> Seq.toList
                |> List.groupBy (fun (qf, _) -> qf)
                |> List.map (fun (qf, hits) ->
                    let srcs =
                        hits
                        |> List.collect (fun (_, s) -> s |> Set.toList)
                        |> List.distinct
                        |> List.map (annotateSource qf)
                        |> List.sort
                    { QualifiedField = qf; AccessMode = "R"; WriteSources = srcs })
                |> List.sortBy (fun f -> f.QualifiedField)
            { CodeEntry = ce; OwnerObject = owner; Fields = fields })
        |> Seq.toList
        |> List.sortBy (fun a -> a.CodeEntry)

    {| Gained = gainedActors; Lost = lostActors; Affected = affectedActors |}

/// Dispatch diff: external dispatch references targeting gained/lost ancestors.
let diffDispatches
    (graph: Graph)
    (gainedAncestors: string list)
    (lostAncestors: string list)
    (lineage: Set<string>)
    =
    let toRefs (targetSet: Set<string>) (direction: string) =
        AccessView.buildAccessViewForTargets graph targetSet lineage
        |> List.filter (fun a -> not a.IsInternal)
        |> List.map (fun a ->
            let mechStr =
                match a.Mechanism with
                | AccessView.AccessMechanism.WithBlock       -> "with"
                | AccessView.AccessMechanism.AncestorCheck   -> "object_is_ancestor"
                | AccessView.AccessMechanism.DotRead         -> "DotAccess(R)"
                | AccessView.AccessMechanism.DotWrite        -> "DotAccess(W)"
                | AccessView.AccessMechanism.EventPerform _  -> "epo"
            { Direction = direction; TargetAncestor = a.TargetObject
              CodeEntry = a.CodeEntry; OwnerObject = a.OwnerObject; EventName = a.EventName
              Mechanism = mechStr; Detail = a.Detail })
    let gainedSet = Set.ofList gainedAncestors
    let lostSet   = Set.ofList lostAncestors
    (toRefs gainedSet "gained") @ (toRefs lostSet "lost")
    |> List.sortBy (fun d -> d.Direction, d.Mechanism, d.CodeEntry)

/// Identity dispatch: code that branches on object_index == <asset>.
let detectIdentityDispatches (graph: Graph) (obj1: string) (obj2: string) =
    let idPattern = System.Text.RegularExpressions.Regex(@"object_index\s*==\s*(\w+)|(\w+)\s*==\s*object_index")
    let objIndexToName =
        graph.Objects |> Map.toSeq |> Seq.map (fun (_, o) -> string o.Index, o.Name) |> Map.ofSeq
    let resolveComparedTo (raw: string) =
        match Map.tryFind raw objIndexToName with Some name -> name | None -> raw

    // Only consider identity dispatches comparing against objects
    // in the ancestor chains of obj1/obj2 (the subjects of the diff).
    let chain1 = Graph.ancestorChain graph obj1
    let chain2 = Graph.ancestorChain graph obj2
    let relevantObjects = Set.union (Set.ofList chain1) (Set.ofList chain2)

    let allReachable =
        Select.eval graph (Select.Join(Select.reachableScope obj1, Select.reachableScope obj2))

    allReachable
    |> Set.toList
    |> List.collect (fun entryName ->
        match graph.Entries.TryFind entryName with
        | None -> []
        | Some ce ->
            ce.VarAccesses
            |> List.choose (fun va ->
                va.ConditionContext |> Option.bind (fun cond ->
                    let m = idPattern.Match(cond)
                    if m.Success then
                        let compared = if m.Groups.[1].Success then m.Groups.[1].Value else m.Groups.[2].Value
                        let resolved = resolveComparedTo compared
                        if relevantObjects.Contains resolved then
                            let owner, evName = Graph.resolveEntryInfo graph entryName
                            Some { CodeEntry = entryName; OwnerObject = owner; EventName = evName
                                   ComparedTo = resolved; SourceLine = va.SourceLine; Condition = cond }
                        else None
                    else None)))
    |> List.distinctBy (fun d -> d.CodeEntry, d.ComparedTo)
    |> List.sortBy (fun d -> d.ComparedTo, d.CodeEntry)
