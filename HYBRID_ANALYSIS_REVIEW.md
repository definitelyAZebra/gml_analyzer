# gml_analyzer 对 Hybrid Emit 场景的适用性 Review

## 背景

HybridEmit 是一个 GML 代码生成器，生成的对象是 `o_inv_consum` 的子类，但**选择性重建**了 `o_inv_slot`（`o_inv_consum` 的父类）的部分行为。

本质是**跨继承层级的行为嫁接**：子类保留自身继承链，但手动补写了祖先类中某些事件的字段赋值和逻辑。

### 事件重建清单

| 事件 | 来源 | HybridEmit 做了什么 |
|------|------|---------------------|
| Create_0 | `o_inv_consum` 继承 + 重建 `o_inv_slot` 字段 | `event_inherited()` + 补写 `slot`, `is_weapon`, `Balance`, `DamageType`, `armor_class`, `fragment_*`, `s_index`, `data[...]` 等 |
| Alarm_0 | `o_inv_slot` 的属性注入逻辑 | 完全重建 `data` map 写入 |
| Step_0 | `o_inv_slot` 的耐久/装备逻辑 | 选择性重建耐久检测、充能恢复、技能追踪 |
| Other_10 | `o_inv_slot` 的装备槽声明 | 重建 `matatype`, `slot` 赋值 |
| Other_13 | `o_inv_slot` 的 hover 显示 | 完全重写，使用 `o_hoverHybrid` |
| Other_16 | `o_inv_slot` 的耐久修复 | 委托回 `event_perform_object(o_inv_slot, ...)` |
| Other_24 | `o_inv_consum` 的使用效果 | 重建消耗品效果 + 充能/耐久扣减 |

---

## 已有能力（能直接帮助的）

### 1. `diff-objects o_inv_consum o_inv_slot` — 定义"重建清单"

**最直接有用的查询。**

- **OnlyInObj2 (仅 o_inv_slot)** — hybrid 需要手动重建的字段集合
- **EventDiffs** — 事件层级差异
- **LostEventFieldAssignments** — 因继承链断裂丢失的字段写入
- **ShadowedWrites** — EXT 事件中两层同时写入的字段

实质上是 HybridEmit 的 `[EQUIP_RECONSTRUCT]` 层需要处理字段的**自动化发现**。

### 2. `effective-events o_inv_slot` — 理解完整事件继承链

输出每个事件的 DEF/EXT/OVR 链，直接回答 "哪些事件在 o_inv_consum 上缺失/被覆盖"。

### 3. `query o_inv_slot --contracts` — 外部合约视图

显示所有外部代码对 `o_inv_slot` 字段的读写。准确定义了 hybrid 必须满足的**结构性接口**。

### 4. `protocols o_inv_slot` — 隐式协议提取

将外部访问模式聚合为协议签名，帮助 HybridEmit 做**优先级排序**。

### 5. `field-writes <field>` — 查找字段来源

对于每个"重建"字段，可以精确查到 vanilla 中谁设置、在哪个事件里设置。

### 6. `callers <script>` — 确认 GML Helper 调用链

验证自定义 GML helper 没有被意外调用方依赖。

---

## 缺失/不足

### 缺失 1: ★★★ 无"行为子集验证"查询 (P0)

**核心缺口。** HybridEmit 的本质断言是：

> "我的 o_inv_consum 子类实现了 o_inv_slot 的**部分**行为，使得所有依赖这些行为的外部代码能正确工作。"

需要的查询：

```
hybrid-verify <child_obj> --reconstructs <parent_obj>
```

逻辑：
1. 提取 parent 的外部合约（谁读了哪些字段）
2. 提取 child 的 Create 链 + 其他事件的字段写入
3. 报告**缺失字段**（parent 被读 但 child 未写）
4. 报告**多余字段**（child 写了但没有外部读者）

本质是 `diff-objects` + `contracts` 的**交叉分析**。

**实现方案**: 新增 `QueryHybrid.fs`，~200 行。

