/// Core: Select algebra — closed Boolean algebra for graph navigation.
///
/// Select expressions describe WHICH nodes to select from the graph.
/// They are composed via set operations (Meet/Join/Diff) and graph
/// traversals (Neighbors/Closure).
///
/// This is the "WHERE" half of Query = SELECT × COMPUTE.
/// The "WHAT" half lives in Compute.fs.
module GmlAnalyzer.Select

open System.Collections.Generic
open GmlAnalyzer.Graph

// ── Select algebra ──────────────────────────────────────────────

/// A declarative expression selecting a set of graph nodes.
///
/// Forms a Boolean algebra:
///   Meet = intersection (∧)
///   Join = union (∨)
///   Diff = difference (A \ B)
///
/// Plus graph navigation:
///   Neighbors = one-hop adjacency
///   Closure   = transitive closure (BFS)
///
/// Plus attribute filtering:
///   Filter = keep nodes satisfying a predicate
type Select =
    /// Select a single node by exact ID.
    | From of node: string
    /// One-hop neighbors of the selected set along the given edge label.
    | Neighbors of inner: Select * dir: Direction * label: EdgeLabel
    /// Transitive closure (BFS) from the selected set along the given edge label.
    | Closure of inner: Select * dir: Direction * label: EdgeLabel
    /// Set intersection.
    | Meet of Select * Select
    /// Set union.
    | Join of Select * Select
    /// Set difference: left \ right.
    | Diff of Select * Select
    /// Keep only nodes where the predicate holds.
    | Filter of inner: Select * pred: (string -> Graph -> bool)

// ── Interpreter ─────────────────────────────────────────────────

/// Evaluate a Select expression against a Graph, returning the selected node set.
let rec eval (g: Graph) (s: Select) : Set<string> =
    match s with
    | From node ->
        if g.Entries.ContainsKey node || g.Objects.ContainsKey node
        then Set.singleton node
        else Set.empty

    | Neighbors(inner, dir, label) ->
        let seeds = eval g inner
        seeds
        |> Set.toSeq
        |> Seq.collect (fun n -> Graph.neighbors label dir n g)
        |> Set.ofSeq

    | Closure(inner, dir, label) ->
        let seeds = eval g inner
        Graph.bfsReachable label dir seeds g |> Set.ofSeq

    | Meet(a, b) ->
        Set.intersect (eval g a) (eval g b)

    | Join(a, b) ->
        Set.union (eval g a) (eval g b)

    | Diff(a, b) ->
        Set.difference (eval g a) (eval g b)

    | Filter(inner, pred) ->
        eval g inner |> Set.filter (fun n -> pred n g)

// ── Convenience combinators ─────────────────────────────────────

/// All direct callers of a code entry (one hop reverse on Call edges).
let directCallers (target: string) : Select =
    Neighbors(From target, Rev, Call)

/// All transitive callers (BFS reverse on Call edges).
/// Includes the target itself in the closure.
let allCallers (target: string) : Select =
    Closure(From target, Rev, Call)

/// Ancestor chain: target → parent → grandparent → ...
let ancestors (objName: string) : Select =
    Closure(From objName, Fwd, Ancestor)

/// All descendants (inclusive).
let allDescendants (objName: string) : Select =
    Closure(From objName, Fwd, Descendant)

/// Lineage = ancestors ∪ descendants.
let lineage (objName: string) : Select =
    Join(ancestors objName, allDescendants objName)

// ── Filter predicates ───────────────────────────────────────────

/// Node exists as a code entry in the graph.
let isEntry (name: string) (g: Graph) : bool =
    g.Entries.ContainsKey name

/// Node exists as an object definition in the graph.
let isObject (name: string) (g: Graph) : bool =
    g.Objects.ContainsKey name

// ── Query scope combinators ──────────────────────────────────────
//
// Design note: the V1 findReachable was a 5-phase BFS with a priority
// monoid (Direct > ViaWith > ViaEPO > ViaCall) producing decorated
// Map<string, ReachReason>.  Analysis showed ReachReason is dead data
// — never displayed in any output format.  The five phases decompose
// into three atomic Select operations:
//
//   Phase 1 (Direct)        →  Neighbors(Owner, Fwd, lineage)
//   Phase 2 (ViaWith)       →  Neighbors(With, Rev, lineage)
//   Phase 3 (ViaEPO)        →  Neighbors(EPO,  Rev, lineage)
//   Phase 4 (call closure)  →  Closure(Call, Fwd, union of above)
//   Phase 5 (self-context)  →  Closure(BareCall, Fwd, reachable \ context-switchers)

/// Entries owned by objects in the given set (via Owner edges).
let ownedBy (objs: Select) : Select =
    Neighbors(objs, Fwd, Owner)

/// Full reachability scope for a target object's lineage.
///   = Closure(Call, Fwd, owned ∪ with⁻¹ ∪ epo⁻¹)
let reachableScope (objName: string) : Select =
    let lin = lineage objName
    let seeds =
        Join(ownedBy lin,
         Join(Neighbors(lin, Rev, With),
              Neighbors(lin, Rev, EPO)))
    Closure(seeds, Fwd, Call)

/// Self-context scope: entries where `self` = lineage instance.
///   = Closure(BareCall, Fwd, reachable \ (with⁻¹ ∪ epo⁻¹ \ owned))
let selfContextScope (objName: string) : Select =
    let lin = lineage objName
    let owned = ownedBy lin
    let contextSwitchers = Join(Neighbors(lin, Rev, With), Neighbors(lin, Rev, EPO))
    let seeds = Diff(reachableScope objName, Diff(contextSwitchers, owned))
    Closure(seeds, Fwd, BareCall)
