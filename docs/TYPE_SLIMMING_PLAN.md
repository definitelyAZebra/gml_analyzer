# 类型瘦身计划 — 按函数横切

> SLIMMING_ROADMAP.md §四 L2 的子路线图。
> **策略**：以 analyze 函数为单位横向改造，每个函数一次性完成
> input echo 消除 + shuttle 匿名化 + rebottle 消除 + HTML render 适配 + Server.fs dispatch 更新。

---

## 〇、核心原则

1. **analyze 只返回 TRUE COMPUTE** — 不 echo 输入参数，不返回 caller 能自行派生的值。
2. **返回形式** — 单值 / tuple / 匿名 record，不造命名 shuttle 类型。
3. **sub-record** — 优先嵌入 domain type（VarAccess、ScopedAccess、ClassifiedAccess），不逐字段抄写 (no rebottling)。
4. **Server.fs 是 adapter** — caller 持有输入 (objectName, chain…)，调 analyze 取 compute 结果，组装传给 render。
5. **拆巨型函数** — >200 行的 analyze 拆成独立 compute 步骤。

### Input Echo 处理规则

| 分类 | 占比 | 处理 |
|------|------|------|
| INPUT ECHO (原样回传输入参数) | ~15% | **不返回** — caller 本来就有 |
| TRIVIAL DERIVATION (chain 等简单派生) | ~34% | **提升为输入参数** 或 **不返回** (render 自己算) |
| TRUE COMPUTE | ~51% | **正常返回** |

### Server.fs 模式

```fsharp
// Before (input echo):
let r = analyzeEffectiveEvents graph objectName
respondHtml "ee" (renderEffectiveEvents r.TargetObject r.AncestorChain r.Events r.EuNodes)

// After (caller owns inputs):
let chain = Graph.ancestorChain graph objectName
let events, euNodes = analyzeEffectiveEvents graph objectName chain
respondHtml "ee" (renderEffectiveEvents objectName chain events euNodes)
```

---

## 一、Tier 0: 跨函数共享类型消除

这两个 REBOTTLE 类型被多个函数/文件共用，必须首先消除。
Step 5 (analyzeFields) 和 Step 9 (diff-objects) 依赖 1.1；Step 6 (protocols) 依赖 1.2。

### 1.1 FieldRef → ScopedAccess

**现状**: Query.fs `toFieldRef` 把 ScopedAccess 10 字段逐一抄写，Reach 始终为 Direct。

**改法**:
1. 杀 FieldRef 类型定义 + toFieldRef 函数 + ReachReason DU
2. analyzeFields 的 InternalRefs / ExternalRefs 改为 `ScopedAccess list`
3. 消费者字段访问重映射:

| 消费者 | 当前 | 改为 |
|--------|------|------|
| Report.buildRefLine | `r.IsWrite`, `r.CodeEntry` | `sa.Va.IsWrite`, `sa.EntryName` |
| Report.buildRefGroups | `r.Field`, `r.CodeEntry` | `sa.Va.Field`, `sa.EntryName` |
| Report.toPresentationModel | `r.Field` (groupBy) | `sa.Va.Field` |
| QueryDiff.buildActorList | `r.Field`, `r.OwnerObject` | `sa.Va.Field`, `sa.OwnerObject` |

4. Reach 处理: `fmtReach Direct isExt` 仅依赖 `isExt`，直接传参即可。

**影响**: Query.fs, Report.fs, QueryDiff.fs

### 1.2 AccessSite → {| Sa: ScopedAccess; TargetType; IsBuiltin |}

**现状**: Primitives.fs `toAccessSite` 把 ScopedAccess 11 字段逐一抄写，仅 TargetType + IsBuiltin 是计算值。

**改法**:
1. 杀 AccessSite 类型定义 + toAccessSite 函数
2. 替换为 `{| Sa: ScopedAccess; TargetType: string; IsBuiltin: bool |}`
3. extractSignatures 的 groupBy / field 访问改为 `.Sa.Va.Field`, `.Sa.EntryName` 等

**影响**: Primitives.fs, QueryProtocol.fs

---

## 二、逐函数改造清单

每个 Step 改完后立即可编译。

### 依赖关系

```
Steps 1-4 (修复 build + 消除 input echo)
    ↓
Tier 0 (FieldRef + AccessSite — §一)
    ↓
Steps 5-9 (任意顺序，但 5,6,9 需 Tier 0 先完成)
```

