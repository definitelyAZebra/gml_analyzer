# GML Analyzer — 范畴抽象分析 (v2)

> 三层分析：图遍历原语 / 字符串→类型提升 / 查询代数 / 格式化范式

---

## 1. 量化现状：Select 代数的实际覆盖率

### Select.eval 调用站点：16 处

| 文件 | 调用 | 组合子 |
|------|------|--------|
| AccessView.fs | 1 | `lineage` |
| Primitives.fs | 3 | `lineage`, `reachableScope`, `selfContextScope` |
| Query.fs | 3 | `allDescendants`, `reachableScope`, `selfContextScope` |
| QueryDiff.fs | 2 | `reachableScope` ×2 |
| QueryEvents.fs | 2 | `allDescendants`, `reachableScope` |
| QueryProtocol.fs | 2 | `lineage`, `allDescendants` |
| Server.fs | 2 | `directCallers`, `Diff(allCallers, From)` |

### 直接 `graph.*` 字段访问：**~80 处**

| 模式 | 出现次数 | 典型代码 |
|------|---------|---------|
| `graph.Entries.TryFind` | ~25 | 查看 CodeEntry 的 VarAccesses |
| `graph.ObjectEntries.TryFind` | ~16 | 获取对象的事件列表 |
| `graph.EntryOwner.TryFind` | ~8 | 获取 entry 的 owner |
| `Graph.neighbors label dir node graph` | ~28 | BFS 中跟随边 |
| `Graph.ancestorChain` | ~8 | 获取祖先链 |

### 结论

**Select 代数覆盖了约 16/(16+80) ≈ 17% 的图操作**。绝大多数图操作发生在"拿到节点集之后"的属性检查和 BFS 遍历中，Select 只负责"起点选择"这一层。

---

## 2. 真正重复的不是 Select，而是三个 ad-hoc 模式

### 模式 A：BFS-Collect（出现 8+ 次）

```
从 seed 出发，沿某种边 BFS，对每个 visited 节点执行 collect 操作。
```

| 出处 | 边类型 | collect 逻辑 |
|------|--------|-------------|
| `collectObjectWrites` | Call Fwd | 收集 Self 写入 |
| `collectObjectWriteDetails` | BareCall Fwd | 收集 WriteDetail |
| `getEpoEventSelfReads` | Call Fwd | 收集 Self 读取 |
| `analyzeEventFlow` | Call Fwd | 收集 define/use |
| `buildCallOrder` | Call Fwd | 分配拓扑序号 |
| `analyzeReachableFiles` Phase 4 | Call Fwd | 传播 ReachReason |
| `Query.analyzeFields` createChain | Call Fwd | 收集隐式字段 |
| `Query.analyzeDataSources` | BareCall Fwd | 收集全局读/Self写 |

结构完全一致：

```fsharp
// 8 处代码共享的模板
let visited = HashSet<string>()
let queue = Queue<string>()
for seed in seeds do
    if visited.Add(seed) then queue.Enqueue(seed)
while queue.Count > 0 do
    let cur = queue.Dequeue()
    // ← 唯一差异：这里做什么
    match graph.Entries.TryFind cur with
    | Some ce -> collectFrom ce
    | None -> ()
    for callee in Graph.neighbors «edge» Fwd cur graph do
        if visited.Add(callee) then queue.Enqueue(callee)
```

### 模式 B：Resolve-Entry-Metadata（出现 6+ 次）

```
给定一个 entryName，解析出 (ownerObject, eventName) 元组。
```

```fsharp
// 6 处各自重写的样板
let owner = graph.EntryOwner.TryFind entryName
let eventName =
    owner |> Option.bind (fun obj ->
        graph.ObjectEntries.TryFind obj
        |> Option.bind (fun cm ->
            cm.Events |> List.tryFind (fun ev -> ev.CodeEntryName = entryName))
        |> Option.map (fun ev -> ev.EventName))
```