### 缺失 2: ★★★ 无 EPO 回补场景的字段前置条件追踪 (P1)

HybridEmit 的 Other_16:
```gml
event_perform_object(o_inv_slot, ev_other, 16);
```

被调用事件中 `self` 仍是 hybrid 实例。o_inv_slot.Other_16 的 Self 访问变成了 hybrid 的**前置条件**。

分析器需要：对 EPO 调用，展开被调用事件代码的 Self 读操作，标记为调用方的 prerequisite。

**实现方案**: 在 `QueryHybrid.fs` 的验证逻辑中加入 EPO 展开；~50 行。

### 缺失 3: ★★☆ 无跨事件时序分析 (P2)

HybridEmit 有隐含的事件时序依赖：

```
Create_0 defines {slot, type, is_weapon, duration, ...}
  → Alarm_0 requires {data} from Create_0
    → Step_0 requires {duration, charge} from Create_0
```

需要 `event-flow <object>` 查询：按事件顺序构建字段 define/use 矩阵。

**实现方案**: 新增到 `QueryHybrid.fs`；~150 行。

### 缺失 4: ★☆☆ ds_map 遍历模式

`ds_map_find_first`/`ds_map_find_next` 迭代意味着"reads all keys"，当前无法追踪。影响可控。

### 缺失 5: ★☆☆ 无"虚拟对象模拟"能力

hybrid 在分析时还不存在于 data.win。理想方案是注入虚拟对象描述做 diff。P4 低优先级。

### 缺失 6: ★☆☆ 无条件分支感知

不同 hybrid 变体设置不同字段（weapon/armor/consumable），分析器不区分条件写入和无条件写入。

### 缺失 7: ★★★ hybrid-verify missing 分类不准确 (G7)

hybrid-verify 判定 missing 的逻辑是 `parentExternalReads - childWrites`，
但没有检查 **parent 自己是否写过该字段**。

导致 14 个 missing 全部标注 `(unknown source)` — 实际上 parent (o_inv_slot) 自己也从不写这些字段。
它们由外部代码 (`with(slot) { ... }` 或 `slot.data["xxx"] = ...`) 写入，不是 child 的责任。

**应区分**:
- **TRUE MISSING** — parent 自己写了，child 没写 → child 必须补写
- **EXTERNAL ONLY** — parent 自己也没写，由外部初始化 → child 无需处理

### 缺失 8: ★★★ 报告缺少行号/源码引用 (G8)

IR 中 `VarAccess.SourceLine`、`ScriptCall.SourceLine` 等已有 1-based 行号，
但所有报告输出都没有引用行号或生成 markdown link 到 GML 源文件。

加入行号/link 可以大幅提升人工 review 和 LLM agent 效率：
```
data["lootList"]  (written at scr_loot_generate.gml:42)
→ [scr_loot_generate:42](../../references/gml/gml_GlobalScript_scr_loot_generate.gml#L42)
```

### 缺失 9: ★★☆ event-flow 输出过于冗长 (G9)

event-flow 对每个事件展开全部脚本调用链的读写，o_inv_consum 产出 ~1400 行。
这种颗粒度适合机器消费，不适合人读。需要 **summary 模式** (`--summary`)，
只展示每个事件的关键 define/use 数量和跨事件依赖关系。

### 缺失 10: ★☆☆ diff-objects 方向性未文档化 (G10)

`diff-objects obj1 obj2` 的参数顺序有方向含义（obj1=基线, obj2=派生），
但 CLI help 和输出中未明确说明，容易用反。

### 缺失 11: ★★☆ diff-objects shadow writes 缺少 noop 识别 (G11)

Shadowed Writes 区域列出了 EXT 事件中 parent 和 child 都写入的字段，
但不区分「值变了」和「值没变」(noop)。例如 `stack: parent := -4 → child := -4`
是 noop（覆盖但值相同），可以安全忽略；而 `is_weapon: false → true` 才是真覆盖。
9 个 shadow 中有 5 个是 noop，混在一起增加了认知负担。

