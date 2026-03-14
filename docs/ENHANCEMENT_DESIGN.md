# gml_analyzer Enhancement Design — Hybrid Analysis Support

> v2 — 结合对代码架构的深入分析修订

## 架构备忘

深读代码后确认的关键架构事实，影响所有增强方案的设计选择：

### 运行时拥有完整 AST

`ServerData` 在内存中保持：
- `AstCache: Dictionary<string, IStatementNode>` — **所有代码入口的反编译 AST**
- `Resolver: AssetResolver` — `printExpr(res, ast)` 可随时将任意 AST 节点转为人可读字符串
- `GlobalCtx` + `DecompSettings` + `CodeByName` — 完整反编译基础设施

但 `dispatch()` 目前接收 `_serverData` （下划线前缀 = 未使用），只用 `ctx: AnalysisContext`。
**所有 AST-in-memory 能力尚未在查询层暴露。**

→ 本次增强应把 `ServerData` 传入查询函数（或将 AstCache/Resolver 添加到 AnalysisContext），
  使查询可以在需要时对 AST 做 on-demand walk，而不是强制在 Extract 阶段捕获一切。

### ConditionContext 已捕获 if 条件

`VarAccess.ConditionContext` 记录了包围每个变量访问的最内层 if 条件字符串。
例如在 `if (object_index == o_inv_slot) { ... }` 内部的 VarAccess 会有
`ConditionContext = Some "(object_index == o_inv_slot)"`。

→ E1 (object_index 检测) 不需要在 Extract 阶段加新 pattern，
  **可以直接在查询层用正则扫描已有的 ConditionContext 字符串**。

### AncestorChecks 仅捕获 object_is_ancestor

`CodeEntryIR.AncestorChecks` 只记录 `object_is_ancestor(_, parent)` 的 parent 参数。
`object_index == CONSTANT` 这种精确匹配不在此列。

### CallGraph 是正向的 caller → callee list

`AnalysisContext.CallGraph: Map<string, string list>` 和 `BareCallGraph` 可以做 BFS 拓扑排序，
这对 E2 (字段冲突) 推导调用顺序至关重要。

### collectObjectWriteDetails 已存在

`QueryHybrid.collectObjectWriteDetails` 对一个对象的所有事件做 BFS 收集 Self 写入，
返回 `WriteDetail list`（含 QualifiedField, EventName, WrittenExpr, CodeEntryName, ViaScript, ConditionContext, SourceLine）。
**E2 和 E4 可以直接复用这个函数。**

### ShadowedWriteEntry 已存在

`QueryDiff.ShadowedWriteEntry` 比较 EXT 事件中父子对同一字段的写入表达式 (含 AST 比较)。
**E4 可以直接复用 ShadowedWrites 的计算结果。**

### EuNode + EPByTypeSubtype 已有触发链数据

`EuNode.Callers` 记录了每个 event_user 的所有调用者 (含代码入口、事件名、调用表达式)。
`EPByTypeSubtype` 索引可以快速查找 `event_perform(type, subtype)` 的所有调用站点。
**E5 基本只需要改格式输出。**

---

## 动机

在盲推实验中，agent 需要从 analyzer 报告 + 反编译源码推导混合物品框架。
以下是 agent 最耗时且最容易出错的信息获取环节，本文档设计增强方案来消除这些瓶颈。

---

## E1: object_index 精确匹配检测 (P0)

### 问题

Other_13 中的 `if (object_index == o_inv_slot)` 是硬编码精确匹配，不是继承安全的。
子对象的 `object_index` 不等于 `o_inv_slot`，所以子对象永远走不到武器 hover 分支。
Agent 必须逐行读 GML 源码才能发现此问题，analyzer 的报告中没有任何信息指出这一点。

### 方案（修订：纯查询层实现，不改 Extract）

关键洞察：**VarAccess.ConditionContext 已经捕获了条件字符串。**
`if (object_index == o_inv_slot)` 内部的所有 VarAccess 都有
`ConditionContext = Some "(object_index == o_inv_slot)"`。

