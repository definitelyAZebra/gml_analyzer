/// Layer 2: Query engine — consumes AnalysisContext for fast repeated queries.
///
/// All public functions take an AnalysisContext (pre-built from CodeIR) and
/// return typed result records that can be serialized as JSON or formatted as text.
module GmlAnalyzer.Query

open System
open System.Collections.Generic
open GmlAnalyzer.Types
open GmlAnalyzer.Analysis
open GmlAnalyzer.Fmt
open GmlAnalyzer.AccessView

// ═══════════════════════════════════════════════════════════════════
// 1. QUERY: field analysis for a named object
// ═══════════════════════════════════════════════════════════════════

/// Canonical declaration of a field + any subclass overrides.
type FieldEntry = {
    Name: string
    Canonical: FieldDecl
    /// Subclass overrides: (objectName, defaultValue).
    Overrides: (string * string) list
}

/// A single instance-variable reference in a code entry.
type FieldRef = {
    Field: string
    IsWrite: bool
    Kind: AccessKind
    TargetObj: string option
    /// For writes: the right-hand-side expression (e.g. "spr_hero", "0", "ds_list_create()").
    WrittenExpr: string option
    /// For reads: the innermost expression this read participates in.
    ReadContext: string option
    /// For ds_map keyed operations: the string literal key if statically resolvable.
    DsMapKey: string option
    CodeEntry: string
    OwnerObject: string option
    /// How this code entry became relevant to the target family.
    Reach: ReachReason
}

type FieldAnalysis = {
    TargetObject: string
    AncestorChain: string list
    /// ancestors ∪ descendants — the full "code scope".
    LineageSet: Set<string>
    Fields: FieldEntry list
    InternalRefs: FieldRef list
    ExternalRefs: FieldRef list
}

