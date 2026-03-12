/// Compare two objects' fields, events, and external dispatch surface.
module GmlAnalyzer.QueryDiff

open System
open System.Collections.Generic
open Underanalyzer.Decompiler.AST
open GmlAnalyzer.Types
open GmlAnalyzer.Analysis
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

type DiffObjectsResult = {
    Object1: string
    Object2: string
    AncestorChain1: string list
    AncestorChain2: string list
    SharedAncestors: string list
    GainedAncestors: string list
    LostAncestors: string list

    // ── Field diff ──
    OnlyInObj1: FieldEntry list
    OnlyInObj2: FieldEntry list
    ValueDiffs: FieldValueDiff list
    CommonFieldCount: int

    // ── Event diff ──
    EventDiffs: EventDiffEntry list
    /// Field writes in new/changed events of obj2 (including ds_map keys)
    EventFieldAssignments: EventFieldAssignment list
    /// Field writes from obj1's events that are lost or overridden by obj2
    LostEventFieldAssignments: EventFieldAssignment list
    /// Fields written by both parent and child in EXT events (child shadows parent)
    ShadowedWrites: ShadowedWriteEntry list

    // ── Actor impact (symmetric: gained / lost / affected) ──
    /// Actors that only target obj2 (not obj1) — new interactions
    GainedActors: ActorImpactEntry list
    /// Actors that only target obj1 (not obj2) — lost interactions
    LostActors: ActorImpactEntry list
    /// Actors in both, touching fields with changed writes
    AffectedActors: ActorImpactEntry list

    // ── Dispatch diff via ancestor chain delta ──
    DispatchDiffs: DispatchDiffRef list
}

/// Get Self writes from a specific event's code entry.
let private getSelfWritesForEvent
    (ctx: AnalysisContext)
    (eventMap: Map<string, EventEntry>)
    (eventName: string)
    : (string * VarAccess) list =
    match eventMap.TryFind eventName with
    | None -> []
    | Some ev ->
        match ctx.EntryIndex.TryFind ev.CodeEntryName with
        | None -> []
        | Some ce ->
            ce.VarAccesses
            |> List.filter (fun va -> va.IsWrite && va.Kind = Self)
            |> List.map (fun va -> ev.CodeEntryName, va)

