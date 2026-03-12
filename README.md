# gml_analyzer

F# 静态分析工具，对 Stoneshard `data.win` 进行反编译和代码智能分析，产出字段 schema、读写引用索引、调用图、可达性分析、协议提取和对象差异比较。

## 架构

```
┌─────────────────────────────────────────────────────────────────┐
│                     Program.fs (server 入口)                     │
├─────────────────────────────────────────────────────────────────┤
│                  Server.fs (REPL + 命令路由)                     │
├───────────────────────────┬─────────────────────────────────────┤
│   Report.fs (HTML/Text)   │   Fmt.fs (shared formatting)       │
├───────────────────────────┼─────────────────────────────────────┤
│       Query.fs            │ QueryEvents.fs │ QueryDiff.fs       │
│ (fields/callers/writes/   │ (effective-    │ (diff-objects)      │
│  access-view/globals)     │  events + EU)  │                    │
├───────────────────────────┼────────────────┤                    │
│  AccessView.fs            │ QueryProtocol.fs│ QueryHybrid.fs    │
│  (lineage ref view)       │ (protocols +   │ (hybrid-verify +   │
│                           │  event-matrix) │  event-flow)       │
├───────────────────────────┼─────────────────────────────────────┤
│  Primitives.fs            │   Analysis.fs                       │
│  (protocol extraction     │   (AnalysisContext indexes,         │
│   primitives)             │    hierarchy, reachability,         │
│                           │    TargetScope, resolveEntryInfo)   │
├───────────────────────────┴─────────────────────────────────────┤
│                  Extract.fs (data.win → CodeIR)                 │
│           serverInit: 反编译 + AST 缓存 + walkAST               │
├─────────────────────────────────────────────────────────────────┤
│                   Types.fs (IR type definitions)                │
└─────────────────────────────────────────────────────────────────┘
```

Server 模式常驻进程：启动时一次性反编译 + 构建索引 (~8s)，之后每次查询毫秒级响应。

| 层 | 职责 | 耗时特征 |
|----|------|---------|
| **Extract** | 从 data.win 反编译全部 AST，缓存 + walkAST → CodeIR | ~8s，启动时一次性 |
| **Analysis** | 构建 16+ 索引，可达性 BFS，TargetScope 缓存 | ~100ms |
| **Query** | 执行分析查询，生成文本输出 | 毫秒级 |

---

## 启动

```powershell
cd datamine/gml_analyzer
dotnet run -- server "C:\path\to\data.win"
```

启动后进入 REPL，每个命令输出以 `---END---` 哨兵结尾。输入 `quit` 退出。

---

## 命令参考

| 命令 | 说明 |
|------|------|
| `query <object> [--depth N] [--summary] [--contracts] [--external-only]` | 字段分析 (声明/覆盖/引用/provenance) |
| `callers <script>` | 调用链分析 (直接 + 传递调用者) |
| `field-writes <field>` | 全局字段写入点搜索 |
| `effective-events <object>` | 继承链事件合并表 (DEF/OVR/EXT) + EU dispatch map |
| `access-view <object>` | 统一 lineage 引用视图: with/dot-access/EPO/ancestor-check |
| `query-global <variable>` | 全局变量读写搜索 (含 ds_map key 分解) |
| `diff-objects <obj1> <obj2>` | 比较两对象的字段/事件/dispatch 差异 |
| `protocols <object>` | 协议签名提取 (外部代码的使用模式) |
| `event-matrix <object>` | 事件协议矩阵 (继承链事件定义/覆盖/扩展 + 触发者) |
| `hybrid-verify <child> <parent>` | 验证 child 对 parent 外部契约的实现覆盖率 |
| `event-flow <object> [--summary]` | 跨事件 def-use 链和未解析读取 |
| `plan-verify <parent> <spec-file>` | Spec 文件对 parent 的验证 |
| `ping` | 健康检查 |
| `help` | 命令列表 |

示例 REPL 会话:

```
> query o_inv_slot --summary
... (字段分析输出) ...
---END---
> diff-objects o_inv_slot o_inv_consum
... (差异比较输出) ...
---END---
> hybrid-verify o_inv_consum o_inv_slot
... (覆盖率验证输出) ...
---END---
> quit
bye
---END---
```

---

## Hints 系统

`hints/` 目录下的 JSON 文件为分析器提供人工标注：

| 文件 | 用途 |
|------|------|
| `factories.json` | 工厂函数 → 创建的对象类型 (with-block 目标解析) |
| `registries.json` | 数据驱动的 accessor 函数 → backing store + provenance 模板 |

扩展方式：向 JSON 文件添加条目，无需修改 F# 代码。

---

## 构建

```powershell
cd datamine/gml_analyzer
dotnet build
```

依赖: .NET 10.0, Underanalyzer (vendor submodule)

---

## 文档

| 文档 | 用途 |
|------|------|
| [SERVER_MODE_PLAN.md](SERVER_MODE_PLAN.md) | 技术方案 + Roadmap + 增强方向 |
| [docs/REVIEW.md](docs/REVIEW.md) | 代码质量优化记录 (已完结) |
| [docs/HYBRID_ANALYSIS_REVIEW.md](docs/HYBRID_ANALYSIS_REVIEW.md) | HybridEmit 可行性分析 (已完结) |
| [docs/STATIC_ANALYSIS_REVIEW.md](docs/STATIC_ANALYSIS_REVIEW.md) | 理论基础 + 精度极限 (参考) |
