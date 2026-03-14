# GML Analyzer — 代码瘦身路线图

> 现状：7,783 行 / 19 F# 文件。所有 V1 代码已删除，HTML 直出全部完成 (s7)。P2 共享管道 (s8)。P3 Select.Filter + AccessView dedup (s9)。
> 本文档整合 BLOAT_ANALYSIS.md（机械重复）和 CATEGORY_ANALYSIS.md（范畴抽象）的全部方向。

---

## 〇、进度追踪

### 已完成

| 时间 | 变更 | 行数影响 | 涉及文件 |
|------|------|---------|---------|
| s1 | V3 迁移完成，V1 代码全删 | -2,576 | 9 文件 |
| s2 | P1b HTML 试点：callers → HTML | ~0 (新增 HtmlView.fs) | HtmlView.fs, Server.fs |
| s2 | field-writes, query-global → HTML | -format 函数 | HtmlView.fs, Server.fs, Query.fs |
| s3 | data-sources, reachable-files → HTML | -format 函数 | HtmlView.fs, Server.fs, Query.fs |
| s3 | **AnalysisContext 消除** — ✅ 所有消费者迁移到 Graph | ~0 | Fmt.fs, HtmlView.fs, Report.fs, Server.fs |
| s3 | HtmlView.fs 编译序调整（移到 Report.fs 之后） | 0 | fsproj |
| s3 | **Analysis.fs 删除** — ReachReason 搬到 Types.fs，258 行死码全删 | -258 | Analysis.fs(删), Types.fs |
| s3 | **Shuttle records 全消除** — 3 个 named record → 匿名 record | -25 | Query.fs |
| s3 | HtmlView.fs tuple → 匿名 record (callers/global/reachable) | ~0 | HtmlView.fs, Server.fs |
| s3 | Fmt.fs 死函数删除 (fmtReachInternal/External, fmtWriteProvenance) | -35 | Fmt.fs |
| s3 | `open GmlAnalyzer.Analysis` 移除 (4 处) | -4 | Query.fs, Server.fs, Fmt.fs, Report.fs |
| s4 | effective-events, event-flow, field-conflicts, access-view → HTML | -format 函数 | HtmlView.fs, Server.fs, QueryEvents.fs |
| s4 | protocols, event-matrix → HTML | -format 函数 | HtmlView.fs, Server.fs, QueryProtocol.fs |
| s4 | simulate-inherit → HTML | -format 函数 | HtmlView.fs, Server.fs |
| s4 | **FieldRef 消除** — AccessSite 内嵌 + FieldRef record 删除 | ~-20 | Types.fs, AccessView.fs, Query.fs |
| s4 | analyzeFields → tuple 直返（消除 FieldAnalysis shuttle） | ~-10 | Query.fs |
| s5 | hybrid-verify, plan-verify → HTML, **HybridVerifyResult 消除** | -format 函数 -shuttle | HtmlView.fs, Server.fs, QueryHybrid.fs |
| s5 | diff-objects → HTML, **DiffObjectsResult 消除** (21 字段 shuttle) | -220 行 format | HtmlView.fs, Server.fs, QueryDiff.fs |
| s5 | diff-objects 拆分: analyzeDiffObjects (400 行) → 6 独立函数 | 结构改善 | QueryDiff.fs |
| s6 | **P0 Graph toolkit** — bfsReachable/objectEvents/resolveEntryInfo | -135 | Graph.fs, 8 消费文件 |
| s6 | **P1a QualifiedField ADT** — 集中 field+key 编码/解析 | +3 (类型安全) | Types.fs, QueryHybrid.fs, HtmlView.fs, QueryDiff.fs, Query.fs |
| s6 (补) | **Fmt.fs 文本管线删除** — fmtH1~fmtMeta + isMd + fmtSourceRef | -30 | Fmt.fs |
| s7 | **query --summary/--contracts → HTML** — renderFieldSummary + renderContracts；text formatters 删除 | -310 format +250 render | HtmlView.fs, Server.fs, Query.fs |
| s8 | **P2 部分完成** — collectObjectWritesWithChain + computeMissingFields + computeExtraFields + computeDsMapTraversals; onlyInSection 提取; parseObjectEntry ADT (Fmt.fs) | -65 | QueryHybrid.fs, HtmlView.fs, Fmt.fs |
| s9 | **P3 Select.Filter** — Filter case + isEntry/isObject predicates; buildAccessView dedup (-60 lines); QueryEvents/QueryDiff ad-hoc → Select algebra | -45 | Select.fs, AccessView.fs, QueryEvents.fs, QueryDiff.fs |

