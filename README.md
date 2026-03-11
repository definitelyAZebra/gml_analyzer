# gml_analyzer

F# 静态分析工具，对 Stoneshard `data.win` 进行反编译和代码智能分析，产出字段 schema、读写引用索引、调用图、可达性分析、协议提取和对象差异比较。

## 架构

```
┌─────────────────────────────────────────────────────────────────┐
│                        Program.fs (CLI)                         │
│  extract │ query │ callers │ field-writes │ effective-events │…  │
├───────────────────────────┬─────────────────────────────────────┤
│   Report.fs (HTML/Text)   │   Fmt.fs (shared formatting)       │
├───────────────────────────┼─────────────────────────────────────┤
│       Query.fs            │ QueryEvents.fs │ QueryDiff.fs       │
│ (fields/callers/writes/   │ (effective-    │ (diff-objects)      │
│  access-view/globals)     │  events + EU)  │                    │
├───────────────────────────┼────────────────┤                    │
│  AccessView.fs            │ QueryProtocol.fs                    │
│  (lineage ref view)       │ (protocols + event-matrix)          │
├───────────────────────────┼─────────────────────────────────────┤
│  Primitives.fs            │   Analysis.fs                       │
│  (protocol extraction     │   (AnalysisContext indexes,         │
│   primitives)             │    hierarchy, reachability,         │
│                           │    TargetScope, resolveEntryInfo)   │
├───────────────────────────┴─────────────────────────────────────┤
│                  Extract.fs (data.win → CodeIR)                 │
├─────────────────────────────────────────────────────────────────┤
│                   Types.fs (IR type definitions)                │
└─────────────────────────────────────────────────────────────────┘
```

三层设计，明确分离性能开销：

| 层 | 职责 | 耗时特征 |
|----|------|---------|
| **Layer 1 (Extract)** | 从 data.win AST 提取 CodeIR，写入 JSON 文件 | ~3 分钟，一次性操作 |
| **Layer 2 (Analysis + Query)** | 加载 CodeIR，构建索引，执行分析查询 | 秒级，可重复执行 |
| **Layer 3 (Format)** | 生成 Text / JSON / HTML 输出 | 毫秒级 |

通常工作流：先运行 `extract` 一次，再反复用查询命令探索。

---

## 源文件说明

| 文件 | 行数 | 职责 |
|------|------|------|
| **Types.fs** | IR 类型定义 | CodeIR, CodeEntryIR, VarAccess, FieldDecl, ObjectCodeMap 等 |
| **Extract.fs** | 提取层 | data.win → CodeIR JSON (反编译 + AST 遍历) |
| **Analysis.fs** | 分析引擎 | AnalysisContext 预建索引, TargetScope 缓存, 可达性 BFS, resolveEntryInfo |
| **Fmt.fs** | 格式化原语 | 共享的文本/表格格式化工具 |
| **AccessView.fs** | 引用视图 | 单遍扫描构建 lineage 级引用表 (with/dot/EPO/ancestor-check) |
| **Primitives.fs** | 协议原语 | collectAccessSites, extractSignatures, groupIntoProtocols |
| **Query.fs** | 核心查询 | analyzeFields, analyzeCallers, analyzeFieldWrites, analyzeGlobalAccesses, formatAccessView |
| **QueryEvents.fs** | 事件查询 | analyzeEffectiveEvents (事件继承表 + EU dispatch map) |
| **QueryDiff.fs** | 差异比较 | analyzeDiffObjects (字段/事件/dispatch 表面差异) |
| **QueryProtocol.fs** | 协议提取 | analyzeProtocols, analyzeEventProtocol (event-matrix) |
| **Report.fs** | 报告层 | toPresentationModel → formatText / formatHtml |
| **Program.fs** | CLI 入口 | 命令分发, runQuery 管线 |

---

## CLI 命令

```
gml_analyzer extract           <data.win>  [-o output/code_ir.json] [--dump-gml <dir>]
gml_analyzer query              <object>   [-i ir.json] [-o out] [--html/--json] [--depth N] [--summary] [--contracts] [--external-only]
gml_analyzer callers            <script>   [-i ir.json] [-o out] [--json]
gml_analyzer field-writes       <field>    [-i ir.json] [-o out] [--json]
gml_analyzer effective-events   <object>   [-i ir.json] [-o out] [--json]
gml_analyzer access-view        <object>   [-i ir.json] [-o out] [--json]
gml_analyzer query-global       <variable> [-i ir.json] [-o out] [--json]
gml_analyzer diff-objects       <obj1> <obj2> [-i ir.json] [-o out] [--json]
gml_analyzer protocols          <object>   [-i ir.json] [-o out] [--json]
gml_analyzer event-matrix       <object>   [-i ir.json] [-o out] [--json]
```

