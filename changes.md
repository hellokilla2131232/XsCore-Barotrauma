# LAPA 更新日志

## 1.6.0

界面双语支持：中文 / English。

- 新增 `00_i18n.lua`：语言自动判定——优先读游戏设置的语言（游戏根目录 `config_player.xml`），读不到再跟 Windows 系统语言；`AILod.cfg` 里写 `language=zh` / `en` 可手动覆盖，`auto` = 自动。
- ESC 菜单 → `LAPA · AI LOD` 面板新增 **English UI** 开关（取消勾选 = 跟随游戏语言），切换后重开面板生效。
- 设置面板（`LAPA · AI LOD` / `LAPA · 高级`）、`cl_ailod` / `cl_status` / `cl_report` / `cl_fps` 的命令输出、`LAPAPerf` 控制台输出全部接入 `L(中文, English)`。
- C# 插件写进控制台的诊断日志仍为中文（这些是排查信息，不影响界面）。
- **修复语言残留**：安全 / 中等两个选项的标签改为打开面板时按当前语言现取，切换 English UI 后重开面板即可同步（之前是脚本加载时就定死的旧语言）。
- **默认配置对齐实测值**（新用户首次启动生成的 `AILod.cfg`）：`statusMode=safe`、`lightShadowOff=0`、`lightBehindOff=0`（默认不关阴影/背光，保留原版画面），其余保持 `farRadius=1510`、`idleInterval=0.35`、`itemSpread=4`、`seInterval=1`、`applyInterval=3`、`projInterval=3`、`adaptiveQuality=1`、`experimental=1`、`diag=0`、`language=auto`。
- **默认值三处同步**：`cl_ailod.lua` 默认表、`AILodPlugin` 生成默认配置文件、`StatusThrottlePlugin` 字段初值。
- 没有任何游戏逻辑 / 数值 / 配置 key 变化；旧 `AILod.cfg` 可直接沿用，`language` 不写按 `auto` 处理。
- README 中的仓库链接修正为实际仓库 `XsCore-Barotrauma`，配置项默认值表同步为当前实际值（1510 / 0.35 / itemSpread 4 / seInterval 1 等）。

## 1.5.2

修复 1.5.1 引入的周期性卡顿（约每 12 秒一次，主菜单与局内都可能出现）。

### 修复

- **Controller / Turret 提权扫描按 prefab 缓存**（`xsperffix.lua`）：1.5.1 为了保椅子/床/炮塔不被 600 上限挤掉，每 4 轮 Rescan（约 12 秒）会对全部物品逐个 `pcall` + 两次 `GetComponentString`。物品多（上万件）时就是每 12 秒一次几十毫秒的尖峰；主菜单场景同样有 AI 和物品，也会照常触发。现在同一 prefab 只判一次，整轮扫描只包一次 pcall；`IsPriorityItem` 同样按 prefab 缓存。
- **去掉每帧的 Lua 闭包**：`think` 里的选中物品检测不再每帧新建 `pcall(function() ... end)` 闭包，直接读 `Character.Controlled.SelectedItem`，减少 MoonSharp 分配与周期 GC。
- **主菜单 / 无可控角色时跳过 Rescan**：不再在主菜单里重建优先表、扫描 ItemList。

## 1.5.1

修复 1.5.0 的「全局更新间隔 / 物品分桶」改动引起的角色抽搐，并补回物品节流。

### 修复

- **角色抽搐（`xsperffix.lua`）**：`FarCharacterInterval` 3 → 1、`MapEntityInterval` 4 → 2。
  3 帧角色间隔与 4 帧物品间隔互质（错开周期 12 帧），与每帧运行的动画/布娃娃物理不同步，
  表现为 AI 头部持续点头、身体左右抽搐、操炮时人物朝向左右翻转。
