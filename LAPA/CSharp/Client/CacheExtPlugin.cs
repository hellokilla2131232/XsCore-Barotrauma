using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.LuaCs;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace LAPA
{
    /// <summary>
    /// 调用热点缓存扩展（第一批：低风险，不碰数值语义）
    ///
    /// 背景：
    ///   剖析显示 Character.ApplyStatusEffects 每帧对每个角色调 3 次（387 IL），
    ///   内部 get_AllItemsMod + get_AllPropertyObjects 遍历背包所有物品的所有组件。
    ///   再往上，Character.GetStatValue / CharacterHealth.GetResistance /
    ///   Affliction.GetActiveEffect 都在 affliction 更新链上被反复调用。
    ///
    ///   这批缓存只处理「返回值在一段时间内不会变」的纯查询：
    ///     1) Item.GetComponent&lt;T&gt;      组件表不变 → 结果可长期缓存
    ///     2) Affliction.GetActiveEffect   只随 strength 档位变化 → 档位变了才重算
    ///     3) Submarine.GetHulls           同 GetItems，遍历船体实体
    ///
    /// 每一项都有独立开关，可以单独关掉对比效果。
    /// </summary>
    public class CacheExtPlugin : IAssemblyPlugin
    {
        // ---------------- 配置 ----------------
        private static string _cfgPath;
        private static DateTime _cfgWriteTime = DateTime.MinValue;

        private static bool _cacheItemComponent = false;
        private static bool _cacheActiveEffect = false;
        private static bool _cacheHulls = false;
        private static bool _cachePlayerDist = true;

        private static void LoadConfig()
        {
            try
            {
                if (string.IsNullOrEmpty(_cfgPath))
                {
                    string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                    foreach (var d in new[]
                    {
                        Path.Combine(baseDir, "..", ".."),
                        Path.Combine(baseDir, ".."),
                        baseDir
                    })
                    {
                        try
                        {
                            string p = Path.GetFullPath(Path.Combine(d, "AILod.cfg"));
                            if (File.Exists(p)) { _cfgPath = p; break; }
                        }
                        catch { }
                    }
                    if (_cfgPath == null) return;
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

                    if (key.Equals("cacheItemComponent", StringComparison.OrdinalIgnoreCase))
                    {
                        int v; if (int.TryParse(val, out v)) _cacheItemComponent = v != 0;
                    }
                    else if (key.Equals("cacheActiveEffect", StringComparison.OrdinalIgnoreCase))
                    {
                        int v; if (int.TryParse(val, out v)) _cacheActiveEffect = v != 0;
                    }
                    else if (key.Equals("cacheHulls", StringComparison.OrdinalIgnoreCase))
                    {
                        int v; if (int.TryParse(val, out v)) _cacheHulls = v != 0;
                    }
                    else if (key.Equals("cachePlayerDist", StringComparison.OrdinalIgnoreCase))
                    {
                        int v; if (int.TryParse(val, out v)) _cachePlayerDist = v != 0;
                    }
                    else if (key.Equals("playerDistFrames", StringComparison.OrdinalIgnoreCase))
                    {
                        int v; if (int.TryParse(val, out v)) _playerDistFrames = Math.Max(1, Math.Min(60, v));
                    }
                }
            }
            catch (Exception ex)
            {
                LuaCsLogger.LogError("[LAPA-CacheExt] 读配置失败: " + ex.Message);
            }
        }

        public static void SetCacheItemComponent(bool v) { _cacheItemComponent = v; }
        public static void SetCacheActiveEffect(bool v) { _cacheActiveEffect = v; }
        public static void SetCacheHulls(bool v) { _cacheHulls = v; }
        public static bool GetCacheItemComponent() { return _cacheItemComponent; }
        public static bool GetCacheActiveEffect() { return _cacheActiveEffect; }
        public static bool GetCacheHulls() { return _cacheHulls; }
        public static void SetCachePlayerDist(bool v) { _cachePlayerDist = v; }
        public static bool GetCachePlayerDist() { return _cachePlayerDist; }
        public static void SetPlayerDistFrames(int v) { _playerDistFrames = Math.Max(1, Math.Min(60, v)); }

        // ---------------- 统计 ----------------

        // ---------------- 统计 ----------------
        private static long _compHits, _compMisses;
        private static long _effHits, _effMisses;
        private static long _hullHits, _hullMisses;

        private Harmony _harmony;

        public void Initialize()
        {
            _harmony = new Harmony("lapa.cacheext");
            LoadConfig();

            try
            {
                // ---- 1) Item.GetComponent<T> ----
                // 内部是 TryGetValue 失败后 First<T>()，找不到会抛 Sequence contains no elements。
                // 这里前缀直接返回缓存值，同时顺带消掉那个异常隐患。
                var compMethods = new List<MethodInfo>();
                foreach (var m in typeof(Item).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (m.Name != "GetComponent") continue;
                    if (!m.IsGenericMethodDefinition) continue;
                    if (m.GetParameters().Length != 0) continue;
                    compMethods.Add(m);
                }
                foreach (var gm in compMethods)
                {
                    try
                    {
                        _harmony.Patch(gm,
                            prefix: new HarmonyMethod(AccessTools.Method(typeof(CacheExtPlugin), nameof(ItemGetComponentPrefix))));
                    }
                    catch { }
                }
                LuaCsLogger.Log("[LAPA-CacheExt] Item.GetComponent<T> 缓存: " + compMethods.Count + " 个重载");

                // ---- 2) Affliction.GetActiveEffect ----
                var gae = AccessTools.Method(typeof(Affliction), "GetActiveEffect", Type.EmptyTypes);
                if (gae != null)
                {
                    _harmony.Patch(gae,
                        prefix: new HarmonyMethod(AccessTools.Method(typeof(CacheExtPlugin), nameof(GetActiveEffectPrefix))),
                        postfix: new HarmonyMethod(AccessTools.Method(typeof(CacheExtPlugin), nameof(GetActiveEffectPostfix))));
                    LuaCsLogger.Log("[LAPA-CacheExt] Affliction.GetActiveEffect 缓存已挂");
                }

                // ---- 3) Submarine.GetHulls ----
                var gh = AccessTools.Method(typeof(Submarine), "GetHulls", new[] { typeof(bool) });
                if (gh != null)
                {
                    _harmony.Patch(gh,
                        prefix: new HarmonyMethod(AccessTools.Method(typeof(CacheExtPlugin), nameof(GetHullsPrefix))),
                        postfix: new HarmonyMethod(AccessTools.Method(typeof(CacheExtPlugin), nameof(GetHullsPostfix))));
                    LuaCsLogger.Log("[LAPA-CacheExt] Submarine.GetHulls 缓存已挂");
                }

                // ---- 4) Character.GetDistanceToClosestPlayer ----
                // 原版是 O(n²)：每个角色每帧遍历全场算距离，且在 LuaCs 的 Update 节流之前。
                var gd = AccessTools.Method(typeof(Character), "GetDistanceToClosestPlayer", Type.EmptyTypes);
                if (gd != null)
                {
                    _harmony.Patch(gd,
                        prefix: new HarmonyMethod(AccessTools.Method(typeof(CacheExtPlugin), nameof(GetDistancePrefix))),
                        postfix: new HarmonyMethod(AccessTools.Method(typeof(CacheExtPlugin), nameof(GetDistancePostfix))));
                    LuaCsLogger.Log("[LAPA-CacheExt] Character.GetDistanceToClosestPlayer 缓存已挂 | 每 " + _playerDistFrames + " 帧重算");
                }
                else LuaCsLogger.Log("[LAPA-CacheExt] GetDistanceToClosestPlayer 未找到");

                // 帧计数：GameMain.Update 每帧递增（用于距离缓存的有效期判断）
                var gmUpdate = AccessTools.Method(typeof(GameMain), "Update", new[] { typeof(Microsoft.Xna.Framework.GameTime) });
                if (gmUpdate != null)
                {
                    _harmony.Patch(gmUpdate, postfix: new HarmonyMethod(
                        AccessTools.Method(typeof(CacheExtPlugin), nameof(GameMainUpdatePostfix))));
                    LuaCsLogger.Log("[LAPA-CacheExt] 帧计数已挂");
                }
            }
            catch (Exception ex)
            {
                LuaCsLogger.LogError("[LAPA-CacheExt] 挂载失败: " + ex.Message);
            }

            LuaCsLogger.Log(
                $"[LAPA-CacheExt] 初始化完成 | 组件={_cacheItemComponent} | 档位={_cacheActiveEffect} | 船体={_cacheHulls}");
        }

        public void OnLoadCompleted() { }
        public void PreInitPatching() { }

        public void Dispose()
        {
            try { _harmony?.UnpatchSelf(); } catch { }
            _itemCompCache.Clear();
            _effectCache.Clear();
            _hullCache.Clear();
        }

        // ================= 1. Item.GetComponent<T> =================
        // 键：(Item, Type)。组件表在物品生命周期内不变，所以永不失效。
        // 用两层字典避免 ValueTuple 装箱。
        // ConditionalWeakTable：物品被移除后自动 GC，不会泄漏。
        // 不能用 Dictionary<Item, ...> —— 会永久持有引用，物品删不掉。
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Item, Dictionary<Type, ItemComponent>>
            _itemCompCache = new System.Runtime.CompilerServices.ConditionalWeakTable<Item, Dictionary<Type, ItemComponent>>();

        // 返回 false = 跳过原方法，用 __result
        private static bool ItemGetComponentPrefix<TC>(Item __instance, ref TC __result) where TC : ItemComponent
        {
            if (!_cacheItemComponent || __instance == null) return true;

            Type t = typeof(TC);
            try
            {
                var sub = _itemCompCache.GetValue(__instance, _ => new Dictionary<Type, ItemComponent>(8));

                ItemComponent cached;
                if (sub.TryGetValue(t, out cached))
                {
                    __result = (TC)cached;
                    _compHits++;
                    return false;
                }

                _compMisses++;

                // 未命中：自己算完存起来（等价于原方法的 FirstOrDefault 语义）
                TC found = null;
                var comps = __instance.Components;
                if (comps != null)
                {
                    foreach (var c in comps)
                    {
                        if (c is TC tc) { found = tc; break; }
                    }
                }
                __result = found;
                if (sub.Count < 64) sub[t] = found;
                return false;
            }
            catch
            {
                return true;   // 出错交回原方法
            }
        }

        // ================= 2. Affliction.GetActiveEffect =================
        // 只在 strength 跨过档位边界时才需要重算。
        // 用 (Affliction → (缓存档位, 缓存时的 strength)) 做判定：
        // 若 strength 相对缓存值变化不足 0.5，直接用缓存。
        private sealed class EffectSlot
        {
            public AfflictionPrefab.Effect Effect;
            public float Strength;
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Affliction, EffectSlot>
            _effectCache = new System.Runtime.CompilerServices.ConditionalWeakTable<Affliction, EffectSlot>();

        private static bool GetActiveEffectPrefix(Affliction __instance, ref AfflictionPrefab.Effect __result)
        {
            if (!_cacheActiveEffect || __instance == null) return true;

            try
            {
                float s = __instance.Strength;
                EffectSlot slot;
                if (_effectCache.TryGetValue(__instance, out slot))
                {
                    // strength 几乎没变（< 0.5）→ 档位不会变
                    if (Math.Abs(slot.Strength - s) < 0.5f)
                    {
                        __result = slot.Effect;
                        _effHits++;
                        return false;
                    }
                }
                _effMisses++;
            }
            catch { }
            return true;
        }

        private static void GetActiveEffectPostfix(Affliction __instance, AfflictionPrefab.Effect __result)
        {
            if (!_cacheActiveEffect || __instance == null) return;
            try
            {
                float s = __instance.Strength;
                var slot = _effectCache.GetValue(__instance, _ => new EffectSlot());
                slot.Effect = __result;
                slot.Strength = s;
            }
            catch { }
        }

        // ================= 3. Submarine.GetHulls =================
        private static readonly Dictionary<Submarine, (List<Hull> hulls, float stamp)> _hullCache
            = new Dictionary<Submarine, (List<Hull>, float)>();
        private static float _nextHullSweep;

        private static bool GetHullsPrefix(Submarine __instance, bool alsoFromConnectedSubs, ref List<Hull> __result)
        {
            if (!_cacheHulls || __instance == null) return true;
            if (!alsoFromConnectedSubs) return true;   // 只缓存 AI 用的那条路径

            float now = (float)Environment.TickCount / 1000f;
            float ttl = 0.5f;   // 和 GetItems 缓存保持同一个量级

            (List<Hull> hulls, float stamp) entry;
            if (_hullCache.TryGetValue(__instance, out entry))
            {
                if (now - entry.stamp < ttl)
                {
                    __result = entry.hulls;
                    _hullHits++;
                    return false;
                }
            }

            _hullMisses++;
            return true;   // 未命中走原方法，Postfix 存
        }

        private static void GetHullsPostfix(Submarine __instance, List<Hull> __result)
        {
            if (!_cacheHulls || __instance == null || __result == null) return;
            try
            {
                float now = (float)Environment.TickCount / 1000f;

                // 定期清理：把时间戳老的船体缓存丢掉（换船/换关卡后不残留）
                if (now - _nextHullSweep > 30f)
                {
                    _nextHullSweep = now;
                    var stale = new List<Submarine>();
                    foreach (var kv in _hullCache)
                    {
                        if (now - kv.Value.stamp > 60f) stale.Add(kv.Key);
                    }
                    foreach (var s in stale) _hullCache.Remove(s);
                }

                _hullCache[__instance] = (__result, now);
            }
            catch { }
        }

        // ================= 4. Character.GetDistanceToClosestPlayer =================
        // 原版实现会遍历 CharacterList 里的每个角色算距离 —— 复杂度 O(n²)。
        // 33 个角色就是每帧 1089 次距离计算，且它在 LuaCs 的 Update 节流判断之前，
        // 所以 CharacterUpdateInterval 设多大都省不掉这部分。
        //
        // 玩家位置在几十毫秒内几乎不动，所以按帧数缓存。
        private sealed class PlayerDistSlot
        {
            public float Dist;
            public long Frame;
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Character, PlayerDistSlot>
            _playerDistCache = new System.Runtime.CompilerServices.ConditionalWeakTable<Character, PlayerDistSlot>();
        private static int _playerDistFrames = 8;    // 每 8 帧重算一次（约 130ms @60fps）
        private static long _distHits, _distMisses;
        private static long _distGameFrame;

        private static bool GetDistancePrefix(Character __instance, ref float __result)
        {
            if (!_cachePlayerDist || __instance == null) return true;

            try
            {
                var slot = _playerDistCache.GetValue(__instance, _ => new PlayerDistSlot { Frame = -99999 });

                if (_distGameFrame - slot.Frame < _playerDistFrames)
                {
                    __result = slot.Dist;
                    _distHits++;
                    return false;
                }

                _distMisses++;
                return true;   // 过期，走原方法，Postfix 更新缓存
            }
            catch
            {
                return true;
            }
        }

        private static void GetDistancePostfix(Character __instance, float __result)
        {
            if (!_cachePlayerDist || __instance == null) return;
            try
            {
                var slot = _playerDistCache.GetValue(__instance, _ => new PlayerDistSlot());
                slot.Dist = __result;
                slot.Frame = _distGameFrame;
            }
            catch { }
        }

        private static void GameMainUpdatePostfix()
        {
            _distGameFrame++;
        }

        // ================= 统计输出 =================
        public static void Report()
        {
            try
            {
                if (_compHits + _compMisses + _effHits + _effMisses + _hullHits + _hullMisses == 0) return;

                double compRate = (_compHits + _compMisses) > 0
                    ? _compHits * 100.0 / (_compHits + _compMisses) : 0;
                double effRate = (_effHits + _effMisses) > 0
                    ? _effHits * 100.0 / (_effHits + _effMisses) : 0;
                double hullRate = (_hullHits + _hullMisses) > 0
                    ? _hullHits * 100.0 / (_hullHits + _hullMisses) : 0;

                double distTotal = _distHits + _distMisses;
                double distRate = distTotal > 0 ? _distHits * 100.0 / distTotal : 0;

                LuaCsLogger.Log(string.Format(
                    "[LAPA-CacheExt] 组件 {0:F1}% | 档位 {1:F1}% | 船体 {2:F1}% | 距离 {3:F1}% (省 {4:F0} 次 O(n²) 遍历)",
                    compRate, effRate, hullRate, distRate, (double)_distHits));

                _compHits = _compMisses = 0;
                _effHits = _effMisses = 0;
                _hullHits = _hullMisses = 0;
                _distHits = _distMisses = 0;
            }
            catch { }
        }

        public static void ClearAll()
        {
            _itemCompCache.Clear();
            _effectCache.Clear();
            _hullCache.Clear();
        }
    }
}
