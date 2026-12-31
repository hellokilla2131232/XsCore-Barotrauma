# LAPA 性能优化 for Barotrauma

[![下载最新版](https://img.shields.io/badge/%E4%B8%8B%E8%BD%BD-%E6%9C%80%E6%96%B0%E7%89%88-brightgreen?style=for-the-badge)](https://github.com/hellokilla2131232/XsCore-Barotrauma/releases/latest)
[![Barotrauma](https://img.shields.io/badge/Barotrauma-1.15.41.0-blue)](https://github.com/hellokilla2131232/XsCore-Barotrauma)
[![License](https://img.shields.io/badge/license-MIT-green)](LICENSE)
[![Release](https://img.shields.io/github/v/release/hellokilla2131232/XsCore-Barotrauma)](https://github.com/hellokilla2131232/XsCore-Barotrauma/releases)

> 面向《潜渊症》的纯优化模组，专门解决「AI 交战时卡顿」。
> 模组版本：**1.6.0** ｜ 适配游戏：**1.15.41.0**
> 界面语言：自动跟随游戏语言（中文游戏 / English）；可在 ESC →「LAPA · AI LOD」面板勾选 English UI，或在 `AILod.cfg` 里设 `language=zh|en|auto`
> 唯一前提：**LuaCs 的 C# 脚本开关必须打开**

**下载地址**：<https://github.com/hellokilla2131232/XsCore-Barotrauma/releases/latest>

English guide: see [README.en.md](README.en.md)

## 简介

《潜渊症》的 AI 开销不在「AI 数量」，而在「同一件事被每帧重复做」。本模组不删单位、不改数值、不动贴图和音效，只在引擎调用层拦掉三类重复劳动：

| 重复劳动 | 谁在重复 | 拦法 |
|---|---|---|
| `<StatusEffect type="Always">` 没写 `interval` → 每帧执行 | 引擎，按内容包里的 XML 走 | 同一实例 1 秒才真执行一次 |
| 站桩 NPC 每帧跑完整 `Update`（寻路+感知+状态机） | 前哨站 AI | 远场闲置单位降到 0.35 秒一次 |
| 每个 AI 各自全量遍历物品表并新建 `List` | `AIObjectiveGetItem` | 按船缓存 0.5 秒，所有 AI 共享一份 |

结果：状态效果调用量降 **27.5%**（549,720 次中拦截 151,400 次，1.13.5.0 实测数据），物品遍历从「33 份重复」降到「1 份复用」。

## 更新日志

完整变更记录见 [changes.md](changes.md)。最新发布在 [Releases](https://github.com/hellokilla2131232/XsCore-Barotrauma/releases) 页面。

## 安装

### 1. 下载并放置

从 [Releases](https://github.com/hellokilla2131232/XsCore-Barotrauma/releases/latest) 下载 **`LAPA-v*.zip`**，解压到游戏根目录，得到：

```
Barotrauma/LocalMods/LAPA 性能优化/   CSharp/Client 下 4 个 .cs + Lua/Autorun 下 5 个 .lua
```

**Release 页面里该下哪个**：

| 文件 | 是什么 | 要不要下 |
|---|---|---|
| **`LAPA-v*.zip`** | 模组本体 | **下这个，唯一要下的** |
| `SHA256SUMS.txt` | 三个产物的校验值 | 可选，想验证下载完整就下 |
| `Source code (zip / tar.gz)` | GitHub 自动生成的仓库源码 | **不要下**，不是可用的模组包 |
| `Release attestation (json)` | GitHub 自动生成的构建溯源 | 不要下 |

只有**一个** zip，不存在「该装哪个」的选择。

### 2. 在游戏里启用

`设置` → `模组` → 勾选 **LAPA 性能优化**。

### 3. 确认 C# 开关

| 游戏版本 | 位置 | 需要的值 |
|---|---|---|
| 1.15+（内置 LuaCs） | 游戏根目录 `LuaCsSetupConfig.xml` | `EnableCsScripting="true"` |
| 1.13 及更早（工作坊 LuaCs） | `WorkshopMods/Installed/2559634234/Config/SettingsShared.xml` | `CsRunPolicy = Enabled` |

C# 开关关掉的话，三个插件不会编译，剩下的只有 Lua 那部分。

### 4. 多人服务器（可选）

`RunConfig.xml` 默认是 `<Server>None</Server>`，**服务端不加载 C# 插件**。

多人游戏里 AI 逻辑在服务端跑，想让服务器也享受优化，需要把：

```xml
<Server>None</Server>
```

改成：

```xml
<Server>Standard</Server>
```

改完重启服务器生效。单人游玩不受影响。

## 两档节流模式

状态效果节流有两档，在 `ESC → 设置 → 模组` 下的 **LAPA · AI LOD** 里选，也可以直接改 `AILod.cfg`：

| 档位 | `statusMode` | 拦什么 | 拦截率 | 兼容性 |
|---|---|---|---|---|
| **安全**（默认） | `safe` | 只拦 `type=Always` | 14.8% | 任何 mod 都不会坏 |
| **中等** | `medium` | `Always` + `OnActive`，排除 30 类关键设备 | **35%** | 实测功能完整 |

**为什么不能全拦**：`OnWearing` / `OnContaining` / `OnInserted` 是「状态持续生效」，性质等同 `Always`。节流后潜水服的 `-50% 减伤` 会在两次应用之间的空档失效，反应堆的燃料检测会失联。

**30 类设备黑名单**（永远不节流）：

```
动力电气   reactor outpostreactor pump engine battery supercapacitor junctionbox ballast
照明       flashlight lamp light searchlight
结构操控   door hatch airlock periscope sonar turret shuttle
生命维持   oxygen vent scrubber
穿戴装备   divingsuit diving suit armor armour helmet epsuit epsp scavbody
```

## 完整配置项

配置文件：`LocalMods\LAPA 性能优化\AILod.cfg`（首次启动自动生成）
也可以用面板改（ESC → 设置 → 模组 → LAPA · AI LOD / LAPA · 高级）

### AI 降频

| 键 | 默认 | 说明 |
|---|---|---|
| `enabled` | `true` | AILod 总开关 |
| `farRadius` | `1510` | 远场半径（像素），超出才降频 |
| `idleInterval` | `0.35` | 降频后的更新间隔（秒） |
| `combatAuto` | `true` | 战斗中自动把远场缩到 25% |
| `targetInterval` | `5` | AI 目标重算间隔（帧），1 = 每帧 |

### 状态效果节流

| 键 | 默认 | 说明 |
|---|---|---|
| `statusMode` | `safe` | `safe` 只拦 Always；`medium` 额外排除反应堆/泵/照明/门 |
| `behaviorExempt` | `1` | 可手持 / 武器 / 引信的效果不节流 |
| `payloadExempt` | `1` | 带伤害 / 爆炸的效果不节流 |
| **`applyInterval`** | **`3`** | **`Character.ApplyStatusEffects` 每 N 帧执行一次。0/1 = 关闭** |
| `projInterval` | `3` | `Character.UpdateProjSpecific` 每 N 帧一次。0/1 = 关闭 |
| `seInterval` | `1` | `StatusEffect.UpdateAll` 每 N 帧一次。1 = 每帧（默认，避免炮塔瞄准表现打架） |

`applyInterval` 会累积跳过的 `deltaTime`，下次执行时一并补上，所以回血、中毒这类按 dt 累加的效果不会被少算。

紧急情况一律放行：玩家本人 / 死亡 / 加压 / 手持物品 / 抓住别人 / 血量低于 50% / 快速移动（> 2.0）。

### 缓存

| 键 | 默认 | 说明 |
|---|---|---|
| **`cachePlayerDist`** | **`1`** | **缓存 `GetDistanceToClosestPlayer`。原版是 O(n²) 遍历全场，这是最大单项收益** |
| `playerDistFrames` | `8` | 距离缓存多少帧重算一次（约 130ms @60fps） |
| `itemsCacheTtl` | `0.50` | `Submarine.GetItems` 缓存有效期（秒） |
| `cacheItemComponent` | `0` | 缓存 `Item.GetComponent<T>`。组件表不变，可长期缓存 |
| `cacheActiveEffect` | `0` | 缓存 `Affliction.GetActiveEffect`。strength 变化 < 0.5 时命中 |
| `cacheHulls` | `0` | 缓存 `Submarine.GetHulls`，TTL 0.5 秒 |

`cacheItemComponent` / `cacheActiveEffect` / `cacheHulls` 默认关闭。想单独对比效果就改 `1`，统计行会显示各自命中率。

### 实验性 / 排查

| 键 | 默认 | 说明 |
|---|---|---|
| `itemSpread` | `4` | 物品时间片分散：`0` 关闭，可选 `2` / `4` / `8` / `16`（Controller / Turret 不受影响） |
| `itemSpreadAccum` | `0` | `1` = 累积 deltaTime（配合 `itemSpread`） |
| `modAttrib` | `0` | `1` = 启用模组级耗时归因 |
| `diag` | `0` | 诊断等级：`0` 关（默认，不写文件）/ `1` 基础 / `2` 全量 |
| `adaptiveQuality` | `1` | `1` = 柔性降质（按帧时间自动降/升光照与粒子上限） |
| `experimental` | `1` | `1` = 允许实验性功能（关掉会强制把 itemSpread / 缓存 / 柔性降质归零） |

### 渲染 / 语言

| 键 | 默认 | 说明 |
|---|---|---|
| `lightShadowOff` | `0` | `1` = 关闭光源阴影投射（默认保留原版光影） |
| `lightBehindOff` | `0` | `1` = 关闭潜艇背光渲染（默认保留原版） |
| `visibleLightLimit` | `0` | `0` = 不干预；`16~512` = 参与光照贴图的光源上限 |
| `particleLimit` | `0` | `0` = 不干预；`16~5000` = 粒子总数上限 |
| `language` | `auto` | 界面语言：`auto` 跟随游戏/系统，`zh` 中文，`en` English |

改完 cfg 后 C# 侧会在 5 秒内重读，不用重启游戏。面板改动同样经 cfg 生效。

## 包含什么

### LAPA（主包）

| 模块 | 层 | 管什么 | 参数 |
|---|---|---|---|
| **StatusThrottlePlugin** | C# | 状态效果节流 + `ApplyStatusEffects` 帧节流 | `Always` 且 `interval<=0` → 1.0s 一次；`applyInterval=3` 时 `Character.ApplyStatusEffects` 每 3 帧一次（带 dt 补偿） |
| **AILodPlugin** | C# | AI 距离分级 + 战斗自适应 | 远场可调（默认 1510px）、闲置降频至 0.35s、战斗中自动缩到 25% |
| **GetItemsCachePlugin** | C# | `Submarine.GetItems` 缓存 | TTL 0.50s、按船实例、只缓存 `alsoFromConnectedSubs=true` |
| **CacheExtPlugin** | C# | 调用热点缓存 | `GetDistanceToClosestPlayer`（O(n²)→O(1)，默认开）、`Item.GetComponent<T>`、`Affliction.GetActiveEffect`、`Submarine.GetHulls`（后三项默认关） |
| **TargetThrottle**（合并进 AILod） | C# | AI 目标选择节流 | 每个怪物每 3 帧算一次 `UpdateTargets`，省 66% |
| **xsperffix.lua** | Lua | 战斗状态感知 | 参战角色插进优先队列，检出 Performance Fix 自动进兼容模式 |
| **cl_status.lua** | Lua | 一键体检 | 命令 `cl_status` |

### LAPA 是唯一包

不装任何附属补丁。Barotraumatic 之类的怪物 mod 漏写 `interval` 的 `type="Always"` 效果，全部由 `StatusThrottlePlugin` 在代码层统一兜住——BT 里有 194 处这样写，覆盖范围远超逐个改 XML 的做法，而且不会因为 mod 更新而失效。

## 诊断日志

**默认不写任何日志文件。** 模组运行时不往你磁盘上记东西，只在游戏控制台留一行初始化信息。

需要排查时才开：**ESC → 设置 → 模组 → LAPA · 高级 → 勾「详细诊断日志」**，或直接改 `AILod.cfg` 的 `diag`。

| `diag` | 内容 | 日志量 |
|---|---|---|
| **`0`（默认）** | **不写文件。控制台只有一行「已加载」** | **0** |
| `1` | 卡顿帧 + 归因 + 事件 + 30 秒摘要 | 约 18 KB/分钟 |
| `2` | 上面全部 + 帧分解 / 类型 TOP / 引擎内部分解 / 物品清册 | 约 110 KB/分钟 |

日志位置：`LocalMods\LAPA 性能优化\StatusThrottle_diag.log` 与 `AILod_diag.log`。**上限分别是 2 MB 和 1 MB，超了自动截断重建**，不会写爆磁盘。

报问题时打开 `diag=2`（面板里的「详细诊断日志」就是切到 2），复现一次，把这两个日志发出来。

### 引擎性能快照

每 30 秒输出一行，直接读引擎自己的 `PerformanceCounter`（它在 `GameScreen.Update/Draw` 里已经用 `Stopwatch` 分段计时）：

```
引擎性能 | Update=14.64, U:Character=3.67, U:MapEntity:Items=6.96, U:Physics=0.71, Draw=3.77, D:Map:Lighting=0.73
```

比看 FPS 准确 —— 帧率会被 GPU 和等待时间污染，这个数字只反映 CPU 侧各阶段的真实耗时。

## 命令

| 命令 | 作用 |
|---|---|
| `cl_status` | 一键体检：Lua 层 / C# 层 / 运行时三栏 |
| `cl_perf` | 帧时间统计 |
| `cl_perf_mode` | 确认兼容模式还是独立模式 |
| `cl_perf_toggle` | 开关战斗感知 |

## 验证

启动后打开控制台（` 键），这四行都应该在：

```
[LAPA-StatusThrottle] 已加载 | interval字段=Interval | type字段=Type(属性) | 已 patch N 个 Apply 重载 | 节流 1.00s
[LAPA-AILod] 已加载 | 远场 1510px | 闲置 AI 降频至 0.35s | 已 patch N 个 Update 重载
[LAPA-GetItemsCache] 初始化 | TTL=0.50s | 缓存 Submarine.GetItems，所有 AI 共享
[LAPA-Perf] 已启用：模式=独立/兼容 | 战区半径=3000
```

进游戏 30 秒后：

```
[LAPA-GetItemsCache] 命中 X/Y (Z%) | 缓存条目 N
```

命中率越高越好，目标 **> 80%**。低于 50% 说明没有 AI 在频繁调用 `GetItems`，那这部分开销本来就不在你的机器上。

## 兼容性

### 与 Performance Fix

**不冲突，互补**。

| 系统 | 管什么 |
|---|---|
| Performance Fix | 全局 tick 节奏、interval、光影合并 |
| LAPA | 拦截具体引擎调用、按条件跳过 |

`xsperffix.lua` 启动时检测 Performance Fix，检出就进**兼容模式**：不接管 interval、不动优先级表，只追加战斗参与者。日志里会打印 `模式=兼容`。

### 与 Barotraumatic

**不需要任何兼容补丁**。

LAPA 1.1.0 之前发过一个 `XsBtFix`（整份复制 BT 的 `bt_stalker.xml` / `bt_teleglitch.xml`，只补 `interval`），1.1.1 起**已移除**。原因：

| 问题 | 说明 |
|---|---|
| 覆盖不全 | 只补 2 个生物的 6 处，BT 里有 194 处同类写法 |
| 会过时 | 整份复制怪物定义，BT 一更新就回滚到旧版 |
| 排序脆弱 | `<Override>` 型排错位置就静默失效 |

`StatusThrottlePlugin` 在代码层拦的是**所有**内容包的 `type="Always"` 且 `interval<=0` 的效果，BT 更新也不受影响。

### 与 1.15 官方优化

1.15 的 `Optimizations` 章节做了三件与我们重叠的事，**收益会被官方吃掉一部分**：

| 官方改动 | 对本模组的影响 |
|---|---|
| 离屏 ragdoll 停用更激进 | AILod 收益下降 |
| 前哨站 NPC AI 优化 | AILod 收益下降 |
| `OnlyInside/OnlyOutside` 状态效果无目标时不再执行 | StatusThrottle 收益下降 |

`GetItemsCache` 不受影响——官方日志没提 `AIObjectiveGetItem` 或 `Submarine.GetItems`。

## 已知限制

| 项 | 说明 |
|---|---|
| **GetItems 缓存共享 List** | 下游若写入会互相污染；当前 `FindTargetItem` 只读，安全 |
| **AILod 跳过 Update** | 1.15 的签名是 `Update(float, Camera)`，跳过会连带跳过其中的相机相关分支；只跳「远场 + 闲置 + 不动」的单位 |
| **AILod 在 1.2.0 及之前从未生效** | patch 挂在了 `Character.Update` 基类上，而 AI 实际执行的是 `AICharacter.Update` 覆写方法。1.3.0 才修好，所以升级后 AI 降频会第一次真正开始工作（实测跳过率 93%）。觉得 AI 反应变迟钝就把「启用 AILod」关掉 |
| **C# 插件失败不报错到界面** | 编译失败只写日志，看不到就说没生效 |
| **cl_status 的 C# 栏是间接指标** | 插件是编译进 DLL 的静态类，Lua 查不到实例，只能看启动日志 |

## 开发

```powershell
# 1. 提交前先跑编译校验（需要本机装有游戏）
pwsh -File .github\scripts\verify-compile.ps1

# 2. 打包 + 全部门禁（版本号/编码/XML）
pwsh -File .github\scripts\package-release.ps1

# 3. 产物在 build\release-assets\
```

修改 `VERSION` 后推送 `main`，GitHub Actions 会自动打 `v<版本>` 标签并发布 Release。`VERSION` 与两个 `filelist.xml` 的 `modversion` 必须一致，否则门禁直接失败。

## 相关项目

同一作者的 Dugong Refit 潜艇改型（独立包，未在此仓库发布）：外壳 200→400、引擎 270→520、反应堆 3000→6500，三个制造台、三门 coilgun、自动反应堆。

## 许可

MIT