### 缺失 12: ★☆☆ Write Fidelity 与 diff-objects Shadowed Writes 功能重叠 (G12)

hybrid-verify 的 Write Fidelity 和 diff-objects 的 Shadowed Writes 都在回答
「child 和 parent 的写入值是否一致」，但结论矛盾：
- Write Fidelity: 570 Match / 0 ExprDiffers（因为 Match 判定 = 有交集就算）
- Shadowed Writes: 明确显示 8 个值变化中的 4 个被覆盖

根因：child 通过 event_inherited() 继承了 parent 所有代码，所以 childPairs
永远是 parentPairs 的超集，交集永远非空 → 全部判 Match。
此问题暂不修改 Write Fidelity 逻辑，改为强化 diff-objects 的 Shadowed Writes
作为此类分析的权威来源。

### 缺失 13: ★★★ 表达式可配置性分类 — FieldBag vs Template constant (G13)

当前分析只知道字段「被写了什么表达式」(WrittenExpr 字符串)，
但不知道该表达式的**性质**。对于 hybrid emit 需要区分：

| 分类 | 判定依据 | Emit 处理 |
|------|---------|----------|
| **Template constant** | 所有 variant 写入相同字面量 | 硬编码在模板 |
| **DataDriven** | 来自 `ds_map_find_value(global.weapons_stat, key)` 等数据源 | FieldBag candidate |
| **ParamDriven** | 来自 `argument0` 等调用参数 | FieldBag candidate |
| **Computed** | 依赖其他字段/函数，但可内联 | 复制表达式到模板 |
| **ExternalState** | 依赖 `global.*` / runtime 状态 | 需要 rewrite 或 mask |
| **Tainted** | 涉及未知机制（如附魔） | mask 掉 |

两个正交信号源：
- **信号 A (数据源追溯)**: 表达式含 `ds_map_find_value(global.weapons_stat, ...)` 等模式
  → 天然是 per-item 可配置字段，只需单脚本 AST 模式匹配
- **信号 B (跨 variant 值分歧)**: 对同一父类的多个子类跑 diff，发现字段取不同值
  → 现有 `diff-objects` 可提供，但需要知道哪些对象是同类 variant

实现前提：需要 AST 级别的表达式分析能力，不能仅依赖 WrittenExpr 字符串。

### 缺失 14: ★★★ AST 级别变换能力 — 表达式替换 / 依赖 mask (G14)

当前 hybrid emit 没有直接使用 `scr_weapon_generation` 等脚本，原因：
- 脚本访问 `global.weapons_stat` 等全局变量 → 如果 hybrid 数据写入全局 map，
  有可能被误实例化为 o_inv_slot 形成残缺对象
- 脚本涉及附魔等未知机制的字段

需要两个 AST 变换原语：

**14a 表达式替换 / 模板化 (Term Rewriting)**
- 将 `global.weapons_stat` 替换为模板参数 `{{STAT_SOURCE}}`
- 或将 `ds_map_find_value(global.weapons_stat, "key")` 内联为具体值
- 模式：给定 (pattern, replacement) 对，遍历 AST 执行替换

**14b 依赖 mask / Program Slicing**
- 给定 criterion 变量（如附魔相关字段），找到所有 tainted 语句
- 整体注释/移除这些语句，保留其余
- 本质是 backward slice：从 criterion 出发，追踪数据和控制依赖

实现前提：需要 AST 序列化方案（Underanalyzer 的 AST 节点是 C# 对象图，
无内置 JSON 序列化），或在分析阶段直接操作 AST 节点而不经过 IR 中转。

### ★ 架构升级讨论：AST 可达性问题

G13/G14 都需要在 AST 级别操作表达式，但当前两阶段架构
（Extract → code_ir.json → Query）在第一阶段结束时就丢弃了 AST：

```
现在:  data.win → Extract (AST alive) → code_ir.json (strings only) → Query
                   ↑ 25021 entries       ↑ AST 已死                    ↑ 无法做表达式分析
                   ↑ ~30s 全量            ↑ 140MB JSON
```

