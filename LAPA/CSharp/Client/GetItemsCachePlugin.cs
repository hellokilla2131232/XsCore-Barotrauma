using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Barotrauma;
using Barotrauma.LuaCs;
using HarmonyLib;

namespace LAPA
{
    /// <summary>
    /// Submarine.GetItems 缓存
    ///
    /// 背景：
    ///   AIObjectiveGetItem.FindTargetItem() 每扫完一轮物品，就调用一次
    ///   character.Submarine.GetItems(alsoFromConnectedSubs: true)。
    ///   该方法内部是 Item.ItemList.FindAll(...)，遍历全部物品并新建 List。
    ///   33 个 AI 各自独立调用 → 33 份重复全量遍历 + 33 次 List 分配。
    ///
    /// 做法：
    ///   按 Submarine 实例缓存结果，TTL 0.5 秒。缓存期内返回同一份 List。
    ///   只缓存 alsoFromConnectedSubs == true（AI 用的就是这条），false 走原逻辑。
    ///
    /// 作用范围：
    ///   所有 AI（船员 / 海盗 / NPC），不限模组。
    /// </summary>
    public class GetItemsCachePlugin : IAssemblyPlugin
    {
        // B1：TTL 可配。默认 0.5s，AI 物品记忆没必要每帧刷新（朋友建议 0.2~1.0 都可接受）。
        private static float CacheTTL = 0.5f;
        private static float CacheTTLMin = 0.10f;
        private static float CacheTTLMax = 3.00f;
        private const float SweepInterval = 10f;

        // 配置从 AILod.cfg 读（和另两个插件共用同一份，用户只改一个文件）
        private static string _cfgPath;
        private static DateTime _cfgWriteTime = DateTime.MinValue;
        private static float _lastCfgCheck;