/// Run a field analysis query for a target object.
/// maxDepth: how many ancestor levels to include fields from (0 = own only, Int32.MaxValue = all).
let analyzeFields (ctx: AnalysisContext) (targetObject: string) (maxDepth: int) : FieldAnalysis =
    let scope = buildTargetScope ctx targetObject

    // Depth-limited ancestor set for field collection.
    let fieldAncestorList =
        if maxDepth >= scope.AncestorChain.Length - 1 then scope.AncestorChain
        else scope.AncestorChain |> List.take (maxDepth + 1)
    let fieldAncestorSet = Set.ofList fieldAncestorList

    // ── Create-chain scripts: BFS from Create/PreCreate events only ──
    //    Used for implicit field discovery (much narrower than calledFromDirect,
    //    which traverses from ALL events and pulls in combat/trading systems).
    let createChainScripts =
        let scripts = HashSet<string>()
        let bfs = Queue<string>()
        for cm in ctx.IR.ObjectCodeMaps do
            if fieldAncestorSet.Contains cm.ObjectName then
                for ev in cm.Events do
                    if ev.EventName.StartsWith("Create") || ev.EventName.StartsWith("PreCreate") then
                        if scripts.Add(ev.CodeEntryName) then
                            bfs.Enqueue(ev.CodeEntryName)
        while bfs.Count > 0 do
            let current = bfs.Dequeue()
            match ctx.CallGraph.TryFind current with
            | Some callees ->
                for callee in callees do
                    if scripts.Add(callee) then bfs.Enqueue(callee)
            | None -> ()
        scripts

    // ── Fields: depth-limited ancestor chain + implicit from Create-chain ──
    let chainIndex =
        scope.AncestorChain |> List.mapi (fun i n -> n, i) |> Map.ofList

    let canonicalByName =
        ctx.IR.FieldDecls
        |> List.filter (fun fd -> fieldAncestorSet.Contains fd.DeclaredIn)
        |> List.groupBy (fun fd -> fd.Name)
        |> List.map (fun (name, decls) ->
            let canonical =
                decls
                |> List.sortBy (fun d ->
                    // Prefer Create/PreCreate declarations (real defaults) over
                    // non-Create event writes that happen to declare the same field.
                    let isCreate =
                        d.DeclaredEvent.StartsWith("Create")
                        || d.DeclaredEvent.StartsWith("PreCreate")
                    let createPriority = if isCreate then 0 else 1
                    createPriority, (chainIndex |> Map.tryFind d.DeclaredIn |> Option.defaultValue 999))
                |> List.head
            name, canonical)
        |> Map.ofList

    let overridesByName =
        ctx.IR.FieldDecls
        |> List.filter (fun fd ->
            not (fieldAncestorSet.Contains fd.DeclaredIn)
            && scope.DescendantSet.Contains fd.DeclaredIn
            && canonicalByName.ContainsKey fd.Name)
        |> List.groupBy (fun fd -> fd.Name)
        |> Map.ofList

    // ── Implicit fields: Self writes in Create-chain scripts that
    //    have no FieldDecl from any ancestor Create event. ──
    let implicitByName =
        let firstSeen = System.Collections.Generic.Dictionary<string, string>()
        for ce in ctx.IR.CodeEntries do
            if createChainScripts.Contains ce.Name then
                for va in ce.VarAccesses do
                    if va.IsWrite && va.Kind = Self && va.TargetObj.IsNone
                       && not (canonicalByName.ContainsKey va.Field)
                       && not (firstSeen.ContainsKey va.Field) then
                        firstSeen.[va.Field] <- ce.Name
        firstSeen
        |> Seq.map (fun kv ->
            let fieldName = kv.Key
            let entryName = kv.Value
            let declaredIn =
                if entryName.StartsWith("gml_GlobalScript_") then entryName.["gml_GlobalScript_".Length..]
                elif entryName.StartsWith("gml_Script_") then entryName.["gml_Script_".Length..]
                else entryName
            fieldName,
            { Name          = fieldName
              DeclaredIn    = declaredIn
              DeclaredEvent = ""
              DefaultValue  = ""
              InferredType  = TUnknown })
        |> Map.ofSeq

    let fieldEntries =
        [ yield!
            canonicalByName
            |> Map.toList
            |> List.map (fun (name, canonical) ->
                let overrides =
                    overridesByName
                    |> Map.tryFind name
                    |> Option.defaultValue []
                    |> List.map (fun fd -> fd.DeclaredIn, fd.DefaultValue)
                    |> List.sortBy fst
                { Name = name; Canonical = canonical; Overrides = overrides })
          yield!
            implicitByName
            |> Map.toList
            |> List.map (fun (name, decl) ->
                { Name = name; Canonical = decl; Overrides = [] }) ]
        |> List.sortBy (fun fe -> fe.Name)

    let targetFieldNames =
        Set.union
            (canonicalByName |> Map.toSeq |> Seq.map fst |> Set.ofSeq)
            (implicitByName  |> Map.toSeq |> Seq.map fst |> Set.ofSeq)

    // ── Collect refs (delegated to shared infrastructure) ─────
    let toFieldRef (a: ScopedAccess) : FieldRef =
        { Field       = a.Va.Field
          IsWrite     = a.Va.IsWrite
          Kind        = a.Va.Kind
          TargetObj   = a.Va.TargetObj
          WrittenExpr = a.Va.WrittenExpr
          ReadContext = a.Va.ReadContext
          DsMapKey    = a.Va.DsMapKey
          CodeEntry   = a.EntryName
          OwnerObject = a.OwnerObject
          Reach       = a.Reach }

    let internalAccesses, externalAccesses =
        collectScopedAccesses ctx scope targetFieldNames.Contains

    { TargetObject = targetObject
      AncestorChain = scope.AncestorChain
      LineageSet    = scope.LineageSet
      Fields        = fieldEntries
      InternalRefs  = internalAccesses |> List.map toFieldRef
      ExternalRefs  = externalAccesses |> List.map toFieldRef }


// ═══════════════════════════════════════════════════════════════════
// 2. QUERY: callers of a script / code entry
// ═══════════════════════════════════════════════════════════════════

type CallerEntry = {
    CodeEntry: string
    OwnerObject: string option
    EventName: string option
}

type CallersResult = {
    Target: string
    Found: bool
    DirectCallers: CallerEntry list
    TransitiveCallers: CallerEntry list
}

let private makeCallerEntry (ctx: AnalysisContext) (entryName: string) : CallerEntry =
    let ownerObj, eventName = resolveEntryInfo ctx entryName
    { CodeEntry = entryName; OwnerObject = ownerObj; EventName = eventName }

/// Find all callers of a named script or code entry (direct + transitive).
/// The query name may be a bare script name ("scr_loot_drop") or the full
/// code entry name ("gml_GlobalScript_scr_loot_drop").
let analyzeCallers (ctx: AnalysisContext) (queryName: string) : CallersResult =
    let resolvedTarget =
        resolveCallee ctx.EntryIndex queryName
        |> Option.orElse (if ctx.EntryIndex.ContainsKey queryName then Some queryName else None)

    match resolvedTarget with
    | None ->
        { Target = queryName; Found = false; DirectCallers = []; TransitiveCallers = [] }
    | Some target ->
        let directNames =
            ctx.ReverseCallGraph |> Map.tryFind target |> Option.defaultValue []

        // BFS upward through the reverse call graph.
        let visited = HashSet<string>()
        let queue   = Queue<string>()
        for n in directNames do
            if visited.Add(n) then queue.Enqueue(n)

        while queue.Count > 0 do
            let cur = queue.Dequeue()
            match ctx.ReverseCallGraph.TryFind cur with
            | Some callers ->
                for c in callers do
                    if visited.Add(c) then queue.Enqueue(c)
            | None -> ()

        { Target            = target
          Found             = true
          DirectCallers     = directNames |> List.map (makeCallerEntry ctx)
          TransitiveCallers = visited |> Seq.map (makeCallerEntry ctx) |> Seq.toList }


