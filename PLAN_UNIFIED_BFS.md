# Plan: Unified Self-Preserving BFS Primitive

## Motivation

9 BFS call sites across Query/QueryDiff/QueryHybrid, each reimplementing:
1. BFS traversal from seeds
2. Edge type selection (buggy in 6/9 sites)
3. VarAccess filtering (inconsistent)
4. Result collection & dedup

### Root Cause
No shared "self-preserving reachability" primitive. Each site rolls its own BFS with ad-hoc edge choices.

### The Spec (from first principles)
> For a given object, determine which fields it reads/writes **on itself** by:
> 1. Finding all code reachable from its events via **self-preserving** call chains
> 2. Collecting VarAccess where `Kind = Self ∧ TargetObj.IsNone`

"Self-preserving" means: along this edge, `self` stays the same object.

---

## Key Design Insight: EP/EPO Resolution

Graph edge targets for EP/EPO are NOT code entry names:
- `EP`: code entry → `"evType:evSubtype"` string
- `EPO`: code entry → object name

Resolution requires `CodeEntryIR` records + `ObjectEntries`:
- **EP**: look at `entry.EventPerforms` → find `selfObject`'s event matching `(EventType, EventSubtype)` → get code entry name
- **EPO**: look at `entry.EventPerformObjects` → find `epo.ObjectName`'s event matching `(epo.EventType, epo.EventSubtype)` → get code entry name

Both preserve self-context, but require different resolution paths.

---

## Phase 0: `selfPreservingReachable` in Graph.fs

New function — the single BFS primitive all sites should use.

```fsharp
/// BFS from seeds via all self-preserving edges:
///   1. BareCall (graph edge) — direct script call outside with-blocks
///   2. EP (CodeEntryIR.EventPerforms) — event_perform → selfObject's event
///   3. EPO (CodeEntryIR.EventPerformObjects) — event_perform_object → target's event
///
/// selfObject: needed to resolve EP targets (which event of WHICH object?)
/// Returns: HashSet of all reachable code entry names (including seeds).
let selfPreservingReachable
    (selfObject: string)
    (seeds: string seq)
    (g: Graph)
    : HashSet<string> =
    ...
```

Internally needs a helper:
```fsharp
/// Resolve event key "evType:evSubtype" to an object's code entry name.
let resolveEventEntry (g: Graph) (objName: string) (evType: string) (evSubtype: string) : string option =
    // Walk ancestor chain (objName → parent → grandparent) to find the event
    // event_inherited semantics: if obj doesn't have the event, look at parent
    ...
```

### Notes
- `resolveEventEntry` should walk the Ancestor chain for EP (self-object may inherit the event)
- EPO resolution: does the EPO target object's ancestor chain also need walking? Yes — same as EP.
- `event_inherited` flag on CodeEntryIR — when true, the event body calls the parent's version. This is handled by Extract already (parent events appear in the effective event chain). For BFS purposes: if the BFS seed is already an effective event layer, `event_inherited` is not a concern.

### Deliverable
- [ ] `Graph.resolveEventEntry`
- [ ] `Graph.selfPreservingReachable`
- [ ] Unit-level sanity: build passes, existing tests pass

---

## Phase 1: `enumerateSelfAccesses` convenience layer

Most BFS sites share the same post-BFS pattern:
```
for entry in reachable:
    for va in entry.VarAccesses:
        if <filter>:
            collect(va, entry)
```

Create a higher-level function (in Graph.fs or a new Traversal.fs):

```fsharp
/// Enumerate all VarAccess records reachable from seeds via self-preserving BFS,
/// paired with their containing code entry name.
let enumerateSelfAccesses
    (selfObject: string)
    (seeds: string seq)
    (filter: VarAccess -> bool)
    (g: Graph)
    : (string * VarAccess) seq =
    ...
```

**Common filters (as named values):**
```fsharp
module AccessFilters =
    /// Self-writes: va.IsWrite && va.Kind = Self && va.TargetObj.IsNone
    let selfWrite (va: VarAccess) = va.IsWrite && va.Kind = Self && va.TargetObj.IsNone

    /// Self-reads: NOT write && va.Kind = Self && va.TargetObj.IsNone
    let selfRead (va: VarAccess) = not va.IsWrite && va.Kind = Self && va.TargetObj.IsNone

    /// Global reads: NOT write && va.Kind = Global
    let globalRead (va: VarAccess) = not va.IsWrite && va.Kind = Global
```

### Deliverable
- [ ] `enumerateSelfAccesses` (or inline if overkill)
- [ ] `AccessFilters` module
- [ ] Build passes

---

## Phase 2: Migrate BFS sites (high-confidence)