/// Compare two objects by diffing their field analysis, effective events,
/// and dispatch surface.  Dispatch uses ancestor-chain delta (gained/lost
/// ancestors) so parent→child comparisons produce meaningful results.
/// Actor impact uses a unified by-actor view where value changes count
/// as Create_0 writes and ds_map keys are treated as separate fields.
let analyzeDiffObjects (ctx: AnalysisContext) (obj1: string) (obj2: string)
    : DiffObjectsResult =

    // ── 1. Ancestry ──
    let scope1 = buildTargetScope ctx obj1
    let scope2 = buildTargetScope ctx obj2
    let chain1 = scope1.AncestorChain
    let chain2 = scope2.AncestorChain
    let rev1 = List.rev chain1
    let rev2 = List.rev chain2
    let shared =
        Seq.zip rev1 rev2
        |> Seq.takeWhile (fun (a, b) -> a = b)
        |> Seq.map fst
        |> Seq.toList
        |> List.rev

    let gainedAncestors = Set.difference scope2.AncestorSet scope1.AncestorSet |> Set.toList |> List.sort
    let lostAncestors   = Set.difference scope1.AncestorSet scope2.AncestorSet |> Set.toList |> List.sort

    // ── 2. Field analysis ──
    let fa1 = analyzeFields ctx obj1 System.Int32.MaxValue
    let fa2 = analyzeFields ctx obj2 System.Int32.MaxValue

    let fieldMap1 = fa1.Fields |> List.map (fun fe -> fe.Name, fe) |> Map.ofList
    let fieldMap2 = fa2.Fields |> List.map (fun fe -> fe.Name, fe) |> Map.ofList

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
                    DefaultValue2 = fe2.Canonical.DefaultValue
                }
            else
                commonCount <- commonCount + 1
        | Some fe1, None -> onlyIn1.Add fe1
        | None, Some fe2 -> onlyIn2.Add fe2
        | None, None -> ()

    // ── 3. Effective events diff ──
    let ee1 = analyzeEffectiveEvents ctx obj1
    let ee2 = analyzeEffectiveEvents ctx obj2

    let eventMap1 = ee1.Events |> List.map (fun e -> e.EventName, e) |> Map.ofList
    let eventMap2 = ee2.Events |> List.map (fun e -> e.EventName, e) |> Map.ofList

    let allEventNames =
        Set.union
            (eventMap1 |> Map.toSeq |> Seq.map fst |> Set.ofSeq)
            (eventMap2 |> Map.toSeq |> Seq.map fst |> Set.ofSeq)

    let kindStr (layers: EventLayer list) =
        layers
        |> List.map (fun l ->
            let tag = match l.Kind with Defined -> "DEF" | Overrides -> "OVR" | Extends -> "EXT"
            $"{l.ObjectName}({tag})")
        |> String.concat " → "

    let eventDiffs = ResizeArray<EventDiffEntry>()
    for evName in allEventNames do
        let e1 = eventMap1.TryFind evName
        let e2 = eventMap2.TryFind evName
        match e1, e2 with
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

    // ── 3b. Event field writes: for new/changed events in obj2, find Self writes ──
    //    Includes ds_map key information when statically resolvable.
    let newOrChangedEvents =
        eventDiffs |> Seq.toList |> List.filter (fun ed -> ed.Side = "2" || ed.Side = "both")

    let obj2EventMap =
        ctx.ObjectCodeMapIndex.TryFind obj2
        |> Option.map (fun cm -> cm.Events |> List.map (fun ev -> ev.EventName, ev) |> Map.ofList)
        |> Option.defaultValue Map.empty

    let eventFieldAssignments =
        newOrChangedEvents |> List.collect (fun ed ->
            getSelfWritesForEvent ctx obj2EventMap ed.EventName
            |> List.map (fun (ceName, va) ->
                { EventName = ed.EventName
                  CodeEntry = ceName
                  FieldName = va.Field
                  DsMapKey = va.DsMapKey
                  WrittenExpr = va.WrittenExpr }))

    // ── 3b'. Lost event field writes ──
    //    Only include writes from events where obj2 truly breaks the chain:
    //      - "only in obj1" events (obj2 doesn't have the event at all)
    //      - "changed" events where obj2's topmost layer is Overrides (no event_inherited)
    //    Exclude "changed" events where obj2 Extends — obj1's code still runs via inheritance.

    // Build a set of event names where obj2 breaks the inheritance chain
    let ee2EventMap = ee2.Events |> List.map (fun e -> e.EventName, e) |> Map.ofList
    let chainBrokenEvents =
        eventDiffs |> Seq.toList |> List.filter (fun ed ->
            if ed.Side = "1" then
                true  // event only in obj1 → truly lost
            elif ed.Side = "both" then
                // Check if obj2's own layer (last in list) is Overrides
                match ee2EventMap.TryFind ed.EventName with
                | Some ee ->
                    match ee.Layers with
                    | [] -> true
                    | layers ->
                        let obj2Layer = layers |> List.head  // first = obj2 (target, at top)
                        obj2Layer.Kind = Overrides
                | None -> false
            else false)

    let obj1EventMap =
        ctx.ObjectCodeMapIndex.TryFind obj1
        |> Option.map (fun cm -> cm.Events |> List.map (fun ev -> ev.EventName, ev) |> Map.ofList)
        |> Option.defaultValue Map.empty

    let lostEventFieldAssignments =
        chainBrokenEvents |> List.collect (fun ed ->
            getSelfWritesForEvent ctx obj1EventMap ed.EventName
            |> List.map (fun (ceName, va) ->
                { EventName = ed.EventName
                  CodeEntry = ceName
                  FieldName = va.Field
                  DsMapKey = va.DsMapKey
                  WrittenExpr = va.WrittenExpr }))

    // ── 3b''. Shadowed writes: EXT events where both obj1 and obj2 write the same field ──
    //    In EXT events, obj2 calls event_inherited() so obj1's code still runs,
    //    but obj2 may then overwrite the same field with a different value.
    let chainPreservedEvents =
        eventDiffs |> Seq.toList |> List.filter (fun ed ->
            ed.Side = "both" &&
            match ee2EventMap.TryFind ed.EventName with
            | Some ee ->
                match ee.Layers with
                | [] -> false
                | layers -> (layers |> List.head).Kind = Extends
            | None -> false)

    let shadowedWrites =
        chainPreservedEvents |> List.collect (fun ed ->
            let obj1Writes =
                getSelfWritesForEvent ctx obj1EventMap ed.EventName
                |> List.map (fun (_, va) -> (va.Field, va.DsMapKey), (va.WrittenExpr, va.WrittenAst))
            let obj2Writes =
                getSelfWritesForEvent ctx obj2EventMap ed.EventName
                |> List.map (fun (_, va) -> (va.Field, va.DsMapKey), (va.WrittenExpr, va.WrittenAst))
            // Find fields written by both sides (by unique (field, dsMapKey))
            let obj2Map  = obj2Writes |> Map.ofList
            obj1Writes
            |> List.filter (fun ((f, k), _) -> obj2Map.ContainsKey (f, k))
            |> List.map (fun ((f, k), (parentExpr, parentAst)) ->
                let childExpr, childAst = obj2Map.[(f, k)]
                { EventName = ed.EventName
                  FieldName = f
                  DsMapKey = k
                  ParentExpr = parentExpr
                  ChildExpr = childExpr
                  ParentAst = parentAst
                  ChildAst = childAst })
            // Deduplicate — same (event, field, key) can appear multiple times
            |> List.distinctBy (fun sw -> sw.EventName, sw.FieldName, sw.DsMapKey))

    // ── 3c. Unified write change registry ──
    //    Maps (rawField, dsMapKey) → set of source event names.
    //    Value diffs are treated as Create_0 writes.
    let writeChangeMap = System.Collections.Generic.Dictionary<string * string option, Set<string>>()

    let addWriteSource field key eventName =
        let k = (field, key)
        let existing = if writeChangeMap.ContainsKey k then writeChangeMap.[k] else Set.empty
        writeChangeMap.[k] <- existing |> Set.add eventName

    // Event field writes → source events
    for efa in eventFieldAssignments do
        addWriteSource efa.FieldName efa.DsMapKey efa.EventName

    // Value diffs → Create_0 source (variable_definition level changes)
    for vd in valueDiffs do
        addWriteSource vd.FieldName None "Create_0"

    // Set of raw field names with any write changes
    let changedFields = writeChangeMap.Keys |> Seq.map fst |> Set.ofSeq

    // Value diff lookup for annotating Create_0 sources
    let valueDiffMap =
        valueDiffs |> Seq.toList
        |> List.map (fun vd -> vd.FieldName, vd)
        |> Map.ofList

    // ── 3d. By-actor impact ──
    //    For each external actor, find which changed fields they access.
    //    ds_map keys are treated as separate fields; matching propagates:
    //      - keyed actor ref matches both specific-key and bare-field writes
    //      - bare actor ref matches all writes for that raw field name

    // ── Actor set decomposition: gained / lost / shared ──
    let actorEntries1 = fa1.ExternalRefs |> List.map (fun r -> r.CodeEntry) |> Set.ofList
    let actorEntries2 = fa2.ExternalRefs |> List.map (fun r -> r.CodeEntry) |> Set.ofList
    let lostActorSet   = Set.difference actorEntries1 actorEntries2
    let gainedActorSet = Set.difference actorEntries2 actorEntries1
    let commonActorSet = Set.intersect actorEntries1 actorEntries2

    // Build ActorImpactEntry list from a set of ExternalRefs (no write-source filtering).
    let buildActorList (externalRefs: FieldRef list) (filterSet: Set<string>) : ActorImpactEntry list =
        externalRefs
        |> List.filter (fun r -> filterSet.Contains r.CodeEntry)
        |> List.groupBy (fun r -> r.CodeEntry, r.OwnerObject)
        |> List.map (fun ((ce, owner), refs) ->
            let fields =
                refs
                |> List.groupBy (fun r ->
                    match r.DsMapKey with
                    | Some key -> r.Field + "[\"" + key + "\"]"
                    | None -> r.Field)
                |> List.map (fun (qf, hits) ->
                    let hasR = hits |> List.exists (fun r -> not r.IsWrite)
                    let hasW = hits |> List.exists (fun r -> r.IsWrite)
                    let mode = match hasR, hasW with true, true -> "RW" | true, false -> "R" | false, true -> "W" | _ -> "?"
                    { QualifiedField = qf; AccessMode = mode; WriteSources = [] })
                |> List.sortBy (fun f -> f.QualifiedField)
            { CodeEntry = ce; OwnerObject = owner; Fields = fields })
        |> List.sortBy (fun a -> a.CodeEntry)

    let gainedActors = buildActorList (Seq.toList fa2.ExternalRefs) gainedActorSet
    let lostActors   = buildActorList (Seq.toList fa1.ExternalRefs) lostActorSet

    // ── Affected actors: in both, touching changed fields ──
    let actorHits =
        System.Collections.Generic.Dictionary<string * string option, ResizeArray<string * bool * Set<string>>>()

    for ref_ in fa2.ExternalRefs do
        if changedFields.Contains ref_.Field && commonActorSet.Contains ref_.CodeEntry then
            let actorKey = (ref_.CodeEntry, ref_.OwnerObject)
            if not (actorHits.ContainsKey actorKey) then
                actorHits.[actorKey] <- ResizeArray()

            let qualField, sources =
                match ref_.DsMapKey with
                | Some key ->
                    let sKey = (ref_.Field, Some key)
                    let bKey = (ref_.Field, (None: string option))
                    let s1 = if writeChangeMap.ContainsKey sKey then writeChangeMap.[sKey] else Set.empty
                    let s2 = if writeChangeMap.ContainsKey bKey then writeChangeMap.[bKey] else Set.empty
                    let qf = ref_.Field + "[\"" + key + "\"]"
                    qf, Set.union s1 s2
                | None ->
                    let allSrc =
                        writeChangeMap
                        |> Seq.filter (fun kv -> fst kv.Key = ref_.Field)
                        |> Seq.collect (fun kv -> kv.Value)
                        |> Set.ofSeq
                    ref_.Field, allSrc

            if not sources.IsEmpty then
                actorHits.[actorKey].Add (qualField, ref_.IsWrite, sources)

    // Annotate Create_0 sources with value change detail
    let annotateSource rawField (src: string) =
        if src = "Create_0" then
            match valueDiffMap.TryFind rawField with
            | Some vd ->
                let v1 = if vd.DefaultValue1 <> "" then sanitizeStr vd.DefaultValue1 else "(unset)"
                let v2 = if vd.DefaultValue2 <> "" then sanitizeStr vd.DefaultValue2 else "(unset)"
                let annotation = v1 + " \u2192 " + v2
                "Create_0 (value: " + annotation + ")"
            | None -> src
        else src

    let extractRawField (qualField: string) =
        let idx = qualField.IndexOf('[')
        if idx >= 0 then qualField.[..idx-1] else qualField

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
                    let rawField = extractRawField qf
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

    // ── 4. Dispatch diff via ancestor chain delta ──
    let gainedSet = Set.ofList gainedAncestors
    let lostSet   = Set.ofList lostAncestors
    let lin2      = scope2.LineageSet

    let toDispatchDiffRefs (targetObjs: Set<string>) (direction: string) =
        AccessView.buildAccessViewForTargets ctx targetObjs lin2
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

    let dispatchDiffs =
        (toDispatchDiffRefs gainedSet "gained") @
        (toDispatchDiffRefs lostSet "lost")
        |> List.sortBy (fun d -> d.Direction, d.Mechanism, d.CodeEntry)

    { Object1 = obj1
      Object2 = obj2
      AncestorChain1 = chain1
      AncestorChain2 = chain2
      SharedAncestors = shared
      GainedAncestors = gainedAncestors
      LostAncestors = lostAncestors
      OnlyInObj1 = onlyIn1 |> Seq.toList |> List.sortBy (fun fe -> fe.Name)
      OnlyInObj2 = onlyIn2 |> Seq.toList |> List.sortBy (fun fe -> fe.Name)
      ValueDiffs = valueDiffs |> Seq.toList |> List.sortBy (fun vd -> vd.FieldName)
      CommonFieldCount = commonCount
      EventDiffs = eventDiffs |> Seq.toList |> List.sortBy (fun ed -> ed.EventName)
      EventFieldAssignments = eventFieldAssignments
      LostEventFieldAssignments = lostEventFieldAssignments
      ShadowedWrites = shadowedWrites
      GainedActors = gainedActors
      LostActors = lostActors
      AffectedActors = affectedActors
      DispatchDiffs = dispatchDiffs }