---

### Step 1: effective-events — QueryEvents.fs ✦ 轻量

| 维度 | 当前状态 | 改动 |
|------|---------|------|
| Shuttle | ✅ 已匿名化 | — |
| HTML | ✅ render 已部分重写 | 完成 render 让 build 通过 |
| Input echo | TargetObject (ECHO), AncestorChain (DERIV) | 杀回传；chain 提升为输入参数 |
| Rebottle | EuCaller (RESHAPE, 保留) | — |

**改造后签名**: `graph → objectName → chain → (events * euNodes)` (tuple)

**Server.fs**:
```fsharp
let chain = Graph.ancestorChain graph objectName
let events, euNodes = analyzeEffectiveEvents graph objectName chain
respondHtml "effective_events" (renderEffectiveEvents objectName chain events euNodes)
```

---

### Step 2: event-flow — QueryHybrid.fs ✦ 中等

| 维度 | 当前状态 | 改动 |
|------|---------|------|
| Shuttle | ✅ 已匿名化 | — |
| HTML | ✅ render 已部分重写 | 完成 render |
| Input echo | TargetObject (ECHO), AncestorChain (DERIV) | 杀回传；chain 提升为输入参数 |
| Rebottle | **defines**: 5f 全抄自 VarAccess | → `{| Va: VarAccess; CodeEntryName: string |}` |
| | **uses**: 5f 同上 | → `{| Va: VarAccess; CodeEntryName: string |}` |

**改造后签名**: `graph → objectName → chain → (events * deps * unresolved)` (tuple)

---

### Step 3: field-conflicts — QueryHybrid.fs ✦ 轻量

| 维度 | 当前状态 | 改动 |
|------|---------|------|
| Shuttle | ✅ 已匿名化 | — |
| HTML | ✅ render 已部分重写 | 完成 render |
| Input echo | TargetObject (ECHO), EventFilter (ECHO) | 杀回传 |
| Rebottle | 无 | — |

**改造后签名**: `graph → objectName → eventFilter → conflicts` (单值)

---

### Step 4: access-view — AccessView.fs ✦ 轻量

| 维度 | 当前状态 | 改动 |
|------|---------|------|
| Shuttle | ✅ 已匿名化 | — |
| HTML | ✅ render 已部分重写 | 完成 render |
| Input echo | TargetObject (ECHO), Lineage (DERIV) | 杀回传 |
| Rebottle | 无 | — |

**改造后签名**: `graph → objectName → accesses` (单值)

**Server.fs**:
```fsharp
let lineage = Select.eval graph (Select.lineage objectName)
let accesses = buildAccessView graph objectName
respondHtml "access_view" (renderAccessView objectName lineage accesses)
```

---

### Step 5: analyzeFields — Query.fs + Report.fs ✦ 中等

**前提**: Tier 0 FieldRef 已消除。

| 维度 | 当前状态 | 改动 |
|------|---------|------|
| Shuttle | FieldAnalysis (6f, named) | → `(fields * internalRefs * externalRefs)` tuple |
| HTML | field-writes / callers / query-global ✅ 已 HTML 化 | 适配新 analyze 签名 |
| Input echo | TargetObject (ECHO); AncestorChain, LineageSet (DERIV) | 杀回传；chain, lineageSet 提升为输入参数 |
| Rebottle | FieldRef 已在 Tier 0 消除 | InternalRefs/ExternalRefs → `ScopedAccess list` |
| Report.fs | FieldReport (7f, named shuttle) | → 匿名 record |
| | buildRefLine / buildRefGroups | 改用 ScopedAccess 字段路径 |

**改造后签名**: `graph → objectName → chain → lineageSet → maxDepth → (fields * internalRefs * externalRefs)`

`query` 命令 (text format) 的 `toPresentationModel` 也同步改。

**Server.fs**: field-writes / callers ✅ 已转好，只需适配新签名。

---

### Step 6: protocols + event-protocol — QueryProtocol.fs ✦ 中等

**前提**: Tier 0 AccessSite 已消除。