出现在：AccessView.fs (×2)、Query.fs `analyzeReachableFiles`、QueryDiff.fs、QueryEvents.fs、Server.fs。

### 模式 C：Per-Object-Event-Walk（出现 4+ 次）

```
给定 objName，遍历其所有 events，对每个 event 的 CodeEntry 执行操作。
```

```fsharp
match graph.ObjectEntries.TryFind objName with
| None -> ()
| Some cm ->
    for ev in cm.Events do
        match graph.Entries.TryFind ev.CodeEntryName with
        | None -> ()
        | Some ce ->
            // ← 对 ce 做什么
```

出现在：collectObjectWrites、collectObjectWriteDetails、getEpoEventSelfReads、analyzeHybridVerify。

---

## 3. 范畴视角：缺失的抽象是什么？

你的直觉是对的——这些重复的模式对应经典的范畴论操作，但在 Graph 这个 ad-hoc 结构上没有被表达出来。让我精确地指出对应关系：

### 3.1 Graph 是一个 Profunctor (Entry × Entry → Edge)

```
Graph 的核心结构：
    Node = string (code entry 或 object name)
    Edge = EdgeLabel × Direction
    Adj  = Node → EdgeLabel → Direction → Node list

这是一个 labeled multigraph，自然对应 Profunctor:
    P(A, B) = { edges from A to B with label L }
```

但你没有把它当 profunctor 用——你把它当成一堆 Map 的集合，每次都 ad-hoc 地拼装查询。

### 3.2 BFS-Collect = Graph Catamorphism (fold over reachability)

BFS-Collect 的本质是：

```
graphFold : Graph → EdgeLabel → Direction → Set<Node> → (Node → 'State → 'State) → 'State → 'State
```

这就是图上的 **catamorphism**（fold）。你的 8 个 BFS 变体全部是这个的特化：

| BFS 变体 | `'State` 类型 | fold 函数 |
|----------|-------------|-----------|
| collectObjectWrites | `Dict<string, ResizeArray<string>>` | addWrite |
| buildCallOrder | `Dict<string, int>` | assign index |
| getEpoEventSelfReads | `string list` | collect Self reads |
| analyzeReachableFiles | `Dict<string, ReachReason>` | assign reason + chain |

**Select.Closure 已经实现了 `graphFold` 的特例（`'State = Set<string>`）**——它是"只收集 visited 集合"的退化 fold。但你真正需要的是带 accumulator 的 fold。

### 3.3 Resolve-Entry-Metadata = Graph Decoration (cofree comonad)

给 entry 附加 (owner, eventName) 的模式，本质上是：

```
decorate : Graph → Node → DecoratedNode
    where DecoratedNode = { Entry: CodeEntryIR; Owner: string option; EventName: string option }
```

这是一个 **cofree comonad** 的 `extract: W a → a` 操作——从"图中的位置"提取"局部上下文"。你重复写 6 次是因为缺少 `Graph.entryContext` 这个抽象。

### 3.4 Per-Object-Event-Walk = Kleisli composition over Maybe

```fsharp
graph.ObjectEntries.TryFind objName     // Option<ObjectCodeMap>
  |> Option.bind (fun cm -> ...)        // Option<EventEntry>
  |> Option.bind (fun ev ->             // Option<CodeEntryIR>
      graph.Entries.TryFind ev.CodeEntryName)
```

这是 Option monad 中的 **Kleisli composition** `(>=>)`，每一步都可能失败。

---

## 4. 具体提案：三层提升

### Layer 0: Graph Toolkit（纯工具函数，0 范畴论）

最低门槛——只需把重复的模式提取到 Graph 模块：

