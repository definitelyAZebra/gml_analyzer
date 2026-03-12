# gml_analyzer Server 模式实施计划

## 背景

当前架构：`extract` 一次性跑完 (~3min) → 200MB `code_ir.json` → 每次 `query` 反序列化 (~15s)。

核心问题不只是慢——是 `printExpr` 在遍历时把 AST 压扁成字符串，语义结构不可逆丢失。

目标：`server data.win` 启动一次 (~8s, 620 MB)，之后每次查询毫秒级。


## 一、连锁简化全景

保留活的 `UndertaleData` + AST 缓存，以下东西全部消失：

### 1. 序列化层消失

| 删除目标 | 说明 |
|----------|------|
| `code_ir.json` | 200 MB JSON 文件本身 |
| `CodeIR` 类型 | 纯序列化容器，包装 Objects/CodeEntries/FieldDecls/ObjectCodeMaps |
| `IRDto` 类型 | JSON 反序列化 DTO |
| `serializeIR()` | 序列化函数 |
| `deserializeIR()` | 反序列化函数 |
| `DataWinHash` | 缓存失效标记——没有缓存就不需要 |
| `ObjectIndex: Map<string,int>` | 从 ObjectInfo list 重建的冗余索引——活数据直接查 |
| `loadCtx()` | "从 JSON 加载 → buildContext" 流水线 |
| `extract` CLI 命令 | 不再需要作为独立步骤 |

### 2. Extract 双遍反编译合并为一遍

当前 `extractFromDataWin` 反编译 **两次**：
1. 第一遍：遍历所有对象的 Create/PreCreate 事件 → 提取 FieldDecl
2. 第二遍：`Parallel.ForEach` 全部 code entries → walkAST

AST 缓存让第一遍消失：FieldDecl 从缓存的 AST 中提取，不需要单独反编译。

### 3. printExpr 从"必调"降为"按需工具"

当前 `walkAST` 中 `printExpr` 被调用 **11 处**：

| 调用位置 | 产出字段 | 处理方式 |
|----------|----------|----------|
| AssignNode RHS | `WrittenExpr` | 删——按需从 AST 重算 |
| AssignNode RHS | `ReadContext`（通过 PatchReadsContext） | 删 |
| IfNode condition | `ConditionContext`（通过 PushCondition） | 删 |
| WhileLoop/DoUntil/Repeat/For condition | `ReadContext`（通过 PatchReadsContext） | 删 |
| FunctionCallNode args | `ReadContext`（通过 PatchReadsContext） | 删 |
| ReturnNode value | `ReturnExprs` | 删 |
| WithLoopNode fallback | `WithBlock.TargetName`（UnresolvedExpr） | 保留——量少 |
| event_perform args | `EventPerform.EventType/Subtype` | 保留——printEventArg 很轻 |
| variable_instance_set value | `WrittenExpr` | 删 |
| DS mutation context | `WrittenExpr`（`"via ds_map_set(...)"` | 删 |
| extractFields default value | `FieldDecl.DefaultValue` | 按需——FieldDecl 本身变懒 |

**净效果**：薄遍历跳过 8/11 处 printExpr。Accumulator 3 个 Patch 方法删 2 个（PatchLastWriteExpr、PatchReadsContext），保留 PatchDsMapKey。

### 4. VarAccess 瘦身

```
当前 VarAccess (9 字段):
  Field, IsWrite, Kind, TargetObj, IsInstanceTarget,
  WrittenExpr, ReadContext, DsMapKey, ConditionContext, SourceLine

Server VarAccess (6 字段):
  Field, IsWrite, Kind, TargetObj, IsInstanceTarget,
  DsMapKey, SourceLine
```

删掉的 3 个 `string option` 字段（WrittenExpr, ReadContext, ConditionContext）是 IR 体积的主要来源。

### 5. FieldDecl 提取变懒

当前：启动时预提取全部对象的 FieldDecl（~5000+ 条）。
Server：按需提取——`query o_inv_slot` 时才从 AST 缓存提取该继承链的 FieldDecl。