因此 E1 可以**完全在查询层实现**，无需改 Extract.fs 或 CodeEntryIR：

**方案 A — ConditionContext 正则扫描（推荐）**

```fsharp
/// 从已有 ConditionContext 中提取 object_index dispatch 模式
let findIdentityDispatches (ctx: AnalysisContext) (targetObj: string) =
    let scope = buildTargetScope ctx targetObj
    let pattern = System.Text.RegularExpressions.Regex(
        @"object_index\s*==\s*(\w+)|(\w+)\s*==\s*object_index")

    scope.Reachable
    |> Map.toSeq
    |> Seq.collect (fun (entryName, _) ->
        match ctx.EntryIndex.TryFind entryName with
        | None -> Seq.empty
        | Some ce ->
            ce.VarAccesses
            |> Seq.choose (fun va ->
                va.ConditionContext |> Option.bind (fun cond ->
                    let m = pattern.Match(cond)
                    if m.Success then
                        let compared = if m.Groups.[1].Success then m.Groups.[1].Value
                                       else m.Groups.[2].Value
                        Some {| Entry = entryName; ComparedTo = compared
                                Line = va.SourceLine; Condition = cond |}
                    else None))
            |> Seq.distinctBy (fun r -> r.Entry, r.ComparedTo))
```

**方案 B — AST on-demand walk（更精确）**

利用 `ServerData.AstCache` 对可达关代码入口的 AST 做 on-demand walk：

```fsharp
/// AST 精确检测 — 在 IfNode.Condition 中查找 BinaryNode(==, VariableNode("object_index"), AssetReferenceNode)
let findIdentityDispatchesAST (serverData: ServerData) (ctx: AnalysisContext) (targetObj: string) =
    let scope = buildTargetScope ctx targetObj
    scope.Reachable
    |> Map.toSeq
    |> Seq.collect (fun (entryName, _) ->
        match serverData.AstCache.TryGetValue(entryName) with
        | false, _ -> Seq.empty
        | true, ast ->
            // Walk AST looking for IfNode where condition is
            // BinaryNode(==, VariableNode("object_index"), AssetReferenceNode(Object, ...))
            walkForIdentityChecks serverData.Resolver ast)
```

→ **推荐方案 A**：ConditionContext 已有数据，零额外 AST walk 成本。方案 B 仅在
  ConditionContext 覆盖不足时作为 fallback。

**Query 输出**: 在 `diff-objects` 的 Dispatch Diff 之后新增 section：

```
[IDENTITY DISPATCH] — 基于 object_index == 精确匹配的分支 (非继承安全)
  o_inv_slot :: Other_13 L39    if (object_index == o_inv_slot)     → ... ⚠ 子对象不匹配
  o_inv_slot :: Other_13 L45    if (object_index == o_inv_bottle)   → ...
```

**Server dispatch 变更**: 在 `diff-objects` 结果中追加 identity dispatch 信息。
需要把 `ServerData` 传入或将 ConditionContext 扫描逻辑加入 `analyzeDiffObjects`。

### 实现要点

- **不改 Extract.fs / CodeEntryIR / Analysis.fs** — 纯查询层
- 在 QueryDiff.fs 的 `analyzeDiffObjects` 中追加 identity dispatch 扫描
- 扫描范围：两个对象的 Reachable 代码入口的 VarAccess.ConditionContext
- 用正则匹配 `object_index == <name>` 模式
- 预估：~40 行 F#

### switch(object_index) 的处理

SwitchNode 的处理方式不同 — ConditionContext 只记录 if 条件，不记录 switch 表达式。
但 SwitchNode 的 case 也不产生 ConditionContext。

如果需要检测 `switch(object_index)` 模式，需要方案 B（AST walk）或在 Extract 阶段
为 switch 的 case body 添加 ConditionContext。

→ 当前实际代码中 `object_index` 的使用以 `if (object_index == X)` 为主。
  如果后续发现需要覆盖 switch 模式，再追加。

