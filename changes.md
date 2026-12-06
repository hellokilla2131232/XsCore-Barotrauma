# XsCore 更新日志

## 1.4.1

这一版全是 bug 修复，没有新功能。修的是 1.4.0 上线后暴露的问题。

### 修复：AI 会卡住不动

降频时 Prefix 返回 false，跳过的是完整的 `Character.Update`（675 条指令）——
包括位置、动画、状态结算，全都停 0.35 秒。

而保护条件只有一个固定距离（900px）。900px 外但屏幕上看得见的 AI，
就表现为「站着不动 0.35 秒」。

现在加了两道保护：

1. **相机视野保护**：只要 `Character.IsVisible` 为 true 就不降频。
   引擎的 `DoVisibilityCheck` 会把角色包围盒（含所有肢体灯光范围）
   与相机 WorldView 做相交判断 —— 灯光照亮的角色也算可见，比固定像素准得多。

2. **多人时放大保护半径到 1600px**：主机的 `IsVisible` 只覆盖主机自己的相机，
   客户端玩家的视野只能靠「离最近任何玩家的距离」兜底。
   1600px 配合默认 `farRadius=2000`，只剩 1600~2000 的窄窗口会降频。

服务端 / 专用服务器没有相机，`IsVisible` 恒为 false，不影响降频收益。

### 修复：多人时客户端看到的 AI 更卡

多人主机降频时，服务端 0.35 秒才更新一次 AI 位置，同步给客户端后
客户端插值出来就是跳跃感 —— 这是「服务端降频 = 客户端卡顿」的固有矛盾。

除了上面的视野保护，多人时还把闲置间隔压到 0.12 秒以内。
人眼识别停顿的阈值约 100~150ms，0.12 秒看起来只是「稍微迟钝」，不是「卡住」。

### 修复：AI 降频的 Prefix 会重复执行

`PatchAll` 里用 `IsAssignableFrom` 枚举子类，`Character` 自己也会通过，
于是 `Character.Update` 和 `AICharacter.Update` 都被挂了 Prefix。
而 `AICharacter.Update` 内部会调 `base.Update()`，同一次更新进两次 Prefix。

加了线程内深度控制（`_aiDepth`），内层直接放行。
和诊断计时那边的 `_charDepth` 是同一套做法。

### 修复：状态效果拦截器在热路径上做反射和字符串分配

`StatusEffect.Apply` 的拦截器每次调用都做这些事：

| 操作 | 开销 |
| --- | --- |
| `_intervalField.GetValue()` 反射 + 装箱 | ~80ns |
| `_typeProp.GetValue().ToString()` 反射 + 枚举转字符串 | ~280ns |
| `BuildSignature` 内部 2 次 ToString + 1 次拼接 | ~300ns |
| HashSet / Dictionary 写入 | ~50ns |

实测调用量 314 万次 / 30 秒，合计约 7% CPU。
而且这些开销分散在几十万次调用里，区块计时完全看不到 ——
这就是「归因覆盖只有 6.2% 却仍然卡」的原因。

现在改成直接字段访问（`__instance.Interval` / `__instance.Type`）+ 枚举整数比较，
签名统计降频到每 64 次采样一次，配置热重载降到每 256 次。
单次检查从约 700ns 降到约 100ns。

同样修了 `IsBehaviorEntity` 里的 `Identifier.ToString()`（改成 `.Value`，零分配）
和受伤事件探针里的字符串拼接。

实测：累计分配 67,335 MB → 55,965 MB（−17%）。

### 修复：filelist.xml 缺 LuaCs 依赖声明

没有 `<Dependency identifier="luacs">` 时，玩家没装 LuaCs 也能加载本模组，
但 C# 插件静默失效 —— 面板空白、控制台无报错，看起来就是「装了没用」。

现在补上了声明，游戏会明确提示缺少前置。

### 多人职责划分

四个插件现在都有 `IsAuthority()` 判断：

| 补丁 | 生效范围 |
| --- | --- |
| `applyInterval`（状态效果节流） | 只在权威（单人 / 主机） |
| `AILodPlugin`（AI 降频） | 只在权威（单人 / 主机） |
| `cachePlayerDist` | 两端（纯计算，不影响结果） |
| `projInterval` | 两端（纯渲染） |

纯客户端降频只会让本地显示慢于服务端，没有任何收益 —— 现在直接跳过。

启动日志会打出身份：

