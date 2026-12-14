using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

using HarmonyLib;

using Barotrauma;

using Microsoft.Xna.Framework;

namespace LAPA.StatusThrottle
{
    /// <summary>
    /// 通用状态效果节流器（C# 层）
    ///
    /// 解决的问题：
    ///   任何内容包里 &lt;StatusEffect type="Always"&gt; 若未写 interval，
    ///   引擎会每帧执行它（Explosion / SpawnItem / ParticleEmitter / Affliction）。
    ///   BT 里有 194 处这样写，AA 包里 138 处，其它模组也有。
    ///   Lua 侧访问不到 StatusEffect 内部字段，所以只能在这一层拦。
    ///
    /// 做法：
    ///   反射找出 StatusEffect 的 Interval 字段（1.15 起是 readonly float Interval）；
    ///   Patch 全部三个 Apply 重载，在 Prefix 里做节流：
    ///     1) interval == 0（XML 没写）           → 压到 throttleSeconds
    ///     2) 0 &lt; interval &lt; minRespectSeconds  → 也压到 throttleSeconds
    ///     3) interval &gt;= minRespectSeconds      → 放行，交给引擎自己控频
    ///   且只对 type 含 "Always" 的效果生效。
    ///
    /// 诊断（StatusThrottle_diag.log）：
    ///   每 30 秒输出一次全局统计，外加「调用次数最多的 10 个效果」，
    ///   每个效果按 Identifier / type / range / target / interval 拼成可读签名。
    /// </summary>
    public class StatusThrottlePlugin : IAssemblyPlugin
    {
        private static Harmony _harmony;

        // 反射句柄
        private static FieldInfo _intervalField;
        private static FieldInfo _typeField;      // 1.13 及更早
        private static PropertyInfo _typeProp;    // 1.15 起
        private static FieldInfo _identField;     // Identifier
        private static PropertyInfo _rangeProp;   // Range
        private static PropertyInfo _targetTypesProp;
        private static PropertyInfo _afflictionsProp;  // Afflictions（Identifier 拿不到时的兜底）

        private static bool _enabled = true;
        private static float _throttle = 1.0f;
        private static float _minRespect = 0.5f;

        // 节流强度档位
        //   0 = 安全（默认）：只拦 type 含 Always 的效果，兼容所有 mod
        //   1 = 中等：Always + OnActive/OnWearing/OnInserted/OnContained，
        //             但排除设备黑名单（反应堆/泵/照明/门）——实测这些被拦就废
        //   2 = 强力：除一次性事件外全拦。实测能让 AA CQB 从 15 帧到 60 帧，
        //             但反应堆裂变速率归零、泵停转、手电不亮
        private static int _mode = 0;

        // 设备黑名单：这些 owner 的效果永远不节流（在 mode>=1 时生效）
        private static readonly string[] _neverThrottleOwners = new[]
        {
            // 动力与电气
            "reactor", "outpostreactor", "pump", "engine", "battery",
            "supercapacitor", "junctionbox", "ballast",
            // 照明
            "flashlight", "lamp", "light", "searchlight",
            // 结构与操控
            "door", "hatch", "airlock", "periscope", "sonar", "turret", "shuttle",
            // 生命维持
            "oxygen", "vent", "scrubber",
            // 穿戴装备（减伤/防护靠 OnActive 每帧刷新时也不能拦）
            "divingsuit", "diving", "suit", "armor", "armour", "helmet",
            "epsuit", "epsp", "scp_aascavbody",
        };

        private static readonly Dictionary<StatusEffect, float> _lastRun = new Dictionary<StatusEffect, float>();
        private static readonly Stopwatch _clock = Stopwatch.StartNew();

        // ---------- 计时器/资源型效果豁免 ----------
        // 实测根因（2026-11-30）：手雷引信是
        //   <StatusEffect type="OnActive" targettype="This" Condition="-24">
        // 由 ItemComponent.Update → ApplyStatusEffects(OnActive, deltaTime) 每帧推进，
        // 靠 condition 每秒 -24 归零触发 OnBroken 爆炸。
        // 一旦按 _throttle（默认 1.0 秒）放行，每秒 60 次的 deltaTime 只留下 1 份，
        // 等效计时变慢 60 倍：4 秒引信变 4 分钟 → 丢出去就是不炸。
        // 凡是会连续改 condition / charge 的效果（引信、电池、燃料、激光充能）一律放行。
        private static readonly Dictionary<StatusEffect, bool> _timerEffectCache = new Dictionary<StatusEffect, bool>();
        private static FieldInfo _propertyEffectsField;
        private static long _timerExempt;