```fsharp
module Graph =
    // 已有
    let neighbors ...
    let ancestorChain ...
    let resolveCallee ...

    // ── 新增 ──

    /// 解析 entry 的完整上下文 (owner, eventName)
    let entryContext (g: Graph) (entryName: string) =
        let owner = g.EntryOwner.TryFind entryName
        let eventName =
            owner |> Option.bind (fun obj ->
                g.ObjectEntries.TryFind obj
                |> Option.bind (fun cm ->
                    cm.Events |> List.tryFind (fun ev -> ev.CodeEntryName = entryName))
                |> Option.map (fun ev -> ev.EventName))
        owner, eventName

    /// 遍历 object 的所有 event entries
    let objectEventEntries (g: Graph) (objName: string) : (EventEntry * CodeEntryIR) list =
        match g.ObjectEntries.TryFind objName with
        | None -> []
        | Some cm ->
            cm.Events |> List.choose (fun ev ->
                g.Entries.TryFind ev.CodeEntryName
                |> Option.map (fun ce -> ev, ce))

    /// BFS-fold: 从 seeds 出发沿 edge 遍历，对每个访问节点 fold accumulator
    let bfsFold
        (label: EdgeLabel) (dir: Direction)
        (seeds: string seq)
        (folder: string -> CodeEntryIR option -> 'State -> 'State)
        (initial: 'State)
        (g: Graph)
        : 'State =
        let visited = HashSet<string>()
        let queue = Queue<string>()
        for seed in seeds do
            if visited.Add(seed) then queue.Enqueue(seed)
        let mutable state = initial
        while queue.Count > 0 do
            let cur = queue.Dequeue()
            state <- folder cur (g.Entries.TryFind cur) state
            for next in neighbors label dir cur g do
                if visited.Add(next) then queue.Enqueue(next)
        state

    /// BFS-collect: bfsFold 的特化，收集列表
    let bfsCollect
        (label: EdgeLabel) (dir: Direction)
        (seeds: string seq)
        (collector: string -> CodeEntryIR -> 'a list)
        (g: Graph)
        : 'a list =
        bfsFold label dir seeds
            (fun _name ceOpt acc ->
                match ceOpt with
                | Some ce -> collector _name ce @ acc
                | None -> acc)
            [] g
        |> List.rev
```

**影响估算**：

| 新原语 | 消除的代码行 | 受影响文件 |
|--------|------------|-----------|
| `entryContext` | ~36 (6×6) | AccessView, Query, QueryDiff, QueryEvents, Server |
| `objectEventEntries` | ~24 (4×6) | QueryHybrid (×3), QueryEvents |
| `bfsFold` | ~80 (8×10) | QueryHybrid (×4), Query (×3), QueryDiff |
| **合计** | **~140** | |

### Layer 1: Select 代数扩展（闭代数 → 开代数）

当前问题：**Select 只能返回 `Set<string>`**。大量代码需要"选中节点集 + 对每个节点执行计算"，这正是 Select 无法表达的部分。

提案：扩展 Select 的 eval 为**带 decoration 的遍历**：

```fsharp
/// 带 accumulator 的 Select 求值
let evalFold (g: Graph) (s: Select) (folder: string -> 'S -> 'S) (init: 'S) : Set<string> * 'S =
    // 遍历过程中，每个新加入 visited 的节点都会 fold 入 state
    ...
```

现在 `Select.reachableScope` 就可以在遍历同时收集 ReachReason：

```fsharp
// 之前 (analyzeReachableFiles 40+ 行手动 BFS)
let reachable = Select.eval graph (Select.reachableScope target)
// ... 然后再手动 BFS 一遍收集 ReachReason

// 之后
let reachable, reasons =
    Select.evalFold graph (Select.reachableScope target)
        (fun node state -> Map.add node (classifyReason node) state)
        Map.empty
```

但这仍然有局限——只适合"节点本身的属性"而不是"沿路径的属性"。

### Layer 2: Graph Traversal Algebra（真正的范畴抽象）

最终形态是区分两个代数层：

