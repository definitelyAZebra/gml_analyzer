/// Core: Labeled property graph built from Extract output.
///
/// The graph is the "sea of facts" — all edges and node metadata in one
/// structure, queryable via Select algebra (see Select.fs).
///
/// Node IDs are strings: code entry names (e.g. "gml_Object_o_inv_slot_Create_0")
/// or object names (e.g. "o_inv_slot") depending on edge type.
module GmlAnalyzer.Graph

open System.Collections.Generic
open GmlAnalyzer.Types

// ── Edge labels ──────────────────────────────────────────────────

/// Labels for edges in the code graph.
type EdgeLabel =
    | Call          // script/function call (all, including inside with-blocks)
    | BareCall      // script/function call NOT inside any with-block
    | With          // with() block: code entry → target object name
    | EPO           // event_perform_object(): code entry → target object name
    | EP            // event_perform(): code entry → "evType:evSubtype" key
    | DotAccess     // obj.field: code entry → target object name
    | AncestorCheck // object_is_ancestor(): code entry → checked object name
    | Ancestor      // object hierarchy: child → parent
    | Descendant    // object hierarchy: parent → child
    | Owner         // ownership: object name → code entry name

/// Traversal direction.
type Direction =
    | Fwd
    | Rev

// ── Adjacency per label ─────────────────────────────────────────

/// Forward + reverse adjacency lists for a single edge label.
type Adjacency = {
    Forward: Map<string, string list>
    Reverse: Map<string, string list>
}

module Adjacency =
    let empty = { Forward = Map.empty; Reverse = Map.empty }

    /// Look up neighbors in the given direction.
    let neighbors (dir: Direction) (node: string) (adj: Adjacency) : string list =
        let m = match dir with Fwd -> adj.Forward | Rev -> adj.Reverse
        m |> Map.tryFind node |> Option.defaultValue []

// ── The Graph ───────────────────────────────────────────────────

/// The labeled property graph: all facts from Extract in one queryable structure.
type Graph = {
    /// Adjacency per edge label.
    Edges: Map<EdgeLabel, Adjacency>

    /// Code entries indexed by name.
    Entries: Map<string, CodeEntryIR>

    /// Objects indexed by name.
    Objects: Map<string, ObjectInfo>

    /// Code entry name → owning object name.
    EntryOwner: Map<string, string>

    /// Object name → event/code-entry mapping.
    ObjectEntries: Map<string, ObjectCodeMap>

    /// All field declarations.
    FieldDecls: FieldDecl list

    /// field name → all (entry name, VarAccess) pairs that write this field.
    FieldWriteIndex: Map<string, (string * VarAccess) list>

    /// field name → all (entry name, VarAccess) pairs that read this field.
    FieldReadIndex: Map<string, (string * VarAccess) list>

    /// code entry name → distinct return expression strings.
    ScriptReturnIndex: Map<string, string list>

    /// Registry hints (loaded from hints/).
    RegistryHints: Map<string, RegistryHint>
}