**当前：所有命令模式已转 HTML** — L2 (HTML 直出) 完成 ✅

### 待清理

| 项目 | 状态 | 说明 |
|------|------|------|
| ~~Analysis.fs 整体~~ | ✅ 已删 | ReachReason 移到 Types.fs |
| ~~Shuttle records~~ | ✅ 已消除 | 3 个 named record 全部改为匿名 record |
| ~~Fmt.fs 死函数~~ | ✅ 已删 | fmtReachInternal/External, fmtWriteProvenance |
| ~~`resolveEntryInfoG` 重复~~ | ✅ 已合并 | Graph.resolveEntryInfo (s6) |
| ~~Fmt.fs 文本管线~~ | ✅ 已删 | fmtH1~fmtMeta + isMd + fmtSourceRef (s6) |
| ~~`query` 子模式文本输出~~ | ✅ s7 完成 | renderFieldSummary + renderContracts (HtmlView.fs)，Report.fs 已删 |

### Shuttle Record 设计决策

**结论：所有 sub-record 都是 shuttle，已全部消除。**

| Record | 状态 |
|--------|------|
| ~~CallerEntry / CallersResult~~ | ✅ 已消除 (s2) |
| ~~ReachableFileEntry~~ | ✅ 已消除 → 匿名 record (s3) |
| ~~ReachableFilesResult~~ | ✅ 已消除 → 匿名 record (s3) |
| ~~DataSourcesResult~~ | ✅ 已消除 → 匿名 record (s3) |
| ~~FieldRef~~ | ✅ 已消除 → AccessSite 内嵌 (s4) |
| ~~FieldAnalysis~~ | ✅ 已消除 → tuple 直返 (s4) |
| ~~HybridVerifyResult~~ | ✅ 已消除 → 匿名 record (s5) |
| ~~DiffObjectsResult~~ (21 字段) | ✅ 已消除 → 6 独立函数返回匿名 record (s5) |

**策略**：analyze 函数返回匿名 record `{| ... |}`，render 函数参数也用匿名 record 或直接接收原始数据。

---

## 一、全局概览

代码瘦身分为 **两大维度** 和 **四个层次**：

```
维度 A: 机械重复消除（grep-safe，同构代码提取）
维度 B: 范畴抽象提升（引入中间类型/代数，改变表达方式）
维度 C: 管线轻量化 — named shuttle record→匿名 record, format text→render HTML

层次：
  L0  Graph 工具函数     ── 提取 BFS/metadata 样板        (维度A)
  L1  Domain Types       ── string → ADT 提升              (维度B)
  L2  HTML 直出          ── 杀 shuttle 类型 + 文本管线      (维度C)
  L3  Select 扩展        ── 加 Filter / Project             (维度B)
```

### 瘦身目标汇总

