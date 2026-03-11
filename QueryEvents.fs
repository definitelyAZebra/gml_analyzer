/// Effective event table along ancestor chain + event-user dispatch map.
module GmlAnalyzer.QueryEvents

open System
open System.Collections.Generic
open GmlAnalyzer.Types
open GmlAnalyzer.Analysis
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

/// One row in the effective event table — an event name and its layer stack.
type EffectiveEvent = {
    EventName: string
    /// Layers from target object to root ancestor (target-first).
    Layers: EventLayer list
}

/// A caller of an event_user (via event_perform or event_user).
type EuCaller = {
    CodeEntry: string
    OwnerObject: string option
    EventName: string option
    /// The expression used: "event_user(N)" or "event_perform(ev_other, ev_user_N)"
    CallExpr: string
}

/// One event_user and all its callers.
type EuNode = {
    /// Event name, e.g. "Other_10" (= event_user(0)), "Other_14" (= event_user(4))
    EventName: string
    /// The code entry that implements this event_user.
    CodeEntryName: string option
    /// Who calls this event_user.
    Callers: EuCaller list
}

type EffectiveEventsResult = {
    TargetObject: string
    AncestorChain: string list
    Events: EffectiveEvent list
    /// Event-user dispatch map (Other_10..Other_25 = eu0..eu15 and their callers).
    EuNodes: EuNode list
}

/// Compute the effective event table for an object — merges events along the
/// ancestor chain showing INH/OVR/DEF per layer.
let analyzeEffectiveEvents (ctx: AnalysisContext) (targetObject: string) : EffectiveEventsResult =
    let scope = buildTargetScope ctx targetObject
    let chain = scope.AncestorChain

    // Build (objectName → Map<eventName, EventEntry>) for the chain
    let eventMaps =
        chain |> List.map (fun objName ->
            let events =
                ctx.ObjectCodeMapIndex.TryFind objName
                |> Option.map (fun cm ->
                    cm.Events |> List.map (fun e -> e.EventName, e) |> Map.ofList)
                |> Option.defaultValue Map.empty
            objName, events)

    // Collect all unique event names across the chain
    let allEventNames =
        eventMaps
        |> List.collect (fun (_, em) -> em |> Map.toList |> List.map fst)
        |> List.distinct
        |> List.sort

    let events =
        allEventNames |> List.map (fun evName ->
            // Process root-to-target so DEF marks the first ancestor to define
            // the event, and descendants get EXT (calls event_inherited) or OVR.
            let mutable parentHas = false
            let layers =
                eventMaps |> List.rev |> List.choose (fun (objName, em) ->
                    match em.TryFind evName with
                    | None -> None
                    | Some ev ->
                        let ce = ctx.EntryIndex.TryFind ev.CodeEntryName
                        let kind =
                            if not parentHas then
                                parentHas <- true
                                Defined
                            else
                                match ce with
                                | Some entry when entry.HasEventInherited ->
                                    Extends
                                | _ ->
                                    Overrides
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
                |> List.rev  // back to target-first display order
            { EventName = evName; Layers = layers })

    // ── EU dispatch map (event_user call graph) ──────────────────
    let lin = scope.LineageSet

    let euEventMap =
        lin
        |> Set.toList
        |> List.choose (fun objName -> ctx.ObjectCodeMapIndex.TryFind objName)
        |> List.collect (fun cm ->
            cm.Events
            |> List.filter (fun ev -> EventAlgebra.isEventUser ev.EventName)
            |> List.map (fun ev -> ev.EventName, ev))
        |> List.groupBy fst
        |> List.map (fun (evName, pairs) ->
            evName, pairs |> List.last |> snd)
        |> Map.ofList

    let reachable = scope.Reachable
    let euCallers = Dictionary<string, ResizeArray<EuCaller>>()

    // Look up EU callers via EPByTypeSubtype index instead of scanning all CodeEntries.
    // eu0..eu15 correspond to event_perform(ev_other, ev_user0..ev_user15).
    for euNum in 0 .. 15 do
        let euSub = $"ev_user{euNum}"
        let evName = EventAlgebra.euEventName euNum
        match ctx.EPByTypeSubtype.TryFind ("ev_other", euSub) with
        | Some entryNames ->
            for entryName in entryNames do
                if reachable.ContainsKey entryName then
                    let lst =
                        match euCallers.TryGetValue(evName) with
                        | true, l -> l
                        | _ ->
                            let a = ResizeArray<EuCaller>()
                            euCallers.[evName] <- a
                            a
                    let owner, evName' = resolveEntryInfo ctx entryName
                    lst.Add({
                        CodeEntry = entryName
                        OwnerObject = owner
                        EventName = evName'
                        CallExpr = $"event_perform(ev_other, {euSub})"
                    })
        | None -> ()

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
            { EventName = evName; CodeEntryName = entry; Callers = callers })

    { TargetObject = targetObject
      AncestorChain = chain
      Events = events
      EuNodes = euNodes }

/// Format the effective-events result as text.
let formatEffectiveEvents (result: EffectiveEventsResult) : string =
    let sb = System.Text.StringBuilder()
    let ln (s: string) = sb.AppendLine(s) |> ignore
    let blank () = sb.AppendLine("") |> ignore

    ln $"\u2550\u2550\u2550 Effective Events: {result.TargetObject} \u2550\u2550\u2550"
    blank ()

    let chain = result.AncestorChain |> String.concat " \u2192 "
    ln $"Ancestors ({result.AncestorChain.Length}): {chain}"
    ln $"Events: {result.Events.Length}"
    blank ()

    for ev in result.Events do
        let layerSummary =
            ev.Layers
            |> List.map (fun l ->
                let tag = match l.Kind with Defined -> "DEF" | Overrides -> "OVR" | Extends -> "EXT"
                $"{l.ObjectName}({tag})")
            |> String.concat " \u2192 "
        ln $"  {ev.EventName}:  {layerSummary}"

        for layer in ev.Layers do
            let tag = match layer.Kind with Defined -> "DEF" | Overrides -> "OVR" | Extends -> "EXT"
            if not layer.UserScriptCalls.IsEmpty then
                let calls = layer.UserScriptCalls |> List.map fmtEntry |> String.concat ", "
                ln $"    [{tag}] {layer.ObjectName} calls: {calls}"
            for ep in layer.EventPerforms do
                ln $"    [{tag}] {layer.ObjectName} \u2192 event_perform({ep.EventType}, {ep.EventSubtype})"
            for epo in layer.EventPerformObjects do
                ln $"    [{tag}] {layer.ObjectName} \u2192 epo({epo.ObjectName}, {epo.EventType}, {epo.EventSubtype})"
        blank ()

    // EU dispatch map
    if not result.EuNodes.IsEmpty then
        ln "── Event-User Dispatch Map ──"
        ln $"EU nodes: {result.EuNodes.Length}"
        blank ()
        for node in result.EuNodes do
            let euLabel = EventAlgebra.euLabel node.EventName
            let impl =
                match node.CodeEntryName with
                | Some ce -> fmtEntry ce
                | None -> "(not implemented)"
            ln $"  {node.EventName} ({euLabel}):  {impl}"
            if node.Callers.IsEmpty then
                ln "    (no callers)"
            else
                for caller in node.Callers |> List.sortBy (fun c -> c.CodeEntry) do
                    let ev = caller.EventName |> Option.map (fun e -> $" [{e}]") |> Option.defaultValue ""
                    ln $"    <- {fmtEntry caller.CodeEntry}{ev}  via {caller.CallExpr}"
            blank ()

    sb.ToString()
