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

/// A field assignment in a new/changed event implementation.
type EventFieldAssignment = {
    EventName: string
    CodeEntry: string
    FieldName: string
    DsMapKey: string option
    WrittenExpr: string option
}

/// A field written by both parent (obj1) and child (obj2) in an EXT event.
/// The child's write may shadow/override the parent's value.
type ShadowedWriteEntry = {
    EventName: string
    FieldName: string
    DsMapKey: string option
    ParentExpr: string option
    ChildExpr: string option
    /// AST node of the parent's written expression.
    ParentAst: IExpressionNode option
    /// AST node of the child's written expression.
    ChildAst: IExpressionNode option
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

/// Get Self writes from a specific event's code entry via Graph.
let private getSelfWritesForEvent
    (graph: Graph)
    (eventMap: Map<string, EventEntry>)
    (eventName: string)
    : (string * VarAccess) list =
    match eventMap.TryFind eventName with
    | None -> []
    | Some ev ->
        match graph.Entries.TryFind ev.CodeEntryName with
        | None -> []
        | Some ce ->
            ce.VarAccesses
            |> List.filter (fun va -> va.IsWrite && va.Kind = Self)
            |> List.map (fun va -> ev.CodeEntryName, va)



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
    let lineage1 = Select.eval graph (Select.lineage obj1)
    let lineage2 = Select.eval graph (Select.lineage obj2)
    let fields1, _, extRefs1 = analyzeFields graph obj1 chain1 lineage1 Int32.MaxValue
    let fields2, _, extRefs2 = analyzeFields graph obj2 chain2 lineage2 Int32.MaxValue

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
       ExtRefs1 = extRefs1; ExtRefs2 = extRefs2; Lineage2 = lineage2 |}

/// Event comparison + field writes in new/changed events + shadowed writes.
let diffEvents (graph: Graph) (obj1: string) (obj2: string) =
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

    // New/changed event field writes for obj2
    let newOrChangedEvents =
        eventDiffs |> Seq.toList |> List.filter (fun ed -> ed.Side = "2" || ed.Side = "both")
    let obj2EventMap =
        Graph.objectEvents graph obj2
        |> List.map (fun ev -> ev.EventName, ev) |> Map.ofList
    let assignments =
        newOrChangedEvents |> List.collect (fun ed ->
            getSelfWritesForEvent graph obj2EventMap ed.EventName
            |> List.map (fun (ceName, va) ->
                { EventName = ed.EventName; CodeEntry = ceName; FieldName = va.Field
                  DsMapKey = va.DsMapKey; WrittenExpr = va.WrittenExpr }))

    // Lost event field writes (events only in obj1 or overridden in obj2)
    let ee2EventMap = events2 |> List.map (fun e -> e.EventName, e) |> Map.ofList
    let chainBrokenEvents =
        eventDiffs |> Seq.toList |> List.filter (fun ed ->
            if ed.Side = "1" then true
            elif ed.Side = "both" then
                match ee2EventMap.TryFind ed.EventName with
                | Some ee ->
                    match ee.Layers with
                    | [] -> true
                    | layers -> (List.head layers).Kind = Overrides
                | None -> false
            else false)
    let obj1EventMap =
        Graph.objectEvents graph obj1
        |> List.map (fun ev -> ev.EventName, ev) |> Map.ofList
    let lostAssignments =
        chainBrokenEvents |> List.collect (fun ed ->
            getSelfWritesForEvent graph obj1EventMap ed.EventName
            |> List.map (fun (ceName, va) ->
                { EventName = ed.EventName; CodeEntry = ceName; FieldName = va.Field
                  DsMapKey = va.DsMapKey; WrittenExpr = va.WrittenExpr }))

    // Shadowed writes: EXT events where both parent and child write the same field
    let chainPreservedEvents =
        eventDiffs |> Seq.toList |> List.filter (fun ed ->
            ed.Side = "both" &&
            match ee2EventMap.TryFind ed.EventName with
            | Some ee ->
                match ee.Layers with
                | [] -> false
                | layers -> (List.head layers).Kind = Extends
            | None -> false)
    let shadowedWrites =
        chainPreservedEvents |> List.collect (fun ed ->
            let obj1Writes =
                getSelfWritesForEvent graph obj1EventMap ed.EventName
                |> List.map (fun (_, va) -> (va.Field, va.DsMapKey), (va.WrittenExpr, va.WrittenAst))
            let obj2Writes =
                getSelfWritesForEvent graph obj2EventMap ed.EventName
                |> List.map (fun (_, va) -> (va.Field, va.DsMapKey), (va.WrittenExpr, va.WrittenAst))
            let obj2Map = obj2Writes |> Map.ofList
            obj1Writes
            |> List.filter (fun ((f, k), _) -> obj2Map.ContainsKey (f, k))
            |> List.map (fun ((f, k), (parentExpr, parentAst)) ->
                let childExpr, childAst = obj2Map.[(f, k)]
                { EventName = ed.EventName; FieldName = f; DsMapKey = k
                  ParentExpr = parentExpr; ChildExpr = childExpr
                  ParentAst = parentAst; ChildAst = childAst })
            |> List.distinctBy (fun sw -> sw.EventName, sw.FieldName, sw.DsMapKey))

    {| EventDiffs = eventDiffs |> Seq.toList |> List.sortBy (fun ed -> ed.EventName)
       Assignments = assignments
       LostAssignments = lostAssignments
       ShadowedWrites = shadowedWrites |}