        private static void LoadConfig()
        {
            try
            {
                if (string.IsNullOrEmpty(_cfgPath))
                {
                    // 跟随 mod 目录：本插件在 LocalMods\LAPA\CSharp\Client\
                    string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                    string cand = null;
                    // LuaCs 会用 mod 目录当基准，逐个候选试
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
                            if (File.Exists(p)) { cand = p; break; }
                        }
                        catch { }
                    }
                    if (cand == null) return;
                    _cfgPath = cand;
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

                    if (key.Equals("itemsCacheTtl", StringComparison.OrdinalIgnoreCase))
                    {
                        float t;
                        if (float.TryParse(val, out t))
                        {
                            CacheTTL = Math.Max(CacheTTLMin, Math.Min(CacheTTLMax, t));
                        }
                    }
                    else if (key.Equals("itemsCacheEnabled", StringComparison.OrdinalIgnoreCase))
                    {
                        int e;
                        if (int.TryParse(val, out e)) _enabled = e != 0;
                    }
                }
            }
            catch (Exception ex)
            {
                LuaCsLogger.LogError("[LAPA-GetItemsCache] 读配置失败: " + ex.Message);
            }
        }

        private static bool _enabled = true;
        public static bool IsEnabled() { return _enabled; }
        public static float GetTtl() { return CacheTTL; }
        public static void SetTtl(float v)
        {
            CacheTTL = Math.Max(CacheTTLMin, Math.Min(CacheTTLMax, v));
        }
        public static void SetEnabled(bool v) { _enabled = v; }
        public static float GetTtlMin() { return CacheTTLMin; }
        public static float GetTtlMax() { return CacheTTLMax; }

        private static readonly Dictionary<Submarine, (List<Item> items, float stamp)> Cache
            = new Dictionary<Submarine, (List<Item>, float)>();

        private static long _hits;
        private static long _misses;
        private static float _nextReport;
        private static float _nextSweep;

        private Harmony _harmony;

        public void Initialize()
        {
            _harmony = new Harmony("lapa.getitems.cache");
            _harmony.PatchAll(typeof(GetItemsCachePlugin).Assembly);

            LoadConfig();

            LuaCsLogger.Log(
                $"[LAPA-GetItemsCache] 初始化 | TTL={CacheTTL:F2}s | 启用={_enabled} | " +
                "缓存 Submarine.GetItems，所有 AI 共享");
        }

        public void OnLoadCompleted()
        {
            LoadConfig();
            LuaCsLogger.Log($"[LAPA-GetItemsCache] 已加载 | TTL={CacheTTL:F2}s | 启用={_enabled}");
        }

        public void PreInitPatching() { }

        public void Dispose()
        {
            try { _harmony?.UnpatchSelf(); } catch { }
            Cache.Clear();
            LuaCsLogger.Log($"[LAPA-GetItemsCache] 已卸载 | 命中={_hits} 未命中={_misses}");
        }

        // ── 命中/未命中记录（顺带做统计与清理）──
        internal static void RecordHit()
        {
            _hits++;
            TickHousekeeping();
        }

        internal static void RecordMiss()
        {
            _misses++;
            TickHousekeeping();
        }

        private static void TickHousekeeping()
        {
            float now = (float)Timing.TotalTime;

            // 和另两个插件同节奏：5 秒查一次配置文件改动
            if (now - _lastCfgCheck >= 5f)
            {
                _lastCfgCheck = now;
                try
                {
                    if (!string.IsNullOrEmpty(_cfgPath) && File.Exists(_cfgPath))
                    {
                        DateTime wt = File.GetLastWriteTime(_cfgPath);
                        if (wt != _cfgWriteTime) LoadConfig();
                    }
                }
                catch { }
            }

            if (now >= _nextSweep)
            {
                _nextSweep = now + SweepInterval;
                SweepDeadEntries(now);
            }

            if (now >= _nextReport)
            {
                _nextReport = now + 30f;
                long total = _hits + _misses;
                if (total <= 0) return;

                LuaCsLogger.Log(
                    $"[LAPA-GetItemsCache] 命中 {_hits}/{total} " +
                    $"({_hits * 100.0 / total:F1}%) | 缓存条目 {Cache.Count}");
            }
        }

        private static void SweepDeadEntries(float now)
        {
            if (Cache.Count == 0) return;

            List<Submarine> dead = null;
            foreach (var kv in Cache)
            {
                bool expired = now - kv.Value.stamp > 60f;
                bool gone = kv.Key == null || kv.Key.Removed;
                if (expired || gone)
                {
                    if (dead == null) dead = new List<Submarine>();
                    dead.Add(kv.Key);
                }
            }

            if (dead == null) return;
            foreach (var s in dead) Cache.Remove(s);
        }

        internal static bool TryGet(Submarine sub, out List<Item> items)
        {
            items = null;
            if (sub == null) return false;
            if (!Cache.TryGetValue(sub, out var entry)) return false;
            if ((float)Timing.TotalTime - entry.stamp > CacheTTL) return false;

            items = entry.items;
            return items != null;
        }

        internal static void Store(Submarine sub, List<Item> items)
        {
            if (sub == null || items == null) return;
            Cache[sub] = (items, (float)Timing.TotalTime);
        }
    }

    [HarmonyPatch]
    internal static class GetItemsCachePatch
    {
        [HarmonyTargetMethod]
        static MethodBase TargetMethod()
        {
            foreach (var m in typeof(Submarine).GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                if (m.Name == "GetItems") return m;
            }
            return null;
        }

        /// <summary>
        /// 只缓存 alsoFromConnectedSubs == true 的调用。
        /// false 的调用一律走原方法，避免影响无关逻辑。
        /// </summary>
        [HarmonyPrefix]
        static bool Prefix(Submarine __instance, bool alsoFromConnectedSubs, ref List<Item> __result)
        {
            if (!alsoFromConnectedSubs) return true;
            if (!GetItemsCachePlugin.IsEnabled()) return true;

            if (GetItemsCachePlugin.TryGet(__instance, out var cached))
            {
                __result = cached;
                GetItemsCachePlugin.RecordHit();
                return false;
            }

            GetItemsCachePlugin.RecordMiss();
            return true;
        }

        [HarmonyPostfix]
        static void Postfix(Submarine __instance, bool alsoFromConnectedSubs, List<Item> __result)
        {
            if (!alsoFromConnectedSubs) return;
            GetItemsCachePlugin.Store(__instance, __result);
        }
    }
}