```
[XsAILod] 已加载 | ... | 多人·权威（主机，AI 降频生效）
[XsStatusThrottle] 身份 | 多人·客户端（状态效果节流已跳过）
```

### 关于 `GameMain.Server` 的一个坑

原本计划用 `GameMain.Server != null` 判断权威，实际不存在这个成员：

```
GameMain.NetworkMember  =  return GameMain.Client      (IL=2: ldsfld Client; ret)
GameClient.IsServer     =  恒返回 false                (IL=2: ldc.i4.0; ret)
GameServer 类型         =  在 DedicatedServer.dll
```

所以只能靠 `GameClient.IsServerOwner` 判断（ownerKey 在构造时传入）：
单人返回 true，游戏内开服返回 true，加入别人的服返回 false。

### 诊断改进

- 区块计时补全物种归属：`CharacterHealth` / `AIController` / `Affliction`
  通过 `.Character` / `.Source` 反查，18 个目标里 14 个能带物种前缀
- AILod 结果行新增 `已patch N 个` 和 `视野保护 N`，便于确认保护是否生效
## 1.4.0

这一版做的是**先把测量修对，再照着数据优化**。前面几版一直在调参数，但计时本身是错的 ——
`Char` 和 `Aff` 两个关键指标长期显示 0，等于闭着眼调。

修好测量后找到三个真正的大头，其中最大的一个跟怪物完全无关。

### 性能

**`GetDistanceToClosestPlayer` 的 O(n²) 遍历（最大单项收益）**

原版每帧对每个角色都要遍历全场角色算「离最近玩家多远」：

```csharp
foreach (Character c in Character.CharacterList)
{
    if (!c.IsRemotePlayer) continue;
    dist = Min(dist, DistanceSquared(c.WorldPosition, this.WorldPosition));
    if (c.ViewTarget != null) dist = Min(dist, ...);
}
```

33 个角色就是每帧 1089 次距离计算。而且它跑在 LuaCs 的 `Update` 节流判断**之前**，
所以 `CharacterUpdateInterval` 设多大都省不掉。

现在按角色缓存结果，默认每 8 帧（约 130ms）重算一次。`O(n²)` → `O(1)`。

**实测：`U:Character` 从 22~35ms 降到 3.18~8.47ms。**

**`Character.ApplyStatusEffects` 帧节流**

这个函数每帧对每个角色调 3 次，内部会 `get_AllItemsMod` + `get_AllPropertyObjects`
遍历背包所有物品的所有组件（387 IL）。

新增 `applyInterval=3`，每 3 帧执行一次，跳过率实测 63.6~71.4%。
**关键是跳过的 `deltaTime` 会累积，下次执行时一并补上**，所以回血、中毒、流血这类
按 dt 累加的效果不会被少算。

紧急情况一律放行：玩家本人 / 死亡 / 加压 / 手持物品 / 抓住别人 / 血量低于 50% / 快速移动。

**实测：`CharacterHealth.Update` 单次从 0.51~0.84ms 降到 0.05~0.08ms。**

**新增 `CacheExtPlugin`**

一个可扩展的缓存框架，当前挂三个目标，每项独立开关，默认关闭：

| 开关 | 缓存什么 | 失效策略 |
|---|---|---|
| `cacheItemComponent` | `Item.GetComponent<T>` | 组件表不变，长期缓存 |
| `cacheActiveEffect` | `Affliction.GetActiveEffect` | strength 变化 < 0.5 时命中 |
| `cacheHulls` | `Submarine.GetHulls` | TTL 0.5s |

全部用 `ConditionalWeakTable`，物品或 affliction 被移除后自动回收，不会像 `Dictionary`
那样永久持有引用。

### 修复

**放行阈值导致怪物永远不被节流（严重）**

`ApplyStatusEffects` 节流的放行条件里有一行：

```csharp
if (Math.Abs(vx) > 0.15f || Math.Abs(vy) > 0.15f) return true;   // 移动中放行
```

`0.15` 太低 —— 任何活着的怪物正常游动都超过它。实测克苏鲁因此被永久放行，
它的 `ApplyStatusEffects`（3.25~5.34ms/次）完全没享受到节流。

阈值提到 `2.0`，只放过被水冲、爆炸推飞这类真正的快速移动。

**计时漏掉所有 AI（严重）**

