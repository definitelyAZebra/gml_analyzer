/// Protocol signature extraction and event protocol matrix.
module GmlAnalyzer.QueryProtocol

open System
open System.Collections.Generic
open GmlAnalyzer.Types
open GmlAnalyzer.Analysis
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

/// A single field access within a protocol (direction matters).
type ProtoFieldAccess = {
    Field: string
    HasRead: bool
    HasWrite: bool
}

/// Target layer classification for a protocol.
type TargetLayer =
    | Base          // with-target is the target object itself (or its ancestors)
    | Subclass of string list  // with-targets are specific descendant(s)

/// An implicit protocol extracted from access-pattern deduplication.
type ImplicitProtocol = {
    /// Auto-generated name or empty (caller can assign a human name later).
    Name: string
    /// Canonical field-set signature (sorted).
    Fields: ProtoFieldAccess list
    /// Code entries that assert this exact signature.
    Consumers: string list
    /// For each field, the object that first declares it (or "builtin" / "ds_map key").
    FieldOrigins: (string * string) list
    /// Which layer of the hierarchy this protocol targets.
    Layer: TargetLayer
}

type ProtocolAnalysisResult = {
    TargetObject: string
    TotalWithBlocks: int
    TotalDotAccessSites: int
    ResolvedSites: int
    Protocols: ImplicitProtocol list
}

/// Extract implicit protocols from with-blocks, dot-access sites,
/// and transitive call chains that target the given object's lineage.
///
/// Delegates to Primitives: collectAccessSites → extractSignatures
/// → groupIntoProtocols → resolveFieldOrigins.
let analyzeProtocols (ctx: AnalysisContext) (targetObject: string) : ProtocolAnalysisResult =
    // Collect across the entire lineage in a single pass (one scope build,
    // one code-entry scan) instead of per-member collectAccessSites calls.
    let scope, allSites = collectAccessSitesForLineage ctx targetObject
    let ancestorSet = scope.AncestorSet

    let totalWith =
        ctx.IR.CodeEntries |> List.sumBy (fun ce -> ce.WithBlocks.Length)
    let totalDot =
        allSites |> List.filter (fun s -> s.Mechanism = DotAccess) |> List.length
    let resolvedSites =
        allSites
        |> List.map (fun s -> s.Consumer)
        |> List.distinct
        |> List.length

    // Filter out builtins before signature extraction (they carry no
    // discriminating value).
    let nonBuiltinSites =
        allSites |> List.filter (fun s -> not s.IsBuiltin)

    let signatures = extractSignatures nonBuiltinSites
    let grouped = groupIntoProtocols signatures

    // Resolve field origins once for all field names across all protocols.
    let allFieldNames =
        grouped
        |> Seq.collect (fun p -> p.Fields |> Seq.map (fun f -> f.Field))
        |> Seq.distinct
    let origins = resolveFieldOrigins ctx scope allFieldNames

    // Map Primitives.Protocol → Query.ImplicitProtocol (adds layer + origins).
    let protocols =
        grouped
        |> List.map (fun p ->
            // Classify layer: find which lineage-objects the consumers accessed.
            let targetsUsed =
                nonBuiltinSites
                |> List.filter (fun s -> p.Consumers |> List.contains s.Consumer)
                |> List.map (fun s -> s.TargetType)
                |> List.distinct

            let layer =
                let subclassTargets =
                    targetsUsed |> List.filter (fun t -> not (ancestorSet.Contains t))
                if subclassTargets.IsEmpty then Base
                else Subclass subclassTargets

            let fields =
                p.Fields
                |> List.map (fun f ->
                    { Field = f.Field; HasRead = f.HasRead; HasWrite = f.HasWrite })

            let fieldOrigins =
                fields |> List.map (fun f -> f.Field, origins |> Map.tryFind f.Field |> Option.defaultValue "(?)")

            { Name = ""
              Fields = fields
              Consumers = p.Consumers
              FieldOrigins = fieldOrigins
              Layer = layer })
        |> List.filter (fun p -> p.Fields.Length >= 2)

    { TargetObject = targetObject
      TotalWithBlocks = totalWith
      TotalDotAccessSites = totalDot
      ResolvedSites = resolvedSites
      Protocols = protocols }

