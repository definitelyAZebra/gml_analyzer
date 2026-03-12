# gml_analyzer Server 模式实施计划

## 背景

常驻进程保持反编译 AST 存活，解锁 AST 级分析（ExprClassify、AstCompare）——
这是原始驱动力（HYBRID_ANALYSIS_REVIEW G13/G14），速度提升是附带收益。

**当前状态**: `server data.win` 启动 (~8s, 620 MB)，14 个 REPL 命令，毫秒级查询。

---

## 一、待完成的简化

> §1-8 原始分析见 git 历史。以下仅列**未完成项**及其当前状态。

| # | 简化 | 状态 | 归入 |
|---|------|------|------|
| 2 | 消除 Extract 双遍反编译 (FieldDecl 串行 + 并行 walkAST 合并为单次并行遍历) | ✅ | M1.5a |
| 3 | printExpr 从“必调”降为“按需” (8/11 处可删) | ⏳ | M1.5b |
| 4 | VarAccess 瘦身 (删 WrittenExpr/ReadContext/ConditionContext, 加 WrittenAst) | 🔲 | M1.5b |
| 5 | FieldDecl 提取变懒 (并行遍历中顺手调 extractFields) | ✅ | M1.5a |
| 7 | AssetResolver 推迟到按需查询时构建 | ⏳ | M1.5b |
| 8 | CodeIR 类型删除, 字段打散到 ServerData/AnalysisContext, 删 DataWinHash/ObjectIndex | ✅ | M1.5a |

已完成: ✅ §1 序列化层 (M3), ✅ §6 GML dump 按需化 (M3), ✅ §2+§5+§8 双遍反编译消除 + CodeIR 打散 (M1.5a)

---

## 二、原有实施 Phases (已归档)

原始 Phase 0-3 的详细设计见 git `cf83041`。
实际路径与原计划不同（M1 选择了 full walkAST 而非薄遍历），
导致 Phase 1/1.5/2 的设计文档已过时。当前以 Roadmap 为准。


## 三、现有分析的增强

活 AST 不只是"一样的功能更快"——它解锁了之前根本做不到或严重降级的分析。

### 1. WriteFidelity：字符串相等 → AST 同构比较

**当前问题**：`classifyFidelity` 用 `string option` 比较 WrittenExpr。

```
parent 写: field = 2 + 2     → WrittenExpr = "2 + 2"
child  写: field = 4         → WrittenExpr = "4"
→ 判定: ExprDiffers ❌ (其实语义等价)

parent 写: field = spr_hero  → WrittenExpr = "spr_hero"
child  写: field = spr_hero  → WrittenExpr = "spr_hero"
→ 判定: Match ✅ (碰巧字符串一样)
```

准确率约 60%。"via " 前缀的 normExpr strip 也是脆弱的字符串 hack。

**AST 增强**：直接比较 AST 节点结构。
- `Int32Node(4)` ≡ `Int32Node(4)` → Match
- `BinaryNode(+, Int32(2), Int32(2))` vs `Int32Node(4)` → 可检测为常量折叠等价
- `AssetReferenceNode(Sprite, 42)` ≡ `AssetReferenceNode(Sprite, 42)` → 精确 Match（不依赖名称解析）
- 消除 "via " 前缀 hack——直接比较 ds_map 操作的 AST 结构

### 2. Provenance：消除人工 Registry Hints

**当前问题**：`buildProvenance` 要解析 WrittenExpr 字符串来提取函数名和参数。用 string.IndexOf('(') + splitArgs 做字符串级别解析，然后查人工标注的 hints/registries.json。

```
WrittenExpr = "scr_item_get_asset(\"sword\", 3)"
→ tryExtractCallee → "scr_item_get_asset"
→ 查 RegistryHints → 找到 hint
→ splitArgs → ["\"sword\"", "3"]
→ template 替换 → 最终 provenance
```

整个过程是在**反解自己输出的字符串**——极其脆弱。

**AST 增强**：
- 直接从 AST 获取 `FunctionCallNode.FunctionName` + `Arguments` 列表
- 递归追踪参数流：`Arguments[0]` 是 StringNode? AssetReferenceNode? 另一个函数调用?
- **自动推断 registry pattern**：检测 "函数内部 ds_map_find_value(global.xxx, arg[0])" 模式，无需人工标注
- Registry hints 从 **必需** 降级为 **可选覆盖**

