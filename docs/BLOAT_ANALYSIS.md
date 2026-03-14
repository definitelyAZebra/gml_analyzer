# GML Analyzer — 代码 Bloat 分析报告

> V1 删除完成后的基线快照。总计 **7,366 行** / 20 个 F# 文件。

## 1. 文件尺寸总览

| 文件 | 行数 | 职责 | 评估 |
|------|------|------|------|
| **QueryHybrid.fs** | **1,407** | hybrid-verify / plan-verify / event-flow / field-conflicts / simulate-inherit | ⚠️ 最大 |
| **Extract.fs** | **1,005** | AST 遍历 + 服务器初始化 | ⚠️ walkAST 430 行 |
| **Query.fs** | **916** | fields / callers / field-writes / globals / reachable / data-sources | ⚠️ 57% 是格式化器 |
| QueryDiff.fs | 695 | diff-objects 双对象比较 | 格式化器有明显重复 |
| Report.fs | 504 | toPresentationModel + formatText + formatHtml | 含 200 行内嵌 CSS/JS |
| QueryProtocol.fs | 375 | implicit-protocols 分析 | 合理 |
| Server.fs | 302 | dispatch + REPL | 合理 |
| Analysis.fs | 258 | AnalysisContext + 索引 | 合理 |
| Fmt.fs | 257 | 共享格式化原语 | 合理 |
| Primitives.fs | 253 | access-sites + field-origins | 合理 |
| QueryEvents.fs | 242 | effective-events 分析 | 合理 |
| Graph.fs | 229 | 属性图构建 | 精简 |
| Types.fs | 228 | 共享类型定义 | 合理 |
| AccessView.fs | 187 | access-view 构建 | 精简 |
| Select.fs | 116 | 布尔代数 | 精简 |
| EventAlgebra.fs | 100 | 事件匹配代数 | 精简 |
| ExprClassify.fs | 98 | 表达式分类 | 精简 |
| AstCompare.fs | 91 | AST 结构比较 | 精简 |
| Compute.fs | 65 | 计算函数 | 精简 |
| Program.fs | 38 | 入口 | 最小 |

**前 4 文件占总代码量的 55%**（4,023 / 7,366）。

---

## 2. 结构概览

| 类别 | 数量 | 备注 |
|------|------|------|
| 格式化函数 (`format*` / `fmt*`) | **39** | 最大来源: Query.fs (8), Fmt.fs (15) |
| 类型定义 (`type`) | **96** | 最大来源: QueryHybrid (22), Types (15), Query (12) |
| StringBuilder 实例 | **23** | 每个格式化函数都新建一个 |
| `let ln` / `let blank` 样板绑定 | **59** | 同一模式在 6 个文件中重复 |

---

## 3. Bloat 热点排名

### 🔴 热点 1：`analyzePlanVerify` 与 `analyzeHybridVerify` 重复（QueryHybrid.fs）

| 函数 | 行数 |
|------|------|
| `analyzeHybridVerify` | 193 |
| `analyzePlanVerify` | 150 |

`analyzePlanVerify` 有 **~130 行** 与 `analyzeHybridVerify` 几乎逐字重复：
- 祖先链获取 → 子对象写入收集 → 父对象读取/写入收集
- 缺失字段分析 → 额外字段分析
- ds_map 遍历分析 → 覆盖率计算 → 结果组装

唯一差异：`analyzePlanVerify` 接受文本行输入（需要前 20 行解析逻辑）。

**可节省：80–100 行** — 提取共享管道函数。

---

### 🔴 热点 2：BFS 遍历模式重复 4 次（QueryHybrid.fs）

| 函数 | 行范围 | BFS 类型 |
|------|--------|----------|
| `collectObjectWrites` | 782–792 | Call 边 |
| `collectObjectWriteDetails` | 851–864 | BareCall 边 + scope |
| `getEpoEventSelfReads` | 895–912 | 事件→脚本 BFS |
| `analyzeEventFlow` | 952–963 | 脚本调用 BFS |

四处几乎相同的 BFS 模式，只是边类型和收集逻辑不同。

**可节省：30–40 行** — 提取参数化 `bfsCollect` 辅助函数。

---

### 🔴 热点 3：格式化器 StringBuilder 样板（6 个文件，39 个函数）

每个格式化函数都重复：
```fsharp
let sb = StringBuilder()
let ln s = sb.AppendLine(s: string) |> ignore
let blank () = sb.AppendLine("") |> ignore
```

23 处 `StringBuilder()` 实例化、59 处 `ln`/`blank` 绑定。

**可节省：~50 行** — 提取到 Fmt 模块（`Fmt.buildWith` 或类似的 builder 模式）。

---

### 🟡 热点 4：`formatContracts` 巨型格式化器（Query.fs, 219 行）

最大的单个格式化函数。4 个 section 之间有明显的结构重复：
- Section 1 "By Actor" (46 行) 和 Section 2 "By Field" (28 行) 是同一聚合逻辑的不同 pivot
- R/W 计数聚合模式在文件内至少出现 4 次