| 维度 | 当前状态 | 改动 |
|------|---------|------|
| Shuttle — protocols | ProtocolAnalysisResult (5f) | → `protocols` 单值 |
| Shuttle — event-protocol | EventProtocolResult (2f) | → `events` 单值 |
| HTML | ❌ 仍用 format function | 新建 renderProtocols / renderEventProtocol |
| Input echo — protocols | TargetObject (ECHO); TotalWithBlocks, TotalDotAccessSites, ResolvedSites (DERIV) | 杀回传；stats 由 render 自算或 caller 传 |
| Input echo — event-protocol | TargetObject (ECHO); AncestorChain (DERIV) | 杀回传 |
| Rebottle | ProtoFieldAccess (3f) 完全抄自 FieldSig | → 直接传 FieldSig |
| | AccessSite 在 Tier 0 已消除 | — |
| 保留 | ImplicitProtocol (RESHAPE) | — |

**改造后签名**:
- `analyzeProtocols: graph → objectName → protocols` (单值)
- `analyzeEventProtocol: graph → objectName → events` (单值)

**Server.fs**: 杀 `formatProtocols` / `formatEventProtocol`，改 `respondHtml`。

---

### Step 7: simulate-inherit — QueryHybrid.fs ✦ 轻量

| 维度 | 当前状态 | 改动 |
|------|---------|------|
| Shuttle | SimulateInheritResult (4f) | → `simulations` 单值 |
| HTML | ❌ 仍用 format function | 新建 renderSimulateInherit |
| Input echo | TargetParent (ECHO), EventFilter (ECHO); AncestorChain (DERIV) | 杀回传 |
| Rebottle | 无 (SimLayer, InheritSimulation 是 RESHAPE) | — |

**改造后签名**: `graph → parentObj → eventFilter → simulations` (单值)

**Server.fs**: 杀 `formatSimulateInherit`，改 `respondHtml`。

---

### Step 8: hybrid-verify + plan-verify — QueryHybrid.fs ✦ 重量

| 维度 | 当前状态 | 改动 |
|------|---------|------|
| Shuttle | HybridVerifyResult (12f) | → `{| Missing; Extra; EpoPrereqs; Fidelity; DsMapTraversals |}` 匿名 record |
| HTML | ❌ 仍用 format function | 新建 renderHybridVerify |
| Input echo | ChildObject, ParentObject (ECHO) | 杀回传 |
| Trivial derivation | 5 个 (chains, stats) | 不返回,  caller/render 自行处理 |
| Rebottle | **WriteDetail** (8f): 6/8 抄自 VarAccess | → `{| Va: VarAccess; EventName: string; CodeEntryName: string; ViaScript: bool |}` |
| | **ExtraField** (2f) | → `(string * string list)` tuple |
| | **ShadowedField** (7f): 两个 WriteDetail 对拼 | → `{| QualifiedField: string; Parent: WriteDetail'; Child: WriteDetail' |}` |
| | **LostBehavior** (2f) | → `(string * string)` tuple |
| | **RestoreField** (3f) | → `(qf * reason * suggestedExpr)` tuple |
| | **EpoPrerequisite** (6f): 4f 抄自 EPO | → `{| Epo: EventPerformObject; CallerEntry: string; RequiredFields: string list; MissingFields: string list |}` |
| 保留 | MissingField (RESHAPE), DsMapTraversal (RESHAPE), WriteFidelityEntry (RESHAPE) | — |

**改造后签名**: `graph → childObj → parentObj → {| Missing; Extra; EpoPrereqs; Fidelity; DsMapTraversals |}`

`analyzePlanVerify` 复用同一结构（部分字段为空列表）。

**Server.fs**: 杀 `formatHybridVerify`，改 `respondHtml`。

---

### Step 9: diff-objects — QueryDiff.fs ✦ 最重

| 维度 | 当前状态 | 改动 |
|------|---------|------|
| 拆函数 | analyzeDiffObjects: 350行 / 20+ 字段 | → 6 个独立函数 |
| Shuttle | DiffObjectsResult (20+ f) | 拆函数后自然消失 |
| HTML | ❌ 仍用 format function | 新建 renderDiffObjects |
| Input echo | Object1, Object2 (ECHO); chains, ancestry sets (DERIV) | 拆函数后自然消除 |
| Rebottle | **FieldValueDiff** (5f) | → `{| Name: string; Entry1: FieldEntry; Entry2: FieldEntry |}` |
| | **EventFieldAssignment** (5f) 全抄自 VarAccess | → `(EventName: string * VarAccess)` |
| | **ShadowedWriteEntry** (8f) VarAccess 对拼 | → `{| EventName; Field; DsMapKey; ParentVa: VarAccess; ChildVa: VarAccess |}` |
| | **DispatchDiffRef** (7f) 抄自 ClassifiedAccess | → `{| Direction: string; Access: ClassifiedAccess |}` |
| | **IdentityDispatchEntry** (6f) | → `{| CodeEntry; Owner; EventName; ComparedTo; Va: VarAccess |}` |
| 保留 | EventDiffEntry, ActorFieldEntry, ActorImpactEntry (RESHAPE) | — |
| 移动 | `kindStr` (纯 presentation) | → HtmlView.fs |

