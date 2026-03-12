/// Analysis context — pre-built indexes over extracted data for fast repeated queries.
///
/// Build once per session, then pass to any query.
/// All indexes are immutable after construction; thread-safe for concurrent reads.
module GmlAnalyzer.Analysis

open System.Collections.Generic
open GmlAnalyzer.Types
open GmlAnalyzer.Extract

// ── Shared utility ────────────────────────────────────────────────

/// Resolve a CalleeName to the canonical code entry name stored in the IR.
/// Handles the GMS2 naming inconsistency where a call site may use a different
/// prefix than the entry (gml_Script_ vs gml_GlobalScript_ vs bare name).
let resolveCallee (entryIndex: Map<string, CodeEntryIR>) (calleeName: string) : string option =
    let baseName =
        if calleeName.StartsWith("gml_GlobalScript_") then calleeName.["gml_GlobalScript_".Length..]
        elif calleeName.StartsWith("gml_Script_") then calleeName.["gml_Script_".Length..]
        else calleeName
    [ calleeName
      $"gml_GlobalScript_{baseName}"
      $"gml_Script_{baseName}" ]
    |> List.tryFind (fun n -> entryIndex.ContainsKey n)

// ── AST → string resolution ───────────────────────────────────────

/// Resolve deferred AST references in a VarAccess to human-readable strings.
/// Available for future on-demand resolution when printExpr calls are deferred.
let resolveVarAccess (res: AssetResolver) (va: VarAccess) =
    { va with
        WrittenExpr =
            va.WrittenExpr
            |> Option.orElseWith (fun () -> va.WrittenAst |> Option.map (printExpr res))
        ReadContext =
            va.ReadContext
            |> Option.orElseWith (fun () -> va.ReadAst |> Option.map (printExpr res))
        ConditionContext =
            va.ConditionContext
            |> Option.orElseWith (fun () -> va.ConditionAst |> Option.map (fun (ast, neg) ->
                let s = printExpr res ast
                if neg then "!" + s else s)) }

// ── AnalysisContext ───────────────────────────────────────────────

type AnalysisContext = {
    /// All game objects with hierarchy info.
    Objects: ObjectInfo list
    /// All code entries with extracted facts.
    CodeEntries: CodeEntryIR list
    /// All field declarations (from Create events of all objects).
    FieldDecls: FieldDecl list
    /// Object → event → code entry mapping.
    ObjectCodeMaps: ObjectCodeMap list

    /// code entry name → CodeEntryIR (O(1) lookup).
    EntryIndex: Map<string, CodeEntryIR>

    /// code entry name → owning object name.
    CodeToObject: Map<string, string>

    /// object name → ObjectInfo (O(1) lookup).
    ObjectByName: Map<string, ObjectInfo>

    /// callee canonical name → list of caller entry names.
    /// Only populated for user scripts (entries present in EntryIndex).
    ReverseCallGraph: Map<string, string list>

    /// Forward call graph: caller → list of resolved callee entry names.
    CallGraph: Map<string, string list>

    /// field name → all (entry name, VarAccess) pairs that write this field
    /// anywhere in the game (not scoped to any object).
    FieldWriteIndex: Map<string, (string * VarAccess) list>

    /// field name → all (entry name, VarAccess) pairs that read this field.
    FieldReadIndex: Map<string, (string * VarAccess) list>

    /// object name → list of entry names that contain with(object) blocks.
    WithEdgeIndex: Map<string, string list>

    /// code entry name → distinct return expression strings.
    /// Populated for entries that contain at least one return statement.
    ScriptReturnIndex: Map<string, string list>

    /// object name → list of entry names that check object_is_ancestor(_, obj).
    AncestorCheckIndex: Map<string, string list>

    /// accessor function name → RegistryHint.
    /// Loaded from hints/registries.json (human-annotated provenance).
    RegistryHints: Map<string, RegistryHint>

    /// with-target object name → list of (caller entry name, resolved callee entry name).
    /// Only includes calls made from within a with-block whose target is resolved.
    /// Enables precise per-target call-chain BFS: "which scripts does with(X) invoke?"
    WithContextCalls: Map<string, (string * string) list>

    /// Forward call graph restricted to calls NOT inside any with-block.
    /// Used for transitive BFS when propagating self-context: nested with()
    /// resets self, so we must not follow edges that cross with-boundaries.
    BareCallGraph: Map<string, string list>

    /// object name → ObjectCodeMap (O(1) lookup for events by object).
    ObjectCodeMapIndex: Map<string, ObjectCodeMap>

    /// target object name → list of (entry name, VarAccess) for DotAccess refs.
    DotAccessByTarget: Map<string, (string * VarAccess) list>

    /// target object name → list of (entry name, EventPerformObject).
    EPOByTarget: Map<string, (string * EventPerformObject) list>

    /// (EventType, EventSubtype) → list of entry names containing that event_perform.
    EPByTypeSubtype: Map<string * string, string list>
}

