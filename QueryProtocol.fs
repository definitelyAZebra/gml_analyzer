/// Protocol signature extraction and event protocol matrix.
module GmlAnalyzer.QueryProtocol

open System
open System.Collections.Generic
open GmlAnalyzer.Types
open GmlAnalyzer.Graph
open GmlAnalyzer.Select
open GmlAnalyzer.Primitives
open GmlAnalyzer.Fmt

// ═══════════════════════════════════════════════════════════════════
// P1. QUERY: Protocol Signature Extraction
// ═══════════════════════════════════════════════════════════════════
//
// Every with(obj) block or DotAccess cluster implicitly asserts a
// structural interface on the target. This query extracts those
// implicit protocols, dedupes by field-set signature, and reports
// which objects implement each protocol and who consumes it.

/// Target layer classification for a protocol.
type TargetLayer =
    | Base          // with-target is the target object itself (or its ancestors)
    | Subclass of string list  // with-targets are specific descendant(s)

/// An implicit protocol extracted from access-pattern deduplication.
type ImplicitProtocol = {
    /// Auto-generated name or empty (caller can assign a human name later).
    Name: string
    /// Canonical field-set signature (sorted).
    Fields: FieldSig list
    /// Code entries that assert this exact signature.
    Consumers: string list
    /// For each field, the object that first declares it (or "builtin" / "ds_map key").
    FieldOrigins: (string * string) list
    /// Which layer of the hierarchy this protocol targets.
    Layer: TargetLayer
}

/// Extract implicit protocols via Graph + Select + Compute.
let analyzeProtocols (graph: Graph) (targetObject: string) : ImplicitProtocol list =
    let ancestorSet, chain, allSites = collectAccessSitesForLineage graph targetObject
    let lineageSet = Select.eval graph (Select.lineage targetObject)

    let nonBuiltinSites =
        allSites |> List.filter (fun s -> not s.IsBuiltin)

    let signatures = extractSignatures nonBuiltinSites
    let grouped = groupIntoProtocols signatures

    let allFieldNames =
        grouped |> Seq.collect (fun p -> p.Fields |> Seq.map (fun f -> f.Field)) |> Seq.distinct
    let origins = resolveFieldOrigins graph chain lineageSet allFieldNames

    let protocols =
        grouped
        |> List.map (fun p ->
            let targetsUsed =
                nonBuiltinSites
                |> List.filter (fun s -> p.Consumers |> List.contains s.Sa.EntryName)
                |> List.map (fun s -> s.TargetType)
                |> List.distinct

            let layer =
                let subclassTargets =
                    targetsUsed |> List.filter (fun t -> not (ancestorSet.Contains t))
                if subclassTargets.IsEmpty then Base
                else Subclass subclassTargets

            let fieldOrigins =
                p.Fields |> List.map (fun f -> f.Field, origins |> Map.tryFind f.Field |> Option.defaultValue "(?)")

            { Name = ""
              Fields = p.Fields
              Consumers = p.Consumers
              FieldOrigins = fieldOrigins
              Layer = layer })
        |> List.filter (fun p -> p.Fields.Length >= 2)

    protocols

// ═══════════════════════════════════════════════════════════════════
// P3. QUERY: Event Protocol Matrix
// ═══════════════════════════════════════════════════════════════════
//
// Classifies each event as Public/Private/Abstract/Virtual based on
// who calls it (internal EP vs external EPO) and override patterns.

/// Classification of an event's API role.
type EventRole =
    | PublicAPI    // Called externally via EPO
    | Private     // Only called internally via EP
    | Abstract    // Overridden in all subclasses (must-implement)
    | Virtual     // Overridden in some subclasses
    | Leaf        // No override, no external dispatch
    | Inherited   // Not defined on target, only on ancestor

type EventProtocolEntry = {
    EventName: string
    /// Object that defines this event (may be ancestor).
    DefinedIn: string
    Role: EventRole
    /// Code entries that call this event via event_perform (internal).
    InternalCallers: string list
    /// Code entries that call this event via event_perform_object (external).
    ExternalCallers: string list
    /// Subclasses that override this event.
    Overrides: string list
    /// Whether this event calls event_inherited().
    CallsInherited: bool
}