// ═══════════════════════════════════════════════════════════════════
// 3. QUERY: all write-sites for a named field (global)
// ═══════════════════════════════════════════════════════════════════

type FieldWriteRef = {
    Field: string
    CodeEntry: string
    OwnerObject: string option
    Kind: AccessKind
    TargetObj: string option
    WrittenExpr: string option
}

type FieldWritesResult = {
    Field: string
    Found: bool
    Writes: FieldWriteRef list
}

/// Find every code entry that writes a named field anywhere in the game.
let analyzeFieldWrites (ctx: AnalysisContext) (fieldName: string) : FieldWritesResult =
    match ctx.FieldWriteIndex.TryFind fieldName with
    | None ->
        { Field = fieldName; Found = false; Writes = [] }
    | Some pairs ->
        let writes =
            pairs
            |> List.map (fun (entryName, va) ->
                { Field       = va.Field
                  CodeEntry   = entryName
                  OwnerObject = ctx.CodeToObject.TryFind entryName
                  Kind        = va.Kind
                  TargetObj   = va.TargetObj
                  WrittenExpr = va.WrittenExpr })
            |> List.sortBy (fun r -> r.CodeEntry)
        { Field = fieldName; Found = true; Writes = writes }


// ── formatFieldSummary ────────────────────────────────────────────
//
// Compact field summary: tabular view grouped by declaration source,
// with per-field R/W counts.

let formatFieldSummary (analysis: FieldAnalysis) (externalOnly: bool) : string =
    let sb = System.Text.StringBuilder()
    let ln (s: string) = sb.AppendLine(s) |> ignore
    let blank () = sb.AppendLine("") |> ignore

    ln $"\u2550\u2550\u2550 Field Summary: {analysis.TargetObject} \u2550\u2550\u2550"
    blank ()

    if analysis.AncestorChain.Length <= 6 then
        let chain = analysis.AncestorChain |> String.concat " \u2192 "
        ln $"Ancestors ({analysis.AncestorChain.Length}): {chain}"
    else
        ln $"Ancestors ({analysis.AncestorChain.Length}):"
        for obj in analysis.AncestorChain do ln $"  {obj}"
    ln $"Code scope: {analysis.LineageSet.Count} objects"
    blank ()

    // Per-field R/W counts
    let intByField = analysis.InternalRefs |> List.groupBy (fun r -> r.Field) |> Map.ofList
    let extByField = analysis.ExternalRefs |> List.groupBy (fun r -> r.Field) |> Map.ofList

    let fieldStats =
        analysis.Fields
        |> List.map (fun fe ->
            let intRefs = intByField |> Map.tryFind fe.Name |> Option.defaultValue []
            let extRefs = extByField |> Map.tryFind fe.Name |> Option.defaultValue []
            let intR = intRefs |> List.filter (fun r -> not r.IsWrite) |> List.length
            let intW = intRefs |> List.filter (fun r -> r.IsWrite) |> List.length
            let extR = extRefs |> List.filter (fun r -> not r.IsWrite) |> List.length
            let extW = extRefs |> List.filter (fun r -> r.IsWrite) |> List.length
            fe, intR, intW, extR, extW)
        |> (if externalOnly then
                List.filter (fun (_, _, _, extR, extW) -> extR + extW > 0)
            else id)

    // Group by DeclaredIn, sorted by ancestor chain order
    let ancestorIndex =
        analysis.AncestorChain |> List.mapi (fun i n -> n, i) |> Map.ofList

    let groups =
        fieldStats
        |> List.groupBy (fun (fe, _, _, _, _) -> fe.Canonical.DeclaredIn)
        |> List.sortBy (fun (src, _) ->
            ancestorIndex |> Map.tryFind src |> Option.defaultValue 999)

    let tableHeader = sprintf "  %-32s %-16s %4s %4s %4s %4s" "Field" "Default" "iR" "iW" "xR" "xW"
    let separator   = "  " + System.String('\u2500', 78)

    for src, fields in groups do
        let label =
            if src = analysis.TargetObject then $"Own ({src}, {fields.Length})"
            elif analysis.AncestorChain |> List.contains src then $"Inherited from {src} ({fields.Length})"
            else $"Implicit via {src} ({fields.Length})"
        ln $"\u2500\u2500\u2500 {label}"
        ln tableHeader
        ln separator
        for (fe, intR, intW, extR, extW) in fields |> List.sortBy (fun (fe, _, _, _, _) -> fe.Name) do
            let def =
                let d = fe.Canonical.DefaultValue
                if d.Length > 14 then d.[..11] + ".." else d
            let intRs = if intR > 0 then string intR else "\u00b7"
            let intWs = if intW > 0 then string intW else "\u00b7"
            let extRs = if extR > 0 then string extR else "\u00b7"
            let extWs = if extW > 0 then string extW else "\u00b7"
            ln (sprintf "  %-32s %-16s %4s %4s %4s %4s" fe.Name def intRs intWs extRs extWs)
        blank ()

    let totalFields = fieldStats |> List.length
    let totalIntR = fieldStats |> List.sumBy (fun (_, r, _, _, _) -> r)
    let totalIntW = fieldStats |> List.sumBy (fun (_, _, w, _, _) -> w)
    let totalExtR = fieldStats |> List.sumBy (fun (_, _, _, r, _) -> r)
    let totalExtW = fieldStats |> List.sumBy (fun (_, _, _, _, w) -> w)
    ln $"Total: {totalFields} fields, {totalIntR + totalIntW} internal refs, {totalExtR + totalExtW} external refs"
    blank ()
    sb.ToString()