- **椅子 / 床 / 潜望镜延迟生效与抽搐（`StatusThrottlePlugin.cs`）**：`Controller` 组件加入关键设备名单，
  不再被 `itemSpread` 分桶。之前点击坐下/躺下要等若干帧才生效，坐下后 IK 目标隔帧修正导致人物抽搐。
- **正在操作的物品优先更新（`xsperffix.lua`）**：
  - `Character.Controlled.SelectedItem` 在选中那一刻立即 `AddPriorityItem`，不再等 3 秒一轮 Rescan；
  - `Rescan` 中同样把各角色的 `SelectedItem` 加入优先表；
  - 带 `Controller` / `Turret` 的物品先行加入，不受 600 上限限制，避免被 Wearable 等物品挤掉。

### 默认值

- `itemSpread` 默认 0 → 4（`Controller` 已豁免，椅子/炮塔不受影响）
- `seInterval` 默认 3 → 1（StatusEffect.UpdateAll 每帧执行，实测只多 0.03–0.11ms/帧）
- 声明游戏版本 1.15.38.1 → 1.15.41.0

## 1.5.0

这一版是性能重构。

1.4.1 之后我们一直在优化「物品」（itemSpread 加桶、关键设备判定、容器内外分布），
但实测数据反复打脸 —— 不管怎么调，`U:MapEntity:Items` 在 8~9ms 和 3ms 之间摇摆，
帧时间也没跟着改善。

直到长测 49 分钟、翻了 1.5MB 的日志，才看清真正的三个瓶颈：

1. **GC 停顿**占了卡顿帧的 85~95%（归因覆盖只有 5~15%）
2. **周期性任务撞车**（SweepLights 每 6 秒、Rescan 每 1.2 秒）
3. **我们自己的诊断代码在泄漏**（`_allInstances` 从不清空，堆一路涨到 3.8GB）

所以这一版的重点不是继续抠物品，而是把这三层清掉。

### 实测效果

| 指标 | 1.4.1 | 1.5.0 |
|---|---|---|
`U:MapEntity:Items` | 8~9ms | 3~7ms |
`U:StatusEffects` | 4.47ms | 0.01ms |
卡顿帧 `Draw` | 84.5ms | 5~8ms |
`Gen2` GC 平均 | 16.9 次/30秒 | 0.6 次/30秒 |
`Gen0` GC 平均 | 1786~2081 次/30秒 | 316~669 次/30秒 |
托管堆 | 3.2~3.8GB | 2.1~2.7GB |
卡顿频率 | 39 次/分钟 | 29 次/分钟 |
配置生效延迟 | 5 秒 | 0.3 秒 |

（i5-6300HQ / GTX 1050Ti / 20GB，37 个 mod，场景为潜艇+战斗中）

---

### 新增：StatusEffect.UpdateAll 帧节流（`seInterval`）

满场景下 `U:StatusEffects` 稳定在 4.47ms，是 Update 里第二大项，之前一直没动过。

`StatusEffect.UpdateAll(float deltaTime)` 遍历 `StatusEffect.DurationList` ——
所有生效中的持续状态效果（燃烧、出血、中毒、buff 持续时间）。

**为什么这里能节流，而物品那边不能：**

| | 开销性质 | 帧节流有效？ |
|---|---|---|
`Item.Update` | 物理积分、粒子发射 → 与 deltaTime 成正比 | ❌ 累积模式下省不到 |
`StatusEffect.UpdateAll` | 遍历列表 + 条件判断 + `Any()` 委托 → 固定每帧成本 | ✅ 能省 |

用累积模式保证逻辑等价：跳过的帧把 deltaTime 攒着，轮到时一次性补上。
燃烧/出血的总伤害不变，只是结算粒度变粗（50ms × N）。

默认 `seInterval=3`，实测 4.47ms → 0.01ms。

---

### 新增：光源渲染开关（`lightShadowOff` / `lightBehindOff`）

Performance Fix 有两个同名开关，但它的 Lua 实现是坏的：