/// Build all indexes from extracted data. Call once per session (~50–150 ms).
let build
    (objects: ObjectInfo list)
    (codeEntries: CodeEntryIR list)
    (fieldDecls: FieldDecl list)
    (objectCodeMaps: ObjectCodeMap list)
    : AnalysisContext =
    let inline getOrAddList (dict: Dictionary<'k, ResizeArray<'v>>) (key: 'k) =
        match dict.TryGetValue(key) with
        | true, l -> l
        | _ ->
            let a = ResizeArray<'v>()
            dict.[key] <- a
            a

    let entryIndex =
        codeEntries |> Seq.map (fun ce -> ce.Name, ce) |> Map.ofSeq

    let codeToObject =
        objectCodeMaps
        |> Seq.collect (fun cm -> cm.Events |> Seq.map (fun e -> e.CodeEntryName, cm.ObjectName))
        |> Map.ofSeq

    let objectByName =
        objects |> Seq.map (fun o -> o.Name, o) |> Map.ofSeq

    // ── Call graph + reverse call graph ──────────────────────────
    let fwd = Dictionary<string, ResizeArray<string>>()
    let rev = Dictionary<string, ResizeArray<string>>()
    let bareFwd = Dictionary<string, ResizeArray<string>>()

    for ce in codeEntries do
        let callers =
            if not (fwd.ContainsKey ce.Name) then
                let a = ResizeArray<string>()
                fwd.[ce.Name] <- a
                a
            else fwd.[ce.Name]
        let bareCallers =
            if not (bareFwd.ContainsKey ce.Name) then
                let a = ResizeArray<string>()
                bareFwd.[ce.Name] <- a
                a
            else bareFwd.[ce.Name]
        for call in ce.ScriptCalls do
            match resolveCallee entryIndex call.CalleeName with
            | Some resolved ->
                callers.Add(resolved)
                // BareCallGraph: only include calls NOT inside any with-block
                if call.WithTarget.IsNone then
                    bareCallers.Add(resolved)
                let callerList = getOrAddList rev resolved
                callerList.Add(ce.Name)
            | None -> ()

    let callGraph =
        fwd |> Seq.map (fun kv -> kv.Key, kv.Value |> Seq.distinct |> Seq.toList) |> Map.ofSeq
    let bareCallGraph =
        bareFwd |> Seq.map (fun kv -> kv.Key, kv.Value |> Seq.distinct |> Seq.toList) |> Map.ofSeq
    let reverseCallGraph =
        rev |> Seq.map (fun kv -> kv.Key, kv.Value |> Seq.distinct |> Seq.toList) |> Map.ofSeq

    // ── Field read/write indexes ──────────────────────────────────
    let writes = Dictionary<string, ResizeArray<string * VarAccess>>()
    let reads  = Dictionary<string, ResizeArray<string * VarAccess>>()

    for ce in codeEntries do
        for va in ce.VarAccesses do
            let idx = if va.IsWrite then writes else reads
            let lst = getOrAddList idx va.Field
            lst.Add(ce.Name, va)

    let fieldWriteIndex =
        writes |> Seq.map (fun kv -> kv.Key, kv.Value |> Seq.toList) |> Map.ofSeq
    let fieldReadIndex =
        reads  |> Seq.map (fun kv -> kv.Key, kv.Value |> Seq.toList) |> Map.ofSeq

    // ── With-edge index ─────────────────────────────────────────────
    let withEdges = Dictionary<string, ResizeArray<string>>()

    for ce in codeEntries do
        for wb in ce.WithBlocks do
            if wb.TargetKind = ResolvedObject then
                let lst = getOrAddList withEdges wb.TargetName
                lst.Add(ce.Name)

    let withEdgeIndex =
        withEdges |> Seq.map (fun kv -> kv.Key, kv.Value |> Seq.distinct |> Seq.toList) |> Map.ofSeq

    // ── Script return expression index ────────────────────────────
    let scriptReturnIndex =
        codeEntries
        |> Seq.filter (fun ce -> not ce.ReturnExprs.IsEmpty)
        |> Seq.map (fun ce -> ce.Name, ce.ReturnExprs)
        |> Map.ofSeq

    // ── Ancestor check index ──────────────────────────────────────
    let ancChecks = Dictionary<string, ResizeArray<string>>()

    for ce in codeEntries do
        for objName in ce.AncestorChecks do
            let lst = getOrAddList ancChecks objName
            lst.Add(ce.Name)

    let ancestorCheckIndex =
        ancChecks |> Seq.map (fun kv -> kv.Key, kv.Value |> Seq.distinct |> Seq.toList) |> Map.ofSeq

    // ── With-context call index ─────────────────────────────────
    let withCtxCalls = Dictionary<string, ResizeArray<string * string>>()

    for ce in codeEntries do
        for call in ce.ScriptCalls do
            match call.WithTarget with
            | Some target ->
                match resolveCallee entryIndex call.CalleeName with
                | Some resolved ->
                    let lst = getOrAddList withCtxCalls target
                    lst.Add(ce.Name, resolved)
                | None -> ()
            | None -> ()

    let withContextCalls =
        withCtxCalls |> Seq.map (fun kv -> kv.Key, kv.Value |> Seq.distinct |> Seq.toList) |> Map.ofSeq

    // ── DotAccess by target + EPO by target indexes ──────────────
    let dotByTarget = Dictionary<string, ResizeArray<string * VarAccess>>()
    let epoByTarget = Dictionary<string, ResizeArray<string * EventPerformObject>>()
    let epByTS = Dictionary<string * string, ResizeArray<string>>()

    for ce in codeEntries do
        for va in ce.VarAccesses do
            match va.Kind, va.TargetObj with
            | DotAccess, Some tobj ->
                let lst = getOrAddList dotByTarget tobj
                lst.Add(ce.Name, va)
            | _ -> ()
        for epo in ce.EventPerformObjects do
            let lst = getOrAddList epoByTarget epo.ObjectName
            lst.Add(ce.Name, epo)
        for ep in ce.EventPerforms do
            let lst = getOrAddList epByTS (ep.EventType, ep.EventSubtype)
            lst.Add(ce.Name)

    let dotAccessByTarget =
        dotByTarget |> Seq.map (fun kv -> kv.Key, kv.Value |> Seq.toList) |> Map.ofSeq
    let epoByTargetIdx =
        epoByTarget |> Seq.map (fun kv -> kv.Key, kv.Value |> Seq.toList) |> Map.ofSeq
    let epByTypeSubtype =
        epByTS |> Seq.map (fun kv -> kv.Key, kv.Value |> Seq.distinct |> Seq.toList) |> Map.ofSeq

    { Objects        = objects
      CodeEntries    = codeEntries
      FieldDecls     = fieldDecls
      ObjectCodeMaps = objectCodeMaps
      EntryIndex     = entryIndex
      CodeToObject   = codeToObject
      ObjectByName   = objectByName
      ReverseCallGraph = reverseCallGraph
      CallGraph        = callGraph
      FieldWriteIndex  = fieldWriteIndex
      FieldReadIndex   = fieldReadIndex
      WithEdgeIndex    = withEdgeIndex
      ScriptReturnIndex = scriptReturnIndex
      AncestorCheckIndex = ancestorCheckIndex
      RegistryHints    = Map.empty
      WithContextCalls = withContextCalls
      BareCallGraph    = bareCallGraph
      ObjectCodeMapIndex =
        objectCodeMaps |> Seq.map (fun cm -> cm.ObjectName, cm) |> Map.ofSeq
      DotAccessByTarget = dotAccessByTarget
      EPOByTarget       = epoByTargetIdx
      EPByTypeSubtype   = epByTypeSubtype }

// ── Shared entry resolution ───────────────────────────────────────

/// Resolve the owner object name and event name for a code entry.
/// Uses ObjectCodeMapIndex for O(1) lookup instead of scanning ObjectCodeMaps.
let resolveEntryInfo (ctx: AnalysisContext) (entryName: string) : string option * string option =
    let ownerObj = ctx.CodeToObject.TryFind entryName
    let eventName =
        ownerObj |> Option.bind (fun obj ->
            ctx.ObjectCodeMapIndex.TryFind obj
            |> Option.bind (fun cm ->
                cm.Events |> List.tryFind (fun ev -> ev.CodeEntryName = entryName))
            |> Option.map (fun ev -> ev.EventName))
    ownerObj, eventName

// ── Shared hierarchy traversals ───────────────────────────────────

/// Ordered ancestor chain: target first, root last.
let ancestorChain (ctx: AnalysisContext) (name: string) : string list =
    let mutable result = []
    let mutable current = name
    let mutable keepGoing = true
    while keepGoing do
        result <- current :: result
        match ctx.ObjectByName.TryFind current with
        | Some o ->
            match o.Parent with
            | Some p -> current <- p
            | None   -> keepGoing <- false
        | None -> keepGoing <- false
    List.rev result

/// All descendants of name (inclusive of name itself).
let descendants (ctx: AnalysisContext) (name: string) : Set<string> =
    let visited = HashSet<string>()
    let queue   = Queue<string>()
    queue.Enqueue(name)
    while queue.Count > 0 do
        let cur = queue.Dequeue()
        if visited.Add(cur) then
            match ctx.ObjectByName.TryFind cur with
            | Some o -> for ch in o.Children do queue.Enqueue(ch)
            | None   -> ()
    Set.ofSeq visited

/// Lineage set = ancestors ∪ descendants (the full "code scope").
let lineage (ctx: AnalysisContext) (name: string) : Set<string> =
    let anc = ancestorChain ctx name |> Set.ofList
    let des = descendants ctx name
    Set.union anc des

// ── Reachability ──────────────────────────────────────────────────

/// How a code entry became reachable relative to a lineage set.
type ReachReason =
    | Direct              // owned by a lineage member
    | ViaWith of string   // contains with(lineageMember)
    | ViaEPO  of string   // event_perform_object(lineageMember, ...)
    | ViaCall of string list  // BFS call chain (immediate caller first)

/// Compute (reachMap, calledFromDirectSet) for a given lineage.
///
/// reachMap         — primary reach path for every reachable entry.
/// calledFromDirect — entries reachable purely via call chains from Direct entries
///                    (self context = lineage instance, no with() context switch).
let findReachable
    (ctx: AnalysisContext)
    (lineageSet: Set<string>)
    : Map<string, ReachReason> * Set<string> =

    let result  = Dictionary<string, ReachReason>()
    let chainOf = Dictionary<string, string list>()

    // Phase 1: Direct — code entries owned by lineage members.
    for cm in ctx.ObjectCodeMaps do
        if lineageSet.Contains cm.ObjectName then
            for ev in cm.Events do
                if result.TryAdd(ev.CodeEntryName, Direct) then
                    chainOf.[ev.CodeEntryName] <- []

    // Phase 2: ViaWith — entries that contain with(lineage member).
    // Uses pre-built WithEdgeIndex (only ResolvedObject targets).
    for objName in lineageSet do
        match ctx.WithEdgeIndex.TryFind objName with
        | Some entries ->
            for entryName in entries do
                if not (result.ContainsKey entryName) then
                    result.TryAdd(entryName, ViaWith objName) |> ignore
                    chainOf.[entryName] <- []
        | None -> ()

    // Phase 3: ViaEPO — event_perform_object targets in lineage.
    // Uses pre-built EPOByTarget index.
    for objName in lineageSet do
        match ctx.EPOByTarget.TryFind objName with
        | Some entries ->
            for entryName, epo in entries do
                if not (result.ContainsKey entryName) then
                    result.TryAdd(entryName, ViaEPO epo.ObjectName) |> ignore
                    chainOf.[entryName] <- []
        | None -> ()

    // Phase 4: BFS via call graph (primary reach path).
    let bfsQueue = Queue<string>()
    for kv in result do
        bfsQueue.Enqueue(kv.Key)

    while bfsQueue.Count > 0 do
        let current = bfsQueue.Dequeue()
        let currentChain = chainOf.[current]
        match ctx.CallGraph.TryFind current with
        | Some callees ->
            for callee in callees do
                if ctx.EntryIndex.ContainsKey callee && not (result.ContainsKey callee) then
                    let chain = current :: currentChain
                    result.[callee] <- ViaCall chain
                    chainOf.[callee] <- chain
                    bfsQueue.Enqueue(callee)
        | None -> ()

    // Phase 5: calledFromDirect BFS (self-context preservation).
    // Uses BareCallGraph (excludes calls inside with-blocks) so self-context
    // is not incorrectly propagated across with-boundary calls.
    let calledFromDirect = HashSet<string>()
    let bfsD = Queue<string>()
    for kv in result do
        match kv.Value with
        | Direct | ViaCall _ ->
            calledFromDirect.Add(kv.Key) |> ignore
            bfsD.Enqueue(kv.Key)
        | _ -> ()

    while bfsD.Count > 0 do
        let current = bfsD.Dequeue()
        match ctx.BareCallGraph.TryFind current with
        | Some callees ->
            for callee in callees do
                if calledFromDirect.Add(callee) then bfsD.Enqueue(callee)
        | None -> ()

    let reachMap = result |> Seq.map (fun kv -> kv.Key, kv.Value) |> Map.ofSeq
    reachMap, Set.ofSeq calledFromDirect

// ── Shared scope + access collection ──────────────────────────────

/// Pre-computed scope for a target object: lineage sets + reachability.
type TargetScope = {
    TargetObject: string
    AncestorChain: string list
    AncestorSet: Set<string>
    DescendantSet: Set<string>
    LineageSet: Set<string>
    Reachable: Map<string, ReachReason>
    CalledFromDirect: Set<string>
}

/// Build a TargetScope: compute lineage + reachability in one call.
/// Results are memoized per targetObject for the process lifetime.
let buildTargetScope =
    let cache = Dictionary<string, TargetScope>()
    fun (ctx: AnalysisContext) (targetObject: string) ->
        match cache.TryGetValue(targetObject) with
        | true, scope -> scope
        | _ ->
            let ancestorList = ancestorChain ctx targetObject
            let ancestorSet  = Set.ofList ancestorList
            let descSet      = descendants ctx targetObject
            let lineageSet   = Set.union ancestorSet descSet
            let reachable, calledFromDirect = findReachable ctx lineageSet
            let scope =
                { TargetObject   = targetObject
                  AncestorChain  = ancestorList
                  AncestorSet    = ancestorSet
                  DescendantSet  = descSet
                  LineageSet     = lineageSet
                  Reachable      = reachable
                  CalledFromDirect = calledFromDirect }
            cache.[targetObject] <- scope
            scope

/// A single field access classified as internal/external relative to a scope.
type ScopedAccess = {
    Va: VarAccess
    EntryName: string
    OwnerObject: string option
    IsInternal: bool
    Reach: ReachReason
    /// The with-target object that caused this entry to be reachable
    /// (for ViaWith-rooted entries). Enables selective context sensitivity:
    /// protocol extraction can group by WithOrigin to avoid merging
    /// accesses from unrelated with-contexts.
    WithOrigin: string option
}

/// Derive the with-origin object from a reach reason.
/// ViaWith/ViaEPO → the target object; ViaCall → trace to the root caller.
let private withOrigin (reachable: Map<string, ReachReason>) (reach: ReachReason) : string option =
    match reach with
    | Direct -> None
    | ViaWith target | ViaEPO target -> Some target
    | ViaCall chain ->
        match chain with
        | [] -> None
        | _ ->
            let root = chain |> List.last
            match reachable.TryFind root with
            | Some (ViaWith target) | Some (ViaEPO target) -> Some target
            | _ -> None

/// Collect all field accesses visible from a target scope.
/// fieldFilter: only include accesses to fields passing this predicate.
/// Returns (internalAccesses, externalAccesses).
let collectScopedAccesses
    (ctx: AnalysisContext)
    (scope: TargetScope)
    (fieldFilter: string -> bool)
    : ScopedAccess list * ScopedAccess list =

    let internalResult = ResizeArray<ScopedAccess>()
    let externalResult = ResizeArray<ScopedAccess>()

    // Sparse scan: only visit entries that are reachable or calledFromDirect,
    // instead of scanning all CodeEntries (~5000+).
    let relevantEntries =
        Seq.append
            (scope.Reachable |> Map.toSeq |> Seq.map fst)
            (scope.CalledFromDirect |> Set.toSeq)
        |> Seq.distinct
        |> Seq.choose (fun name -> ctx.EntryIndex.TryFind name)

    for ce in relevantEntries do
        let reachOpt      = scope.Reachable.TryFind ce.Name
        let selfIsLineage = scope.CalledFromDirect.Contains ce.Name

        let ownerObj   = ctx.CodeToObject.TryFind ce.Name
        let isInternal =
            match ownerObj with
            | Some obj -> scope.LineageSet.Contains obj
            | None     -> false

        for va in ce.VarAccesses do
            if fieldFilter va.Field then
                let reach = reachOpt |> Option.defaultValue Direct
                let origin = withOrigin scope.Reachable reach
                let access = {
                    Va          = va
                    EntryName   = ce.Name
                    OwnerObject = ownerObj
                    IsInternal  = isInternal
                    Reach       = reach
                    WithOrigin  = origin
                }
                if isInternal then
                    internalResult.Add(access)
                elif va.Kind = Self && va.TargetObj = None && selfIsLineage then
                    internalResult.Add({ access with IsInternal = true })
                else
                    match va.Kind, va.TargetObj with
                    | (Self | Other | DotAccess), Some obj ->
                        let matches =
                            if va.IsInstanceTarget then obj = scope.TargetObject
                            else scope.LineageSet.Contains obj
                        if matches then externalResult.Add(access)
                    | _ -> ()

    internalResult |> Seq.toList, externalResult |> Seq.toList
