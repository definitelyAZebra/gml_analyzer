# V3 Roadmap: SELECT × COMPUTE Architecture

## Architecture Overview

```
data.win → Extract (ServerData: AST cache + metadata)
              └→ Graph (labeled property graph, "sea of facts")
                   └→ SELECT (closed Boolean algebra, navigates graph → node sets)
                        × COMPUTE (open F# functions, process facts)
                           → Doc (formatter) → output
```

**Core Insight**: Separate graph navigation (WHERE — closed, optimizable) from
domain computation (WHAT — open, unlimited extension).

### Select Algebra (closed)

```
Select = From(node)
       | Neighbors(Select, Direction, EdgeLabel)   -- one hop
       | Closure(Select, Direction, EdgeLabel)      -- transitive BFS
       | Meet(Select, Select)                       -- intersection
       | Join(Select, Select)                       -- union
       | Diff(Select, Select)                       -- difference
```

Boolean algebra: mathematically complete, does not need extension.

### Compute (open)

Ordinary F# functions: `Graph → Set<string> → 'R`.
No artificial constraints — any computation is allowed.

---

## Milestones

### M0: Graph Core
**Status: ✅ COMPLETE**

Deliverables:
- [x] Graph.fs — EdgeLabel (9 labels incl. Owner), Adjacency, Graph type + `buildGraph`
- [x] Select.fs — Select DU + `eval` interpreter + convenience combinators
- [x] Wire `ping` + `callers` through V3 pipeline
- [x] `v3` prefix dispatch layer (old commands untouched)
- [x] All 16 existing golden tests still pass (no regression)

### M1: Select Algebra + First Queries
**Status: ✅ COMPLETE**

Deliverables:
- [x] Field indexes (FieldWriteIndex, FieldReadIndex, ScriptReturnIndex) in Graph.fs
- [x] `v3 field-writes` in dispatchV3
- [x] `v3 query-global` in dispatchV3
- [x] Owner edge label + adjacency in Graph.fs
- [x] `reachableScope` / `selfContextScope` combinators (pure Select algebra)
- [x] Simplified `collectScopedAccesses` in Compute.fs (sets → classified accesses)
- [x] `v3 query --summary` wired in dispatchV3 — IDENTICAL output verified
- [ ] Property tests: Select satisfies Boolean algebra laws (deferred)

Verification: `v3 query --summary` output matches V1 for o_inv_slot (269 lines)
and o_inv_consum (297 lines). Verified via `scripts/compare_v3_summary.ps1`.

### M2: Full Query Set
**Status: ✅ COMPLETE (17/17 commands migrated)**

Migration order (simple → complex):
1. ~~ping, help, callers~~ (M0)
2. ~~query --summary, field-writes, query-global~~ (M1)
3. ~~effective-events~~ — ✅ IDENTICAL (675/703 lines)
4. ~~access-view~~ — ✅ IDENTICAL (433 lines) — added AncestorCheck edge label
5. ~~protocols~~ — ✅ IDENTICAL (3015 lines) — Graph.ancestorChain helper extracted
6. ~~event-matrix~~ — ✅ IDENTICAL (60 lines)
7. ~~query --contracts~~ — ✅ IDENTICAL (557/573 lines)
8. ~~diff-objects~~ — ✅ IDENTICAL (588/804 lines) — buildAccessViewForTargetsV3 added
9. ~~data-sources~~ — ✅ IDENTICAL (28/21 lines)
10. ~~reachable-files~~ — ✅ IDENTICAL (785/816 lines) — index-sorted lineage for BFS determinism
11. ~~event-flow~~ — ✅ IDENTICAL (7528/276 lines) — full + --summary mode
12. ~~field-conflicts~~ — ✅ IDENTICAL (907/276 lines)
13. ~~hybrid-verify~~ — ✅ IDENTICAL (828 lines)
14. ~~simulate-inherit~~ — ✅ IDENTICAL (205/34 lines) — with event filter
15. ~~plan-verify~~ — ✅ IDENTICAL (spec-file driven variant)

New infrastructure created during M2:
- `Graph.ancestorChain` helper (ordered root→target parent walker)
- `AncestorCheck` edge label (10th edge, for object_is_ancestor refs)
- `buildAccessViewForTargetsV3` (parameterized target/internal sets)
- `getSelfWritesForEventV3` (ctx-free event field write extraction)
- `collectAccessSitesForLineageV3`, `resolveFieldOriginsV3` in Primitives.fs
- `scripts/compare_v3.ps1` (general-purpose V1/V3 comparison script)
- V3 helpers in QueryHybrid.fs: collectObjectWritesV3, collectExternalReadsV3,
  collectObjectWriteDetailsV3 (selfContextScope-bounded), getEpoEventSelfReadsV3,
  buildCallOrderV3

Verification: All V3 commands verified IDENTICAL via `scripts/compare_v3.ps1`
against V1 on o_inv_slot + o_inv_consum (multiple test cases per command).

### M3: Precision Improvements
**Status: ⬚ NOT STARTED**