```lua
local light = v.GetComponentString("LightComponent")
light.CastShadows = false   -- attempt to index a nil value
```

`GetComponentString` 返回的是 `ItemComponent` 基类代理，取不到派生类的
`CastShadows`。它默认值是 false，这条路径从来没执行过，作者自己也没发现。

我们用 C# 直接操作（`LightComponent` 是 public class，属性带 setter）。

**效果**：539 个光源不再投射阴影，卡顿帧的 `Draw` 从 84.5ms 降到 4.6~9.3ms，
`D:Map:Lighting` 从 0.83ms 降到 0.29~0.43ms。

**代价**：画面整体变亮，光影层次消失。看起来像「全局环境光」。

两项都不改变 `LightComponent.Flicker`，所以 SAFS 夜视下的灯光闪烁行为不受影响。

---

### 新增：图形引擎上限（`visibleLightLimit` / `particleLimit`）

引擎的 `GraphicsSettings` 有这些可调项：

| 字段 | 作用 | 读取时机 |
|---|---|---|
`VisibleLightLimit` | 参与光照贴图计算的光源上限 | `LightManager.RenderLightMap` 每帧读 |
`ParticleLimit` | 粒子总数上限 | `ParticleManager.Update` 每帧读 |
`LightMapScale` | 光照贴图分辨率 | `CreateRenderTargets` 只读一次（需重启） |

前两个改了当帧生效。默认 0 = 不干预，保留游戏自己的设置。

---

### 新增：柔性降质（`adaptiveQuality`）

卡顿没法彻底消除，但可以让它「不那么突兀」。

监测最近 120 帧（约 2 秒）的平均帧时间，每 2 秒评估一次：

| 条件 | 动作 |
|---|---|
avg > 22ms（< 45 FPS） | 光照上限 -16、粒子上限 -100 |
avg < 12ms（> 83 FPS） | 光照 +8、粒子 +50（不超过基线） |
中间带 | 死区，不动 |

调的是 `VisibleLightLimit` / `ParticleLimit`，每帧被引擎读取，改了当帧生效。

用户感知从「画面卡住 100ms」变成「远景变简单了」。

---

### 新增：Server GC + 关卡加载后主动 GC

**Server GC**（`System.GC.Server=true`）：

工作站 GC 是单线程串行回收，在 3.2GB 的堆上每次 Gen1 停顿 30~50ms。
Server GC 用 4 核并行回收，实测 Gen0 降了 70%、Gen1 降了 80%、堆还降了 500MB。

**主动 GC**：

关卡加载会一次性产生大量垃圾（prefab、纹理引用、临时对象），
这些垃圾会活到 Gen1/Gen2，让游戏中的每次扫描都要处理。

在物品数超过 500（关卡真加载了）后再等 20 秒，触发一次非压缩的后台 Full GC。

**注意**：不要用 `compacting:true` —— 实测在 3.8GB 堆上做压缩要移动海量对象，
触发瞬间产生了 143.8ms 和 500.0ms 两次大卡顿。

---

### 新增：实验性功能总开关（`experimental`）

有 5 个功能能省一点，但代价不明确或者会和其他 mod 打架。它们被收在总开关后面：

| 功能 | 可能的问题 |
|---|---|
**物品时间片**（`itemSpread`） | 和 Performance Fix / ProjectEP 等性能 mod 重复。它们也做 `mapEntityUpdateInterval`，叠加后物品可能 16 帧才更新一次。装填、修复、开关柜子会有肉眼可见延迟 |
**缓存组件查找** | 模组运行时增删物品组件（改装、模块替换）时缓存不会自动失效。装配台可能显示旧的组件列表 |
**缓存效果档位** | buff 强度剧变时（瞬间大量掉血）档位显示延迟 1~2 帧。依赖实时档位判定的 mod 可能逻辑错乱 |
**缓存船体列表** | 潜艇破损/修复/改造时舱室列表会变，缓存可能过期。进水判定、压强调节可能短暂错误 |
**柔性降质** | 画质动态变化，远景明暗可能跳动。不适合截图、录屏、直播 |