```
SELECT  : Graph → Expr → Set<Node>          (你已有)
TRAVERSE: Graph → Path → (Node → 'a) → 'F<'a>   (缺失)
```

其中 `'F` 是一个 Functor——可以是 List、Map、Tree 等。

```fsharp
/// 图遍历=路径代数 × 节点函子
type Traversal<'a> =
    | Lookup  of node: string * view: (CodeEntryIR -> 'a)
    | Walk    of edge: EdgeLabel * dir: Direction * seeds: Select * visit: (string -> CodeEntryIR -> 'a)
    | Fold    of edge: EdgeLabel * dir: Direction * seeds: Select * folder: (string -> CodeEntryIR -> 'a -> 'a) * init: 'a
    | Bind    of Traversal<'b> * ('b -> Traversal<'a>)   // monadic bind
```

这让你可以组合遍历：

```fsharp
// collectObjectWrites 变成声明式的：
let collectWrites objName =
    Traversal.Walk(Owner, Fwd, From objName, fun entryName ce ->
        ce.VarAccesses |> List.filter (fun va -> va.IsWrite && va.Kind = Self))
    |> Traversal.bind (fun selfWrites ->
        Traversal.Fold(Call, Fwd, ..., fun name ce acc -> ..., Map.empty))
```

**但是**——这是一个研究级的设计，复杂度很高，且 F# 不天然支持 higher-kinded types。对你的代码库来说，**Layer 0 就已经够用了**。

---

## 5. 为什么 Select 没有节省更多代码

| 原因 | 解释 |
|------|------|
| **Select 是 point-free 的集合代数** | 它回答"哪些节点"，但不回答"这些节点的什么属性" |
| **真正的工作在 Compute 层** | 但 Compute 目前只有一个函数 (`collectScopedAccesses`，65 行) |
| **BFS 的 fold 语义没有被 Select 捕获** | Select.Closure 是 `BFS → Set`，但你需要 `BFS → Map/List/Tree` |
| **节点的属性查询是 imperative 的** | `graph.Entries.TryFind` → 检查 VarAccesses → 过滤 → 收集 — 这个链条没有抽象 |

Select 做了正确的事情（声明式描述集合），但它只覆盖了查询流水线的第一步。**代码的 80% 时间花在"拿到节点之后做什么"上**，而这部分是纯 imperative 的。

---

## 6. 推荐行动路径

| 步骤 | 内容 | 预期收益 |
|------|------|---------|
| **Step 0** | 实现 `Graph.entryContext` | 消除 6 处样板 (~36 行) |
| **Step 1** | 实现 `Graph.objectEventEntries` | 消除 4 处样板 (~24 行) |
| **Step 2** | 实现 `Graph.bfsFold` / `bfsCollect` | 消除 8 处 BFS 样板 (~80 行) |
| **Step 3** | 评估：用 bfsFold 重写最大的 3 个函数 | 验证表达力是否充分 |
| **Step 4** | 如果 Step 3 不够，再考虑 Layer 1/2 | 但极有可能 Layer 0 已足够 |

**行动原则**："先让重复消失，再看是否需要更深的抽象。" 范畴论的价值不在于引入高阶类型，而在于**识别重复模式并给它命名**。`bfsFold` 就是你的 graph catamorphism，`entryContext` 就是你的 cofree extract。不需要用范畴论术语——只需要提取函数。

---

## 7. 字符串→类型提升：隐藏的 bloat 源

### 7.1 发现：字符串计算散布 6 个文件

代码库中大量 "计算" 实际是字符串拼接/拆解：