| 层 | 方向 | 净减行数 | 新增行数 | 难度 | 附带收益 |
|----|------|---------|---------|------|---------|
| **L0** | Graph 工具函数 | **-140** | +30 | 低 | 消除 8 处 BFS + 6 处 metadata + 4 处 event-walk 样板 |
| **L1** | Domain Types | **-130** | +40 | 中 | 消除 ~18 处字符串 partial function |
| **L2** | HTML 直出 | **-800~900** | +80 | 中 | 杀 shuttle 类型 + format 函数 + StringBuilder/isMd 样板 → render HTML |
| **L3** | Select 扩展 | **-100~150** | +20 | 中高 | 让 80 处 ad-hoc 图查询可声明式表达 |
| | **合计** | **-1170~1320** | +170 | | 7,366 → ~6,100 (约 17%) |

---

## 二、L0: Graph 工具函数（机械提取，最低风险）

### 问题

Graph.fs 只暴露了低层原语 (`neighbors`, `ancestorChain`, `resolveCallee`)，
导致下游 6 个文件中反复手写三种 ad-hoc 模式：

### 2.1 模式 A: BFS-Collect（8 处）

从 seed 出发沿某种边 BFS，对每个 visited 节点执行 collect。
8 处代码的骨架完全一致，仅 collect 函数和边类型不同：

| 出处 | 边类型 | 收集逻辑 |
|------|--------|---------|
| `collectObjectWrites` | Call Fwd | Self 写入 |
| `collectObjectWriteDetails` | BareCall Fwd | WriteDetail |
| `getEpoEventSelfReads` | Call Fwd | Self 读取 |
| `analyzeEventFlow` | Call Fwd | define/use |
| `buildCallOrder` | Call Fwd | 拓扑序号 |
| `analyzeReachableFiles` Phase 4 | Call Fwd | ReachReason |
| `Query.analyzeFields` createChain | Call Fwd | 隐式字段 |
| `Query.analyzeDataSources` | BareCall Fwd | 全局读/Self写 |

**方案**：`Graph.bfsFold` + `Graph.bfsCollect` — 消除 ~80 行

### 2.2 模式 B: Resolve-Entry-Metadata（6 处）

给定 entryName，解析 (owner, eventName) 二元组：

```fsharp
let owner = graph.EntryOwner.TryFind entryName
let eventName = owner |> Option.bind (fun obj -> ...)
```

出现在 AccessView.fs (×2)、Query.fs、QueryDiff.fs、QueryEvents.fs、Server.fs。

**方案**：`Graph.entryContext` — 消除 ~36 行

### 2.3 模式 C: Per-Object-Event-Walk（4 处）

给定 objName，遍历其所有 events 的 CodeEntry：

```fsharp
match graph.ObjectEntries.TryFind objName with
| Some cm -> for ev in cm.Events do ...
```

出现在 QueryHybrid.fs (×3)、QueryEvents.fs。

**方案**：`Graph.objectEventEntries` — 消除 ~24 行

### 2.4 额外：机械重复消除

| 热点 | 可节省 | 所在文件 | 说明 |
|------|--------|---------|------|
| analyzeHybridVerify / analyzePlanVerify 共享管道 | 80-100 | QueryHybrid.fs | ~130 行逐字重复 |
| QueryDiff 对称段 (Only in Obj1 / Obj2) | ~50 | QueryDiff.fs | 计算+格式化各有对称重复 |
| EventFlow/EventFlowSummary 结构重叠 | ~30 | QueryHybrid.fs | 70% 结构重叠 |
| ~~resolveCallee 重复~~ | ~~~8~~ | ~~Analysis.fs~~ (已删) | ✅ Analysis.fs 删除后消失 |

---

## 三、L1: Domain Types（字符串 → 类型提升）

### 问题

代码库中大量"计算"实际是字符串拼接 → 传递 → 反向解析。
等于在用字符串编码信息再解码，没有类型保护。

### 3.1 QualifiedField（最高 payoff）

**现状**：`qualifyField` 在 12 处把 `(field, dsMapKey)` 拼成字符串 `"field[\"key\"]"`，
下游 6 处又用 `.StartsWith(field + "[\"")` 反向解析 —— 典型的 stringly-typed 反模式。