### 3. 表达式静态性分类（P11 核心）

**当前**：做不到——只有字符串。

**AST 增强**：递归分类每个赋值的 RHS：

| 分类 | AST 模式 | 示例 |
|------|----------|------|
| **Constant** | Int/Double/String/BooleanNode | `field = 42` |
| **Asset** | AssetReferenceNode | `field = spr_hero` |
| **ConstExpr** | 纯常量 + 运算 | `field = 2 + 2` |
| **DsLookup** | FunctionCallNode(ds_map_find_value, ...) | `field = ds_map_find_value(data, "key")` |
| **RegistryCall** | FunctionCallNode(scr_item_get*, ...) | `field = scr_item_get_asset(...)` |
| **Computed** | 包含 VariableNode 的表达式 | `field = other.hp * 0.5` |
| **SideEffect** | 包含 instance_create 等 | `field = instance_create_depth(...)` |

这对 hybrid-verify 至关重要：Constant/Asset/ConstExpr 的字段是安全可复制的，Computed/SideEffect 需要人工审查。

### 4. Noop Shadow 检测增强

**当前问题**：diff-objects 的 noop 检测用 `sanitizeStr parent = sanitizeStr child` 判断两个对象写同一字段的表达式是否相同。

失败场景：
- `"false"` vs `"0"` → 语义等价但字符串不等
- `"spr_hero"` vs `"Sprite[42]"` → 同一资产但名称解析不一致
- 多行表达式被 sanitizeStr 截断

**AST 增强**：AST 同构比较，加上语义等价规则：
- `BooleanNode(false)` ≡ `Int32Node(0)` → 等价
- `AssetReferenceNode(Sprite, 42)` ≡ `AssetReferenceNode(Sprite, 42)` → 不依赖名称

### 5. With-Block 解析：可追踪更多间接目标

**当前问题**：`with(local_var)` 或 `with(function_call())` 中，如果直接 pattern match 失败，就标记为 `UnresolvedExpr` 并存 printExpr 字符串。factoryHints 是人工维护的列表。

**AST 增强**：
- 直接遍历 `FunctionCallNode.Arguments` 追踪参数流
- 检测 `with(instance_create_depth(x, y, 0, o_something))` 的第 4 个参数
- 对 `with(local_var)`：AST 缓存中可回溯同一 scope 的赋值 → 在更多场景自动解析
- factoryHints 从 **必需** 降级为 **罕见 escape hatch**

### 6. Return Expression 分析：值集 → 结构分析

**当前**：`ReturnExprs: string list` — 只存 printExpr 输出。
**用途**：`ScriptReturnIndex` 在 provenance 中显示 "↪ returns: xxx"。

**AST 增强**：
- 从 AST 直接提取 ReturnNode.Value → 分类（Constant? Asset? Computed?）
- 多返回值路径分析：哪些分支返回什么类型
- 函数签名推断：`scr_get_item_type(id)` 的返回值是 asset? string? number?

### 7. Condition Context：从字符串到结构化条件

**当前**：`ConditionContext: string option` — 最内层 if 条件的 printExpr 字符串。外层条件丢失。

**AST 增强**：
- 保留到 IfNode 的 AST 引用（不是字符串）
- 支持条件链：`[if is_weapon] [if can_equip]`（所有嵌套层级）
- 条件归一化：`if (x)` ≡ `if (x == true)` ≡ `if (!(x == false))`
- 互斥条件检测：`if (is_weapon)` 和 `if (!is_weapon)` 分支的字段写入不会冲突

### 8. FieldDecl 默认值：类型级比较

**当前**：`FieldDecl.DefaultValue: string` — printExpr 输出。比较两个对象的 FieldDecl 差异用字符串比较。

**AST 增强**：
- 直接比较 AST 节点
- 检测语义等价：`false` ≡ `0`，`noone` ≡ `-4`
- 资产引用精确比较（ID 级别，不靠名称）

### 增强优先级