| 模式 | 出现次数 | 示例 |
|------|---------|------|
| **qualifyField** | 12 处 | `field + "[\"" + key + "\"]"` → 后续用 `.StartsWith(field + "[\"")` 反向解析 |
| **isBuiltinVar** | 4 处 | `field.IndexOf('.') → 截断 → Set.Contains` |
| **fmtEntry / eventSuffix / extractObjName** | ~15 处 | `"gml_Object_".Length → Split('_') → 启发式分割` |
| **resolveCallee** | 2 处 (Analysis + Graph) | `gml_GlobalScript_ / gml_Script_ / bare` 前缀试探 |
| **EventAlgebra.matchCandidates** | 3 处 | `eventName.Split('_') → 数字匹配 → ev_user 别名` |
| **eventOrder** | 1 处 | `eventName.Split('_').[0]` 获取事件类型名 |

### 7.2 问题本质：缺少 Domain Types

这些字符串计算是 **同一信息的反复编码/解码**：

```
        Extract 输出               Query 层使用
        ──────────                ──────────────
CodeEntryIR.Name                  fmtEntry: 拆出 object + event
  "gml_Object_o_inv_slot_Create_0"  extractObjName: 拆出 "o_inv_slot"
                                  eventSuffix: 拆出 "Create_0"

VarAccess.Field + DsMapKey        qualifyField: 拼成 "field[\"key\"]"
  ("data", Some "Duration")       StartsWith: 拆出 handleField 前缀
                                  isBuiltinVar: 拆出 base field

EventEntry.EventName              eventOrder: Split → 取类型名
  "Other_10"                      matchCandidates: Split → 生成匹配对
                                  isEventUser: Split → 范围检查
```

**每次拆解都是一个 partial function，可能失败但没有类型保护**。

### 7.3 提升方案：引入三个 Domain Types

```fsharp
/// 1. 结构化的 code entry 标识
type EntryId = {
    Raw: string                    // "gml_Object_o_inv_slot_Create_0"
    ObjectName: string option      // Some "o_inv_slot"
    EventSuffix: string option     // Some "Create_0"
    ScriptBaseName: string option  // None (or Some "scr_foo" for scripts)
}

/// 2. 结构化的字段引用（替代 qualifyField 字符串拼接）
type QualifiedField =
    | Plain of field: string
    | Keyed of field: string * key: string
    | Wildcard of field: string               // field["*"]

/// 3. 结构化的事件标识（替代 string Split 解析）
type EventId = {
    TypeName: string        // "Other"
    TypeIndex: int          // 7
    Subtype: uint32         // 10
    DisplayName: string     // "Other_10"
}
```

**影响**：

| 改造 | 消除的代码行 | 额外收益 |
|------|------------|---------|
| `EntryId` 替代 fmtEntry/extractObjName/eventSuffix | ~50 行 | 消除 3 处 Split 启发式 |
| `QualifiedField` 替代 qualifyField + StartsWith | ~40 行 | 消除 6 处 string 反向解析 |
| `EventId` 替代 matchCandidates + isEventUser | ~30 行 | 消除 EventAlgebra 的 Split 分支 |
| `resolveCallee` 统一（删除 Analysis.fs 的副本）| ~8 行 | 消除重复 |
| **合计** | **~130 行** | **消除 ~18 处字符串 partial function** |

### 7.4 最大的 payoff：QualifiedField

`qualifyField` 的字符串结果在下游被 *反向解析*——这是典型的 stringly-typed 反模式：

```fsharp
// 当前：12 处拼接 + 6 处反向解析
let qf = qualifyField va.Field va.DsMapKey              // "data[\"Duration\"]"
// ...很多代码后...
if qf.StartsWith(handleField + "[\"") && qf <> handleField + "[\"*\"]"  // WTF

// 提升后：类型直接匹配
let qf = QualifiedField.from va.Field va.DsMapKey       // Keyed("data", "Duration")
// ...
match qf with Keyed(f, k) when f = handleField -> ...   // 清晰
```

---

## 8. 格式化范式：从 ad-hoc StringBuilder 到 Document Algebra

### 8.1 当前状况的量化

