# gml_analyzer Review & Roadmap

## 目录

1. [冗余/不实用分析](#1-冗余不实用分析)
2. [Primitives.fs 严重 naive 实现](#2-primitivesfs-严重-naive-实现)
3. [架构优化方向](#3-架构优化方向)
4. [Roadmap](#4-roadmap)

---

## 1. 冗余/不实用分析

### 1.1 `formatReport` (Query.fs) — 死代码

`Query.fs` 内的 `formatReport` 是旧版直出文本格式器。`Report.fs` 的
`toPresentationModel → formatText / formatHtml` 是新版管线, 支持 batch
collapse、override grouping、provenance annotation，且已在 `cmdQuery` 中作为
默认输出使用。

`formatReport` 目前只被 library 层暴露, 没有任何 CLI 路径调用它。

**结论: 删除 `formatReport`**, 统一为 `Report.formatText`。 (-150 行)

### 1.2 三个 AccessView 消费者 — 极高重复率

| Query | 实际逻辑 |
|-------|---------|
| `analyzeWithConsumers`       | `buildAccessView` + `withBlocks` filter |
| `analyzeAncestorDispatchers` | `buildAccessView` + `externalOnly` filter |
| `analyzeEventPerformCross`   | `buildAccessView` + `eventPerforms` filter |

三个 query 各有独立的 result type + formatter + cmd 函数 (~100 行/个), 但底层
全是对同一个 `LineageAccessView` 的一次 filter。

**结论: 合并为一个 `access-view` 命令**, 带 `--filter with|epo|dot|ancestor|all`
参数。删除三组独立类型/格式器。(-250 行)

### 1.3 `formatContracts` vs `formatActorContracts` — 输出重叠

`formatContracts` 输出 By-Actor + By-Field + By-ds_map-Key 三节。
`formatActorContracts` 输出几乎相同的 By-Actor + Field Obligations。
区别仅在 obligation verdict 列。

**结论: 合并为一个 `--contracts` 输出**, 把 obligation verdict 加到
By-Field section 末尾。(-200 行)

### 1.4 `analyzeConsumerClusters` — 实用性存疑

- 硬编码 Jaccard threshold 0.35, 不可参数化
- O(n³) 朴素 agglomerative clustering (每轮 O(n²) 找 best pair + 修改 list)
- auto-label 质量不高 (只取 shared fields 前 3 个拼接)
- `analyzeProtocols` 已做基于 signature dedup 的协议提取, 更精确

**结论: 降为实验性, 或直接删除**。如保留, 需暴露 threshold + 改 union-find。
(-200 行)

### 1.5 `analyzeEuCallgraph` — 窄场景

仅查 event_user (Other_10..Other_25) 调用关系。对大多数对象输出为空。
`analyzeEffectiveEvents` 已经输出了 event_perform 调用链。

**结论: 保留但降为 `effective-events` 的子节**, 而非独立命令。

---

## 2. Primitives.fs 严重 naive 实现

**核心判断: 对照 `analyzeFields` 的 5 阶段可达性模型, `collectAccessSites` 在
正确性、完整性、性能三个维度都有严重缺陷。**

### 2.1 缺失可达性模型 (完整性致命缺陷)

`analyzeFields` 使用 `findReachable`, 包含 5 个阶段:

```
Phase 1: Direct      — lineage 成员自己的 event handler
Phase 2: ViaWith     — 包含 with(lineage member) 的外部代码
Phase 3: ViaEPO      — event_perform_object(lineage member, ...) 的外部代码
Phase 4: ViaCall BFS — 以上三类入口的传递调用闭包
Phase 5: calledFromDirect BFS — 仅从 Direct 出发的 BareCallGraph 闭包
                                (保护 self-context 不被 with 重置)
```

`collectAccessSites` **只实现了 Phase 2 的一部分 + Phase 4 的一个子集**:

| `analyzeFields` 阶段 | `collectAccessSites` 对应 | 缺失? |
|-----------------------|--------------------------|-------|
| Phase 1 (Direct: lineage own code) | **完全缺失** | ❌ lineage 自己的代码中的 Self 访问不收集 |
| Phase 2 (ViaWith) | Source 1 (WithEdgeIndex + Self/TargetObj=target) | ✅ 但只收集单个 targetObj, 不跨 lineage |
| Phase 3 (ViaEPO) | **完全缺失** | ❌ 通过 epo 触发的事件中的字段访问不收集 |
| Phase 4 (ViaCall BFS) | Source 3 (withContextEntries BFS) | ⚠️ 只从 with-context 出发, 不从 Direct/EPO 出发 |
| Phase 5 (calledFromDirect) | **完全缺失** | ❌ 无法区分 "self=target" vs "self=caller" |

这意味着 protocols 查询 **漏掉了大量合法访问**:
- lineage 自己的代码写自己的字段 → 不会出现在 protocol
- 通过 epo 调用到的事件中的字段访问 → 不收集
- Direct event handler 调用的脚本中的 Self 访问 → 不收集

### 2.2 Source 3 (transitive) 的 false-positive 问题 (正确性缺陷)

```fsharp
let transitiveEntries = withContextEntries ctx targetObj
// ...
if va.Kind = Self && va.TargetObj.IsNone then
    addSite va entryName Self
```

`withContextEntries` 用 BareCallGraph BFS 从 with(targetObj) 的直接 callee
展开。但一个脚本可能被多个 with-block 调用 (不同 target object), BFS 不区分
来源。结果: **如果 `scr_helper` 被 `with(o_inv_slot)` 和 `with(o_enemy)` 都
调用, 它的每个 Self 访问都会被同时归因到 o_inv_slot 和 o_enemy**。

`analyzeFields` 通过 `calledFromDirect` (Phase 5) + `isInternal` 判断 +
`IsInstanceTarget` 区分避免了此问题 — 它只在明确知道 self-context 的情况下
才归因。

### 2.3 Source 2 全扫描 (性能缺陷)

```fsharp
let scanFieldIndex (index: Map<string, (string * VarAccess) list>) =
    for kv in index do  // 遍历整个游戏的每个字段
        for (entryName, va) in kv.Value do  // 遍历每个引用
            if va.Kind = DotAccess && va.TargetObj = Some targetObj then
                addSite va entryName DotAccess
```

`FieldReadIndex` 和 `FieldWriteIndex` 是全局索引, key = field name。对每个
targetObj 做两次全索引遍历 = O(所有字段 × 所有引用)。而 `analyzeProtocols`
又对每个 lineage member 调用一次, 总复杂度 = O(lineage_size × 全局引用数)。

`analyzeFields` 不需要这样做 — 它先确定 `targetFieldNames`, 然后只遍历
`ctx.IR.CodeEntries` 中 reachable 的条目, 检查 `va.Field in targetFieldNames`。

**修复**: 应建立 per-target-object 的 DotAccess 索引(在 `Analysis.build` 时
一次性构建), 或者反转查找方向: 先确定 target 的已知字段集, 然后按字段名查
索引。

### 2.4 无 lineage-aware 去重

`analyzeProtocols` 这样调用:

```fsharp
let allSites =
    lineageSet
    |> Seq.collect (fun obj -> collectAccessSites ctx obj)
    |> Seq.toList
```

对 ancestor A 和 descendant D 分别调用。如果某外部代码同时 `with(A)` 和
`with(D)` 访问同一个字段, 会生成两条 AccessSite, TargetType 不同但语义相同。
`extractSignatures` 按 Consumer 分组, 所以同一 consumer 会因为 TargetType 不同
而有不同的签名。

`analyzeFields` 的解决方式: 用统一的 `lineageSet` 做归一化, 所有访问都归为
"targeting this type hierarchy", 不区分具体是哪个层级。

### 2.5 `extractSignatures` → `groupIntoProtocols` 过于朴素

```fsharp
// groupIntoProtocols: 按 SignatureKey 精确 dedup
signatures
|> List.groupBy (fun s -> s.SignatureKey)
```

`SignatureKey` = 完全一致的 "field1:R,field2:RW,field3:W" 字符串。任何一个
字段的增减都是不同 protocol。这导致:

- Consumer A 访问 `{x, y, z}` 和 Consumer B 访问 `{x, y}` 是两个 protocol,
  即使 B 显然是 A 的子集
- 实际上这些应该合并为一个 protocol `{x, y}` + optional `{z}`
- `analyzeConsumerClusters` (Jaccard) 试图解决这个问题, 但方法粗糙

**需要**: subset/superset merging, 或至少是加权 Jaccard merge。

### 2.6 `resolveFieldOrigins` 不感知 implicit fields

```fsharp
let declIndex =
    ctx.IR.FieldDecls
    |> Seq.filter (fun fd -> lineageSet.Contains fd.DeclaredIn)
    |> Seq.groupBy (fun fd -> fd.Name)
    // ...
```

只查 `FieldDecls`。但 `analyzeFields` 发现了 implicit fields (Create-chain
scripts 中写入但没有 FieldDecl 的字段)。`resolveFieldOrigins` 对这些字段
返回 `"(?)"`, 丢失了溯源信息。

### 2.7 `builtinVars` 双重定义

`Primitives.builtinVars` 和 `Extract.builtinExclude` 各自定义了一份内置变量
列表, 内容基本一致但不完全相同 (Extract 的 `builtinExclude` 不包含
sprite_index, mask_index 等可写内置变量)。维护风险: 改一份忘改另一份。

---

## 3. 架构优化方向

### 3.1 统一 View 层 — AccessView + Primitives 合并

两套 "收集谁访问了这个对象" 的机制应合并为一个:

```fsharp
type UnifiedMechanism =
    | WithDirect         // with-body 中的直接 Self 访问
    | WithTransitive     // with-body 调用链中的 Self 访问
    | DotAccess          // obj.field 点访问
    | EPO                // event_perform_object 触发
    | AncestorCheck      // object_is_ancestor 检查
    | DirectSelf         // lineage 自己代码中的 Self 访问

type UnifiedAccess = {
    TargetType: string
    Field: string option            // None for pure dispatch like EPO
    DsMapKey: string option
    IsWrite: bool
    Consumer: string
    ConsumerOwner: string option
    Mechanism: UnifiedMechanism
    WrittenExpr: string option
    ReadContext: string option
    IsBuiltin: bool
    SourceLine: int
}
```

所有查询 (protocols, contracts, with-consumers, ancestor-dispatchers) 都投影
自同一个 `UnifiedAccess list`。使用 `findReachable` 的完整 5 阶段模型。

### 3.2 Query Pipeline DSL — 消除 cmdXxx boilerplate

当前 Program.fs 中每个命令都是相同的:

```
loadCtx → validate object → Stopwatch → analyze → format/serialize → writeOutput
```

提案:

```fsharp
type QuerySpec<'R> = {
    Name: string
    Validate: AnalysisContext -> string -> Result<unit, string>
    Execute: AnalysisContext -> string -> 'R
    FormatText: 'R -> string
}

let runQuery spec ctx target fmt outputPath = ...
```

Program.fs 的 match 分支从 ~30 行/query 压缩到 ~3 行。

### 3.3 查询结果缓存

`diff-objects` 内部调用 `analyzeFields × 2` + `analyzeEffectiveEvents × 2` +
部分 `AccessView` 逻辑。如果在 `AnalysisContext` 上添加 memoization:

```fsharp
type AnalysisContext = {
    ...
    FieldAnalysisCache: ConcurrentDictionary<string * int, FieldAnalysis>
    EffectiveEventsCache: ConcurrentDictionary<string, EffectiveEventsResult>
}
```

组合查询就变成了纯函数组合, 无重复计算。

### 3.4 Query.fs 拆分

当前 ~3000 行。按领域拆为:

| 文件 | 内容 | 估行数 |
|------|------|--------|
| `Query.fs` | analyzeFields + analyzeCallers + analyzeFieldWrites (核心稳定) | ~500 |
| `QueryEvents.fs` | analyzeEffectiveEvents + analyzeEuCallgraph + analyzeEventProtocol | ~400 |
| `QueryExternal.fs` | 统一的 access-view query (替代三个 AccessView 消费者) | ~200 |
| `QueryDiff.fs` | analyzeDiffObjects + formatDiffObjects | ~800 |
| `QueryProtocol.fs` | analyzeProtocols (重写后) + analyzeConsumerClusters (如保留) | ~300 |
| `QueryGlobal.fs` | analyzeGlobalAccesses | ~150 |

### 3.5 图 Query Combinator (长期)

底层数据是多关系图: hierarchy, call, field-access, with, EPO。
目前所有查询在 Map 上做 ad-hoc BFS/filter。长期方向:

```fsharp
type GraphQuery =
    | FromObject of string
    | Ancestors | Descendants | Lineage
    | WithTargeting
    | FieldReaders of string
    | FieldWriters of string
    | TransitiveCalls | TransitiveCallers
    | Filter of (UnifiedAccess -> bool)
    | Compose of GraphQuery list
```

不需要图数据库, 只是一个 combinator DSL 让查询定义更声明式。
当前代码中大量 BFS + filter-by-mechanism 的重复模式可以统一。

---

## 4. Roadmap

### Phase 0: 清理 (低风险, 高收益)

| # | 任务 | 效果 | 状态 |
|---|------|------|------|
| 0a | 删除 `Query.formatReport` (死代码) | 消除旧/新格式器混淆, -95 行 | ✅ 已完成 |
| 0b | `builtinVars` 统一到 `Types.fs`, Extract 用子集定义, Primitives 删除重复 | 消除一致性风险 | ✅ 已完成 |
| 0c | 合并 `formatContracts` + `formatActorContracts` → 单一 `formatContracts` (含 obligation table) | 消除输出重叠, 删除 `--facets` CLI 参数, -175 行 | ✅ 已完成 |

### Phase 1: 消除冗余查询 (中等风险) ✅

| # | 任务 | 效果 | 估行数变化 | 状态 |
|---|------|------|-----------|------|
| 1a | 合并 withConsumers+ancestorDispatchers+eventPerformCross → `access-view` 命令 | 3 query → 1 | -250 | ✅ |
| 1b | 删除 `analyzeConsumerClusters` | 消除低价值 O(n³) 代码 | -211 | ✅ |
| 1c | `analyzeEuCallgraph` 并入 `effective-events` | 减少独立命令 | -155 | ✅ |

### Phase 2: 修复 Primitives (高优先级, 高风险)

| # | 任务 | 效果 | 状态 |
|---|------|------|------|
| 2a | **提取共享基础设施**: `TargetScope` + `buildTargetScope` + `ScopedAccess` + `collectScopedAccesses` 加入 Analysis.fs | 消除 analyzeFields 和 collectAccessSites 之间的逻辑重复 | ✅ 已完成 |
| 2b | **重构 `analyzeFields`**: 使用 `buildTargetScope` + `collectScopedAccesses` 替代内联 lineage/reachability 计算和 ref 收集循环 | 消除重复, 统一归因逻辑 | ✅ 已完成 |
| 2c | **重写 `collectAccessSites`**: 委托给 `buildTargetScope` + `collectScopedAccesses`, 完整使用 5 阶段可达性模型 | 修复完整性 + 正确性 + 性能 | ✅ 已完成 |
| 2d | **去重**: `analyzeProtocols` 调用改为 lineage-wide 一次性收集 (`collectAccessSitesForLineage`), 1 scope + 1 scan 替代 N 次 | 修复重复 + 性能 | ✅ 已完成 |
| 2e | **`resolveFieldOrigins`**: 接受 `TargetScope` 替代 `targetObj`, 复用已计算的 ancestorChain + lineageSet | 消除冗余计算 | ✅ 已完成 |
| 2f | **`groupIntoProtocols`**: 添加 subset merging — 如果 P1 ⊂ P2 且 `|P2 \ P1| ≤ 2`, 合并为一个 protocol | 提高质量 | ✅ 已完成 |
| 2g | 清理 Primitives.fs 死代码 (`bfsCallees`, `withContextEntries`, `builtinVars`) | 删除不再使用的函数和重复定义 | ✅ 已完成 |

**2a-2c 实际实现** — 共享基础设施在 Analysis.fs:

```fsharp
// 新增类型 + 函数 (Analysis.fs 末尾):
type TargetScope = {
    TargetObject; AncestorChain; AncestorSet; DescendantSet;
    LineageSet; Reachable: Map<string, ReachReason>; CalledFromDirect: Set<string>
}
let buildTargetScope   : AnalysisContext -> string -> TargetScope
let collectScopedAccesses : AnalysisContext -> TargetScope -> (string -> bool) -> ScopedAccess list * ScopedAccess list

// analyzeFields (Query.fs) 现在:
let scope = buildTargetScope ctx targetObject
let internalAccesses, externalAccesses = collectScopedAccesses ctx scope targetFieldNames.Contains
// ... map ScopedAccess → FieldRef

// collectAccessSites (Primitives.fs) 现在:
let scope = buildTargetScope ctx targetObj
let internal_, external_ = collectScopedAccesses ctx scope (fun _ -> true)
// ... map ScopedAccess → AccessSite

// collectAccessSitesForLineage (Primitives.fs) — 2d:
// 一次 buildTargetScope + collectScopedAccesses, 返回 (TargetScope, AccessSite list)
// TargetType 来自 va.TargetObj (显式目标) 或 OwnerObject (内部 Self)

// resolveFieldOrigins (Primitives.fs) — 2e:
// 接受 TargetScope 参数, 直接使用 scope.AncestorChain / scope.LineageSet

// groupIntoProtocols (Primitives.fs) — 2f:
// 先按 SignatureKey 精确分组, 再递归 subset merging (|diff| ≤ 2)
// 合并时 R/W 取并集, SignatureKey 重新计算
```

### Phase 3: 架构 (长期)

| # | 任务 | 依赖 | 状态 |
|---|------|------|------|
| 3a | 统一 View 层 (UnifiedAccess) 合并 AccessView + Primitives | Phase 2 完成 | ⏭ 跳过 — 两模块扫描路径不同, 合并收益不足 |
| 3b | Query Pipeline DSL, 消除 cmdXxx boilerplate | Phase 1 完成 | ✅ `runQuery` + `requireObject` + `QueryError` |
| 3c | Query.fs 拆分为 5-6 文件 | Phase 1 + 3b | ✅ Query.fs 2351→883; +QueryEvents(260)+QueryDiff(764)+QueryProtocol(469) |
| 3d | 查询结果缓存 (TargetScope memoization) | 可独立做 | ✅ `buildTargetScope` 闭包缓存; `analyzeEffectiveEvents`/`analyzeDiffObjects`/`buildAccessView`/`analyzeEventProtocol` 全部复用 |
| 3e | `resolveEntryInfo` + `ObjectCodeMapIndex` 共享化 | 3d 完成 | ✅ 10+ 处 O(N) 冗余链 → 共享 `resolveEntryInfo` + `ObjectCodeMapIndex` O(1) |

#### 3e 重新评估

原方案"图 Query Combinator DSL"跳过: 4 个 BFS 模式语义完全不同 (不同图/方向/种子/结果类型), 泛化为 combinator 得不偿失。

但审计发现了两个真正的冗余热点:

**热点 1: `resolveEntryInfo` 重复 10+ 次**

完全相同的 3 步链 `CodeToObject.TryFind → List.tryFind ObjectCodeMaps → List.tryFind Events` 出现在:
- Query.fs `makeCallerEntry` / `mkRef` (analyzeGlobalAccesses)
- AccessView.fs `resolveEntryInfo` (已抽取但仅本地使用)
- QueryEvents.fs EU caller resolution
- QueryDiff.fs `getEventInfo`
- QueryProtocol.fs 2× 直接 List.tryFind

**热点 2: `ObjectCodeMaps |> List.tryFind` 是 O(N) 线性扫描**

每次查找 object 的事件列表都遍历整个 list, 应预建 `Map<string, ObjectCodeMap>` 索引。

**实施方案:**
1. Analysis.fs 新增 `ObjectCodeMapIndex: Map<string, ObjectCodeMap>` 到 AnalysisContext
2. Analysis.fs 新增共享 `resolveEntryInfo` 函数, 使用新索引实现 O(1)
3. 全部 10+ 调用点统一替换为 `resolveEntryInfo` 或直接使用索引

### 依赖关系

```
Phase 0 (清理) ── 无依赖, 可立即开始
    │
Phase 1 (冗余) ── 依赖 0a (避免格式器冲突)
    │
Phase 2 (Primitives) ── 可与 Phase 1 并行
    │
Phase 3a (统一 View) ── 依赖 Phase 2
    │
Phase 3b-3e ── 依赖 Phase 1 或 3a
```

### 不动的部分

- **`analyzeFields`**: 最成熟稳定的查询, 已重构为使用共享基础设施 (语义不变)
- **`Extract.fs`**: IR 提取层, 设计良好
- **`Analysis.fs`**: AnalysisContext 构建 + findReachable + 新增 TargetScope/collectScopedAccesses 共享原语
- **`Report.fs`**: Presentation model + HTML, 设计良好
- **`Fmt.fs`**: 共享格式化原语, 简洁正确