> **[审查]** AstQuery shim 可能是走弯路。更简单的做法：walkAST 中给 VarAccess
> 新增 `WrittenAst: IExpressionNode option` 字段，直接保留 AST 节点引用。
> 指针 8 字节，节点已在 AstCache 中，不增加实际内存。
> ExprClassify 和 AST 比较都变成对 `WrittenAst` 的直接操作，无需反向查找。

| # | 增强 | 影响范围 | 难度 | 依赖 |
|---|------|----------|------|------|
| 1 | 表达式静态性分类 | P11 核心 | 中 | Phase 2 |
| 2 | WriteFidelity AST 比较 | hybrid-verify 准确率 60%→95% | 中 | Phase 2 |
| 3 | Provenance 自动推断 | 消除 registry hints 维护负担 | 高 | Phase 2 |
| 4 | Noop shadow 增强 | diff-objects 准确率 | 低 | Phase 2 |
| 5 | With-block 间接解析 | 降低 factoryHints 依赖 | 中 | Phase 1 |
| 6 | Condition 结构化 | 条件互斥分析 | 高 | Phase 2 |
| 7 | Return 值集分析 | 函数签名推断 | 中 | Phase 2 |
| 8 | FieldDecl 类型比较 | diff 准确率 | 低 | Phase 2 |


## 四、利用活数据替代自建结构

保留活的 `UndertaleData` + `GlobalDecompileContext` 后，以下自建结构和功能可被原生 API 替代：

### 1. AssetResolver → IGameContext.GetAssetName (删除)

**当前**：自建 `AssetResolver` record（6 个 `int → string option` 函数），从 `data.GameObjects/Sprites/...` 手动构建。

**替代**：`IGameContext.GetAssetName(AssetType, int) → string?`——Underanalyzer 已有完全相同的功能。

```fsharp
// 当前 (Extract.fs:48-54, 915-925)
type private AssetResolver = {
    LookupObject:   int -> string option   // 自建
    LookupSprite:   int -> string option   // 自建
    LookupSound:    int -> string option   // 自建
    ...
}

// Server 模式
// 直接用 globalCtx.GetAssetName(AssetType.Object, id) 即可
// AssetResolver 整个类型 + 构建代码 (~20 行) 删除
```

### 2. printExpr → ASTPrinter.Print (替代)

**当前**：手写的 ~100 行 `printExpr` 函数，逐类型 pattern match，多处信息丢失：
- 没有括号（`a + b * c` 丢失优先级）
- `&&`/`||` 输出为 `&`/`|`（与位运算混淆）
- `%` 输出为 `mod`（不区分）
- 不支持 struct 字面量

**替代**：`node.Print(ASTPrinter(ctx))` + `printer.OutputString`——Underanalyzer 原生 Print 实现:
- ✅ 正确括号（`Group` 标志）
- ✅ `&&`/`||` vs `&`/`|` 区分（检查 Type1/Type2 是否 Boolean）
- ✅ `%` vs `div` 区分
- ✅ 所有节点类型完整支持

Server 模式下 `printExpr` 可直接删除（~100 行），按需调用 `ASTPrinter` 即可。

### 3. ObjectInfo → 直接查询 UndertaleData (简化)

**当前**：`ObjectInfo { Name; Index; Parent; Children }` —— 从 UndertaleData 提取后序列化到 JSON。

**Server 模式**：
- `Name` / `Index` / `Parent` → 直接从 `data.GameObjects[i]` 读取
- `Children` → 是自建的反向索引（UndertaleData 只有正向 ParentId）

**决策**：Children 反向索引仍然需要构建（Analysis.ancestorChain / descendants 高频使用），但不再需要 `ObjectInfo` 类型——直接用 `Dictionary<string, string list>` 存 children map。

### 4. ObjectCodeMap → 直接遍历 UndertaleGameObject.Events (可选)

**当前**：预构建 `ObjectCodeMap { ObjectName; Events: EventEntry list }` 列表。

**Server 模式**：可以从 `data.GameObjects` 直接查，但 `ObjectCodeMapIndex` 在 AnalysisContext 中被高频使用（event resolution、entry→object mapping），保留作为 **启动时构建的索引** 更合理。

**决策**：保留 ObjectCodeMap 作为启动时构建的缓存，但不再序列化。