这消除了 `extractFromDataWin` 中第一遍反编译循环（~30 行）和全局 `allFields` 字典。

### 6. GML 源码 dump 变为按需命令

当前：`--dump-gml` 标志在 extract 时一次性导出全部 31828 个 .gml 文件 + manifest + error log。
Server：`dump <entry_name>` 命令按需从 AST 缓存 print 单个条目。

这消除 extractFromDataWin 中 ~70 行的 dump 基础设施（manifest、errors、Failed 目录等）。

### 7. AssetResolver 构建时机

当前：在 extractFromDataWin 中构建给 walkAST 用（因为 printExpr 在遍历中被调用）。
Server：薄遍历不调 printExpr → AssetResolver 推迟到按需查询时构建。实际只构建一次缓存住即可。

### 8. AnalysisContext.IR 字段消失

当前 `AnalysisContext` 持有 `IR: CodeIR` 引用，Query 代码通过 `ctx.IR.FieldDecls`、`ctx.IR.ObjectCodeMaps` 等访问原始数据。

Server 模式下 `CodeIR` 不存在。这些数据来源变为：
- `ctx.IR.FieldDecls` → 按需从 AST 缓存提取（Phase 1.5）
- `ctx.IR.ObjectCodeMaps` → 从活的 UndertaleData 直接查询
- `ctx.IR.CodeEntries` → 从薄遍历结果
- `ctx.IR.Objects` → 从活的 UndertaleData


## 二、实施 Phases

### Phase 0: 启动 + AST 缓存

**目标**：让 `server data.win` 能启动并响应现有查询。

**新文件**：
- `Server.fs` — stdin REPL 循环 + 命令路由（~100 行）

**改动**：
- `Program.fs` — 新增 `server` 命令分支
- `Extract.fs` — 新增 `serverInit` 函数：
  1. 加载 data.win
  2. 并行反编译 → AST 缓存 `Dictionary<string, IBaseASTNode>`
  3. 从 AST 缓存提取 FieldDecl（复用 extractFields）
  4. 构建对象层级、ObjectCodeMap
  5. walkASTSlim → CodeEntrySlim list
  6. Analysis.build → AnalysisContext

**此阶段 Query*.fs 不改**——给 AnalysisContext 填入兼容数据即可。

### Phase 1: 薄遍历

**目标**：walkASTSlim + VarAccessSlim，去掉所有字符串计算。

**改动**：
- `Types.fs`：
  - 新增 `VarAccessSlim`（6 字段）
  - 新增 `CodeEntrySlim`（用 VarAccessSlim，无 ReturnExprs）
- `Extract.fs`：
  - 新增 `AccumulatorSlim`（无 PatchLastWriteExpr/PatchReadsContext，保留 PatchDsMapKey）
  - 新增 `walkASTSlim`（从 walkAST 克隆，删掉 8 处 printExpr 调用）
- `Analysis.fs`：
  - `buildFromSlim(entries: CodeEntrySlim list, ...)` 从薄数据构建索引

### Phase 1.5: FieldDecl 按需化

**目标**：FieldDecl 不再全局预提取。

**改动**：
- `Extract.fs`：新增 `extractFieldsForObject(astCache, objName)` 从缓存的 AST 按需提取
- `Query.fs` / `Primitives.fs`：`ctx.IR.FieldDecls` 的访问点改为按需获取

### Phase 2: 按需 AST 查询

**目标**：新能力——直接操作 AST。

**新文件**：
- `AstQuery.fs` — 按需从 AST cache 提取表达式（~80 行）
  - `getWrittenExpr(astCache, entryName, fieldName, line) → string option`
  - `getReadContext(astCache, entryName, fieldName, line) → string option`
  - `getReturnExprs(astCache, entryName) → string list`
- `ExprClassify.fs` — 表达式静态性分类（~150 行）
  - `classifyExpr(node) → Constant | Asset | DsLookup | Computed`

**Query*.fs 适配**：把 `va.WrittenExpr` 替换为 `AstQuery.getWrittenExpr(...)` 调用。

### Phase 3: 删除旧代码

**删除清单**：