- **20 个格式化函数**（跨 6 个文件）
- **23 处 `StringBuilder()` 实例化**
- **59 处 `let ln` / `let blank` 样板绑定**
- **13 个 `*Result` 类型**——每个查询一个专用输出信封
- 每个格式化函数都是 `Result → string` 的 ad-hoc 实现

### 8.2 问题本质：格式化 = Result → Doc → string，但我们缺了 Doc 层

当前管线：

```
analyze : Graph → AnalyzeResult     (类型各异)
format  : AnalyzeResult → string    (ad-hoc StringBuilder)
```

应有管线：

```
analyze : Graph → AnalyzeResult
render  : AnalyzeResult → Doc       (结构化中间表示)
emit    : Doc → string              (单一的 Doc→string，可复用)
```

### 8.3 轻量方案：Section / Block Document Algebra

不需要完整的 Wadler-Lindig pretty-printer。你的输出结构高度规律——都是 section + item list：

```fsharp
/// 结构化文档片段
type Doc =
    | Title of string                        // ═══ title ═══
    | Section of header: string * Doc list   // ── header ──\n items
    | Item of string                         // •  text
    | SubItem of string                      //   •  text
    | Meta of string                         // key: value
    | Table of headers: string list * rows: string list list
    | Blank                                  // 空行
    | Group of Doc list                      // 纯组合

/// 渲染引擎
module Doc =
    let rec emit (isMd: bool) (doc: Doc) : string = ...
```

这让 20 个格式化函数变成 20 个 `Result → Doc` 的纯数据转换，**共享一个 `Doc.emit`**：

```fsharp
// 之前 (formatCallers, 44 行)
let formatCallers (result: CallersResult) : string =
    let sb = StringBuilder()
    let ln s = sb.AppendLine(s) |> ignore
    let blank () = sb.AppendLine("") |> ignore
    ln (Fmt.fmtH1 $"Callers of {result.Target}")
    blank ()
    if not result.Found then
        ln (Fmt.fmtItem "Entry not found.")
    else
        ln (Fmt.fmtH2 "Direct callers")
        for c in result.DirectCallers do
            ln (Fmt.fmtItem (fmtEntryCtx c.CodeEntry c.OwnerObject c.EventName))
        // ...
    sb.ToString()

// 之后 (docCallers, ~20 行)
let docCallers (result: CallersResult) : Doc =
    Group [
        Title $"Callers of {result.Target}"
        if not result.Found then
            Item "Entry not found."
        else
            Section("Direct callers",
                result.DirectCallers |> List.map (fun c ->
                    Item (fmtEntryCtx c.CodeEntry c.OwnerObject c.EventName)))
            Section("Transitive callers",
                result.TransitiveCallers |> List.map (fun c ->
                    Item (fmtEntryCtx c.CodeEntry c.OwnerObject c.EventName)))
    ]
```

**影响估算**：

| 改造 | 行数变化 |
|------|---------|
| 引入 Doc 类型 + emit 实现 | +50 行 |
| 20 个格式化函数从 StringBuilder → Doc | -200~250 行 |
| 消除 23 处 sb/ln/blank 样板 | 已计入上行 |
| 消除 `Fmt.isMd` 全局 mutable | 附带 |
| **净减** | **~150–200 行** |

额外收益：
- **可测试性**：`Doc` 是纯数据，可以直接做 structural equality 测试
- **多格式输出**：`Doc → markdown`、`Doc → html`、`Doc → json` 只需各加一个 emit
- **`Fmt.isMd` 全局 mutable 消失**：渲染格式变成 `emit` 的参数

### 8.4 进阶考虑：Tabular Document

很多格式化函数实质上在输出表格。如果 `Doc` 原生支持 `Table`，则 `formatFieldSummary` 等重复的对齐/sprintf 逻辑直接消失.

---

## 9. SQL 启示：从 SELECT × COMPUTE 到 SELECT-PROJECT-AGGREGATE

### 9.1 当前架构与 SQL 的对齐