```fsharp
// 提升后
type QualifiedField =
    | Plain of field: string
    | Keyed of field: string * key: string
    | Wildcard of field: string
```

**消除**：~40 行（12 处拼接 + 6 处 StartsWith 反向解析）

### 3.2 EntryId（结构化 code entry 标识）

**现状**：`fmtEntry`, `eventSuffix`, `extractObjName` 三个函数各自独立地
对同一字符串做 `Split('_')` + 关键词扫描，每次都是 partial function。

```fsharp
type EntryId = {
    Raw: string                  // "gml_Object_o_inv_slot_Create_0"
    ObjectName: string option    // Some "o_inv_slot"
    EventSuffix: string option   // Some "Create_0"
    ScriptBaseName: string option
}
```

**消除**：~50 行（3 处 Split 启发式合并为一次解析）

### 3.3 EventId（结构化事件标识）

**现状**：EventAlgebra 中 `matchCandidates` 用 `Split('_')` + 数字匹配 + `ev_user` 别名生成候选。

```fsharp
type EventId = {
    TypeName: string    // "Other"
    TypeIndex: int      // 7
    Subtype: uint32     // 10
}
```

**消除**：~30 行（EventAlgebra 的 Split 分支 + isEventUser 范围检查）

### 3.4 ~~resolveCallee 统一~~ ✅

~~Analysis.fs 和 Graph.fs 各有一份相同的 `resolveCallee` 实现。~~

已随 Analysis.fs 删除而消失。

---

## 四、L2: HTML 直出（消除 Result + format 中间层）

### 核心洞见

原始架构有一个不必要的重量级中间层：

```
原始:  analyze → named Result record → format* → StringBuilder → string → stdout
改造:  analyze → 匿名 record {| ... |} → render* → Giraffe HTML → 写文件
```

改造不是「消除中间层」，而是**轻量化**：
- named shuttle record (需声明类型) → 匿名 record (零类型声明)
- format 文本管线 (StringBuilder + isMd + fmtH1~fmtSubSubItem) → render HTML (Giraffe.ViewEngine)
- text stdout → HTML 文件 (更丰富的渐进披露)

并非全部 Result 都是 shuttle — ~~`FieldAnalysis`, `DiffObjectsResult` 等包含多步计算的聚合结果，
有独立的计算语义。~~ 实际验证：这些也是 shuttle，已全部消除。
真正的 shuttle 是只在 analyze 末尾构造、dispatch 中立即解构的一次性容器。

**已消除的胶水**: CallerEntry, CallersResult, ReachableFileEntry, ReachableFilesResult, DataSourcesResult,
FieldRef, FieldAnalysis, HybridVerifyResult, DiffObjectsResult (21 字段),
以及对应的 ~16 个 format 函数。

### 4.1 目标架构

```
改造:  analyze → {| 匿名 record |} → render* → HTML 文件
       REPL stdout 只输出文件路径 + ---END--- sentinel
```

analyze 函数返回匿名 record（不声明类型），render 函数接收匿名 record 产出 HTML 节点树。
Graph 原生类型 (CodeEntryIR, VarAccess, ObjectCodeMap) → 计算 → 匿名 record → HTML。

对于计算简单的命令 (如 callers)，analyze 可以省略，Server.fs 直接构造匿名 record 传给 render。
对于计算复杂的命令 (如 diff-objects)，analyze 聚合多步计算，返回匿名 record 或保留 named record（如果有独立语义）。

### 4.2 技术选型：Giraffe.ViewEngine

NuGet 独立包，不依赖 Giraffe web 框架。纯粹的 F# HTML DSL：