// ── formatContracts ───────────────────────────────────────────────
//
// External behaviour contract view: who talks to this object and how?
// Two pivots of ExternalRefs:
//   1. By Actor  — each external script/event → fields it reads/writes
//   2. By Field  — each externally-accessed field → actors that touch it

let formatContracts (analysis: FieldAnalysis) : string =
    let sb = System.Text.StringBuilder()
    let ln (s: string) = sb.AppendLine(s) |> ignore
    let blank () = sb.AppendLine("") |> ignore

    let extRefs = analysis.ExternalRefs

    ln $"\u2550\u2550\u2550 External Contracts: {analysis.TargetObject} \u2550\u2550\u2550"
    blank ()

    // ── Gather stats ──
    let extByField = extRefs |> List.groupBy (fun r -> r.Field) |> Map.ofList
    let extByActor = extRefs |> List.groupBy (fun r -> r.CodeEntry) |> Map.ofList
    let fieldCount = extByField.Count
    let actorCount = extByActor.Count

    ln $"{fieldCount} fields, {actorCount} actors, {extRefs.Length} refs"
    blank ()

    // ── Section 1: By Actor ──
    ln "\u2500\u2500\u2500 By Actor \u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500"
    blank ()

    let actorGroups =
        extByActor
        |> Map.toList
        |> List.sortByDescending (fun (_, refs) -> refs.Length)

    for actor, refs in actorGroups do
        let name = fmtEntry actor

        // Access mechanism annotation
        let mechanisms =
            refs |> List.map (fun r -> r.Kind) |> List.distinct
        let mechStr =
            match mechanisms with
            | [Self]      -> " [with]"
            | [DotAccess] -> " [dot]"
            | [Other]     -> " [other]"
            | _ when mechanisms.Length > 1 -> " [mixed]"
            | _ -> ""

        ln $"\u25cb {name}  ({refs.Length} refs){mechStr}"

        let reads  = refs |> List.filter (fun r -> not r.IsWrite)
        let writes = refs |> List.filter (fun r -> r.IsWrite)

        if not reads.IsEmpty then
            let fieldCounts =
                reads
                |> List.countBy (fun r -> r.Field)
                |> List.sortByDescending snd
            let parts =
                fieldCounts
                |> List.map (fun (f, n) -> if n = 1 then f else $"{f} \u00d7{n}")
            let readLine = parts |> String.concat ", "
            ln $"  Read:  {readLine}"

        if not writes.IsEmpty then
            let fieldCounts =
                writes
                |> List.countBy (fun r -> r.Field)
                |> List.sortByDescending snd
            let parts =
                fieldCounts
                |> List.map (fun (f, n) ->
                    // Show written expressions for small groups
                    let exprs =
                        writes
                        |> List.filter (fun r -> r.Field = f)
                        |> List.choose (fun r -> r.WrittenExpr)
                        |> List.distinct
                    let exprStr =
                        if exprs.IsEmpty then ""
                        elif exprs.Length <= 2 then
                            let vals = exprs |> List.map sanitizeStr |> String.concat "|"
                            $" \u2190 {vals}"
                        else $" \u2190 ({exprs.Length} values)"
                    if n = 1 then $"{f}{exprStr}" else $"{f} \u00d7{n}{exprStr}")
            let writeLine = parts |> String.concat ", "
            ln $"  Write: {writeLine}"

        blank ()

    // ── Section 2: By Field ──
    ln "\u2500\u2500\u2500 By Field \u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500"
    blank ()

    let fieldGroups =
        extByField
        |> Map.toList
        |> List.sortByDescending (fun (_, refs) -> refs.Length)

    for field, refs in fieldGroups do
        let reads  = refs |> List.filter (fun r -> not r.IsWrite)
        let writes = refs |> List.filter (fun r -> r.IsWrite)
        let rStr = if reads.IsEmpty  then "" else $"xR={reads.Length}"
        let wStr = if writes.IsEmpty then "" else $"xW={writes.Length}"
        let stat = [rStr; wStr] |> List.filter (fun s -> s <> "") |> String.concat ", "
        ln $"\u25aa {field}  ({stat})"

        if not reads.IsEmpty then
            let actorCounts =
                reads
                |> List.countBy (fun r -> r.CodeEntry)
                |> List.sortByDescending snd
                |> List.map (fun (ce, n) ->
                    let name = fmtEntry ce
                    if n = 1 then name else $"{name} \u00d7{n}")
            let readLine = actorCounts |> String.concat ", "
            ln $"  Read:  {readLine}"

        if not writes.IsEmpty then
            let actorCounts =
                writes
                |> List.countBy (fun r -> r.CodeEntry)
                |> List.sortByDescending snd
                |> List.map (fun (ce, n) ->
                    let name = fmtEntry ce
                    if n = 1 then name else $"{name} \u00d7{n}")
            let writeLine = actorCounts |> String.concat ", "
            ln $"  Write: {writeLine}"

        blank ()

    // ── Section 3: By ds_map Key ──
    // For fields that are ds_maps (data, attributes_data, etc.), show key-level access breakdown.
    let allRefs = List.append analysis.InternalRefs analysis.ExternalRefs
    let keyedRefs = allRefs |> List.filter (fun r -> r.DsMapKey.IsSome)
    if not keyedRefs.IsEmpty then
        let keyedByField = keyedRefs |> List.groupBy (fun r -> r.Field)
        ln "\u2500\u2500\u2500 By ds_map Key \u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500\u2500"
        blank ()

        for field, refs in keyedByField |> List.sortByDescending (fun (_, rs) -> rs.Length) do
            let dynamicCount =
                allRefs |> List.filter (fun r -> r.Field = field && r.DsMapKey.IsNone) |> List.length
            ln $"\u25aa {field}  ({refs.Length} keyed, {dynamicCount} dynamic)"
            let byKey =
                refs
                |> List.groupBy (fun r -> r.DsMapKey.Value)
                |> List.sortByDescending (fun (_, rs) -> rs.Length)
            for key, krefs in byKey do
                let reads  = krefs |> List.filter (fun r -> not r.IsWrite) |> List.length
                let writes = krefs |> List.filter (fun r -> r.IsWrite) |> List.length
                let intCount = krefs |> List.filter (fun r ->
                    match r.OwnerObject with
                    | Some obj -> analysis.LineageSet.Contains obj
                    | None -> false) |> List.length
                let extCount = krefs.Length - intCount
                let rStr = if reads > 0  then $"R={reads}" else ""
                let wStr = if writes > 0 then $"W={writes}" else ""
                let iStr = if intCount > 0 then $"int={intCount}" else ""
                let eStr = if extCount > 0 then $"ext={extCount}" else ""
                let stat = [rStr; wStr; iStr; eStr] |> List.filter (fun s -> s <> "") |> String.concat " "
                ln $"    \"{key}\"  ({stat})"
            blank ()

    // ── Section 4: Field & Key obligation summary ──
    let isInternal (r: FieldRef) =
        match r.OwnerObject with
        | Some obj -> analysis.LineageSet.Contains obj
        | None -> false

    ln "─── Field Obligations ───────────────────────────────────────"
    blank ()

    let mkObligation (displayName: string) (refs: FieldRef list) =
        let hardReaders =
            refs |> List.filter (fun r -> not r.IsWrite && r.Kind <> Unknown)
            |> List.map (fun r -> r.CodeEntry) |> List.distinct |> List.length
        let dynamicReaders =
            refs |> List.filter (fun r -> not r.IsWrite && r.Kind = Unknown)
            |> List.map (fun r -> r.CodeEntry) |> List.distinct |> List.length
        let writers =
            refs |> List.filter (fun r -> r.IsWrite)
            |> List.map (fun r -> r.CodeEntry) |> List.distinct |> List.length
        (displayName, hardReaders, dynamicReaders, writers)

    let fieldObligations =
        extRefs
        |> List.groupBy (fun r -> r.Field)
        |> List.map (fun (field, refs) -> mkObligation field refs)

    let extKeyedRefs =
        allRefs
        |> List.filter (fun r -> r.DsMapKey.IsSome && not (isInternal r))
    let keyObligations =
        extKeyedRefs
        |> List.groupBy (fun r -> (r.Field, r.DsMapKey.Value))
        |> List.map (fun ((mapField, key), refs) ->
            mkObligation (sprintf "%s[\"%s\"]" mapField key) refs)

    let allObligations =
        List.append fieldObligations keyObligations
        |> List.sortByDescending (fun (_, h, d, w) -> h + d + w)

    ln (sprintf "  %-36s %6s %6s %6s  %s" "Contract Field" "Hard" "Dyn?" "Write" "Verdict")
    ln (sprintf "  %-36s %6s %6s %6s  %s" (String.replicate 36 "─") (String.replicate 6 "─") (String.replicate 6 "─") (String.replicate 6 "─") (String.replicate 12 "─"))

    for (name, hardR, dynR, writers) in allObligations do
        let hStr = if hardR > 0 then string hardR else "·"
        let dStr = if dynR > 0 then string dynR else "·"
        let wStr = if writers > 0 then string writers else "·"
        let verdict =
            if hardR > 0 && writers > 0 then "REQUIRED+MUT"
            elif hardR > 0 then "REQUIRED"
            elif writers > 0 && dynR = 0 then "WRITE-ONLY"
            elif writers > 0 then "WRITE+DYN"
            elif dynR > 0 then "DYNAMIC"
            else "?"
        ln (sprintf "  %-36s %6s %6s %6s  %s" name hStr dStr wStr verdict)

    blank ()
    sb.ToString()