护栏逻辑：只要 `experimental=0`，这 6 个键在加载时无条件归零，
即使手动改 `AILod.cfg` 也绕不过。

---

### 修复：物品判定的三个误判

这三个 bug 让 `itemSpread` 的节流率长期停在 32%，我们排查了三轮才逐个揪出来。

#### ① `ItemContainer` 被当成关键设备

潜艇上每个柜子、箱子、储物桶都是 `ItemContainer`。一艘潜艇几百个，
加上原本的关键设备，实测 3358 个物品被判定为「每帧必须更新」，
真正被分桶节流的只有 506 个。

而且 `ItemContainer.Update`（IL=322）里调了 3 次 `Int32.ToString` 给 `SendSignal` 用：

```
3358 个容器 × 60 FPS × 3 个字符串 = 每秒 60 万个字符串分配
```

这是 GC 压力的主要来源之一。

#### ② `Holdable` 判定过宽

`Holdable` 组件只表示「这个物品能被拿起来」，不代表它现在正被拿着。

潜艇上几百根电线、几十个氧气瓶、一堆弹药药品全都有 `Holdable`：

```
bluewire=459, redwire=121, steel=63, oxygentank=57,
antibleeding1=331, antibleeding3=132, antidama1=108, antibiotics=101
```

改成只在 `ParentInventory.Owner is Character`（真的在某个角色身上）时才保护。

#### ③ 药品被当成武器

Barotrauma 用 `<MeleeWeapon>` 组件实现两种完全不同的东西：

- **真近战武器** —— 有 damage / stun / affliction
- **「对目标执行动作」** —— 绷带、药片、抗生素挂 `MeleeWeapon` 只是为了复用
  攻击动作的判定流程，`Attack` 里的伤害字段全是 0

而我们的判定是 `if (cn.EndsWith("Weapon")) return true` —— 一刀切。
光药品就有 773 个被当成关键设备。

改成额外验证 `DamageRange / Stun / StructureDamage / ItemDamage /
LevelWallDamage` 任一 > 0，或者 `Afflictions` 非空。

---

### 修复：短命碰撞体的 Update

浊心斯卡蒂的 `Skadi_Claymore` 用这种方式做碰撞检测：

```xml
<StatusEffect type="OnActive">
  <Conditional Hitting="eq true" />
  <SpawnItem identifier="colliderTides" />
</StatusEffect>

<Item identifier="colliderTides">
  <Body radius="60" bodytype="Static" />
  <StatusEffect type="OnSpawn" delay="0.02"><Remove /></StatusEffect>
</Item>
```

每帧生成一个碰撞体、0.02 秒后自动销毁。战斗中多把武器同时挥砍，
实测峰值 **213 个/秒**。

每次都是完整的 `new Item()` + 物理体 + 组件 + 加入 ItemList → 移除 → Dispose。

这些物品的 Update 完全没意义（它们只需要 Body 参与物理检测），
所以在 `ItemUpdatePrefix` 开头加了一道判定：identifier 含 `collider`
且不含 `shield`/`barrier` 的，直接跳过 Update。

---

### 修复：面板改参数不生效

`ApplyDistance` 里有这样的结构：

```lua
if syncing then return end
syncing = true
...
if distBox then distBox.Text = tostring(v) end   -- 面板关闭后这里抛异常
SaveCfg()
syncing = false                                   -- 抛了就永远到不了
```

`distBox.Text` 和 `distSlider.BarScrollValue` 在面板被关闭或控件被 GC 后会抛异常。
一旦抛在 `syncing = false` 之前，这个标志就永久卡在 true，
之后所有拖动都被开头的 `return` 吃掉。