**丢失清单：**
| AST 数据 | IR 保留形式 | 丢失内容 |
|----------|------------|---------|
| 表达式节点树 | `WrittenExpr: string` (printExpr) | 类型信息、子表达式结构、AST 引用 |
| 条件表达式 | `ConditionContext: string` | 布尔逻辑结构 |
| 函数参数 | `ScriptCall.CalleeName` 仅名称 | 参数表达式 AST |
| With 目标 | `WithBlock.TargetName: string` | 目标表达式 AST |
| DecompileContext | 不保留 | 符号表、反编译器状态 |

序列化 AST 不可行：节点持有 `DecompileContext` 引用（符号表、函数引用表等），
序列化后语义断裂，无法调用 `Write()` / `Print()` 输出 GML。

**候选方案：**

#### 方案 A: Server / REPL 模式 (推荐)

进程启动一次，加载 data.win + `GlobalDecompileContext`，驻留内存等待命令：

```
$ dotnet run -- server --data data.win
> Loading... done (25021 entries, GlobalDecompileContext ready)
> expr-classify scr_weapon_generation
  (按需 decompile 这一个 entry → AST 活着 → 分类 → 输出)
> ast-rewrite scr_weapon_generation --replace "global.weapons_stat" "{{STAT}}"
  (按需 decompile → AST 替换 → Print() 输出修改后 GML)
```

关键特性：
- `UndertaleData` (~数百 MB) + `GlobalDecompileContext` 常驻内存
- 每个 AST 命令按需 `new DecompileContext(globalCtx, code)` → 毫秒级
- DecompileContext 是 per-entry 的、用完即弃，不需要缓存
- AST 在操作期间完整可用，`Print()` 可正常工作
- 现有 IR 查询（diff-objects / event-flow 等）可共存：
  先加载 code_ir.json 用于快速查询，AST 命令按需 decompile

潜在架构收益：
- 消除"extract → JSON → reload"往返，部分查询可直接走活 AST
- 现有 Extract.fs 的 `printExpr()` 等字符串转换开销可按需省略
- 迭代调试（改参数重跑）体验大幅提升
- 未来可增加 watch 模式：data.win 变更自动重加载

代价：
- 进程常驻内存 (~500MB-1GB)
- 需要实现命令解析循环（简单的 stdin readline 即可）
- 与现有的"单命令执行"CLI 约定不同

#### 方案 B: Underanalyzer 增加 AST 快照 / 反序列化

已 clone 了 Underanalyzer 源码且开始修改，可以加入序列化支持：

1. 自建轻量 AST IR (Custom JSON AST):
   - 在 Underanalyzer 节点上增加 `ToJson()` / `FromJson()`
   - 或在 gml_analyzer 侧写 AST → JSON 转译器
   - 每个节点: `{"type": "Call", "func": "ds_map_find_value", "args": [...]}`

2. 快照需要解决的问题：
   - AST 节点引用 DecompileContext → 需要剥离或重建
   - VariableNode 引用符号表 → 需要一起序列化
   - FunctionCallNode 引用函数注册表 → 同上
   - AssetReferenceNode 引用资源表 → 同上

3. 可行路径：
   - 不序列化 Underanalyzer 原生节点
   - 转译为自建 AST IR（脱离 context 的纯数据结构）
   - 自建 IR → GML 文本输出器（不依赖 Underanalyzer 的 Print()）
   - 开发量：~1000 行转译 + ~500 行输出器

**评估：**
- 方案 A 几乎零成本获得 AST 操作能力，Server 模式对迭代工作流也有显著改善
- 方案 B 是更持久的解决方案（AST 可持久化、可离线分析），但开发量大
- 两者不冲突：可以先做 A（快速可用），后续如需离线分析再做 B
- **推荐路径：P11.0 先实现 Server 模式基础设施，P11/P12 在其上实现**

---

## 实现 Roadmap