### 5. objIndexToName → IGameContext.GetAssetName (可选)

**当前**：手建 `Dictionary<int, string>` 用于 `resolveAccess`。

**替代**：`globalCtx.GetAssetName(AssetType.Object, idx)`。

**决策**：两者等价，但 Dictionary 是 O(1) 而 GetAssetName 内部可能做额外查找。在性能关键的并行遍历中保留 Dictionary，但标注为"GetAssetName 的优化副本"。

### 6. 不被替代的自建结构（核心价值所在）

以下结构是 gml_analyzer 的独有分析能力，Underanalyzer/UTMT **没有**等价物：

| 结构 | 原因 |
|------|------|
| `VarAccess` | 实例变量读写追踪 + 上下文（UTMT 完全没有） |
| `WithBlock` + 5 种解析策略 | with() 目标静态解析（UTMT 不做） |
| `ScriptCall` + IsUserScript | 调用图 + 用户/内置区分（UTMT 不做） |
| `EventPerform` / `EventPerformObject` | 事件调度追踪（UTMT 不做） |
| `FieldDecl` + `inferType` | 字段声明提取 + 语义类型推断（UTMT 不做） |
| `AnalysisContext` 全部 16+ 索引 | 交叉引用分析（UTMT 不做） |
| `EventAlgebra.eventName()` | 事件类型/子类型 → 人类可读名称（UTMT 不提供） |
| `dsMutators` / `dsKeyedOps` / `dsTraversalOps` | DS 数据结构语义追踪（UTMT 不做） |
| `walkAST` | 语义感知的 AST 遍历（UTMT 只有 EnumerateChildren） |


## 五、不做

- ❌ 不序列化 AST 到磁盘（270 MB 内存完全可接受）
- ❌ 不做增量更新（data.win 只在游戏更新时变化，重启 server 即可）
- ❌ 不做 AST term rewriting / program slicing (HYBRID_ANALYSIS_REVIEW G14) — **当前阶段**
  — 当前处于 duct-tape 实现 → 形式化分析 的渐进路径上：
    已有手工实现作为 baseline，逐步引入自动化分析缩小 gap
  — M2 (ExprClassify + AstCompare) 是下一个形式化台阶
  — G14 是更远的台阶：当 M2 的分类/比较能力证明了 AST 操作的可行性后，
    term rewriting 和 program slicing 才有足够的基础设施支撑
  — 不列入当前 Roadmap，但属于长期方向


## Roadmap

### 已完成

| Milestone | Commit | 交付 |
|-----------|--------|------|
| **M0** | `6cebc4a` | Server 骨架 + AST 缓存，`server data.win` 启动 |
| **M1** | `2e03c27` | Full walkAST in serverInit，14 命令 output parity |
| **M3** | `bd07122` | 删 batch CLI + slim types (-1160 行)，server-only 入口 |
| **M1.5a** | | 消除双遍反编译 + CodeIR 删除，单次并行遍历 |

### M1.5a: 机械重构 (✅ 已完成)

