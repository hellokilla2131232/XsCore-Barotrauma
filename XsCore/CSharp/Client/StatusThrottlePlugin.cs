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

namespace XsStatusThrottle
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

        private static int _patchedCount;
        private static long _calls;
        private static long _blocked;
        private static long _shortPressed;

        // ---------- 按签名的调用统计 ----------
        // key = 实例 hash + 持有者 hash，因为同一个 StatusEffect 实例可能被不同 entity 调用
        private static readonly Dictionary<string, string> _sigCache = new Dictionary<string, string>();
        private static readonly Dictionary<string, long> _bySig = new Dictionary<string, long>();
        private static readonly Dictionary<string, long> _blockedBySig = new Dictionary<string, long>();
        private static readonly HashSet<StatusEffect> _allInstances = new HashSet<StatusEffect>();

        // ---------- 诊断日志 ----------
        private static string _diagPath;
        private static string _cfgPath;
        private static DateTime _cfgWriteTime = DateTime.MinValue;
        private static float _lastCfgCheck;
        private static float _lastStatsAt;

        public void Initialize()
        {
            _harmony = new Harmony("xs.statusthrottle");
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
            PatchAll();
            PatchNearby();
            PatchAffliction();
            PatchItemHull();
            LuaCsLogger.Log(string.Format(
                "[XsStatusThrottle] 已加载 | interval={0} | type={1} | 已 patch {2} 个 Apply 重载 | 模式={3}({4}) | 长间隔放行阈值 {5:F2}s | 节流 {6:F2}s",
                _intervalField != null ? _intervalField.Name : "NULL",
                _typeField != null ? _typeField.Name : (_typeProp != null ? _typeProp.Name + "(属性)" : "NULL"),
                _patchedCount, ModeName(), _mode, _minRespect, _throttle));
            Diag(string.Format("===== XsStatusThrottle 启动 {0} =====", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")));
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
                LuaCsLogger.LogError("[XsStatusThrottle] 解析诊断路径失败: " + e.Message);
            }
        }

        private static void Diag(string msg)
        {
            if (string.IsNullOrEmpty(_diagPath)) return;
            try
            {
                File.AppendAllText(_diagPath,
                    string.Format("[{0}] {1}{2}", DateTime.Now.ToString("HH:mm:ss"), msg, Environment.NewLine),
                    new UTF8Encoding(false));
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
                    Diag("探针 | AddNearbyTargets 未找到，跳过");
                    return;
                }
                _harmony.Patch(m,
                    prefix: new HarmonyMethod(AccessTools.Method(typeof(StatusThrottlePlugin), nameof(NearbyPrefix))),
                    postfix: new HarmonyMethod(AccessTools.Method(typeof(StatusThrottlePlugin), nameof(NearbyPostfix))));
                _nearbyPatched = 1;
                Diag("探针 | AddNearbyTargets 已挂上");
            }
            catch (Exception e)
            {
                Diag("探针 | 挂 AddNearbyTargets 失败: " + e.Message);
            }
        }

        private static void NearbyPrefix(StatusEffect __instance, Vector2 worldPosition, List<ISerializableEntity> targets, out int __state)
        {
            __state = targets != null ? targets.Count : 0;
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

        // 用数组按 Item.ID（UInt16，0~65535）直接索引，替代 Dictionary。
        // 字典查找约 50ns，数组约 2ns，60,000 次/秒下差 2.9ms/秒 —— 这个差距就是
        // 上一版「尖峰削平了但均值掉了」的原因。
        private const int ItemIdSlots = 65536;
        private static float[] _itemAccumById;      // 256 KB
        private static byte[]  _itemBucketById;     //  64 KB，存 bucket+1（0 表示未初始化）
        private static sbyte[] _itemCriticalById;   //  64 KB，-1=未判定 0=普通 1=关键
        private static bool _itemArraysReady;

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
            _itemArraysReady = true;
        }

        /// <summary>关键设备（反应堆/泵/引擎/照明/门/炮塔等）不参与分散，永远每帧更新。</summary>
        private static bool ComputeCriticalItem(Item item)
        {
            try
            {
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
                    }
                }
            }
            catch { }
            return false;
        }

        private static bool ItemUpdatePrefix(Item __instance, ref float deltaTime)
        {
            if (__instance == null) return true;
            EnsureItemArrays();

            ushort id = (ushort)__instance.ID;

            // 累积时间（不论跳不跳，欠的时间都要记下）
            _itemAccumById[id] += deltaTime;

            if (_itemSpread <= 1) return true;          // 未启用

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
                return false;                            // 本帧不轮到它
            }

            // 轮到它了：把累积的时间一次性交给原方法
            deltaTime = _itemAccumById[id];
            _itemAccumById[id] = 0f;
            return true;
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
                    _harmony.Patch(itemUpdate, prefix: new HarmonyMethod(
                        AccessTools.Method(typeof(StatusThrottlePlugin), nameof(ItemUpdateProbe))));
                    _itemHullPatched++;
                }

                var hullUpdate = AccessTools.Method(typeof(Hull), "Update",
                    new[] { typeof(float), typeof(Camera) });
                if (hullUpdate != null)
                {
                    _harmony.Patch(hullUpdate, prefix: new HarmonyMethod(
                        AccessTools.Method(typeof(StatusThrottlePlugin), nameof(HullUpdatePrefix))));
                    _itemHullPatched++;
                }

                Diag("探针 | Item/Hull Update 已挂 " + _itemHullPatched + " 个");
            }
            catch (Exception e)
            {
                Diag("探针 | Item/Hull 挂载失败: " + e.Message);
            }
        }

        private static bool ItemUpdateProbe(Item __instance, ref float deltaTime)
        {
            _itemUpdateCalls++;
            return ItemUpdatePrefix(__instance, ref deltaTime);
        }
        private static void HullUpdatePrefix() { _hullUpdateCalls++; }

        private static string ItemHullSummary()
        {
            if (_itemHullPatched == 0) return "未挂";
            return string.Format("Item.Update={0} | Hull.Update={1}", _itemUpdateCalls, _hullUpdateCalls);
        }

        // ---------- Affliction 探针 ----------
        // Affliction.Update 是 buff 系统的入口：每帧每个 Affliction 实例都会调。
        // 一个角色挂 10+ 个状态、船上 12 个角色 = 上百个实例 × 60 FPS。
        // 先量清楚它到底多少次，再决定要不要降频。
        private static long _affUpdateCalls;
        private static long _affApplyCalls;

        private static int _affPatched;

        private static void PatchAffliction()
        {
            if (_harmony == null) return;
            try
            {
                var upd = AccessTools.Method(typeof(Affliction), "Update");
                if (upd != null)
                {
                    _harmony.Patch(upd, prefix: new HarmonyMethod(
                        AccessTools.Method(typeof(StatusThrottlePlugin), nameof(AffUpdatePrefix))));
                    _affPatched++;
                }

                var apply = AccessTools.Method(typeof(Affliction), "ApplyStatusEffect");
                if (apply != null)
                {
                    _harmony.Patch(apply, prefix: new HarmonyMethod(
                        AccessTools.Method(typeof(StatusThrottlePlugin), nameof(AffApplyPrefix))));
                    _affPatched++;
                }

                Diag("探针 | Affliction 已挂 " + _affPatched + " 个（Update / ApplyStatusEffect）");
            }
            catch (Exception e)
            {
                Diag("探针 | Affliction 挂载失败: " + e.Message);
            }
        }

        private static void AffUpdatePrefix() { _affUpdateCalls++; }
        private static void AffApplyPrefix() { _affApplyCalls++; }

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
                        if (int.TryParse(val, out sp)) _itemSpread = (sp == 2 || sp == 4 || sp == 8 || sp == 16) ? sp : 0;
                    }
                    else if (key.Equals("statusEnabled", StringComparison.OrdinalIgnoreCase))
                    {
                        bool b;
                        if (bool.TryParse(val, out b)) _enabled = b;
                    }
                }
            }
            catch (Exception e)
            {
                LuaCsLogger.LogError("[XsStatusThrottle] 读配置失败: " + e.Message);
            }
        }

        /// <summary>每 5 秒检查一次配置文件是否被改过，变了就重载（AILod 也是这个节奏）。</summary>
        private static void CheckCfgReload(float now)
        {
            if (now - _lastCfgCheck < 5f) return;
            _lastCfgCheck = now;

            try
            {
                if (string.IsNullOrEmpty(_cfgPath) || !File.Exists(_cfgPath)) return;
                DateTime wt = File.GetLastWriteTime(_cfgPath);
                if (wt == _cfgWriteTime) return;

                int oldMode = _mode;
                LoadConfig();
                if (oldMode != _mode)
                {
                    Diag(string.Format("配置热重载 | 模式 {0}({1}) -> {2}({3})",
                        "?", oldMode, ModeName(), _mode));
                    LuaCsLogger.Log(string.Format(
                        "[XsStatusThrottle] 配置已重载 | 模式={0}({1}) | 阈值={2:F2}s | 节流={3:F2}s",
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
                LuaCsLogger.LogError("[XsStatusThrottle] 探测字段失败: " + e.Message);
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
                            "[XsStatusThrottle] patch Apply 重载失败 ({0}): {1}",
                            m.GetParameters().Length, e.Message));
                    }
                }
            }
            catch (Exception e)
            {
                LuaCsLogger.LogError("[XsStatusThrottle] PatchAll 失败: " + e.Message);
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
            if (_intervalField == null) return true;

            try
            {
                _calls++;

                object rawIv = _intervalField.GetValue(__instance);
                float iv = rawIv is float f ? f : 0f;

                // ★ 全量统计：不管拦不拦，先把签名和调用次数记下来
                _allInstances.Add(__instance);
                string sig = BuildSignature(__instance, entity);
                long cur;
                _bySig.TryGetValue(sig, out cur);
                _bySig[sig] = cur + 1;

                // 统计时钟（放在全量统计之后，保证日志一定会出来）
                float now = (float)_clock.Elapsed.TotalSeconds;

                // 每 5 秒检查一次配置改动（跟 AILod 同节奏）
                CheckCfgReload(now);

                if (now - _lastStatsAt > 30f)
                {
                    _lastStatsAt = now;
                    DumpStats(now);
                }

                if (!_enabled) return true;

                // 拦截判定 1：长间隔交给引擎自己控频
                if (iv >= _minRespect) return true;

                // 拦截判定 2：按模式决定
                string typeStr = null;
                if (_typeField != null || _typeProp != null)
                {
                    object tv = _typeField != null
                        ? _typeField.GetValue(__instance)
                        : _typeProp.GetValue(__instance);
                    if (tv != null) typeStr = tv.ToString();
                }

                if (!ShouldThrottle(sig, typeStr)) return true;

                float last;
                if (_lastRun.TryGetValue(__instance, out last) && (now - last) < _throttle)
                {
                    _blocked++;
                    if (iv > 0f) _shortPressed++;

                    long bc;
                    _blockedBySig.TryGetValue(sig, out bc);
                    _blockedBySig[sig] = bc + 1;

                    return false;
                }

                _lastRun[__instance] = now;

                if (_lastRun.Count > 5000)
                {
                    _lastRun.Clear();
                    Diag("节流表已清空重建");
                }

                return true;
            }
            catch
            {
                return true;
            }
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
                "统计 | 模式={0}({1}) | calls={2} | blocked={3} | 短间隔被压={4} | 拦截率={5:F1}% | 活跃实例={6} | 不同签名={7} | 节流表={8}",
                ModeName(), _mode, _calls, _blocked, _shortPressed,
                _calls > 0 ? (_blocked * 100.0 / _calls) : 0,
                _allInstances.Count, _bySig.Count, _lastRun.Count));

            Diag("探针 | AddNearbyTargets " + NearbySummary());
            Diag("探针 | " + AffSummary());
            Diag("探针 | " + ItemHullSummary());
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
            Diag(string.Format("分散 | itemSpread={0} | 有累积={1} | 已分桶={2} | 关键设备={3} | 数组就绪={4}",
                _itemSpread, accumCount, bucketCount, critCount, _itemArraysReady));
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
            LuaCsLogger.Log("[XsStatusThrottle] enabled=" + value);
            Diag("enabled=" + value);
        }

        public static void SetThrottle(float seconds)
        {
            if (seconds < 0.1f) seconds = 0.1f;
            _throttle = seconds;
            LuaCsLogger.Log("[XsStatusThrottle] throttle=" + seconds.ToString("F2") + "s");
            Diag("throttle=" + seconds.ToString("F2") + "s");
        }

        public static void SetMinRespect(float seconds)
        {
            if (seconds < 0.1f) seconds = 0.1f;
            _minRespect = seconds;
            LuaCsLogger.Log("[XsStatusThrottle] minRespect=" + seconds.ToString("F2") + "s");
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
            LuaCsLogger.Log("[XsStatusThrottle] mode=" + _mode + " (" + ModeName() + ")");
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