`Character.Update` 的 patch 挂在基类上，而 AI 执行的是 `AICharacter.Update` 覆写方法。
结果引擎报 `U:Character=25~32ms`，探针一直显示 `Char=0.0ms`。

改成遍历所有 `Character` 子类逐个 patch，并加 `[ThreadStatic]` 嵌套深度控制
（`AICharacter.Update` 内部会调 `base.Update`）。

**`Affliction.Update` 同样漏掉 5 个子类**

`AfflictionPsychosis` / `AfflictionBleeding` / `AfflictionHusk` / `AfflictionSpaceHerpes` /
`BuffDurationIncrease` 都 override 了 `Update`，只 patch 基类等于一个都没统计到。

### 诊断

**角色清册**

卡顿帧按物种列出 `Character.Update` 的耗时、次数、单次成本、占比：

```
角色清册 | Cthulhu=8492.3ms(533次/15.93ms) 73%, Human=3015.7ms(3844次/0.78ms) 26%, ...
```

一眼就能看出是「某个怪物本体贵」还是「数量爆炸」还是「玩家身上的 buff 贵」。

**区块计时**

10+ 个热点方法逐个计时，并且按 `物种|方法名` 拆分：

```
区块 | Cthulhu|Character.ApplyStatusEffects=12442.9ms(3832次/3.25ms),
        Human|Character.UpdateProjSpecific=1808.7ms(4789次/0.38ms), ...
```

**之前有个统计坑**：Harmony 的 Postfix 在 Prefix 返回 `false` 时会照常执行，
所以被节流跳过的调用也被计入，把单次均值稀释了。现在用 `__runOriginal` 过滤。

**缓存命中率**：每 30 秒输出 `组件 x% | 档位 x% | 船体 x% | 距离 x%`。

**这些诊断默认全部关闭，模组运行时不生成任何日志文件。**
`diag=0`（默认）时只在游戏控制台留一行「已加载」，不写磁盘。
需要排查才在面板里勾「详细诊断日志」（切到 `diag=2`）或改 cfg。

### 已关闭的功能

**`projInterval`（`Character.UpdateProjSpecific` 帧节流）**

实测节流到每 2 帧一次后，单次成本从 0.320ms **涨到** 0.410ms —— 跳过帧后
`deltaTime` 翻倍，函数内部按 dt 比例的逻辑跟着变重，净收益接近零。

默认改回 `0`（关闭），代码保留。

**结论沉淀**：选节流目标要先看函数是「遍历型」还是「dt 计算型」。
前者跳过就是省（`ApplyStatusEffects`），后者跳过反而更贵（`UpdateProjSpecific`）。

### 横向对比

鹰桑机器（Ryzen 7 5800H / RTX 3060），同一高负载场景：

| 配置 | 帧率 |
|---|---|
| 原版 | 10 FPS |
| PE（PerformanceEnhancement） | 90 FPS |
| **XsCore** | **150 FPS** |

PE 靠的是全局一刀切（`clientCharacterUpdateLimit=15`，超出完全不更新，位置会跳），
我们是按距离分层 + 精准缓存，不牺牲正确性。

### 已知问题

**TSM 潜艇开炮导致崩溃**

```
Exception: Sequence contains no elements
  at EnemyAIController.UpdateLimbAttack(...)
```

根因在 TSM 的 `Characters\war\Ship\Ragdolls\ShipDefaultRagdoll.xml` —— 两个 `<attack>`
都设了 `Ranged="True"` + `RequiredAngleToShoot="10"`，但没写 `aimwithlimbs`，
导致 `GetLimbsToAimWith(attack).First()` 在空集合上抛异常。

**这是模组配置问题，修复权限在模组作者那边**，不改原版 AI 逻辑。

**EuropaWar 的歌唱者（Singer）**

`Monster\Singer\Singer.xml` 有三处问题：`delay="1"` 是无效属性（`StatusEffect` 没有
这个字段）、L84 漏了 `stackable="false"` 导致 `hallucinating` 永远满值 100、
L87 的循环音效挂在 `NearbyCharacters` 而不是 `This`。

详细分析见 `docs/高负载怪物分析.md`。

---

## 1.3.0（二测）

这一版最重要的变化：**AILod 的 AI 降频此前从未真正生效过**，现在修好了。

### 修复

**AILod 的 patch 目标错误（严重）**

1.2.0 及之前，`Character.Update` 的 patch 挂在了基类上：