module Graph =
    /// Look up neighbors of `node` along edges labeled `label` in direction `dir`.
    let neighbors (label: EdgeLabel) (dir: Direction) (node: string) (g: Graph) : string list =
        g.Edges
        |> Map.tryFind label
        |> Option.map (Adjacency.neighbors dir node)
        |> Option.defaultValue []

    /// Resolve a callee name to its canonical code entry name.
    /// Handles GMS2 naming: gml_Script_ / gml_GlobalScript_ / bare name.
    let resolveCallee (entries: Map<string, CodeEntryIR>) (calleeName: string) : string option =
        let baseName =
            if calleeName.StartsWith("gml_GlobalScript_") then calleeName.["gml_GlobalScript_".Length..]
            elif calleeName.StartsWith("gml_Script_") then calleeName.["gml_Script_".Length..]
            else calleeName
        [ calleeName
          $"gml_GlobalScript_{baseName}"
          $"gml_Script_{baseName}" ]
        |> List.tryFind entries.ContainsKey

    /// Resolve owner object and event name for a code entry.
    let resolveEntryInfo (g: Graph) (entryName: string) : string option * string option =
        let ownerObj = g.EntryOwner.TryFind entryName
        let eventName =
            ownerObj |> Option.bind (fun obj ->
                g.ObjectEntries.TryFind obj
                |> Option.bind (fun cm ->
                    cm.Events |> List.tryFind (fun ev -> ev.CodeEntryName = entryName))
                |> Option.map (fun ev -> ev.EventName))
        ownerObj, eventName

    /// Get the event list for an object, or empty list if not found.
    let objectEvents (g: Graph) (objName: string) : EventEntry list =
        g.ObjectEntries.TryFind objName
        |> Option.map (fun cm -> cm.Events)
        |> Option.defaultValue []

    /// BFS from seeds via the given edge label/direction.
    /// Returns the set of all reachable nodes (including the seeds themselves).
    let bfsReachable (label: EdgeLabel) (dir: Direction) (seeds: string seq) (g: Graph) : HashSet<string> =
        let visited = HashSet<string>(seeds)
        let queue = Queue<string>(seeds)
        while queue.Count > 0 do
            let cur = queue.Dequeue()
            for next in neighbors label dir cur g do
                if visited.Add(next) then queue.Enqueue(next)
        visited

    /// Walk parent pointers to root, returning the ordered ancestor chain
    /// (from root to targetObject).
    let ancestorChain (g: Graph) (targetObject: string) : string list =
        let mutable result = []
        let mutable current = targetObject
        let mutable keepGoing = true
        while keepGoing do
            result <- current :: result
            match g.Objects.TryFind current with
            | Some o ->
                match o.Parent with
                | Some p -> current <- p
                | None -> keepGoing <- false
            | None -> keepGoing <- false
        List.rev result

// ── Graph builder ───────────────────────────────────────────────

/// Helper: build forward + reverse adjacency from a list of (source, target) pairs.
let private buildAdjacency (edges: (string * string) seq) : Adjacency =
    let fwd = Dictionary<string, ResizeArray<string>>()
    let rev = Dictionary<string, ResizeArray<string>>()

    let getOrAdd (d: Dictionary<string, ResizeArray<string>>) k =
        match d.TryGetValue(k) with
        | true, v -> v
        | _ ->
            let a = ResizeArray<string>()
            d.[k] <- a
            a

    for (src, tgt) in edges do
        (getOrAdd fwd src).Add(tgt)
        (getOrAdd rev tgt).Add(src)

    { Forward = fwd |> Seq.map (fun kv -> kv.Key, kv.Value |> Seq.distinct |> Seq.toList) |> Map.ofSeq
      Reverse = rev |> Seq.map (fun kv -> kv.Key, kv.Value |> Seq.distinct |> Seq.toList) |> Map.ofSeq }