| 优先级 | 缺失 | 难度 | 方法 | 文件 | 状态 |
|--------|------|------|------|------|------|
| **P0** | 行为子集验证 (`hybrid-verify`) | 中 | `diff-objects` + `contracts` join | `QueryHybrid.fs` | ✅ 已完成 |
| **P1** | EPO 字段前置条件 | 低 | 展开 EPO 事件的 Self 读 | `QueryHybrid.fs` | ✅ 已完成 (集成到 hybrid-verify) |
| **P2** | 跨事件 def-use (`event-flow`) | 中 | 按事件顺序构建 define/use 矩阵 | `QueryHybrid.fs` | ✅ 已完成 |
| **P3** | ds_map 遍历模式 | 中 | 通配符 DsMapKey + Extract 扩展 | `Extract.fs` + `QueryHybrid.fs` | ✅ 已完成 |
| **P4** | 虚拟对象模拟 | 中 | `plan-verify` 命令 | `QueryHybrid.fs` + `Program.fs` | ✅ 已完成 |
| **P5** | 条件分支感知 | 中 | ConditionContext + Accumulator 条件栈 | `Types.fs` + `Extract.fs` + `QueryHybrid.fs` | ✅ 已完成 |
| **P6** | collectObjectWrites 全事件脚本链 | 低 | BFS 从所有事件展开脚本调用链 | `QueryHybrid.fs` | ✅ 已完成 (Test Drive 改进) |
| **P7** | hybrid-verify missing 分类 (G7) | 高 | 区分 true-missing vs external-only | `QueryHybrid.fs` | ✅ 已完成 |
| **P8** | 报告行号/源码引用 (G8) | 高 | 输出 SourceLine + GML 文件 link | `QueryHybrid.fs` + `Fmt.fs` | ✅ 已完成 |
| **P9** | event-flow summary 模式 (G9) | 中 | `--summary` 摘要输出 | `QueryHybrid.fs` + `Program.fs` | ✅ 已完成 |
| **P10** | shadow writes noop 识别 (G11) | 低 | 比较 parent/child 表达式，标记 noop | `QueryDiff.fs` | ✅ 已完成 |
| **P11.0** | Server / REPL 模式基础设施 | 中 | UndertaleData 常驻 + stdin 命令循环 | `Program.fs` + `Server.fs` (新) | 🔲 设计中 |
| **P11** | 表达式可配置性分类 (G13) | 高 | AST 模式匹配 — 数据源追溯 + 跨 variant 比较 | `QueryExpr.fs` (新) | 🔲 设计中 |
| **P12** | AST 变换: 替换 + mask (G14) | 高 | AST term rewriting + program slicing | `AstRewrite.fs` (新) | 🔲 设计中 |

### P0-P2 实现说明 (已完成)

**QueryHybrid.fs** (~640 行) 实现了三个核心分析：

1. **`hybrid-verify <child> <parent>`** — 交叉验证 child 的字段写入是否覆盖 parent 的外部读取合约
   - 报告 MissingFields（parent 被外部读取但 child 未写入）
   - 报告 ExtraFields（child 写入但无外部读者）
   - 覆盖率百分比

2. **EPO Prerequisites** (集成在 hybrid-verify 中) — 当 child 通过 `event_perform_object` 委托回 parent 事件时：
   - 展开被委托事件的代码 + 传递式调用链
   - 收集所有 Self 读操作作为前置条件
   - 与 child 的写入集交叉检查

3. **`event-flow <object>`** — 跨事件字段 define/use 矩阵
   - 每个事件的 Defines（Self 写入）和 Uses（Self 读取）
   - 跨事件依赖关系（事件 B 读取了事件 A 定义的字段）
   - 未解析读取（读取了但没有任何事件定义的字段）