```csharp
foreach (var m in typeof(Character).GetMethods(flags))
    if (m.Name == "Update") Harmony.Patch(m, prefix);
```

但 AI 角色实际执行的是子类覆写的 `AICharacter.Update`。Harmony 挂在基类的 patch 对虚方法调用不生效，所以 `Prefix` 一次都没跑过 —— **AI 降频完全没有发生**。

现在改成遍历所有 `Character` 子类，patch 它们各自声明的 `Update`。

**影响**：升级后 AI 降频会真正开始工作，实测跳过率 **93%**。如果发现某个 AI 行为异常，可以在面板里把「AI 降频」关掉。

**AI 抖动 / 慢走一段距离**

AI 走到炮台旁边时会突然一顿一顿地平移。四个原因逐个修掉：

| 问题 | 修法 |
|---|---|
| 站立操作炮台时速度≈0，被误判为「静止」而降频 | 新增 `HasSelectedAnyItem` / `SelectedCharacter` 判断，正在操作设备时不降频 |
| 慢走时速度只有 0.1~0.3，低于原阈值 0.5 | `movingSpeed` 从 0.5 降到 **0.01** |
| 速度快照读数为 0 但实际在位移 | 新增**位移检测**：降频中位置移动超过 6px 立即退出 |
| 在远场半径边界来回走，每帧切换降频状态 | 滞回死区（进入 2000px / 退出 1700px）+ 切换 CD 1.5 秒 + 视野 900px 硬保护 |

**炮台 / 装弹器 / 推进器被节流**

`StatusEffect` 的节流会拖慢炮台转动、装弹、注排水。新增组件级豁免：

```
Turret  ItemContainer  Engine  Pump  MotionSensor  Sonar  Reactor  Steering
```

**移动中的物品被节流**

物品的物理速度不为零（被推动、搬运、弹射）时一律不节流。否则会表现为「物品在空中缓慢漂移」。

**引擎自身的 `get_StackTrace()` 黑洞**

`Character.SimPosition` 在访问已移除角色时会走一段报错分支：

```csharp
string msg = "..." + Environment.get_StackTrace();   // 0.1~1ms/次
```

`Environment.get_StackTrace()` 是最贵的 .NET 操作之一。现在拦截这个分支，直接返回同样的 `Vector2.Zero`，跳过堆栈与字符串拼接。返回值不变。

**诊断日志无限增长**

原来日志没有上限，一次会话能写到十几 MB。现在：

- `StatusThrottle_diag.log` 上限 **2 MB**
- `AILod_diag.log` 上限 **1 MB**
- 超限自动截断重建

### 新增

**诊断分级（`diag` 配置项）**

| 等级 | 内容 | 用途 |
|---|---|---|
| **0** | 只写启动行 | 完全关闭 |
| **1**（默认） | 卡顿帧 + 归因 + 事件 + 30 秒摘要 | 正常游玩，报问题时能用 |
| **2** | 上述全部 + 帧分解 / 类型TOP / 引擎内部分解 / 物品清册 | 排查专用，日志量明显增加 |

在「XsCore · 排查」面板里勾选「详细诊断日志」即为等级 2。

**引擎性能快照**

直接读取引擎自己的 `PerformanceCounter`（它在 `GameScreen.Update/Draw` 里已用 `Stopwatch` 分段计时），每 30 秒打印一行：

```
引擎性能 | Update=14.64, U:Character=3.67, U:MapEntity:Items=6.96, U:Physics=0.71, Draw=3.77, D:Map:Lighting=0.73
```

比看帧率准确得多 —— 帧率会被 GPU 和等待时间污染，这个数字只反映 CPU 侧各阶段的真实耗时。

**物品清册（诊断等级 2）**

按物品类型列出「实例数 / Update 次数 / 挂了哪些组件」，用于判断哪些物品可以安全跳过更新。

**独立排查面板**

原来「XsCore · 高级」里的控件太多，总高度超过容器 0.85 上限会导致控件重叠、点不动。已拆成两个面板：

- **XsCore · 高级**（0.63）：目标重算间隔、物品表缓存 TTL、两个豁免开关
- **XsCore · 排查**（0.39）：物品更新分帧、模组级归因、详细诊断

### 变化

- 默认值保持保守：`statusMode=safe`、`itemSpread=0`、`modAttrib=0`、`diag=1`
- AI 降频的远场半径默认 **2000px**，战斗时自动收缩到 25%（500px）
- 战斗状态判定不再刷屏（原来每 0.5 秒一条日志，一小时 7200 行）