**拆分后的函数**:

```fsharp
let diffAncestry     graph obj1 obj2 = (shared, gained, lost, chain1, chain2)
let diffFields       graph obj1 obj2 = (onlyIn1, onlyIn2, valueDiffs, commonCount)
let diffEvents       graph obj1 obj2 chain1 chain2 = (eventDiffs, assignments, lostAssignments, shadowedWrites)
let diffActorImpact  graph obj1 obj2 chain1 chain2 = (gained, lost, affected)
let diffDispatches   graph obj1 obj2 chain1 chain2 = dispatchDiffs
let detectIdentityDispatches graph obj1 obj2 = identityDispatches
```

**Server.fs**:
```fsharp
| "diff-objects" ->
    let anc = diffAncestry graph obj1 obj2
    let fld = diffFields graph obj1 obj2
    let evt = diffEvents graph obj1 obj2 anc.Chain1 anc.Chain2
    let act = diffActorImpact graph obj1 obj2 anc.Chain1 anc.Chain2
    let dsp = diffDispatches graph obj1 obj2 anc.Chain1 anc.Chain2
    let idd = detectIdentityDispatches graph obj1 obj2
    respondHtml "diff" (renderDiffObjects obj1 obj2 anc fld evt act dsp idd)
```

---

## 三、Domain Types 参考（保留，不动）

Layer 1 IR 和跨模块共用的真 domain type：

- **Types.fs**: ObjectInfo, VarAccess, WithBlock, ScriptCall, EventPerform, EventPerformObject, CodeEntryIR, FieldDecl, EventEntry, ObjectCodeMap
- **Compute.fs**: ScopedAccess (4f)
- **AccessView.fs**: ClassifiedAccess (7f), AccessMechanism (DU)
- **QueryEvents.fs**: EventLayerKind (DU), EventLayer (6f，QueryDiff 共用)

RESHAPE / COMPUTE sub-records（保留为 named type）：

| 类型 | 文件 | 字段 | 分类 |
|------|------|------|------|
| FieldEntry | Query.fs | 3 | RESHAPE |
| MissingField | QueryHybrid.fs | 5 | RESHAPE |
| DsMapTraversal | QueryHybrid.fs | 4 | RESHAPE |
| WriteFidelityEntry | QueryHybrid.fs | 4 | RESHAPE |
| SimLayer | QueryHybrid.fs | 7 | RESHAPE |
| InheritSimulation | QueryHybrid.fs | 4 | RESHAPE |
| EventDiffEntry | QueryDiff.fs | 4 | RESHAPE |
| ActorFieldEntry | QueryDiff.fs | 3 | RESHAPE |
| ActorImpactEntry | QueryDiff.fs | 3 | RESHAPE |
| ImplicitProtocol | QueryProtocol.fs | 5 | RESHAPE |
| FieldSig | Primitives.fs | 3 | RESHAPE |
| ActorSignature | Primitives.fs | 5 | RESHAPE |
| Protocol | Primitives.fs | 3 | COMPUTE |

---

## 四、预期效果

| 指标 | 改造前 | 改造后 |
|------|--------|--------|
| 命名 shuttle 类型 | 7 | 0（全匿名化 / tuple / 拆函数消除） |
| REBOTTLE 类型 | 15 | 0 |
| 命名 sub-record 类型 | 27 | ~13（仅保留 RESHAPE/COMPUTE） |
| 类型定义行数 | ~250 | ~100 |
| 逐字段抄写代码 | ~200 行 | ~0 |
| Input echo 返回字段 | 18 | 0 |
| format 函数 (text) | 5 | 0（全转 HTML render） |