/// Analyze the event protocol matrix via Graph + Select.
let analyzeEventProtocol (graph: Graph) (targetObject: string) (chain: string list) : EventProtocolEntry list =
    let ancestorList = chain
    let descSet = Select.eval graph (Select.allDescendants targetObject)
    let lineageSet = Set.union (Set.ofList ancestorList) descSet

    // Collect all events along the ancestor chain (effective events).
    let eventToDef = Dictionary<string, string>()
    for obj in ancestorList |> List.rev do
        for ev in Graph.objectEvents graph obj do
            eventToDef.[ev.EventName] <- obj

    // For each event, find overrides in descendants.
    let eventOverrides = Dictionary<string, ResizeArray<string>>()
    for obj in descSet do
        if obj <> targetObject then
            for ev in Graph.objectEvents graph obj do
                let lst =
                    match eventOverrides.TryGetValue(ev.EventName) with
                    | true, l -> l
                    | _ ->
                        let a = ResizeArray<string>()
                        eventOverrides.[ev.EventName] <- a
                        a
                lst.Add(obj)

    let matchCandidates = EventAlgebra.matchCandidates
    let matchesEvent = EventAlgebra.matchesEvent

    let entries =
        eventToDef
        |> Seq.map (fun kv ->
            let eventName = kv.Key
            let definedIn = kv.Value

            // Find internal callers (event_perform in lineage) via EP reverse edges.
            let candidates = matchCandidates eventName
            let intCallers =
                if candidates.IsEmpty then []
                else
                    candidates
                    |> List.collect (fun (t, s) ->
                        Graph.neighbors EP Rev $"{t}:{s}" graph)
                    |> List.distinct
                    |> List.filter (fun entryName ->
                        graph.EntryOwner.TryFind entryName
                        |> Option.exists (fun obj -> lineageSet.Contains obj))

            // Find external callers (EPO targeting lineage objects).
            let extCallers =
                if candidates.IsEmpty then []
                else
                    lineageSet
                    |> Set.toList
                    |> List.collect (fun objName ->
                        Graph.neighbors EPO Rev objName graph
                        |> List.choose (fun entryName ->
                            graph.Entries.TryFind entryName
                            |> Option.bind (fun ce ->
                                ce.EventPerformObjects
                                |> List.tryFind (fun epo ->
                                    epo.ObjectName = objName
                                    && matchesEvent epo.EventType epo.EventSubtype candidates)
                                |> Option.map (fun _ -> entryName))))
                    |> List.distinct
                    |> List.filter (fun entryName ->
                        let owner = graph.EntryOwner.TryFind entryName |> Option.defaultValue ""
                        not (lineageSet.Contains owner))

            let overrides =
                match eventOverrides.TryGetValue(eventName) with
                | true, l -> l |> Seq.distinct |> Seq.sort |> Seq.toList
                | _ -> []

            let callsInherited =
                let targetEntry = $"gml_Object_{targetObject}_{eventName}"
                match graph.Entries.TryFind targetEntry with
                | Some ce -> ce.HasEventInherited
                | None -> false

            let directChildren =
                match graph.Objects.TryFind targetObject with
                | Some o -> o.Children |> Set.ofList
                | None -> Set.empty

            let role =
                if definedIn <> targetObject && definedIn <> "" then
                    Inherited
                elif not extCallers.IsEmpty then
                    PublicAPI
                elif not overrides.IsEmpty && directChildren.Count > 0
                     && overrides |> List.forall (fun o -> directChildren.Contains o || descSet.Contains o)
                     && directChildren |> Set.forall (fun ch -> overrides |> List.contains ch) then
                    Abstract
                elif not overrides.IsEmpty then
                    Virtual
                elif not intCallers.IsEmpty then
                    Private
                else
                    Leaf

            { EventName = eventName
              DefinedIn = definedIn
              Role = role
              InternalCallers = intCallers |> List.sort
              ExternalCallers = extCallers |> List.sort
              Overrides = overrides
              CallsInherited = callsInherited })
        |> Seq.sortBy (fun e -> e.EventName)
        |> Seq.toList

    entries
