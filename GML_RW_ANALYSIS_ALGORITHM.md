# GML 实例变量读写分析算法 (bytecode17)

> 本算法仅针对 GMS2 bytecode17 版本。其他 bytecode 版本的 `self`/`other`/`with` 语义可能不同，不保证适用。

## 术语

| 术语 | 含义 |
|------|------|
| **code** | 一个 event handler 或一个函数的完整代码体 |
| **scope** | 当前节点在 AST 中的词法位置，包含 with 嵌套信息 |
| **handler 主人** | 拥有该 event handler 的 object（在 object 定义中声明） |
| **epo/ep/eu** | `event_perform_object` / `event_perform` / `event_user`，调度事件代码执行的函数 |
| **resolve(x, scope)** | 推断 x 指向哪个对象类型 |

## 主算法：遍历实例变量节点

遍历所有 GML 反编译 AST，只 visit **实例变量访问节点**。

### Case I — `a.b` 形式（显式限定）

读写对象 = `resolve(a, scope)`

### Case II — 裸 `b`（无限定符）

#### II.1 — 节点被至少一个 `with` 包裹

读写对象 = `resolve(innermost_with.target, parent_scope_of(innermost_with))`

> 注意：`with(X)` 的 target `X` 是在 **with 外层 scope** 中求值的。

#### II.2 — 节点外没有 `with`

##### II.2.1 — code 为 event handler

###### II.2.1.1 — collision event

读写对象 = handler 主人

> collision event 中裸变量天然属于 `self` = handler 主人。

###### II.2.1.2 — 非 collision event，存在 epo/ep/eu 调用链到达此 handler

handler 主人记录为**潜在**读写对象（因为 handler 也可能被自身 object 直接触发）。

追溯 epo/ep/eu 的 **call site** → call site 处的 `self`（即调用者的上下文）就是 handler 内部的 `self` → 对该 call site 的 self 执行 `resolve(self, caller_scope)`。

> **关键**：epo **不改变** self/other 上下文，只借用目标 object 的事件代码在当前 self 上执行。所以追溯的是 call site 的 self，不是 epo 的第一个参数。

###### II.2.1.3 — 非 collision event，不存在 epo/ep/eu

读写对象 = handler 主人（仅自身触发）

##### II.2.2 — code 为函数

分析所有 call site。对每个 call site，读写对象 = `resolve(self, caller_scope)`。

结果为所有 call site 结果的 **union**（over-approximation）。

---

## resolve(x, scope)

### Case 1 — x 不是 `other` 也不是 `self`

返回 x 的类型。

> ⚠️ **DFA 注意点**：若 x 是**局部变量**（如 `var a = instance_create_layer(x, y, "layer", obj_X); a.hp = 10`），完整分析需要 reaching definitions（数据流分析）来追溯 `a` 的赋值。
>
> 实用策略：
> - **不做**：标记为 `Unknown`
> - **轻量**：pattern match `var x = instance_create*(…, obj_X)` 等直接赋值模式
> - **完整**：intra-procedural reaching definitions (DFA)

### Case 2 — x 为 `self`

#### 2.1 — scope 被至少一个 `with` 包裹

`self` inside `with(T)` = T（with 目标，与裸变量一致）

→ `resolve(T, parent_scope_of(innermost_with))`

#### 2.2 — scope 外没有 `with`

##### 2.2.1 — code 为 event handler

返回 handler 主人的类型。

##### 2.2.2 — code 为函数

分析所有 call site → `union(resolve(self, caller_scope) for each caller)`

### Case 3 — x 为 `other`

#### 3.1 — scope 被至少一个 `with` 包裹

`other` inside `with(T)` = `with` 外层进入前的 `self`

→ `resolve(self, parent_scope_of(innermost_with))`

#### 3.2 — scope 外没有 `with`

##### 3.2.1 — code 为 collision event handler

返回碰撞对方的类型（collision event 定义中声明的对方 object）。

##### 3.2.2 — 非 collision event handler，存在 epo/ep/eu 调用链

追溯 call site → call site 处的 `other` 就是 handler 内部的 `other`

→ `resolve(other, caller_scope)`

##### 3.2.3 — 非 collision event handler，不存在 epo/ep/eu

**Malformed code** — `other` 在此上下文中无有意义的定义。

##### 3.2.4 — code 为函数

分析所有 call site → `union(resolve(other, caller_scope) for each caller)`

---

## 终止性保证

resolve 可能递归（epo 追溯、call site 追溯、with 层剥离）。

必须维护 **visited set**（以 `(code, scope_position)` 为 key）防止循环。遇到已访问节点时返回 `Unknown`。

---

## Edge Cases 速查

| 场景 | 处理 |
|------|------|
| `self.b` | Case I，a=self → resolve(self, scope) |
| `other.b` | Case I，a=other → resolve(other, scope) |
| `with(other) { b }` | II.1，target=other → resolve(other, parent_scope) |
| `with(A) { with(B) { other.x } }` | Case I，a=other → resolve(other, scope_inside_B) → Case 3.1 → resolve(self, scope_inside_A) → Case 2.1 → resolve(A, scope_outside) → **A** |
| nested with 中 `self` | resolve(self, inner_scope) → Case 2.1 → resolve(innermost_with_target, parent_scope) → 直接得到目标类型 |
| `a.b` 且 a 为局部变量 | resolve(a) → Case 1 → 需要 DFA（见上方注意点） |
| alarm event 中裸 `other` | 3.2.3 → malformed（alarm 无 other 语义） |
| alarm event 中裸 `b` | II.2.1.3 → handler 主人（alarm 由 owner 自触发） |