---

## E2: 字段冲突检测 (P1)

### 问题

混合物品的 Other_10 如果同时调用 scr_consum_atr 和 scr_weapon_generation，
两者都会写 type, Material, base_price 等字段。调用顺序决定最终值。
Agent 需要手动追踪每个脚本写了哪些字段来发现冲突。

### 方案（修订：复用 collectObjectWriteDetails）

新查询: `field-conflicts <object> [event]`

**核心数据已有**: `QueryHybrid.collectObjectWriteDetails` 返回每个事件的所有 Self 写入，
含 `CodeEntryName`（写入位于哪个脚本）和 `EventName`（属于哪个事件调用链）。

**实现思路**:
1. 调用 `collectObjectWriteDetails ctx objectName`
2. 按 EventName 分组
3. 在每个事件组内，按 QualifiedField 分组
4. 如果同一字段被 >= 2 个不同 CodeEntryName 写入，标记为冲突
5. 利用 `CallGraph` BFS 确定调用顺序，标出后调用者(winner)

```fsharp
type FieldConflict = {
    QualifiedField: string
    EventName: string
    Writers: {| Script: string; Expr: string option; Line: int; IsWinner: bool |} list
}

let analyzeFieldConflicts (ctx: AnalysisContext) (objName: string) (eventFilter: string option) =
    let details = collectObjectWriteDetails ctx objName
    let filtered =
        match eventFilter with
        | Some ev -> details |> Seq.filter (fun d -> d.EventName = ev) |> Seq.toList
        | None -> details |> Seq.toList

    filtered
    |> List.groupBy (fun d -> d.EventName, d.QualifiedField)
    |> List.choose (fun ((ev, qf), writes) ->
        let distinctScripts = writes |> List.map (fun w -> w.CodeEntryName) |> List.distinct
        if distinctScripts.Length >= 2 then
            // 用 CallGraph BFS 确定拓扑顺序，最后一个 = winner
            Some { QualifiedField = qf; EventName = ev; Writers = ... }
        else None)
```

**输出格式**:

```
[FIELD CONFLICTS] in o_inv_consum
  Event: Other_10
    type (2 writers, winner: scr_inventory_weapon_get_params)
      1. scr_consum_atr L42        := category + " " + subcategory
      2. scr_inventory_weapon_get_params L15  := ds_map_find_value(data, "Slot")  ← WINNER (later in call chain)

    Material (2 writers, winner: scr_inventory_weapon_get_params)
      1. scr_consum_atr L28        := consum_stat_data[idName]["Material"]
      2. scr_inventory_weapon_get_params L22  := weapon_stat_data["Material"]  ← WINNER
```

### 实现要点

- 复用 `collectObjectWriteDetails`（QueryHybrid.fs 已有）
- 新增拓扑排序逻辑：利用 CallGraph 做 BFS，得到事件内脚本的调用顺序
- 拓扑排序中后出现的写入是 winner
- Server.fs 新增 `field-conflicts <object> [event]` 命令
- 预估：~100 行 F#

---

## E3: 可达源码文件列表 (P1)

### 问题

Prompt 中手工列出了 ~18 个关键 GML 文件。这个列表完全可以从 analyzer 的 reachability 分析自动生成。

### 方案

新查询: `reachable-files <object1> [object2]`

**实现**:
1. 对每个对象调用 `buildTargetScope` / `findReachable`
2. 合并可达代码入口
3. 按 ReachReason 分层：Direct > ViaWith > ViaEPO > ViaCall
4. 输出代码入口名 + 行数 + 可达原因

**行数获取**: `VarAccess.SourceLine` 记录了每个访问的行号。
取每个代码入口的 `max(SourceLine)` 可近似该入口的总行数。
或者直接从 `ServerData.AstCache` 做一次 AST deep walk 取最大行号。

**输出格式**:

```
[REACHABLE FILES] from o_inv_slot, o_inv_consum

Priority 1 — Direct (owned events):
  o_inv_consum :: Create_0        ~36 lines   [EXT]
  o_inv_consum :: Other_10         ~7 lines   [OVR]
  o_inv_consum :: Other_24        ~90 lines   [DEF]
  o_inv_slot :: Other_13          ~95 lines   [DEF]
  ...

Priority 2 — Called scripts (via call chain from Direct events):
  scr_consum_use                  ~150 lines  ← Other_24
  scr_weapon_generation           ~160 lines  ← Other_10 (o_inv_slot)
  scr_inventory_weapon_get_params ~200 lines  ← scr_weapon_generation
  ...

Priority 3 — External actors (code referencing these objects via with/epo/ancestor-check):
  o_inv_weapon_slot :: Mouse_4     ~80 lines  object_is_ancestor(_, o_inv_consum)
  scr_is_buying                    ~40 lines  object_is_ancestor(_, o_inv_consum)
  ...
```

### 实现要点

- `buildTargetScope` 返回 `Reachable: Map<string, ReachReason>`，直接按 ReachReason 分层
- 行数：取每个 CodeEntryIR 的 VarAccesses 最大 SourceLine（零成本，不需 AST walk）
- 事件类型(DEF/EXT/OVR)：从 `analyzeEffectiveEvents` 获取
- 调用来源：从 ReverseCallGraph 追溯
- Server.fs 新增 `reachable-files <object> [object2]` 命令
- 预估：~80 行 F#

---

## E4: 假设性子对象事件模拟 (P2)

### 问题

盲推的核心工作是逐事件推导 "event_inherited() 会做什么"、"哪些字段需要恢复"。
这个推导过程高度机械化，可以自动完成。

### 方案（修订：组合已有分析结果）

新查询: `simulate-inherit <parent> [event]`

**已有组件**:
- `analyzeEffectiveEvents` → 事件继承层 (DEF / EXT / OVR)
- `collectObjectWriteDetails` → 每层的字段写入 (含表达式)
- `ShadowedWriteEntry` (QueryDiff) → EXT 事件中子覆盖父的字段

**新增逻辑**:
- 对 EXT 事件：模拟 event_inherited 链，逐层累加字段写入，标记被后层覆盖的字段
- 对 OVR 事件：标记父事件的所有行为（脚本调用、event_user 派发）为 LOST
- 合成 "需要恢复的字段" 列表

```fsharp
type InheritSimulation = {
    EventName: string
    Kind: EventLayerKind            // 从 effective-events 获取
    /// 继承链各层的写入
    Layers: SimLayer list
    /// 被子层覆盖的字段 (从 ShadowedWrites)
    ShadowedFields: ShadowedField list
    /// OVR 事件丢失的父行为
    LostBehaviors: LostBehavior list
    /// 建议恢复的字段
    RestoreAdvice: RestoreField list
}

type SimLayer = {
    ObjectName: string
    Kind: EventLayerKind
    Writes: WriteDetail list         // 复用 QueryHybrid 的 WriteDetail
    ScriptCalls: string list
    EventDispatches: string list     // event_user(N) → Other_X
}
```

**输出格式**:

```
[SIMULATE] o_inv_consum :: Create_0  [EXT — calls event_inherited]

  Layer 1: o_inv_slot :: Create_0  [DEF]
    136 field writes
    Calls: (none — all direct assignments)
    Dispatches: (none)

  Layer 2: o_inv_consum :: Create_0  [EXT]
    Shadows 4 fields from Layer 1:
      can_equip: true → false       (o_inv_slot L12 → o_inv_consum L28)
      is_weapon: true → false       (o_inv_slot L5  → o_inv_consum L16)
      type: "sword" → ""            (o_inv_slot L8  → o_inv_consum L13)
      charge: -4 → 1                (o_inv_slot L6  → o_inv_consum L6)
    New fields: 24 (delete_after_use=true, stack_limit=10, ...)
    Calls: scr_consum_atr? (none — direct assignments in Create_0)
    Dispatches: event_user(0) → Other_10

  ⚠ RESTORE ADVICE for child of o_inv_consum:
    can_equip  = true   (restore to o_inv_slot's value)
    is_weapon  = true   (restore to o_inv_slot's value)
    type       → set by scr_inventory_weapon_get_params (need Other_10 call)

─────────────────────────────────────────────────

[SIMULATE] o_inv_consum :: Other_10  [OVR — no event_inherited]

  ⚠ PARENT BEHAVIOR LOST:
    o_inv_slot :: Other_10 calls:
      scr_weapon_generation()   → sets 30+ equipment fields
      event_user(1)             → Other_11 (sprite sizing)

  o_inv_consum :: Other_10 replaces with:
    sprite_index = s_inv_cell
    matatype = "heal"
    slot = "heal"
    Dispatches: event_user(1) → Other_11

─────────────────────────────────────────────────

[SIMULATE] o_inv_consum :: Other_12  [OVR — empty event]

  ⚠ PARENT BEHAVIOR LOST:
    o_inv_slot :: Other_12 calls:
      scr_inventory_weapon_get_params()  → sets 45+ equipment fields
      event_user(1)                      → Other_11
```

### 实现要点

- 纯组合已有分析结果：`analyzeEffectiveEvents` + `collectObjectWriteDetails` + `ShadowedWrites`
- 对每个事件用 EffectiveEvent.Layers 确定继承类型
- EXT 事件：利用 ShadowedWriteEntry 列出覆盖字段
- OVR 事件：从父的 CodeEntryIR 获取 ScriptCalls + EventPerforms，标记为 LOST
- 空 OVR 事件：当子的 CodeEntryIR.VarAccesses.IsEmpty && ScriptCalls.IsEmpty 时标记为 empty override
- Server.fs 新增 `simulate-inherit <parent> [event]` 命令
- 预估：~180 行 F#

---

## E5: 事件触发链路图 (P2)

### 问题

Agent 需要知道 Other_24 是怎么被触发的（Mouse_4 → event_user(14)）。
EuNode 数据已经存在，但报告中的格式不够直观。

### 方案（修订：仅改格式输出）

EuNode.Callers 已经有完整数据。但当前 `formatEffectiveEvents` 的输出格式把
EU nodes 放在最后，且不包含 event_perform_object 的触发来源。

**增强点**:
1. 在 `formatEffectiveEvents` 输出末尾增加 **反转视图**：以被触发事件为 key
2. 除了 event_user → Other_N 之外，也包含 EPO 触发来源

```fsharp
// 数据已全部存在于 EffectiveEventsResult.EuNodes
// 只需要在 formatEffectiveEvents 末尾追加一个 section
let formatTriggerChains (result: EffectiveEventsResult) =
    // 已有 EuNode: { EventName; CodeEntryName; Callers: EuCaller list }
    // EuCaller: { CodeEntry; OwnerObject; EventName; CallExpr }
    // 反转: 以 EventName 为 key，列出所有 Callers
    ...
```

**输出格式**:

```
[TRIGGER CHAINS]
  Other_10  ← Create_0 :: event_user(0)
  Other_11  ← Other_10 :: event_user(1)
  Other_14  ← Mouse_4 :: event_user(4)     (= Other_24 的别名检查)
  Other_24  ← Mouse_4 :: event_user(14)
             ← Other_23 :: epo(o_inv_consum, ev_other, 24)
```

### 实现要点

- 在 `formatEffectiveEvents` 中追加 section，数据已全部在 `EuNodes` 中
- 可选：追加 EPOByTarget 数据（从 AnalysisContext 获取）
- 预估：~30 行 F#

---

## E6: 数据源溯源 (P3)

### 问题

Agent 需要弄清每个初始化脚本的数据来自哪个全局表。

### 方案（修订：利用 VarAccess(Global) + registries.json）

新查询: `data-sources <script|object>`