/// By-actor impact: who gains/loses/is affected by the parent\u2192child transition.
let diffActorImpact
    (extRefs1: Compute.ScopedAccess list)
    (extRefs2: Compute.ScopedAccess list)
    (eventFieldAssignments: EventFieldAssignment list)
    (valueDiffs: FieldValueDiff list)
    =
    let writeChangeMap = Dictionary<string * string option, Set<string>>()
    let addWriteSource field key eventName =
        let k = (field, key)
        let existing = if writeChangeMap.ContainsKey k then writeChangeMap.[k] else Set.empty
        writeChangeMap.[k] <- existing |> Set.add eventName
    for efa in eventFieldAssignments do
        addWriteSource efa.FieldName efa.DsMapKey efa.EventName
    for vd in valueDiffs do
        addWriteSource vd.FieldName None "Create_0"
    let changedFields = writeChangeMap.Keys |> Seq.map fst |> Set.ofSeq
    let valueDiffMap = valueDiffs |> List.map (fun vd -> vd.FieldName, vd) |> Map.ofList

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

    // Affected actors: common actors that touch changed fields
    let actorHits = Dictionary<string * string option, ResizeArray<string * bool * Set<string>>>()
    for ref_ in extRefs2 do
        if changedFields.Contains ref_.Va.Field && commonActorSet.Contains ref_.EntryName then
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
                actorHits.[actorKey].Add (qualField, ref_.Va.IsWrite, sources)

    let annotateSource rawField (src: string) =
        if src = "Create_0" then
            match valueDiffMap.TryFind rawField with
            | Some vd ->
                let v1 = if vd.DefaultValue1 <> "" then sanitizeStr vd.DefaultValue1 else "(unset)"
                let v2 = if vd.DefaultValue2 <> "" then sanitizeStr vd.DefaultValue2 else "(unset)"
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
                |> List.groupBy (fun (qf, _, _) -> qf)
                |> List.map (fun (qf, hits) ->
                    let hasR = hits |> List.exists (fun (_, w, _) -> not w)
                    let hasW = hits |> List.exists (fun (_, w, _) -> w)
                    let mode = match hasR, hasW with true, true -> "RW" | true, false -> "R" | false, true -> "W" | _ -> "?"
                    let rawField = QualifiedField.rawField (QualifiedField.parse qf)
                    let srcs =
                        hits
                        |> List.collect (fun (_, _, s) -> s |> Set.toList)
                        |> List.distinct
                        |> List.map (annotateSource rawField)
                        |> List.sort
                    { QualifiedField = qf; AccessMode = mode; WriteSources = srcs })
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
                        let owner, evName = Graph.resolveEntryInfo graph entryName
                        Some { CodeEntry = entryName; OwnerObject = owner; EventName = evName
                               ComparedTo = resolved; SourceLine = va.SourceLine; Condition = cond }
                    else None)))
    |> List.distinctBy (fun d -> d.CodeEntry, d.ComparedTo)
    |> List.sortBy (fun d -> d.ComparedTo, d.CodeEntry)