let formatCallers (result: CallersResult) : string =
    let sb = System.Text.StringBuilder()
    let ln (s: string) = sb.AppendLine(s) |> ignore
    let blank () = sb.AppendLine("") |> ignore

    if not result.Found then
        ln $"Callers: '{result.Target}' not found in IR."
        sb.ToString()
    else

    ln $"\u2550\u2550\u2550 Callers of: {fmtEntry result.Target} \u2550\u2550\u2550"
    blank ()

    ln $"Direct ({result.DirectCallers.Length}):"
    if result.DirectCallers.IsEmpty then
        ln "  (none)"
    else
        for c in result.DirectCallers |> List.sortBy (fun c -> c.CodeEntry) do
            let ev = c.EventName |> Option.map (fun e -> $"  [{e}]") |> Option.defaultValue ""
            ln $"  {fmtEntry c.CodeEntry}{ev}"
    blank ()

    ln $"Transitive ({result.TransitiveCallers.Length}):"
    if result.TransitiveCallers.IsEmpty then
        ln "  (none)"
    else
        for c in result.TransitiveCallers |> List.sortBy (fun c -> c.CodeEntry) do
            let ev = c.EventName |> Option.map (fun e -> $"  [{e}]") |> Option.defaultValue ""
            ln $"  {fmtEntry c.CodeEntry}{ev}"
    blank ()

    sb.ToString()