| 目标 | 文件 | 大约行数 |
|------|------|---------|
| `CodeIR` 类型 | Types.fs | -15 |
| `IRDto` 类型 | Program.fs | -8 |
| `serializeIR` / `deserializeIR` | Program.fs | -30 |
| `loadCtx` | Program.fs | -20 |
| `extract` 命令分支 | Program.fs | -30 |
| `DataWinHash` 计算 | Extract.fs | -10 |
| `VarAccess` 完整版 | Types.fs | -5 (重命名 Slim → VarAccess) |
| `CodeEntryIR` 完整版 | Types.fs | -5 |
| `walkAST` 完整版 | Extract.fs | -450 |
| `Accumulator` 完整版 | Extract.fs | -80 |
| `extractFromDataWin` | Extract.fs | -200 |
| GML dump 基础设施 | Extract.fs | -70 |
| 全局 FieldDecl 预提取 | Extract.fs | -30 |

**净变化**：删 ~950 行，新增 ~450 行。代码量净减 ~500 行。


## 三、文件变更总览

| 文件 | Phase | 动作 |
|------|-------|------|
| **Server.fs** | 0 | 新建：REPL + 命令路由 |
| **AstQuery.fs** | 2 | 新建：按需表达式提取 |
| **ExprClassify.fs** | 2 | 新建：表达式分类 |
| **Types.fs** | 1→3 | 新增 Slim 类型 → 最终删旧类型 |
| **Extract.fs** | 0→3 | serverInit + walkASTSlim → 最终删旧路径 |
| **Analysis.fs** | 1 | buildFromSlim 适配 |
| **Program.fs** | 0→3 | 新增 server → 最终删 extract/loadCtx |
| **Query.fs** | 2 | WrittenExpr → AstQuery 按需 |
| **QueryHybrid.fs** | 2 | WrittenExpr/ConditionContext → AstQuery |
| **QueryDiff.fs** | 2 | WrittenExpr → AstQuery |
| **Report.fs** | 2 | WrittenExpr/ReadContext → AstQuery |
| **Fmt.fs** | 2 | ScriptReturnIndex → AstQuery |
| **Primitives.fs** | 1.5 | FieldDecls 访问方式 |
| **.fsproj** | 0 | 新增 Compile 条目 |


## 四、实施顺序

```
Phase 0 ──→ Phase 1 ──→ Phase 1.5 ──→ Phase 2 ──→ Phase 3
骨架启动     薄遍历       FieldDecl     AST查询      删旧代码
                          按需化
```

Phase 0+1 可以合并做。每个 Phase 结束后可独立运行测试验证。


## 五、现有分析的增强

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


## 六、利用活数据替代自建结构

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
| `VarAccess` / `VarAccessSlim` | 实例变量读写追踪 + 上下文（UTMT 完全没有） |
| `WithBlock` + 5 种解析策略 | with() 目标静态解析（UTMT 不做） |
| `ScriptCall` + IsUserScript | 调用图 + 用户/内置区分（UTMT 不做） |
| `EventPerform` / `EventPerformObject` | 事件调度追踪（UTMT 不做） |
| `FieldDecl` + `inferType` | 字段声明提取 + 语义类型推断（UTMT 不做） |
| `AnalysisContext` 全部 16+ 索引 | 交叉引用分析（UTMT 不做） |
| `EventAlgebra.eventName()` | 事件类型/子类型 → 人类可读名称（UTMT 不提供） |
| `dsMutators` / `dsKeyedOps` / `dsTraversalOps` | DS 数据结构语义追踪（UTMT 不做） |
| `walkAST` / `walkASTSlim` | 语义感知的 AST 遍历（UTMT 只有 EnumerateChildren） |


## 七、不做

- ❌ 不序列化 AST 到磁盘（270 MB 内存完全可接受）
- ❌ 不做增量更新（data.win 只在游戏更新时变化，重启 server 即可）


## Roadmap