4. **Write Fidelity Analysis** (集成在 hybrid-verify 中) — 对重叠字段（child 和 parent 都写入的字段）进行表达式级别比较：
   - **Match**: 至少一个 (event, expression) 对完全相同 → 安全
   - **ExprDiffers**: 事件相同但表达式不同 → 值发生了变化，需 review
   - **EventDiffers**: 表达式相同但写在不同事件中 → 时序偏移
   - **FullDiverge**: 事件和表达式都不同 → 最高风险
   - 递归追踪脚本调用链中的间接写入（`ViaScript` 标记）
   - 按风险级别排序输出，并显示 parent/child 的逐行对比

### P3 实现说明: ds_map 遍历模式识别

**Extract.fs** 新增 `dsTraversalOps` 映射表，覆盖：
- `ds_map_find_first` (handle=arg[0]) — 开始迭代所有 key
- `ds_map_find_next` (handle=arg[0]) — 继续迭代
- `ds_map_copy` (source=arg[1]) — 批量读取所有 key
- `ds_map_size` (handle=arg[0]) — 读取 key 元数据

检测逻辑：当这些函数以 self/instance 字段为 handle 参数时，
将该字段的 VarAccess 标记为 `DsMapKey = "*"`（通配符读取）。

**QueryHybrid.fs** 新增 `DsMapTraversals` 分析：
- 在 hybrid-verify 中检测 parent 的外部遍历读取（DsMapKey="*"）
- 收集 parent 写入的所有具体 key
- 检查 child 是否覆盖了全部 key
- 报告缺失的 key

### P4 实现说明: 虚拟对象模拟 (`plan-verify`)

新增 `plan-verify <parent> <writes.txt>` CLI 命令，用于在代码生成前验证计划的字段覆盖：

输入文件格式（每行一个字段）：
```
# 注释行
slot
is_weapon
data["MaxDuration"]
Create_0:Balance           # 带事件前缀
Alarm_0:data["Name"]       # 带事件前缀 + ds_map key
```

逻辑：直接复用 hybrid-verify 的 parent 分析，用计划写入列表替代实际的 child 写入集，
输出 MissingFields / ExtraFields / DsMapTraversals / Coverage。

### P5 实现说明: 条件分支感知

**Types.fs** — VarAccess 新增 `ConditionContext: string option` 字段：
- 记录写入/读取发生时的最内层 if 条件表达式
- None = 无条件（始终执行）
- Some "is_weapon" = 在 `if (is_weapon) { ... }` 内

**Extract.fs** — Accumulator 新增条件栈：
- `PushCondition(cond)` / `PopCondition()` — IfNode 的 true/false 分支
- IfNode 的 TrueBlock 推入条件，ElseBlock 推入否定条件
- 所有 VarAccess 构造都附加 `acc.CurrentCondition`

**QueryHybrid.fs** — Write Fidelity 输出增强：
- WriteDetail 新增 ConditionContext 字段
- 格式化时显示 `[if condition]` 标记
- 汇总统计条件写入数量

### P6 实现说明: collectObjectWrites 脚本链扩展 (Test Drive 改进)

**问题**: `collectObjectWrites` 仅对 Create/PreCreate 事件做 BFS 追踪脚本调用链中的写入，
导致从其他事件（如 Other_10 → `scr_weapon_generation`）发起的脚本链中的 ds_map 写入被遗漏，
hybrid-verify 报告大量 `(unknown source)` 的 missing fields。

**修复**: 扩展 `collectObjectWrites` 对**所有事件**执行完整的脚本调用链 BFS — 
与 `collectObjectWriteDetails` 保持一致。

**效果** (以 `hybrid-verify o_inv_consum o_inv_slot` 为例):
- Coverage: 60.8% → **72.5%**
- Missing: 20 → **14**（消除了 6 个假阳性 unknown source）
- Child writes: 225 → **588**（追踪到更多脚本链写入）
- Write Fidelity: 193 → **570** 匹配字段（全部 Match，零分歧）
- 剩余 14 missing 是真正的外部/叶级初始化，`(unknown source)` 判定正确

CLI 命令已集成到 Program.fs。

### P7 实现说明: hybrid-verify missing 分类