### 已知问题

- `itemSpread`（物品更新分帧）仍是实验性功能，默认关闭。开启后枪械射速和引信可能变慢
- `modAttrib`（模组级耗时归因）会额外挂最多 120 个 patch，只在排查时开
- 引擎性能快照里的 `Update` 总时长偶尔会异常偏高（如 293ms），那是 Windows 把进程切到后台被限速导致的，正常游玩时不会出现

---
## 1.2.0

战斗优化专题。状态效果节流从「一刀切」改成三档可选，物品更新支持时间片分散，诊断能力全面升级。

### 新增

**三档状态效果节流**

`StatusEffect.Apply` 的拦截策略从固定一套改成三档，用户在 GUI 里切换：

| 档位 | 拦什么 | 实测拦截率 | 兼容性 |
|---|---|---|---|
| **安全**（默认） | 只拦 `type=Always` | 14.8% | 任何 mod 都不会坏 |
| **中等** | `Always` + `OnActive`，但排除 30 类关键设备 | **35%** | 实测功能完整 |
| **实验性** | 除一次性事件外全拦 | 88% | 反应堆/泵/手电/潜水服会失效 |

关键教训：**`OnWearing` / `OnContaining` / `OnInserted` 是「状态持续生效」，性质等同 `Always`，节流会让潜水服减伤在空档期失效、反应堆燃料检测失联。** 只有 `Always` 和部分 `OnActive` 可以安全降频。

**30 项设备黑名单**

以下关键词命中的物品，效果永远不节流：

```
动力电气   reactor outpostreactor pump engine battery supercapacitor junctionbox ballast
照明       flashlight lamp light searchlight
结构操控   door hatch airlock periscope sonar turret shuttle
生命维持   oxygen vent scrubber
穿戴装备   divingsuit diving suit armor armour helmet epsuit epsp scavbody
```

**5 秒配置热重载**

`StatusThrottlePlugin` 之前只在启动时读配置，改完必须重启。现在跟 `AILodPlugin` 一样，每 5 秒检查 `AILod.cfg` 的修改时间，变了就重载。

日志里会打印：

```
[XsStatusThrottle] 配置已重载 | 模式=中等(1) | 阈值=0.50s | 节流=1.00s
```

**`Item.Update` 时间片分散（实验性）**

实测前哨站场景 `Item.Update` 达 60,000 次/秒，是 `StatusEffect.Apply`（3,700 次/秒）的 16 倍。

做法：按 `Item.ID` 哈希分桶，每帧只跑其中一桶；跳过时累积 `deltaTime`，轮到时一次性补齐，逻辑时间连续、行为等价。

```ini
itemSpread=0        # 0=关闭  2/4/8/16=桶数
```

实测效果（AA CQB 场景）：

| 配置 | 帧率波动 | 体感 |
|---|---|---|
| `itemSpread=0` | 38.3 | 会突然卡顿 |
| `itemSpread=4` | **5.9** | 稳定但偏低，不卡顿 |

**这是「削峰」不是「提均值」——牺牲平均帧率换帧时间稳定。**

**诊断能力**

- 按签名聚合的调用次数 TOP 10（能看出「哪个物品的哪个效果」）
- `AddNearbyTargets` / `Affliction.Update` / `Item.Update` / `Hull.Update` 四个探针
- 帧率记录（`GameMain.PerformanceCounter`），每 30 秒写入日志
- `cl_report` 现在直接读 `StatusThrottle_diag.log` / `AILod_diag.log`，不用手动翻控制台

### 修复

- `PvPMode` 在 1.15 是 `internal`，直接 `is PvPMode` 会触发 CS0122，改用类型名判断
- `cl_report` 的 `MOD_PATH` 缺尾斜杠，拼接出 `LocalMods/XsCoreStatusThrottle_diag.log` 导致读不到日志
- `cl_report` 写文件四个路径全在沙箱外，改成模组目录优先
- `cl_ailod.lua` 的 `SaveCfg` 只遍历 `defaults` 里的字段，会冲掉未知配置项，改成保留未知字段
- `verify-compile.ps1` 的 `$repoRoot` 少跳一层目录，一直在输出「仓库里没有含 CSharp 目录的模组包」然后跳过、从没真跑过编译

### 已知限制

