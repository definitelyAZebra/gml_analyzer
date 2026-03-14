/// Reusable analysis primitives for composing queries.
///
/// Each primitive does ONE thing and exposes results as plain data.
/// Query functions compose these primitives rather than reimplementing
/// scope resolution, access collection, and signature extraction.
module GmlAnalyzer.Primitives

open GmlAnalyzer.Types
open GmlAnalyzer.Graph
open GmlAnalyzer.Select
open GmlAnalyzer.Compute


// ═══════════════════════════════════════════════════════════════════
// 1. ACCESS SITE — normalized access record
// ═══════════════════════════════════════════════════════════════════

/// A single field access attributed to a specific target type.
/// Embeds ScopedAccess + two computed fields (TargetType, IsBuiltin).
type AccessSiteRec = {| Sa: Compute.ScopedAccess; TargetType: string; IsBuiltin: bool |}

/// Composite field key used in signatures: "field" or "field.key".
let accessSiteFieldKey (site: AccessSiteRec) =
    match site.Sa.Va.DsMapKey with
    | Some k -> site.Sa.Va.Field + "." + k
    | None -> site.Sa.Va.Field

// ═══════════════════════════════════════════════════════════════════
// 4. ACTOR SIGNATURE — per-consumer field fingerprint
// ═══════════════════════════════════════════════════════════════════

/// A single field in a signature: name + read/write direction.
type FieldSig = {
    Field: string      // composite key ("field" or "field.key")
    HasRead: bool
    HasWrite: bool
}

/// One consumer's complete access fingerprint on a target type.
type ActorSignature = {
    Consumer: string
    ConsumerOwner: string option
    Mechanism: AccessKind
    Fields: FieldSig list
    /// Canonical string for dedup: sorted "field:R,field2:RW,field3:W"
    SignatureKey: string
}

/// Build per-consumer signatures from access sites.
/// Each consumer gets one signature per target type (already filtered before call).
let extractSignatures (sites: AccessSiteRec list) : ActorSignature list =
    sites
    |> List.groupBy (fun s -> s.Sa.EntryName)
    |> List.map (fun (consumer, accesses) ->
        let owner = accesses |> List.tryPick (fun a -> a.Sa.OwnerObject)
        let mechanism =
            accesses
            |> List.map (fun a -> a.Sa.Va.Kind)
            |> List.distinct
            |> function [m] -> m | _ -> Self  // mixed → default to Self

        let fields =
            accesses
            |> List.groupBy accessSiteFieldKey
            |> List.map (fun (fieldKey, fas) ->
                let hasR = fas |> List.exists (fun a -> not a.Sa.Va.IsWrite)
                let hasW = fas |> List.exists (fun a -> a.Sa.Va.IsWrite)
                { Field = fieldKey; HasRead = hasR; HasWrite = hasW })
            |> List.sortBy (fun f -> f.Field)

        let sigKey =
            fields
            |> List.map (fun f ->
                let suffix =
                    match f.HasRead, f.HasWrite with
                    | true, true  -> ":RW"
                    | true, false -> ":R"
                    | false, true -> ":W"
                    | _           -> ""
                f.Field + suffix)
            |> String.concat ","

        { Consumer = consumer
          ConsumerOwner = owner
          Mechanism = mechanism
          Fields = fields
          SignatureKey = sigKey })
    |> List.filter (fun s -> not s.Fields.IsEmpty)


// ═══════════════════════════════════════════════════════════════════
// 5. PROTOCOL GROUPING — deduplicate signatures into protocols
// ═══════════════════════════════════════════════════════════════════

/// An implicit protocol: a set of fields shared by one or more consumers.
type Protocol = {
    Fields: FieldSig list
    Consumers: string list
    SignatureKey: string
}

