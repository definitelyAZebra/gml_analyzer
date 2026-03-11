/// Reusable analysis primitives for composing queries.
///
/// Each primitive does ONE thing and exposes results as plain data.
/// Query functions compose these primitives rather than reimplementing
/// scope resolution, access collection, and signature extraction.
module GmlAnalyzer.Primitives

open GmlAnalyzer.Types
open GmlAnalyzer.Analysis


// ═══════════════════════════════════════════════════════════════════
// 1. ACCESS SITE — normalized access record
// ═══════════════════════════════════════════════════════════════════

/// A single field access attributed to a specific target type.
/// This is the fundamental unit for protocol extraction.
type AccessSite = {
    /// The object type being accessed (the "interface name").
    /// Source: with-target for Self accesses, TargetObj for DotAccess.
    TargetType: string
    /// Field name (without ds_map key).
    Field: string
    /// ds_map key if statically resolved (e.g. "Duration").
    DsMapKey: string option
    IsWrite: bool
    /// Code entry that performs this access.
    Consumer: string
    /// Object that owns the consumer code entry (if it's an event handler).
    ConsumerOwner: string option
    /// How the access is performed.
    Mechanism: AccessKind
    WrittenExpr: string option
    ReadContext: string option
    /// True for GML engine variables (x, y, image_alpha, etc.).
    IsBuiltin: bool
    SourceLine: int
}

/// Composite field key used in signatures: "field" or "field.key".
let accessSiteFieldKey (site: AccessSite) =
    match site.DsMapKey with
    | Some k -> site.Field + "." + k
    | None -> site.Field

/// Collect all access sites for a given target object.
///
/// Delegates to Analysis.collectScopedAccesses, which uses the full
/// 5-phase reachability model (Direct, ViaWith, ViaEPO, ViaCall BFS,
/// calledFromDirect BFS) to discover all code entries that can touch
/// the target's lineage, then classifies each access as internal or
/// external.
let collectAccessSites (ctx: AnalysisContext) (targetObj: string) : AccessSite list =
    let scope = buildTargetScope ctx targetObj
    let internalAccesses, externalAccesses =
        collectScopedAccesses ctx scope (fun _ -> true)

    let toAccessSite (a: ScopedAccess) =
        { TargetType    = targetObj
          Field         = a.Va.Field
          DsMapKey      = a.Va.DsMapKey
          IsWrite       = a.Va.IsWrite
          Consumer      = a.EntryName
          ConsumerOwner = a.OwnerObject
          Mechanism     = a.Va.Kind
          WrittenExpr   = a.Va.WrittenExpr
          ReadContext    = a.Va.ReadContext
          IsBuiltin     = isBuiltinVar a.Va.Field
          SourceLine    = a.Va.SourceLine }

    List.append
        (internalAccesses |> List.map toAccessSite)
        (externalAccesses |> List.map toAccessSite)

/// Collect all access sites for a target object's entire lineage in one pass.
///
/// Unlike collectAccessSites (which builds a separate scope per object,
/// requiring N scope computations for N lineage members), this builds a
/// single TargetScope and derives each site's TargetType from the actual
/// access target (va.TargetObj for explicit targets, OwnerObject for
/// internal Self accesses).
let collectAccessSitesForLineage (ctx: AnalysisContext) (targetObj: string) : TargetScope * AccessSite list =
    let scope = buildTargetScope ctx targetObj
    let internalAccesses, externalAccesses =
        collectScopedAccesses ctx scope (fun _ -> true)

    let toAccessSite (a: ScopedAccess) =
        let targetType =
            match a.Va.TargetObj with
            | Some obj -> obj
            | None -> a.OwnerObject |> Option.defaultValue targetObj
        { TargetType    = targetType
          Field         = a.Va.Field
          DsMapKey      = a.Va.DsMapKey
          IsWrite       = a.Va.IsWrite
          Consumer      = a.EntryName
          ConsumerOwner = a.OwnerObject
          Mechanism     = a.Va.Kind
          WrittenExpr   = a.Va.WrittenExpr
          ReadContext    = a.Va.ReadContext
          IsBuiltin     = isBuiltinVar a.Va.Field
          SourceLine    = a.Va.SourceLine }

    scope,
    List.append
        (internalAccesses |> List.map toAccessSite)
        (externalAccesses |> List.map toAccessSite)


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
let extractSignatures (sites: AccessSite list) : ActorSignature list =
    sites
    |> List.groupBy (fun s -> s.Consumer)
    |> List.map (fun (consumer, accesses) ->
        let owner = accesses |> List.tryPick (fun a -> a.ConsumerOwner)
        let mechanism =
            accesses
            |> List.map (fun a -> a.Mechanism)
            |> List.distinct
            |> function [m] -> m | _ -> Self  // mixed → default to Self

        let fields =
            accesses
            |> List.groupBy accessSiteFieldKey
            |> List.map (fun (fieldKey, fas) ->
                let hasR = fas |> List.exists (fun a -> not a.IsWrite)
                let hasW = fas |> List.exists (fun a -> a.IsWrite)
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
// 6. FIELD ORIGIN RESOLVER
// ═══════════════════════════════════════════════════════════════════

/// For each field name, find the object that first declares it
/// (highest ancestor in the chain).  Returns "(builtin)" for engine
/// variables, "(?)" for undeclared fields.
let resolveFieldOrigins
    (ctx: AnalysisContext)
    (scope: TargetScope)
    (fieldNames: string seq)
    : Map<string, string> =

    let ancestors = scope.AncestorChain
    let lineageSet = scope.LineageSet

    // field → declaring object (highest ancestor that declares it)
    let declIndex =
        ctx.IR.FieldDecls
        |> Seq.filter (fun fd -> lineageSet.Contains fd.DeclaredIn)
        |> Seq.groupBy (fun fd -> fd.Name)
        |> Seq.map (fun (name, decls) ->
            let declObjects = decls |> Seq.map (fun fd -> fd.DeclaredIn) |> Set.ofSeq
            let highest =
                ancestors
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