改成 `pcall` 包住整个函数体，`syncing = false` 放在 pcall 外面保证执行。

---

### 修复：勾选框「关掉了又弹回来」

```lua
tb.OnSelected = function ()
    cb(tb.State == GUIComponent.ComponentState.Selected)   -- GUIComponent 是 nil
end
```

`GUIComponent` 这个静态类只在 `00_easysettings.lua` 里以 local 声明过，跨文件取不到。
回调一崩，cfg 就没更新，重开面板还是原来的勾选状态。

改成用闭包变量自己维护状态，完全不读 GUI 的东西：

```lua
local cur = state == true
tb.OnSelected = function ()
    cur = not cur
    pcall(function() tb.Selected = cur end)
    pcall(function() cb(cur) end)
end
```

---

### 修复：灯光开关的还原和重开

**问题一：关了还很亮**

```csharp
if (_lightShadowOff == 0 && _lightBehindOff == 0) return;   // 关掉后直接跳过
_lightDoneById[iid] = true;
lc.CastShadows = false;      // 设了就没人改回来
```

设了 false 之后标记永真，用户取消勾选时代码直接 return ——
那 539 个灯保持 false，面板显示未勾选但效果还在。

新增 `_lightOrigShadowById` / `_lightOrigBehindById` 记录原始值，
关掉时调 `RevertAllLights()` 还原。

**问题二：重开失效**

还原了值但没清 `_lightDoneById`，再次勾选时所有灯都被跳过。

改成重扫和还原时都清空标记。

---

### 修复：周期性卡顿

日志统计发现卡顿间隔集中在 1~2 秒（占 72%），其中 32.5% 是 500ms 整
（MonoGame 的 `Game.MaxElapsedTime` 截断，真实卡顿可能更长）。

时间戳 `02:53:27 → 33 → 39 → 45 → 51 → 57` 严格每 6 秒一次，
正好对上 `SweepLights` 的 300 帧（50 FPS × 6 秒）。

| 任务 | 原周期 | 改成 |
|---|---|---|
`SweepLights` | 每 300 帧（6 秒）全量扫 7000 个物品 | **开关变化才扫 + 30 秒兜底 + 分批 800 个** |
`Rescan` | 1200ms | **3000ms** |
`ClearPriorityItem` | 每 4 轮 | **每 8 轮（24 秒）** |
`CheckCfgReload` | 5 秒轮询 | **FileSystemWatcher 事件驱动** |

---

### 修复：`_allInstances` 内存泄漏

```csharp
private static readonly HashSet<StatusEffect> _allInstances = new HashSet<StatusEffect>();

// SampleSignature 里（每 64 次调用一次）
_allInstances.Add(se);   // 从来不清理
```

`ApplyStatusEffects` 140 万次调用 / 30 秒 ÷ 64 = 21875 次 Add/30 秒。
HashSet 持有强引用，这些对象永远不回收。

49 分钟下来就是 214 万个 `StatusEffect` 被钉在堆上 ——
这才是堆从 2.2GB 涨到 3.8GB 的真正原因。

改成每 30 秒 `DumpStats` 后清空（`.NET` 的 `Clear()` 不释放桶数组，
所以不会反复 rehash），并加 50000 上限保护。

---

### 修复：配置生效延迟 20 秒 → 0.3 秒

上一版为了减少磁盘 IO，把 `CheckCfgReload` 的轮询间隔从 5 秒拉长到 20 秒，
代价是改完面板要等 20 秒才生效。

正确做法不是加长轮询，是去掉轮询：用 `FileSystemWatcher` 监听文件，
事件触发时只置一个 volatile 脏标记，主线程 `Maintain` 里看到标记、
且距事件已过 300ms（防抖，因为 `SaveCfg` 可能分两次写）就重载。

保留 60 秒兜底轮询，watcher 失效的环境（网络盘、被安全软件拦截）靠它保底。

---

### 隐私说明