| 命令 | 说明 |
|------|------|
| `extract` | 加载 data.win，反编译全部 AST，提取 CodeIR |
| `query` | 字段分析 (声明/覆盖/内部引用/外部引用/provenance) |
| `callers` | 调用链分析 (直接 + 传递调用者) |
| `field-writes` | 全局字段写入点搜索 |
| `effective-events` | 继承链事件合并表 (DEF/OVR/EXT) + EU dispatch map |
| `access-view` | 统一 lineage 引用视图: with/dot-access/EPO/ancestor-check |
| `query-global` | 全局变量读写搜索 (含 ds_map key 分解) |
| `diff-objects` | 比较两对象的字段/事件/dispatch 差异 |
| `protocols` | 协议签名提取 (外部代码的使用模式) |
| `event-matrix` | 事件协议矩阵 (继承链事件定义/覆盖/扩展 + 触发者) |

示例:

```powershell
# 提取 CodeIR (一次性)
dotnet run -- extract "C:\path\to\data.win" -o output/code_ir.json

# 字段分析 → HTML 报告
dotnet run -- query o_inv_slot -i output/code_ir.json -o output/o_inv_slot.html --html

# 比较两个对象
dotnet run -- diff-objects o_inv_slot o_inv_consum -i output/code_ir.json

# 协议提取
dotnet run -- protocols o_inv_slot -i output/code_ir.json
```

---

## Analysis.fs — 分析引擎

### AnalysisContext

`build()` 在加载 CodeIR 后 ~50-150ms 预建以下索引：

| 索引 | 键 → 值 | 用途 |
|------|---------|------|
| `EntryIndex` | entry name → CodeEntryIR | O(1) 代码条目查找 |
| `ObjectByName` | object name → ObjectInfo | O(1) 对象查找 |
| `CodeToObject` | entry name → object name | 条目→所属对象 |
| `ObjectCodeMapIndex` | object name → ObjectCodeMap | O(1) 事件列表查找 |
| `CallGraph` | caller → callee list | 正向调用图 |
| `ReverseCallGraph` | callee → caller list | 反向调用图 |
| `BareCallGraph` | caller → callee list | 排除 with-block 内调用的正向图 |
| `FieldWriteIndex` | field name → write sites | 写入点搜索 |
| `FieldReadIndex` | field name → read sites | 读取点搜索 |
| `WithEdgeIndex` | object → with() 调用者 | with 块目标 |
| `WithContextCalls` | with-target → (caller, callee) | with 上下文内的调用 |
| `ScriptReturnIndex` | script name → return exprs | 返回表达式 |
| `AncestorCheckIndex` | object → checker entries | 类型分派检查 |
| `RegistryHints` | accessor → RegistryHint | 人工标注 provenance |

### TargetScope (缓存)

`buildTargetScope(target)` 预计算并缓存 (进程生命周期内):

```fsharp
type TargetScope = {
    TargetObject: string
    AncestorChain: string list     // target first, root last
    AncestorSet: Set<string>
    DescendantSet: Set<string>
    LineageSet: Set<string>        // ancestors ∪ descendants
    Reachable: Map<string, ReachReason>  // 5-phase BFS
    CalledFromDirect: Set<string>
}
```

### 可达性分析 (5-phase BFS)

| 阶段 | 触发条件 | 图 |
|------|---------|-----|
| Direct | target 本身的代码条目 | — |
| ViaWith | with(target) 调用者 | WithEdgeIndex |
| ViaEPO | event_perform_object(target, ...) | — |
| ViaCall | 调用了上述条目的代码 | CallGraph (forward BFS) |
| CalledFromDirect | 被 Direct 集合调用的脚本 | BareCallGraph (不跨 with) |

### resolveEntryInfo

```fsharp
/// O(1) 解析代码条目的所属对象和事件名。
val resolveEntryInfo: ctx → entryName → (ownerObject option * eventName option)
```

使用 `ObjectCodeMapIndex` 替代 O(N) `List.tryFind`，被 Query/AccessView/QueryEvents/QueryDiff 共享调用。

---

## Registry Hints

`hints/registries.json` — 人工标注的 accessor 函数 provenance 映射。

当分析中的 `WrittenExpr` 匹配 accessor 的调用形式时，自动从 entries 表提取参数并替换为 provenance 模板字符串。

扩展方式：向 JSON 文件添加条目，无需修改 F# 代码。

---

## 构建

```powershell
cd datamine/gml_analyzer
dotnet build
```

依赖: .NET 10.0, Underanalyzer (vendor submodule)