```fsharp
open Giraffe.ViewEngine

let callers graph target =
    let direct = Graph.neighbors Call Rev target graph
    let transitive = Select.eval graph (Select.Closure(...))
    div [] [
        h1 [] [ str $"Callers of {fmtEntry target}" ]
        details [] [
            summary [] [ str $"Direct: {List.length direct} callers" ]
            ul [] [ for c in direct -> li [] [ str (fmtEntryCtx c) ] ]
        ]
        details [] [
            summary [] [ str $"Transitive: {Set.count transitive} callers" ]
            ul [] [ for c in Set.toList transitive -> li [] [ str (fmtEntry c) ] ]
        ]
    ]
```

### 4.3 渐进披露：子文件 + `<details>` + `<iframe>` lazy load

核心思路：**一次性生成多个 HTML 文件（summary + detail 分片），通过链接和内嵌实现渐进披露**。

| 机制 | 人 | agent |
|------|-----|-------|
| **`<details>` 页内折叠** | 点击展开 | 完整 HTML 都在，无过滤效果 |
| **`<a href="detail.html">` 子文件链接** | 点击跳转 | ✅ 按需读文件 |
| **`<details>` + `<iframe>` lazy load** | 点击展开 → iframe 内嵌子文件 | ✅ 按需读文件 |

推荐组合：**子文件链接 + `<details><iframe loading="lazy">` 内嵌展示**。

```html
<!-- summary.html — 人和 agent 都先看这个 -->
<details>
  <summary>12 transitive callers →</summary>
  <iframe src="callers_transitive.html"
          style="width:100%; border:none; height:400px"
          loading="lazy"></iframe>
</details>
```

- 人点开 `<details>` → iframe lazy load 子文件 → 内容直接内嵌展示
- 折叠时不加载（`loading="lazy"` + details 未展开 = 不触发请求）
- agent 忽略 iframe，直接读 `callers_transitive.html` 文件
- `file://` 协议下 iframe 加载同目录文件无 CORS 问题
- **零 JS**

```fsharp
// F# 生成
details [] [
    summary [] [ str "12 transitive callers →" ]
    iframe [ _src "callers_transitive.html"
             _style "width:100%; border:none; height:400px"
             attr "loading" "lazy" ] []
]
```

Server.fs stdout 列出所有生成的文件路径：

```
> diff-objects o_inv_slot o_inv_consum
→ output/diff_summary.html
→ output/diff_fields.html
→ output/diff_events.html
→ output/diff_actors.html
---END---
```

agent 先读 summary，按需读 detail 文件。

### 4.4 HTML 对 agent 的噪音控制

使用语义化 HTML + CSS 选择器，不用 utility class：

```fsharp
// ✅ agent 友好 — 标签即语义
section [] [
    h2 [] [ str "Direct callers" ]
    ul [] [ for c in callers -> li [] [ str (fmtEntry c) ] ]
]

// ❌ 噪音 — Tailwind class soup
div [ _class "mt-4 p-3 bg-gray-800 rounded-lg" ] [ ... ]
```

样式走外部 CSS（复用 Report.fs 现有的暗色主题），HTML 本身保持干净。

### 4.5 Server.fs 协议变更

```fsharp
// 当前
let respond text = Console.Out.Write(text); Console.Out.WriteLine(sentinel)

// 改造
let respond (path: string) (html: XmlNode) =
    let content = RenderView.AsString.htmlDocument (wrapPage html)
    File.WriteAllText(path, content)
    Console.Out.WriteLine(path)
    Console.Out.WriteLine(sentinel)
```

### 4.6 消除清单

#### 已消除 (s2-s5)

| 消除项 | 数量 | 行数 |
|--------|------|------|
| shuttle record 类型 | 9 个 | ~120 |
| format 函数 (16 个命令模式) | ~16 个 | ~600 |
| Analysis.fs 整体 | 1 文件 | ~258 |
| Fmt.fs 死函数 | 3 个 | ~35 |
| analyzeDiffObjects 拆分 | 1 个 fat function | 结构改善 |
| **已消除小计** | | **~1013** |
| 新增：HtmlView.fs render 函数 | 15 个 | +1952 |
| **净变化** | | HtmlView.fs 成为最大单文件 |