**没有任何联网代码**：`HttpClient` / `WebRequest` / `WebClient` / `Socket` /
`TcpClient` / `UdpClient` / `DownloadString` / `UploadString` —— 全文件 0 处。

**不读取任何用户标识**：`Environment.UserName` / `MachineName` / `Dns.GetHostName` /
WMI 查询 / 注册表 / MAC / 序列号 / IPAddress —— 0 处。

**文件写入清单**：

| 文件 | 触发条件 | 路径 |
|---|---|---|
`AILod.cfg` | 首次启动 / 面板改配置 | mod 目录 |
`AILod_diag.log` | **`diag>=1` 才写** | mod 目录 |
`StatusThrottle_diag.log` | **`diag>=1` 才写** | mod 目录 |
`cl_report.txt` | **仅用户主动输入 `cl_report` 命令** | mod 目录优先 |

这一版修掉了一个疏漏：`AILodPlugin.Initialize()` 里原来有一处无条件的
`File.WriteAllText("AILod_diag.log")`，执行时配置还没读，`_diagLevel` 还是默认 0，
导致 `diag=0` 的用户每次启动都会被生成一个日志文件。已移到 `OnLoadCompleted`
并加上 `if (_diagLevel >= 1)` 判断。

---

### 兼容性变更

**与 Performance Fix 的关系**：

排查中发现我们一直在拖后腿 —— `xsperffix.lua` 因为检测时机太早，
经常误判成「没有 Performance Fix」，然后把自己的间隔写进引擎：

```
我们设：mapEntityUpdateInterval=3、AccumulatorMax=80ms
PF 设：mapEntityUpdateInterval=4、AccumulatorMax=100ms
```

3 比 4 更频繁，80ms 比 100ms 更激进 —— 等于让引擎干更多活。

后来按用户要求回退了这部分适配代码，改成完全依赖 `DetectEnv()` 的原有判断。
Performance Fix 卸载后，`itemSpread` 也没必要开了（它本来就是为了在 PF 的
4 帧间隔基础上再分桶，两者叠加会变成 16 帧一次），所以默认关闭。

**与 Server GC 的关系**：如果内存吃紧（< 12GB 可用），
Server GC 可能反而更慢（堆会膨胀），可以在 `runtimeconfig.json` 里改回 `false`。

---

### 默认配置

对齐到实测有效的值：

| 配置项 | 默认值 | 说明 |
|---|---|---|
`farRadius` | 1510 | 超过此距离的站桩 AI 才降频 |
`idleInterval` | 0.35 | 降频后的更新间隔（秒） |
`statusMode` | medium | 多拦 OnActive，排除 30 类设备 |
`targetInterval` | 5 | 敌人每 5 帧重新找一次目标 |
`projInterval` | 3 | 表现层每 3 帧刷新一次 |
`applyInterval` | 3 | 角色状态效果每 3 帧结算一次 |
`seInterval` | 3 | StatusEffect.UpdateAll 每 3 帧一次 |
`lightShadowOff` | 1 | 关闭光源阴影投射 |
`lightBehindOff` | 1 | 关闭潜艇背光渲染 |
`adaptiveQuality` | 1 | 柔性降质 |
`experimental` | 1 | 允许实验性功能 |
`itemSpread` | 0 | 物品时间片（关闭，见上文） |
`cacheItemComponent` | 0 | 缓存组件查找（关闭） |
`cacheActiveEffect` | 0 | 缓存效果档位（关闭） |
`cacheHulls` | 0 | 缓存船体列表（关闭） |
`cachePlayerDist` | 1 | 距离缓存（开启，原版 O(n²) 遍历） |
`diag` | 0 | 诊断全关 |

> 升级提示：老版本的 `AILod.cfg` 里写死的旧值会保留（例如 2000 / 0.25 / safe / proj=2）。
> 想用 1.5.0 的新默认值，在控制台执行 `cl_ailod reset`，或删掉 cfg 让游戏重新生成。