| SQL | 我们的架构 | 覆盖程度 |
|-----|-----------|---------|
| **FROM** | `Graph`（事实库）| ✅ 完整 |
| **WHERE** | `Select` 代数 | ✅ 完整 |
| **SELECT** (projection) | 不存在 | ❌ 缺失 |
| **GROUP BY + aggregation** | ad-hoc 代码 | ❌ 缺失 |
| **JOIN** | ad-hoc `Map.tryFind` | ❌ 缺失 |
| **ORDER BY** | ad-hoc `List.sortBy` | ⚪ 低优先 |

### 9.2 缺失的两个代数操作

#### 9.2.1 Project: 节点 → 属性投影

SQL 的 `SELECT columns` 对应我们需要的"从节点提取特定属性"：

```fsharp
/// 投影：从 graph 节点提取属性
type Project<'a> =
    | EntryAccesses                              // ce.VarAccesses
    | EntryField of (VarAccess -> 'a)            // va → 投影值
    | EntryMeta                                  // (owner, eventName) 元组
    | ObjectEvents                               // object → events list

/// 组合：Select 选节点，Project 提属性
let query (g: Graph) (sel: Select) (proj: Project<'a>) : 'a list =
    let nodes = eval g sel
    nodes |> Set.toList |> List.collect (project g proj)
```

当前的 80 处 `graph.Entries.TryFind → ce.VarAccesses → List.filter` 全是缺少 Project 的后果。

#### 9.2.2 Aggregate: 分组聚合

SQL 的 `GROUP BY field COUNT(*)` 对应我们 formatters 里大量的 groupBy + count：

```fsharp
// 当前 (出现 4+ 次)
let byField = refs |> List.groupBy (fun r -> r.Field) |> Map.ofList
let intR = byField |> Map.tryFind name |> Option.defaultValue [] |> List.filter (fun r -> not r.IsWrite) |> List.length
let intW = ... // 同上但 r.IsWrite

// 用聚合原语
type Agg<'a, 'b> =
    | Count
    | CountWhere of ('a -> bool)
    | Collect
    | Distinct of ('a -> 'b)

let groupAgg (key: 'a -> 'k) (agg: Agg<'a, 'r>) (xs: 'a list) : Map<'k, 'r> = ...
```

### 9.3 SQL 范式下的查询重写示例

```fsharp
// 当前 createChainScripts (Query.fs line 85-100, 16 行 ad-hoc BFS)
let createChainScripts =
    let scripts = HashSet<string>()
    let bfs = Queue<string>()
    for objName in fieldAncestorSet do
        match graph.ObjectEntries.TryFind objName with
        | Some cm ->
            for ev in cm.Events do
                if ev.EventName.StartsWith("Create") || ev.EventName.StartsWith("PreCreate") then
                    if scripts.Add(ev.CodeEntryName) then bfs.Enqueue(ev.CodeEntryName)
        | None -> ()
    while bfs.Count > 0 do
        let current = bfs.Dequeue()
        for callee in Graph.neighbors Call Fwd current graph do
            if scripts.Add(callee) then bfs.Enqueue(callee)
    scripts

// SQL 等价思维
// SELECT CLOSURE(Call, Fwd)
// FROM entries
// WHERE owner IN ancestorSet AND eventName LIKE 'Create%' OR 'PreCreate%'

// 用扩展 Select 表达（注意：这需要 Select 能引用节点属性）
let createEntries =
    From (ancestorSet)                                    // seed = ancestor objects
    |> Neighbors(Fwd, Owner)                              // → their entries
    |> Filter(fun entry -> isCreateEvent entry.EventName) // WHERE (新!)
    |> Closure(Fwd, Call)                                  // transitive call tree
```

### 9.4 关键洞见：Filter 是缺失的纽带

Select 代数只能按**图的拓扑结构**选节点。但真实查询需要按**节点属性**过滤——这正是 SQL WHERE 子句做的事。