- **时间片分散只削峰不提均值**，硬件天花板上不去
- **`Affliction.Update`（2,500 次/秒）/ `Hull.Update`（1,750 次/秒）暂未分散**
- **多人游戏服务端需手动把 `CSharp/RunConfig.xml` 的 `<Server>None</Server>` 改成 `Standard`**

### 硬件参考

Barotrauma 是单线程重负载，帧率主要看 CPU 单核性能。

| CPU | 单核 PassMark | 前哨站 | 战斗 |
|---|---|---|---|
| i5-6300HQ | ~1750 | 30~45 | 20~35 |
| i5-8400 | ~2300 | 45~60 | 30~45 |
| i5-12400 | ~3800 | 55~70 | 45~60 |

## 1.1.1

清理冗余。移除 `XsBtFix` 附属包，`XsCore` 成为唯一包。

### 移除

**XsBtFix（整个模组包）**

它做的事是整份复制 Barotraumatic 的 `bt_stalker.xml`（11,739 B）和 `bt_teleglitch.xml`（11,077 B），只往 `type="Always"` 的 `StatusEffect` 上补 `interval` 属性——两个文件加起来 12 处。

| 问题 | 数据 |
|---|---|
| 覆盖不全 | 只补 2 个生物的 12 处；BT 里同类写法有 **194 处**，`StatusThrottlePlugin` 一个都不漏 |
| 会过时 | 整份复制怪物定义。BT 更新属性后，装了 XsBtFix 等于把 Stalker 回滚到旧版 |
| 排序脆弱 | `<Override>` 型必须排在 Barotraumatic 上面，排错位置静默失效，用户无提示 |

`StatusThrottlePlugin` 从 1.0.0 起就在代码层拦**所有**内容包的 `type="Always"` 且 `interval<=0` 效果，BT 更新也不受影响。XsBtFix 从设计上就是重复劳动。

**下载选择也随之简化**：Release 页面现在只有一个 zip（`XsCore-v*.zip`），不再有「该下哪个」的困惑。

**废弃文件 `TargetThrottlePlugin.cs`**

666 B 的空壳，只打两行 `[XsTargetThrottle] 已加载（最简版，无 patch）` 日志，没有任何 patch 逻辑。功能早就合并进 `AILodPlugin.cs`，这个文件是验证 LuaCs 能否加载新增 `.cs` 时的残留。留着的唯一后果是让用户看日志时困惑。

### 版本

`VERSION` / `filelist.xml` 同步为 `1.1.1`，游戏版本仍为 `1.15.33.2`。

## 1.1.0

战斗优化专题。新增目标选择节流，AILod 加战斗自适应。

### 新增

**TargetThrottle（合并进 AILodPlugin）**

`EnemyAIController.UpdateTargets()` 共 671 行，行 3752 / 3933 各有一处 `O(目标数 × 角色数)` 的嵌套遍历。20 个怪物同时跑 = 24,000 次判断/帧 = 144 万次/秒，这是战斗时「一次性大量计算」的主因。

做法：每个怪物每 3 帧才算一次目标，省 66% 开销，目标切换延迟最多 50ms。实测跳过率 72.7%（样本 11 次，理论 66.7%）。

**AILod 战斗自适应**

从「按距离判定战斗」改成「按客观信号判定」，两条独立触发：

1. 我方队伍（同 TeamID）总血量下降
2. 玩家 3000px 内存在 `EnemyAIController` 且 State 为 Attack / Aggressive / PassiveAggressive

触发后远场半径自动缩到 25%（1500 → 375px），保持 30 秒后恢复。不判断敌我关系（`IsHostileTo` 依赖 mod 可改的阵营配置）。PvP 模式直接停用。

实测：1500 → 375 → 1500，保持 40 秒后自动恢复。

### 修复

- `Character.TeamID` 在 1.15 是 `CharacterTeamType` 枚举，不是 `byte`。写 `byte team = pc.TeamID` 会导致 CS0266 编译错误，进而**整个 C# 包作废**。
- 配置文件路径从游戏根目录改到模组目录（`LocalMods/XsCore/AILod.cfg`）——LuaCs 的 `File.*` 只能写模组目录。
- C# 侧用 `TryGetPackageForPlugin<AILodPlugin>() → pkg.Dir` 拿同一个路径。

### 改进