---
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
[LAPA-AILod] 已加载 | ... | 多人·权威（主机，AI 降频生效）
[LAPA-StatusThrottle] 身份 | 多人·客户端（状态效果节流已跳过）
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
| **LAPA** | **150 FPS** |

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

在「LAPA · 排查」面板里勾选「详细诊断日志」即为等级 2。

**引擎性能快照**

直接读取引擎自己的 `PerformanceCounter`（它在 `GameScreen.Update/Draw` 里已用 `Stopwatch` 分段计时），每 30 秒打印一行：

```
引擎性能 | Update=14.64, U:Character=3.67, U:MapEntity:Items=6.96, U:Physics=0.71, Draw=3.77, D:Map:Lighting=0.73
```

比看帧率准确得多 —— 帧率会被 GPU 和等待时间污染，这个数字只反映 CPU 侧各阶段的真实耗时。

**物品清册（诊断等级 2）**

按物品类型列出「实例数 / Update 次数 / 挂了哪些组件」，用于判断哪些物品可以安全跳过更新。

**独立排查面板**

原来「LAPA · 高级」里的控件太多，总高度超过容器 0.85 上限会导致控件重叠、点不动。已拆成两个面板：

- **LAPA · 高级**（0.63）：目标重算间隔、物品表缓存 TTL、两个豁免开关
- **LAPA · 排查**（0.39）：物品更新分帧、模组级归因、详细诊断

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
[LAPA-StatusThrottle] 配置已重载 | 模式=中等(1) | 阈值=0.50s | 节流=1.00s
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
- `cl_report` 的 `MOD_PATH` 缺尾斜杠，拼接出 `LocalMods/LAPAStatusThrottle_diag.log` 导致读不到日志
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

清理冗余。移除 `XsBtFix` 附属包，`LAPA` 成为唯一包。

### 移除

**XsBtFix（整个模组包）**

它做的事是整份复制 Barotraumatic 的 `bt_stalker.xml`（11,739 B）和 `bt_teleglitch.xml`（11,077 B），只往 `type="Always"` 的 `StatusEffect` 上补 `interval` 属性——两个文件加起来 12 处。

| 问题 | 数据 |
|---|---|
| 覆盖不全 | 只补 2 个生物的 12 处；BT 里同类写法有 **194 处**，`StatusThrottlePlugin` 一个都不漏 |
| 会过时 | 整份复制怪物定义。BT 更新属性后，装了 XsBtFix 等于把 Stalker 回滚到旧版 |
| 排序脆弱 | `<Override>` 型必须排在 Barotraumatic 上面，排错位置静默失效，用户无提示 |

`StatusThrottlePlugin` 从 1.0.0 起就在代码层拦**所有**内容包的 `type="Always"` 且 `interval<=0` 效果，BT 更新也不受影响。XsBtFix 从设计上就是重复劳动。

**下载选择也随之简化**：Release 页面现在只有一个 zip（`LAPA-v*.zip`），不再有「该下哪个」的困惑。

**废弃文件 `TargetThrottlePlugin.cs`**

666 B 的空壳，只打两行 `[LAPA-TargetThrottle] 已加载（最简版，无 patch）` 日志，没有任何 patch 逻辑。功能早就合并进 `AILodPlugin.cs`，这个文件是验证 LuaCs 能否加载新增 `.cs` 时的残留。留着的唯一后果是让用户看日志时困惑。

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
- 配置文件路径从游戏根目录改到模组目录（`LocalMods/LAPA/AILod.cfg`）——LuaCs 的 `File.*` 只能写模组目录。
- C# 侧用 `TryGetPackageForPlugin<AILodPlugin>() → pkg.Dir` 拿同一个路径。

### 改进

- AILod 新增 GUI 面板（`LAPA · AI LOD`），滑块 + 输入框 + 范围建议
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