/// Group actor signatures by their canonical signature key.
/// Signatures with identical field sets merge into one protocol.
/// Then applies near-subset merging via Union-Find: if fieldSet(P1) ⊆ fieldSet(P2)
/// and |P2\P1| ≤ 2 (in either direction), the two protocols are merged.
/// Union-Find ensures deterministic results (no order-dependence) and
/// correct transitive closure (A ⊆ B ⊆ C all merge).
let groupIntoProtocols (signatures: ActorSignature list) : Protocol list =
    let initial =
        signatures
        |> List.groupBy (fun s -> s.SignatureKey)
        |> List.map (fun (sigKey, sigs) ->
            { Fields = sigs.Head.Fields
              Consumers = sigs |> List.map (fun s -> s.Consumer) |> List.distinct |> List.sort
              SignatureKey = sigKey })

    if initial.Length <= 1 then initial
    else

    let fieldSetOf (p: Protocol) =
        p.Fields |> List.map (fun f -> f.Field) |> Set.ofList

    let recomputeKey (fields: FieldSig list) =
        fields
        |> List.map (fun f ->
            let suffix =
                match f.HasRead, f.HasWrite with
                | true, true  -> ":RW"
                | true, false -> ":R"
                | false, true -> ":W"
                | _           -> ""
            f.Field + suffix)
        |> String.concat ","

    let arr = initial |> List.toArray
    let n = arr.Length
    let fieldSets = arr |> Array.map fieldSetOf

    // Union-Find with path compression + union by rank
    let parent = Array.init n id
    let ufRank = Array.create n 0

    let rec find x =
        if parent.[x] = x then x
        else
            parent.[x] <- find parent.[x]
            parent.[x]

    let union a b =
        let ra, rb = find a, find b
        if ra <> rb then
            if ufRank.[ra] < ufRank.[rb] then parent.[ra] <- rb
            elif ufRank.[ra] > ufRank.[rb] then parent.[rb] <- ra
            else parent.[rb] <- ra; ufRank.[ra] <- ufRank.[ra] + 1

    let isNearSubset (small: Set<string>) (large: Set<string>) =
        Set.isSubset small large && (Set.count large - Set.count small) <= 2

    for i in 0 .. n - 2 do
        for j in i + 1 .. n - 1 do
            if isNearSubset fieldSets.[i] fieldSets.[j] || isNearSubset fieldSets.[j] fieldSets.[i] then
                union i j

    // Group by root and merge each component
    [| 0 .. n - 1 |]
    |> Array.groupBy find
    |> Array.map (fun (_, indices) ->
        let protos = indices |> Array.map (fun i -> arr.[i])
        let allFields =
            protos
            |> Array.collect (fun p -> p.Fields |> List.toArray)
            |> Array.groupBy (fun f -> f.Field)
            |> Array.map (fun (_, fs) ->
                { fs.[0] with
                    HasRead = fs |> Array.exists (fun f -> f.HasRead)
                    HasWrite = fs |> Array.exists (fun f -> f.HasWrite) })
            |> Array.sortBy (fun f -> f.Field)
            |> Array.toList
        let allConsumers =
            protos
            |> Array.collect (fun p -> p.Consumers |> List.toArray)
            |> Array.distinct
            |> Array.sort
            |> Array.toList
        { Fields = allFields; Consumers = allConsumers; SignatureKey = recomputeKey allFields })
    |> Array.toList
    |> List.sortByDescending (fun p -> p.Consumers.Length)


// ═══════════════════════════════════════════════════════════════════
// 6. ACCESS SITE COLLECTION — Graph-based
// ═══════════════════════════════════════════════════════════════════

/// Collect all access sites for a target object's entire lineage
/// using Graph + Select + Compute.
let collectAccessSitesForLineage
    (graph: Graph)
    (targetObj: string)
    : Set<string> * string list * AccessSiteRec list =

    let chain = Graph.ancestorChain graph targetObj
    let ancestorSet = Set.ofList chain
    let lineageSet = Select.eval graph (Select.lineage targetObj)
    let reachable = Select.eval graph (Select.reachableScope targetObj)
    let selfContext = Select.eval graph (Select.selfContextScope targetObj)

    let internalAccesses, externalAccesses =
        Compute.collectScopedAccesses graph targetObj lineageSet reachable selfContext (fun _ -> true)

    let toSiteRec (a: Compute.ScopedAccess) : AccessSiteRec =
        let targetType =
            match a.Va.TargetObj with
            | Some obj -> obj
            | None -> a.OwnerObject |> Option.defaultValue targetObj
        {| Sa = a; TargetType = targetType; IsBuiltin = isBuiltinVar a.Va.Field |}

    ancestorSet,
    chain,
    List.append
        (internalAccesses |> List.map toSiteRec)
        (externalAccesses |> List.map toSiteRec)

// ═══════════════════════════════════════════════════════════════════
// 7. FIELD ORIGIN RESOLVER
// ═══════════════════════════════════════════════════════════════════

/// Resolve field origins using Graph.FieldDecls.
let resolveFieldOrigins
    (graph: Graph)
    (ancestorChain: string list)
    (lineageSet: Set<string>)
    (fieldNames: string seq)
    : Map<string, string> =

    let declIndex =
        graph.FieldDecls
        |> Seq.filter (fun fd -> lineageSet.Contains fd.DeclaredIn)
        |> Seq.groupBy (fun fd -> fd.Name)
        |> Seq.map (fun (name, decls) ->
            let declObjects = decls |> Seq.map (fun fd -> fd.DeclaredIn) |> Set.ofSeq
            let highest =
                ancestorChain
                |> List.tryFind (fun a -> declObjects.Contains a)
                |> Option.defaultWith (fun () -> declObjects |> Seq.head)
            name, highest)
        |> Map.ofSeq

    fieldNames
    |> Seq.map (fun fieldKey ->
        let baseField =
            let dot = fieldKey.IndexOf('.')
            if dot > 0 then fieldKey.[..dot-1] else fieldKey
        let origin =
            if builtinVars.Contains baseField then "(builtin)"
            else
                declIndex
                |> Map.tryFind baseField
                |> Option.defaultValue "(?)"
        fieldKey, origin)
    |> Map.ofSeq
