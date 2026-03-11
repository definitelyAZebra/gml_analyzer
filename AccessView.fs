/// Materialized view of **all** external and internal references targeting
/// a given object's lineage.
///
/// Three specialized queries in Query.fs (analyzeWithConsumers,
/// analyzeEventPerformCross, analyzeAncestorDispatchers) each traverse the
/// same data — WithEdgeIndex, CodeEntries, AncestorCheckIndex — looking for
/// references that target members of the lineage.  This module performs that
/// traversal once and classifies every hit, producing a flat table that the
/// queries can project / filter without re-scanning.
module GmlAnalyzer.AccessView

open GmlAnalyzer.Types
open GmlAnalyzer.Analysis


// ═══════════════════════════════════════════════════════════════════
// 1. TYPES
// ═══════════════════════════════════════════════════════════════════

/// Classification of how a code entry references a lineage member.
[<RequireQualifiedAccess>]
type AccessMechanism =
    /// ``with(obj) { … }``
    | WithBlock
    /// ``… = obj.field`` (read)
    | DotRead
    /// ``obj.field = …`` (write)
    | DotWrite
    /// ``event_perform_object(obj, type, sub)``
    | EventPerform of eventType: string * eventSubtype: string
    /// ``object_is_ancestor(obj, …)``
    | AncestorCheck

/// A single classified reference to a lineage member.
type ClassifiedAccess = {
    CodeEntry:    string
    OwnerObject:  string option
    EventName:    string option
    Mechanism:    AccessMechanism
    /// Which lineage member is referenced.
    TargetObject: string
    /// Context-specific detail (field expression, epo args, …).
    Detail:       string
    /// Is the caller also inside the lineage?
    IsInternal:   bool
}

/// Complete materialized view for a target object.
type LineageAccessView = {
    TargetObject: string
    Lineage:      Set<string>
    Accesses:     ClassifiedAccess list
}


// ═══════════════════════════════════════════════════════════════════
// 2. BUILDER
// ═══════════════════════════════════════════════════════════════════

/// Build a list of classified accesses targeting any object in targetSet.
/// internalSet determines which owning objects are considered "internal".
let buildAccessViewForTargets
    (ctx: AnalysisContext)
    (targetSet: Set<string>)
    (internalSet: Set<string>)
    : ClassifiedAccess list =

    let acc = ResizeArray<ClassifiedAccess>()

    let isInternal (owner: string option) =
        match owner with Some o -> internalSet.Contains o | None -> false

    let mkAccess entryName mech target detail =
        let owner, ev = resolveEntryInfo ctx entryName
        { CodeEntry    = entryName
          OwnerObject  = owner
          EventName    = ev
          Mechanism    = mech
          TargetObject = target
          Detail       = detail
          IsInternal   = isInternal owner }

    // (1) with(obj) blocks — from pre-built index
    for objName in targetSet do
        match ctx.WithEdgeIndex.TryFind objName with
        | Some entries ->
            for entryName in entries do
                acc.Add(mkAccess entryName AccessMechanism.WithBlock objName objName)
        | None -> ()

    // (2) DotAccess — from pre-built index
    for objName in targetSet do
        match ctx.DotAccessByTarget.TryFind objName with
        | Some entries ->
            for entryName, va in entries do
                let mech = if va.IsWrite then AccessMechanism.DotWrite else AccessMechanism.DotRead
                let detail =
                    if va.IsWrite then
                        va.WrittenExpr
                        |> Option.map (fun e -> $"{objName}.{va.Field} := {e}")
                        |> Option.defaultValue $"{objName}.{va.Field}"
                    else
                        va.ReadContext
                        |> Option.map (fun c -> $"{objName}.{va.Field} in {c}")
                        |> Option.defaultValue $"{objName}.{va.Field}"
                acc.Add(mkAccess entryName mech objName detail)
        | None -> ()

    // (3) EventPerformObject — from pre-built index
    for objName in targetSet do
        match ctx.EPOByTarget.TryFind objName with
        | Some entries ->
            for entryName, epo in entries do
                let mech = AccessMechanism.EventPerform(epo.EventType, epo.EventSubtype)
                let detail = $"event_perform_object({epo.ObjectName}, {epo.EventType}, {epo.EventSubtype})"
                acc.Add(mkAccess entryName mech epo.ObjectName detail)
        | None -> ()

    // (4) object_is_ancestor checks — from pre-built index
    for objName in targetSet do
        match ctx.AncestorCheckIndex.TryFind objName with
        | Some entries ->
            for entryName in entries do
                acc.Add(mkAccess entryName AccessMechanism.AncestorCheck objName objName)
        | None -> ()

    acc
    |> Seq.distinctBy (fun a -> a.CodeEntry, a.Mechanism, a.Detail)
    |> Seq.toList
    |> List.sortBy (fun a -> a.TargetObject, a.CodeEntry)

/// Build a complete access view for the given target object.
/// Scans all four reference mechanisms in a single pass.
let buildAccessView (ctx: AnalysisContext) (targetObject: string) : LineageAccessView =
    let lin = (buildTargetScope ctx targetObject).LineageSet
    let accesses = buildAccessViewForTargets ctx lin lin
    { TargetObject = targetObject
      Lineage      = lin
      Accesses     = accesses }


// ═══════════════════════════════════════════════════════════════════
// 3. FILTER COMBINATORS
// ═══════════════════════════════════════════════════════════════════

/// Keep only with-block references.
let withBlocks (view: LineageAccessView) =
    view.Accesses |> List.filter (fun a ->
        match a.Mechanism with AccessMechanism.WithBlock -> true | _ -> false)

/// Keep only event_perform_object references.
let eventPerforms (view: LineageAccessView) =
    view.Accesses |> List.filter (fun a ->
        match a.Mechanism with AccessMechanism.EventPerform _ -> true | _ -> false)

/// Keep only external references (caller not in lineage).
let externalOnly (accesses: ClassifiedAccess list) =
    accesses |> List.filter (fun a -> not a.IsInternal)