// ── formatFieldWrites ─────────────────────────────────────────────

let formatFieldWrites (ctx: AnalysisContext) (result: FieldWritesResult) : string =
    let sb = System.Text.StringBuilder()
    let ln (s: string) = sb.AppendLine(s) |> ignore
    let blank () = sb.AppendLine("") |> ignore

    if not result.Found then
        ln $"Field '{result.Field}' not found in IR."
        sb.ToString()
    else

    ln $"\u2550\u2550\u2550 Field Writes: {result.Field} ({result.Writes.Length}) \u2550\u2550\u2550"
    blank ()

    let byOwner =
        result.Writes
        |> List.groupBy (fun r -> r.OwnerObject |> Option.defaultValue "?")
        |> List.sortBy fst

    for owner, writes in byOwner do
        ln $"  {owner} ({writes.Length}):"
        for w in writes do
            let expr   = w.WrittenExpr |> Option.map (fun e -> $"  \u2190 {sanitizeStr e}") |> Option.defaultValue ""
            let tobj   = w.TargetObj |> Option.defaultValue "?"
            let target = match w.Kind with DotAccess -> $" [{tobj}]" | _ -> ""
            ln $"    W  {fmtEntry w.CodeEntry}{target}{expr}"
            for line in fmtWriteProvenance ctx "       " w.WrittenExpr do ln line
        blank ()

    sb.ToString()


// ═══════════════════════════════════════════════════════════════════
// 6. QUERY: access-view — unified lineage reference view
// ═══════════════════════════════════════════════════════════════════
//
// Replaces the former with-consumers, ancestor-dispatchers, and
// event-perform-cross commands.  All three were thin projections of
// the same AccessView.buildAccessView result.

