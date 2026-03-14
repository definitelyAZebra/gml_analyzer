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
open GmlAnalyzer.Graph
open GmlAnalyzer.Select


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


// ═══════════════════════════════════════════════════════════════════
// 2. BUILDER — Graph + Select
// ═══════════════════════════════════════════════════════════════════

/// Build access view for a specific set of target objects.
/// Used by diff-objects for dispatch diff (gained/lost ancestors).
let buildAccessViewForTargets
    (graph: Graph) (targetSet: Set<string>) (internalSet: Set<string>)
    : ClassifiedAccess list =
    let acc = ResizeArray<ClassifiedAccess>()

    let isInternal (owner: string option) =
        match owner with Some o -> internalSet.Contains o | None -> false

    let mkAccess entryName mech target detail =
        let owner, eventName = Graph.resolveEntryInfo graph entryName
        { CodeEntry    = entryName
          OwnerObject  = owner
          EventName    = eventName
          Mechanism    = mech
          TargetObject = target
          Detail       = detail
          IsInternal   = isInternal owner }

    for objName in targetSet do
        for entryName in Graph.neighbors With Rev objName graph do
            acc.Add(mkAccess entryName AccessMechanism.WithBlock objName objName)

        for entryName in Graph.neighbors EdgeLabel.DotAccess Rev objName graph do
            match graph.Entries.TryFind entryName with
            | Some ce ->
                for va in ce.VarAccesses do
                    if va.Kind = AccessKind.DotAccess && va.TargetObj = Some objName then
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

        for entryName in Graph.neighbors EPO Rev objName graph do
            match graph.Entries.TryFind entryName with
            | Some ce ->
                for epo in ce.EventPerformObjects do
                    if epo.ObjectName = objName then
                        let mech = AccessMechanism.EventPerform(epo.EventType, epo.EventSubtype)
                        let detail = $"event_perform_object({epo.ObjectName}, {epo.EventType}, {epo.EventSubtype})"
                        acc.Add(mkAccess entryName mech epo.ObjectName detail)
            | None -> ()

        for entryName in Graph.neighbors AncestorCheck Rev objName graph do
            acc.Add(mkAccess entryName AccessMechanism.AncestorCheck objName objName)

    acc
    |> Seq.distinctBy (fun a -> a.CodeEntry, a.Mechanism, a.Detail)
    |> Seq.toList
    |> List.sortBy (fun a -> a.TargetObject, a.CodeEntry)

/// Convenience wrapper: scans lineageSet and uses it for internal classification.
let buildAccessView (graph: Graph) (_targetObject: string) (lineageSet: Set<string>) =
    buildAccessViewForTargets graph lineageSet lineageSet