/// Build the labeled property graph from raw Extract output.
let buildGraph
    (objects: ObjectInfo list)
    (codeEntries: CodeEntryIR list)
    (fieldDecls: FieldDecl list)
    (objectCodeMaps: ObjectCodeMap list)
    : Graph =

    let entryIndex =
        codeEntries |> Seq.map (fun ce -> ce.Name, ce) |> Map.ofSeq

    let entryOwner =
        objectCodeMaps
        |> Seq.collect (fun cm -> cm.Events |> Seq.map (fun e -> e.CodeEntryName, cm.ObjectName))
        |> Map.ofSeq

    let objectByName =
        objects |> Seq.map (fun o -> o.Name, o) |> Map.ofSeq

    // ── Call edges ──────────────────────────────────────────────
    let callEdges = ResizeArray<string * string>()
    let bareCallEdges = ResizeArray<string * string>()

    for ce in codeEntries do
        for call in ce.ScriptCalls do
            match Graph.resolveCallee entryIndex call.CalleeName with
            | Some resolved ->
                callEdges.Add(ce.Name, resolved)
                if call.WithTarget.IsNone then
                    bareCallEdges.Add(ce.Name, resolved)
            | None -> ()

    // ── With edges ──────────────────────────────────────────────
    let withEdges = ResizeArray<string * string>()
    for ce in codeEntries do
        for wb in ce.WithBlocks do
            if wb.TargetKind = ResolvedObject then
                withEdges.Add(ce.Name, wb.TargetName)

    // ── EPO edges ───────────────────────────────────────────────
    let epoEdges = ResizeArray<string * string>()
    for ce in codeEntries do
        for epo in ce.EventPerformObjects do
            epoEdges.Add(ce.Name, epo.ObjectName)

    // ── EP edges ────────────────────────────────────────────────
    let epEdges = ResizeArray<string * string>()
    for ce in codeEntries do
        for ep in ce.EventPerforms do
            epEdges.Add(ce.Name, $"{ep.EventType}:{ep.EventSubtype}")

    // ── DotAccess edges ─────────────────────────────────────────
    let dotEdges = ResizeArray<string * string>()
    for ce in codeEntries do
        for va in ce.VarAccesses do
            match va.Kind, va.TargetObj with
            | AccessKind.DotAccess, Some tobj -> dotEdges.Add(ce.Name, tobj)
            | _ -> ()

    // ── AncestorCheck edges ──────────────────────────────────────
    let ancCheckEdges = ResizeArray<string * string>()
    for ce in codeEntries do
        for objName in ce.AncestorChecks do
            ancCheckEdges.Add(ce.Name, objName)

    // ── Hierarchy edges ─────────────────────────────────────────
    let ancestorEdges = ResizeArray<string * string>()
    let descendantEdges = ResizeArray<string * string>()
    for o in objects do
        match o.Parent with
        | Some p ->
            ancestorEdges.Add(o.Name, p)       // child → parent
            descendantEdges.Add(p, o.Name)      // parent → child
        | None -> ()

    // ── Owner edges (object → code entry) ────────────────────────
    let ownerEdges = ResizeArray<string * string>()
    for cm in objectCodeMaps do
        for ev in cm.Events do
            ownerEdges.Add(cm.ObjectName, ev.CodeEntryName)

    // ── Field read/write indexes ────────────────────────────────
    let writes = Dictionary<string, ResizeArray<string * VarAccess>>()
    let reads  = Dictionary<string, ResizeArray<string * VarAccess>>()

    for ce in codeEntries do
        for va in ce.VarAccesses do
            let idx = if va.IsWrite then writes else reads
            let lst =
                match idx.TryGetValue(va.Field) with
                | true, l -> l
                | _ ->
                    let a = ResizeArray<string * VarAccess>()
                    idx.[va.Field] <- a
                    a
            lst.Add(ce.Name, va)

    let fieldWriteIndex =
        writes |> Seq.map (fun kv -> kv.Key, kv.Value |> Seq.toList) |> Map.ofSeq
    let fieldReadIndex =
        reads  |> Seq.map (fun kv -> kv.Key, kv.Value |> Seq.toList) |> Map.ofSeq

    // ── Script return expression index ──────────────────────────
    let scriptReturnIndex =
        codeEntries
        |> Seq.filter (fun ce -> not ce.ReturnExprs.IsEmpty)
        |> Seq.map (fun ce -> ce.Name, ce.ReturnExprs)
        |> Map.ofSeq

    // ── Assemble ────────────────────────────────────────────────
    let edges =
        [ Call,       buildAdjacency callEdges
          BareCall,   buildAdjacency bareCallEdges
          With,       buildAdjacency withEdges
          EPO,        buildAdjacency epoEdges
          EP,         buildAdjacency epEdges
          DotAccess,  buildAdjacency dotEdges
          AncestorCheck, buildAdjacency ancCheckEdges
          Ancestor,   buildAdjacency ancestorEdges
          Descendant, buildAdjacency descendantEdges
          Owner,      buildAdjacency ownerEdges ]
        |> Map.ofList

    { Edges        = edges
      Entries      = entryIndex
      Objects      = objectByName
      EntryOwner   = entryOwner
      ObjectEntries =
        objectCodeMaps |> Seq.map (fun cm -> cm.ObjectName, cm) |> Map.ofSeq
      FieldDecls   = fieldDecls
      FieldWriteIndex = fieldWriteIndex
      FieldReadIndex  = fieldReadIndex
      ScriptReturnIndex = scriptReturnIndex
      RegistryHints = Map.empty }