### M0: Server 骨架 + 薄遍历 (Phase 0+1 合并) ✅ `6cebc4a`
- [x] `ServerData` 类型：持有 SlimIR + AST 缓存 + GlobalDecompileContext + CodeByName
- [x] `Extract.fs`: `serverInit` 函数 — 一遍反编译 → AST 缓存 + 对象层级 + ObjectCodeMap + FieldDecl
- [x] `Extract.fs`: `walkASTSlim` + `AccumulatorSlim` — 删掉 printExpr / PatchLastWriteExpr / PatchReadsContext
- [x] `Types.fs`: `VarAccessSlim` (6 字段) + `CodeEntrySlim` + `SlimIR` + uplift helpers
- [x] `Analysis.fs`: `buildFromSlim` — uplift SlimIR→CodeIR 后调用现有 build
- [x] `Server.fs`: stdin REPL — 命令路由 + `---END---` 哨兵 + ping/help/quit
- [x] `Program.fs`: `server <data.win>` 入口
- [x] 验证：server 模式 ~13s 启动，26k ASTs 缓存，`query o_inv_slot --summary` 输出正确

### M1: Query 适配 + printExpr 替代 (Phase 1.5+2 部分) ✅ (简化方案)
- [x] `serverInit` 改用完整 `walkAST` + `Accumulator`，产出 `CodeIR`（含全部表达式字段）
- [x] `ServerData.IR` 类型从 `SlimIR` → `CodeIR`，`Server.fs` 用 `Analysis.build` 直接构建
- [x] 验证：`field-writes DurDecrease` 显示 `← 1 / ← 0.6 / ← 0.3`；`hybrid-verify` Coverage 正确
- [x] 全部 13 个命令在 server 模式下输出与 batch 模式一致
- [ ] _(M2 推迟)_ `printExpr` → ASTPrinter.Print 替代
- [ ] _(M2 推迟)_ AssetResolver → IGameContext.GetAssetName 替代
- [ ] _(M2 推迟)_ AstQuery.fs: 按需 `getWrittenExpr` / `getReadContext` / `getReturnExprs`

### M2: 分析增强 (Phase 2 余下 + 第五节增强)
- [ ] `ExprClassify.fs`: 表达式静态性分类 (Constant/Asset/Computed/SideEffect)
- [ ] `AstCompare.fs`: AST 同构比较 + 语义等价规则
- [ ] WriteFidelity: classifyFidelity 改用 AST 比较
- [ ] Noop shadow: diff-objects 改用 AST 比较
- [ ] With-block: instance_create 参数自动解析 (降低 factoryHints 依赖)
- [ ] 验证：hybrid-verify 对比旧结果，确认 Match 率提升

### M3: 删旧代码 (Phase 3) — ✅ `bd07122`

> M1 选择了 full walk 方案，因此 M3 的清理目标与原计划不同：
> - 保留 `walkAST` / `Accumulator` / `printExpr` / `AssetResolver`（serverInit 仍在使用）
> - 删除 slim 类型和 slim walker（M1 后的死代码）
> - 删除批量 CLI 基础设施

- [x] 删除 Program.fs 批量 CLI：`extract` 命令、`serializeIR`/`deserializeIR`/`loadCtx`/`IRDto`、`cmdExtract`、`loadRegistryHints`/`loadFactoryHints`、`runQuery`/`parseCommonArgs`/`requireObject`/`writeOutput`/`QueryError`、13 个批量命令分支
- [x] 删除 Types.fs 死代码：`VarAccessSlim`、`CodeEntrySlim`、`SlimIR`、`toVarAccess`/`toCodeEntryIR`/`toCodeIR`
- [x] 删除 Extract.fs 死代码：`AccumulatorSlim` + `walkASTSlim`（~360 行）
- [x] 删除 Analysis.fs 死代码：`buildFromSlim`
- [x] 验证：编译通过（TreatWarningsAsErrors），`ping`/`query` 命令测试通过
- 净删除：**-866 行**，Program.fs 从 ~500 行缩减到 ~40 行

### M4: 高级增强 (可选，按需)
- [ ] Provenance 自动推断（消除 registry hints）
- [ ] Condition 结构化（条件链 + 互斥检测）
- [ ] Return 值集分析（函数签名推断）
- [ ] FieldDecl AST 比较（语义等价默认值）