        private static bool ChangesConditionOrCharge(StatusEffect se)
        {
            if (se == null) return false;
            bool cached;
            if (_timerEffectCache.TryGetValue(se, out cached)) return cached;

            bool result = false;
            try
            {
                // ① 引擎自带判定：会改变耐久的效果（引信、腐蚀、自修复）
                if (se.ReducesItemCondition() || se.IncreasesItemCondition()) result = true;

                // ② 充能类：PropertyEffects 里出现 charge / fuel / usecondition
                if (!result)
                {
                    if (_propertyEffectsField == null)
                    {
                        _propertyEffectsField = typeof(StatusEffect).GetField("PropertyEffects",
                            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    }
                    if (_propertyEffectsField != null)
                    {
                        var arr = _propertyEffectsField.GetValue(se) as System.Collections.IEnumerable;
                        if (arr != null)
                        {
                            foreach (object t in arr)
                            {
                                if (t == null) continue;
                                var f = t.GetType().GetField("Item1");   // ValueTuple<Identifier, object> 的键
                                if (f == null) continue;
                                object pn = f.GetValue(t);
                                if (pn == null) continue;
                                string name = pn.ToString().ToLowerInvariant();
                                if (name == "condition" || name == "charge" || name == "usecondition" || name == "fuel")
                                {
                                    result = true;
                                    break;
                                }
                            }
                        }
                    }
                }
            }
            catch { }

            if (_timerEffectCache.Count > 4000) _timerEffectCache.Clear();
            _timerEffectCache[se] = result;
            return result;
        }

        // ---------- 行为豁免：按「组件能力」判定，不看注册名 ----------
        // 判据来自鹰桑的「方法标记」思路：只要对象上存在某种组件/方法，就自动获得豁免权限。
        // 这比维护关键词表靠谱 —— 实测 scp_ak74m 里根本没有 "rifle" 子串，
        // 而模组注册名前缀（scp_ / sgt_ / ek_ / azf_ / hk416…）毫无规律。
        // 判据：物品挂了「可手持（含 Throwable）/ 任何以 Weapon 结尾的组件 / 弹丸 / 引信 / 推进器」
        //      → 它的效果一律按「行为」处理，永不节流。
        //      这些物品的每帧状态就是游戏行为本身：射速、投掷、引信、推进姿态。
        private static bool _behaviorExemptOn = true;
        private static readonly Dictionary<string, bool> _behaviorPrefabCache = new Dictionary<string, bool>();
        private static readonly HashSet<string> _behaviorPrefabSeen = new HashSet<string>();
        private static long _behaviorExempt;

        private static bool IsBehaviorEntity(Entity entity)
        {
            var item = entity as Item;
            if (item == null || item.Prefab == null) return false;

            // Identifier 是 struct，.Value 直接返回内部的 string 引用 —— 零分配。
            // 原来用 .ToString()，Identifier.ToString() 会做一次规范化/拼接，
            // 而这条路径在所有 Always/OnActive 效果上都会走（实测 35 万次/30 秒）。
            string id;
            try { id = item.Prefab.Identifier.Value; }
            catch { return false; }
            if (string.IsNullOrEmpty(id)) return false;

            // 正在移动的物品一律不节流：物理速度不为零说明它被推动/搬运/弹射，
            // 这时候任何「按帧累积」的效果都必须连续执行，否则表现为「慢速漂移」。
            try
            {
                var body = item.body;
                if (body != null)
                {
                    var lv = body.LinearVelocity;
                    if (Math.Abs(lv.X) > 0.15f || Math.Abs(lv.Y) > 0.15f) return true;
                }
            }
            catch { }

            bool cached;
            if (_behaviorPrefabCache.TryGetValue(id, out cached)) return cached;

            bool result = false;
            try
            {
                if (item.Components != null)
                {
                    for (int i = 0; i < item.Components.Count; i++)
                    {
                        var comp = item.Components[i];
                        if (comp == null) continue;
                        if (comp is Barotrauma.Items.Components.Holdable) { result = true; break; }
                        string cn = comp.GetType().Name;
                        if (cn.EndsWith("Weapon", StringComparison.Ordinal)) { result = true; break; }
                        // Turret：炮台转动/瞄准/装弹全靠 StatusEffect 驱动，被节流就是「抽抽」
                        // ItemContainer：装弹器/弹匣类，装填动作是状态效果
                        // Engine / Pump：推进与注排水，需要连续响应
                        // MotionSensor / Sonar：检测类，采样间隔被拉长就失灵
                        if (cn == "Projectile" || cn == "Propulsion" || cn == "TriggerComponent"
                            || cn == "Turret" || cn == "ItemContainer" || cn == "Engine"
                            || cn == "Pump" || cn == "MotionSensor" || cn == "Sonar"
                            || cn == "Reactor" || cn == "Steering")
                        {
                            result = true;
                            break;
                        }
                    }
                }
            }
            catch { }

            if (_behaviorPrefabCache.Count > 4000) _behaviorPrefabCache.Clear();
            _behaviorPrefabCache[id] = result;
            if (result && _behaviorPrefabSeen.Count < 300) _behaviorPrefabSeen.Add(id);
            else if (!result) TallyComponents(item);
            return result;
        }

        // ---------- 未知组件统计：让「适配漏了什么」自己冒出来 ----------
        // 每判定一个 prefab，把它的组件类型名记一笔。30 秒打一次 TOP，人工一眼就能看出
        // 哪个 mod 用了我们没预料到的组件（例如自定义引爆器、重力井）。
        private static readonly Dictionary<string, long> _compTypeTally = new Dictionary<string, long>();

        // ---------- 物品清册：类型 → 组件清单 → 实例数 ----------
        // 目的：给「反向白名单」提供依据 —— 先看清全场有哪些物品类型、各挂了什么组件，
        // 再决定哪些必须每帧更新（化学/声波/传感器/炮弹），哪些可以直接跳过。
        private static bool[] _profiledById;   // 65536，标记该 Item.ID 是否已做过清册
        private static readonly Dictionary<Identifier, string> _prefabComps
            = new Dictionary<Identifier, string>(512);
        private static readonly Dictionary<Identifier, long> _prefabInstances
            = new Dictionary<Identifier, long>(512);
        private static readonly Dictionary<Identifier, long> _prefabUpdates
            = new Dictionary<Identifier, long>(512);

        /// <summary>每个 Prefab 的首次实例进来时记一次组件清单，后续只累加实例数。</summary>
        private static void ProfilePrefab(Item item)
        {
            try
            {
                if (item == null || item.Prefab == null) return;
                Identifier key = item.Prefab.Identifier;

                long n;
                if (_prefabInstances.TryGetValue(key, out n))
                {
                    _prefabInstances[key] = n + 1;
                    return;
                }
                if (_prefabComps.Count >= 800) return;   // 上限保护

                var sb = new System.Text.StringBuilder(96);
                if (item.Components != null)
                {
                    for (int i = 0; i < item.Components.Count && i < 12; i++)
                    {
                        var c = item.Components[i];
                        if (c == null) continue;
                        string cn = c.GetType().Name;
                        if (cn == "ItemComponent") continue;
                        if (cn.Length > 20) cn = cn.Substring(0, 20);
                        if (sb.Length > 0) sb.Append(',');
                        sb.Append(cn);
                    }
                }
                _prefabComps[key] = sb.Length == 0 ? "(裸)" : sb.ToString();
                _prefabInstances[key] = 1;
            }
            catch { }
        }

        private static void TallyComponents(Item item)
        {
            try
            {
                if (item.Components == null) return;
                for (int i = 0; i < item.Components.Count; i++)
                {
                    var c = item.Components[i];
                    if (c == null) continue;
                    string cn = c.GetType().Name;
                    if (cn == "ItemComponent") continue;      // 裸组件没信息量
                    long v;
                    _compTypeTally.TryGetValue(cn, out v);
                    if (_compTypeTally.Count < 400 || v > 0) _compTypeTally[cn] = v + 1;
                }
            }
            catch { }
        }

        // ---------- 载荷豁免（L3/L4）：Affliction 与 Explosion ----------
        // 这两类同样是「按帧累积」的物理量：mod 的「每秒中毒 / 燃烧 / 辐射 / 腐蚀」
        // 全靠每帧 Apply 累加，被节流就是慢 60 倍 —— 和手雷引信是同一类 bug，
        // 只是症状不显眼（表现为「伤害怎么这么低」「毒气没反应」）。
        private static bool _payloadExemptOn = true;
        private static readonly Dictionary<StatusEffect, bool> _payloadCache = new Dictionary<StatusEffect, bool>();
        private static long _payloadExempt;

        private static bool HasStatefulPayload(StatusEffect se)
        {
            if (se == null) return false;
            bool cached;
            if (_payloadCache.TryGetValue(se, out cached)) return cached;

            bool result = false;
            try
            {
                var affs = se.Afflictions;
                if (affs != null && affs.Count > 0) result = true;

                if (!result)
                {
                    var exps = se.Explosions;
                    if (exps != null)
                    {
                        foreach (var e in exps) { if (e != null) { result = true; break; } }
                    }
                }
            }
            catch { }

            if (_payloadCache.Count > 4000) _payloadCache.Clear();
            _payloadCache[se] = result;
            return result;
        }

        private static int _patchedCount;
        private static long _calls;
        private static long _blocked;
        private static long _shortPressed;

        // ---------- 按签名的调用统计 ----------
        // key = 实例 hash + 持有者 hash，因为同一个 StatusEffect 实例可能被不同 entity 调用
        private static readonly Dictionary<string, string> _sigCache = new Dictionary<string, string>();
        private static readonly Dictionary<string, long> _bySig = new Dictionary<string, long>();
        private static readonly Dictionary<string, long> _blockedBySig = new Dictionary<string, long>();
        // 预分配容量避免反复扩容（每 30 秒清空，峰值约 2 万个）
        private static readonly HashSet<StatusEffect> _allInstances = new HashSet<StatusEffect>(30000);

        // ---------- 诊断日志 ----------
        private static string _diagPath;
        private static string _cfgPath;
        private static DateTime _cfgWriteTime = DateTime.MinValue;
        private static float _lastCfgCheck;

        // ---------- 配置热重载：改用 FileSystemWatcher ----------
        //
        // 原来每 5 秒轮询 File.Exists + GetLastWriteTime。
        // 上一版为了减少磁盘 IO 拉长到 20 秒，代价是面板改完要等 20 秒才生效。
        //
        // 正确做法是去掉轮询：监听文件所在目录，有写入事件就置脏标记，
        // Maintain 里看到标记立刻重载。零轮询开销，生效延迟约 300ms。
        //
        // 保留一个 60 秒的兜底检查，防止 watcher 在某些环境失效。
        private static FileSystemWatcher _cfgWatcher;
        private static volatile int _cfgDirty;
        private static float _cfgDirtyAt;
        private static float _lastStatsAt;

        public void Initialize()
        {
            _harmony = new Harmony("lapa.statusthrottle");
            ProbeFields();
        }

        public void Dispose()
        {
            try { _harmony?.UnpatchSelf(); } catch { }
        }

        public void PreInitPatching()
        {
        }

        public void OnLoadCompleted()
        {
            ResolveDiagPath();
            LoadConfig();
            StartCfgWatcher();
            PatchAll();
            PatchNearby();
            PatchAffliction();
            PatchItemHull();
            PatchPerfTrace();
            PatchModAttrib();
            LuaCsLogger.Log(string.Format(
                "[LAPA-StatusThrottle] 已加载 | interval={0} | type={1} | 已 patch {2} 个 Apply 重载 | 模式={3}({4}) | 长间隔放行阈值 {5:F2}s | 节流 {6:F2}s",
                _intervalField != null ? _intervalField.Name : "NULL",
                _typeField != null ? _typeField.Name : (_typeProp != null ? _typeProp.Name + "(属性)" : "NULL"),
                _patchedCount, ModeName(), _mode, _minRespect, _throttle));
            LuaCsLogger.Log("[LAPA-StatusThrottle] 身份 | " + DescribeRole());
            Diag(string.Format("===== LAPA-StatusThrottle 启动 {0} =====", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")));
            Diag("身份 | " + DescribeRole());
            Diag(string.Format("OnLoadCompleted | patched={0} | 模式={1}({2}) | minRespect={3:F2}s | throttle={4:F2}s | diag={5}",
                _patchedCount, ModeName(), _mode, _minRespect, _throttle, _diagPath ?? "(无)"));
        }

        // ---------- 诊断路径 ----------
        private static void ResolveDiagPath()
        {
            try
            {
                var setup = LuaCsSetup.Instance;
                ContentPackage pkg;
                if (setup != null && setup.PluginManagementService.TryGetPackageForPlugin<StatusThrottlePlugin>(out pkg) && pkg != null)
                {
                    _diagPath = Path.Combine(pkg.Dir, "StatusThrottle_diag.log");
                }
            }
            catch (Exception e)
            {
                LuaCsLogger.LogError("[LAPA-StatusThrottle] 解析诊断路径失败: " + e.Message);
            }
        }

        // ---------- 诊断等级 ----------
        // 0 = 关闭（只写启动行）
        // 1 = 基础（卡顿帧 + 归因 + 事件 + 30 秒摘要）—— 二测默认，测试者报问题时有用
        // 2 = 全量（含所有调查探针：帧分解/类型TOP/EventMgr/Lua/Light/物品清册…）
        // 用 2 会明显增加日志量与磁盘 IO，只在排查时开。
        private static int _diagLevel = 0;

        // 日志超过这个大小就截断重来，防止长会话写爆磁盘
        private const long DiagMaxBytes = 2L * 1024 * 1024;   // 2 MB
        private static long _diagBytes = -1;

        private static void Diag(string msg)
        {
            if (_diagLevel < 1) return;
            DiagWrite(msg);
        }

        /// <summary>只在诊断等级 2 时输出（调查用探针，普通玩家不需要）。</summary>
        private static void Diag2(string msg)
        {
            if (_diagLevel < 2) return;
            DiagWrite(msg);
        }

        private static void DiagWrite(string msg)
        {
            if (string.IsNullOrEmpty(_diagPath)) return;
            try
            {
                if (_diagBytes < 0)
                {
                    try { _diagBytes = File.Exists(_diagPath) ? new FileInfo(_diagPath).Length : 0; }
                    catch { _diagBytes = 0; }
                }

                string line = string.Format("[{0}] {1}{2}",
                    DateTime.Now.ToString("HH:mm:ss"), msg, Environment.NewLine);

                if (_diagBytes > DiagMaxBytes)
                {
                    // 超限：整体重写，只留这一行，避免无限增长
                    File.WriteAllText(_diagPath,
                        string.Format("[{0}] === 日志达到 {1:N0} 字节，已截断重建 ==={2}",
                            DateTime.Now.ToString("HH:mm:ss"), DiagMaxBytes, Environment.NewLine)
                        + line,
                        new UTF8Encoding(false));
                    _diagBytes = line.Length;
                    return;
                }

                File.AppendAllText(_diagPath, line, new UTF8Encoding(false));
                _diagBytes += line.Length;
            }
            catch { }
        }

        // ---------- AddNearbyTargets 探针 ----------
        // 目的：先证实「按范围取对象」到底有多贵，再决定要不要做缓存。
        // AddNearbyTargets 是 target="NearbyCharacters/NearbyItems" 的落地实现，
        // 第一行就是 if (Range <= 0) return;，所以只统计 Range > 0 的才有意义。
        private static long _nearbyCalls;         // 被调用总次数
        private static long _nearbyPositive;      // Range > 0 的次数（真正会遍历的）
        private static long _nearbyYielded;       // 累计往 targets 里塞了多少对象
        private static readonly Dictionary<string, long> _nearbyByRange = new Dictionary<string, long>();
        private static int _nearbyPatched;

        private static void PatchNearby()
        {
            if (_harmony == null) return;
            try
            {
                var m = AccessTools.Method(typeof(StatusEffect), "AddNearbyTargets");
                if (m == null)
                {
                    Diag2("探针 | AddNearbyTargets 未找到，跳过");
                    return;
                }
                _harmony.Patch(m,
                    prefix: new HarmonyMethod(AccessTools.Method(typeof(StatusThrottlePlugin), nameof(NearbyPrefix))),
                    postfix: new HarmonyMethod(AccessTools.Method(typeof(StatusThrottlePlugin), nameof(NearbyPostfix))));
                _nearbyPatched = 1;
                Diag2("探针 | AddNearbyTargets 已挂上");
            }
            catch (Exception e)
            {
                Diag2("探针 | 挂 AddNearbyTargets 失败: " + e.Message);
            }
        }

        private static void NearbyPrefix(StatusEffect __instance, Vector2 worldPosition, List<ISerializableEntity> targets, out int __state)
        {
            __state = targets != null ? targets.Count : 0;
            // 这里后面要反射读 range，diag 关闭时完全没必要
            if (_diagLevel < 1) return;
            try
            {
                _nearbyCalls++;

                float r = 0f;
                try
                {
                    if (_rangeProp != null)
                    {
                        object v = _rangeProp.GetValue(__instance);
                        if (v is float f) r = f;
                    }
                }
                catch { }

                if (r > 0f)
                {
                    _nearbyPositive++;
                    string bucket = r >= 2000f ? ">=2000"
                                  : r >= 1000f ? "1000-1999"
                                  : r >= 500f  ? "500-999"
                                  : r >= 100f  ? "100-499"
                                  : "<100";
                    long c;
                    _nearbyByRange.TryGetValue(bucket, out c);
                    _nearbyByRange[bucket] = c + 1;
                }
            }
            catch { }
        }

        private static void NearbyPostfix(StatusEffect __instance, List<ISerializableEntity> targets, int __state)
        {
            try
            {
                if (targets != null && targets.Count > __state)
                {
                    _nearbyYielded += (targets.Count - __state);
                }
            }
            catch { }
        }

        // ---------- Item.Update 时间片分散（T 分包） ----------
        // 思路：3,789 个物品里约 1,000 个处于激活态，每帧各 Update 一次
        // = 60,000 次/秒。总量虽稳定，但分布集中在战斗尖峰那几帧。
        // 做法：按 ID 哈希分成 N 桶，每帧只跑其中一桶；跳过时累积 deltaTime，
        //       轮到时一次性补上，逻辑时间连续、行为等价。
        // 代价：单个物品最大延迟 = N 帧（4 桶 ≈ 66ms，低于人类 100ms 感知阈值）。
        private static int _itemSpread = 0;   // 0=关闭；2/4/8/16 = 分几桶（必须是 2 的幂）
        private static int _itemSpreadAccum = 1; // 1=跳过时累积 deltaTime（逻辑连续）；0=不累积（工作量真降）

        // 时间片分散的额外白名单：这些物品的 Update 里有「按帧计时」的逻辑，
        // 一旦降频就会出问题（枪械射速变慢、手持物位置抽搐）。
        private static readonly string[] _itemSpreadWhitelist = new[]
        {
            // 远程武器：射击冷却在 Item.Update 里推进
            "rifle", "smg", "pistol", "shotgun", "revolver", "sniper",
            "harpoon", "speargun", "launcher", "grenade", "explosive",
            "flamethrower", "chaingun", "railgun", "taser", "stun", "baton",
            // 弹药类：装填/计数
            "ammobox", "ammo", "magazine", "cartridge", "round",
            // 手持/装备：视觉位置跟随
            "handheld", "handitem",
        };

        // 用数组按 Item.ID（UInt16，0~65535）直接索引，替代 Dictionary。
        // 字典查找约 50ns，数组约 2ns，60,000 次/秒下差 2.9ms/秒 —— 这个差距就是
        // 上一版「尖峰削平了但均值掉了」的原因。
        private const int ItemIdSlots = 65536;
        private static float[] _itemAccumById;      // 256 KB
        private static byte[]  _itemBucketById;     //  64 KB，存 bucket+1（0 表示未初始化）
        private static sbyte[] _itemCriticalById;   //  64 KB，-1=未判定 0=普通 1=关键

        // 诊断：记录「哪些物品正在被跳过」（每 30 秒打印 TOP 20 后清空）
        private static readonly Dictionary<string, long> _skipStats = new Dictionary<string, long>();
        private static bool _itemArraysReady;

        // ---------- 堆叠同步探针（只观测，不改行为）----------
        //
        // Item.Update 里有一段常驻循环：
        //
        //     if (isDroppedStackOwner && body != null)
        //         foreach (var item in droppedStack)
        //         {
        //             if (item == this) continue;
        //             item.body.Enabled = false;
        //             item.body.SetTransformIgnoreContacts(this.SimPosition, this.body.Rotation, true);
        //         }
        //
        // 也就是说：**掉在地上的一堆物品**（比如打完架满地弹壳），
        // 由 owner 每帧遍历整个堆叠，逐个改写物理体的 transform。
        // 32 个一堆 = 每帧 32 次 Farseer 的 SetTransformIgnoreContacts。
        //
        // 这个探针只统计「到底触发了多少次、每次遍历多少成员」，
        // 用来判断值不值得优化，不改任何行为。
        //
        // 用 FieldRefAccess 而不是 GetValue：两个字段都是 private，
        // 反射 GetValue 对 bool 会装箱，每秒几万次就是几 MB 的垃圾。
        // FieldRefAccess 在初始化时生成委托，之后零分配。
        //
        // 延迟初始化：万一字段名对不上，不能把整个类的静态构造弄崩。
        private static AccessTools.FieldRef<Item, bool> _fIsDroppedStackOwner;
        private static AccessTools.FieldRef<Item, List<Item>> _fDroppedStack;
        private static bool _stackProbeTried;
        private static bool _stackProbeReady;

        // 周期累计（每 30 秒清零一次）
        private static long _stackOwnerUpdates;   // 走了堆叠循环的次数
        private static long _stackMemberIters;    // 累计遍历的成员数（= 累计物理体改写次数）
        private static int _stackMaxSize;         // 观察到的最大堆叠成员数

        // 容器内 / 地上 的物品分布
        //
        // 为什么统计这个：Item.Update 的 489 条 IL 里，第 321~430 段
        // 是 UpdateTransform / CurrentHull / ApplyWaterForces / Splash /
        // 游泳速度倍率 —— 全是「物品在水里、在物理世界里的表现」。
        // 柜子里的绷带既不在水里也不参与物理，这一整段对它纯属浪费。
        //
        // 但值不值得动，取决于容器内物品占多大比例。
        private static long _itemInContainer;     // ParentInventory != null 的次数
        private static long _itemOnGround;        // ParentInventory == null 的次数
        private static int  _itemContainerMaxId;  // 观察到的最大物品 ID（估算总数用）

        private static void EnsureStackProbe()
        {
            if (_stackProbeTried) return;
            _stackProbeTried = true;
            try
            {
                // 用 FieldInfo 重载而不是字符串重载：
                // 字符串版在部分 Harmony 版本里拿不到 private 字段，
                // 直接返回 null 或抛异常，导致探针永远「未就绪」。
                var f1 = AccessTools.Field(typeof(Item), "isDroppedStackOwner");
                var f2 = AccessTools.Field(typeof(Item), "droppedStack");
                if (f1 != null && f2 != null)
                {
                    _fIsDroppedStackOwner = AccessTools.FieldRefAccess<Item, bool>(f1);
                    _fDroppedStack = AccessTools.FieldRefAccess<Item, List<Item>>(f2);
                    _stackProbeReady = _fIsDroppedStackOwner != null && _fDroppedStack != null;
                }
                else
                {
                    _stackProbeReady = false;
                }
            }
            catch
            {
                _stackProbeReady = false;
            }
        }

        /// <summary>ID 位混合，保证同类物品也散到不同桶。</summary>
        private static int ItemBucketOf(Item item, int buckets)
        {
            unchecked
            {
                int h = (int)item.ID;
                h ^= h >> 16;
                h *= 0x7feb352d;
                h ^= h >> 15;
                h *= (int)0x846ca68b;   // 超出 int.MaxValue，必须显式转换
                h ^= h >> 16;
                return h & (buckets - 1);
            }
        }

        /// <summary>按时间推算当前该跑哪一桶（16ms ≈ 一帧）。</summary>
        private static int CurrentItemSlot(int buckets)
        {
            long ms = _clock.ElapsedMilliseconds;
            return (int)((ms / 16L) % buckets);
        }

        private static void EnsureItemArrays()
        {
            if (_itemArraysReady) return;
            _itemAccumById = new float[ItemIdSlots];
            _itemBucketById = new byte[ItemIdSlots];
            _itemCriticalById = new sbyte[ItemIdSlots];
            for (int i = 0; i < ItemIdSlots; i++) _itemCriticalById[i] = -1;
            _profiledById = new bool[ItemIdSlots];
            _lightDoneById = new bool[ItemIdSlots];
            _lightOrigShadowById = new byte[ItemIdSlots];
            _lightOrigBehindById = new byte[ItemIdSlots];
            _firstSeenById = new bool[ItemIdSlots];
            _itemArraysReady = true;
        }

        /// <summary>关键设备（反应堆/泵/引擎/照明/门/炮塔等）不参与分散，永远每帧更新。</summary>
        /// <summary>
        /// 反射拿 GraphicsSettings 实例和两个字段。
        ///
        /// 路径：GameSettings.currentConfig（Config 是 internal）
        ///        .Graphics（GraphicsSettings，internal）
        /// 全程反射，缓存 FieldInfo。
        /// </summary>
        private static void ResolveGraphicsSettings()
        {
            if (_gsResolved) return;
            _gsResolved = true;

            try
            {
                const System.Reflection.BindingFlags F =
                    System.Reflection.BindingFlags.Public |
                    System.Reflection.BindingFlags.NonPublic |
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.Static;

                var gsType = typeof(Barotrauma.GameSettings);
                var fCur = gsType.GetField("currentConfig", F);
                if (fCur == null) { Diag("图形设置 | 没找到 currentConfig"); return; }

                object cfgObj = fCur.IsStatic
                    ? fCur.GetValue(null)
                    : fCur.GetValue(Barotrauma.GameMain.GameSession);   // 实例字段时的兜底
                if (cfgObj == null) { Diag("图形设置 | currentConfig 为 null"); return; }

                var fGfx = cfgObj.GetType().GetField("Graphics", F);
                if (fGfx == null) { Diag("图形设置 | 没找到 Graphics 字段"); return; }

                _gsGraphics = fGfx.GetValue(cfgObj);
                if (_gsGraphics == null) { Diag("图形设置 | Graphics 为 null"); return; }

                var tGfx = _gsGraphics.GetType();
                _fVisibleLightLimit = tGfx.GetField("VisibleLightLimit", F);
                _fParticleLimit = tGfx.GetField("ParticleLimit", F);

                Diag(string.Format("图形设置 | 接入成功 | 光源上限字段={0} 粒子上限字段={1}",
                    _fVisibleLightLimit != null, _fParticleLimit != null));
            }
            catch (Exception ex) { Diag("图形设置 | 异常: " + ex.Message); }
        }

        /// <summary>
        /// 应用图形设置（只在配置项非 0 且值确实不同时才写）。
        /// VisibleLightLimit / ParticleLimit 都是每帧被读的，改了立刻生效。
        /// </summary>
        private static void ApplyGraphicsTweaks()
        {
            if (!_gsResolved) ResolveGraphicsSettings();
            if (_gsGraphics == null) return;

            try
            {
                bool changed = false;

                if (_visibleLightLimitSet > 0 && _fVisibleLightLimit != null)
                {
                    int cur = (int)_fVisibleLightLimit.GetValue(_gsGraphics);
                    if (cur != _visibleLightLimitSet)
                    {
                        _fVisibleLightLimit.SetValue(_gsGraphics, _visibleLightLimitSet);
                        changed = true;
                    }
                }

                if (_particleLimitSet > 0 && _fParticleLimit != null)
                {
                    int cur2 = (int)_fParticleLimit.GetValue(_gsGraphics);
                    if (cur2 != _particleLimitSet)
                    {
                        _fParticleLimit.SetValue(_gsGraphics, _particleLimitSet);
                        changed = true;
                    }
                }

                if (changed)
                {
                    _gsApplied++;
                    Diag(string.Format("图形设置 | 已应用 光源上限={0} 粒子上限={1}（第 {2} 次）",
                        _visibleLightLimitSet, _particleLimitSet, _gsApplied));
                }
            }
            catch { }
        }

        /// <summary>
        /// 记录一帧的时间（环形缓冲）。每帧都调，成本极低。
        /// 放在 GameMainUpdatePostfix 的 diag 判断之前 —— 自适应质量不依赖诊断开关。
        /// </summary>
        private static void AdaptiveQualityTick(float frameMs)
        {
            if (_adaptiveQuality == 0) return;

            if (_aqFrameMs == null) _aqFrameMs = new float[120];   // 2 秒窗口 @60fps

            _aqFrameMs[_aqIdx] = frameMs;
            _aqIdx++;
            if (_aqIdx >= _aqFrameMs.Length) _aqIdx = 0;
            if (_aqCount < _aqFrameMs.Length) _aqCount++;
        }

        /// <summary>
        /// 每 2 秒评估一次，决定升档还是降档。
        /// </summary>
        private static void AdaptiveQualityAdjust(float now)
        {
            if (_adaptiveQuality == 0) return;
            if (_aqFrameMs == null || _aqCount < 60) return;
            if (now - _aqLastAdjust < 2f) return;
            _aqLastAdjust = now;

            if (!_gsResolved) ResolveGraphicsSettings();
            if (_gsGraphics == null) return;
            if (_fVisibleLightLimit == null || _fParticleLimit == null) return;

            try
            {
                // 抓基线：第一次运行时记住游戏原生的值
                if (!_aqBaseCaptured)
                {
                    _aqBaseLight = (int)_fVisibleLightLimit.GetValue(_gsGraphics);
                    _aqBaseParticle = (int)_fParticleLimit.GetValue(_gsGraphics);
                    _aqCurLight = _aqBaseLight;
                    _aqCurParticle = _aqBaseParticle;
                    _aqBaseCaptured = true;
                    Diag(string.Format("自适应质量 | 基线 光源={0} 粒子={1}", _aqBaseLight, _aqBaseParticle));
                }

                // 算窗口内平均帧时间
                float sum = 0f;
                for (int i = 0; i < _aqCount; i++) sum += _aqFrameMs[i];
                float avg = sum / _aqCount;
                _aqLastAvgMs = avg;

                // 22ms ≈ 45 FPS 以下算卡；15ms ≈ 66 FPS 以上算流畅
                const float DownThreshold = 22f;
                const float UpThreshold = 15f;
                const float Hysteresis = 3f;   // 死区，避免来回抖

                if (avg > DownThreshold)
                {
                    int newLight = Math.Max(32, _aqCurLight - 16);
                    int newPart = Math.Max(200, _aqCurParticle - 100);
                    if (newLight != _aqCurLight || newPart != _aqCurParticle)
                    {
                        _aqCurLight = newLight;
                        _aqCurParticle = newPart;
                        _fVisibleLightLimit.SetValue(_gsGraphics, _aqCurLight);
                        _fParticleLimit.SetValue(_gsGraphics, _aqCurParticle);
                        _aqDownCount++;
                        Diag(string.Format("自适应质量 | 降档 avg={0:F1}ms → 光源={1} 粒子={2}（累计降 {3} 次）",
                            avg, _aqCurLight, _aqCurParticle, _aqDownCount));
                    }
                }
                else if (avg < UpThreshold - Hysteresis)
                {
                    int newLight = Math.Min(_aqBaseLight, _aqCurLight + 8);
                    int newPart = Math.Min(_aqBaseParticle, _aqCurParticle + 50);
                    if (newLight != _aqCurLight || newPart != _aqCurParticle)
                    {
                        _aqCurLight = newLight;
                        _aqCurParticle = newPart;
                        _fVisibleLightLimit.SetValue(_gsGraphics, _aqCurLight);
                        _fParticleLimit.SetValue(_gsGraphics, _aqCurParticle);
                        _aqUpCount++;
                        Diag(string.Format("自适应质量 | 升档 avg={0:F1}ms → 光源={1} 粒子={2}（累计升 {3} 次）",
                            avg, _aqCurLight, _aqCurParticle, _aqUpCount));
                    }
                }
                else
                {
                    _aqHoldCount++;
                }
            }
            catch { }
        }

        /// <summary>
        /// 增量处理光源渲染开关。
        ///
        /// 用 _lightDoneById 标记，每个物品只处理一次 ——
        /// 这样每帧扫全部物品也不会重复调 GetComponent。
        /// 新生成的物品（潜艇刷新、玩家掉落）会在下一帧被处理到。
        /// </summary>
        private static void SweepLights()
        {
            if (!_itemArraysReady || _lightDoneById == null) return;

            bool wantOff = (_lightShadowOff != 0 || _lightBehindOff != 0);

            // 开关被关掉时，需要把所有改过的灯还原回去。
            //
            // 之前的版本没有这段：设了 CastShadows=false 之后，
            // _lightDoneById 标记就永远为 true，这条路径再也走不到，
            // 用户把开关取消勾选，面板显示关了、实际还是关阴影状态，
            // 画面一直很亮 —— 就是这个原因。
            if (!wantOff)
            {
                if (_lightRevertPending == 0) return;
                _lightRevertPending = 0;
                RevertAllLights();

                // 还原完也要清标记 —— 下次重新勾选时才能重新处理一遍。
                try
                {
                    if (_lightDoneById != null)
                        for (int i = 0; i < ItemIdSlots; i++) _lightDoneById[i] = false;
                }
                catch { }

                Diag("光源优化 | 开关已关闭，已还原并清空处理标记");
                return;
            }

            // 不再是固定的 300 帧（约 6 秒）周期扫描 —— 那个周期和实测的
            // 500ms 大卡间隔完全吻合（日志里 02:53:27/33/39/45/51/57 每 6 秒一次）。
            //
            // 扫描一次要遍历 7000+ 个物品、每个调 GetComponent<LightComponent>()，
            // 还要在循环体内进出 try-catch，成本远超预期。
            //
            // 改成：
            //   · 开关刚变化时立刻扫一次（_lightSweepForce）
            //   · 之后每 1800 帧（约 30~40 秒）兜底扫一次，
            //     只为处理「扫描开始之后才被创建的物品」
            //   · 兜底扫描分批：每次只处理 800 个物品，避免单帧爆掉
            if (_lightSweepForce != 0)
            {
                _lightSweepForce = 0;
                _lightSweepTick = 0;
                _lightScanStart = 0;

                // 必须清空「已处理」标记，否则重新勾选开关时所有灯都被跳过。
                // 场景：勾选 → 扫一遍 → 取消勾选（还原）→ 再次勾选，
                // 此时 _lightDoneById 全是 true，一个都不处理，等于开关失灵。
                try
                {
                    if (_lightDoneById != null)
                        for (int i = 0; i < ItemIdSlots; i++) _lightDoneById[i] = false;
                }
                catch { }
            }
            else
            {
                _lightSweepTick++;
                if (_lightSweepTick < 1800) return;
                _lightSweepTick = 0;
                _lightScanStart = 0;
            }

            try
            {
                var list = Item.ItemList;
                if (list == null) return;

                // 分批：每次最多处理 800 个物品，处理完把 _lightScanStart
                // 往后推，下一次（30 秒后）接着往后扫。
                // 一批 800 个的成本大约 0.2~0.5ms，不会造成可见卡顿。
                const int BatchSize = 800;
                int start = _lightScanStart;
                if (start < 0 || start >= list.Count) start = 0;

                int end = Math.Min(start + BatchSize, list.Count);

                int changed = 0;
                for (int i = start; i < end; i++)
                {
                    var it = list[i];
                    if (it == null || it.Removed) continue;

                    int iid = it.ID;
                    if (iid < 0 || iid >= ItemIdSlots) continue;
                    if (_lightDoneById[iid]) continue;      // 处理过了

                    _lightDoneById[iid] = true;

                    try
                    {
                        var lc = it.GetComponent<Barotrauma.Items.Components.LightComponent>();
                        if (lc == null) continue;

                        bool didChange = false;

                        if (_lightShadowOff != 0 && lc.CastShadows)
                        {
                            _lightOrigShadowById[iid] = 1;   // 记下原本是 true
                            lc.CastShadows = false;
                            didChange = true;
                        }
                        if (_lightBehindOff != 0 && lc.DrawBehindSubs)
                        {
                            _lightOrigBehindById[iid] = 1;
                            lc.DrawBehindSubs = false;
                            didChange = true;
                        }

                        if (didChange) changed++;
                    }
                    catch { }
                }

                _lightScanStart = (end >= list.Count) ? 0 : end;

                if (changed > 0)
                {
                    _lightRevertPending = 1;   // 有改动 → 关开关时要做还原
                    Diag(string.Format("光源优化 | 本次改动 {0} 个 LightComponent（扫描 {1}~{2}/{3}）",
                        changed, start, end, list.Count));
                }
            }
            catch { }
        }

        /// <summary>
        /// 把所有被我们改过的 LightComponent 还原成原始值。
        /// 只还原 _lightOrigShadowById / _lightOrigBehindById 标记为 1 的那些。
        /// </summary>
        private static void RevertAllLights()
        {
            try
            {
                var list = Item.ItemList;
                if (list == null) return;

                int restored = 0;
                for (int i = 0; i < list.Count; i++)
                {
                    var it = list[i];
                    if (it == null || it.Removed) continue;

                    int iid = it.ID;
                    if (iid < 0 || iid >= ItemIdSlots) continue;

                    bool needShadow = _lightOrigShadowById[iid] == 1;
                    bool needBehind = _lightOrigBehindById[iid] == 1;
                    if (!needShadow && !needBehind) continue;

                    try
                    {
                        var lc = it.GetComponent<Barotrauma.Items.Components.LightComponent>();
                        if (lc == null) continue;

                        if (needShadow) { lc.CastShadows = true; _lightOrigShadowById[iid] = 0; restored++; }
                        if (needBehind) { lc.DrawBehindSubs = true; _lightOrigBehindById[iid] = 0; restored++; }
                    }
                    catch { }
                }

                Diag("光源优化 | 已还原 " + restored + " 项");
            }
            catch { }
        }

        /// <summary>
        /// MeleeWeapon 组件到底是不是「真武器」。
        ///
        /// Barotrauma 用 MeleeWeapon 实现两种完全不同的东西：
        ///   1) 真近战武器 —— 有 damage / stun / affliction
        ///   2) 「对目标执行动作」—— 绷带、药片、抗生素、注射器
        ///      它们挂 MeleeWeapon 只是为了复用「攻击动作」的判定流程，
        ///      Attack 里的伤害字段全是 0，实际效果在 StatusEffect 里。
        ///
        /// 只有第 1 类需要每帧更新（推进攻击冷却、命中判定）。
        /// 第 2 类是被动消耗品，在柜子里挂 30 秒都不会变。
        ///
        /// 成本：几次属性读取，结果被 _itemCriticalById 缓存，每个物品算一次。
        /// </summary>
        // MeleeWeapon 在 Barotrauma 里是 internal class，不能直接引用类型。
        // 但它的基类 Holdable 和返回值 Attack 都是 public，
        // 所以用反射拿到 Attack 对象后强转成 Barotrauma.Attack 即可。
        // PropertyInfo 缓存一次，之后每次调用只有一次 GetValue（约 20ns）。
        private static System.Reflection.PropertyInfo _mwAttackProp;
        private static System.Type _mwCachedType;

        private static bool HasRealWeaponDamage(object comp)
        {
            try
            {
                var type = comp.GetType();
                if (type == null || type.Name != "MeleeWeapon") return true;  // 类型不对，保守保护

                if (_mwAttackProp == null || _mwCachedType != type)
                {
                    _mwCachedType = type;
                    _mwAttackProp = type.GetProperty("Attack",
                        System.Reflection.BindingFlags.Public |
                        System.Reflection.BindingFlags.Instance);
                    if (_mwAttackProp == null) return true;
                }

                var atk = _mwAttackProp.GetValue(comp) as Barotrauma.Attack;
                if (atk == null) return false;   // 没有 Attack 定义，不是武器

                if (atk.DamageRange > 0f) return true;
                if (atk.Stun > 0f) return true;
                if (atk.StructureDamage > 0f) return true;
                if (atk.ItemDamage > 0f) return true;
                if (atk.LevelWallDamage > 0f) return true;

                // 只造成 affliction 的武器（毒、腐蚀之类）
                var affs = atk.Afflictions;
                if (affs != null && affs.Count > 0) return true;

                return false;
            }
            catch { return true; }
        }

        // ---------- 短命碰撞体识别 ----------
        //
        // 有些 mod 用「生成一个临时物品 → 0.02 秒后 OnSpawn Remove」的方式
        // 做碰撞检测或伤害判定。最典型的是浊心斯卡蒂的 Skadi_Claymore：
        //
        //     <StatusEffect type="OnActive">
        //       <Conditional Hitting="eq true" />
        //       <SpawnItem identifier="colliderTides" />
        //     </StatusEffect>
        //
        //     <Item identifier="colliderTides">
        //       <StatusEffect type="OnSpawn" delay="0.02"><Remove /></StatusEffect>
        //
        // 战斗中每帧生成一个、0.02 秒后销毁，实测峰值 213 个/秒。
        // 每次都是完整的 new Item() + 物理体 + 组件 + 加入 ItemList，
        // GC 因此每秒跑 48 次 Gen0、3 次 Gen1，30 秒内停顿 1733ms。
        //
        // 这些物品的 Update 完全没意义 —— 它们只需要 Body 参与物理检测，
        // 0.02 秒后就没了。跳过它们的 Update 能省下大量开销。
        private static readonly System.Collections.Generic.HashSet<string> _ephemeralColliders
            = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // ---------- 通用「高周转物品」自动识别 ----------
        //
        // 硬编码 collider 关键词只能覆盖斯卡蒂那一个 mod。
        // 别的 mod 可能用 fx_temp / hitbox_proxy / proxy_hit 之类的命名，
        // 靠关键词永远漏。
        //
        // 换一个不依赖名字的判据：周转率 = 30 秒内的生成次数 ÷ 当前存活数。
        //
        //   普通物品    生成 100 次，存活 80 个  → 1.25    正常
        //   短命碰撞体  生成 6400 次，存活 3 个  → 2133    自动识别
        //
        // 只要周转率 > 20 且生成数 > 50，就认定是「出生即销毁」的临时物体，
        // 自动加进 _ephemeralColliders，跳过它们的 Update。
        //
        // 每 30 秒重新统计一次（和 DumpStats 同周期），窗口滑动，
        // 物品不再刷屏后会自动从名单里移出去。
        private static bool[] _firstSeenById;
        private static long _ephemeralAutoMarked;

        // ---------- 高周转物品识别：数量波动法 ----------
        //
        // 试过三种办法都失败：
        //   ① ID 计数        —— Barotrauma 的物品 ID 会复用
        //                       （生成 → 0.02 秒销毁 → 下一个物品拿同一 ID）
        //   ② 构造函数 patch —— Harmony 对 .ctor 报 IL Compile Error
        //   ③ 「从 0 变非 0」采样 —— colliderTides 生命周期 0.02 秒，
        //                       比 0.5 秒的采样间隔还短，永远采不到
        //
        // 最终用「数量波动量」判断：每 0.5 秒采样一次每个 prefab 的存活数，
        // 累计 |本次 - 上次|。生成销毁越频繁，累计波动越大。
        //
        //   普通物品    30 秒波动 ~20，平均存活 ~50  → 比值 0.4
        //   短命碰撞体  30 秒波动 ~2000，平均存活 ~3 → 比值 667
        //
        // 比值 >= 20 就是高周转，加进 _ephemeralColliders 跳过 Update。
        private static readonly System.Collections.Generic.Dictionary<string, int> _prefabPrevAlive
            = new System.Collections.Generic.Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private static readonly System.Collections.Generic.Dictionary<string, int> _prefabAliveNow
            = new System.Collections.Generic.Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private static readonly System.Collections.Generic.Dictionary<string, long> _prefabChurn
            = new System.Collections.Generic.Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        private static readonly System.Collections.Generic.Dictionary<string, long> _prefabAliveSum
            = new System.Collections.Generic.Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        private static readonly System.Collections.Generic.Dictionary<string, int> _prefabSamples
            = new System.Collections.Generic.Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private static float _prefabSampleAt;

        // ---------- 关卡加载后的主动 GC ----------
        //
        // 日志显示运行中的 Update 已经很好（1.6~26ms），但帧时还是 88~174ms。
        // 归因覆盖只有 5~15%，剩下 85~95% 全是 GC 停顿。
        //
        //     GC: Gen0 每秒 55~80 次，Gen1 每秒 5~10 次，堆 2.2GB
        //
        // 关卡加载会一次性产生大量垃圾（prefab、纹理引用、临时对象），
        // 这些垃圾会活到 Gen1/Gen2，让它们在游戏中的每次扫描都要处理。
        //
        // 所以在加载完成、物品数稳定之后主动做一次 Full GC，
        // 把堆压到最小。之后游戏中的 Gen1/Gen2 只要扫很小的堆，
        // 停顿自然就短了。
        //
        // 用 blocking:false + compacting:true，在后台线程做，不卡画面。
        private static float _levelLoadedAt;
        private static bool _initialGcFired;
		private static int _initialGcFrames;

        /// <summary>
        /// 关卡加载完成后触发一次主动 Full GC。
        ///
        /// 触发条件：物品数超过 500（说明关卡真的加载了）之后再等 20 秒，
        /// 让 mod 的初始化、潜艇生成、纹理加载都跑完，然后清一次。
        ///
        /// 只在每个游戏进程里做一次 —— 反复做反而会拖慢。
        /// </summary>
        private static void TryInitialGc(float now)
        {
            if (_initialGcFired) return;

            int cnt = 0;
            try { cnt = Item.ItemList.Count; } catch { }

            // 等关卡真正加载（物品数上来）
            if (cnt < 500) { _initialGcFrames = 0; return; }

            if (_levelLoadedAt <= 0f)
            {
                _levelLoadedAt = now;
                return;
            }

            if (now - _levelLoadedAt < 20f) return;

            _initialGcFired = true;
            try
            {
                long before = GC.GetTotalMemory(false);

                // 【不要用 compacting: true】
                // 实测在 3.8GB 的堆上做压缩，要移动海量对象，
                // 触发瞬间产生了 143.8ms 和 500.0ms 两次大卡顿。
                // 去掉压缩后只做标记-清除，虽然堆会有碎片，但不会卡。
                //
                // blocking: false 让它在后台线程做，主线程继续跑。
                // 注意：GetTotalMemory 在 GC 完成前读的是旧值，
                // 所以这里的 before/after 只作参考，真实效果要看后续的 GC停顿行。
                GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: false);

                long after = GC.GetTotalMemory(false);
                Diag(string.Format("主动GC | 已请求后台回收（不压缩）| 请求前托管堆 {0:F0}MB | 请求后读数 {1:F0}MB（后台完成后才会真正下降）",
                    before / 1048576.0, after / 1048576.0));
            }
            catch (Exception e)
            {
                Diag("主动GC | 失败: " + e.Message);
            }
        }

        /// <summary>
        /// 每 0.5 秒采样一次每个 prefab 的存活数，累计波动量和存活总和。
        /// 遍历一次 Item.ItemList（7000+ 个）约 0.3ms，每 0.5 秒一次可忽略。
        /// </summary>
        private static void SamplePrefabChurn(float now)
        {
            if (now - _prefabSampleAt < 0.5f) return;
            _prefabSampleAt = now;

            try
            {
                var list = Item.ItemList;
                if (list == null) return;

                _prefabAliveNow.Clear();
                for (int i = 0; i < list.Count; i++)
                {
                    var it = list[i];
                    if (it == null || it.Removed) continue;
                    try
                    {
                        var pf = it.Prefab;
                        if (pf == null || pf.Identifier == null) continue;
                        string k = pf.Identifier.Value;
                        if (string.IsNullOrEmpty(k)) continue;
                        int c;
                        _prefabAliveNow.TryGetValue(k, out c);
                        _prefabAliveNow[k] = c + 1;
                    }
                    catch { }
                }

                foreach (var kv in _prefabAliveNow)
                {
                    string k = kv.Key;
                    int nowCnt = kv.Value;

                    int prev;
                    _prefabPrevAlive.TryGetValue(k, out prev);
                    if (prev == 0) prev = nowCnt;   // 首次采样不算波动

                    long churn;
                    _prefabChurn.TryGetValue(k, out churn);
                    _prefabChurn[k] = churn + Math.Abs(nowCnt - prev);

                    long sum;
                    _prefabAliveSum.TryGetValue(k, out sum);
                    _prefabAliveSum[k] = sum + nowCnt;

                    int samples;
                    _prefabSamples.TryGetValue(k, out samples);
                    _prefabSamples[k] = samples + 1;
                }

                // 上一轮有、这一轮全没了的，整批销毁也算一次波动
                foreach (var kv in _prefabPrevAlive)
                {
                    if (kv.Value > 0 && !_prefabAliveNow.ContainsKey(kv.Key))
                    {
                        long churn;
                        _prefabChurn.TryGetValue(kv.Key, out churn);
                        _prefabChurn[kv.Key] = churn + kv.Value;
                    }
                }

                _prefabPrevAlive.Clear();
                foreach (var kv in _prefabAliveNow) _prefabPrevAlive[kv.Key] = kv.Value;
            }
            catch { }
        }

        /// <summary>
        /// 每 30 秒结算一次：算每个 prefab 的「波动量 ÷ 平均存活」比值，
        /// 比值高的标记为高周转物品，并跳过它们的 Update。窗口滑动。
        /// </summary>
        private static void DetectHighTurnoverPrefabs()
        {
            try
            {
                if (_prefabChurn.Count == 0) return;

                var sb = new System.Text.StringBuilder();
                int newlyMarked = 0;

                foreach (var kv in _prefabChurn)
                {
                    string k = kv.Key;
                    long churn = kv.Value;

                    int samples;
                    _prefabSamples.TryGetValue(k, out samples);
                    if (samples < 10) continue;   // 采样太少，数据不可靠

                    long sum;
                    _prefabAliveSum.TryGetValue(k, out sum);
                    double avgAlive = sum / (double)samples;
                    if (avgAlive < 1.0) avgAlive = 1.0;

                    double ratio = churn / avgAlive;

                    if (ratio >= 20.0 && churn >= 50)
                    {
                        if (_ephemeralColliders.Add(k))
                        {
                            newlyMarked++;
                            _ephemeralAutoMarked++;
                        }
                        if (sb.Length < 600)
                        {
                            if (sb.Length > 0) sb.Append(", ");
                            sb.Append(k)
                              .Append(":波动").Append(churn)
                              .Append("/均存").Append(avgAlive.ToString("F1"))
                              .Append("/x").Append(ratio.ToString("F0"));
                        }
                    }
                    else
                    {
                        _ephemeralColliders.Remove(k);   // 不刷屏了，恢复 Update
                    }
                }

                if (newlyMarked > 0)
                {
                    Diag("高周转物品 | 新增标记 " + newlyMarked + " 个（累计 " + _ephemeralAutoMarked + "）| " + sb.ToString());
                }
                else if (sb.Length > 0)
                {
                    Diag("高周转物品 | 本周期 " + sb.ToString());
                }

                // 窗口滑动：清零重新统计
                _prefabChurn.Clear();
                _prefabAliveSum.Clear();
                _prefabSamples.Clear();
            }
            catch { }
        }

        /// <summary>
        /// 判断是不是「出生即销毁的临时碰撞体」。
        /// 依据：identifier 里带 collider / 以 collider 结尾，且不是长命护盾之类的。
        /// 判定结果按 prefab 缓存 —— 同一个 prefab 只判一次。
        /// </summary>
        private static bool IsEphemeralCollider(Item item)
        {
            try
            {
                var prefab = item.Prefab;
                if (prefab == null || prefab.Identifier == null) return false;

                string idv = prefab.Identifier.Value;
                if (string.IsNullOrEmpty(idv)) return false;

                // 白名单：明确需要保留 Update 的（长命护盾/屏障）
                if (idv.IndexOf("shield", StringComparison.OrdinalIgnoreCase) >= 0) return false;
                if (idv.IndexOf("barrier", StringComparison.OrdinalIgnoreCase) >= 0) return false;

                if (_ephemeralColliders.Contains(idv)) return true;

                // 含 collider 的短命物体
                if (idv.IndexOf("collider", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    _ephemeralColliders.Add(idv);
                    return true;
                }

                return false;
            }
            catch { return false; }
        }

        /// <summary>
        /// 这个物品是不是正被某个角色拿在手上或穿在身上。
        ///
        /// 判断依据：ParentInventory 的 Owner 是不是 Character。
        /// 这比「有 Holdable 组件」精确得多 —— 后者对潜艇上几百根电线都成立。
        ///
        /// 成本：一次属性访问 + 一次类型判断，约 20ns，
        /// 而且结果被 _itemCriticalById 缓存，每个物品只算一次。
        /// </summary>
        private static bool IsHeldByCharacter(Item item)
        {
            try
            {
                var inv = item.ParentInventory;
                if (inv == null) return false;

                // CharacterInventory 的 Owner 是 Character
                var ci = inv as Barotrauma.CharacterInventory;
                if (ci != null && ci.Owner is Character) return true;

                // 兜底：有些容器属于角色但在别的 Inventory 类型里
                var owner = inv.Owner;
                if (owner is Character) return true;

                return false;
            }
            catch { return false; }
        }

        private static bool ComputeCriticalItem(Item item)
        {
            try
            {
                ProfilePrefab(item);
                // ① 组件判定（最准）：可手持 / 武器 / 推进器 一律不分散。
                //    模组物品命名五花八门（scp_ak74m / scp_g3 / scp_m590…），
                //    靠关键词匹配必然漏，只能看它挂了什么组件。
                if (item.Components != null)
                {
                    for (int i = 0; i < item.Components.Count; i++)
                    {
                        var comp = item.Components[i];
                        if (comp == null) continue;
                        string cn = comp.GetType().Name;

                        // 可手持（武器、手电、工具、鱼叉…）
                        //
                        // 注意：Holdable 组件只表示「这个物品能被拿起来」，
                        // 不代表它现在正被拿着。潜艇上几百根电线、几十个氧气瓶、
                        // 一堆弹药和药品全都有 Holdable，如果一律保护，
                        // 关键设备数量会到 4000 以上，itemSpread 形同虚设
                        // （实测：bluewire=459, redwire=121, antibleeding1=320…）。
                        //
                        // 只有「真的在某个角色身上/手上」的才需要每帧更新 ——
                        // 那些要跟随手部位置、要推进开火冷却、要实时响应用键。
                        // 在柜子里、在地上的可手持物品，慢几帧完全看不出来。
                        if (comp is Barotrauma.Items.Components.Holdable)
                        {
                            if (IsHeldByCharacter(item)) return true;
                            // 不是手持状态 → 继续检查其它组件（可能还有 Weapon/Turret 等）
                        }

                        // 名字里带 Weapon 的（含 internal 的 MeleeWeapon / AbilityRangedWeapon）
                        //
                        // 但 MeleeWeapon 在 Barotrauma 里被大量复用于「对目标执行动作」：
                        // 绷带、药片、抗生素、注射器全都挂 MeleeWeapon 组件，
                        // 只是把 damage 留空、靠 StatusEffect 里的 ReduceAffliction 生效。
                        //
                        // 实测潜艇上光药品就有 773 个（antibleeding1=331, antibleeding3=132,
                        // antidama1=108, antidama2=101, antibiotics=101），
                        // 全被这一行判成关键设备，每帧跑 Update。
                        //
                        // 真武器一定有伤害 / 击晕 / 结构伤害 / affliction，
                        // 药品这些全是 0。所以 MeleeWeapon 要额外验一下。
                        if (cn.EndsWith("Weapon", StringComparison.Ordinal))
                        {
                            if (cn == "MeleeWeapon")
                            {
                                if (HasRealWeaponDamage(comp)) return true;
                                // 不是真武器（药品/工具借用组件）→ 继续检查其它组件
                            }
                            else
                            {
                                return true;
                            }
                        }

                        // 推进器（手持推进器也靠每帧更新）
                        if (cn == "Propulsion") return true;
                        // 注意：ItemContainer 故意不在这里。
                        //
                        // 之前的版本把它当关键设备保护，结果潜艇上每一个柜子、
                        // 箱子、储物桶都被保护 —— 实测 3358 个物品被判定为关键
                        // 设备、只有 506 个真正被分桶，itemSpread=4 形同虚设。
                        //
                        // 而且 ItemContainer.Update（IL=322）里调了 3 次
                        // Int32.ToString 给 SendSignal 用，3358 个容器 × 60 FPS
                        // × 3 个字符串 = 每秒 60 万个字符串分配，这是 GC 压力的
                        // 主要来源（实测累计分配 641 GB、托管堆 7.8 GB）。
                        //
                        // 容器本身不需要每帧更新，SendSignal 延迟 3 帧（50ms）
                        // 对信号逻辑基本无感。所以放它进来接受分桶节流。
                        if (cn == "Turret" || cn == "Engine"
                            || cn == "Pump" || cn == "MotionSensor" || cn == "Sonar"
                            || cn == "Reactor" || cn == "Steering") return true;

                        // 切割器 / 焊枪：喷火粒子挂在 RepairTool 里
                        //     <RepairTool>
                        //       <ParticleEmitter particle="plasma" particlespersecond="50" />
                        //       <LightComponent LightColor="204,178,255,100" Flicker="0.5" />
                        //     </RepairTool>
                        // 原版等离子切割器靠 Holdable 侥幸被保护了，
                        // 但 mod 变体可能去掉 Holdable（做成固定工具、炮塔挂件），
                        // 那样喷火就会因为节流而闪烁甚至消失。
                        if (cn == "RepairTool") return true;

                        // 光源：Flicker 是每帧算的，节流会让灯光闪得不对劲
                        if (cn == "LightComponent") return true;

                        // 投掷物 / 引信：手雷、炸药、陷阱的计时全在这里推进，
                        // 降频会导致引信慢 N 倍（丢出去不炸）
                        if (cn == "Throwable") return true;
                        if (comp is Barotrauma.Items.Components.TriggerComponent) return true;
                    }
                }

                // ② 关键词兜底：关键设备 + 弹药
                if (item.Prefab != null)
                {
                    string id = item.Prefab.Identifier.ToString();
                    if (!string.IsNullOrEmpty(id))
                    {
                        for (int i = 0; i < _neverThrottleOwners.Length; i++)
                        {
                            if (id.IndexOf(_neverThrottleOwners[i], StringComparison.OrdinalIgnoreCase) >= 0)
                                return true;
                        }
                        for (int i = 0; i < _itemSpreadWhitelist.Length; i++)
                        {
                            if (id.IndexOf(_itemSpreadWhitelist[i], StringComparison.OrdinalIgnoreCase) >= 0)
                                return true;
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        private static bool ItemUpdatePrefix(Item __instance, ref float deltaTime)
        {
            if (__instance == null) return true;

            // 既不开 itemSpread 也不开 diag → 什么都不用做，直接放行。
            // 没有这条时，每个物品每帧都要过 EnsureItemArrays + 数组索引。
            if (_itemSpread <= 1 && _diagLevel < 1) return true;

            EnsureItemArrays();

            ushort id = (ushort)__instance.ID;

            // 物品清册：只在诊断开启时记（与 itemSpread 无关）
            if (_diagLevel >= 1 && _profiledById != null && !_profiledById[id])
            {
                _profiledById[id] = true;
                ProfilePrefab(__instance);
            }

            // 容器内外分布（只观测）
            if (_diagLevel >= 1)
            {
                try
                {
                    if (__instance.ParentInventory != null) _itemInContainer++;
                    else _itemOnGround++;
                    if (id > _itemContainerMaxId) _itemContainerMaxId = id;
                }
                catch { }
            }

            // 堆叠同步统计（只观测）
            if (_diagLevel >= 1)
            {
                EnsureStackProbe();
                if (_stackProbeReady)
                {
                    try
                    {
                        if (_fIsDroppedStackOwner(__instance))
                        {
                            var stack = _fDroppedStack(__instance);
                            if (stack != null)
                            {
                                int n = stack.Count - 1;   // 排除 owner 自己
                                if (n > 0)
                                {
                                    _stackOwnerUpdates++;
                                    _stackMemberIters += n;
                                    if (n > _stackMaxSize) _stackMaxSize = n;
                                }
                            }
                        }
                    }
                    catch { }
                }
            }


            // 临时碰撞体：直接跳过 Update。
            // 它们 0.02 秒后就被 OnSpawn 的 Remove 干掉了，Update 纯属浪费。
            // 而且这类物品会被大量生成（实测 213 个/秒），跳过收益很大。
            if (IsEphemeralCollider(__instance)) return false;

            if (_itemSpread <= 1) return true;          // 未启用

            // 累积模式：跳过时把时间记下来，轮到时一次性补齐（逻辑连续，总量不变）
            // 不累积模式：直接传原始 deltaTime（工作量真降到 1/N，但物品状态更新慢 N 倍）
            if (_itemSpreadAccum != 0) _itemAccumById[id] += deltaTime;

            // 关键设备：缓存判定结果（-1 未判定 / 0 普通 / 1 关键）
            sbyte crit = _itemCriticalById[id];
            if (crit < 0)
            {
                crit = (sbyte)(ComputeCriticalItem(__instance) ? 1 : 0);
                _itemCriticalById[id] = crit;
            }
            if (crit == 1) return true;

            // 分桶：存 bucket+1，0 表示尚未计算
            byte stored = _itemBucketById[id];
            int bucket;
            if (stored == 0)
            {
                bucket = ItemBucketOf(__instance, _itemSpread);
                _itemBucketById[id] = (byte)(bucket + 1);
            }
            else
            {
                bucket = stored - 1;
            }

            if (bucket != CurrentItemSlot(_itemSpread))
            {
                // 诊断：记录被跳过的物品 ID
                // 只在 diag 开启时记 —— 原来是无条件记，
                // Identifier.ToString() 每次分配一个字符串，
                // 每秒几万次跳过就是每秒几 MB 垃圾。
                if (_diagLevel >= 1)
                {
                    try
                    {
                        string pid = __instance.Prefab != null
                            ? __instance.Prefab.Identifier.Value : "?";
                        long c;
                        _skipStats.TryGetValue(pid, out c);
                        _skipStats[pid] = c + 1;
                    }
                    catch { }
                }
                return false;                            // 本帧不轮到它
            }

            // 轮到它了
            if (_itemSpreadAccum != 0)
            {
                // 累积模式：把欠的时间一次性交给原方法
                deltaTime = _itemAccumById[id];
                _itemAccumById[id] = 0f;
            }
            // 不累积模式：deltaTime 保持原值，物品只做 1/N 的活
            return true;
        }

        // ---------- 异常帧 + GC 诊断 ----------
        // 挂在 GameMain.Update（每帧必调，非 public 但 Harmony 能拿到）。
        // 判定规则（来自朋友的实战配置）：
        //   维护最近 90 帧耗时的滑动窗口中位数作为基线，
        //   某帧 ≥45ms 且 ≥基线×2.8 时判定为卡顿，0.4 秒冷却防重复。
        // 记录内容：帧时、中位数、倍数、GC 三代增量、托管堆、累计分配。
        private const int FrameWindow = 90;
        private const float DropThresholdMs = 45f;
        private const float DropRatio = 2.8f;
        private const float DropCooldown = 0.4f;

        // 本帧各系统耗时归因（tick 单位，最后统一换毫秒）
        private static long _removedCharGuard;        // 拦截「访问已移除角色」的次数
        private static long _tProj, _nProj;           // GameSession.UpdateProjSpecific
        private static long _tMission, _nMission;     // Mission.Update
        private static long _tGameMode, _nGameMode;   // GameMode.Update
        private static long _tEventMgr, _nEventMgr;   // EventManager.Update
        private static long _tSession, _nSession;     // GameSession.Update
        private static long _tLua, _nLua;         // LuaCs 的 Lua 事件调用累计
        private static readonly Dictionary<string, long> _luaByEvent = new Dictionary<string, long>(160);
        private static readonly Dictionary<string, long> _luaCountByEvent = new Dictionary<string, long>(160);
        private static long _tLight, _nLight;     // LightComponent.Update 累计
        private static long _tLightContained, _nLightContained;  // 其中「在容器里」的部分
        private static long _frameStartTicks;

        // ---------- Character.ApplyStatusEffects 帧节流 ----------
        // 原版每帧对每个角色调 3 次，内部会 get_AllItemsMod + get_AllPropertyObjects
        // 遍历背包所有物品的所有组件（387 IL）。
        // 状态效果（护甲抗性、速度加成、免疫）不需要每帧重算，降到 1/N 帧体感无差。
        //
        // 关键：跳过的 deltaTime 必须累积，下次执行时补进去。
        // 否则纯 deltaTime 累加型效果（回血、中毒）会被少算。
        private static int _applyThrottle = 3;          // 0 或 1 = 关闭；3 = 每 3 帧一次

        // ---------- StatusEffect.UpdateAll 帧节流 ----------
        //
        // 实测 U:StatusEffects 在满场景下 4.47ms（仅次于 Items 8.26ms）。
        // 它遍历 StatusEffect.DurationList —— 所有正在生效的持续状态效果。
        //
        // 和 Item.Update 不同，这里的开销主要不是「按 deltaTime 做的积分」，
        // 而是遍历列表 + 条件判断 + Any() 委托调用，这部分是固定的每帧成本。
        // 所以帧节流在这里能真正省下时间（Item 那边省不了是这个原因）。
        //
        // 用累积模式保证逻辑等价：跳过时把 deltaTime 攒着，轮到时一次性补上。
        private static int _seInterval = 0;             // 0/1 = 关闭；N = 每 N 帧一次

        // ---------- 光源渲染优化 ----------
        //
        // Performance Fix 有同名开关（disableShadowCastingLights / disableDrawBehindSubsLights），
        // 但它那两个开关的 Lua 实现是崩的：
        //     local light = v.GetComponentString("LightComponent")
        //     light.CastShadows = false
        // GetComponentString 返回的是 ItemComponent 基类代理，派生类属性取不到 nil，
        // 赋值就抛 attempt to index a nil value，整个 performancefix.lua 加载失败。
        // 它默认值是 false，所以从来没人踩到这个坑。
        //
        // 我们用 C# 直接操作：LightComponent 是 public 类，
        // CastShadows / DrawBehindSubs 都是 public 属性，可以直接写。
        //
        // 注意：这两个只影响渲染层（阴影贴图、从外围看内部灯光），
        // 不改变 LightComponent.Flicker，所以 SAFS 夜视下的灯光闪烁行为不受影响。
        private static int _lightShadowOff = 0;   // 1 = 关闭阴影投射
        private static int _lightBehindOff = 0;   // 1 = 关闭潜艇背光
        private static bool[] _lightDoneById;     // 已处理标记，避免重复扫
        // 记录每个灯被我们改之前的原始值，关掉开关时要还原回去。
        // 0=没动过 / 1=原本是 true（需要还原为 true）
        private static byte[] _lightOrigShadowById;
        private static byte[] _lightOrigBehindById;
        private static int _lightRevertPending;    // >0 表示需要执行一次全量还原
        private static int _lightSweepTick;       // 扫描节流计数（不要每帧全遍历）
        private static int _lightSweepForce;      // 1 = 开关刚变化，立刻扫一次
        private static int _lightScanStart;       // 分批扫描的游标

        // ---------- 图形设置运行时调整 ----------
        //
        // GraphicsSettings 是可调的：
        //   VisibleLightLimit  参与光照贴图计算的光源上限（每帧读，改了立刻生效）
        //   ParticleLimit      粒子总数上限（ParticleManager.Update 每帧读）
        //   LightMapScale      光照贴图分辨率倍数（LightManager.CreateRenderTargets
        //                      只在初始化时读 —— 运行时改会让 RenderTarget 尺寸
        //                      不匹配，所以这个必须写进 config_player.xml 重启生效）
        //
        // 0 = 不干预，保持游戏自己的设置。
        private static int _visibleLightLimitSet = 0;
        private static int _particleLimitSet = 0;

        private static object _gsGraphics;        // GraphicsSettings 实例（反射拿到）
        private static System.Reflection.FieldInfo _fVisibleLightLimit;
        private static System.Reflection.FieldInfo _fParticleLimit;
        private static bool _gsResolved;
        private static long _gsApplied;           // 已应用的次数（诊断）

        // ---------- 自适应质量（柔性卡顿处理）----------
        //
        // 卡顿没法彻底消除，但可以「让它变得不突兀」：
        // 监测最近若干帧的平均帧时间，超过阈值就自动下压光照/粒子上限，
        // 流畅回来了再逐步升回去。用户感知到的是「远景变简单了」，
        // 而不是「画面突然卡住 100ms」。
        //
        // 调的是 VisibleLightLimit / ParticleLimit 这两个每帧被引擎读取的值，
        // 所以不需要重建任何 RenderTarget，改完当帧就生效。
        //
        // 0 = 关；1 = 开（默认关，让用户自己选）
        private static int _adaptiveQuality = 0;
        private static float[] _aqFrameMs;        // 环形缓冲，记录最近帧时间
        private static int _aqIdx;
        private static int _aqCount;
        private static float _aqLastAdjust;       // 上次调整的时刻（秒）
        private static int _aqBaseLight;          // 基线：进入自适应前的原始值
        private static int _aqBaseParticle;
        private static int _aqCurLight;           // 当前生效值
        private static int _aqCurParticle;
        private static bool _aqBaseCaptured;
        private static long _aqDownCount, _aqUpCount, _aqHoldCount;
        private static float _aqLastAvgMs;
        private static float _seAccum;
        private static long _seRun, _seSkip;

        /// <summary>
        /// 当前进程是不是权威（决定游戏逻辑的那一方）。
        /// </summary>
        /// <remarks>
        /// Barotrauma 1.15.34.1 的实际结构（Cecil 核对）：
        ///   GameMain.NetworkMember 就是 GameMain.Client（IL=2：ldsfld Client; ret）
        ///   GameClient.IsServer 恒返回 false —— 客户端永远不是服务端
        ///   GameServer 类型在 DedicatedServer.dll，不在 Barotrauma.dll
        ///
        /// 所以判断依据只能是 IsServerOwner（ownerKey 在构造时传入）：
        ///   单人          Client == null                → 本地就是权威
        ///   游戏内开服    Client.IsServerOwner = true   → 自己是 owner，跑服务端逻辑
        ///   加入别人的服  Client.IsServerOwner = false  → 纯客户端
        /// </remarks>
        private static bool IsAuthority()
        {
            try
            {
                if (GameMain.IsSingleplayer) return true;
                var client = GameMain.Client;
                if (client == null) return true;
                return client.IsServerOwner;
            }
            catch { return true; }   // 判断失败保守放行，保持原行为
        }

        /// <summary>身份描述，写进启动日志便于确认节流有没有生效。</summary>
        private static string DescribeRole()
        {
            try
            {
                if (GameMain.IsSingleplayer) return "单人（状态效果节流生效）";
                if (IsAuthority()) return "多人·权威（主机，状态效果节流生效）";
                return "多人·客户端（状态效果节流已跳过）";
            }
            catch { return "身份未知"; }
        }

        // ---------- Character.UpdateProjSpecific 帧节流 ----------
        // 单份环境实测单次 0.52~0.69ms，占 Human 的 Character.Update（1.21ms）的 57%。
        // 内容是纯表现层：UI 音效 / 角色音效 / 宠物心情 / 视线判定 / UpdateHUD。
        //
        // 注意：这里不做 deltaTime 累积。表现层不需要精确 dt，跳过就是单纯省掉。
        // （之前有一版结论说「跳过帧后 dt 翻倍导致单次变贵」是错的 —— 那是双份 patch
        //  下两个实例的 _gameFrame 不同步造成的统计混乱。）
        private static int _projThrottle = 2;
        private static long _gameFrame;                 // 全局帧计数（GameMain.Update 递增）
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Character, ApplyThrottleState>
            _applyState = new System.Runtime.CompilerServices.ConditionalWeakTable<Character, ApplyThrottleState>();

        private sealed class ApplyThrottleState
        {
            public float PendingDt;
            public long LastRunFrame;
        }

        private static long _applyThrottleSkip;         // 诊断：跳过次数
        private static long _applyThrottleRun;          // 诊断：执行次数
        private static long _updateEndTicks;      // 上一次 GameMain.Update 结束的时刻
        private static long _lastUpdateTotalTicks; // 上一次 GameMain.Update 的总耗时
        private static long _lastDrawGapTicks;     // 上一次 Update 结束到本帧 Update 开始（≈ Draw + 空闲）
        private static long _tItem, _tChar, _tApply, _tHull, _tAff;
        private static long _nItem, _nChar, _nApply, _nHull, _nAff;

        // ---------- 按物种统计 Character.Update 耗时 ----------
        // 只在「本帧已烧掉 30ms 以上」时采样（和物品清册同策略）。
        // 目的：区分「某个怪物本体极重」和「某物种数量爆炸」。
        private static readonly Dictionary<Identifier, long> _charTickBySpecies
            = new Dictionary<Identifier, long>(64);
        private static readonly Dictionary<Identifier, long> _charCountBySpecies
            = new Dictionary<Identifier, long>(64);
        private static readonly List<Identifier> _charSpeciesOrder
            = new List<Identifier>(64);

        // ---------- Character.Update 内部区块计时 ----------
        // 用 __originalMethod 拿方法名，一套 Prefix/Postfix 挂多个方法。
        // 注意：有嵌套（Character.Update 包含 AIController.Update），所以各块会重叠，
        // 目的是看「谁最贵」，不是做严格的加法。
        private static readonly Dictionary<string, long> _blkTick = new Dictionary<string, long>(160);
        private static readonly Dictionary<string, long> _blkCount = new Dictionary<string, long>(160);
        private static readonly List<string> _blkOrder = new List<string>(160);

        // 嵌套深度：AICharacter.Update 内部会调 base.Update（Character.Update），
        // 两个 patch 都会触发。只在最外层计时，避免同一角色被算两次。
        [ThreadStatic] private static int _charDepth;
        private static long _tDraw;
        private static long _nDraw;

        // ---------- B：按物品类型（Prefab.Identifier）分组统计 Item.Update 耗时 ----------
        // 只在「上一帧被判为卡顿」时采样，正常帧零开销。
        // 用 Identifier 做 key（struct，不分配），上限 500 条防膨胀。
        private static bool _lastFrameWasDrop;
        private static readonly Dictionary<Identifier, long> _tickByType = new Dictionary<Identifier, long>(256);
        private static readonly Dictionary<Identifier, long> _countByType = new Dictionary<Identifier, long>(256);
        private static readonly List<Identifier> _typeOrder = new List<Identifier>(512);
        // Draw 跑在 Update 之后，所以归因打印时只能拿到「上一帧的 Draw」。
        // 用快照把上一帧的量保存下来，否则永远读到 0（实测 Draw 恒 0.0ms 的原因）。
        private static long _tDrawLast;
        private static long _nDrawLast;

        private static readonly float[] _frameMs = new float[FrameWindow];
        private static int _frameIdx;
        private static bool _frameBufFull;
        private static float _lastDropAt;
        private static long _dropCount;
        private static long _totalFrames;
        private static int _gc0Snap, _gc1Snap, _gc2Snap;

        // GC 停顿累计（.NET 7+ API）。用来判断「进游戏后那 1~2 分钟卡顿」是不是 GC 造成的。
        // 引擎的 GC增量 只给次数，次数多不等于停顿长 —— Gen0 单次几十微秒，Gen2 可能几百毫秒。
        private static TimeSpan _gcPauseSnap = TimeSpan.Zero;
        private static int _gcP0Snap, _gcP1Snap, _gcP2Snap;
        private static long _allocSnap;
        private static bool _perfPatched;
        private static bool _drawPatched;

        private static void PatchPerfTrace()
        {
            if (_harmony == null) return;
            try
            {
                var m = AccessTools.Method(typeof(GameMain), "Update", new[] { typeof(GameTime) });
                if (m == null)
                {
                    Diag("诊断 | GameMain.Update 未找到，跳过");
                    return;
                }
                _harmony.Patch(m,
                    prefix: new HarmonyMethod(
                        AccessTools.Method(typeof(StatusThrottlePlugin), nameof(GameMainUpdatePrefix))),
                    postfix: new HarmonyMethod(
                        AccessTools.Method(typeof(StatusThrottlePlugin), nameof(GameMainUpdatePostfix))));
                _perfPatched = true;

                _gc0Snap = GC.CollectionCount(0);
                _gc1Snap = GC.CollectionCount(1);
                _gc2Snap = GC.CollectionCount(2);
                _allocSnap = GC.GetTotalAllocatedBytes(false);

                // Character.Update 计时（补上 Char=0 的缺口）
                var cu = AccessTools.Method(typeof(Character), "Update", new[] { typeof(float), typeof(Camera) });
                if (cu != null)
                {
                    _harmony.Patch(cu,
                        prefix: new HarmonyMethod(
                            AccessTools.Method(typeof(StatusThrottlePlugin), nameof(CharUpdateTimePrefix))),
                        postfix: new HarmonyMethod(
                            AccessTools.Method(typeof(StatusThrottlePlugin), nameof(CharUpdateTimePostfix))));
                    Diag("诊断 | Character.Update 计时已挂");
                }
                else Diag("诊断 | Character.Update 未找到");

                // ★ AI 角色执行的是 AICharacter.Update（覆写），基类的 patch 对虚调用不生效。
                //   不补这一个，所有怪物/AI 的耗时都统计不到（Char 会一直显示 0）。
                try
                {
                    var aiCu = AccessTools.Method(typeof(AICharacter), "Update", new[] { typeof(float), typeof(Camera) });
                    if (aiCu != null)
                    {
                        _harmony.Patch(aiCu,
                            prefix: new HarmonyMethod(
                                AccessTools.Method(typeof(StatusThrottlePlugin), nameof(CharUpdateTimePrefix))),
                            postfix: new HarmonyMethod(
                                AccessTools.Method(typeof(StatusThrottlePlugin), nameof(CharUpdateTimePostfix))));
                        Diag("诊断 | AICharacter.Update 计时已挂");
                    }
                    else Diag("诊断 | AICharacter.Update 未找到");
                }
                catch (Exception ex) { Diag("诊断 | AICharacter.Update 挂载异常: " + ex.Message); }

                // ---------- Character.Update 内部区块计时 ----------
                // 目的：Character 的 30ms 到底分给谁。Character.Update 已有独立计时，
                // 这里只补它内部的大块（AI 控制器 / 生命值 / 客户端专用逻辑）。
                try
                {
                    var blkPre = new HarmonyMethod(
                        AccessTools.Method(typeof(StatusThrottlePlugin), nameof(BlkPrefix)));
                    var blkPost = new HarmonyMethod(
                        AccessTools.Method(typeof(StatusThrottlePlugin), nameof(BlkPostfix)));

                    var blkTargets = new[]
                    {
                        AccessTools.Method(typeof(Character), "UpdateProjSpecific",
                            new[] { typeof(float), typeof(Camera) }),
                        AccessTools.Method(typeof(CharacterHealth), "Update", new[] { typeof(float) }),
                        AccessTools.Method(typeof(EnemyAIController), "Update", new[] { typeof(float) }),
                        AccessTools.Method(typeof(HumanAIController), "Update", new[] { typeof(float) }),
                        // CharacterHealth.Update 内部（那 85% 未知开销的候选）
                        AccessTools.Method(typeof(CharacterHealth), "UpdateLimbAfflictionOverlays", Type.EmptyTypes),
                        AccessTools.Method(typeof(CharacterHealth), "UpdateBleedingProjSpecific"),
                        AccessTools.Method(typeof(CharacterHealth), "UpdateDamageReductions", new[] { typeof(float) }),
                        AccessTools.Method(typeof(CharacterHealth), "UpdateOxygen", new[] { typeof(float) }),
                        AccessTools.Method(typeof(CharacterHealth), "UpdateSkinTint", Type.EmptyTypes),
                        AccessTools.Method(typeof(CharacterHealth), "CalculateMaxVitality", Type.EmptyTypes),
                        // Character.Update 内部（那 55ms 缺口的候选）
                        // ApplyStatusEffects 每帧调 3 次，内部会遍历背包所有物品的所有组件
                        AccessTools.Method(typeof(Character), "ApplyStatusEffects",
                            new[] { typeof(ActionType), typeof(float), typeof(Limb), typeof(ISerializableEntity) }),
                        AccessTools.Method(typeof(Character), "UpdateSoundRange", new[] { typeof(float) }),
                        AccessTools.Method(typeof(Character), "UpdateSightRange", new[] { typeof(float) }),
                        AccessTools.Method(typeof(Character), "UpdateAttackers", new[] { typeof(float) }),
                        AccessTools.Method(typeof(Character), "UpdateAIChatMessages", new[] { typeof(float) }),
                        AccessTools.Method(typeof(Character), "UpdateDespawn",
                            new[] { typeof(float), typeof(bool) }),
                        // Character.Update 里剩下的大块（找那 0.70ms 缺口）
                        // DoInteractionUpdate 592 IL，内部有 CanInteractWith×4 / FindClosestItem /
                        // UpdateInteractablesInRange / Any<Item> / Select —— 大部分只对本地玩家有用
                        AccessTools.Method(typeof(Character), "DoInteractionUpdate",
                            new[] { typeof(float), typeof(Vector2) }),
                        // UpdateNetInput 350 IL
                        AccessTools.Method(typeof(Character), "UpdateNetInput", Type.EmptyTypes),
                    };

                    int blkOk = 0;
                    foreach (var bm in blkTargets)
                    {
                        if (bm == null) continue;
                        try
                        {
                            _harmony.Patch(bm, prefix: blkPre, postfix: blkPost);
                            blkOk++;
                            Diag("诊断 | 区块计时已挂: " + bm.DeclaringType.Name + "." + bm.Name);
                        }
                        catch (Exception e3) { Diag("诊断 | 区块计时挂载失败: " + bm.Name + " → " + e3.Message); }
                    }
                    Diag("诊断 | 区块计时完成 | 成功 " + blkOk + " / " + blkTargets.Length);
                }
                catch (Exception ex) { Diag("诊断 | 区块计时异常: " + ex.Message); }


                // ---------- Character.ApplyStatusEffects 帧节流 ----------
                try
                {
                    var ase = AccessTools.Method(typeof(Character), "ApplyStatusEffects",
                        new[] { typeof(ActionType), typeof(float), typeof(Limb), typeof(ISerializableEntity) });
                    if (ase != null)
                    {
                        _harmony.Patch(ase, prefix: new HarmonyMethod(
                            AccessTools.Method(typeof(StatusThrottlePlugin), nameof(ApplyStatusEffectsThrottlePrefix))));
                        Diag("诊断 | ApplyStatusEffects 节流已挂 | 每 " + _applyThrottle + " 帧一次（0/1 = 关闭）");
                    }
                    else Diag("诊断 | ApplyStatusEffects 未找到，节流未挂");
                }
                catch (Exception ex) { Diag("诊断 | ApplyStatusEffects 节流异常: " + ex.Message); }

                // ---------- StatusEffect.UpdateAll 帧节流 ----------
                // 实测 U:StatusEffects 4.47ms，是 Update 里第二大项。
                // 它遍历所有生效中的持续状态效果，开销是固定的遍历 + 条件判断，
                // 与 deltaTime 无关 —— 所以帧节流在这里真能省时间。
                try
                {
                    var seu = AccessTools.Method(typeof(StatusEffect), "UpdateAll",
                        new[] { typeof(float) });
                    if (seu != null)
                    {
                        _harmony.Patch(seu, prefix: new HarmonyMethod(
                            AccessTools.Method(typeof(StatusThrottlePlugin), nameof(StatusEffectUpdateAllPrefix))));
                        Diag("诊断 | StatusEffect.UpdateAll 节流已挂 | 每 " + _seInterval + " 帧一次（0/1 = 关闭）");
                    }
                    else Diag("诊断 | StatusEffect.UpdateAll 未找到");
                }
                catch (Exception ex) { Diag("诊断 | StatusEffect.UpdateAll 节流异常: " + ex.Message); }

                // ---------- Character.UpdateProjSpecific 帧节流 ----------
                try
                {
                    var ups = AccessTools.Method(typeof(Character), "UpdateProjSpecific",
                        new[] { typeof(float), typeof(Camera) });
                    if (ups != null)
                    {
                        _harmony.Patch(ups, prefix: new HarmonyMethod(
                            AccessTools.Method(typeof(StatusThrottlePlugin), nameof(ProjSpecificThrottlePrefix))));
                        Diag("诊断 | UpdateProjSpecific 节流已挂 | 每 " + _projThrottle + " 帧一次（0/1 = 关闭）");
                    }
                    else Diag("诊断 | UpdateProjSpecific 未找到");
                }
                catch (Exception ex) { Diag("诊断 | UpdateProjSpecific 节流异常: " + ex.Message); }

                // ---------- Draw 计时（补上「覆盖 0%」的渲染缺口）----------
                // GameMain.Draw 是 non-public virtual，实测 AccessTools.Method 拿不到（一直显示 Draw=0）。
                // 改挂 GameScreen.Draw(Double, GraphicsDevice, SpriteBatch)：它是 public virtual，
                // 且游戏主循环每帧都会走 —— 这是真正能量到渲染耗时的地方。
                bool drawPatched = false;

                var gsDraw = AccessTools.Method(typeof(GameScreen), "Draw",
                    new[]
                    {
                        typeof(double),
                        typeof(Microsoft.Xna.Framework.Graphics.GraphicsDevice),
                        typeof(Microsoft.Xna.Framework.Graphics.SpriteBatch)
                    });
                if (gsDraw != null)
                {
                    try
                    {
                        _harmony.Patch(gsDraw,
                            prefix: new HarmonyMethod(
                                AccessTools.Method(typeof(StatusThrottlePlugin), nameof(DrawTimePrefix))),
                            postfix: new HarmonyMethod(
                                AccessTools.Method(typeof(StatusThrottlePlugin), nameof(DrawTimePostfix))));
                        drawPatched = true;
                        Diag("诊断 | GameScreen.Draw 计时已挂");
                    }
                    catch (Exception ex) { Diag("诊断 | GameScreen.Draw 挂载异常: " + ex.Message); }
                }
                else Diag("诊断 | GameScreen.Draw 未找到");

                // 兜底：GameMain.Draw（拿不到就算了）
                if (!drawPatched)
                {
                    var dm = typeof(GameMain).GetMethod("Draw",
                        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                        null, new[] { typeof(GameTime) }, null);
                    if (dm != null)
                    {
                        try
                        {
                            _harmony.Patch(dm,
                                prefix: new HarmonyMethod(
                                    AccessTools.Method(typeof(StatusThrottlePlugin), nameof(DrawTimePrefix))),
                                postfix: new HarmonyMethod(
                                    AccessTools.Method(typeof(StatusThrottlePlugin), nameof(DrawTimePostfix))));
                            drawPatched = true;
                            Diag("诊断 | GameMain.Draw 计时已挂（反射兜底）");
                        }
                        catch (Exception ex) { Diag("诊断 | GameMain.Draw 挂载异常: " + ex.Message); }
                    }
                    else Diag("诊断 | GameMain.Draw 反射也拿不到");
                }

                _drawPatched = drawPatched;
                if (!drawPatched) Diag("诊断 | Draw 计时全部失败 → 渲染耗时不可见");

                // A2：受伤事件（量小，进环形缓冲；卡顿时能看到「刚被打了几下」）
                var chApply = AccessTools.Method(typeof(CharacterHealth), "ApplyAffliction",
                    new[]
                    {
                        typeof(Limb), typeof(Affliction),
                        typeof(bool), typeof(bool), typeof(bool)
                    });
                if (chApply != null)
                {
                    try
                    {
                        _harmony.Patch(chApply, prefix: new HarmonyMethod(
                            AccessTools.Method(typeof(StatusThrottlePlugin), nameof(AfflictEventPrefix))));
                        Diag("诊断 | CharacterHealth.ApplyAffliction 事件已挂");
                    }
                    catch (Exception ex) { Diag("诊断 | ApplyAffliction 挂载异常: " + ex.Message); }
                }
                else Diag("诊断 | ApplyAffliction 未找到");

                // A2 补充：ApplyDamage 是最靠前的受伤入口
                var chDamage = AccessTools.Method(typeof(CharacterHealth), "ApplyDamage",
                    new[] { typeof(Limb), typeof(AttackResult), typeof(bool), typeof(bool) });
                if (chDamage != null)
                {
                    try
                    {
                        _harmony.Patch(chDamage, prefix: new HarmonyMethod(
                            AccessTools.Method(typeof(StatusThrottlePlugin), nameof(DamageEventPrefix))));
                        Diag("诊断 | CharacterHealth.ApplyDamage 事件已挂");
                    }
                    catch (Exception ex) { Diag("诊断 | ApplyDamage 挂载异常: " + ex.Message); }
                }
                else Diag("诊断 | ApplyDamage 未找到");

                Diag("诊断 | GameMain.Update 已挂（异常帧 + GC 追踪）");
            }
            catch (Exception e)
            {
                Diag("诊断 | 挂载失败: " + e.Message);
            }
        }

        // ---------- A3：模组级耗时归因（默认关闭）----------
        // 朋友规格：「对每个 mod 的方法挂前后缀计时，按程序集累加耗时，每秒结算，输出 Top5」。
        // Barotrauma 没有 Unity 的 BaseUnityPlugin，改用 Harmony 的「谁 patch 了什么」反查：
        //   ① Harmony.GetAllPatchedMethods() 拿到全部被 patch 的方法
        //   ② Harmony.GetPatchInfo(m) 拿 owners，过滤掉我们自己的
        //   ③ 只挂名字像高频入口的（Update/Draw/Think/Tick/On*）
        //   ④ 用 __originalMethod 反查 owner，按 owner 累加
        // 默认 modAttrib=0 关闭 —— 它会额外挂最多 120 个 patch，只在排查时开。
        private static bool _modAttribOn = false;
        private static int _modAttribPatched;
        private static float _nextModReport;
        private static readonly Dictionary<MethodBase, string> _methodToOwner
            = new Dictionary<MethodBase, string>(256);
        private static readonly Dictionary<string, long> _modTicks = new Dictionary<string, long>();
        private static readonly Dictionary<string, long> _modCounts = new Dictionary<string, long>();

        private static readonly HashSet<string> _ownPatchIds = new HashSet<string>
        {
            "lapa.statusthrottle", "lapa.ailod", "lapa.getitems.cache", "lapa.targetthrottle",
            "lapa.perftrace.attrib"
        };

        private static readonly string[] _perfPatchId = { "lapa.perftrace.attrib" };

        private static void PatchModAttrib()
        {
            if (!_modAttribOn) { Diag("归因 | modAttrib=0，未启用模组级归因"); return; }
            if (_harmony == null) return;

            try
            {
                var id = new Harmony("lapa.perftrace.attrib");
                int count = 0, skipped = 0;
                var pre = new HarmonyMethod(
                    AccessTools.Method(typeof(StatusThrottlePlugin), nameof(ModAttribPrefix)));
                var post = new HarmonyMethod(
                    AccessTools.Method(typeof(StatusThrottlePlugin), nameof(ModAttribPostfix)));

                foreach (var m in Harmony.GetAllPatchedMethods())
                {
                    if (count >= 120) break;
                    if (m == null) continue;

                    Patches info;
                    try { info = Harmony.GetPatchInfo(m); } catch { continue; }
                    if (info == null) continue;

                    // 找第一个不属于我们的 owner
                    string owner = null;
                    try
                    {
                        foreach (var p in info.Prefixes)
                        {
                            if (p != null && p.owner != null && !_ownPatchIds.Contains(p.owner)) { owner = p.owner; break; }
                        }
                        if (owner == null)
                        {
                            foreach (var p in info.Postfixes)
                            {
                                if (p != null && p.owner != null && !_ownPatchIds.Contains(p.owner)) { owner = p.owner; break; }
                            }
                        }
                    }
                    catch { }
                    if (owner == null) { skipped++; continue; }

                    // 只挂名字像高频入口的
                    string name;
                    try { name = m.Name; } catch { continue; }
                    bool hot = name.IndexOf("Update", StringComparison.Ordinal) >= 0
                            || name.IndexOf("Draw", StringComparison.Ordinal) >= 0
                            || name.IndexOf("Think", StringComparison.Ordinal) >= 0
                            || name.IndexOf("Tick", StringComparison.Ordinal) >= 0
                            || name.StartsWith("On", StringComparison.Ordinal);
                    if (!hot) { skipped++; continue; }

                    try
                    {
                        _methodToOwner[m] = owner;
                        id.Patch(m, prefix: pre, postfix: post);
                        count++;
                    }
                    catch { }
                }

                _modAttribPatched = count;
                Diag(string.Format("归因 | 模组级归因已启用 | 挂了 {0} 个方法 | 跳过 {1}", count, skipped));
            }
            catch (Exception e)
            {
                Diag("归因 | 模组级归因失败: " + e.Message);
            }
        }

        private static void ModAttribPrefix(out long __state)
        {
            __state = _diagLevel >= 1 ? Stopwatch.GetTimestamp() : 0;
        }

        private static void ModAttribPostfix(MethodBase __originalMethod, long __state)
        {
            if (__state == 0) return;
            try
            {
                string owner;
                if (__originalMethod == null || !_methodToOwner.TryGetValue(__originalMethod, out owner)) return;
                long d = Stopwatch.GetTimestamp() - __state;

                long t, c;
                _modTicks.TryGetValue(owner, out t);
                _modTicks[owner] = t + d;
                _modCounts.TryGetValue(owner, out c);
                _modCounts[owner] = c + 1;
            }
            catch { }
        }

        private static void ReportModAttrib(float now)
        {
            if (!_modAttribOn || _modAttribPatched <= 0) return;
            if (now < _nextModReport) return;
            _nextModReport = now + 30f;

            try
            {
                double freq = (double)Stopwatch.Frequency;
                var top = _modTicks.OrderByDescending(kv => kv.Value).Take(5).ToList();
                if (top.Count == 0) { Diag("归因 | 模组耗时：无数据"); return; }

                long sum = 0;
                foreach (var kv in _modTicks) sum += kv.Value;
                if (sum <= 0) return;

                var sb = new System.Text.StringBuilder(256);
                sb.Append("归因 | 模组耗时TOP5（30秒）: ");
                for (int i = 0; i < top.Count; i++)
                {
                    if (i > 0) sb.Append(", ");
                    long cnt;
                    _modCounts.TryGetValue(top[i].Key, out cnt);
                    sb.Append(top[i].Key)
                      .Append("=").Append((top[i].Value * 100.0 / sum).ToString("F1")).Append('%')
                      .Append("(").Append((top[i].Value * 1000.0 / freq).ToString("F0")).Append("ms/")
                      .Append(cnt).Append("次)");
                }
                Diag(sb.ToString());

                _modTicks.Clear();
                _modCounts.Clear();
            }
            catch { }
        }

        // ---------- A2：事件环形缓冲（1024 条）----------
        // 设计要点（朋友规格）：「平时持续录、事后倒查，绝不在卡顿瞬间扫描场景」
        //   「只存时间戳+类型+键，满了覆盖最旧」
        // 关键优化：Identifier 是 struct，直接存数组，不分配字符串 → 零 GC 压力。
        //   物品生成只计数（量大，进缓冲会把有用事件挤掉），受伤/手持变化才进缓冲。
        private const int EvBufSize = 1024;
        private const byte EvAfflict = (byte)'A';
        private const byte EvSelect = (byte)'S';
        private const byte EvDamage = (byte)'D';

        private static readonly float[] _evTime = new float[EvBufSize];
        private static readonly byte[] _evType = new byte[EvBufSize];
        private static readonly Identifier[] _evKey = new Identifier[EvBufSize];
        private static int _evIdx;
        private static long _evTotal;

        private static int _lastItemCount;
        private static long _spawnTotal;
        private static long _spawnThisSec;
        private static long _spawnSecPeak;
        private static float _spawnSecStart;

        private static Identifier _lastSelected;

        // 事件去重：同一 (类型, key) 每秒最多记 1 条。
        // 实测 ApplyDamage 每帧 3.3 次，不去重会把 1024 条缓冲全刷成同一个事件。
        private static readonly Dictionary<int, float> _evLastAt = new Dictionary<int, float>(512);

        private static void RecordEvent(byte type, Identifier key)
        {
            float now = (float)_clock.Elapsed.TotalSeconds;

            int h = type;
            try { h = h * 397 ^ key.GetHashCode(); } catch { }
            float last;
            if (_evLastAt.TryGetValue(h, out last) && now - last < 1f) return;
            if (_evLastAt.Count > 2000) _evLastAt.Clear();
            _evLastAt[h] = now;

            _evTime[_evIdx] = now;
            _evType[_evIdx] = type;
            _evKey[_evIdx] = key;
            _evIdx++;
            if (_evIdx >= EvBufSize) _evIdx = 0;
            _evTotal++;
        }

        private static string DumpEvents(float from, float to, int maxItems)
        {
            var sb = new System.Text.StringBuilder(256);
            int shown = 0;
            for (int i = 0; i < EvBufSize && shown < maxItems; i++)
            {
                if (_evType[i] == 0) continue;
                if (_evTime[i] < from || _evTime[i] > to) continue;
                if (shown > 0) sb.Append(" -> ");
                char t = (char)_evType[i];
                string tag = t == 'A' ? "效果" : (t == 'D' ? "受伤" : "手持");
                string k;
                try { k = _evKey[i].ToString(); } catch { k = "?"; }
                if (string.IsNullOrEmpty(k)) k = "?";
                if (k.Length > 16) k = k.Substring(0, 16);
                sb.Append(tag).Append(':').Append(k);
                shown++;
            }
            return shown == 0 ? "（窗口内无记录）" : sb.ToString();
        }

        private static void TickEventCollectors(float now)
        {
            try
            {
                int cnt = 0;
                try { cnt = Item.ItemList.Count; } catch { }
                if (_lastItemCount > 0 && cnt > _lastItemCount)
                {
                    int add = cnt - _lastItemCount;
                    _spawnTotal += add;
                    _spawnThisSec += add;
                }
                _lastItemCount = cnt;

                if (now - _spawnSecStart >= 1f)
                {
                    if (_spawnThisSec > _spawnSecPeak) _spawnSecPeak = _spawnThisSec;
                    _spawnThisSec = 0;
                    _spawnSecStart = now;
                }

                Character ctl = Character.Controlled;
                if (ctl != null && ctl.SelectedItem != null && ctl.SelectedItem.Prefab != null)
                {
                    Identifier cur = ctl.SelectedItem.Prefab.Identifier;
                    if (!cur.Equals(_lastSelected))
                    {
                        _lastSelected = cur;
                        RecordEvent(EvSelect, cur);
                    }
                }
            }
            catch { }
        }

        /// <summary>
        /// 直接读引擎自己维护的性能统计（PerformanceCounter）。
        /// 引擎在 GameScreen.Update / Draw 里用 Stopwatch 分段计时，
        /// 标识符如 "Update:MapEntity:Items" / "Draw:Map:Lighting"。
        /// GetAverageElapsedMillisecs 返回该阶段的滑动平均毫秒 —— 零额外开销。
        /// </summary>
        private static readonly string[] _enginePerfKeys = new[]
        {
            "Update",
            "Update:Character",
            "Update:GameSession",
            "Update:Level",
            "Update:MapEntity",
            "Update:MapEntity:Items",
            "Update:MapEntity:Misc",
            "Update:Particles",
            "Update:Physics",
            "Update:Power",
            "Update:Ragdolls",
            "Update:StatusEffects",
            "Update:Submarine",
            "Draw",
            "Draw:HUD",
            "Draw:Map",
            "Draw:Map:Lighting",
            "Draw:Map:LOS",
            "Draw:Map:PostProcess",
            "Draw:Map:FrontParticles",
            "Draw:Map:BackStructures",
            "Draw:Map:DeformableCharacters",
        };

        private static void DumpEnginePerf()
        {
            try
            {
                var pc = GameMain.PerformanceCounter;
                if (pc == null) { Diag("引擎性能 | PerformanceCounter 为空"); return; }

                var sb = new System.Text.StringBuilder(768);
                sb.Append("引擎性能 | ");
                int shown = 0;
                for (int i = 0; i < _enginePerfKeys.Length; i++)
                {
                    string k = _enginePerfKeys[i];
                    float ms = 0f;
                    try { ms = pc.GetAverageElapsedMillisecs(k); } catch { }
                    if (ms <= 0.005f) continue;
                    if (shown > 0) sb.Append(", ");
                    sb.Append(k.Replace("Update:", "U:").Replace("Draw:", "D:")).Append('=').Append(ms.ToString("F2"));
                    shown++;
                }
                if (shown == 0) { Diag("引擎性能 | 所有阶段都是 0（可能统计未启用）"); return; }
                Diag(sb.ToString());
            }
            catch (Exception e) { Diag("引擎性能 | 读取失败: " + e.Message); }

            DumpGcPause();
        }

        /// <summary>
        /// 输出本周期内 GC 实际停顿了多少毫秒。
        /// GC增量 只给次数，看不出停顿长短 —— 1 次 Gen2 可能比 3000 次 Gen0 还久。
        /// </summary>
        private static void DumpGcPause()
        {
            try
            {
                TimeSpan pause = GC.GetTotalPauseDuration();
                long deltaMs = (pause - _gcPauseSnap).Ticks / TimeSpan.TicksPerMillisecond;
                if (deltaMs < 0) deltaMs = 0;

                int g0 = GC.CollectionCount(0);
                int g1 = GC.CollectionCount(1);
                int g2 = GC.CollectionCount(2);

                long heapMb = GC.GetTotalMemory(false) / (1024 * 1024);

                Diag(string.Format(
                    "  GC停顿 | 本周期={0}ms 累计={1:F0}ms | 次数增量 {2}/{3}/{4} | 堆={5}MB",
                    deltaMs, pause.TotalMilliseconds,
                    g0 - _gcP0Snap, g1 - _gcP1Snap, g2 - _gcP2Snap,
                    heapMb));

                _gcPauseSnap = pause;
                _gcP0Snap = g0;
                _gcP1Snap = g1;
                _gcP2Snap = g2;
            }
            catch (Exception e)
            {
                Diag("  GC停顿 | 读取失败: " + e.Message);
            }
        }

        private static string EventSummary()
        {
            return string.Format("事件={0} | 物品生成累计={1} | 生成峰值={2}/秒",
                _evTotal, _spawnTotal, _spawnSecPeak);
        }

        private static void AfflictEventPrefix(Affliction affliction)
        {
            if (_diagLevel < 1) return;
            try
            {
                if (affliction == null) return;
                RecordEvent(EvAfflict, affliction.Identifier);
            }
            catch { }
        }

        /// <summary>ApplyDamage 是最靠前的受伤入口，ApplyAffliction 有时不走。</summary>
        /// <remarks>
        /// 受伤的 key 直接用 Character.SpeciesName（本身已经是 Identifier），
        /// 不再拼 "dmg:" 前缀 —— 原先每次调用都要走一次 ToString + 字符串拼接，
        /// 而爬梯子、落地、撞墙都会触发 ApplyDamage，即使数值太小最后 return，
        /// 探针这边已经分配了一次字符串。等于诊断自己在制造 GC 压力。
        /// Identifier 是 struct，直接传值是零分配的。
        /// </remarks>
        private static void DamageEventPrefix(Limb hitLimb)
        {
            if (_diagLevel < 1) return;
            try
            {
                if (hitLimb == null) return;
                Character ch = hitLimb.character;
                if (ch != null && !ch.SpeciesName.IsEmpty)
                {
                    RecordEvent(EvDamage, ch.SpeciesName);
                    return;
                }
                RecordEvent(EvDamage, Identifier.Empty);
            }
            catch { }
        }

        // LuaCs 的事件分发（EventService.Call(eventName, args)）
        // 各 mod 的 Hook.Add("think"/"update") 全从这里出去，是「覆盖 0%」卡顿的头号嫌疑。
        /// <summary>
        /// 拦截「访问已移除角色」的报错分支。
        /// 引擎原逻辑：Removed 或 Collider==null 时，拼 5 段字符串 + get_StackTrace()
        ///   + CleanupStackTrace + DebugConsole.NewMessage + 分析上报，然后返回 Vector2.Zero。
        /// 那个分支里的 Environment.get_StackTrace() 是极贵的操作（0.1~1ms/次）。
        /// 这里直接返回同样的 Vector2.Zero，跳过所有字符串与堆栈处理。
        /// </summary>
        private static bool SimPositionGuardPrefix(Character __instance, ref Vector2 __result)
        {
            if (__instance == null) return true;
            try
            {
                bool bad = __instance.Removed;

                if (!bad)
                {
                    var ac = __instance.AnimController;
                    if (ac == null || ac.Collider == null) bad = true;
                }

                if (bad)
                {
                    __result = Vector2.Zero;
                    _removedCharGuard++;
                    return false;   // 跳过原方法
                }
            }
            catch { }
            return true;
        }

        private static void ProjPrefix(out long __state) { __state = _diagLevel >= 1 ? Stopwatch.GetTimestamp() : 0; _nProj++; }
        private static void ProjPostfix(long __state) { if (__state == 0) return; _tProj += Stopwatch.GetTimestamp() - __state; }
        private static void MissionPrefix(out long __state) { __state = _diagLevel >= 1 ? Stopwatch.GetTimestamp() : 0; _nMission++; }
        private static void MissionPostfix(long __state) { if (__state == 0) return; _tMission += Stopwatch.GetTimestamp() - __state; }
        private static void GameModePrefix(out long __state) { __state = _diagLevel >= 1 ? Stopwatch.GetTimestamp() : 0; _nGameMode++; }
        private static void GameModePostfix(long __state) { if (__state == 0) return; _tGameMode += Stopwatch.GetTimestamp() - __state; }

        private static void EventMgrPrefix(out long __state)
        {
            __state = _diagLevel >= 1 ? Stopwatch.GetTimestamp() : 0;
            _nEventMgr++;
        }

        private static void EventMgrPostfix(long __state)
        {
            if (__state == 0) return;
            _tEventMgr += Stopwatch.GetTimestamp() - __state;
        }

        private static void SessionPrefix(out long __state)
        {
            __state = _diagLevel >= 1 ? Stopwatch.GetTimestamp() : 0;
            _nSession++;
        }

        private static void SessionPostfix(long __state)
        {
            if (__state == 0) return;
            _tSession += Stopwatch.GetTimestamp() - __state;
        }

        private static void LuaEventPrefix(string eventName, out long __state)
        {
            __state = _diagLevel >= 1 ? Stopwatch.GetTimestamp() : 0;
            _nLua++;
        }

        private static void LuaEventPostfix(string eventName, long __state)
        {
            if (__state == 0) return;
            long d = Stopwatch.GetTimestamp() - __state;
            _tLua += d;
            try
            {
                string k = string.IsNullOrEmpty(eventName) ? "?" : eventName;
                long t, c;
                _luaByEvent.TryGetValue(k, out t);
                _luaByEvent[k] = t + d;
                _luaCountByEvent.TryGetValue(k, out c);
                _luaCountByEvent[k] = c + 1;
            }
            catch { }
        }

        private static void LightUpdatePrefix(out long __state)
        {
            __state = _diagLevel >= 1 ? Stopwatch.GetTimestamp() : 0;
        }

        private static void LightUpdatePostfix(Barotrauma.Items.Components.LightComponent __instance, long __state)
        {
            if (__state == 0) return;
            long d = Stopwatch.GetTimestamp() - __state;
            _tLight += d;
            _nLight++;

            // 单独统计「在容器里」的部分 —— 这部分理论上完全浪费
            try
            {
                if (__instance != null)
                {
                    var it = __instance.Item;
                    if (it != null && it.IsContained)
                    {
                        _tLightContained += d;
                        _nLightContained++;
                    }
                }
            }
            catch { }
        }

        private static void GameMainUpdatePrefix()
        {
            // 帧计数是功能性的（applyInterval / projInterval 按帧节流），必须无条件递增。
            _gameFrame++;

            // 下面全是诊断用的时间戳，diag=0 时不需要。
            if (_diagLevel < 1) return;

            long nowTicks = Stopwatch.GetTimestamp();
            if (_updateEndTicks > 0)
            {
                // 上次 Update 结束 → 这次 Update 开始的间隔 ≈ Draw + 空闲
                _lastDrawGapTicks = nowTicks - _updateEndTicks;
            }
            _frameStartTicks = nowTicks;
            // 不清 _lastFrameWasDrop：它表示「上一帧被判为卡顿」，
            // 本帧的 Item.Update 采样要用这个信息，清零点在 Postfix 末尾。
            _tItem = _tChar = _tApply = _tHull = _tAff = 0;
            _tProj = 0; _nProj = 0;
            _tMission = 0; _nMission = 0;
            _tGameMode = 0; _nGameMode = 0;
            _tEventMgr = 0; _nEventMgr = 0;
            _tSession = 0; _nSession = 0;
            _tLua = 0; _nLua = 0;
            _tLight = 0; _nLight = 0;
            _tLightContained = 0; _nLightContained = 0;
            _nItem = _nChar = _nApply = _nHull = _nAff = 0;
            // 注意：堆叠 / 容器内外这几个计数器不在这里清零。
            // 它们是「30 秒统计周期内的累计值」，如果每帧清，
            // 统计输出时永远读到 0 —— 之前 _itemInContainer 一直显示
            // 「位置=无数据」就是这个原因。
            // 正确的清零点在 ItemHullSummary 里（取完快照再清）。
            // Draw 不能在这里清零：Update 在 Draw 之前跑，清零就永远读到 0。
            // 这里只把上一帧 Draw 的累计值挪进快照，真正的清零在 DrawTimePrefix 里。
            _tDrawLast = _tDraw;
            _nDrawLast = _nDraw;
        }

        private static void GameMainUpdatePostfix(GameMain __instance, GameTime gameTime)
        {
            // 自适应质量要在 diag 判断之前记录 —— 它不依赖诊断开关，
            // 用户关掉诊断也希望能享受柔性降质。
            try { AdaptiveQualityTick((float)gameTime.ElapsedGameTime.TotalMilliseconds); } catch { }

            // diag=0 时整个卡顿检测都不需要：
            // 这里每帧都要算中位数（排序 90 个 float）、跑事件采集、判断异常帧。
            // 这些在玩家关掉诊断后纯属浪费 —— 直接返回。
            if (_diagLevel < 1) return;

            try
            {
                float ms = (float)gameTime.ElapsedGameTime.TotalMilliseconds;
                _totalFrames++;

                // Update 总时长 + 记录结束时刻（供下一帧算 Draw 间隔）
                long endTicks = Stopwatch.GetTimestamp();
                _lastUpdateTotalTicks = endTicks - _frameStartTicks;
                _updateEndTicks = endTicks;

                TickEventCollectors((float)_clock.Elapsed.TotalSeconds);

                _frameMs[_frameIdx] = ms;
                _frameIdx++;
                if (_frameIdx >= FrameWindow) { _frameIdx = 0; _frameBufFull = true; }

                if (!_frameBufFull) return;

                float median = MedianFrameMs();
                if (median <= 0f) return;

                bool isDrop = ms >= DropThresholdMs && ms >= median * DropRatio;

                if (isDrop)
                {
                    float now = (float)_clock.Elapsed.TotalSeconds;
                    if (now - _lastDropAt > DropCooldown)
                    {
                        _lastDropAt = now;
                        _dropCount++;
                        LogDropFrame(ms, median);

                        // B：输出上一帧采样到的「按物品类型」分布，然后清空
                        DumpItemTypeStats();
            DumpCharSpeciesStats();
            DumpBlockStats();
                        _lastFrameWasDrop = true;   // 供下一帧的 Item.Update 采样
                        return;
                    }
                }

                // 不卡顿：清空采样表，停止采样
                if (_typeOrder.Count > 0)
                {
                    _tickByType.Clear();
                    _countByType.Clear();
                    _typeOrder.Clear();
                }
                _lastFrameWasDrop = false;
            }
            catch { }
        }

        /// <summary>
        /// 输出「卡顿帧里哪个物品类型的 Update 最费时」。
        /// 只读采样表，不碰场景。
        /// </summary>
        /// <summary>
        /// 输出「卡顿帧里哪个物种的 Character.Update 最费时」。
        /// 只读采样表，不碰场景。采样条件见 CharUpdateTimePostfix（本帧已超 30ms）。
        /// </summary>
        private static void DumpCharSpeciesStats()
        {
            try
            {
                if (_charSpeciesOrder.Count == 0)
                {
                    Diag("  角色清册 | （本帧无可采样数据）");
                    return;
                }

                double freq = (double)Stopwatch.Frequency;
                long totalTick = 0;
                foreach (var kv in _charTickBySpecies) totalTick += kv.Value;
                if (totalTick <= 0) { Diag("  角色清册 | 总耗时为 0"); return; }

                // 按耗时排序（条目最多 200，简单排序够用）
                var picked = new List<KeyValuePair<Identifier, long>>(_charTickBySpecies);
                picked.Sort((a, b) => b.Value.CompareTo(a.Value));
                int show = Math.Min(8, picked.Count);

                var sb = new System.Text.StringBuilder(360);
                sb.Append("  角色清册 | ");
                for (int i = 0; i < show; i++)
                {
                    if (i > 0) sb.Append(", ");
                    Identifier sp = picked[i].Key;
                    string name;
                    try { name = sp.ToString(); } catch { name = "?"; }
                    if (string.IsNullOrEmpty(name)) name = "(默认)";
                    if (name.Length > 18) name = name.Substring(0, 18);

                    long c;
                    _charCountBySpecies.TryGetValue(sp, out c);
                    double ms = picked[i].Value * 1000.0 / freq;
                    double perMs = c > 0 ? ms / c : 0;
                    sb.Append(name)
                      .Append('=').Append(ms.ToString("F1")).Append("ms(")
                      .Append(c).Append("次/")
                      .Append(perMs.ToString("F2")).Append("ms)")
                      .Append(' ').Append((picked[i].Value * 100.0 / totalTick).ToString("F0")).Append('%');
                }
                Diag(sb.ToString());

                _charTickBySpecies.Clear();
                _charCountBySpecies.Clear();
                _charSpeciesOrder.Clear();
            }
            catch { }
        }

        private static void DumpItemTypeStats()
        {
            try
            {
                if (_typeOrder.Count == 0) { Diag2("  类型TOP | （上一帧无可采样数据）"); return; }

                double freq = (double)Stopwatch.Frequency;
                int show = Math.Min(6, _typeOrder.Count);

                // 简单选择排序取前 show 名（条目数最多 500，开销可忽略）
                var picked = new List<Identifier>(show);
                var pickedTick = new List<long>(show);
                var pickedCnt = new List<long>(show);
                var used = new HashSet<Identifier>();

                for (int k = 0; k < show; k++)
                {
                    Identifier best = default;
                    long bestTick = -1, bestCnt = 0;
                    for (int i = 0; i < _typeOrder.Count; i++)
                    {
                        Identifier id = _typeOrder[i];
                        if (used.Contains(id)) continue;
                        long t;
                        if (!_tickByType.TryGetValue(id, out t)) continue;
                        if (t > bestTick)
                        {
                            bestTick = t;
                            best = id;
                            long c;
                            _countByType.TryGetValue(id, out c);
                            bestCnt = c;
                        }
                    }
                    if (bestTick < 0) break;
                    used.Add(best);
                    picked.Add(best);
                    pickedTick.Add(bestTick);
                    pickedCnt.Add(bestCnt);
                }

                long totalTick = 0;
                foreach (var kv in _tickByType) totalTick += kv.Value;
                if (totalTick <= 0) { Diag2("  类型TOP | 总耗时为 0"); return; }

                var sb = new System.Text.StringBuilder(320);
                sb.Append("  类型TOP | ");
                for (int i = 0; i < picked.Count; i++)
                {
                    if (i > 0) sb.Append(", ");
                    string name;
                    try { name = picked[i].ToString(); } catch { name = "?"; }
                    if (string.IsNullOrEmpty(name)) name = "(默认)";
                    if (name.Length > 20) name = name.Substring(0, 20);
                    double ms = pickedTick[i] * 1000.0 / freq;
                    double perUs = pickedCnt[i] > 0 ? (pickedTick[i] * 1000000.0 / freq / pickedCnt[i]) : 0;
                    sb.Append(name)
                      .Append('=').Append(ms.ToString("F1")).Append("ms(")
                      .Append(pickedCnt[i]).Append("次/")
                      .Append(perUs.ToString("F1")).Append("us)")
                      .Append(' ').Append((pickedTick[i] * 100.0 / totalTick).ToString("F0")).Append('%');
                }
                Diag2(sb.ToString());

                _tickByType.Clear();
                _countByType.Clear();
                _typeOrder.Clear();
            }
            catch { }
        }

        /// <summary>90 个采样排序取中位数。每帧调用，用静态缓冲避免每帧 new float[90]。</summary>
        private static readonly float[] _medianBuf = new float[FrameWindow];
        private static float MedianFrameMs()
        {
            Array.Copy(_frameMs, _medianBuf, FrameWindow);
            Array.Sort(_medianBuf);
            return _medianBuf[FrameWindow / 2];
        }

        private static void LogDropFrame(float ms, float median)
        {
            int g0 = GC.CollectionCount(0);
            int g1 = GC.CollectionCount(1);
            int g2 = GC.CollectionCount(2);
            long mem = GC.GetTotalMemory(false);
            long alloc = GC.GetTotalAllocatedBytes(false);

            Diag(string.Format(
                "卡顿#{0} | 帧时={1:F1}ms | 中位数={2:F1}ms | 倍数={3:F1}x | GC增量={4}/{5}/{6} | 托管堆={7:F1}MB | 累计分配={8:F1}MB",
                _dropCount, ms, median, median > 0 ? ms / median : 0,
                g0 - _gc0Snap, g1 - _gc1Snap, g2 - _gc2Snap,
                mem / 1048576.0, alloc / 1048576.0));

            _gc0Snap = g0;
            _gc1Snap = g1;
            _gc2Snap = g2;

            // 本帧各系统耗时占比
            double freq = (double)Stopwatch.Frequency;
            long frameTicks = Stopwatch.GetTimestamp() - _frameStartTicks;
            double frameMs = frameTicks * 1000.0 / freq;
            if (frameMs <= 0) frameMs = ms;

            // 分母：ElapsedGameTime 在低帧率下会被引擎修正/截断（实测出现过
            // 「帧时=49ms 但 Item 累计 250ms」），直接用它会算出 500%+ 的占比。
            // 这里取「ElapsedGameTime」「实测 Update 耗时」「实测 Draw 间隔」三者最大值。
            double measuredMs = (_lastUpdateTotalTicks + _lastDrawGapTicks) * 1000.0 / freq;
            double denomMs = Math.Max(Math.Max(ms, measuredMs), 0.1);
            double itemMs  = _tItem * 1000.0 / freq;
            double charMs  = _tChar * 1000.0 / freq;
            double applyMs = _tApply * 1000.0 / freq;
            double hullMs  = _tHull * 1000.0 / freq;
            double affMs   = _tAff * 1000.0 / freq;
            double drawMs  = _tDrawLast * 1000.0 / freq;
            double sumMs   = itemMs + charMs + applyMs + hullMs + affMs + drawMs;

            if (_removedCharGuard > 0)
                Diag2("  已移除角色拦截 | " + _removedCharGuard + " 次（省掉等量的 get_StackTrace）");

            // GameSession 内部三分：Proj / Mission / GameMode
            if (_nProj > 0 || _nMission > 0 || _nGameMode > 0)
            {
                double pm = _tProj * 1000.0 / freq;
                double mi = _tMission * 1000.0 / freq;
                double gm2 = _tGameMode * 1000.0 / freq;
                Diag2(string.Format(
                    "  Session内 | Proj={0:F2}ms({1}) Mission={2:F2}ms({3}) GameMode={4:F2}ms({5}) | 合计={6:F1}%",
                    pm, _nProj, mi, _nMission, gm2, _nGameMode,
                    (pm + mi + gm2) * 100.0 / Math.Max(ms, 0.1)));
            }

            // EventManager / GameSession：5~6 秒周期卡顿的头号嫌疑
            if (_nEventMgr > 0 || _nSession > 0)
            {
                double evMs = _tEventMgr * 1000.0 / freq;
                double sesMs = _tSession * 1000.0 / freq;
                Diag2(string.Format(
                    "  EventMgr | EventManager={0:F2}ms({1}次) 占{2:F1}% | GameSession={3:F2}ms({4}次) 占{5:F1}%",
                    evMs, _nEventMgr, evMs * 100.0 / Math.Max(ms, 0.1),
                    sesMs, _nSession, sesMs * 100.0 / Math.Max(ms, 0.1)));
            }

            // LuaCs 的 Lua 调用：各 mod 的 think/update 钩子，完全在我们的 patch 范围外
            if (_nLua > 0)
            {
                double luaMs = _tLua * 1000.0 / freq;
                var topEv = _luaByEvent.OrderByDescending(kv => kv.Value).Take(3).ToList();
                var sb = new System.Text.StringBuilder(160);
                sb.Append(string.Format("  Lua | 总={0:F2}ms({1}次) | 占帧时={2:F1}%",
                    luaMs, _nLua, luaMs * 100.0 / Math.Max(ms, 0.1)));
                for (int i = 0; i < topEv.Count; i++)
                {
                    sb.Append(i == 0 ? " | " : ", ");
                    long c;
                    _luaCountByEvent.TryGetValue(topEv[i].Key, out c);
                    sb.Append(topEv[i].Key).Append('=')
                      .Append((topEv[i].Value * 1000.0 / freq).ToString("F2")).Append("ms(")
                      .Append(c).Append("次)");
                }
                Diag2(sb.ToString());
                _luaByEvent.Clear();
                _luaCountByEvent.Clear();
            }

            // 帧分解：Update 总时长 vs Draw+空闲
            {
                double updTotal = _lastUpdateTotalTicks * 1000.0 / freq;
                double drawGap = _lastDrawGapTicks * 1000.0 / freq;
                double covered = (_tItem + _tChar + _tApply + _tHull + _tAff) * 1000.0 / freq;
                Diag2(string.Format(
                    "  帧分解 | Update总={0:F1}ms | Draw+空闲={1:F1}ms | 帧时={2:F1}ms | Update内已测={3:F1}ms({4:F1}%)",
                    updTotal, drawGap, ms, covered,
                    updTotal > 0.01 ? covered * 100.0 / updTotal : 0));
            }

            // LightComponent 分解：它在 Item.Update 内部，看它占 Item 的多少
            double lightMs = _tLight * 1000.0 / freq;
            double lightContainedMs = _tLightContained * 1000.0 / freq;
            if (_nLight > 0)
            {
                Diag2(string.Format(
                    "  Light | 总={0:F2}ms({1}次) | 占Item={2:F1}% | 其中容器内={3:F2}ms({4}次) 占{5:F1}%",
                    lightMs, _nLight,
                    itemMs > 0.01 ? lightMs * 100.0 / itemMs : 0,
                    lightContainedMs, _nLightContained,
                    lightMs > 0.001 ? lightContainedMs * 100.0 / lightMs : 0));
            }

            Diag(string.Format(
                "  归因 | Item={0:F1}ms({1}/{2:F1}%) Char={3:F1}ms({4}/{5:F1}%) Apply={6:F1}ms({7}/{8:F1}%) Hull={9:F1}ms({10}/{11:F1}%) Aff={12:F1}ms({13}/{14:F1}%) Draw={15:F1}ms({16}/{17:F1}%) | 覆盖={18:F1}% | 帧时={19:F1}ms",
                itemMs, _nItem, itemMs * 100.0 / denomMs,
                charMs, _nChar, charMs * 100.0 / denomMs,
                applyMs, _nApply, applyMs * 100.0 / denomMs,
                hullMs, _nHull, hullMs * 100.0 / denomMs,
                affMs, _nAff, affMs * 100.0 / denomMs,
                drawMs, _nDrawLast, drawMs * 100.0 / denomMs,
                sumMs * 100.0 / denomMs,
                denomMs));

            // A2：卡顿前 2 秒内发生了什么（只读环形缓冲，不碰场景）
            float nowSec = (float)_clock.Elapsed.TotalSeconds;
            Diag("  事件 | " + DumpEvents(nowSec - 2f, nowSec, 12) +
                 " | 本秒生成=" + _spawnThisSec);
        }

        private static string PerfTraceSummary()
        {
            if (!_perfPatched) return "未挂";
            return string.Format("总帧={0} | 卡顿次数={1} | 窗口={2}帧 | Draw计时={3}",
                _totalFrames, _dropCount, FrameWindow, _drawPatched ? "已挂" : "失败");
        }

        // ---------- Item / Hull Update 探针 ----------
        // Item.Update(float, Camera) 和 Character.Update(float, Camera) 同签名。
        // 前哨站场景物品可达 3,789 个，若每个每帧 Update 一次就是 22 万次/秒。
        // 先量清楚，再决定要不要加间隔保护。
        private static long _itemUpdateCalls;
        private static long _hullUpdateCalls;
        private static int _itemHullPatched;

        private static void PatchItemHull()
        {
            if (_harmony == null) return;
            try
            {
                var itemUpdate = AccessTools.Method(typeof(Item), "Update",
                    new[] { typeof(float), typeof(Camera) });
                if (itemUpdate != null)
                {
                    _harmony.Patch(itemUpdate,
                        prefix: new HarmonyMethod(
                            AccessTools.Method(typeof(StatusThrottlePlugin), nameof(ItemUpdateProbe))),
                        postfix: new HarmonyMethod(
                            AccessTools.Method(typeof(StatusThrottlePlugin), nameof(ItemUpdateTimePostfix))));
                    _itemHullPatched++;
                }

                var hullUpdate = AccessTools.Method(typeof(Hull), "Update",
                    new[] { typeof(float), typeof(Camera) });
                if (hullUpdate != null)
                {
                    _harmony.Patch(hullUpdate,
                        prefix: new HarmonyMethod(
                            AccessTools.Method(typeof(StatusThrottlePlugin), nameof(HullUpdatePrefix))),
                        postfix: new HarmonyMethod(
                            AccessTools.Method(typeof(StatusThrottlePlugin), nameof(HullUpdateTimePostfix))));
                    _itemHullPatched++;
                }

                // 拦截「访问已移除角色」的 get_StackTrace 黑洞
                try
                {
                    var spGet = AccessTools.Property(typeof(Character), "SimPosition")?.GetGetMethod(true);
                    if (spGet == null)
                        spGet = AccessTools.Method(typeof(Character), "get_SimPosition");
                    if (spGet != null)
                    {
                        _harmony.Patch(spGet, prefix: new HarmonyMethod(
                            AccessTools.Method(typeof(StatusThrottlePlugin), nameof(SimPositionGuardPrefix))));
                        Diag2("探针 | Character.get_SimPosition 已拦截（抑制 get_StackTrace）");
                    }
                    else Diag2("探针 | Character.get_SimPosition 未找到");
                }
                catch (Exception ex) { Diag2("探针 | SimPosition 挂载异常: " + ex.Message); }

                // ---- 以下探针只在 diag=2 时挂载（正常游戏不需要，纯调查用）----
                if (_diagLevel >= 2)
                {
                // GameSession 内部拆分：UpdateProjSpecific / Mission.Update / GameMode.Update
                try
                {
                    int sub = 0;
                    var proj = AccessTools.Method(typeof(GameSession), "UpdateProjSpecific", new[] { typeof(float) });
                    if (proj != null)
                    {
                        _harmony.Patch(proj,
                            prefix: new HarmonyMethod(AccessTools.Method(typeof(StatusThrottlePlugin), nameof(ProjPrefix))),
                            postfix: new HarmonyMethod(AccessTools.Method(typeof(StatusThrottlePlugin), nameof(ProjPostfix))));
                        sub++;
                    }
                    var mis = AccessTools.Method(typeof(Mission), "Update", new[] { typeof(float) });
                    if (mis != null)
                    {
                        _harmony.Patch(mis,
                            prefix: new HarmonyMethod(AccessTools.Method(typeof(StatusThrottlePlugin), nameof(MissionPrefix))),
                            postfix: new HarmonyMethod(AccessTools.Method(typeof(StatusThrottlePlugin), nameof(MissionPostfix))));
                        sub++;
                    }
                    var gmod = AccessTools.Method(typeof(GameMode), "Update", new[] { typeof(float) });
                    if (gmod != null)
                    {
                        _harmony.Patch(gmod,
                            prefix: new HarmonyMethod(AccessTools.Method(typeof(StatusThrottlePlugin), nameof(GameModePrefix))),
                            postfix: new HarmonyMethod(AccessTools.Method(typeof(StatusThrottlePlugin), nameof(GameModePostfix))));
                        sub++;
                    }
                    Diag2("探针 | GameSession 子项计时已挂 " + sub + "/3 个");
                }
                catch (Exception ex) { Diag2("探针 | GameSession 子项挂载异常: " + ex.Message); }

                // EventManager.Update 计时：5~6 秒周期的 70ms 头号嫌疑
                try
                {
                    var evUpd = AccessTools.Method(typeof(EventManager), "Update", new[] { typeof(float) });
                    if (evUpd != null)
                    {
                        _harmony.Patch(evUpd,
                            prefix: new HarmonyMethod(
                                AccessTools.Method(typeof(StatusThrottlePlugin), nameof(EventMgrPrefix))),
                            postfix: new HarmonyMethod(
                                AccessTools.Method(typeof(StatusThrottlePlugin), nameof(EventMgrPostfix))));
                        Diag2("探针 | EventManager.Update 计时已挂");
                    }
                    else Diag2("探针 | EventManager.Update 未找到");
                }
                catch (Exception ex) { Diag2("探针 | EventManager 挂载异常: " + ex.Message); }

                // GameSession.Update 计时：包住 Mission/GameMode/EventManager
                try
                {
                    var gsUpd = AccessTools.Method(typeof(GameSession), "Update", new[] { typeof(float) });
                    if (gsUpd != null)
                    {
                        _harmony.Patch(gsUpd,
                            prefix: new HarmonyMethod(
                                AccessTools.Method(typeof(StatusThrottlePlugin), nameof(SessionPrefix))),
                            postfix: new HarmonyMethod(
                                AccessTools.Method(typeof(StatusThrottlePlugin), nameof(SessionPostfix))));
                        Diag2("探针 | GameSession.Update 计时已挂");
                    }
                    else Diag2("探针 | GameSession.Update 未找到");
                }
                catch (Exception ex) { Diag2("探针 | GameSession 挂载异常: " + ex.Message); }

                // LuaCs 事件分发计时：挂 EventService 里所有 Call(string, object[]) 重载
                try
                {
                    int hooked = 0;
                    foreach (var lm in typeof(Barotrauma.LuaCs.EventService).GetMethods(
                        System.Reflection.BindingFlags.Instance |
                        System.Reflection.BindingFlags.Public |
                        System.Reflection.BindingFlags.NonPublic))
                    {
                        if (lm.Name != "Call") continue;
                        var ps = lm.GetParameters();
                        if (ps.Length != 2) continue;
                        if (ps[0].ParameterType != typeof(string)) continue;
                        try
                        {
                            _harmony.Patch(lm,
                                prefix: new HarmonyMethod(
                                    AccessTools.Method(typeof(StatusThrottlePlugin), nameof(LuaEventPrefix))),
                                postfix: new HarmonyMethod(
                                    AccessTools.Method(typeof(StatusThrottlePlugin), nameof(LuaEventPostfix))));
                            hooked++;
                        }
                        catch { }
                    }
                    Diag2("探针 | LuaCs.EventService.Call 计时已挂 " + hooked + " 个");
                }
                catch (Exception ex) { Diag2("探针 | Lua 事件计时挂载异常: " + ex.Message); }

                // LightComponent.Update 计时：验证「灯光组件」在 Item.Update 里占多少
                var lightUpd = AccessTools.Method(typeof(Barotrauma.Items.Components.LightComponent), "Update",
                    new[] { typeof(float), typeof(Camera) });
                if (lightUpd != null)
                {
                    try
                    {
                        _harmony.Patch(lightUpd,
                            prefix: new HarmonyMethod(
                                AccessTools.Method(typeof(StatusThrottlePlugin), nameof(LightUpdatePrefix))),
                            postfix: new HarmonyMethod(
                                AccessTools.Method(typeof(StatusThrottlePlugin), nameof(LightUpdatePostfix))));
                        Diag2("探针 | LightComponent.Update 计时已挂");
                    }
                    catch (Exception ex) { Diag2("探针 | LightComponent 挂载异常: " + ex.Message); }
                }
                else Diag2("探针 | LightComponent.Update 未找到");
                }

                Diag2("探针 | Item/Hull Update 已挂 " + _itemHullPatched + " 个");
            }
            catch (Exception e)
            {
                Diag2("探针 | Item/Hull 挂载失败: " + e.Message);
            }
        }

        private static bool ItemUpdateProbe(Item __instance, ref float deltaTime, out long __state)
        {
            __state = _diagLevel >= 1 ? Stopwatch.GetTimestamp() : 0;
            _itemUpdateCalls++;
            return ItemUpdatePrefix(__instance, ref deltaTime);
        }

        private static void ItemUpdateTimePostfix(Item __instance, long __state)
        {
            if (__state == 0) return;
            long d = Stopwatch.GetTimestamp() - __state;
            _tItem += d;
            _nItem++;

            // 物品清册：累计每个 Prefab 的 Update 次数（只加计数，零额外分配）
            try
            {
                if (__instance != null && __instance.Prefab != null)
                {
                    Identifier pk = __instance.Prefab.Identifier;
                    long pc;
                    _prefabUpdates.TryGetValue(pk, out pc);
                    _prefabUpdates[pk] = pc + 1;
                }
            }
            catch { }

            // 采样条件：本帧已经烧掉 30ms 以上（这才是真卡顿帧），
            // 不再依赖「上一帧是否卡顿」的跨帧状态（那会漏掉不连续的卡顿）。
            if (__instance == null) return;
            long elapsedMs = (Stopwatch.GetTimestamp() - _frameStartTicks) * 1000L / Stopwatch.Frequency;
            if (elapsedMs < 30L) return;
            try
            {
                Identifier key = default;
                if (__instance.Prefab != null) key = __instance.Prefab.Identifier;

                long t, c;
                if (_tickByType.TryGetValue(key, out t))
                {
                    _tickByType[key] = t + d;
                    _countByType.TryGetValue(key, out c);
                    _countByType[key] = c + 1;
                }
                else
                {
                    if (_typeOrder.Count >= 500) return;   // 上限保护
                    _tickByType[key] = d;
                    _countByType[key] = 1;
                    _typeOrder.Add(key);
                }
            }
            catch { }
        }
        private static void HullUpdatePrefix(out long __state)
        {
            __state = _diagLevel >= 1 ? Stopwatch.GetTimestamp() : 0;
            _hullUpdateCalls++;
        }

        private static void HullUpdateTimePostfix(long __state)
        {
            if (__state == 0) return;
            _tHull += Stopwatch.GetTimestamp() - __state;
            _nHull++;
        }

        private static string ItemHullSummary()
        {
            if (_itemHullPatched == 0) return "未挂";

            // 先取快照，再清零 —— 否则下面读到的永远是 0。
            long stackOwners = _stackOwnerUpdates;
            long stackIters = _stackMemberIters;
            int stackMax = _stackMaxSize;
            long inContainer = _itemInContainer;
            long onGround = _itemOnGround;
            int maxId = _itemContainerMaxId;
            bool probeReady = _stackProbeReady;

            // 清零放到这里（每个统计周期一次），
            // 而不是 GameMainUpdatePrefix 里（每帧一次）
            _stackOwnerUpdates = 0;
            _stackMemberIters = 0;
            _stackMaxSize = 0;
            _itemInContainer = 0;
            _itemOnGround = 0;
            _itemContainerMaxId = 0;

            // 堆叠同步：这 30 秒里跑了多少次、累计改写了多少个物理体
            string stackPart;
            if (!probeReady)
            {
                stackPart = " | 堆叠=探针未就绪";
            }
            else if (stackOwners == 0)
            {
                stackPart = " | 堆叠=未触发";
            }
            else
            {
                stackPart = string.Format(
                    " | 堆叠 owner={0} 次 成员={1} 个 最大={2}",
                    stackOwners, stackIters, stackMax);
            }

            // 容器内外分布：容器内的物品占 Item.Update 调用的几成
            string placePart;
            long total = inContainer + onGround;
            if (total == 0)
            {
                placePart = " | 位置=无数据";
            }
            else
            {
                placePart = string.Format(
                    " | 容器内={0}({1:F1}%) 地上={2} 最大ID={3}",
                    inContainer, inContainer * 100.0 / total,
                    onGround, maxId);
            }

            return string.Format("Item.Update={0} | Hull.Update={1}{2}{3}",
                _itemUpdateCalls, _hullUpdateCalls, stackPart, placePart);
        }

        // ---------- Affliction 探针 ----------
        // Affliction.Update 是 buff 系统的入口：每帧每个 Affliction 实例都会调。
        // 一个角色挂 10+ 个状态、船上 12 个角色 = 上百个实例 × 60 FPS。
        // 先量清楚它到底多少次，再决定要不要降频。
        private static long _affUpdateCalls;
        private static long _affApplyCalls;

        private static int _affPatched;

        // Affliction.Update 是 virtual，5 个子类（Psychosis/Bleeding/Husk/SpaceHerpes/
        // BuffDurationIncrease）都 override 了；子类内部会调 base.Update。
        // 只在最外层计时，避免同一实例算两次。
        [ThreadStatic] private static int _affDepth;

        private static void PatchAffliction()
        {
            if (_harmony == null) return;
            try
            {
                // ★ Affliction.Update 是 virtual，5 个子类都 override 了：
                //   AfflictionPsychosis / AfflictionBleeding / AfflictionHusk /
                //   AfflictionSpaceHerpes / BuffDurationIncrease
                //   只挂基类的话，这些子类的 Update 一次都统计不到（Aff 会一直是 0）。
                var affPrefix = new HarmonyMethod(
                    AccessTools.Method(typeof(StatusThrottlePlugin), nameof(AffUpdatePrefix)));
                var affPostfix = new HarmonyMethod(
                    AccessTools.Method(typeof(StatusThrottlePlugin), nameof(AffTimePostfix)));

                int affTried = 0;
                foreach (var t in typeof(Affliction).Assembly.GetTypes())
                {
                    try
                    {
                        if (!typeof(Affliction).IsAssignableFrom(t)) continue;
                        foreach (var m in t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                        {
                            if (m.Name != "Update") continue;
                            if (m.DeclaringType != t) continue;       // 只要自己声明的
                            if (m.GetParameters().Length != 3) continue;
                            affTried++;
                            try
                            {
                                _harmony.Patch(m, prefix: affPrefix, postfix: affPostfix);
                                _affPatched++;
                                Diag("探针 | patch 成功: " + t.Name + ".Update");
                            }
                            catch (Exception e2) { Diag("探针 | patch 失败: " + t.Name + ".Update → " + e2.Message); }
                        }
                    }
                    catch { }
                }
                Diag("探针 | Affliction.Update 处理完 | 扫描 " + affTried + " 个 | patch 成功 " + _affPatched + " 个");

                // ApplyStatusEffect（基类方法，只计数不计时）
                var apply = AccessTools.Method(typeof(Affliction), "ApplyStatusEffect");
                if (apply != null)
                {
                    _harmony.Patch(apply,
                        prefix: new HarmonyMethod(
                            AccessTools.Method(typeof(StatusThrottlePlugin), nameof(AffApplyPrefix))),
                        postfix: new HarmonyMethod(
                            AccessTools.Method(typeof(StatusThrottlePlugin), nameof(AffApplyPostfix))));
                    Diag("探针 | Affliction.ApplyStatusEffect 已挂（只计数）");
                }
            }
            catch (Exception e)
            {
                Diag2("探针 | Affliction 挂载失败: " + e.Message);
            }
        }

        private static void AffUpdatePrefix(out long __state)
        {
            __state = _diagLevel >= 1 ? Stopwatch.GetTimestamp() : 0;
            if (_affDepth == 0) { _affUpdateCalls++; _nAff++; }
            _affDepth++;
        }

        // ApplyStatusEffect 只计数，不计时 —— 否则会污染 _tAff（归因行里的 Aff 应只反映 Update）
        private static void AffApplyPrefix()
        {
            _affApplyCalls++;
        }

        private static void AffApplyPostfix() { }

        private static void AffTimePostfix(long __state)
        {
            if (_affDepth > 0) _affDepth--;
            if (__state == 0) return;    // diag 关闭
            if (_affDepth > 0) return;   // 子类 → base 的嵌套调用，内层不计时
            _tAff += Stopwatch.GetTimestamp() - __state;
        }

        private static void CharUpdateTimePrefix(out long __state)
        {
            __state = _diagLevel >= 1 ? Stopwatch.GetTimestamp() : 0;
            if (_charDepth == 0) _nChar++;   // 只在最外层计数
            _charDepth++;
        }

        private static void CharUpdateTimePostfix(Character __instance, long __state)
        {
            if (_charDepth > 0) _charDepth--;
            if (__state == 0) return;    // diag 关闭
            // 嵌套调用（AICharacter.Update → base.Update）内层不计时，外层会算总时长
            if (_charDepth > 0) return;

            long d = Stopwatch.GetTimestamp() - __state;
            _tChar += d;

            // 只在本帧已超 30ms 时按物种采样，正常帧零额外开销
            if (__instance == null) return;
            long elapsedMs = (Stopwatch.GetTimestamp() - _frameStartTicks) * 1000L / Stopwatch.Frequency;
            if (elapsedMs < 30L) return;

            try
            {
                Identifier sp = default;
                try { sp = __instance.SpeciesName; } catch { }

                long t, c;
                if (_charTickBySpecies.TryGetValue(sp, out t))
                {
                    _charTickBySpecies[sp] = t + d;
                    _charCountBySpecies.TryGetValue(sp, out c);
                    _charCountBySpecies[sp] = c + 1;
                }
                else
                {
                    if (_charSpeciesOrder.Count >= 200) return;
                    _charTickBySpecies[sp] = d;
                    _charCountBySpecies[sp] = 1;
                    _charSpeciesOrder.Add(sp);
                }
            }
            catch { }
        }

        // ---------- Character.ApplyStatusEffects 帧节流 ----------
        // 返回 false = 跳过本次执行（Harmony 直接跳过原方法）
        /// <summary>
        /// StatusEffect.UpdateAll 帧节流。
        ///
        /// UpdateAll(float deltaTime) 是 static 方法，由 GameMain.Update 每帧调用，
        /// 内部遍历 StatusEffect.DurationList（全部生效中的持续效果）。
        ///
        /// 累积模式：跳过的帧把 deltaTime 存进 _seAccum，轮到时一次性交给原方法。
        /// 这样燃烧/出血/中毒的总伤害不变，只是结算粒度粗了 N 帧（50ms × N）。
        /// </summary>
        private static bool StatusEffectUpdateAllPrefix(ref float deltaTime)
        {
            if (_seInterval <= 1) return true;   // 关闭

            _seAccum += deltaTime;

            if ((_gameFrame % _seInterval) != 0)
            {
                _seSkip++;
                return false;
            }

            deltaTime = _seAccum;
            _seAccum = 0f;
            _seRun++;
            return true;
        }

        private static bool ApplyStatusEffectsThrottlePrefix(Character __instance, ref float deltaTime)
        {
            if (_applyThrottle <= 1) return true;
            if (__instance == null) return true;
            if (deltaTime <= 0f) return true;

            // 多人：只让权威（服务端 / 主机）降频。
            // 纯客户端降频只会让本地显示慢于服务端，ClientRead 会覆盖回来，
            // 白白多一次偏差，没有任何性能收益（服务端才是结算方）。
            if (!IsAuthority()) return true;

            try
            {
                // 紧急状态一律不节流：状态效果必须实时
                if (__instance.IsDead) return true;
                if (__instance.InPressure) return true;
                if (__instance.IsPlayer) return true;
                if (__instance == Character.Controlled) return true;
                if (__instance.HasSelectedAnyItem) return true;
                if (__instance.SelectedCharacter != null) return true;
                try { if (__instance.HealthPercentage < 0.5f) return true; } catch { }

                // 移动中的角色保持实时
                // 速度放行阈值：原先是 0.15，太低 —— 任何活着的怪物正常游动都超过它，
                // 实测克苏鲁因为「移动中」被永久放行，applyInterval 对它的
                // ApplyStatusEffects（3.25~5.34ms/次）完全没生效。
                // 2.0 只放过真正的快速移动（被水冲、爆炸推飞）。
                try
                {
                    var body = __instance.AnimController?.Collider;
                    if (body != null)
                    {
                        float vx = body.LinearVelocity.X, vy = body.LinearVelocity.Y;
                        if (Math.Abs(vx) > 2.0f || Math.Abs(vy) > 2.0f) return true;
                    }
                }
                catch { }

                bool run = (_gameFrame % _applyThrottle) == 0;
                var st = _applyState.GetOrCreateValue(__instance);

                if (!run)
                {
                    st.PendingDt += deltaTime;   // 跳过的 dt 先存着
                    _applyThrottleSkip++;
                    return false;
                }

                if (st.PendingDt > 0f)
                {
                    deltaTime += st.PendingDt;   // 下次执行时补进去
                    st.PendingDt = 0f;
                }
                st.LastRunFrame = _gameFrame;
                _applyThrottleRun++;
                return true;
            }
            catch { return true; }   // 出错一律放行
        }

        // ---------- Character.UpdateProjSpecific 帧节流 ----------
        private static bool ProjSpecificThrottlePrefix(Character __instance)
        {
            if (_projThrottle <= 1) return true;
            if (__instance == null) return true;

            try
            {
                // 玩家本人和受控角色永远实时（HUD / 音效必须跟手）
                if (__instance.IsPlayer) return true;
                if (__instance == Character.Controlled) return true;

                // 死亡 / 加压 / 操作设备中不节流
                if (__instance.IsDead) return true;
                if (__instance.InPressure) return true;
                if (__instance.HasSelectedAnyItem) return true;
                if (__instance.SelectedCharacter != null) return true;

                // 移动中的不节流（动画看起来会怪）—— 阈值同样提到 2.0
                try
                {
                    var body = __instance.AnimController?.Collider;
                    if (body != null)
                    {
                        float vx = body.LinearVelocity.X, vy = body.LinearVelocity.Y;
                        if (Math.Abs(vx) > 2.0f || Math.Abs(vy) > 2.0f) return true;
                    }
                }
                catch { }

                return (_gameFrame % _projThrottle) == 0;
            }
            catch { return true; }
        }

        // ---------- 区块计时 ----------
        private static void BlkPrefix(out long __state)
        {
            __state = _diagLevel >= 1 ? Stopwatch.GetTimestamp() : 0;
        }

        private static void BlkPostfix(System.Reflection.MethodBase __originalMethod, long __state,
                                      object __instance, bool __runOriginal)
        {
            // diag=0 时完全不进（Prefix 那边已经把 __state 置 0），
            // 否则下面每次都要拼 key 字符串 —— 18 个区块方法在热路径上，开销很大。
            if (__state == 0) return;

            // __runOriginal=false 说明被别的 Prefix 拦了（如 ApplyStatusEffects 节流），
            // 原方法没执行。这种情况下计入会严重拉低单次均值，所以直接丢弃。
            if (!__runOriginal) return;

            long d = Stopwatch.GetTimestamp() - __state;
            try
            {
                string key = __originalMethod.DeclaringType.Name + "." + __originalMethod.Name;

                // 按物种拆分，便于看出「克苏鲁自己贵还是人类贵」。
                //
                // 只有 Character 层的方法能直接拿到 __instance as Character；
                // CharacterHealth / AIController / Affliction 的实例要通过引用反查，
                // 否则这几类的耗时全部混在全局统计里 —— 实测 Cthulhu 单次 7.53ms
                // 里只有 26% 能归因，剩下 73% 就是因为这个盲点。
                Character ch = __instance as Character;
                if (ch == null)
                {
                    var h = __instance as CharacterHealth;
                    if (h != null) { try { ch = h.Character; } catch { } }
                }
                if (ch == null)
                {
                    var ac = __instance as AIController;
                    if (ac != null) { try { ch = ac.Character; } catch { } }
                }
                if (ch == null)
                {
                    var af = __instance as Affliction;
                    if (af != null) { try { ch = af.Source; } catch { } }
                }

                if (ch != null)
                {
                    string sp = null;
                    try { sp = ch.SpeciesName.ToString(); } catch { }
                    if (!string.IsNullOrEmpty(sp) && sp.Length <= 16)
                        key = sp + "|" + key;
                }

                long t, c;
                if (_blkTick.TryGetValue(key, out t))
                {
                    _blkTick[key] = t + d;
                    _blkCount.TryGetValue(key, out c);
                    _blkCount[key] = c + 1;
                }
                else
                {
                    if (_blkOrder.Count >= 160) return;
                    _blkTick[key] = d;
                    _blkCount[key] = 1;
                    _blkOrder.Add(key);
                }
            }
            catch { }
        }

        private static void DumpBlockStats()
        {
            try
            {
                if (_blkOrder.Count == 0) return;
                double freq = (double)Stopwatch.Frequency;

                var picked = new List<KeyValuePair<string, long>>(_blkTick.Count);
                foreach (var kv in _blkTick) picked.Add(kv);
                picked.Sort((a, b) => b.Value.CompareTo(a.Value));

                int show = Math.Min(8, picked.Count);
                var sb = new System.Text.StringBuilder(400);
                sb.Append("  区块 | ");
                for (int i = 0; i < show; i++)
                {
                    if (i > 0) sb.Append(", ");
                    long c;
                    _blkCount.TryGetValue(picked[i].Key, out c);
                    double ms = picked[i].Value * 1000.0 / freq;
                    double per = c > 0 ? ms / c : 0;
                    string nm = picked[i].Key;
                    if (nm.Length > 30) nm = nm.Substring(0, 30);
                    sb.Append(nm).Append('=').Append(ms.ToString("F1")).Append("ms(")
                      .Append(c).Append("次/").Append(per.ToString("F2")).Append("ms)");
                }
                Diag(sb.ToString());

                _blkTick.Clear();
                _blkCount.Clear();
                _blkOrder.Clear();
            }
            catch { }
        }

        private static void DrawTimePrefix(out long __state)
        {
            _tDraw = 0;                 // 每帧 Draw 从这里重新计时（清零点必须在这里，不能在 Update 里）
            _nDraw = 0;
            __state = _diagLevel >= 1 ? Stopwatch.GetTimestamp() : 0;
            _nDraw++;
        }

        private static void DrawTimePostfix(long __state)
        {
            if (__state == 0) return;
            _tDraw += Stopwatch.GetTimestamp() - __state;
        }

        private static string AffSummary()
        {
            if (_affPatched == 0) return "未挂";
            return string.Format("Affliction.Update={0} | ApplyStatusEffect={1}",
                _affUpdateCalls, _affApplyCalls);
        }

        private static string NearbySummary()
        {
            if (_nearbyPatched == 0) return "未挂";
            var sb = new StringBuilder();
            sb.Append(string.Format("调用={0} | Range>0={1} | 产出对象={2}",
                _nearbyCalls, _nearbyPositive, _nearbyYielded));
            if (_nearbyByRange.Count > 0)
            {
                sb.Append(" | Range分布: ");
                var parts = new List<string>();
                foreach (var kv in _nearbyByRange.OrderByDescending(x => x.Value))
                {
                    parts.Add(kv.Key + "=" + kv.Value);
                }
                sb.Append(string.Join(", ", parts.ToArray()));
            }
            return sb.ToString();
        }

        // ---------- 读配置（与 AILod 共享 AILod.cfg）----------
        private static void LoadConfig()
        {
            try
            {
                if (string.IsNullOrEmpty(_diagPath)) return;
                if (string.IsNullOrEmpty(_cfgPath))
                {
                    _cfgPath = Path.Combine(Path.GetDirectoryName(_diagPath), "AILod.cfg");
                }
                if (!File.Exists(_cfgPath)) return;

                try { _cfgWriteTime = File.GetLastWriteTime(_cfgPath); } catch { }

                foreach (var raw in File.ReadAllLines(_cfgPath))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim();
                    string val = line.Substring(eq + 1).Trim();

                    if (key.Equals("statusMode", StringComparison.OrdinalIgnoreCase))
                    {
                        if (int.TryParse(val, out int m)) _mode = Math.Max(0, Math.Min(2, m));
                        else if (val.Equals("safe", StringComparison.OrdinalIgnoreCase)) _mode = 0;
                        else if (val.Equals("medium", StringComparison.OrdinalIgnoreCase)) _mode = 1;
                        else if (val.Equals("aggressive", StringComparison.OrdinalIgnoreCase)) _mode = 2;
                    }
                    else if (key.Equals("statusThrottle", StringComparison.OrdinalIgnoreCase))
                    {
                        if (float.TryParse(val, out float t)) _throttle = Math.Max(0.1f, t);
                    }
                    else if (key.Equals("statusMinRespect", StringComparison.OrdinalIgnoreCase))
                    {
                        if (float.TryParse(val, out float r)) _minRespect = Math.Max(0.1f, r);
                    }
                    else if (key.Equals("itemSpread", StringComparison.OrdinalIgnoreCase))
                    {
                        int sp;
                        if (int.TryParse(val, out sp))
                        {
                            int newSpread = (sp == 2 || sp == 4 || sp == 8 || sp == 16) ? sp : 0;
                            // 分桶数变了，旧的分桶结果就无效了 —— 必须清，
                            // 否则物品还留在旧桶里，新桶永远轮不到它。
                            if (newSpread != _itemSpread)
                            {
                                _itemSpread = newSpread;
                                if (_itemArraysReady)
                                {
                                    for (int i = 0; i < ItemIdSlots; i++) _itemBucketById[i] = 0;
                                }
                            }
                        }
                    }
                    else if (key.Equals("itemSpreadAccum", StringComparison.OrdinalIgnoreCase))
                    {
                        int ac;
                        if (int.TryParse(val, out ac))
                        {
                            int newAccum = (ac == 0) ? 0 : 1;
                            // 只在值真的变化时才清缓存。
                            // 原来是无条件清 —— 只要 cfg 被 touch 过一次，
                            // LoadConfig 就把 65536 个判定槽位全部重置为 -1，
                            // 统计时读到 关键设备=0（实际有 5000 多个）。
                            // 而且每次重置后所有物品都要重新判定一遍。
                            if (newAccum != _itemSpreadAccum)
                            {
                                _itemSpreadAccum = newAccum;
                                if (_itemArraysReady)
                                {
                                    for (int i = 0; i < ItemIdSlots; i++)
                                    {
                                        _itemCriticalById[i] = -1;
                                        _itemBucketById[i] = 0;
                                        _itemAccumById[i] = 0f;
                                    }
                                }
                            }
                        }
                    }
                    else if (key.Equals("projInterval", StringComparison.OrdinalIgnoreCase))
                    {
                        // Character.UpdateProjSpecific 帧节流：0/1 = 关闭，N = 每 N 帧一次
                        int pi;
                        if (int.TryParse(val, out pi)) _projThrottle = Math.Max(0, Math.Min(8, pi));
                    }
                    else if (key.Equals("applyInterval", StringComparison.OrdinalIgnoreCase))
                    {
                        // Character.ApplyStatusEffects 帧节流：0/1 = 关闭，N = 每 N 帧一次
                        int ai2;
                        if (int.TryParse(val, out ai2)) _applyThrottle = Math.Max(0, Math.Min(16, ai2));
                    }
                    else if (key.Equals("seInterval", StringComparison.OrdinalIgnoreCase))
                    {
                        // StatusEffect.UpdateAll 帧节流：0/1 = 关闭，N = 每 N 帧一次
                        int se;
                        if (int.TryParse(val, out se))
                        {
                            int nse = Math.Max(0, Math.Min(8, se));
                            if (nse != _seInterval)
                            {
                                _seInterval = nse;
                                _seAccum = 0f;   // 切换时清掉残留累积
                            }
                        }
                    }
                    else if (key.Equals("lightShadowOff", StringComparison.OrdinalIgnoreCase))
                    {
                        int v;
                        if (int.TryParse(val, out v))
                        {
                            int nv = (v == 0) ? 0 : 1;
                            if (nv != _lightShadowOff)
                            {
                                _lightShadowOff = nv;
                                _lightSweepForce = 1;   // 立刻扫一次，别等 30 秒
                                _lightSweepTick = 0;
                            }
                        }
                    }
                    else if (key.Equals("lightBehindOff", StringComparison.OrdinalIgnoreCase))
                    {
                        int v;
                        if (int.TryParse(val, out v))
                        {
                            int nv = (v == 0) ? 0 : 1;
                            if (nv != _lightBehindOff)
                            {
                                _lightBehindOff = nv;
                                _lightSweepForce = 1;
                                _lightSweepTick = 0;
                            }
                        }
                    }
                    else if (key.Equals("visibleLightLimit", StringComparison.OrdinalIgnoreCase))
                    {
                        // 0 = 不干预；16~512 = 参与光照贴图计算的光源上限
                        int v;
                        if (int.TryParse(val, out v)) _visibleLightLimitSet = (v <= 0) ? 0 : Math.Min(512, v);
                    }
                    else if (key.Equals("particleLimit", StringComparison.OrdinalIgnoreCase))
                    {
                        // 0 = 不干预；16~5000 = 粒子总数上限
                        int v;
                        if (int.TryParse(val, out v)) _particleLimitSet = (v <= 0) ? 0 : Math.Min(5000, v);
                    }
                    else if (key.Equals("adaptiveQuality", StringComparison.OrdinalIgnoreCase))
                    {
                        // 0 = 关；1 = 柔性自适应（卡了自动降质，流畅了自动升回）
                        int v;
                        if (int.TryParse(val, out v))
                        {
                            int nv = (v == 0) ? 0 : 1;
                            if (nv != _adaptiveQuality)
                            {
                                _adaptiveQuality = nv;
                                _aqIdx = 0;
                                _aqCount = 0;
                                _aqBaseCaptured = false;   // 重开时重新抓基线
                            }
                        }
                    }
                    else if (key.Equals("statusEnabled", StringComparison.OrdinalIgnoreCase))
                    {
                        bool b;
                        if (bool.TryParse(val, out b)) _enabled = b;
                    }
                    else if (key.Equals("behaviorExempt", StringComparison.OrdinalIgnoreCase))
                    {
                        // 1=可手持/武器/弹丸/引信/推进器 的效果永不节流（默认开）
                        // 0=关掉，恢复成纯关键词黑名单（帧率会再高一点，但射速/引信有风险）
                        int be;
                        if (int.TryParse(val, out be)) _behaviorExemptOn = be != 0;
                    }
                    else if (key.Equals("modAttrib", StringComparison.OrdinalIgnoreCase))
                    {
                        // 1=启用模组级耗时归因（会额外挂最多 120 个 patch，只在排查时开）
                        int ma;
                        if (int.TryParse(val, out ma)) _modAttribOn = ma != 0;
                    }
                    else if (key.Equals("itemsCacheTtl", StringComparison.OrdinalIgnoreCase))
                    {
                        float ttl;
                        if (float.TryParse(val, out ttl))
                        {
                            try { LAPA.GetItemsCachePlugin.SetTtl(ttl); } catch { }
                        }
                    }
                    else if (key.Equals("diag", StringComparison.OrdinalIgnoreCase))
                    {
                        // 0=关 1=基础(默认) 2=全量。2 会明显增加日志量与磁盘 IO
                        int dg;
                        if (int.TryParse(val, out dg)) _diagLevel = Math.Max(0, Math.Min(2, dg));
                    }
                    else if (key.Equals("payloadExempt", StringComparison.OrdinalIgnoreCase))
                    {
                        // 1=带 Affliction / Explosion 的效果永不节流（默认开，防每秒伤害被拖慢）
                        int pe;
                        if (int.TryParse(val, out pe)) _payloadExemptOn = pe != 0;
                    }
                }
            }
            catch (Exception e)
            {
                LuaCsLogger.LogError("[LAPA-StatusThrottle] 读配置失败: " + e.Message);
            }
        }

        /// <summary>每 5 秒检查一次配置文件是否被改过，变了就重载（AILod 也是这个节奏）。</summary>
        /// <summary>
        /// 启动配置文件监视器。事件回调只置脏标记，真正的重载在主线程的 Maintain 里做，
        /// 避免在 watcher 的工作线程上碰游戏状态。
        /// </summary>
        private static void StartCfgWatcher()
        {
            if (_cfgWatcher != null) return;
            if (string.IsNullOrEmpty(_cfgPath)) return;

            try
            {
                string dir = Path.GetDirectoryName(_cfgPath);
                string file = Path.GetFileName(_cfgPath);
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;

                _cfgWatcher = new FileSystemWatcher(dir, file);
                _cfgWatcher.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName;
                _cfgWatcher.EnableRaisingEvents = true;

                FileSystemEventHandler onChange = delegate (object s, FileSystemEventArgs e)
                {
                    _cfgDirty = 1;
                    try { _cfgDirtyAt = (float)_clock.Elapsed.TotalSeconds; } catch { }
                };

                _cfgWatcher.Changed += onChange;
                _cfgWatcher.Created += onChange;

                Diag("配置监视 | 已启动 FileSystemWatcher → " + _cfgPath);
            }
            catch (Exception e)
            {
                Diag("配置监视 | 启动失败（回退到轮询）: " + e.Message);
                _cfgWatcher = null;
            }
        }

        private static void CheckCfgReload(float now)
        {
            // 快路径：FileSystemWatcher 报过变化 → 等 300ms 防抖后立刻重载。
            // 300ms 是因为 Lua 的 SaveCfg 可能分两次写（先 truncate 再写内容），
            // 太早读会读到空文件。
            if (_cfgDirty != 0 && (now - _cfgDirtyAt) >= 0.3f)
            {
                _cfgDirty = 0;
                _lastCfgCheck = now;
                ReloadCfgNow("watcher");
                return;
            }

            // 慢路径：兜底轮询，60 秒一次。
            // watcher 正常工作时这条永不触发；某些环境（网络盘、被安全软件
            // 拦截事件）watcher 可能收不到事件，靠它保底。
            if (now - _lastCfgCheck < 60f) return;
            _lastCfgCheck = now;
            ReloadCfgNow("poll");
        }

        /// <summary>
        /// 真正执行重载。两条路径（watcher / 轮询）共用。
        /// </summary>
        private static void ReloadCfgNow(string source)
        {
            try
            {
                if (string.IsNullOrEmpty(_cfgPath) || !File.Exists(_cfgPath)) return;
                DateTime wt = File.GetLastWriteTime(_cfgPath);
                if (wt == _cfgWriteTime) return;

                _cfgWriteTime = wt;

                int oldMode = _mode;
                LoadConfig();
                Diag(string.Format("配置热重载 | 来源={0} | 模式 {1} -> {2}",
                    source, oldMode, _mode));
                if (oldMode != _mode)
                {
                    LuaCsLogger.Log(string.Format(
                        "[LAPA-StatusThrottle] 配置已重载 | 模式={0}({1}) | 阈值={2:F2}s | 节流={3:F2}s",
                        ModeName(), _mode, _minRespect, _throttle));
                }
            }
            catch { }
        }

        private static string ModeName()
        {
            switch (_mode)
            {
                case 0: return "安全";
                case 1: return "中等";
                case 2: return "强力";
                default: return "未知(" + _mode + ")";
            }
        }

        // ---------- 反射探测 ----------
        private static void ProbeFields()
        {
            try
            {
                var type = typeof(StatusEffect);
                var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                var fields = type.GetFields(flags);

                _intervalField = fields.FirstOrDefault(f =>
                    f.Name.Equals("interval", StringComparison.OrdinalIgnoreCase));
                if (_intervalField == null)
                {
                    _intervalField = fields.FirstOrDefault(f =>
                        f.Name.IndexOf("interval", StringComparison.OrdinalIgnoreCase) >= 0);
                }
                _typeField = fields.FirstOrDefault(f =>
                    f.Name.Equals("type", StringComparison.OrdinalIgnoreCase));
                if (_typeField == null)
                {
                    _typeProp = type.GetProperty("Type", flags);
                }

                _identField = fields.FirstOrDefault(f =>
                    f.Name.Equals("Identifier", StringComparison.OrdinalIgnoreCase));
                _rangeProp = type.GetProperty("Range", flags);
                _targetTypesProp = type.GetProperty("TargetTypes", flags);
                _afflictionsProp = type.GetProperty("Afflictions", flags);
            }
            catch (Exception e)
            {
                LuaCsLogger.LogError("[LAPA-StatusThrottle] 探测字段失败: " + e.Message);
            }
        }

        // ---------- Patch ----------
        private static void PatchAll()
        {
            if (_harmony == null) return;
            try
            {
                var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                var prefix = new HarmonyMethod(
                    AccessTools.Method(typeof(StatusThrottlePlugin), nameof(Prefix)));

                foreach (var m in typeof(StatusEffect).GetMethods(flags))
                {
                    if (m.Name != "Apply") continue;
                    try
                    {
                        _harmony.Patch(m, prefix: prefix);
                        _patchedCount++;
                    }
                    catch (Exception e)
                    {
                        LuaCsLogger.LogError(string.Format(
                            "[LAPA-StatusThrottle] patch Apply 重载失败 ({0}): {1}",
                            m.GetParameters().Length, e.Message));
                    }
                }
            }
            catch (Exception e)
            {
                LuaCsLogger.LogError("[LAPA-StatusThrottle] PatchAll 失败: " + e.Message);
            }
        }

        // ---------- 签名 ----------
        private static string BuildSignature(StatusEffect se, Entity entity)
        {
            string cacheKey = se.GetHashCode().ToString() + "|" + (entity != null ? entity.GetHashCode() : 0).ToString();
            string cached;
            if (_sigCache.TryGetValue(cacheKey, out cached)) return cached;

            string id = null, typeName = null, targets = null, owner = null;
            float rng = 0f, iv = 0f;

            try
            {
                if (_identField != null)
                {
                    object raw = _identField.GetValue(se);
                    if (raw != null)
                    {
                        string s = raw.ToString();
                        if (!string.IsNullOrEmpty(s) && s != "None") id = s;
                    }
                }
            }
            catch { }

            try
            {
                object tv = _typeField != null
                    ? _typeField.GetValue(se)
                    : (_typeProp != null ? _typeProp.GetValue(se) : null);
                if (tv != null) typeName = tv.ToString();
            }
            catch { }

            try
            {
                if (_rangeProp != null)
                {
                    object r = _rangeProp.GetValue(se);
                    if (r is float f) rng = f;
                }
            }
            catch { }

            try
            {
                if (_intervalField != null)
                {
                    object r = _intervalField.GetValue(se);
                    if (r is float f) iv = f;
                }
            }
            catch { }

            try
            {
                if (_targetTypesProp != null)
                {
                    object t = _targetTypesProp.GetValue(se);
                    if (t != null) targets = t.ToString();
                }
            }
            catch { }

            // 持有者：物品名 / 生物名，这是最关键的「这是谁的效果」
            // 三级兜底：Prefab.Identifier → Name → 类型名
            try
            {
                if (entity != null)
                {
                    Item item = entity as Item;
                    if (item != null)
                    {
                        string nm = null;
                        try { if (item.Prefab != null) nm = item.Prefab.Identifier.ToString(); } catch { }
                        if (string.IsNullOrEmpty(nm)) { try { nm = item.Name; } catch { } }
                        owner = "Item[" + (string.IsNullOrEmpty(nm) ? "?" : nm) + "]";
                    }
                    else
                    {
                        Character ch = entity as Character;
                        if (ch != null)
                        {
                            string sp = null;
                            try { sp = ch.SpeciesName.ToString(); } catch { }
                            if (string.IsNullOrEmpty(sp)) { try { sp = ch.Name; } catch { } }
                            owner = "Char[" + (string.IsNullOrEmpty(sp) ? "?" : sp) + "]";
                        }
                        else
                        {
                            // Structure / Hull / LevelObject / 其它：用类型名 + Entity.ID（注意 ID 是字段）
                            string tn = entity.GetType().Name;
                            string extra = null;
                            try
                            {
                                var idField = entity.GetType().GetField("ID",
                                    BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                                if (idField != null)
                                {
                                    object v = idField.GetValue(entity);
                                    if (v != null) extra = "#" + v.ToString();
                                }
                            }
                            catch { }
                            owner = tn + (string.IsNullOrEmpty(extra) ? "" : extra);
                        }
                    }
                }
            }
            catch { }

            // id 拿不到时，用 Afflictions 里第一个 affliction 兜底（能看出是「燃烧」还是「中毒」）
            if (string.IsNullOrEmpty(id))
            {
                try
                {
                    if (_afflictionsProp != null)
                    {
                        object list = _afflictionsProp.GetValue(se);
                        var ie = list as System.Collections.IEnumerable;
                        if (ie != null)
                        {
                            foreach (var a in ie)
                            {
                                if (a == null) continue;
                                string an = null;
                                try
                                {
                                    var ap = a.GetType().GetProperty("Identifier",
                                        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                                    if (ap != null)
                                    {
                                        object av = ap.GetValue(a, null);
                                        if (av != null) an = av.ToString();
                                    }
                                }
                                catch { }
                                if (string.IsNullOrEmpty(an)) { try { an = a.ToString(); } catch { } }
                                if (!string.IsNullOrEmpty(an) && an != "None") { id = "aff:" + an; }
                                break;
                            }
                        }
                    }
                }
                catch { }
            }

            string sig = string.Format("owner={0,-34} type={1,-14} range={2,5:F0} target={3,-30} interval={4:F2} id={5}",
                owner ?? "(未知)", typeName ?? "?", rng, targets ?? "?", iv, id ?? "-");

            if (_sigCache.Count < 4000) _sigCache[cacheKey] = sig;
            return sig;
        }

        // 这些是「一次性事件」类型，节流会破坏游戏逻辑，永远放行
        private static readonly string[] _eventOnlyTypes = new[]
        {
            "OnUse", "OnSecondaryUse", "OnFailure", "OnBroken", "OnSevered",
            "OnDeath", "OnImpact", "OnExplosion", "OnDamaged", "OnKilled",
            "OnItemTaken", "OnItemGiven", "OnProduced", "OnDropped"
        };

        private static bool IsEventOnlyType(string typeName)
        {
            if (string.IsNullOrEmpty(typeName)) return false;
            for (int i = 0; i < _eventOnlyTypes.Length; i++)
            {
                if (typeName.IndexOf(_eventOnlyTypes[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        /// <summary>签名里是否包含「设备黑名单」关键词（这些效果永远不节流）。</summary>
        private static bool IsNeverThrottleOwner(string sig)
        {
            if (string.IsNullOrEmpty(sig)) return false;
            for (int i = 0; i < _neverThrottleOwners.Length; i++)
            {
                if (sig.IndexOf(_neverThrottleOwners[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        /// <summary>按当前模式判断这个效果该不该节流。</summary>
        // ---------- 快速豁免与类型判定（零反射、零字符串分配）----------
        //
        // 背景：原 Prefix 每次调用都做两件事，在 314 万次/30 秒的量级下开销惊人：
        //   _intervalField.GetValue()      反射 + 装箱      ~80ns
        //   _typeProp.GetValue().ToString() 反射 + 分配字符串 ~280ns
        // 而 StatusEffect.Interval 是 public 字段、StatusEffect.Type 是 public
        // 属性且返回 ActionType 枚举 —— 直接访问即可，两者都接近 1ns。

        /// <summary>一次性事件类型：永不节流。用枚举比较，不碰字符串。</summary>
        private static bool IsEventOnlyActionType(ActionType at)
        {
            switch (at)
            {
                case ActionType.OnUse:
                case ActionType.OnPicked:
                case ActionType.OnSecondaryUse:
                case ActionType.OnFailure:
                case ActionType.OnBroken:   // 注意：OnDeath 与 OnBroken 同为 10，只能列一个
                case ActionType.OnSevered:
                case ActionType.OnImpact:
                case ActionType.OnDamaged:
                case ActionType.OnEating:
                case ActionType.OnOpen:
                case ActionType.OnClose:
                case ActionType.OnSpawn:
                case ActionType.OnSuccess:
                case ActionType.OnAbility:
                case ActionType.OnInserted:
                case ActionType.OnRemoved:
                case ActionType.OnDeconstructing:
                case ActionType.OnDeconstructed:
                case ActionType.OnTreatment:
                case ActionType.OnProduceSpawned:
                case ActionType.Undefined:
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>设备黑名单：按 Item.Prefab.Identifier.Value 匹配，零分配。</summary>
        private static bool IsNeverThrottleOwnerFast(Entity entity)
        {
            var item = entity as Item;
            if (item == null || item.Prefab == null) return false;
            string id;
            try { id = item.Prefab.Identifier.Value; } catch { return false; }
            if (string.IsNullOrEmpty(id)) return false;
            for (int i = 0; i < _neverThrottleOwners.Length; i++)
            {
                if (id.IndexOf(_neverThrottleOwners[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        private static bool ShouldThrottle(string sig, string typeStr)
        {
            // 模式 0（安全，默认）：只拦 Always，兼容所有 mod
            if (_mode <= 0)
            {
                return typeStr != null && typeStr.IndexOf("Always", StringComparison.Ordinal) >= 0;
            }

            // 一次性事件永远不拦
            if (IsEventOnlyType(typeStr)) return false;

            // 模式 2（强力）：除一次性事件外全拦
            // 注意：实测会让反应堆/泵/手电/潜水服全部失效，仅供极限测帧率用
            if (_mode >= 2) return true;

            // 模式 1（中等）：只拦 Always + OnActive，且排除设备黑名单
            //
            // 实测教训（20:33 那次）：
            //   OnWearing   —— 潜水服 EPSP 的 -50% 减伤全靠它每帧重新应用，
            //                  节流后减伤在空档期失效，等于没穿
            //   OnContaining—— 反应堆燃料检测、手电电池状态
            //   OnInserted  —— 弹匣计数、弹药状态
            // 这三类都是「状态持续生效」，性质等同 Always，不能碰。
            //
            // 只有 OnActive 里混着大量纯装饰品（opdeco_heater 之类），可以安全降频。
            if (typeStr == null) return false;
            bool isAlways   = typeStr.IndexOf("Always", StringComparison.Ordinal) >= 0;
            bool isOnActive = typeStr.IndexOf("OnActive", StringComparison.Ordinal) >= 0;
            if (!isAlways && !isOnActive) return false;

            if (IsNeverThrottleOwner(sig)) return false;
            return true;
        }

        // ---------- Prefix ----------
        // 注意：参数名必须和原方法一致，Harmony 按名绑定
        private static bool Prefix(StatusEffect __instance, Entity entity)
        {
            if (__instance == null) return true;

            _calls++;

            // 低频维护：配置热重载 + 30 秒统计输出。
            // 用计数器降频，避免每次调用都算 Stopwatch.Elapsed（TimeSpan 构造不便宜）。
            if ((_calls & 255) == 0) Maintain();

            try
            {
                if (!_enabled) return true;

                // 直接字段访问：StatusEffect.Interval 是 public 字段，不需要反射。
                float iv = __instance.Interval;

                // 长间隔交给引擎自己控频
                if (iv >= _minRespect) return true;

                // 直接属性访问：StatusEffect.Type 是 public 属性，返回 ActionType 枚举。
                // 原来走 _typeProp.GetValue() + .ToString()，每次约 280ns。
                ActionType at = __instance.Type;

                bool wantThrottle;
                if (_mode <= 0)
                {
                    // 模式 0（安全）：只拦 Always
                    wantThrottle = (at == ActionType.Always);
                }
                else if (_mode >= 2)
                {
                    // 模式 2（强力）：除一次性事件外全拦
                    wantThrottle = !IsEventOnlyActionType(at);
                }
                else
                {
                    // 模式 1（中等）：只拦 Always + OnActive，且排除设备黑名单
                    //
                    // 实测教训（20:33 那次）：
                    //   OnWearing    —— 潜水服 EPSP 的 -50% 减伤全靠它每帧重新应用，
                    //                   节流后减伤在空档期失效，等于没穿
                    //   OnContaining —— 反应堆燃料检测、手电电池状态
                    //   OnInserted   —— 弹匣计数、弹药状态
                    // 这三类都是「状态持续生效」，性质等同 Always，不能碰。
                    wantThrottle = (at == ActionType.Always || at == ActionType.OnActive);
                }

                if (!wantThrottle) return true;

                // 设备黑名单（只有中等模式需要）
                if (_mode == 1 && IsNeverThrottleOwnerFast(entity)) return true;

                // ★ 行为豁免：可手持 / 武器 / 弹丸 / 引信 / 推进器 的效果永不节流。
                //   这些物品的每帧状态就是游戏行为本身（射速、投掷、引信、推进姿态）。
                if (_behaviorExemptOn && IsBehaviorEntity(entity))
                {
                    _behaviorExempt++;
                    return true;
                }

                // ★ 载荷豁免：带 Affliction / Explosion 的效果永不节流。
                //   每秒中毒、燃烧、辐射、腐蚀全靠每帧累加，节流同样慢 60 倍。
                if (_payloadExemptOn && HasStatefulPayload(__instance))
                {
                    _payloadExempt++;
                    return true;
                }

                // ★ 计时器/资源型效果永不节流：手雷引信、电池、燃料、激光充能。
                if (ChangesConditionOrCharge(__instance))
                {
                    _timerExempt++;
                    return true;
                }

                float now = (float)_clock.Elapsed.TotalSeconds;

                float last;
                if (_lastRun.TryGetValue(__instance, out last) && (now - last) < _throttle)
                {
                    _blocked++;
                    if (iv > 0f) _shortPressed++;

                    // 统计采样：每 64 次才构造一次签名。
                    // 原来每次调用都 BuildSignature（内部 2 次 ToString + 1 次拼接 = 3 个字符串分配），
                    // 314 万次/30 秒 = 940 万个临时字符串，是累计分配 67GB 的主要来源之一。
                    if ((_blocked & 63) == 0) SampleSignature(__instance, entity, true);

                    return false;
                }

                _lastRun[__instance] = now;

                if (_lastRun.Count > 5000)
                {
                    _lastRun.Clear();
                    Diag("节流表已清空重建");
                }

                if ((_calls & 63) == 0) SampleSignature(__instance, entity, false);

                return true;
            }
            catch
            {
                return true;
            }
        }

        /// <summary>低频维护：配置热重载 + 30 秒统计输出。</summary>
        private static void Maintain()
        {
            try
            {
                float now = (float)_clock.Elapsed.TotalSeconds;
                CheckCfgReload(now);
                ApplyGraphicsTweaks();
                AdaptiveQualityAdjust(now);
                TryInitialGc(now);
                SamplePrefabChurn(now);
                SweepLights();
                if (now - _lastStatsAt > 30f)
                {
                    _lastStatsAt = now;
                    DumpStats(now);
                }
            }
            catch { }
        }

        /// <summary>
        /// 采样记录签名（每 64 次调用采一次）。
        /// 输出时按 64 倍还原，见 DumpStats 里的采样说明。
        /// </summary>
        private static void SampleSignature(StatusEffect se, Entity entity, bool blocked)
        {
            try
            {
                // 上限保护：万一 DumpStats 因为某种原因没跑（比如 diag=0），
                // 也不至于无限增长。超过 5 万就停手，下一轮统计会清空。
                if (_allInstances.Count < 50000) _allInstances.Add(se);
                string sig = BuildSignature(se, entity);
                long cur;
                _bySig.TryGetValue(sig, out cur);
                _bySig[sig] = cur + 1;
                if (blocked)
                {
                    long bc;
                    _blockedBySig.TryGetValue(sig, out bc);
                    _blockedBySig[sig] = bc + 1;
                }
            }
            catch { }
        }

        // ---------- 帧率读取（用于不同模式的性能对照）----------
        // 只用 CurrentFramesPerSecond / AverageFramesPerSecond 两个属性。
        // GetAverageElapsedMillisecs 有 (string identifier) 重载，无参版本不可靠，不用它。
        private static string FpsText()
        {
            try
            {
                var pc = GameMain.PerformanceCounter;
                if (pc == null) return "FPS=?";
                double cur = pc.CurrentFramesPerSecond;
                double avg = pc.AverageFramesPerSecond;
                return string.Format("FPS={0:F1} | 均值={1:F1}", cur, avg);
            }
            catch { return "FPS=?"; }
        }

        // ---------- 统计输出 ----------
        private static void DumpStats(float now)
        {
            Diag(string.Format(
                "统计 | 模式={0}({1}) | calls={2} | blocked={3} | 短间隔被压={4} | 拦截率={5:F1}% | 活跃实例={6} | 不同签名={7} | 节流表={8} | 计时器豁免={9} | 行为豁免={10}({11} 种) | 载荷豁免={12} | ASE节流={13}帧(执行{14}/跳过{15})",
                ModeName(), _mode, _calls, _blocked, _shortPressed,
                _calls > 0 ? (_blocked * 100.0 / _calls) : 0,
                _allInstances.Count, _bySig.Count, _lastRun.Count, _timerExempt,
                _behaviorExempt, _behaviorPrefabSeen.Count, _payloadExempt,
                _applyThrottle, _applyThrottleRun, _applyThrottleSkip));

            // 每轮统计后清零节流计数，看的是「这一个统计周期内的比例」
            _applyThrottleRun = 0;
            _applyThrottleSkip = 0;

            // 【关键修复】清空诊断集合，否则无限增长
            //
            // _allInstances 在 SampleSignature 里每次都 Add（每 64 次调用一次），
            // 实测 140 万次调用 / 30 秒 → 21875 次 Add/30 秒。
            // HashSet 持有 StatusEffect 的强引用，这些对象永远不被回收，
            // 堆一路涨到 3.8GB，Gen1/Gen2 每次都要扫这么大的堆。
            //
            // 上面第 4608 行已经取过 .Count 了，这里清空不影响本周期输出。
            // .NET 的 Clear() 不会释放已分配的桶数组，所以不会反复 rehash。
            try
            {
                _allInstances.Clear();
                _bySig.Clear();
                _blockedBySig.Clear();
            }
            catch { }

            // 顺带输出调用缓存命中率（CacheExtPlugin 若未启用则内部自动跳过）
            try { global::LAPA.CacheExtPlugin.Report(); } catch { }

            // 每 30 秒结算一次高周转物品（和统计同周期，窗口滑动）
            DetectHighTurnoverPrefabs();

            Diag2("探针 | AddNearbyTargets " + NearbySummary());
            Diag2("探针 | " + AffSummary());
            Diag2("探针 | " + ItemHullSummary());
            Diag("诊断 | " + PerfTraceSummary());
            Diag("事件 | " + EventSummary());
            DumpEnginePerf();
            ReportModAttrib((float)_clock.Elapsed.TotalSeconds);

            // 豁免名单：按组件能力自动判定出来的「行为类」prefab（供人工核对，不是硬编码）
            if (_behaviorPrefabSeen.Count > 0)
            {
                var list = _behaviorPrefabSeen.OrderBy(s => s, StringComparer.Ordinal).Take(40).ToList();
                Diag("豁免名单(行为) | " + _behaviorPrefabSeen.Count + " 种 | " + string.Join(", ", list.ToArray()));
            }

            // 未识别组件 TOP：被判定为「非行为」的物品上挂了什么组件 —— 适配漏什么这里会自己冒出来
            if (_compTypeTally.Count > 0)
            {
                var top2 = _compTypeTally.OrderByDescending(kv => kv.Value).Take(15).ToList();
                var sb2 = new System.Text.StringBuilder();
                sb2.Append("未识别组件TOP15 | ");
                for (int i = 0; i < top2.Count; i++)
                {
                    if (i > 0) sb2.Append(", ");
                    sb2.Append(top2[i].Key).Append('=').Append(top2[i].Value);
                }
                Diag2(sb2.ToString());
            }

            // ---------- 物品清册：类型 → 组件 → 实例数 → Update 次数 ----------
            // 给「反向白名单」提供依据：哪类物品在常态更新、它挂了什么组件。
            if (_prefabComps.Count > 0)
            {
                var sorted = _prefabInstances
                    .OrderByDescending(kv =>
                    {
                        long u;
                        return _prefabUpdates.TryGetValue(kv.Key, out u) ? u : 0;
                    })
                    .Take(20)
                    .ToList();

                long totalInst = 0;
                foreach (var kv in _prefabInstances) totalInst += kv.Value;
                Diag2(string.Format("物品清册 | 共 {0} 类 | 实例合计 {1} | TOP20 按 Update 次数排",
                    _prefabComps.Count, totalInst));

                for (int i = 0; i < sorted.Count; i++)
                {
                    Identifier k = sorted[i].Key;
                    string keyName;
                    try { keyName = k.ToString(); } catch { keyName = "?"; }
                    if (string.IsNullOrEmpty(keyName)) keyName = "(默认)";
                    if (keyName.Length > 22) keyName = keyName.Substring(0, 22);

                    long upd;
                    _prefabUpdates.TryGetValue(k, out upd);
                    string comps;
                    _prefabComps.TryGetValue(k, out comps);
                    if (comps != null && comps.Length > 58) comps = comps.Substring(0, 58) + "...";

                    Diag2(string.Format("  #{0,-2} {1,-22} 实例={2,-4} Update={3,-7} [{4}]",
                        i + 1, keyName, sorted[i].Value, upd, comps));
                }
            }

            int bucketCount = 0, critCount = 0, accumCount = 0;
            if (_itemArraysReady)
            {
                for (int i = 0; i < ItemIdSlots; i++)
                {
                    if (_itemBucketById[i] != 0) bucketCount++;
                    if (_itemCriticalById[i] == 1) critCount++;
                    if (_itemAccumById[i] > 0f) accumCount++;
                }
            }
            Diag2(string.Format("分散 | itemSpread={0} | 模式={1} | 有累积={2} | 已分桶={3} | 关键设备={4} | 数组就绪={5}",
                _itemSpread, _itemSpreadAccum != 0 ? "累积" : "不累积",
                accumCount, bucketCount, critCount, _itemArraysReady));

            // 关键设备的类型分布：为什么会有几千个被判定为「关键」
            //
            // 注意条件不能写 critCount > 0：critCount 是本周期统计值，
            // 如果恰好这一周期没有新物品进入判定，它就是 0，
            // 但缓存里其实还存着上一个周期的判定结果 —— 那样就漏打了。
            // 直接看 _itemArraysReady 就行。
            if (_itemArraysReady)
            {
                var critTypes = new Dictionary<string, int>();
                var itemList = Item.ItemList;
                if (itemList != null)
                {
                    for (int i = 0; i < itemList.Count; i++)
                    {
                        var it = itemList[i];
                        if (it == null || it.Removed) continue;
                        int iid = it.ID;
                        if (iid < 0 || iid >= ItemIdSlots) continue;
                        if (_itemCriticalById[iid] != 1) continue;
                        string key = "?";
                        try
                        {
                            key = it.Prefab != null ? it.Prefab.Identifier.Value : "?";
                            if (key.Length > 22) key = key.Substring(0, 22);
                        }
                        catch { }
                        if (critTypes.ContainsKey(key)) critTypes[key]++;
                        else critTypes[key] = 1;
                    }
                }
                var topCrit = critTypes.OrderByDescending(kv => kv.Value).Take(10).ToList();
                var sb2 = new System.Text.StringBuilder();
                sb2.Append("关键设备TOP10 | ");
                for (int i = 0; i < topCrit.Count; i++)
                {
                    if (i > 0) sb2.Append(", ");
                    sb2.Append(topCrit[i].Key).Append('=').Append(topCrit[i].Value);
                }
                Diag2(sb2.ToString());
            }

            // 关键设备判定缓存每个统计周期清一次（30 秒）。
            //
            // 为什么需要：IsHeldByCharacter 依赖 ParentInventory，
            // 物品从柜子被拿起来时这个值会变。
            // 不清的话，拿在手上的电线/药品还是「普通物品」，
            // 会被 itemSpread 节流 → 接线、打针时明显卡顿。
            //
            // 位置：必须在 critCount 统计和 TOP10 输出都完成之后。
            // 这个坑踩了三次（前两次分别是 _nextAdds 和 ItemHullSummary），
            // 统一规则：取快照 → 打印 → 清零。
            try
            {
                if (_itemArraysReady)
                {
                    for (int i = 0; i < ItemIdSlots; i++) _itemCriticalById[i] = -1;
                }
            }
            catch { }

            // 诊断：被跳过最多的 20 个物品
            if (_skipStats.Count > 0)
            {
                var top = _skipStats.OrderByDescending(kv => kv.Value).Take(20).ToList();
                var sb = new System.Text.StringBuilder();
                sb.Append("跳过TOP20 | ");
                for (int i = 0; i < top.Count; i++)
                {
                    if (i > 0) sb.Append(", ");
                    sb.Append(top[i].Key).Append("=").Append(top[i].Value);
                }
                Diag2(sb.ToString());
                _skipStats.Clear();
            }
            Diag("帧率 | " + FpsText());

            if (_bySig.Count == 0) return;

            Diag("--- 调用次数 TOP 10（按签名聚合）---");

            long total = _calls;
            int rank = 0;
            foreach (var kv in _bySig.OrderByDescending(x => x.Value).Take(10))
            {
                rank++;
                long blockedHere;
                _blockedBySig.TryGetValue(kv.Key, out blockedHere);
                double share = total > 0 ? (kv.Value * 100.0 / total) : 0;
                double brate = kv.Value > 0 ? (blockedHere * 100.0 / kv.Value) : 0;
                Diag(string.Format(
                    "  #{0,-2} {1,5:F1}%  {2,9:N0} 次   拦={3,5:F1}%   {4}",
                    rank, share, kv.Value, brate, kv.Key));
            }

            Diag("--- end ---");
        }

        // ---------- 供外部调用 ----------
        public static void SetEnabled(bool value)
        {
            _enabled = value;
            LuaCsLogger.Log("[LAPA-StatusThrottle] enabled=" + value);
            Diag("enabled=" + value);
        }

        public static void SetThrottle(float seconds)
        {
            if (seconds < 0.1f) seconds = 0.1f;
            _throttle = seconds;
            LuaCsLogger.Log("[LAPA-StatusThrottle] throttle=" + seconds.ToString("F2") + "s");
            Diag("throttle=" + seconds.ToString("F2") + "s");
        }

        public static void SetMinRespect(float seconds)
        {
            if (seconds < 0.1f) seconds = 0.1f;
            _minRespect = seconds;
            LuaCsLogger.Log("[LAPA-StatusThrottle] minRespect=" + seconds.ToString("F2") + "s");
            Diag("minRespect=" + seconds.ToString("F2") + "s");
        }

        /// <summary>
        /// 设置节流强度档位。
        ///   0 = 安全（只拦 Always，兼容所有 mod）
        ///   1 = 中等（全拦但排除设备黑名单：反应堆/泵/照明/门）
        ///   2 = 强力（除一次性事件外全拦，可能破坏部分 mod 功能）
        /// </summary>
        public static void SetMode(int mode)
        {
            _mode = Math.Max(0, Math.Min(2, mode));
            LuaCsLogger.Log("[LAPA-StatusThrottle] mode=" + _mode + " (" + ModeName() + ")");
            Diag("mode=" + _mode + " (" + ModeName() + ")");
        }

        public static int GetMode() { return _mode; }

        /// <summary>手动触发一次统计输出（供 Lua 侧调用）。</summary>
        public static void DumpNow()
        {
            try { DumpStats((float)_clock.Elapsed.TotalSeconds); } catch { }
        }

        public static string Stats()
        {
            return string.Format(
                "patched={0} calls={1} blocked={2} shortPressed={3} rate={4:F1}% instances={5} signatures={6} throttle={7:F2}s minRespect={8:F2}s enabled={9}",
                _patchedCount, _calls, _blocked, _shortPressed,
                _calls > 0 ? (_blocked * 100.0 / _calls) : 0,
                _allInstances.Count, _bySig.Count,
                _throttle, _minRespect, _enabled);
        }
    }
}