- [x] **消除双遍反编译** (§一 #2)
  - 合并 extractFields 到并行 walkAST 循环，独立 try 块防止 walkAST 异常影响字段提取
  - 删除 FieldDecl 串行循环 + `Seq.find` O(n) 查找
  - ConcurrentDictionary + per-object lock 保证线程安全
  - CodeEntries 按 name 排序保证确定性输出
- [x] **CodeIR 类型打散** (§一 #8)
  - CodeIR 类型删除，4 个字段提升到 ServerData + AnalysisContext
  - 删除死字段 `DataWinHash`、`ObjectIndex`
  - `build` 接受 4 个独立参数，`ctx.IR.X` → `ctx.X`
- [x] 验证：golden test 12/12 通过，3 次连续运行稳定

### M1.5b: WrittenAst + AST 引用存储 (架构变更，阻塞 M2)

- [x] VarAccess 新增 `WrittenAst: IExpressionNode option`
- [x] VarAccess 新增 `ReadAst: IExpressionNode option`
- [x] VarAccess 新增 `ConditionAst: (IExpressionNode * bool) option`
- [x] walkAST 11 处 printExpr 调用同时存储 AST 节点引用
  - Accumulator.PatchLastWrite/PatchReads 同步设置 string + AST
  - conditionStack 同步维护 string 和 (node, negated) 两套栈
- [x] AssetResolver / printExpr 改为 public，Resolver 存入 ServerData
- [x] Analysis.resolveVarAccess: 从 AST ref 按需生成 string 的工具函数 (供 M2)
- [x] 验证：golden test 12/12 通过，3 次连续运行稳定
- [ ] printExpr 按需化 (移除 walkAST 中的 string 计算，改用 Analysis.resolveVarAccess)
  - 推迟原因：需先排查 data.win 版本变更引起的 baseline 差异
  - 基础设施已就绪 (resolveVarAccess + public printExpr + Resolver in ServerData)

### M2: AST 级分析增强 (第三节 + docs/HYBRID_ANALYSIS_REVIEW G13)

> **前提**: M1.5b 完成，VarAccess 已持有 `WrittenAst`。
> **约束**: 不创建 AstQuery.fs 反向查找，不重新引入 printExpr 全量预计算。

- [ ] `ExprClassify.fs`: 表达式静态性分类 (Constant/Asset/ConstExpr/DsLookup/RegistryCall/Computed/SideEffect)
- [ ] `AstCompare.fs`: AST 结构等价比较 (不含常量折叠/代数化简，留 M4)
  - `BooleanNode(false)` ≡ `Int32Node(0)`
  - `AssetReferenceNode` 按 (AssetType, Index) 比较
- [ ] WriteFidelity: classifyFidelity 改用 AST 比较 (§三 #1, 准确率 60%→95%)
- [ ] Noop shadow: diff-objects 改用 AST 比较 (§三 #4)
- [ ] With-block: instance_create 参数自动解析 (§三 #5)
- [ ] 验证：hybrid-verify Match 率提升

### M4: 高级增强 (可选，按需)
- [ ] Provenance 自动推断（消除 registry hints）(§三 #2)
- [ ] Condition 结构化（条件链 + 互斥检测）(§三 #7)
- [ ] Return 值集分析（函数签名推断）(§三 #6)
- [ ] FieldDecl AST 比较（语义等价默认值）(§三 #8)
- [ ] AstCompare 语义等价（常量折叠、代数化简）

---

## 六、审查笔记 (2026-03-12, updated 2026-03-13)

### 当前状态

- ✅ 常驻进程 + AST 缓存 → M2 的必要前提已就绪
- ✅ M1.5a 完成：CodeIR 删除，dual decompilation 消除
- ✅ M1.5b 完成：VarAccess 持有 WrittenAst/ReadAst/ConditionAst
- ✅ AssetResolver / printExpr 已 public，Resolver 存入 ServerData
- ✅ Analysis.resolveVarAccess 供 M2 按需解析使用
- ⚠️ serverInit 仍在 walkAST 中计算 string (printExpr on-demand 推迟)
- ❌ ServerData.AstCache / GlobalCtx / CodeByName / DecompSettings **未被任何查询使用**

### M1.5 拆分理由

M1.5a（机械重构）和 M1.5b（架构变更）无依赖关系，拆开后：
- M1.5a 可立即做，降低 CodeIR 概念负担
- M1.5b 是 M2 的真正前提，风险集中管理

### WrittenAst 设计决策

VarAccess 在 M1.5b 中新增三个 AST 引用字段：

```fsharp
type VarAccess = {
    ...
    WrittenAst: IExpressionNode option           // 赋值 RHS 的 AST 节点
    ReadAst: IExpressionNode option              // 读取上下文的 AST 节点
    ConditionAst: (IExpressionNode * bool) option // 条件 AST + 取反标志
}
```

AstQuery 反向查找是反模式（把信息丢掉再找回来），直接持有引用更简单。
当前同时保留 string 和 AST 字段（双写），M2 可直接使用 AST 进行分类/比较。

### 验证策略

每个 milestone 的 done 标准：
1. `dotnet build` 零 warning（TreatWarningsAsErrors）
2. server 模式 `ping` 返回
3. `scripts/golden_test.ps1` 通过（对 o_inv_slot / o_inv_consum 全命令 diff）
