/// Unified event name algebra — single source of truth for
/// event type name ↔ numeric index ↔ GML symbolic name mappings.
///
/// Consolidates logic previously scattered across Extract.fs (eventTypeNames),
/// QueryProtocol.fs (eventNameToTypeSubtype), and QueryEvents.fs (EU detection).
module GmlAnalyzer.EventAlgebra


// ═══════════════════════════════════════════════════════════════════
// 1. EVENT TYPE NAMES (numeric index → human-readable name)
// ═══════════════════════════════════════════════════════════════════

/// GML event type names indexed by EventType enum value (0..14).
let eventTypeNames =
    [| "Create"; "Destroy"; "Alarm"; "Step"; "Collision"
       "Keyboard"; "Mouse"; "Other"; "Draw"; "KeyPress"
       "KeyRelease"; "Trigger"; "CleanUp"; "Gesture"; "PreCreate" |]

/// Convert numeric event type + subtype to human-readable name.
///   (0, 0u) → "Create_0"
///   (7, 10u) → "Other_10"
let eventName (eventType: int) (subtype: uint32) : string =
    let typeName =
        if eventType >= 0 && eventType < eventTypeNames.Length then eventTypeNames.[eventType]
        else $"Event{eventType}"
    $"{typeName}_{subtype}"


// ═══════════════════════════════════════════════════════════════════
// 2. REVERSE MAPPING (event name → EP/EPO match candidates)
// ═══════════════════════════════════════════════════════════════════

/// GML symbolic type names for event_perform() / event_perform_object() matching.
let private gmlSymbolicTypes =
    Map.ofList [
        "Create",    ("0",  "ev_create")
        "Destroy",   ("1",  "ev_destroy")
        "Alarm",     ("2",  "ev_alarm")
        "Step",      ("3",  "ev_step")
        "Mouse",     ("6",  "ev_mouse")
        "Other",     ("7",  "ev_other")
        "Draw",      ("8",  "ev_draw")
        "CleanUp",   ("12", "ev_cleanup")
        "PreCreate", ("13", "ev_precreate")
    ]

/// Parse an event name like "Create_0" or "Other_10" into all equivalent
/// (eventType, eventSubtype) string pairs that could appear in EP/EPO records.
///
/// EP uses mixed formats: EventType = "ev_other"|"7", EventSubtype = "ev_user0"|"10"
/// EPO uses numeric: EventType = "7", EventSubtype = "10"
///
///   "Create_0" → [("0","0"); ("ev_create","0")]
///   "Other_10" → [("7","10"); ("ev_other","10"); ("7","ev_user0"); ("ev_other","ev_user0")]
let matchCandidates (eventName: string) : (string * string) list =
    let parts = eventName.Split('_')
    if parts.Length < 2 then []
    else
        let subNum = parts.[parts.Length - 1]
        match gmlSymbolicTypes.TryFind parts.[0] with
        | Some (numType, symType) ->
            let basePairs = [ (numType, subNum); (symType, subNum) ]
            // For "Other" type, also generate ev_userN aliases
            if parts.[0] = "Other" then
                let userSub =
                    match System.Int32.TryParse(subNum) with
                    | true, n when n >= 10 -> Some $"ev_user{n - 10}"
                    | _ -> None
                match userSub with
                | Some s -> basePairs @ [ (numType, s); (symType, s) ]
                | None -> basePairs
            else basePairs
        | None -> []

/// Check if any of the candidate pairs match the given EP/EPO type+subtype.
let matchesEvent (evType: string) (evSub: string) (candidates: (string * string) list) =
    candidates |> List.exists (fun (t, s) -> t = evType && s = evSub)


// ═══════════════════════════════════════════════════════════════════
// 3. EVENT USER (EU) UTILITIES
// ═══════════════════════════════════════════════════════════════════

/// Check if an event name is an event_user event (Other_10..Other_25).
let isEventUser (eventName: string) : bool =
    if eventName.StartsWith("Other_") then
        match System.Int32.TryParse(eventName.["Other_".Length..]) with
        | true, n -> n >= 10 && n <= 25
        | _ -> false
    else false

/// Get the eu index from an event name.
///   "Other_10" → Some 0 (= eu0)
///   "Other_14" → Some 4
///   "Step_0"   → None
let euIndex (eventName: string) : int option =
    if eventName.StartsWith("Other_") then
        match System.Int32.TryParse(eventName.["Other_".Length..]) with
        | true, n when n >= 10 && n <= 25 -> Some (n - 10)
        | _ -> None
    else None

/// Convert an eu index to the corresponding event name.
///   0 → "Other_10"
///   4 → "Other_14"
let euEventName (euNum: int) : string = $"Other_{10 + euNum}"

/// Format eu label from event name.
///   "Other_10" → "eu0"
///   "Other_14" → "eu4"
///   "Step_0"   → "?"
let euLabel (eventName: string) : string =
    match euIndex eventName with
    | Some n -> $"eu{n}"
    | None -> "?"