**已有数据**:
- `VarAccess` with `Kind = Global` — 全局变量读取
- `VarAccess` with `Kind = Self` + `IsWrite = true` — 字段写入
- `RegistryHints` — 人工标注的 accessor → backing store 映射
- `AncestorChecks` — 脚本中的 object_is_ancestor guard

**实现**:
1. 获取目标脚本的 CodeEntryIR
2. 从 VarAccesses 中提取 `Kind = Global` 的读取 → 数据来源
3. 从 VarAccesses 中提取 `Kind = Self, IsWrite = true` → 设置的字段
4. 从 AncestorChecks 提取 guard 条件
5. 如果 RegistryHints 中有匹配的 accessor，展开 backing store 信息

**输出格式**:

```
[DATA SOURCES] scr_consum_atr
  Reads global:
    global.consum_stat_data (via ds_map_find_value, key: idName)
  Sets fields (Self):
    name, Material, Weight, base_price, price, category, type, use_text, log_text
    is_purse, is_bottle_slot, fireproof, is_medicine, is_alcohol, metacategory
  Guard:
    object_is_ancestor(object_index, o_inv_consum)

[DATA SOURCES] scr_inventory_weapon_get_params
  Reads global:
    (indirect via scr_weapon_array_get_simple → global.weapon_stat_data)
  Sets fields (Self):
    idName, s_index, type, Tier, Material, Balance, base_price, slot, hands,
    DamageType, armor_type, fragment_*, ...
  Guard: none
```

### 实现要点

- 从 CodeEntryIR.VarAccesses 过滤 Kind=Global 的读取
- 从 CodeEntryIR.VarAccesses 过滤 Kind=Self, IsWrite=true 的写入
- BFS 展开调用链中的间接全局读取
- 匹配 RegistryHints 获取 backing store → key → field 映射
- Server.fs 新增 `data-sources <name>` 命令
- 预估：~90 行 F#

---

## 架构变更清单

### 需要传递 ServerData 到查询层

当前 `dispatch` 接收 `_serverData` 但不使用。以下增强需要 ServerData：
- E1 方案 B (AST on-demand walk) — 需要 AstCache
- E3 (行数估算可选 AST) — 可以用 VarAccess.SourceLine 替代

**推荐改法**:
1. 把 `Resolver: AssetResolver` 添加到 `AnalysisContext`（低侵入）
2. 把 `AstCache` 作为可选参数传入需要它的查询函数
3. 等 E1 方案 B 确实需要时再做

### 不需要改 Extract.fs 的增强

| 增强 | 理由 |
|------|------|
| E1 | ConditionContext 已捕获 `object_index ==` 条件 |
| E2 | collectObjectWriteDetails + CallGraph 已有 |
| E3 | buildTargetScope + Reachable 已有 |
| E4 | effective-events + ShadowedWrites + WriteDetails 已有 |
| E5 | EuNodes 已有 |
| E6 | VarAccess(Global) + RegistryHints 已有 |

**结论：所有 6 个增强都可以在纯查询层实现，不需要修改 Extract 阶段或 CodeEntryIR 类型。**

### 需要修改的文件

| 文件 | 变更 |
|------|------|
| `QueryDiff.fs` | E1: analyzeDiffObjects 追加 identity dispatch 扫描 + DiffObjectsResult 新字段 |
| `QueryHybrid.fs` | E2: `analyzeFieldConflicts`; E4: `analyzeSimulateInherit` |
| `QueryEvents.fs` | E5: `formatEffectiveEvents` 追加 trigger chains section |
| `Query.fs` | E3: `analyzeReachableFiles`; E6: `analyzeDataSources` |
| `Server.fs` | 新增命令路由: `field-conflicts`, `reachable-files`, `simulate-inherit`, `data-sources` |

---

## 实现优先级（修订）