- [ ] 1-CFA context sensitivity for calledFromDirect BFS
- [ ] Field name disambiguation (exclude data/owner/charge from protocol merge)
- [ ] Distinguish explicit writes vs event_inherited implicit writes
- [ ] Protocol merge threshold tightening (isNearSubset > 2)

Verification: False positive count < current baseline.

---

## Test Strategy: Three-Layer Pyramid

1. **Property tests** (no data.win, milliseconds)
   - Select algebra: commutativity, associativity, De Morgan
   - `Meet(A,B) = Meet(B,A)`, `Join(A,Join(B,C)) = Join(Join(A,B),C)`
   - `Diff(A,B) = Meet(A, Complement(B))`

2. **Snapshot tests** (needs data.win, seconds)
   - Graph statistics: node count, edge count per label
   - Must match v1 AnalysisContext equivalents

3. **Golden tests** (needs data.win, ~10s)
   - Reuse existing 16 baselines (`scripts/golden_test.ps1`)
   - SEMANTIC first (same information), EXACT later (same formatting)

## Degrade Prevention

1. **Compute signature constraint**: `Graph → Set<string> → 'R` — no direct graph mutation
2. **Golden split**: SEMANTIC (content) vs EXACT (format) — M2 passes semantic first
3. **Compute size limit**: ~30 lines/query — above means need to decompose

---

## File Plan

| File | Role | Status |
|------|------|--------|
| Types.fs | Core types (VarAccess, etc.) | Keep as-is |
| EventAlgebra.fs | Event name resolution | Keep as-is |
| Extract.fs | AST → ServerData | Keep as-is |
| **Graph.fs** | **Labeled property graph + Owner edges** | **NEW (M0)** |
| **Select.fs** | **Select algebra + eval + scope combinators** | **NEW (M0)** |
| **Compute.fs** | **Compute functions (collectScopedAccesses)** | **NEW (M1)** |
| Analysis.fs | V1 index builder | Keep until M2 complete, then delete |
| Fmt.fs | Formatting utilities | Keep |
| Query.fs | V1 queries + formatters | Migrate incrementally M0→M2 |
| QueryEvents.fs | V1 + V3 effective-events | **Migrated (M2)** |
| QueryProtocol.fs | V1 + V3 protocols/event-matrix | **Migrated (M2)** |
| QueryDiff.fs | V1 diff queries + V3 analyzeDiffObjectsV3 | **Migrated (M2)** |
| QueryHybrid.fs | V1 + V3 hybrid queries (5 commands) | **Migrated (M2)** |
| AccessView.fs | V1 + V3 access-view/ForTargets | **Migrated (M2)** |
| Primitives.fs | V1 + V3 access-sites/field-origins | **Migrated (M2)** |
| ExprClassify.fs | Expression classification | Keep |
| AstCompare.fs | AST comparison | Keep |
| Report.fs | HTML report generation | Migrate at M2 |
| Server.fs | REPL dispatch | Evolve incrementally |
| Program.fs | Entry point | Keep as-is |

---

## Design Deviation Log

### 2026-03-13: findReachable over-migration

**Deviation**: When implementing `query --summary` for M1, the first attempt
ported V1's `findReachable` (5-phase BFS with priority monoid
`Direct > ViaWith > ViaEPO > ViaCall`) directly into Select.fs as a Compute
function.  This produced ~180 lines of imperative code carrying
`Map<string, ReachReason>`, `TargetScope`, `withOrigin`, and `chainOf`
— all domain-specific bookkeeping that the Select algebra was supposed
to eliminate.

**Root cause**: V1's `findReachable` conflated two concerns:
1. **Scope determination** — _which_ entries are reachable (set operation)
2. **Reach labeling** — _how_ each entry was reached (path decoration)

Concern ① is pure graph navigation; concern ② turns out to be dead data
(ReachReason and WithOrigin are stored in ScopedAccess / FieldRef but never
formatted in any output).

**Fix**: Added a single `Owner` edge label (object → entry, 5 lines in
`buildGraph`), then decomposed all five phases into Select algebra:

```
Phase 1 (Direct)       → Neighbors(Owner, Fwd, lineage)
Phase 2 (ViaWith)      → Neighbors(With, Rev, lineage)
Phase 3 (ViaEPO)       → Neighbors(EPO,  Rev, lineage)
Phase 4 (call closure) → Closure(Call, Fwd, seeds)
Phase 5 (self-context) → Closure(BareCall, Fwd, reachable \ context-switchers)
```

~180 lines of BFS + priority monoid + decoration collapsed to 3 Select
combinators (`reachableScope`, `selfContextScope`, `ownedBy`).
`collectScopedAccesses` survived as a thin Compute — it classifies node
_attributes_, not graph _topology_, which is exactly where Compute belongs.

**Lesson**: When porting V1 code to V3, first ask "is this graph navigation
or attribute classification?"  If navigation → express as Select.  If the
V1 code looks like it needs Compute, check whether the decorated output
(ReachReason, etc.) is actually consumed downstream before carrying it over.
Dead decorations are the strongest signal that the V1 algorithm was
over-specified.