#### 待消除 (剩余 3 个文本命令模式)

| 消除项 | 数量 | 估计行数 |
|--------|------|--------|
| 剩余 format* 函数 (query 子模式) | 3 个 | ~170 |
| Fmt.fs 文本管线 (已死亡：fmtH1~fmtSubSubItem + isMd + fmtSourceRef) | 10 函数 + mutable | ~30 |
| Report.fs formatText | 1 个 | ~356 |
| **待消除小计** | | **~556** |
| 新增：render 函数 | ~2 个 | +100~150 |
| **剩余净减** | | **~400~456** |

### 4.7 Report.fs 的处理

Report.fs 的 `formatHtml` 已经是 HTML 直出的正面案例——有侧栏、JS 筛选、batch 折叠。
改造后它从"孤立功能"变成"默认模式"。其 CSS/JS 可以提取为共享样式基础。

---

## 五、L3: Select 代数扩展

### 问题

Select 代数 (`From | Neighbors | Closure | Meet | Join | Diff`) 只能按**图拓扑**选节点，
返回 `Set<string>`，不能按**节点属性**过滤、不能投影属性、不能聚合。

结果：80 处直接 `graph.Entries.TryFind` + 属性检查 都在 Select 代数之外。

### 5.1 Filter：缺失的纽带

```fsharp
type Select =
    // ... 已有 ...
    | Filter of inner: Select * pred: (string -> Graph -> bool)
```

让拓扑选择和属性过滤可以组合：

```fsharp
// 当前 (16 行 ad-hoc BFS)
let createChainScripts = ...手动 BFS + 事件名检查...

// 有 Filter 后 (3 行声明式)
let createEntries =
    From ancestorSet
    |> Neighbors(Fwd, Owner)
    |> Filter(fun entry -> isCreateEvent entry.EventName)
    |> Closure(Fwd, Call)
```

### 5.2 更进一步：Typed Graph

当前 Select 节点类型是 untyped `string`，Filter 的谓词无法知道节点是 entry 还是 object。

```fsharp
type Node =
    | EntryNode of CodeEntryIR
    | ObjectNode of ObjectInfo

type TypedGraph = {
    Nodes: Map<string, Node>
    Edges: Map<EdgeLabel, Adjacency>
}
```

**风险最高**——需要全局重构 Graph 类型。仅作远期考虑。

---

## 六、优先级路径

```
    +---------------------+     +----------------------------------+
    | P0: Graph toolkit [OK]|     | P1b: HTML [OK] 基本完成           |
    |  bfsFold            |     | [OK] callers                     |
    |  entryContext        |     | [OK] field-writes                |
    |  objectEventEntries  |     | [OK] query-global                |
    |  -135 行 (s6)         |     | [OK] data-sources                |
    +----+----------------+     | [OK] reachable-files             |
         |                      | [OK] effective-events, event-flow |
    +----v----------------+     | [OK] field-conflicts, access-view |
    | P1a: QualifiedField[OK]|     | [OK] protocols, event-matrix     |
    |  +3 行, 类型安全 (s6) |     | [OK] simulate-inherit            |
    |  12+6 处改造        |     | [OK] hybrid-verify, plan-verify  |
    +---------------------+     | [OK] diff-objects                |
                                | [OK] query (3 子模式, s7)         |
                                +------+---------------------------+
                                       |
              +------------------------+
              |                        |
    +---------v-----------------+  +---v----------------------------+
    | 清理（立即可做）           |  | P2: 架构瘦身                   |
    | [OK] Analysis.fs 已删     |  | [OK] QueryDiff fat function 拆分|
    | [OK] shuttle records 全灭 |  |  *  Hybrid/Plan 合并            |
    | [OK] Fmt 文本管线 删除 |  |  *  EntryId + EventId          |
    | [OK] resolveEntryInfo  |  |  *  QueryDiff 对称消除          |
    +---------------------------+  +------+-------------------------+
                                          |
                                  +-------v-------------------+
                                  |  P3: Select.Filter        |
                                  |  改代数核心 + 部分查询重写  |
                                  +-------+-------------------+
                                          |
                                  +-------v-------------------+
                                  |  P4: Typed Graph          |
                                  |  全局重构 Graph -> Node DU |  远期
                                  +---------------------------+
```
### 阶段 ROI 累计

