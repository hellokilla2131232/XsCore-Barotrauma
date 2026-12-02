# 竞品分析：Rebound Guard（深渊不卡）与本模组定位

> 分析时间：2026-12-02
> 对象：`Barotrauma Performance & Anti-Rubberband` v0.4.8（工坊 3848036735）
> 作者：NewBlackovo，源码 https://github.com/NewBlackovo/mod-optimization

## 一、规模对比

| 项 | Rebound Guard | XsCore |
| --- | --- | --- |
| C# 文件 | 49 个 | 4 个 |
| 代码量 | 338 KB / 约 6,000 行 | 224 KB / 约 5,000 行 |
| 补丁模块 | 17+ | 22 个方法 |
| 服务端支持 | 支持 | 客户端专用 |
| 配置 | 根目录 txt + profile | 游戏内面板 |
| 诊断 | F7 浮窗 + CSV | 日志（默认关） |
| 每项补丁的安全校验 | IL 指纹 / 语义指纹 | 无 |

## 二、核心差异：两条不同的路

| 维度 | Rebound Guard | XsCore |
| --- | --- | --- |
| 原则 | **行为等价，不降频率、不削减功能** | **降频，行为略变** |
| 省什么 | 算得慢的部分（冗余分配、O(n²) 查询） | 算得多的部分（少算几次） |
| 验证 | IL 指纹 + 真服对拍 | 计时探针 + 帧时间 |
| 安全 | 每项独立校验，冲突回退原版 | 无 |

它在 README 中明确写道：

> 怪物、病症和混合场景的平均每 tick 基本不变（±1%），那部分时间主要花在原版物理和 AI 上。

**结论：AI 是它的盲区，因为「不降频」是它的设计原则。这正是 XsCore 的价值区域。**

## 三、模块对照

### 它做了、我们没做

| 模块 | 作用 |
| --- | --- |
| LuaEventFastPath | LuaCs 事件管线零分配、无订阅者跳过查询 |
| NearbyItemIndex | 物品空间标签索引（645 行，最大单文件） |
| EntityEventIndex | 服务端网络事件去重索引 |
| UpgradeSanityFastPath | 开局升级检查去重（8000 物品 3.5s → 0.2s） |
| AutoItemPlacerFastPath | 站点物资放置（1.5s → 0.16s） |
| IslandTimerFix | 物理关节调试计时器（测了没人读，1.6% → 0） |
| VoltageFastPath | Powered.Voltage 零分配 |
| GcPacing | 大缓存 CPU 上主动 gen0，防 800ms 冻结 |
| CorrectionPatch | 位置回弹修正 |
| ColliderUpdateFix | 修原版角色碰撞体每 tick 更新两次 |

### 我们做了、它没做

| 模块 | 效果（实测） |
| --- | --- |
| cachePlayerDist | U:Character 22~35ms → 3.18~8.47ms |
| applyInterval | CharacterHealth.Update 0.51~0.84ms → 0.05~0.08ms |
| AILodPlugin | AI Update 跳过率 94% |
| projInterval | 表现层帧节流 |
| GetItemsCachePlugin | Submarine.GetItems 命中率 43~50% |

### 两边都有但做法不同

| 目标 | 它 | 我们 |
| --- | --- | --- |
| 附近物品 | 建空间索引 | 缓存返回列表 |
| 诊断 | F7 浮窗 + CSV | 日志文件 |
| GC | 运行期主动 gen0 | 只统计停顿 |

## 四、兼容性判断

**高度互补，可以共存。**

分工：
- 它管底层（LuaCs 桥、网络队列、物理约束、物品索引、原版 bug）
- 我们管上层（AI 行为频率、状态效果结算频率、角色距离计算）

需要实测确认的三处：

| 风险点 | 说明 |
| --- | --- |
| 附近物品 | 它建索引、我们缓存列表，作用同一块，理论不冲突 |
| LuaCs 事件 | 它优化管线，我们的 xsperffix.lua 订阅战斗事件；它声称有订阅者时照常触发 |
| GC | 它主动 gen0，我们的日志在统计停顿，可能看到它触发的回收 |

