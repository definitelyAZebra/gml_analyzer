# gml_analyzer 静态分析理论 Review + 架构优化

## 目录

1. [静态分析理论映射](#1-静态分析理论映射)
2. [理论缺口分析](#2-理论缺口分析)
3. [代码架构/去重/抽象问题](#3-代码架构去重抽象问题)
4. [推荐路线](#4-推荐路线)

---

## 1. 静态分析理论映射

当前架构与经典静态分析理论的对应关系：

| 静态分析概念 | gml_analyzer 对应 | 完成度 |
|---|---|---|
| **抽象域 (Abstract Domain)** | `InferredType` 枚举 (TNumber, TString, TInstance...) | ⚠️ 平坦格，无 join/meet |
| **控制流图 (CFG)** | 无显式 CFG — 直接在 AST 上 walk | ⚠️ 足够但限制了精度 |
| **调用图 (Call Graph)** | `CallGraph` / `ReverseCallGraph` / `BareCallGraph` | ✅ 完整 |
| **可达性分析 (Reachability)** | 5-phase BFS (`findReachable`) | ✅ 实用但非固定点 |
| **指向分析 (Points-to)** | `with()` target resolution + `factoryHints` | ⚠️ 仅支持常量/hint |
| **数据流分析 (Dataflow)** | `FieldWriteIndex` + `FieldReadIndex` + `WrittenExpr`/`ReadContext` | ⚠️ 无 gen/kill, 无迭代 |
| **别名分析 (Alias)** | `DsMapKey` 静态解析 | ⚠️ 仅字面量 key |
| **协议/形状分析 (Shape)** | `extractSignatures` + `groupIntoProtocols` | ⚠️ 结构子类型推断的简化版 |
| **上下文敏感分析 (Context Sensitivity)** | `calledFromDirect` / `WithContextCalls` | ❌ 最大理论缺口 |
| **类层次分析 (CHA)** | `lineage` / `ancestorChain` / `descendants` | ✅ 完整 |
| **过程间分析 (Interprocedural)** | BFS 传播 reachability | ⚠️ 无 summary function |

---

## 2. 理论缺口分析

### 2.1 上下文不敏感 — 最大精度瓶颈

当前所有分析都是 **0-CFA** (context-insensitive)。`calledFromDirect` 是一个巧妙的 hack 来近似区分 "self = target" vs "self = caller"，但本质上仍是 over-approximation。

**具体表现**：`scr_helper(field)` 被 `with(o_inv_slot)` 和 `with(o_enemy)` 同时调用时，它的 Self 访问会被同时归因于两个 target（REVIEW.md 2.2 已指出）。

**理论对策**：**1-object-sensitive analysis**（用 with-target 作为上下文元素）。

**实用建议**：不需做完整 1-CFA。在 `collectScopedAccesses` 里加轻量级 context filter：

```fsharp
type ScopedAccess = {
    ...
    /// The with-target that caused this entry to be reachable (if ViaWith-rooted)
    WithOrigin: string option
}
```

这是 **selective context sensitivity** 的极简版 —— 不改变 BFS 算法，只在结果上标注来源，让 protocol extraction 可按 origin 分组。改动 ~30 行，protocol 精度显著提升。

### 2.2 抽象域太平坦 — 类型推断精度不足

当前 `InferredType` 是 **平坦格 (flat lattice)**：

```
         TUnknown (⊤)
       /    |    \
  TNumber TString TInstance ...
       \    |    /
        ⊥ (no value)
```

所有类型之间没有偏序关系，T₁ ⊔ T₂ = ⊤ (TUnknown)，无法表达约束传播。

实用方向 — **widened abstract domain**：把 InferredType 从枚举改为 set（power set domain）：

```fsharp
type InferredTypes = Set<InferredType>
let join a b = Set.union a b
let meet a b = Set.intersect a b
```

但对你的主要 use case（提取 field schema + 外部引用）ROI 不高。**仅在需要跨过程值域分析时才投入**。

### 2.3 无固定点计算 — 递归/环路场景不完备

5-phase BFS 是 one-shot traversal，不是 worklist 式固定点。对于 mutual with-creation（A→B→A）理论上遗漏可达性。但 Stoneshard 中极罕见。**暂不投入**。

### 2.4 过程间分析无 Summary Function — 可扩展性瓶颈

对 `scr_helper` 这类被多个上下文调用的脚本，每次 query 都重新扫描 `VarAccesses`。

**建议架构改动**：

```fsharp
type EntrySummary = {
    SelfReads: Set<string>
    SelfWrites: Map<string, string option>  // field → writtenExpr
    DotAccesses: (string * string * bool) list  // (targetObj, field, isWrite)
    UserCalls: string list
}
// 在 AnalysisContext.build() 中预计算
EntrySummaries: Map<string, EntrySummary>
```

成本 ~100 行，query 性能提升 2-5x（对大对象）。优先级中等。

---

## 3. 代码架构/去重/抽象问题

### 3.1 ★★★ 11 个 Formatter 的 StringBuilder 仪式 — 缺少 Report DSL

**问题规模**：每个 query 都有一个几乎雷同的 formatter：

```fsharp
let formatXXX (result: XResult) : string =
    let sb = System.Text.StringBuilder()
    let ln (s: string) = sb.AppendLine(s) |> ignore
    let blank () = sb.AppendLine("") |> ignore
    // ... 50-200 行手动字符串拼接 ...
    sb.ToString()
```

涉及 11 个函数：

| 文件 | 函数 | 行数 |
|------|------|------|
| Query.fs | `formatFieldSummary` | ~80 |
| Query.fs | `formatContracts` | ~200 |
| Query.fs | `formatCallers` | ~25 |
| Query.fs | `formatFieldWrites` | ~40 |
| Query.fs | `formatAccessView` | ~80 |
| Query.fs | `formatGlobalAccesses` | ~70 |
| QueryEvents.fs | `formatEffectiveEvents` | ~60 |
| QueryDiff.fs | `formatDiffObjects` | ~180 |
| QueryProtocol.fs | `formatProtocols` | ~80 |
| QueryProtocol.fs | `formatEventProtocol` | ~60 |
| Report.fs | `formatText` | ~100 |
| **Total** | | **~975 行** |

在这 ~975 行中重复出现的微型 pattern（各 5-15 行）有以下几种：

**Pattern A: "group by X → section header → per-item lines"**（~8 处）

```fsharp
let byOwner =
    refs
    |> List.groupBy (fun r -> r.OwnerObject |> Option.defaultValue "?")
    |> List.sortBy fst
for owner, items in byOwner do
    ln $"  {owner} ({items.Length}):"
    for item in items do
        ln $"    {formatItem item}"
    blank ()
```

出现在：formatFieldWrites, formatGlobalAccesses (×2), formatCallers, formatContracts (By Actor, By Field), formatAccessView (×4，按 mechanism group)。

**Pattern B: "entry + owner + event 格式化"**（~15 处）

```fsharp
let owner = x.OwnerObject |> Option.defaultValue "?"
let ev = x.EventName |> Option.map (fun e -> $" [{e}]") |> Option.defaultValue ""
ln $"  {fmtEntry x.CodeEntry}  ({owner}{ev})"
```

出现在几乎所有 formatter 中。

**Pattern C: "read/write count 统计 → 表格行"**（~5 处）

```fsharp
let rStr = if reads > 0 then string reads else "·"
let wStr = if writes > 0 then string writes else "·"
ln (sprintf "  %-32s %4s %4s" name rStr wStr)
```

**提议：Report DSL**

```fsharp
module Fmt =
    type ReportBuilder() =
        let sb = System.Text.StringBuilder()
        member _.Title(s)    = sb.AppendLine($"═══ {s} ═══").AppendLine() |> ignore; sb
        member _.Section(s)  = sb.AppendLine($"── {s} ──").AppendLine()  |> ignore; sb
        member _.Line(s)     = sb.AppendLine(s) |> ignore; sb
        member _.Blank()     = sb.AppendLine() |> ignore; sb
        member _.ToString()  = sb.ToString()

        /// Pattern A: grouped section
        member r.GroupedSection(title, items, keyFn, headerFn, formatItem) =
            r.Section(title)
            for key, group in items |> List.groupBy keyFn |> List.sortBy fst do
                r.Line(headerFn key group)
                for item in group do formatItem r item
                r.Blank()

    /// Pattern B: entry context line
    let fmtEntryCtx (entry: string) (owner: string option) (event: string option) =
        let ow = owner |> Option.defaultValue "?"
        let ev = event |> Option.map (fun e -> $" [{e}]") |> Option.defaultValue ""
        $"{fmtEntry entry}  ({ow}{ev})"

    /// Pattern C: R/W stat cell
    let fmtCount n = if n > 0 then string n else "·"
```

预估影响：11 个 formatter 各缩减 30-50%，总计减少 ~400 行，同时统一了视觉风格。

### 3.2 ★★★ QueryDiff.fs 中 "提取事件 Self 写入" 重复 3 次

**问题**：以下模式在 `analyzeDiffObjects` 中出现 **3 次**（eventFieldAssignments / lostEventFieldAssignments / shadowedWrites 的 obj1 和 obj2 侧）：

```fsharp
match objXEventMap.TryFind ed.EventName with
| None -> []
| Some ev ->
    match ctx.EntryIndex.TryFind ev.CodeEntryName with
    | None -> []
    | Some ce ->
        ce.VarAccesses
        |> List.filter (fun va -> va.IsWrite && va.Kind = Self)
        |> List.map (fun va -> ...)
```

**提议**：提取为原语：

```fsharp
/// Extract Self writes from an event's code entry.
let getSelfWritesForEvent
    (ctx: AnalysisContext)
    (eventMap: Map<string, EventEntry>)
    (eventName: string)
    : (VarAccess * string) list =  // (access, codeEntryName)
    match eventMap.TryFind eventName with
    | None -> []
    | Some ev ->
        match ctx.EntryIndex.TryFind ev.CodeEntryName with
        | None -> []
        | Some ce ->
            ce.VarAccesses
            |> List.filter (fun va -> va.IsWrite && va.Kind = Self)
            |> List.map (fun va -> va, ev.CodeEntryName)
```

3 处调用各缩为 1-2 行。消除 ~60 行重复。

### 3.3 ★★★ findDispatchRefs (QueryDiff) 重复 buildAccessView (AccessView)

**问题**：QueryDiff.fs 的 `findDispatchRefs` 本质上是 `buildAccessView` 的子集——对一组目标对象扫描 WithEdgeIndex + AncestorCheckIndex + DotAccess + EPO。两者的扫描逻辑几乎行对行一致，但 `findDispatchRefs` 只关心 `gained/lost` 的 ancestor 集合，且额外过滤了 lin2 内部引用。

**当前状态**：

| | buildAccessView | findDispatchRefs |
|---|---|---|
| 扫描 WithEdgeIndex | ✅ | ✅ |
| 扫描 AncestorCheckIndex | ✅ | ✅ |
| 扫描 DotAccess | ✅ | ✅ |
| 扫描 EPO | ✅ | ✅ |
| 输出类型 | `ClassifiedAccess` | `DispatchDiffRef` |
| 内部/外部过滤 | IsInternal flag | 手动 `lin2.Contains` |
| 目标集 | lineageSet | gained/lostSet |

**提议**：让 `buildAccessView` 接受 `targetSet: Set<string>` 参数（而非只限 lineage），然后在 QueryDiff 中直接复用：

```fsharp
let gainedView = buildAccessViewForTargets ctx gainedSet lin2  // 用 lin2 判断 internal
let lostView   = buildAccessViewForTargets ctx lostSet   lin2

let toDispatchDiffRef direction (a: ClassifiedAccess) = { ... }
let dispatchDiffs =
    (gainedView.Accesses |> List.filter (fun a -> not a.IsInternal) |> List.map (toDispatchDiffRef "gained"))
    @ (lostView.Accesses |> List.filter (fun a -> not a.IsInternal) |> List.map (toDispatchDiffRef "lost"))
```

消除 ~60 行重复，且保证两处的扫描逻辑始终一致。

### 3.4 ★★★ 事件名解析/匹配代码分散在 3 个文件

**问题**：事件名 ↔ (type, subtype) 的映射逻辑分散在：

| 文件 | 函数 | 方向 |
|------|------|------|
| Extract.fs | `eventName` | (int, uint32) → "Create_0" |
| QueryProtocol.fs | `eventNameToTypeSubtype` | "Create_0" → [("0","0"); ("ev_create","0")] |
| QueryEvents.fs | EU 检测 | "Other_10" → eu0 (hardcoded) |

这三个是同一个代数的不同投影，但互不引用，各自 hardcoded 事件关键字列表。Extract.fs 有 `eventTypeNames` 数组，QueryProtocol.fs 有独立的 match 分支，Fmt.fs 有 `eventKeywords` 数组。

**提议**：在 Types.fs 或独立的 `EventNames.fs` 中统一这个代数：

```fsharp
module EventAlgebra =
    type EventId = { TypeIndex: int; Subtype: int }

    let eventName (id: EventId) : string = ...
    let parseEventName (name: string) : EventId option = ...

    /// All equivalent (type, subtype) string representations for EP/EPO matching.
    let matchCandidates (id: EventId) : (string * string) list = ...

    let isEventUser (id: EventId) = id.TypeIndex = 7 && id.Subtype >= 10 && id.Subtype <= 25
    let euIndex (id: EventId) = id.Subtype - 10
```

然后 Extract.fs, QueryProtocol.fs, QueryEvents.fs 全部引用这个模块。消除 3 份 hardcoded 映射表。

### 3.5 ★★ EP/EPO 缺少反向索引 — analyzeEventProtocol 做 N 次全量扫描

**问题**：`analyzeEventProtocol` 对每个 event 遍历整个 `ctx.IR.CodeEntries` 两次（一次找 EP callers，一次找 EPO callers）。对 20 个 event 的对象 = 40 次全量扫描。

目前没有 `EPDispatchIndex`。虽然有 `WithEdgeIndex`（with-target → entries），但没有对等的 EP/EPO 索引。

**提议**：在 `AnalysisContext.build()` 中预建：

```fsharp
/// (eventType, eventSubtype) → list of (entry name, isEPO: bool)
EPDispatchIndex: Map<string * string, (string * bool) list>
```

构建一次 ~20ms。`analyzeEventProtocol` 从 N 次全扫变为 N 次 O(1) 查找。

### 3.6 ★★ collectScopedAccesses 遍历全量 CodeEntries — 应为 sparse

**问题**：`collectScopedAccesses` 遍历 `ctx.IR.CodeEntries` 全量列表（5000+ 条），对每条检查 `scope.Reachable.TryFind`。但 reachable 集通常只有几百条。

```fsharp
// 当前 (dense):
for ce in ctx.IR.CodeEntries do
    let reachOpt = scope.Reachable.TryFind ce.Name
    let selfIsLineage = scope.CalledFromDirect.Contains ce.Name
    if reachOpt.IsNone && not selfIsLineage then () else
    ...
```

**提议 (sparse)**：

```fsharp
let reachableEntries =
    Seq.append
        (scope.Reachable |> Map.toSeq |> Seq.map fst)
        (scope.CalledFromDirect |> Set.toSeq)
    |> Seq.distinct
    |> Seq.choose (fun name -> ctx.EntryIndex.TryFind name)

for ce in reachableEntries do
    for va in ce.VarAccesses do ...
```

改动 ~10 行，对大型 IR 有显著性能提升。

### 3.7 ★★ DotAccess 缺少反向索引

**问题**：在 `collectScopedAccesses` 和 `buildAccessView` 中，检测 DotAccess 需要扫描所有 code entries 中的所有 VarAccesses 寻找 `va.Kind = DotAccess && va.TargetObj = Some obj`。而 DotAccess 在所有 access 中占比很小（<5%）。

**提议**：在 `AnalysisContext.build()` 中预建：

```fsharp
/// target object → list of (entry name, VarAccess) for DotAccess accesses.
DotAccessByTarget: Map<string, (string * VarAccess) list>
```

构建一次 ~20ms，所有 target 查询变为 O(1) + O(hits)。

### 3.8 ★★ AccessMechanism / ReachReason / AccessKind 类型体系重叠

**问题**：三套枚举都在表达 "这个访问是怎么来的"，但语义层次不同且存在重叠：

```
Types.fs:    AccessKind     = Self | Other | All | Global | DotAccess | Unknown
                              (GML 层：InstanceType)

Analysis.fs: ReachReason    = Direct | ViaWith | ViaEPO | ViaCall
                              (可达性层：code entry 为什么与 target 相关)

AccessView.fs: AccessMechanism = WithBlock | DotRead | DotWrite | EventPerform | AncestorCheck
                              (引用视图层：外部代码怎么 touch target)
```

混淆的例子：
- `AccessKind.DotAccess` + `IsWrite=true` ≡ `AccessMechanism.DotWrite`
- `ReachReason.ViaWith` 与 `AccessMechanism.WithBlock` 是同一事件的不同视角
- consumer 同时需要 ReachReason (来自 Analysis) + AccessKind (来自 Types) 才能完整描述一个访问

**提议**：不需要合并为一个类型，而是 **形式化偏序关系**，在 Fmt.fs 中提供统一的 "access context" 格式化函数：

```fsharp
/// Unified access descriptor (for display only, not for analysis logic)
type AccessDescriptor = {
    HowReached: ReachReason       // why this entry is relevant
    HowAccessed: AccessKind       // GML access mechanism
    DetailMechanism: string       // human: "with(obj)", "obj.field", "epo(...)"
}

let describeAccess (reach: ReachReason) (va: VarAccess) : AccessDescriptor = ...
```

### 3.9 ★★ Protocol Merging 的算法缺陷 — 贪心 pairwise → Union-Find

**问题**：`groupIntoProtocols` 的 subset merging 是贪心递归 O(n² per round)：扫描所有 pair，找到第一个 `P₁ ⊆ P₂ ∧ |P₂\P₁| ≤ 2`，合并，再递归。

问题一：**order-dependent** — 先找到哪个 pair 影响最终结果。
问题二：**可能遗漏传递合并** — A ⊂ B ⊂ C，如果先合并 A+B，新的 AB 不一定还 ⊂ C。

**提议**：用 **inclusion graph + SCC** 替代：

```fsharp
// 1. 对每个 protocol Pi，取其 field set
// 2. 构建 inclusion graph: Pi → Pj if fields(Pi) ⊆ fields(Pj) ∧ |diff| ≤ 2
// 3. Weakly connected components = merge groups
// 4. 每组取并集 fields, 合并 consumers
```

或更简单：用 union-find partition，复杂度降为 O(n·α(n))。

### 3.10 ★ 单一的 `runQuery` pipeline 可继续抽象

**现状**：`runQuery` 已经很好了——统一了 loadCtx / Stopwatch / serialize / writeOutput。但 `main` 中每个命令仍有 ~15 行的参数解析 + 闭包构造样板。

**提议**：声明式命令注册：

```fsharp
type QueryCmd = {
    Name: string
    Usage: string
    NeedsObject: bool
    Run: AnalysisContext -> string -> obj  // 返回可 JSON 序列化的结果
    Format: obj -> string
}

let commands = [
    { Name = "callers"; Usage = "<script>"; NeedsObject = false
      Run = fun ctx name -> analyzeCallers ctx name :> obj
      Format = fun r -> formatCallers (r :?> CallersResult) }
    // ...
]
```

当前 10 个命令 × ~15 行 = ~150 行 → ~30 行声明。但增加了类型擦除 (obj) 的 ugliness。折中方案是只提取参数解析的公共部分。优先级低。

### 3.11 ★ object arg 解析重复 (Extract.fs)

在 Extract.fs 的 `walkAST` 中，"解析一个对象参数" 的模式出现 **4 次**（with-target, EPO target, object_is_ancestor, factory function），每次都是：

```fsharp
match expr with
| :? AssetReferenceNode as ar when ar.AssetType = AssetType.Object ->
    match res.LookupObject ar.AssetId with ...
| :? MacroValueNode as mv -> Some mv.ValueName
| :? Int16Node as n ->
    match objIndexToName.TryGetValue(int n.Value) with ...
| :? Int32Node as n ->
    match objIndexToName.TryGetValue(int n.Value) with ...
| _ -> None
```

`tryResolveObjectArg` 已经存在但只在一处被调用。另外 3 处仍是 inline copy。

**提议**：将其他 3 处也替换为 `tryResolveObjectArg` 调用。纯去重，~40 行。

---

## 4. 推荐路线

### Phase 4a: 去重 + 原语提取（低风险） ✅ 已完成

| # | 任务 | 消除重复 | 估改行数 | 状态 |
|---|------|---------|---------|------|
| 4a.1 | 提取 `getSelfWritesForEvent` 原语 (QueryDiff) | 3处 → 1 | -60 | ✅ 已完成 |
| 4a.2 | `findDispatchRefs` → 复用 `buildAccessView` (QueryDiff + AccessView) | 2处 → 1 | -60 | ✅ 已完成 |
| 4a.3 | 统一事件名代数 → `EventAlgebra` 模块 | 3文件 → 1 | -40 | ✅ 已完成 |
| 4a.4 | Extract.fs 中 3 处 inline 对象解析 → `tryResolveObjectArg` | 4处 → 1 | -40 | ✅ 已完成 |
| 4a.5 | 提取 `fmtEntryCtx` (entry+owner+event) 到 Fmt.fs | ~15处 → 1 | -30 | ✅ 已完成 |
| | **小计** | | **-230** |

### Phase 4b: Formatter DSL + 抽象（中等风险） ⏸️ 已推迟

> **推迟原因**：经分析，`fmtGroupedSection` 需要同时抽象 key function、header function 和 item formatter，
> 三者与各 formatter 具体输出紧耦合，提取后的组合器签名复杂且灵活性不如原始代码。ROI 不高。
> `fmtEntryCtx` (4a.5) 已覆盖了 Pattern B 的去重价值。

| # | 任务 | 效果 | 估改行数 | 状态 |
|---|------|------|---------|------|
| 4b.1 | 提取 Grouped Section 原语 (`fmtGroupedSection`) | 统一 ~8 处 group-by 循环 | -120 | ⏸️ 推迟 |
| 4b.2 | 提取 R/W stat cell (`fmtCount`) + table row helper | 统一 ~5 处 tabular 输出 | -40 | ⏸️ 推迟 |
| 4b.3 | 提取 "refs by owner" 组合器 | formatFieldWrites, formatGlobalAccesses 等 | -60 | ⏸️ 推迟 |
| | **小计** | | **-220** |

### Phase 4c: 索引 + 性能（低风险，需验证） ✅ 已完成

| # | 任务 | 效果 | 状态 |
|---|------|------|------|
| 4c.1 | `DotAccessByTarget` 反向索引 | buildAccessView 不再全扫 CodeEntries | ✅ 已完成 |
| 4c.2 | `EPOByTarget` 反向索引 | buildAccessView + findReachable 不再全扫 | ✅ 已完成 |
| 4c.3 | `collectScopedAccesses` sparse 化 | 仅遍历 reachable entries | ✅ 已完成 |

> **额外优化**：findReachable Phase 2 (ViaWith) 也改为使用 WithEdgeIndex 而非全扫。
> 至此 `buildAccessViewForTargets` 的全部 4 种机制 (WithBlock, DotAccess, EPO, AncestorCheck)
> 均使用预建索引，完全消除了 O(N) CodeEntries 扫描。

### Phase 4d: 理论升级（高价值，中等风险）

| # | 任务 | 效果 | 估改行数 | 状态 |
|---|------|------|---------|------|
| 4d.1 | `ScopedAccess.WithOrigin` — 轻量级 context sensitivity | Protocol 精度 | ~30 | ✅ 已完成 |
| 4d.2 | Union-Find protocol merging | 消除 order-dependence | ~80 | ✅ 已完成 |
| 4d.3 | `EntrySummary` 预计算 | Query 性能 2-5x | ~100 | ⏸️ 推迟 |

> **4d.3 推迟原因**：4c 阶段已通过 sparse scan + 预建索引消除了主要性能瓶颈。
> `collectScopedAccesses` 仅遍历 reachable entries，`buildAccessViewForTargets` 4 种机制
> 均使用 O(1) 索引。`EntrySummary` 的额外 ~100 行代码对当前性能不再有显著收益。

### 不推荐的方向

| 方向 | 原因 |
|------|------|
| 完整 SSA 转换 | GML = dynamic scope + with(), SSA 前提不成立 |
| 全局固定点迭代 | 3min extract + 秒级 query 架构已很务实, 全局预计算 ROI 低 |
| Path-sensitive analysis | 分支条件分析对 schema 提取 use case 价值不大 |
| Formal verification | 目标是 modding, 不是 bug finding |
| Graph Query Combinator DSL | REVIEW.md 3.5 已评估：4 个 BFS 语义不同, 泛化得不偿失 |
| 合并 AccessView + Primitives (REVIEW.md 3a) | 扫描路径不同, 合并收益不足 |
| VarAccess 改 DU | 影响面太大 (Types.fs 是 IR 序列化结构)，无 bug 可修 |
| ScopedAccess.WithOrigin 改惰性 | 预计算成本忽略不计，且未来 context-sensitive 分组需直接读取 |
| Formatter DSL (4b) | ROI 不高，fmtEntryCtx 已覆盖主要去重价值 |

### Phase 4e: 残余全扫消除 + 工程改进 ✅ 已完成

> Phase 4a-4d 完成后的二次审查。虽然 `buildAccessViewForTargets` 和 `collectScopedAccesses`
> 已完全索引化，但其他 Query 函数中仍残留 **3 处** `ctx.IR.CodeEntries` 全量扫描。

| # | 任务 | 位置 | 效果 | 状态 |
|---|------|------|------|------|
| 4e.1 | QueryProtocol EP/EPO caller 扫描 → `EPByTypeSubtype` + `EPOByTarget` 索引 | QueryProtocol.fs | 两处 O(N) → O(hits) | ✅ 已完成 |
| 4e.2 | QueryEvents EU caller 扫描 → `EPByTypeSubtype` 索引 | QueryEvents.fs | O(N) → 16 次 O(1) 查找 | ✅ 已完成 |
| 4e.3 | 提取 `getOrAddList` helper 消除 11 处样板 | Analysis.fs | -30 行 DRY | ✅ 已完成 |
| 4e.4 | ~~删除 `EventAlgebra.euIndex` 死代码~~ | EventAlgebra.fs | `euIndex` 被 `euLabel` 内部使用，非死代码 | ⬜ 不适用 |

> **新增索引**：`EPByTypeSubtype: Map<(string * string), string list>` 在 `Analysis.build()` 中预建。
> 映射 `(EventType, EventSubtype)` → 包含该 `event_perform` 的 entry name 列表。
> 同时 `getOrAddList` inline helper 替换了 Analysis.fs 中 7 处 Dictionary 初始化样板。

#### 不执行的微观改进

| 项目 | 原因 |
|------|------|
| `EuCaller.OwnerObject` 去 option | 改类型签名波及所有消费者，当前 None 路径实际不触发 |
| Query.fs `analyzeFields` createChainScripts 全扫 | 该扫描有 Set.Contains 早退，实际只命中几条，性能影响极小 |

### 优先级排序 (历史参考 — 已全部完成或推迟)

```
✅ 已完成:
  4a.1-4a.5  去重/原语提取
  4a.3       EventAlgebra 统一
  4c.1-4c.3  索引化 + sparse 化
  4d.1       WithOrigin context sensitivity
  4d.2       Union-Find merging
  4e.1-4e.3  残余全扫消除 + getOrAddList

⏸️ 已推迟 (ROI 不足):
  4b.1-4b.3  Formatter 抽象
  4d.3       EntrySummary 预计算
  4d.3       EntrySummary          — 性能已足够
```