> 现状：8,206 行 / 20 文件 (P0 + P1a 完成后)
> 已消除 ~1,013 行 (shuttle records + format functions + Analysis.fs)
> 但新增 HtmlView.fs, 净增约 +1,000 行

| 阶段 | 内容 | 净减 | 累计代码行 | 投入 |
|------|------|------|-----------|------|
| ~~立即清理~~ | ~~Fmt 死函数 + isMd + resolveEntryInfo 合并~~ | ~~-60~~ | [OK] 8,280 → 8,338 rebase → 8,203 (s6) | 极低 |
| ~~P0~~ | ~~Graph toolkit (bfsReachable/resolveEntryInfo/objectEvents)~~ | ~~-135~~ | [OK] 8,203 (s6) | 低 |
| ~~P1a~~ | ~~QualifiedField ADT~~ | ~~+3 (类型安全)~~ | [OK] 8,206 (s6) | 低 |
| ~~P1b 收尾~~ | ~~query 3 子模式 HTML + Report.formatText 删除~~ | ~~-400~~ | [OK] 7,893 (s7) | 中 |
| ~~P2~~ | ~~Hybrid/Plan 合并 + EntryId + QueryDiff 对称~~ | ~~-200~~ | [OK] 7,828 (s8, 全部) | 中 |
| ~~P3~~ | ~~Select.Filter + AccessView dedup~~ | ~~-45~~ | [OK] 7,783 (s9) | 中高 |
| P4 | Typed Graph | -80+ | ~7,700 | 高 |

---

## 七、L0/L1/L2/L3 之间的依赖关系

```
L0 (Graph toolkit)  -- [OK] 完成 (s6): bfsReachable, objectEvents, resolveEntryInfo (-135 行)
L1 (Domain Types)   -- QualifiedField [OK] (s6). 剩余: EntryId + EventId (P2)
L2 (HTML 直出)      -- [OK] 完成 (s7): 全部命令模式已转 HTML，文本管线彻底清除
L3 (Select.Filter)  -- 独立，L0 完成后部分用例已被 bfsReachable 覆盖
```

**已完成**: P0 Graph toolkit, P1a QualifiedField, P1b HTML 直出全部命令, Fmt 文本管线删除.
**下一步**: P2 — Hybrid/Plan 合并 + QueryDiff 对称消除 + EntryId ADT，预计净减 -200 行。

---

## 八、不推荐做的事

| 诱惑 | 为什么不做 |
|------|-----------|
| 引入 HKT / Traversal 类型类 | F# 不原生支持 HKT，强行模拟得不偿失 |
| 把 Graph 改成 typed adjacency | 侵入性太大，ROI 不确定 |
| 自定义 Doc algebra | Giraffe.ViewEngine 已经是成熟的 el tree，不需要再发明 |
| 保留 Result 中间层 "以备将来" | YAGNI — 48 个类型无第二消费者，提取 record 是最简单的重构 |
| htmx / Alpine.js | `<details>` + 子文件链接已够用，不需要 JS 运行时 |
| Tailwind utility classes | agent 阅读噪音大，用语义 HTML + CSS 选择器 |
| 把 walkAST 拆分 | 430 行但是 inherent complexity，拆子函数改善可读性但不减行数 |

---

*本文档综合 BLOAT_ANALYSIS.md（热点 1-10 机械重复）、CATEGORY_ANALYSIS.md v2（§1-11 范畴抽象）和格式化架构讨论。*