## 五、值得借鉴的四件事

### 1. GC 节奏（我们 1.5.0 要做的）

它的实现只有几行核心逻辑：

```csharp
int gen0 = GC.CollectionCount(0);
long allocated = GC.GetTotalAllocatedBytes(false);
if (gen0 != lastGen0) { lastGen0 = gen0; baseline = allocated; return; }
if (allocated - baseline < threshold) return;
GC.Collect(0, GCCollectionMode.Forced, blocking: true);
```

关键在判断逻辑：只在「分配了 N MB 但 GC 还没发生」时才动手。桌面 CPU 上自然回收总是先来，所以不会误触发 —— 自适应硬件，无需预设。

我们原计划的「加载后主动 Gen2」没有这个自适应能力。

### 2. 代码指纹校验

每项补丁启用前校验目标方法的 IL 哈希或语义指纹，遇到未知版本直接回退原版。

我们目前只能靠编译通过判断兼容 —— 而编译通过只说明方法签名没变，不代表方法体行为没变。

### 3. profile=baseline

一行配置关掉全部优化，方便 A/B 对照。我们目前要改 10 个 cfg 项。

### 4. 它修的两个原版 bug

- 角色碰撞体每 tick 更新两次（让位置修正更突兀）
- LuaCs 加载器计数泄漏（偶尔加载两次，第二次失败会把第一次的补丁全删掉）

第二条正好解释了我们遇到的「双实例」问题 —— 原来 LuaCs 自身就有这个缺陷。

## 六、1.5.0 路线图

### P0

**① GC 节奏控制**

现状（自有实测）：加载后首个 30 秒 GC 停顿 13,824ms（占 46%），145 次 Gen2，堆峰值 5565MB；之后降到 2.4~8.6%。

方案：
- 加载期：loading screen 期间主动 `GC.Collect(2, Forced, blocking)`，把 3.6GB 压到 1.9GB
- 运行期：借鉴它的自适应，分配超过 N MB 且 GC 未发生 → 主动 gen0

钩子位置：它是 `GameScreen.Update` 的 postfix；我们需要挂在 GameScreen 初始化完成后（读条界面还在时）。

验证指标：`GC停顿 | 本周期=` 从 13,824ms 降到 2,000ms 以下。

**② 代码指纹校验**

第一版做粗粒度：整方法体哈希 + 已知版本表。不匹配则不启用该项并在日志标注。

### P1

**③ LuaCs 事件管线降频**

它做的是「行为等价」优化（零分配、无订阅者跳过），我们能补的是「有订阅者也降频」。

风险：Lua 模组依赖事件及时性，必须逐个评估，不能一刀切。

**④ Human 的 58% 未归因**

现状：Human 单次 1.98ms，已归因 0.84ms（42%），未归因 1.14ms 在 675 IL 的内联代码里。

做法：给 Character.Update 内部各子方法调用点单独计时，按「调用位置」而非方法名分组。

### P2

**⑤ profile=baseline 一键对照**
**⑥ 面板显示「哪项因版本不匹配被关」**

### 明确不做

| 项 | 原因 |
| --- | --- |
| 附近物品索引 | 它的 NearbyItemIndex 已经做得更彻底 |
| 网络事件去重 | 服务端专用，我们是客户端 mod |
| 物理约束并行 | 它的 ParallelConstraintPreparation 已覆盖 |
| LuaCs 双实例 bug | 它已修复，我们只需检测 |
| 原版碰撞体双更新 | 同上 |
| 船员 LOD | 玩法取舍，玩家接受度未知 |

## 七、开工前的前提

如果玩家同时装两个 mod，GC 部分会重叠：
- 它：大缓存 CPU 上主动 gen0
- 我们：加载期主动 gen2

触发条件不同，理论不冲突。但若它已在桌面 CPU 上解决问题，我们 ① 的价值就集中在「堆特别大的场景」。

开工前建议先测一组：

```
只装 XsCore   → 加载期 GC 停顿多少
两个都装       → 加载期 GC 停顿多少
```

若两个都装已不卡，① 可降到 P1，先做 ② 和 ④。