/// Format protocol analysis as readable text.
let formatProtocols (result: ProtocolAnalysisResult) : string =
    let sb = System.Text.StringBuilder()
    let ln (s: string) = sb.AppendLine(s) |> ignore
    let blank () = sb.AppendLine("") |> ignore

    ln $"═══ Implicit Protocols: {result.TargetObject} ═══"
    blank ()
    ln $"Resolved sites: {result.ResolvedSites}  (with-blocks in IR: {result.TotalWithBlocks}, dot-access refs: {result.TotalDotAccessSites})"
    ln $"Distinct protocols (≥2 fields): {result.Protocols.Length}"

    let baseProtos = result.Protocols |> List.filter (fun p -> p.Layer = Base)
    let subProtos  = result.Protocols |> List.filter (fun p -> match p.Layer with Subclass _ -> true | _ -> false)
    ln $"  BASE layer: {baseProtos.Length}   SUBCLASS layer: {subProtos.Length}"
    blank ()

    let formatProto (idx: int) (proto: ImplicitProtocol) =
        let fieldSig =
            proto.Fields
            |> List.map (fun f ->
                let rw =
                    match f.HasRead, f.HasWrite with
                    | true, true  -> ":RW"
                    | true, false -> ":R"
                    | false, true -> ":W"
                    | _ -> ""
                f.Field + rw)
            |> String.concat ", "
        let name = if proto.Name <> "" then proto.Name else $"P{idx}"
        let layerTag =
            match proto.Layer with
            | Base -> ""
            | Subclass targets ->
                let tgtStr = targets |> List.truncate 5 |> String.concat ", "
                let suffix = if targets.Length > 5 then $" +{targets.Length - 5}" else ""
                $"  [via {tgtStr}{suffix}]"
        ln $"── {name}  ({proto.Consumers.Length} consumers, {proto.Fields.Length} fields){layerTag} ──"
        ln $"  Signature: {{{fieldSig}}}"
        // Show field origins (grouped by declaring object)
        let originGroups =
            proto.FieldOrigins
            |> List.groupBy snd
            |> List.sortBy (fun (origin, _) ->
                if origin = "(builtin)" then 2
                elif origin = "(?)" then 3
                else 0)
        let originParts =
            originGroups
            |> List.map (fun (origin, fields) ->
                let flds = fields |> List.map fst |> String.concat ", "
                $"{origin}: {flds}")
        ln $"  Field Origins:"
        for part in originParts do
            ln $"    {part}"
        ln $"  Consumers ({proto.Consumers.Length}):"
        for c in proto.Consumers |> List.truncate 30 do
            ln $"    {fmtEntry c}"
        if proto.Consumers.Length > 30 then
            ln $"    ... +{proto.Consumers.Length - 30} more"
        blank ()

    // BASE layer
    if not baseProtos.IsEmpty then
        ln $"███ BASE LAYER (with-target = {result.TargetObject} or ancestors) ███"
        blank ()
        let mutable idx = 0
        for proto in baseProtos do
            idx <- idx + 1
            formatProto idx proto

    // SUBCLASS layer
    if not subProtos.IsEmpty then
        ln $"███ SUBCLASS LAYER (with-target = specific descendants) ███"
        blank ()
        let mutable idx = baseProtos.Length
        for proto in subProtos do
            idx <- idx + 1
            formatProto idx proto

    // Summary: top-20 most-consumed fields
    let fieldFreq = Dictionary<string, int>()
    for proto in result.Protocols do
        let weight = proto.Consumers.Length
        for f in proto.Fields do
            let cur = match fieldFreq.TryGetValue(f.Field) with true, v -> v | _ -> 0
            fieldFreq.[f.Field] <- cur + weight

    ln "── Field Frequency (weighted by consumer count) ──"
    let topFields =
        fieldFreq
        |> Seq.sortByDescending (fun kv -> kv.Value)
        |> Seq.truncate 20
        |> Seq.toList
    for kv in topFields do
        ln $"  {kv.Key}: {kv.Value}"
    blank ()

    sb.ToString()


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

type EventProtocolResult = {
    TargetObject: string
    AncestorChain: string list
    Events: EventProtocolEntry list
}