当前的 `Select` 类型缺少 `Filter`：

```fsharp
type Select =
    | From of string
    | Neighbors of Select * Direction * EdgeLabel
    | Closure of Select * Direction * EdgeLabel
    | Meet | Join | Diff
    // ❌ 缺少: | Filter of Select * (string -> Graph -> bool)
```

如果加上 `Filter`，Select 就变成完整的关系代数，80 处 ad-hoc 的 `graph.Entries.TryFind` + 属性检查可以被 **声明式地表达**：

```fsharp
type Select =
    // ... 已有的 ...
    /// 按节点属性过滤选中集合（谓词接收节点 ID + Graph）
    | Filter of inner: Select * pred: (string -> Graph -> bool)

// 搭配 eval 扩展
| Filter(inner, pred) ->
    eval g inner |> Set.filter (fun n -> pred n g)
```

但 **Filter 的谓词是 `string → Graph → bool`**——它需要访问 Graph 来查节点属性。这就是为什么你说"在 graph 这个 ad-hoc 结构上不知道怎么表达"——**Select 的节点类型是 untyped `string`**，谓词无法知道节点是 entry 还是 object。

### 9.5 更激进的方案：Typed Graph（Node = DU）

```fsharp
type Node =
    | EntryNode of CodeEntryIR
    | ObjectNode of ObjectInfo
    | EventKey of string              // "7:10" for EP edges

type TypedGraph = {
    Nodes: Map<string, Node>
    Edges: Map<EdgeLabel, Adjacency>
}
```

这样 Filter 的谓词就是类型安全的：

```fsharp
| Filter(inner, pred) ->
    eval g inner |> Set.filter (fun id ->
        match g.Nodes.[id] with
        | EntryNode ce -> pred ce
        | _ -> false)
```

---

## 10. 总体 ROI 估算

| 层 | 改造 | 消除行数 | 新增行数 | 净减 | 难度 |
|----|------|---------|---------|------|------|
| **Graph toolkit** | entryContext + objectEventEntries + bfsFold | — | +30 | **-140** | 低 |
| **Domain types** | QualifiedField + EntryId + EventId | — | +40 | **-130** | 中 |
| **Doc algebra** | Doc 类型 + emit + 重写 20 个格式化函数 | — | +50 | **-150~200** | 中 |
| **Select + Filter** | Filter case + eval 扩展 + 查询重写 | — | +20 | **-100~150** | 中高 |
| **合计** | | | +140 | **-520~620** | |

**从 7,366 行降至 ~6,800 行（约 8%），同时消除 ~18 处字符串 partial function 和 ~23 处 StringBuilder 样板。**

如果进一步做 Typed Graph（Node = DU），可以再消除 ~80 处 `graph.Entries.TryFind`/`graph.ObjectEntries.TryFind` 的 Option 处理，但这是侵入性最大的改造。

---

## 11. 推荐路径（按 risk-adjusted ROI 排序）

| 优先级 | 步骤 | 行数收益 | 风险 |
|--------|------|---------|------|
| **P0** | `Graph.bfsFold` + `entryContext` + `objectEventEntries` | -140 | 极低（纯加新函数） |
| **P1** | `QualifiedField` 类型替代 qualifyField 字符串 | -40 | 低（grep-safe 重命名） |
| **P1** | `Doc` 类型 + 重写 formatCallers/formatEffectiveEvents 作为试点 | -30 | 低（两个最简单的格式化函数）|
| **P2** | 扩展 `Doc` 到全部 20 个格式化函数 | -120~170 | 中（批量重写） |
| **P2** | `EntryId` + `EventId` 类型 | -90 | 中（需改 Extract 输出） |
| **P3** | `Select.Filter` + 部分查询重写 | -100~150 | 中高（改代数核心） |
| **P4** | Typed Graph (Node = DU) | -80+ | 高（全局重构） |