/// Format the complete access view as readable text.
/// Groups accesses by mechanism: with(), DotAccess, EPO, AncestorCheck.
let formatAccessView (view: LineageAccessView) : string =
    let sb = System.Text.StringBuilder()
    let ln (s: string) = sb.AppendLine(s) |> ignore
    let blank () = sb.AppendLine("") |> ignore

    let ext = view.Accesses |> List.filter (fun a -> not a.IsInternal)
    let int_ = view.Accesses |> List.filter (fun a -> a.IsInternal)

    ln $"═══ Access View: {view.TargetObject} ═══"
    blank ()
    ln $"Lineage: {view.Lineage.Count} objects"
    ln $"Total accesses: {view.Accesses.Length}  (internal: {int_.Length}, external: {ext.Length})"
    blank ()

    // ── with() blocks ──
    let withs = view.Accesses |> List.filter (fun a -> match a.Mechanism with AccessMechanism.WithBlock -> true | _ -> false)
    if not withs.IsEmpty then
        let extWiths = withs |> List.filter (fun a -> not a.IsInternal)
        let intWiths = withs |> List.filter (fun a -> a.IsInternal)
        ln $"── with() blocks ({withs.Length}: {extWiths.Length} external, {intWiths.Length} internal) ──"
        let byTarget = withs |> List.groupBy (fun a -> a.TargetObject) |> List.sortBy fst
        for target, accesses in byTarget do
            ln $"  with({target})  ({accesses.Length}):"
            for a in accesses |> List.sortBy (fun a -> a.CodeEntry) do
                let pfx = if a.IsInternal then "    " else "  > "
                ln $"{pfx}{fmtEntryCtx a.CodeEntry a.OwnerObject a.EventName}"
            blank ()

    // ── DotAccess ──
    let dots = view.Accesses |> List.filter (fun a -> match a.Mechanism with AccessMechanism.DotRead | AccessMechanism.DotWrite -> true | _ -> false)
    if not dots.IsEmpty then
        let extDots = dots |> List.filter (fun a -> not a.IsInternal)
        ln $"── DotAccess ({dots.Length}: {extDots.Length} external) ──"
        let byTarget = dots |> List.groupBy (fun a -> a.TargetObject) |> List.sortBy fst
        for target, accesses in byTarget do
            ln $"  {target} ({accesses.Length}):"
            for a in accesses |> List.sortBy (fun a -> a.CodeEntry) do
                let pfx = if a.IsInternal then "    " else "  > "
                let rw = match a.Mechanism with AccessMechanism.DotWrite -> "W" | _ -> "R"
                ln $"{pfx}[{rw}] {fmtEntryCtx a.CodeEntry a.OwnerObject a.EventName}"
                ln $"{pfx}     {a.Detail}"
            blank ()

    // ── event_perform_object ──
    let epos = view.Accesses |> List.filter (fun a -> match a.Mechanism with AccessMechanism.EventPerform _ -> true | _ -> false)
    if not epos.IsEmpty then
        let extEpos = epos |> List.filter (fun a -> not a.IsInternal)
        ln $"── event_perform_object ({epos.Length}: {extEpos.Length} external) ──"
        let byTarget = epos |> List.groupBy (fun a -> a.TargetObject) |> List.sortBy fst
        for target, accesses in byTarget do
            ln $"  → {target} ({accesses.Length}):"
            for a in accesses |> List.sortBy (fun a -> a.CodeEntry) do
                let pfx = if a.IsInternal then "    " else "  > "
                ln $"{pfx}{fmtEntryCtx a.CodeEntry a.OwnerObject a.EventName}"
                ln $"{pfx}  {a.Detail}"
            blank ()

    // ── object_is_ancestor ──
    let ancs = view.Accesses |> List.filter (fun a -> match a.Mechanism with AccessMechanism.AncestorCheck -> true | _ -> false)
    if not ancs.IsEmpty then
        let extAncs = ancs |> List.filter (fun a -> not a.IsInternal)
        ln $"── object_is_ancestor ({ancs.Length}: {extAncs.Length} external) ──"
        for a in ancs |> List.sortBy (fun a -> a.CodeEntry) do
            let pfx = if a.IsInternal then "    " else "  > "
            ln $"{pfx}{fmtEntryCtx a.CodeEntry a.OwnerObject a.EventName}"
        blank ()

    sb.ToString()

// ═══════════════════════════════════════════════════════════════════
// 10. QUERY: query-global — who reads/writes a global variable
// ═══════════════════════════════════════════════════════════════════

/// A single read or write of a global variable.
type GlobalAccessRef = {
    Field: string
    CodeEntry: string
    OwnerObject: string option
    EventName: string option
    IsWrite: bool
    /// For writes: the assigned expression.
    WrittenExpr: string option
    /// For reads: the read context expression.
    ReadContext: string option
    /// ds_map key if statically resolved.
    DsMapKey: string option
}

type GlobalAccessResult = {
    Field: string
    Found: bool
    Reads: GlobalAccessRef list
    Writes: GlobalAccessRef list
}