/// Format diff-objects result as text.
let formatDiffObjects (result: DiffObjectsResult) : string =
    let sb = System.Text.StringBuilder()
    let ln (s: string) = sb.AppendLine(s) |> ignore
    let blank () = sb.AppendLine("") |> ignore

    ln (fmtH1 $"Diff: {result.Object1} ←→ {result.Object2}")
    blank ()

    // Ancestry
    let fmtChain c = c |> String.concat " → "
    ln (fmtMeta $"Chain 1 ({result.Object1}): {fmtChain result.AncestorChain1}")
    ln (fmtMeta $"Chain 2 ({result.Object2}): {fmtChain result.AncestorChain2}")
    if not result.SharedAncestors.IsEmpty then
        ln (fmtMeta $"Shared ancestors: {fmtChain result.SharedAncestors}")
    if not result.GainedAncestors.IsEmpty then
        let gained = result.GainedAncestors |> String.concat ", "
        ln (fmtMeta $"GAINED ancestors: {gained}")
    if not result.LostAncestors.IsEmpty then
        let lost = result.LostAncestors |> String.concat ", "
        ln (fmtMeta $"LOST ancestors: {lost}")
    blank ()

    // Field summary
    ln (fmtH2 "Fields")
    ln (fmtItem $"Only in {result.Object1}: {result.OnlyInObj1.Length}")
    ln (fmtItem $"Only in {result.Object2}: {result.OnlyInObj2.Length}")
    ln (fmtItem $"Different defaults: {result.ValueDiffs.Length}")
    ln (fmtItem $"Common (same value): {result.CommonFieldCount}")
    blank ()

    // ── Fields only in obj1 ──
    if not result.OnlyInObj1.IsEmpty then
        ln (fmtH2 $"Only in {result.Object1} ({result.OnlyInObj1.Length})")
        for fe in result.OnlyInObj1 do
            let def = if fe.Canonical.DefaultValue <> "" then $" = {sanitizeStr fe.Canonical.DefaultValue}" else ""
            let src = fe.Canonical.DeclaredIn
            ln (fmtItem $"{fe.Name}{def}  (from {src})")
        blank ()

    // ── Fields only in obj2 ──
    if not result.OnlyInObj2.IsEmpty then
        ln (fmtH2 $"Only in {result.Object2} ({result.OnlyInObj2.Length})")
        for fe in result.OnlyInObj2 do
            let def = if fe.Canonical.DefaultValue <> "" then $" = {sanitizeStr fe.Canonical.DefaultValue}" else ""
            let src = fe.Canonical.DeclaredIn
            ln (fmtItem $"{fe.Name}{def}  (from {src})")
        blank ()

    // ── Value changes (simplified — actor detail in By-Actor section) ──
    if not result.ValueDiffs.IsEmpty then
        ln (fmtH2 $"Value Changes ({result.ValueDiffs.Length})")
        for vd in result.ValueDiffs do
            let v1 = if vd.DefaultValue1 <> "" then sanitizeStr vd.DefaultValue1 else "(unset)"
            let v2 = if vd.DefaultValue2 <> "" then sanitizeStr vd.DefaultValue2 else "(unset)"
            ln (fmtItem $"{vd.FieldName}:  {v1} \u2192 {v2}")
        blank ()

    // ── Event diffs ──
    if not result.EventDiffs.IsEmpty then
        let onlyIn1 = result.EventDiffs |> List.filter (fun e -> e.Side = "1")
        let onlyIn2 = result.EventDiffs |> List.filter (fun e -> e.Side = "2")
        let inBoth  = result.EventDiffs |> List.filter (fun e -> e.Side = "both")

        ln (fmtH2 $"Event Differences ({result.EventDiffs.Length})")
        blank ()

        if not onlyIn1.IsEmpty then
            ln (fmtLabel $"Only in {result.Object1}:")
            for e in onlyIn1 do
                ln (fmtSubItem $"{e.EventName}:  {e.Kind1}")

        if not onlyIn2.IsEmpty then
            ln (fmtLabel $"Only in {result.Object2}:")
            for e in onlyIn2 do
                ln (fmtSubItem $"{e.EventName}:  {e.Kind2}")

        if not inBoth.IsEmpty then
            ln (fmtLabel "Changed implementation:")
            for e in inBoth do
                ln (fmtSubItem $"{e.EventName}:")
                ln (fmtSubSubItem $"{result.Object1}: {e.Kind1}")
                ln (fmtSubSubItem $"{result.Object2}: {e.Kind2}")
        blank ()

    // ── New event field writes (with ds_map keys) ──
    if not result.EventFieldAssignments.IsEmpty then
        ln (fmtH2 $"New Event Field Writes ({result.EventFieldAssignments.Length} assignments)")
        let byEvent = result.EventFieldAssignments |> List.groupBy (fun a -> a.EventName) |> List.sortBy fst
        for evName, assigns in byEvent do
            ln (fmtLabel $"{evName}:")
            for a in assigns do
                let fieldStr =
                    match a.DsMapKey with
                    | Some key -> a.FieldName + "[\"" + key + "\"]"
                    | None -> a.FieldName
                let expr = a.WrittenExpr |> Option.map (fun e -> " := " + sanitizeStr e) |> Option.defaultValue ""
                ln (fmtSubItem $"{fieldStr}{expr}")
        blank ()

    // ── Lost event field writes ──
    if not result.LostEventFieldAssignments.IsEmpty then
        ln (fmtH2 $"Lost Event Field Writes ({result.LostEventFieldAssignments.Length} assignments)")
        let byEvent = result.LostEventFieldAssignments |> List.groupBy (fun a -> a.EventName) |> List.sortBy fst
        for evName, assigns in byEvent do
            ln (fmtLabel $"{evName}:")
            for a in assigns do
                let fieldStr =
                    match a.DsMapKey with
                    | Some key -> a.FieldName + "[\"" + key + "\"]"
                    | None -> a.FieldName
                let expr = a.WrittenExpr |> Option.map (fun e -> " := " + sanitizeStr e) |> Option.defaultValue ""
                ln (fmtSubItem $"{fieldStr}{expr}")
        blank ()

    // Shadowed writes (EXT events: both parent and child write)
    if not result.ShadowedWrites.IsEmpty then
        let isNoop (sw: ShadowedWriteEntry) =
            // Prefer AST structural comparison; fall back to string if AST unavailable
            match sw.ParentAst, sw.ChildAst with
            | Some pa, Some ca -> astEqual pa ca
            | None, None ->
                match sw.ParentExpr, sw.ChildExpr with
                | Some p, Some c -> sanitizeStr p = sanitizeStr c
                | None, None -> true
                | _ -> false
            | _ -> false
        let real  = result.ShadowedWrites |> List.filter (fun sw -> not (isNoop sw))
        let noops = result.ShadowedWrites |> List.filter isNoop
        ln (fmtH2 $"Shadowed Writes in EXT Events ({result.ShadowedWrites.Length}: {real.Length} real, {noops.Length} noop)")
        ln (fmtItem "(parent's write runs via event_inherited, then child overwrites)")
        blank ()
        let fmtShadowGroup (entries: ShadowedWriteEntry list) =
            let byEvent = entries |> List.groupBy (fun sw -> sw.EventName) |> List.sortBy fst
            for evName, evEntries in byEvent do
                ln (fmtLabel $"{evName}:")
                for sw in evEntries do
                    let fieldStr =
                        match sw.DsMapKey with
                        | Some key -> sw.FieldName + "[\"" + key + "\"]"
                        | None -> sw.FieldName
                    let pExpr = sw.ParentExpr |> Option.map sanitizeStr |> Option.defaultValue "?"
                    let cExpr = sw.ChildExpr  |> Option.map sanitizeStr |> Option.defaultValue "?"
                    ln (fmtSubItem $"{fieldStr}:  parent := {pExpr}  →  child := {cExpr}")
        if not real.IsEmpty then
            ln (fmtH3 $"Real overrides ({real.Length}):")
            fmtShadowGroup real
        if not noops.IsEmpty then
            ln (fmtH3 $"Noop ({noops.Length} — same value, safe to ignore):")
            fmtShadowGroup noops
        blank ()

    // External actors: gained / lost / affected
    let fmtActorSection (title: string) (actors: ActorImpactEntry list) (showSources: bool) =
        if not actors.IsEmpty then
            ln (fmtH2 $"{title} ({actors.Length} actors)")
            for ai in actors do
                ln (fmtItem $"{fmtEntryCtx ai.CodeEntry ai.OwnerObject None}:")
                for f in ai.Fields do
                    if showSources && not f.WriteSources.IsEmpty then
                        let srcs = f.WriteSources |> String.concat ", "
                        ln (fmtSubItem $"{f.QualifiedField} [{f.AccessMode}]  \u2190 {srcs}")
                    else
                        ln (fmtSubItem $"{f.QualifiedField} [{f.AccessMode}]")
            blank ()

    fmtActorSection "Gained External Actors" result.GainedActors false
    fmtActorSection "Lost External Actors" result.LostActors false
    fmtActorSection "Affected External Actors" result.AffectedActors true

    // Dispatch diff
    if not result.DispatchDiffs.IsEmpty then
        let gained = result.DispatchDiffs |> List.filter (fun d -> d.Direction = "gained")
        let lost   = result.DispatchDiffs |> List.filter (fun d -> d.Direction = "lost")

        ln (fmtH2 $"Dispatch Diff ({result.DispatchDiffs.Length}: +{gained.Length} / -{lost.Length})")
        blank ()

        if not gained.IsEmpty then
            let gainedAnc = result.GainedAncestors |> String.concat ", "
            ln (fmtH3 $"GAINED (ancestors: {gainedAnc}):")
            let byMech = gained |> List.groupBy (fun d -> d.Mechanism) |> List.sortBy fst
            for mech, refs in byMech do
                ln (fmtItem $"{mech} ({refs.Length}):")
                for d in refs do
                    ln (fmtSubItem $"{fmtEntryCtx d.CodeEntry d.OwnerObject d.EventName}")
                    ln (fmtSubSubItem $"\u2192 {d.TargetAncestor}: {d.Detail}")

        if not lost.IsEmpty then
            let lostAnc = result.LostAncestors |> String.concat ", "
            ln (fmtH3 $"LOST (ancestors: {lostAnc}):")
            let byMech = lost |> List.groupBy (fun d -> d.Mechanism) |> List.sortBy fst
            for mech, refs in byMech do
                ln (fmtItem $"{mech} ({refs.Length}):")
                for d in refs do
                    ln (fmtSubItem $"{fmtEntryCtx d.CodeEntry d.OwnerObject d.EventName}")
                    ln (fmtSubSubItem $"\u2192 {d.TargetAncestor}: {d.Detail}")
        blank ()

    elif not result.GainedAncestors.IsEmpty || not result.LostAncestors.IsEmpty then
        ln (fmtH2 "Dispatch Diff")
        ln (fmtItem "No external dispatch refs targeting gained/lost ancestors.")
        blank ()

    sb.ToString()