**问题**: hybrid-verify 报告的 14 个 "missing" 字段全部是 `(unknown source)` — parent 自身从不写入这些字段，
它们由外部脚本通过 `with(slot)` 方式设置。这不是 child 的责任，却被报告为缺失。

**修复**:
- `MissingField` 类型新增 `IsExternalOnly: bool` 字段
- 在 `analyzeHybridVerify` 和 `analyzePlanVerify` 中：当 `parentEvents.IsEmpty` 时标记为 external-only
- 排序改为 `(IsExternalOnly, -ConsumerCount)` → true-missing 优先
- 格式化输出拆分为两个区域：
  - **TRUE MISSING**: parent 自身也写入但 child 未覆盖 → 需要修复
  - **EXTERNAL ONLY**: parent 从不写入、由外部代码填充 → 非 child 责任
- 覆盖率统计行新增 `External-only: N` 计数

### P8 实现说明: 报告行号/源码引用

**问题**: 所有报告输出仅显示字段/脚本名，无法快速定位到 GML 源码行。

**修复**:
- `WriteDetail` 类型新增 `SourceLine: int`
- `EventFieldDef` / `EventFieldUse` 类型新增 `SourceLine: int` + `CodeEntryName: string`
- `collectObjectWriteDetails` 传播 `va.SourceLine`（直接写入 + via-script 两条路径）
- `analyzeEventFlow` 传播 `va.SourceLine` + 入口名至 EventFieldDef/EventFieldUse
- `Fmt.fs` 新增 `fmtSourceRef` helper: 格式化为 ` (script_name:42)` 或空串
- Write Fidelity 格式化器: parent/child 行末尾追加 `(entry:line)`
- Event-flow 格式化器: DEFINES 和 USES 行末尾追加 `(entry:line)`

### P9 实现说明: event-flow summary 模式

**问题**: event-flow 完整报告 ~1400 行（o_inv_slot），难以快速把握全局。

**修复**:
- 新增 `formatEventFlowSummary` 函数，输出紧凑表格：
  - EVENTS 表: 每行一个事件，显示 Defines/Uses 计数
  - CROSS-EVENT DEPENDENCIES: 每行一个依赖，目标 ← 来源列表 + 字段数
  - UNRESOLVED READS: 简单列表
- Program.fs: event-flow 命令新增 `--summary` flag
  - `dotnet run -- event-flow <object> --summary` 输出摘要
  - 不加 `--summary` 保持完整报告（向后兼容）

---

## Test Drive 结论 (2026-03)

**课题**: 仅通过 gml_analyzer 分析 + GML 源码，构筑继承 o_inv_consum 并保留 o_inv_slot 武器特征的混合对象。

**结论**: 分析足以确定混合对象的 **结构骨架**，不足以提供 **具体物品数据**。

### 分析覆盖矩阵

| 维度 | 覆盖度 | 使用的命令 |
|------|--------|-----------|
| 核心字段差异 (3 个需反转) | ✅ 完全 | `diff-objects` |
| 事件覆盖策略 (OVR/EXT/DEF) | ✅ 完全 | `effective-events` |
| 脚本调用链追踪 | ✅ 完全 | `event-flow` + `field-writes` |
| 外部依赖识别 (14 missing) | ✅ 完全 | `hybrid-verify` |
| 字段值域/枚举 | ⚠️ 部分 | 需新增值域扫描功能 |
| 具体物品属性值 | ❌ 不覆盖 | 存储在运行时数据表 |

### 与 HybridEmit 系统的对比

- 分析得到的核心结论 **一致**：3 个字段反转 + Other_10 完全重写
- 关键分歧：HybridEmit 不调 `scr_weapon_generation`（因其含随机质量生成），改用 `scr_hybrid_apply_*` helpers
- 这一决策需要理解脚本内部语义（随机性），**分析器可以提示但无法独立判断**

### 输出物

- `output/baseline/` — P5 基线分析 (60.8% coverage)
- `output/test_drive/` — P6 改进后分析 (72.5% coverage) + GML 草案 + 结论报告
- 详见 `output/test_drive/09_CONCLUSION.md`
