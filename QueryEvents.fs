/// Effective event table along ancestor chain + event-user dispatch map.
module GmlAnalyzer.QueryEvents

open System
open System.Collections.Generic
open GmlAnalyzer.Types
open GmlAnalyzer.Graph
open GmlAnalyzer.Select
open GmlAnalyzer.Fmt

// ═══════════════════════════════════════════════════════════════════
// 5. QUERY: effective-events — merged event table along ancestor chain
// ═══════════════════════════════════════════════════════════════════

/// How an event layer relates to its parent.
type EventLayerKind =
    | Defined                   // First definition (no parent has this event)
    | Overrides                 // Parent has the event; this layer does NOT call event_inherited()
    | Extends                   // Parent has the event; this layer calls event_inherited()

/// One layer in the effective event stack (one object that defines/overrides the event).
type EventLayer = {
    ObjectName: string
    CodeEntryName: string
    Kind: EventLayerKind
    /// User script calls from this layer (IsUserScript=true only).
    UserScriptCalls: string list
    /// event_perform() calls from this layer.
    EventPerforms: EventPerform list
    /// event_perform_object() calls from this layer.
    EventPerformObjects: EventPerformObject list
}

/// Compute effective events using Graph + Select algebra.
let analyzeEffectiveEvents (graph: Graph) (targetObject: string) (chain: string list) =

    // Event maps: objectName → Map<eventName, EventEntry>
    let eventMaps =
        chain |> List.map (fun objName ->
            let events =
                Graph.objectEvents graph objName
                |> List.map (fun e -> e.EventName, e) |> Map.ofList
            objName, events)

    // Collect all unique event names across the chain
    let allEventNames =
        eventMaps
        |> List.collect (fun (_, em) -> em |> Map.toList |> List.map fst)
        |> List.distinct
        |> List.sort

    let events =
        allEventNames |> List.map (fun evName ->
            let mutable parentHas = false
            let layers =
                eventMaps |> List.rev |> List.choose (fun (objName, em) ->
                    match em.TryFind evName with
                    | None -> None
                    | Some ev ->
                        let ce = graph.Entries.TryFind ev.CodeEntryName
                        let kind =
                            if not parentHas then
                                parentHas <- true
                                Defined
                            else
                                match ce with
                                | Some entry when entry.HasEventInherited -> Extends
                                | _ -> Overrides
                        let userCalls =
                            ce |> Option.map (fun e ->
                                e.ScriptCalls
                                |> List.filter (fun sc -> sc.IsUserScript)
                                |> List.map (fun sc -> sc.CalleeName))
                            |> Option.defaultValue []
                        let eps =
                            ce |> Option.map (fun e -> e.EventPerforms) |> Option.defaultValue []
                        let epos =
                            ce |> Option.map (fun e -> e.EventPerformObjects) |> Option.defaultValue []
                        Some { ObjectName = objName
                               CodeEntryName = ev.CodeEntryName
                               Kind = kind
                               UserScriptCalls = userCalls
                               EventPerforms = eps
                               EventPerformObjects = epos })
                |> List.rev
            {| EventName = evName; Layers = layers |})

    // ── EU dispatch map ──────────────────────────────────────────
    let lineageSet = Select.eval graph (Select.lineage targetObject)
    let reachableSet = Select.eval graph (Select.reachableScope targetObject)

    let euEventMap =
        lineageSet
        |> Set.toList
        |> List.collect (fun objName ->
            Graph.objectEvents graph objName
            |> List.filter (fun ev -> EventAlgebra.isEventUser ev.EventName)
            |> List.map (fun ev -> ev.EventName, ev))
        |> List.groupBy fst
        |> List.map (fun (evName, pairs) ->
            evName, pairs |> List.last |> snd)
        |> Map.ofList

    let euCallers = Dictionary<string, ResizeArray<_>>()

    // Use EP reverse edges instead of ctx.EPByTypeSubtype
    for euNum in 0 .. 15 do
        let epKey = $"ev_other:ev_user{euNum}"
        let evName = EventAlgebra.euEventName euNum
        let entryNames = Graph.neighbors EP Rev epKey graph
        for entryName in entryNames do
            if reachableSet.Contains entryName then
                let lst =
                    match euCallers.TryGetValue(evName) with
                    | true, l -> l
                    | _ ->
                        let a = ResizeArray<_>()
                        euCallers.[evName] <- a
                        a
                let owner, evName' = Graph.resolveEntryInfo graph entryName
                lst.Add({|
                    CodeEntry = entryName
                    OwnerObject = owner
                    EventName = evName'
                    CallExpr = $"event_perform(ev_other, ev_user{euNum})"
                |})

    let allEuNames =
        Set.union
            (euEventMap |> Map.toSeq |> Seq.map fst |> Set.ofSeq)
            (euCallers |> Seq.map (fun kv -> kv.Key) |> Set.ofSeq)
        |> Set.toList |> List.sort

    let euNodes =
        allEuNames |> List.map (fun evName ->
            let entry = euEventMap |> Map.tryFind evName |> Option.map (fun ev -> ev.CodeEntryName)
            let callers =
                match euCallers.TryGetValue(evName) with
                | true, lst -> lst |> Seq.toList
                | _ -> []
            {| EventName = evName; CodeEntryName = entry; Callers = callers |})

    events, euNodes