/// Analyze the event protocol matrix for a target object.
let analyzeEventProtocol (ctx: AnalysisContext) (targetObject: string) : EventProtocolResult =
    let scope = buildTargetScope ctx targetObject
    let ancestorList = scope.AncestorChain
    let descSet = scope.DescendantSet

    // Collect all events along the ancestor chain (effective events).
    let eventToDef = Dictionary<string, string>()  // eventName → defining object (lowest ancestor)
    for obj in ancestorList |> List.rev do
        match ctx.ObjectCodeMapIndex.TryFind obj with
        | Some cm ->
            for ev in cm.Events do
                eventToDef.[ev.EventName] <- obj
        | None -> ()

    // For each event, find overrides in descendants.
    let eventOverrides = Dictionary<string, ResizeArray<string>>()
    for obj in descSet do
        if obj <> targetObject then
            match ctx.ObjectCodeMapIndex.TryFind obj with
            | Some cm ->
                for ev in cm.Events do
                    let lst =
                        match eventOverrides.TryGetValue(ev.EventName) with
                        | true, l -> l
                        | _ ->
                            let a = ResizeArray<string>()
                            eventOverrides.[ev.EventName] <- a
                            a
                    lst.Add(obj)
            | None -> ()

    let matchCandidates = EventAlgebra.matchCandidates
    let matchesEvent = EventAlgebra.matchesEvent

    let lineageSet = scope.LineageSet

    // Build event entries.
    let entries =
        eventToDef
        |> Seq.map (fun kv ->
            let eventName = kv.Key
            let definedIn = kv.Value

            // Find internal callers (event_perform in lineage).
            let candidates = matchCandidates eventName
            let intCallers =
                if candidates.IsEmpty then []
                else
                    candidates
                    |> List.collect (fun (t, s) ->
                        ctx.EPByTypeSubtype.TryFind (t, s) |> Option.defaultValue [])
                    |> List.distinct
                    |> List.filter (fun entryName ->
                        ctx.CodeToObject.TryFind entryName
                        |> Option.exists (fun obj -> lineageSet.Contains obj))

            // Find external callers (event_perform_object targeting lineage).
            let extCallers =
                if candidates.IsEmpty then []
                else
                    lineageSet
                    |> Set.toList
                    |> List.collect (fun objName ->
                        ctx.EPOByTarget.TryFind objName |> Option.defaultValue [])
                    |> List.filter (fun (_, epo) ->
                        matchesEvent epo.EventType epo.EventSubtype candidates)
                    |> List.map fst
                    |> List.distinct
                    |> List.filter (fun entryName ->
                        let owner = ctx.CodeToObject.TryFind entryName |> Option.defaultValue ""
                        not (lineageSet.Contains owner))

            let overrides =
                match eventOverrides.TryGetValue(eventName) with
                | true, l -> l |> Seq.distinct |> Seq.sort |> Seq.toList
                | _ -> []

            // Check if the target's own event entry calls event_inherited
            let callsInherited =
                let targetEntry = $"gml_Object_{targetObject}_{eventName}"
                match ctx.EntryIndex.TryFind targetEntry with
                | Some ce -> ce.HasEventInherited
                | None -> false

            // Children of target (direct subclasses)
            let directChildren =
                match ctx.ObjectByName.TryFind targetObject with
                | Some o -> o.Children |> Set.ofList
                | None -> Set.empty

            // Classify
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

    { TargetObject = targetObject
      AncestorChain = ancestorList
      Events = entries }

/// Format event protocol matrix as readable text.
let formatEventProtocol (result: EventProtocolResult) : string =
    let sb = System.Text.StringBuilder()
    let ln (s: string) = sb.AppendLine(s) |> ignore
    let blank () = sb.AppendLine("") |> ignore

    ln $"═══ Event Protocol Matrix: {result.TargetObject} ═══"
    blank ()
    let chain = result.AncestorChain |> String.concat " → "
    ln $"Ancestors: {chain}"
    ln $"Events: {result.Events.Length}"
    blank ()

    // Table header
    let roleStr = function
        | PublicAPI  -> "PUBLIC"
        | Private   -> "PRIVATE"
        | Abstract  -> "ABSTRACT"
        | Virtual   -> "VIRTUAL"
        | Leaf      -> "LEAF"
        | Inherited -> "INHERITED"

    ln (sprintf "  %-20s %-10s %-20s %5s %5s %-6s %s" "Event" "Role" "DefinedIn" "IntEP" "ExtEPO" "Inh?" "Overrides")
    ln ("  " + String('\u2500', 100))

    for ev in result.Events do
        let ovStr =
            if ev.Overrides.IsEmpty then ""
            else ev.Overrides |> List.truncate 5 |> String.concat ", "
                 |> fun s -> if ev.Overrides.Length > 5 then s + $" +{ev.Overrides.Length - 5}" else s
        let inhStr = if ev.CallsInherited then "yes" else ""
        let defStr = if ev.DefinedIn = result.TargetObject then "(self)" else ev.DefinedIn
        let intC = string ev.InternalCallers.Length
        let extC = string ev.ExternalCallers.Length
        ln (sprintf "  %-20s %-10s %-20s %5s %5s %-6s %s" ev.EventName (roleStr ev.Role) defStr intC extC inhStr ovStr)

    blank ()

    // Detail section: external callers
    let publicEvents = result.Events |> List.filter (fun e -> e.Role = PublicAPI)
    if not publicEvents.IsEmpty then
        ln "── Public API Events (external callers) ──"
        for ev in publicEvents do
            ln $"  {ev.EventName}:"
            for c in ev.ExternalCallers do
                ln $"    {fmtEntry c}"
        blank ()

    // Detail: internal dispatch chains
    let dispatched = result.Events |> List.filter (fun e -> not e.InternalCallers.IsEmpty)
    if not dispatched.IsEmpty then
        ln "── Internally Dispatched Events ──"
        for ev in dispatched do
            let callerStr = ev.InternalCallers |> List.map fmtEntry |> String.concat ", "
            ln $"  {ev.EventName} \u2190 {callerStr}"
        blank ()

    sb.ToString()