**可节省：30–40 行** — 提取 `groupAndRender` 辅助函数。

---

### 🟡 热点 5：`formatAccessView` 四段模板重复（Query.fs, 116 行）

4 种访问机制 section（with / DotAccess / EPO / AncestorCheck）遵循相同模板：
```fsharp
let xs = view.Accesses |> List.filter (fun a -> match a.Mechanism with PATTERN -> ...)
if not xs.IsEmpty then
    let extXs = xs |> List.filter (fun a -> not a.IsInternal)
    ln $"── MECHANISM ({xs.Length}: {extXs.Length} external) ──"
    // ... grouping + iteration
```

**可节省：~30 行** — 提取参数化 section 渲染器。

---

### 🟡 热点 6：`walkAST` 巨型函数（Extract.fs, 430 行）

12 参数、12 个语句类型分支，最大分支 118 行（FunctionCallNode）。包含：
- WithLoopNode 对象解析（93 行）— 5 种解析策略内联
- FunctionCallNode 事件/DS 操作（118 行）— 3 种 DS patching 策略内联

**属于内在复杂性（inherent complexity）**，但可通过提取子函数改善可读性。

---

### 🟡 热点 7：QueryDiff.fs 格式化器重复

| 模式 | 行数 | 重复度 |
|------|------|--------|
| "Only in Obj1" vs "Only in Obj2" | 16 | 100% |
| New/Lost event writes 格式化 | 30 | 95% |
| New/Lost event writes 计算 | 41 | 95% |

**可节省：~50 行**。

---

### 🟡 热点 8：`formatEventFlow` vs `formatEventFlowSummary` 结构重叠（QueryHybrid.fs）

| 函数 | 行数 |
|------|------|
| `formatEventFlow` | 64 |
| `formatEventFlowSummary` | 59 |

两者迭代事件、显示 define/use、展示依赖关系 — 约 70% 结构重叠。

**可节省：~30 行** — 合并或提取共享迭代逻辑。

---

### ⚪ 热点 9：Report.fs 内嵌 CSS/JS（~200 行）

`css` 常量 (~92 行) + `js` 常量 (~30 行) 内嵌在 F# 源码中。功能性代码仅 ~300 行。

**考虑**：移至外部文件（嵌入资源），但对行计不影响功能代码量。

---

### ⚪ 热点 10：近同构类型定义（Query.fs）

`FieldWriteRef`、`GlobalAccessRef`、`CallerEntry` 是近乎相同的记录类型（字段名重叠：`Field`, `CodeEntry`, `OwnerObject`, `Kind`）。

**潜在节省**：合并为统一的 `AccessRef` 类型。但需要评估对下游格式化器的影响。

---

## 4. 节省估算汇总

| 热点 | 可节省行数 | 难度 | 优先级 |
|------|-----------|------|--------|
| PlanVerify/HybridVerify 合并 | 80–100 | 中 | P0 |
| StringBuilder 样板提取 | ~50 | 低 | P1 |
| QueryDiff 格式化/计算重复 | ~50 | 低 | P1 |
| BFS 辅助函数提取 | 30–40 | 低 | P1 |
| formatContracts 聚合提取 | 30–40 | 低 | P2 |
| formatAccessView 模板提取 | ~30 | 低 | P2 |
| EventFlow/EventFlowSummary 合并 | ~30 | 中 | P2 |
| **合计** | **~300–340** | | |

**预计可将代码库从 7,366 行缩减至 ~7,000–7,050 行（约 4.5% 缩减）。**

---

## 5. 结构性质分析

### 代码质量分布

```
Extract     (1,005)  ████████████████████  — 内在复杂: AST 遍历 + 对象解析
QueryHybrid (1,407)  ████████████████████████████  — 类型(26%) + 格式化(28%) + 计算(36%)
Query       (  916)  ██████████████████  — 格式化占 57%, 计算仅 21%
QueryDiff   (  695)  ██████████████  — 单个 397 行计算 + 132 行格式化
Report      (  504)  ██████████  — 200 行嵌入 CSS/JS
其余 15 文件 (2,839)  — 平均 189 行/文件，结构健康
```

### 真正的 bloat vs 内在复杂性

| 类别 | 行数 | 占比 |
|------|------|------|
| **可消除的重复** | ~300–340 | 4.5% |
| **可重构但不可消除** (walkAST 等) | ~500 | 6.8% |
| **必要代码** | ~6,500+ | ~88% |

结论：代码库整体健康，bloat 控制在 5% 以内。主要问题是**格式化器的结构性重复**，而非计算逻辑膨胀。

---

## 6. 推荐的下一步

1. **P0**: 合并 `analyzePlanVerify` 和 `analyzeHybridVerify` 的共享管道
2. **P1**: 提取 `Fmt.withBuilder` 消除 StringBuilder 样板
3. **P1**: 统一 QueryDiff.fs 的对称 section 渲染
4. **P1**: 提取 `bfsCollect` 图遍历辅助函数
5. **P2**: 重构 `formatContracts` 和 `formatAccessView` 的重复 section