Sites with clear bugs — swap to `selfPreservingReachable` + correct filter.

| # | Site | Current Bug | Migration |
|---|------|-------------|-----------|
| 3 | `Query.analyzeDataSources` | BareCall only (missing EP+EPO) | Replace inline BFS → `selfPreservingReachable` |
| 4 | `QueryDiff.collectObjectWrites` | BareCall only (missing EP+EPO) | Replace `bfsReachable BareCall` → `selfPreservingReachable` |
| 5 | `QueryHybrid.collectObjectWrites` | **Wrong edge** (`Call`) + missing `TargetObj.IsNone` | Replace `bfsReachable Call` → `selfPreservingReachable` + fix filter |
| 6 | `QueryHybrid.collectObjectWriteDetails` | Missing `TargetObj.IsNone` on direct loop | Fix filter |
| 7 | `QueryHybrid.getEpoEventSelfReads` | **Wrong edge** (`Call`) | → `selfPreservingReachable` |

### Migration strategy for each:
1. Find the BFS call
2. Identify the `selfObject` (usually the object being analyzed — available from context)
3. Replace `bfsReachable <label> Fwd seeds graph` → `selfPreservingReachable selfObject seeds graph`
4. Ensure VarAccess filter includes `TargetObj.IsNone` where it should

### Deliverable
- [ ] Sites 3, 4, 5, 6, 7 migrated
- [ ] Build passes
- [ ] Run `generate_review.ps1` and spot-check output diff

---

## Phase 3: Assess ambiguous sites

These use `Call` edges and may be intentional (different semantics needed):

| # | Site | Purpose | Assessment |
|---|------|---------|------------|
| 1 | `Query.analyzeFields` | Scripts in Create chain | Needs `Call` to see with-block calls too? Or should be BareCall? |
| 2 | `Query.analyzeReachableFiles` | File reachability for reporting | Probably intentional — "all reachable files" not just self-preserving |
| 8 | `QueryHybrid.buildCallOrder` | Topological sort for emit ordering | Probably intentional — needs full call graph |
| 9 | `QueryHybrid.analyzeEventFlow` | Cross-event define/use matrix | Suspect — analyze per-site |

### Strategy
- Read each site's consumer to understand what it actually needs
- If it genuinely needs `Call` (e.g. "all reachable code, not just self-preserving"), leave it alone with a comment explaining why
- If it should be self-preserving, migrate

### Deliverable
- [ ] Classification document (or inline comments) for sites 1, 2, 8, 9
- [ ] Migrate any that are bugs

---

## Phase 4: Verify the 1660KB regression

The regression came from changing `collectObjectWrites` (site 4) from `Call` to `BareCall`.
With `selfPreservingReachable` (BareCall ∪ EP ∪ EPO), we may recover writes previously found via `Call` edges that were actually EP/EPO chains misclassified as Call.

### Steps
1. After Phase 2 migration, run `generate_review.ps1`
2. Compare output size
3. If output is still too large → the regression has a different cause (dedup issue, not edge issue)
4. If output recovered → fixed by correct edge set

### Deliverable
- [ ] Output size back to ~106KB range (or explained delta)

---

## Phase ordering

```
Phase 0 ─── build ──→ Phase 1 ─── build ──→ Phase 2 ─── build + review ──→ Phase 3 ─── build + review ──→ Phase 4
  (primitive)           (helper)              (migrate 5 sites)              (assess 4 sites)              (verify)
```

Phase 0 and 1 are pure additions (no existing behavior changed).
Phase 2 changes behavior — verify after each site.
Phase 3 is analysis-first, migration-second.
Phase 4 is verification.

---

## Open questions (to resolve during implementation)

1. **Ancestor chain for EP resolution**: Does `event_perform(ev_alarm, 3)` dispatch to the *effective* Alarm_3 (walking up inheritance)? → Almost certainly yes. Use `analyzeEffectiveEvents` or walk Ancestor edges.

2. **Dedup strategy**: Current sites use various `distinctBy` keys. Should `enumerateSelfAccesses` dedup? → Probably not — let each consumer decide. The primitive should be a raw stream.

3. **Performance of EP/EPO resolution**: Each BFS node triggers CodeEntryIR lookups + ObjectEntries lookups. For small graphs this is fine. If it's slow, we could pre-compute a `selfPreservingAdjacency` during graph building. → Defer until measured.

4. **Should `selfPreservingReachable` be parametric over which edges to include?** e.g. `BareCall-only` vs `BareCall+EP` vs `BareCall+EP+EPO`? → Start with the full set. If a consumer genuinely needs a subset, add a parameter later.
