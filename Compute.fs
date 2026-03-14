/// Compute: domain-specific functions over graph node attributes.
///
/// Compute functions take sets (produced by Select algebra) and classify
/// or aggregate node *attributes* — they never navigate graph topology.
///
/// Signature pattern: Graph → Set<string> → … → 'R
module GmlAnalyzer.Compute

open GmlAnalyzer.Types
open GmlAnalyzer.Graph

// ── Scoped access classification ────────────────────────────────

/// A single field access classified as internal/external.
type ScopedAccess = {
    Va: VarAccess
    EntryName: string
    OwnerObject: string option
    IsInternal: bool
}

/// Collect all field accesses visible from reachable ∪ selfContext,
/// classified as internal or external.
///
/// This is pure attribute classification — the sets come from Select,
/// the classification logic inspects VarAccess properties (Kind,
/// TargetObj, IsInstanceTarget).
let collectScopedAccesses
    (g: Graph)
    (targetObject: string)
    (lineageSet: Set<string>)
    (reachable: Set<string>)
    (selfContext: Set<string>)
    (fieldFilter: string -> bool)
    : ScopedAccess list * ScopedAccess list =

    let internalResult = ResizeArray<ScopedAccess>()
    let externalResult = ResizeArray<ScopedAccess>()

    let relevantEntries =
        Set.union reachable selfContext
        |> Set.toSeq
        |> Seq.choose (fun name -> g.Entries.TryFind name)

    for ce in relevantEntries do
        let inSelfContext = selfContext.Contains ce.Name

        let ownerObj   = g.EntryOwner.TryFind ce.Name
        let isInternal =
            match ownerObj with
            | Some obj -> lineageSet.Contains obj
            | None     -> false

        for va in ce.VarAccesses do
            if fieldFilter va.Field then
                let access = {
                    Va          = va
                    EntryName   = ce.Name
                    OwnerObject = ownerObj
                    IsInternal  = isInternal
                }
                if isInternal then
                    internalResult.Add(access)
                elif va.Kind = Self && va.TargetObj = None && inSelfContext then
                    internalResult.Add({ access with IsInternal = true })
                else
                    match va.Kind, va.TargetObj with
                    | (Self | Other | AccessKind.DotAccess), Some obj ->
                        let matches =
                            if va.IsInstanceTarget then obj = targetObject
                            else lineageSet.Contains obj
                        if matches then externalResult.Add(access)
                    | _ -> ()

    internalResult |> Seq.toList, externalResult |> Seq.toList