| 阶段 | 增强 | 依赖 (全部已有) | 预估行数 |
|------|------|----------------|----------|
| Phase 1 | E1 identity dispatch | VarAccess.ConditionContext 正则 | ~40 |
| Phase 1 | E5 trigger chains | EuNodes 格式化 | ~30 |
| Phase 1 | E3 reachable files | buildTargetScope + Reachable | ~80 |
| Phase 2 | E2 field conflicts | collectObjectWriteDetails + CallGraph | ~100 |
| Phase 2 | E4 simulate-inherit | effective-events + ShadowedWrites + WriteDetails | ~180 |
| Phase 3 | E6 data sources | VarAccess(Global) + RegistryHints | ~90 |

总计约 520 行 F# 新增代码。全部为纯查询层变更，不修改 Extract/Analysis 层。

---

## 对盲推 Prompt 的影响

增强完成后，Prompt 可以简化为：

```diff
- 手工列出 18 个关键文件         → E3 reachable-files 自动生成
- "优先读 05_diff"               → E4 simulate-inherit 直接给出每个事件的继承/覆盖行为
- "看 Other_13 如何选择 hover"   → E1 identity dispatch 自动标出非继承安全分支
- "看 scr_consum_use 的 data map" → E6 data-sources 给出数据源映射
- 手工追踪脚本字段冲突            → E2 field-conflicts 自动检测
- 理解事件触发关系                → E5 trigger chains 直观展示
```

Agent 的工作从 "读 12 份报告 + 18 个源码文件" 缩减为 "读 ~15 份报告，精读 2-3 个源码文件确认"。

推导信心从 ~60% 高信心 + ~25% 中信心 → 预期提高到 ~80% 高信心 + ~15% 中信心。
原因：E1 消除最大的未知风险 (identity dispatch)，E2 消除字段冲突不确定性，
E4 自动化机械推导，减少人工追踪错误。

---

## 实现进度

| 增强 | 状态 | 实现文件 | 测试命令 |
|------|------|----------|----------|
| E1 identity dispatch | ✅ | QueryDiff.fs | `diff-objects o_inv_slot o_inv_consum` (已含) |
| E5 trigger chains | ✅ | QueryEvents.fs | `effective-events o_inv_slot` (已含) |
| E3 reachable files | ✅ | Query.fs | `reachable-files o_inv_slot o_inv_consum` |
| E2 field conflicts | ✅ | QueryHybrid.fs | `field-conflicts o_inv_consum` |
| E4 simulate-inherit | ✅ | QueryHybrid.fs | `simulate-inherit o_inv_consum` |
| E6 data sources | ✅ | Query.fs | `data-sources scr_consum_atr` |

### Checklist

- [x] Phase 1
  - [x] E1: 在 `analyzeDiffObjects` 结果中追加 identity dispatch 扫描
  - [x] E1: 在 `formatDiffObjects` 中追加 IDENTITY DISPATCH section
  - [x] E1: golden test baseline 更新 (diff_slot_consum.txt)
  - [x] E5: 在 `formatEffectiveEvents` 末尾追加 TRIGGER CHAINS section
  - [x] E5: golden test baseline 更新 (effective_events.txt)
  - [x] E3: 新增 `analyzeReachableFiles` + `formatReachableFiles`
  - [x] E3: Server.fs 注册 `reachable-files` 命令
  - [x] E3: golden test 新增 reachable-files 测试命令
- [x] Phase 2
  - [x] E2: 新增 `analyzeFieldConflicts` + `formatFieldConflicts`
  - [x] E2: Server.fs 注册 `field-conflicts` 命令
  - [x] E2: golden test 新增 field-conflicts 测试命令
  - [x] E4: 新增 `analyzeSimulateInherit` + `formatSimulateInherit`
  - [x] E4: Server.fs 注册 `simulate-inherit` 命令
  - [x] E4: golden test 新增 simulate-inherit 测试命令
- [x] Phase 3
  - [x] E6: 新增 `analyzeDataSources` + `formatDataSources`
  - [x] E6: Server.fs 注册 `data-sources` 命令
  - [x] E6: golden test 新增 data-sources 测试命令
- [x] Meta test
  - [x] BLIND_AGENT_PROMPT.md 修订为 meta test 版本
  - [ ] 验证 meta test 可以使用新查询命令