- AILod 新增 GUI 面板（`XsCore · AI LOD`），滑块 + 输入框 + 范围建议
- 新增 `AILod_diag.log`：启动时记录 PatchAll 每一步，绕过控制台无法搜索的限制
- `xsperffix.lua` 的 `TrackFrame` 改用环形缓冲，去掉每帧 `table.remove(t, 1)` 的 O(n) 搬运（每秒省 35,940 次）
- 建议值调整：远场 6000~8000 → 1500~3000（实测 1500 就有 93% 跳过率）

### 已知限制

- 只优化 CPU 逻辑层，不动 GPU 渲染。GPU 瓶颈（灯光多、阴影多）时无效。
- 多人服务端需要手动把 `RunConfig.xml` 的 `<Server>` 改成 `Standard`。

## 1.0.0

首版发布。目标只有一个：让 AI 交战时不再卡。全部改动都在引擎调用层，不删单位、不改数值、不动贴图和音效。

三个 C# 插件分别堵住三处每帧重复劳动。`StatusThrottlePlugin` 处理 `<StatusEffect type="Always">` 漏写 `interval` 的情况：这类效果引擎会每帧执行，Barotraumatic 里有 419 个 Always 效果，194 个没写 interval。插件用反射拿到 `StatusEffect` 的 `Interval` 与 `Type`，Patch 全部 `Apply` 重载，同一实例 1 秒内重复调用直接跳过原逻辑，异常一律放行。1.13.5.0 实测：549,720 次调用中拦截 151,400 次（27.5%）。

`AILodPlugin` 处理前哨站 AI 的 `Character.Update`：非玩家、有 `AIController`、未死亡、`AIState` 含 `Idle`、`|CurrentSpeed| <= 0.5`、距最近玩家 > 6000px，六条全满足才降到 0.25 秒一次。战斗中、移动中、玩家附近永远全速，保证手感。`CurrentSpeed` 用反射读取，避免数值类型变化导致编译失败。

`GetItemsCachePlugin` 处理 `AIObjectiveGetItem.FindTargetItem()` 的重复遍历：它每扫完一轮物品就调 `character.Submarine.GetItems(alsoFromConnectedSubs: true)`，而 `GetItems` 内部是 `Item.ItemList.FindAll(...)`，遍历约 2940 个物品、每个都调 `IsEntityFoundOnThisSub`，并新建 List。33 个 AI 各自独立调用就是 33 份重复全量遍历。插件按 `Submarine` 实例缓存结果，TTL 0.50 秒，只缓存 `alsoFromConnectedSubs == true` 这一条（`false` 走原逻辑），每 10 秒清理过期条目，每 30 秒打印命中率。

Lua 侧两个脚本：`xsperffix.lua` 做战斗状态感知，参战时把参战角色插进优先队列，检出 Performance Fix 时自动进入兼容模式（不接管 interval、不动优先级表，只追加战斗参与者）；`cl_status.lua` 提供 `cl_status` 一键体检，输出 Lua 层、C# 层、运行时三栏。

适配 1.15.33.2 的四项 API 变化：`StatusEffect.interval` 从小写字段变成 `public readonly float Interval`；`StatusEffect.type` 从字段变成属性 `public ActionType Type`；`Character.Update(float)` 变成 `Update(float, Camera)`；`Submarine.GetItems(bool)` 签名未变。前两项需要反射兜底（大小写不敏感匹配 + `GetProperty` 兜底），第三项因为 Prefix 只声明 `__instance`、Harmony 允许少声明参数而无需改动，第四项直接可用。已用 `ilspycmd` 反编译 1.15.33.2 的 `Barotrauma.dll` 逐项核对，并用 `tools/verify-compile.ps1` 对真实程序集完成编译校验，三个插件零错误零警告。

`XsBtFix` 同步发布：只覆盖 Barotraumatic 的 `bt_stalker.xml` 与 `bt_teleglitch.xml`，给漏写 `interval` 的 `type="Always"` 效果补上间隔，其余原样。因为用 `<Override>`，**必须排在 Barotraumatic 上面**。

实测状态：1.13.5.0 三个插件已实测通过并确认「至少现在不卡了」；1.15.33.2 完成反编译核对与编译校验，游戏内行为待验证。注意 1.15 官方优化与本模组有三处重叠（离屏 ragdoll 更激进、前哨站 AI 优化、`OnlyInside/OnlyOutside` 无目标不执行），AILod 与 StatusThrottle 的实际收益会低于 1.13 时期；`GetItemsCache` 不受影响。