/// Find all code entries that read or write a global variable.
let analyzeGlobalAccesses (ctx: AnalysisContext) (fieldName: string) : GlobalAccessResult =
    let mkRef (entryName: string) (va: VarAccess) : GlobalAccessRef option =
        if va.Kind <> Global then None
        else
            let owner, eventName = resolveEntryInfo ctx entryName
            Some {
                Field       = va.Field
                CodeEntry   = entryName
                OwnerObject = owner
                EventName   = eventName
                IsWrite     = va.IsWrite
                WrittenExpr = va.WrittenExpr
                ReadContext = va.ReadContext
                DsMapKey    = va.DsMapKey
            }

    let reads =
        match ctx.FieldReadIndex.TryFind fieldName with
        | None -> []
        | Some pairs -> pairs |> List.choose (fun (en, va) -> mkRef en va) |> List.sortBy (fun r -> r.CodeEntry)

    let writes =
        match ctx.FieldWriteIndex.TryFind fieldName with
        | None -> []
        | Some pairs -> pairs |> List.choose (fun (en, va) -> mkRef en va) |> List.sortBy (fun r -> r.CodeEntry)

    { Field = fieldName; Found = not reads.IsEmpty || not writes.IsEmpty; Reads = reads; Writes = writes }

/// Format global-access result as text.
let formatGlobalAccesses (result: GlobalAccessResult) : string =
    let sb = System.Text.StringBuilder()
    let ln (s: string) = sb.AppendLine(s) |> ignore
    let blank () = sb.AppendLine("") |> ignore

    if not result.Found then
        ln $"Global variable '{result.Field}' not found (as Global access) in IR."
        sb.ToString()
    else

    ln $"\u2550\u2550\u2550 Global Variable: global.{result.Field} \u2550\u2550\u2550"
    blank ()
    ln $"Reads: {result.Reads.Length}   Writes: {result.Writes.Length}"
    blank ()

    // ── Section 1: Writes grouped by owner ──
    if not result.Writes.IsEmpty then
        ln "\u2500\u2500 Writes \u2500\u2500"
        blank ()
        let byOwner =
            result.Writes
            |> List.groupBy (fun r -> r.OwnerObject |> Option.defaultValue "script")
            |> List.sortBy fst
        for owner, refs in byOwner do
            ln $"  {owner} ({refs.Length}):"
            for r in refs do
                let ev = r.EventName |> Option.map (fun e -> $" [{e}]") |> Option.defaultValue ""
                let expr = r.WrittenExpr |> Option.map (fun e -> $"  \u2190 {sanitizeStr e}") |> Option.defaultValue ""
                let keyTag = match r.DsMapKey with Some k -> sprintf "  key=\"%s\"" k | None -> ""
                ln $"    W  {fmtEntry r.CodeEntry}{ev}{keyTag}{expr}"
            blank ()

    // ── Section 2: Reads grouped by owner ──
    if not result.Reads.IsEmpty then
        ln "\u2500\u2500 Reads \u2500\u2500"
        blank ()
        let byOwner =
            result.Reads
            |> List.groupBy (fun r -> r.OwnerObject |> Option.defaultValue "script")
            |> List.sortBy fst
        for owner, refs in byOwner do
            ln $"  {owner} ({refs.Length}):"
            for r in refs do
                let ev = r.EventName |> Option.map (fun e -> $" [{e}]") |> Option.defaultValue ""
                let rctx = r.ReadContext |> Option.map (fun c -> $"  in {sanitizeStr c}") |> Option.defaultValue ""
                let keyTag = match r.DsMapKey with Some k -> sprintf "  key=\"%s\"" k | None -> ""
                ln $"    R  {fmtEntry r.CodeEntry}{ev}{keyTag}{rctx}"
            blank ()

    // ── Section 3: ds_map key summary ──
    let allRefs = result.Reads @ result.Writes
    let keyedRefs = allRefs |> List.filter (fun r -> r.DsMapKey.IsSome)
    if not keyedRefs.IsEmpty then
        ln "\u2500\u2500 ds_map Keys \u2500\u2500"
        blank ()
        let byKey =
            keyedRefs
            |> List.groupBy (fun r -> r.DsMapKey.Value)
            |> List.sortBy fst
        for key, refs in byKey do
            let rCount = refs |> List.filter (fun r -> not r.IsWrite) |> List.length
            let wCount = refs |> List.filter (fun r -> r.IsWrite) |> List.length
            let owners = refs |> List.choose (fun r -> r.OwnerObject) |> List.distinct |> List.sort
            let ownerStr = if owners.IsEmpty then "" else sprintf "  (%s)" (owners |> String.concat ", ")
            ln (sprintf "  \"%s\"  R=%d W=%d%s" key rCount wCount ownerStr)
        blank ()

    sb.ToString()
