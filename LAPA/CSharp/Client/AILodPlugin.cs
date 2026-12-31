using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;

using HarmonyLib;
using Barotrauma.LuaCs;
using Microsoft.Xna.Framework;

using Barotrauma;

namespace LAPA.AILod
{
    /// <summary>
    /// AI 距离分级调度（不砍人数，按需更新）
    ///
    /// 思路：
    ///   前哨站 AI 多 → 每个都全速跑 Update + 寻路 + 目标扫描 → 卡。
    ///   但玩家根本看不见 6000px 外那些站桩的 NPC。
    ///   所以：看得见的每帧更新，看不见的闲置 AI 降频更新。
    ///
    /// 判定条件（全部满足才降频）：
    ///   1. 不是玩家、不是 Controlled
    ///   2. 有 AIController（是 AI 控制的单位）
    ///   3. AIState == Idle（不在战斗/逃跑/追击）
    ///   4. 距最近玩家 > FarRadius（默认 6000px）
    ///
    /// 安全：
    ///   · 战斗中（非 Idle）永远全速，不影响手感
    ///   · 玩家附近永远全速
    ///   · 任何异常都放行，绝不阻断游戏
    ///   · 提供开关（默认启用）
    /// </summary>
    public class AILodPlugin : IAssemblyPlugin
    {
        public readonly string Name = "LAPA-AILod";
        private static Harmony _harmony;

        private static bool _enabled = true;

        /// <summary>
        /// 线程内的 Prefix 嵌套深度。
        /// AICharacter.Update 内部会调 base.Update()（= Character.Update），
        /// 而 PatchAll 把两者都挂了 Prefix —— 同一次逻辑更新会进来两次。
        /// </summary>
        [ThreadStatic] private static int _aiDepth;

        /// <summary>相机视野保护命中次数（IsVisible 挡下的调用）。</summary>
        private static long _viewOk;

        /// <summary>
        /// 当前进程是不是权威（决定 AI 行为的那一方）。
        /// </summary>
        /// <remarks>
        /// Barotrauma 1.15.34.1 的实际结构（Cecil 核对）：
        ///   GameMain.NetworkMember 就是 GameMain.Client（IL=2：ldsfld Client; ret）
        ///   GameClient.IsServer 恒返回 false —— 客户端永远不是服务端
        ///   GameServer 类型在 DedicatedServer.dll，不在 Barotrauma.dll
        ///
        /// 判断依据是 IsServerOwner（ownerKey 在构造时传入）：
        ///   单人          Client == null                → 本地就是权威
        ///   游戏内开服    Client.IsServerOwner = true   → 自己是 owner，跑服务端逻辑
        ///   加入别人的服  Client.IsServerOwner = false  → 纯客户端
        ///
        /// AI 降频只在权威端有意义：AI 决策在服务端跑，
        /// 客户端对 AICharacter.Update 降频只会让动画和音效卡顿。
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
            catch { return true; }
        }

        /// <summary>身份描述，写进启动日志便于确认降频有没有生效。</summary>
        private static string DescribeRole()
        {
            try
            {
                if (GameMain.IsSingleplayer) return "单人（AI 降频生效）";
                if (IsAuthority()) return "多人·权威（主机，AI 降频生效）";
                return "多人·客户端（AI 降频已跳过，动画保持全速）";
            }
            catch { return "身份未知"; }
        }
        private static float _farRadius = 1510f;
        private static float _idleInterval = 0.35f;   // 闲置 AI 每 0.35 秒更新一次
        // ★ 原值 0.5f 太高：NPC 起步/慢走的 CurrentSpeed 往往只有 0.1~0.3，
        //   会被误判成「静止」而进入降频，表现就是「走向炮台途中一顿一顿地平移」。
        //   降到 0.05f：只要真的在动就不降频，只有几乎完全不动才算静止。
        private static float _movingSpeed = 0.01f;    // CurrentSpeed 超过这个值算「在移动」，不降频

        // ---- 配置文件（AILod.cfg，游戏根目录）----
        private const string ConfigFileName = "AILod.cfg";
        private static readonly TimeSpan ConfigCheckInterval = TimeSpan.FromSeconds(5);
        private static float _nextConfigCheck = 0f;
        private static DateTime _lastConfigWrite = DateTime.MinValue;

        // 配置文件路径：优先模组目录（Lua 的 File.Write 只能写这里），
        // 拿不到模组包时才退回游戏根目录。
        private static string _configPathCache;

        private static string ConfigPath
        {
            get
            {
                if (_configPathCache != null) return _configPathCache;

                try
                {
                    var pms = LuaCsSetup.Instance?.PluginManagementService;
                    if (pms != null &&
                        pms.TryGetPackageForPlugin<AILodPlugin>(out ContentPackage pkg) &&
                        pkg != null &&
                        !string.IsNullOrEmpty(pkg.Dir))
                    {
                        _configPathCache = Path.Combine(pkg.Dir, ConfigFileName);
                        return _configPathCache;
                    }
                }
                catch { }

                _configPathCache = Path.Combine(
                    AppDomain.CurrentDomain.BaseDirectory, ConfigFileName);
                return _configPathCache;
            }
        }

        private static readonly Dictionary<Character, float> _next = new Dictionary<Character, float>();

        // ★ 滞回状态：记录每个角色「当前是否处于降频」。
        //   没有它的话，角色在 farRadius 边界上来回走（或玩家在动），
        //   距离会在阈值两侧反复跳变 → 降频/全速每帧切换 → 表现为「边缘抽抽平移」。
        private static readonly Dictionary<Character, bool> _isLod = new Dictionary<Character, bool>();
        private static long _lodFlips;      // 边界切换次数（诊断用）
        private static long _moveExit;      // 因「降频中仍在移动」而退出降频的次数
        private const float LodExitRatio = 0.85f;   // 退出降频阈值 = 进入阈值 × 0.85（死区 15%）

        // ★ 平滑状态切换：切换一次后至少维持 LodMinHoldSec 秒。
        //   鹰桑的说法：「切换状态是要 CD 的」，否则仍会在死区边缘反复跳。
        private static readonly Dictionary<Character, float> _lodSwitchAt
            = new Dictionary<Character, float>();
        private const float LodMinHoldSec = 1.5f;

        // ★ 降频期间的位置检测：如果它在降频状态下仍然位移了，说明它在动，
        //   立刻退出降频。这是「慢走一段距离」最后一道保险 ——
        //   速度读数为 0（起步瞬间/物理未更新）但实际位置在变的场合，只有它能兜住。
        private static readonly Dictionary<Character, Vector2> _lodPos
            = new Dictionary<Character, Vector2>();
        private const float LodMoveExitSq = 36f;   // 位移平方 > 36（即移动超过 6px）→ 退出降频

        // ★ 视野硬保护：这个距离以内永远不降频（切换不该发生在玩家看得见的地方）
        private const float LodViewGuardPx = 900f;

        /// <summary>
        /// 多人时的视野保护半径。主机的 IsVisible 只覆盖主机自己的相机，
        /// 客户端玩家的视野只能靠「离最近任何玩家的距离」兜底。
        /// 1600px 配合 farRadius=2000，只剩 1600~2000 的窄窗口会降频。
        /// </summary>
        private const float MultiplayerViewGuardPx = 1600f;

        /// <summary>
        /// 多人时的闲置间隔上限。人眼识别停顿的阈值约 100~150ms，
        /// 压到 0.12 秒后看起来只是「稍微迟钝」，不是「卡住」。
        /// 单人不压 —— 反正没人看别人的屏幕。
        /// </summary>
        private const float MultiplayerIdleIntervalCap = 0.12f;
        private static readonly Stopwatch _clock = Stopwatch.StartNew();

        private static long _skipped;

        // ---------- 目标选择节流（EnemyAIController.UpdateTargets）----------
        // UpdateTargets 共 671 行，行 3752 / 3933 各有一处 O(目标×角色) 嵌套遍历。
        // 20 个怪物 = 24000 次/帧 = 144 万次/秒，这是战斗时「一次性大量计算」的主因。
        // 每 _targetInterval 帧才算一次（N=3 省 66%）。
        private static int _targetPatched;
        private static int _targetInterval = 5;
        private static readonly Dictionary<EnemyAIController, int> _targetFrames
            = new Dictionary<EnemyAIController, int>();
        private static long _targetSkipped;
        private static long _targetPassed;
        private static long _targetWake;                                    // 受伤唤醒次数
        // 实测「目标重算间隔」= 两层节流相乘的真实结果（跳过时不调用，档位是相乘不是相加）
        //   近距（Character.Update 不跳过）：3 帧 ≈ 50ms
        //   远距（Character.Update 250ms 一次）：3 × 250ms ≈ 750ms
        private static readonly Dictionary<EnemyAIController, float> _targetLastAt
            = new Dictionary<EnemyAIController, float>();
        private static float _targetMaxGap;
        private static readonly Dictionary<Character, float> _targetHealth
            = new Dictionary<Character, float>();
        private static float _nextTargetLog;
        private static long _passed;

        // 「本周期往计时表里写入了多少次」。
        // 为什么需要它：_next 是「当前活跃的降频计时表」，
        // 配置热重载会把它整体清空（让新参数立刻生效），
        // 于是统计那一刻可能读到 0 —— 但这一周期明明跳过了上万次。
        // 加这个累计值就能区分「确实没在降频」和「刚被清空」。
        private static long _nextAdds;
        private static int _patched;
        private static float _nextStatsLog = 0f;   // 统计日志节流

        // ---------- 战斗感知（与 LAPAPerf 语义一致）----------
        // 判定依据：我方队伍（同 TeamID）的总血量是否下降 —— 不判断敌我，不依赖 mod 阵营配置。
        // 战斗中远场半径自动缩到 CombatFarScale 倍，避免「队友在旁边打，远处 AI 还在降频」。
        private const float CombatFarScale = 0.25f;      // 战斗中远场缩到 25%
        private const float CombatHoldSeconds = 30f;     // 掉血后保持战斗状态 30 秒
        private static bool  _combatAuto = true;         // 战斗自适应开关（配置可关）
        private static bool  _inCombat;
        private static float _nextCombatCheck;
        private static float _lastTeamHealth = -1f;      // 我方队伍总血量（用于检测掉血）
        private static float _combatUntil;               // 战斗状态持续到什么时候
        private static bool  _lastInCombat;              // 用于检测状态切换，打日志

        // 受伤唤醒：血量下降 → 立刻退出降频
        private static readonly Dictionary<Character, float> _lastHealth
            = new Dictionary<Character, float>();
        private static long _damagedWake;
        private static System.Reflection.PropertyInfo _hpProp;

        // 漏斗计数：看五个条件各自淘汰了多少
        private static long _prefixHits; // Prefix 被调用次数（验证 patch 是否真的挂上）
        private static long _entered;    // 进入 Prefix 的总次数
        private static long _notPlayer;  // 通过「非玩家」检查
        private static long _hasAI;      // 通过「有 AIController」
        private static long _alive;
        private static long _pressureOk;   // 通过「不在加压环境」      // 通过「活着」
        private static long _operatingOk; // 正在操作设备（SelectedItem/Construction 非空）
        private static long _idleOk;     // 通过「AIState = Idle」
        private static long _speedOk;    // 通过「速度 <= 阈值」
        private static long _distOk;     // 通过「距离 > 远场半径」

        public void Initialize()
        {
            LuaCsLogger.Log("[LAPA-AILod] Initialize 被调用");

            // 【不要在这里写日志】
            // 这里执行时配置还没读（配置在 OnLoadCompleted → EnsureDefaultConfig 里读），
            // _diagLevel 还是默认值 0，无法判断用户是否关闭了诊断。
            // 原来在这里无条件 File.WriteAllText("AILod_diag.log")，
            // 结果就是 diag=0 的用户每次启动都会被生成一个日志文件。
            // 清空/写启动横幅的动作移到 OnLoadCompleted 里做，那里 diag 已经读出来了。
            Diag("Initialize 完成");
            _harmony = new Harmony("lapa.ailod");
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
            EnsureDefaultConfig();
            // 先读一遍配置，让 _diagLevel 成为文件里的真实值，
            // 再决定要不要清日志/写启动横幅。
            CheckConfigReload();

            // 只有开启了诊断才碰日志文件。
            // diag=0（默认）时这里什么都不做 —— 玩家目录里不会出现 AILod_diag.log。
            if (_diagLevel >= 1)
            {
                try
                {
                    string dir0 = Path.GetDirectoryName(ConfigPath);
                    if (string.IsNullOrEmpty(dir0)) dir0 = ".";
                    File.WriteAllText(Path.Combine(dir0, "AILod_diag.log"),
                        $"=== LAPA 启动 {DateTime.Now:yyyy-MM-dd HH:mm:ss} ===\n",
                        new UTF8Encoding(false));
                }
                catch { }
            }

            Diag($"OnLoadCompleted 开始 | 配置路径={ConfigPath}");
            PatchAll();
            Diag($"OnLoadCompleted 结束 | patch Update={_patched} | patch UpdateTargets={_targetPatched}");
            LuaCsLogger.Log(string.Format(
                "[LAPA-AILod] 已加载 | 远场 {0:F0}px | 闲置 AI 降频至 {1:F2}s | 已 patch {2} 个 Update 重载 | {3}",
                _farRadius, _idleInterval, _patched, DescribeRole()));
        }

        // ---------- 诊断日志（控制台不好搜，直接写文件）----------
        // 诊断等级与 StatusThrottle 保持一致：0=关(默认，不写任何日志文件) 1=基础 2=全量
        private static int _diagLevel = 0;
        private const long DiagMaxBytes = 1L * 1024 * 1024;   // 1 MB
        private static long _diagBytes = -1;

        private static void Diag(string msg)
        {
            if (_diagLevel < 1) return;
            DiagWrite(msg);
        }

        /// <summary>只在诊断等级 2 时输出（调查用）。</summary>
        private static void Diag2(string msg)
        {
            if (_diagLevel < 2) return;
            DiagWrite(msg);
        }

        private static void DiagWrite(string msg)
        {
            try
            {
                string dir = Path.GetDirectoryName(ConfigPath);
                if (string.IsNullOrEmpty(dir)) dir = ".";
                string path = Path.Combine(dir, "AILod_diag.log");

                if (_diagBytes < 0)
                {
                    try { _diagBytes = File.Exists(path) ? new FileInfo(path).Length : 0; }
                    catch { _diagBytes = 0; }
                }

                string line = $"[{DateTime.Now:HH:mm:ss}] {msg}\n";

                if (_diagBytes > DiagMaxBytes)
                {
                    File.WriteAllText(path,
                        $"[{DateTime.Now:HH:mm:ss}] === 日志达到 {DiagMaxBytes:N0} 字节，已截断重建 ===\n" + line,
                        new UTF8Encoding(false));
                    _diagBytes = line.Length;
                    return;
                }

                File.AppendAllText(path, line, new UTF8Encoding(false));
                _diagBytes += line.Length;
            }
            catch { }
        }

        // 同时写诊断文件和控制台 —— 低频统计用这个，高频日志仍用 Diag（只写文件）
        private static void DiagAndLog(string msg)
        {
            Diag(msg);
            try { LuaCsLogger.Log(msg); } catch { }
        }

        // ---------- 首次启动时创建默认配置文件 ----------
        private static void EnsureDefaultConfig()
        {
            try
            {
                string path = ConfigPath;
                if (File.Exists(path)) return;

                // 注意：这里必须和发布默认值完全一致。
                // 之前写的是 farRadius=6000 且只有 4 个键 —— 玩家装完 mod 生成的配置
                // 会让 AI 几乎不降频（6000px 外才触发），等于这个功能形同虚设。
                string content =
                    "# LAPA 配置文件\n" +
                    "# 改完保存自动重载，不用重启\n" +
                    "#\n" +
                    "# ===== AI 降频 =====\n" +
                    "# enabled      : 总开关\n" +
                    "# farRadius    : 远场半径（px），超出此距离的站桩 AI 才降频\n" +
                    "# idleInterval : 降频后的更新间隔（秒）\n" +
                    "# combatAuto   : 战斗时自动缩小远场半径\n" +
                    "# targetInterval: 敌人多久重新找一次目标（帧），1 = 每帧\n" +
                    "# itemsCacheTtl: AI 记忆「附近有什么」的有效期（秒）\n" +
                    "#\n" +
                    "# ===== 状态效果节流 =====\n" +
                    "# statusMode   : safe = 只拦 Always / medium = 额外排除设备\n" +
                    "# applyInterval: 角色身上的 buff 多久结算一次（帧），1 = 关闭\n" +
                    "# seInterval   : StatusEffect.UpdateAll 多久跑一次（帧），1 = 关闭\n" +
                    "# behaviorExempt: 1 = 可手持/武器/引信的效果不节流\n" +
                    "# payloadExempt : 1 = 带伤害/爆炸的效果不节流\n" +
                    "# itemSpread   : 物品时间片分散，0 = 关闭，可选 2/4/8/16（实验性）\n" +
                    "# itemSpreadAccum: 1 = 时间片累积 deltaTime\n" +
                    "#\n" +
                    "# ===== 表现层 =====\n" +
                    "# projInterval : 声音和界面多久刷新一次（帧），0 或 1 = 关闭\n" +
                    "#\n" +
                    "# ===== 渲染 =====\n" +
                    "# lightShadowOff : 1 = 关闭光源阴影投射（默认关）\n" +
                    "# lightBehindOff : 1 = 关闭潜艇背光渲染（默认关）\n" +
                    "# visibleLightLimit: 0 = 不干预，16~512 = 光源上限\n" +
                    "# particleLimit  : 0 = 不干预，16~5000 = 粒子上限\n" +
                    "# adaptiveQuality: 1 = 柔性降质（默认开，实验性）\n" +
                    "#\n" +
                    "# ===== 缓存 =====\n" +
                    "# cachePlayerDist : 1 = 缓存「离最近玩家多远」\n" +
                    "# playerDistFrames: 距离缓存多少帧重算一次\n" +
                    "# cacheItemComponent: 1 = 缓存 Item.GetComponent（实验性）\n" +
                    "# cacheActiveEffect : 1 = 缓存 Affliction.GetActiveEffect（实验性）\n" +
                    "# cacheHulls        : 1 = 缓存 Submarine.GetHulls（实验性）\n" +
                    "#\n" +
                    "# ===== 诊断 / 实验性 =====\n" +
                    "# diag         : 0 = 不写日志（默认） 1 = 基础 2 = 全量\n" +
                    "# modAttrib    : 1 = 记录各模组耗时（排查用）\n" +
                    "# experimental : 0 = 强制关闭实验性功能，1 = 允许（默认开）\n" +
                    "\n" +
                    "farRadius=1510\n" +
                    "idleInterval=0.35\n" +
                    "enabled=true\n" +
                    "language=auto\n" +
                    "combatAuto=true\n" +
                    "statusMode=safe\n" +
                    "targetInterval=5\n" +
                    "itemsCacheTtl=0.50\n" +
                    "behaviorExempt=1\n" +
                    "payloadExempt=1\n" +
                    "itemSpread=4\n" +
                    "itemSpreadAccum=0\n" +
                    "modAttrib=0\n" +
                    "diag=0\n" +
                    "applyInterval=3\n" +
                    "seInterval=1\n" +
                    "lightShadowOff=0\n" +
                    "lightBehindOff=0\n" +
                    "visibleLightLimit=0\n" +
                    "particleLimit=0\n" +
                    "adaptiveQuality=1\n" +
                    "experimental=1\n" +
                    "projInterval=3\n" +
                    "cacheItemComponent=0\n" +
                    "cacheActiveEffect=0\n" +
                    "cacheHulls=0\n" +
                    "cachePlayerDist=1\n" +
                    "playerDistFrames=8\n";
                File.WriteAllText(path, content, new UTF8Encoding(false));
                _lastConfigWrite = File.GetLastWriteTimeUtc(path);

                LuaCsLogger.Log($"[LAPA-AILod] 已创建默认配置: {path}");
            }
            catch (Exception e)
            {
                LuaCsLogger.LogError("[LAPA-AILod] 创建默认配置失败: " + e.Message);
            }
        }

        // ---------- 配置热重载（每 5 秒检查 AILod.cfg 的修改时间）----------
        private static void CheckConfigReload()
        {
            float now = (float)_clock.Elapsed.TotalSeconds;
            if (now < _nextConfigCheck) return;
            _nextConfigCheck = now + (float)ConfigCheckInterval.TotalSeconds;

            try
            {
                string path = ConfigPath;
                if (!File.Exists(path)) return;

                DateTime mtime = File.GetLastWriteTimeUtc(path);
                if (mtime <= _lastConfigWrite) return;
                _lastConfigWrite = mtime;

                bool changed = false;
                foreach (string raw in File.ReadAllLines(path))
                {
                    string s = raw.Trim();
                    if (s.Length == 0 || s.StartsWith("#")) continue;

                    int eq = s.IndexOf('=');
                    if (eq <= 0) continue;

                    string key = s.Substring(0, eq).Trim();
                    string val = s.Substring(eq + 1).Trim();

                    switch (key)
                    {
                        case "enabled":
                            _enabled = (val == "true" || val == "1");
                            changed = true;
                            break;
                        case "farRadius":
                            if (float.TryParse(val, out float fr) && fr > 0f) { _farRadius = fr; changed = true; }
                            break;
                        case "idleInterval":
                            if (float.TryParse(val, out float ii) && ii > 0f) { _idleInterval = ii; changed = true; }
                            break;
                        case "combatAuto":
                            _combatAuto = (val == "true" || val == "1");
                            changed = true;
                            break;
                        case "movingSpeed":
                            if (float.TryParse(val, out float ms) && ms >= 0f) { _movingSpeed = ms; changed = true; }
                            break;
                        case "diag":
                            if (int.TryParse(val, out int dg)) _diagLevel = Math.Max(0, Math.Min(2, dg));
                            break;
                        case "targetInterval":
                            // 目标选择节流：每 N 帧才重算一次 EnemyAIController.UpdateTargets
                            // N=1 等于关闭（每帧都算）；3 省 66%；6 省 83% 但敌人换目标会明显迟钝
                            if (int.TryParse(val, out int ti) && ti >= 1 && ti <= 12) { _targetInterval = ti; changed = true; }
                            break;
                    }
                }

                if (changed)
                {
                    _next.Clear();  // 参数变了，清空计时表让新值立刻生效
                    LuaCsLogger.Log(
                        $"[LAPA-AILod] 配置已重载 | enabled={_enabled} | " +
                        $"farRadius={_farRadius:F0} | idleInterval={_idleInterval:F2}s | " +
                        $"combatAuto={_combatAuto}");
                }
            }
            catch (Exception e)
            {
                LuaCsLogger.LogError("[LAPA-AILod] 配置文件读取失败: " + e.Message);
            }
        }

        // ---------- Patch 全部 Update 重载 ----------
        private static void PatchAll()
        {
            if (_harmony == null) return;
            try
            {
                Diag("PatchAll: 进入 try");
                var flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                var prefix = new HarmonyMethod(
                    AccessTools.Method(typeof(AILodPlugin), nameof(Prefix)));

                // ★ 关键：AI 角色实际执行的是 AICharacter.Update（override），
                //   挂在 Character.Update 上的 patch 对虚调用不生效 —— Prefix 一次都不会跑。
                //   所以直接挂所有「Character 子类自己声明的 Update」。
                int tried = 0;
                foreach (var t in typeof(Character).Assembly.GetTypes())
                {
                    try
                    {
                        if (!typeof(Character).IsAssignableFrom(t)) continue;
                        foreach (var m in t.GetMethods(flags))
                        {
                            if (m.Name != "Update") continue;
                            if (m.DeclaringType != t) continue;   // 只要自己声明的，排除继承来的
                            tried++;
                            try
                            {
                                _harmony.Patch(m, prefix: prefix);
                                _patched++;
                                Diag($"  patch 成功: {t.Name}.Update");
                            }
                            catch (Exception e)
                            {
                                Diag($"  patch 失败: {t.Name}.Update → {e.Message}");
                            }
                        }
                    }
                    catch { }
                }

                Diag($"PatchAll: Character 子类 Update 处理完 | 扫描 {tried} 个 | patch 成功 {_patched} 个");

                // 顺手挂上 EnemyAIController.UpdateTargets 节流
                try
                {
                    Diag("PatchAll: 开始处理 EnemyAIController");

                    var tPrefix = new HarmonyMethod(
                        AccessTools.Method(typeof(AILodPlugin), nameof(TargetPrefix)));
                    if (tPrefix == null) { Diag("!! TargetPrefix 方法找不到"); }
                    else { Diag("TargetPrefix 方法已找到"); }

                    Diag($"EnemyAIController 类型 = {typeof(EnemyAIController).FullName}");
                    var tFlags2 = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                    foreach (var tm in typeof(EnemyAIController).GetMethods(tFlags2))
                    {
                        if (tm.Name != "UpdateTargets") continue;
                        Diag($"找到 UpdateTargets: {tm.DeclaringType.Name}.{tm.Name}");
                        try
                        {
                            _harmony.Patch(tm, prefix: tPrefix);
                            _targetPatched++;
                            Diag($"UpdateTargets patch 成功 | 累计 {_targetPatched}");
                        }
                        catch (Exception te)
                        {
                            LuaCsLogger.LogError("[LAPA-AILod] patch UpdateTargets 单次失败: " + te.Message);
                        }
                    }
                    LuaCsLogger.Log(
                        $"[LAPA-TargetThrottle] UpdateTargets 已挂载 | 每 {_targetInterval} 帧算一次 | patch {_targetPatched} 个");
                }
                catch (Exception e2)
                {
                    LuaCsLogger.LogError("[LAPA-AILod] patch UpdateTargets 失败: " + e2.Message);
                }
            }
            catch (Exception e)
            {
                LuaCsLogger.LogError("[LAPA-AILod] PatchAll 失败: " + e.Message);
            }
        }

        // ---------- 目标选择节流 Prefix ----------
        private static bool TargetPrefix(EnemyAIController __instance)
        {
            if (_targetInterval <= 1 || __instance == null) return true;

            try
            {
                float now = (float)_clock.Elapsed.TotalSeconds;

                // 统计：首帧只计时，之后每 30 秒一次
                if (_nextTargetLog <= 0f)
                {
                    _nextTargetLog = now + 30f;
                }
                else if (now >= _nextTargetLog)
                {
                    _nextTargetLog = now + 30f;
                    long total = _targetSkipped + _targetPassed;
                    if (total > 0)
                    {
                        LuaCsLogger.Log(
                            $"[LAPA-TargetThrottle] 统计 | 跳过 {_targetSkipped} | 通过 {_targetPassed} | " +
                            $"跳过率 {(_targetSkipped * 100.0 / total):F1}% | 受伤唤醒 {_targetWake} | " +
                            $"间隔 {_targetInterval} 帧 | 最大重算间隔 {_targetMaxGap * 1000f:F0}ms | 计时表 {_targetFrames.Count} 个");
                    }
                }

                _targetFrames.TryGetValue(__instance, out int f);
                f++;

                // ★ 受伤唤醒：血量掉了就立刻重算目标，不再等满 N 帧。
                //   和 Character.Update 那层的 _damagedWake 对齐，避免「打了它一下，
                //   它还在拿上一次的目标列表」这种不对称。
                try
                {
                    Character tc = __instance.Character;
                    if (tc != null)
                    {
                        float hp = GetHealth(tc);
                        float lastHp;
                        if (_targetHealth.TryGetValue(tc, out lastHp) && hp < lastHp - 0.0001f)
                        {
                            _targetHealth[tc] = hp;
                            f = _targetInterval;      // 直接放行这一次
                            _targetWake++;
                        }
                        else
                        {
                            _targetHealth[tc] = hp;
                        }
                        if (_targetHealth.Count > 3000) _targetHealth.Clear();
                    }
                }
                catch { }

                if (f < _targetInterval)
                {
                    _targetFrames[__instance] = f;
                    _targetSkipped++;
                    return false;
                }

                _targetFrames[__instance] = 0;
                _targetPassed++;

                // 实测这次真正重算目标，离上一次隔了多久（把「理论值」换成真数字）
                try
                {
                    float prev;
                    if (_targetLastAt.TryGetValue(__instance, out prev))
                    {
                        float gap = now - prev;
                        if (gap > _targetMaxGap) _targetMaxGap = gap;
                    }
                    _targetLastAt[__instance] = now;
                    if (_targetLastAt.Count > 3000) _targetLastAt.Clear();
                }
                catch { }
                if (_targetFrames.Count > 3000) _targetFrames.Clear();
                return true;
            }
            catch
            {
                return true;
            }
        }

        // ---------- 读当前速度（反射，兼容任何数值类型）----------
        private static System.Reflection.PropertyInfo _speedProp;
        private static readonly object _speedLock = new object();

        // CurrentSpeed 是 public 属性，直接读 —— 原实现走 PropertyInfo.GetValue
        // 会 float 装箱再 Convert.ToSingle 拆箱，每帧上千次调用时开销明显。
        private static float GetSpeed(Character c)
        {
            try { return c.CurrentSpeed; }
            catch { return 0f; }
        }

        // ---------- 反射读血量（0~1） ----------
        private static float GetHealth(Character c)
        {
            try { return c.HealthPercentage; }
            catch { return 1f; }
        }

        // ---------- 战斗状态判定（每 0.5 秒一次）----------
        // 两条独立触发，任一成立即进入战斗（保持 CombatHoldSeconds 秒）：
        //   1) 我方队伍（同 TeamID）总血量下降 —— 有人在挨打
        //   2) 玩家 3000px 内存在 EnemyAIController 且其 State 为 Attack/Aggressive/PassiveAggressive
        //      —— 怪物已经进入攻击状态，即使玩家先手秒杀也算交火
        // 刻意不判断敌我关系（IsHostileTo），因为阵营配置可被任何 mod 覆盖。
        private static void UpdateCombatState(float now)
        {
            if (!_combatAuto)
            {
                _inCombat = false;
                _lastTeamHealth = -1f;
                _combatUntil = 0f;
                return;
            }

            if (now < _nextCombatCheck) return;
            _nextCombatCheck = now + 0.5f;

            // PvP 模式：没有「AI 参战」概念，战斗自适应直接失效
            // 注意：PvPMode 在 1.15 里是 internal，不能直接写 `is PvPMode`（CS0122），
            // 改用类型名判断，语义等价且不受可见性影响。
            try
            {
                var gm = GameMain.GameSession?.GameMode;
                if (gm != null && gm.GetType().Name.IndexOf("PvP", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    _inCombat = false;
                    _lastTeamHealth = -1f;
                    _combatUntil = 0f;
                    return;
                }
            }
            catch { }

            try
            {
                Character pc = Character.Controlled;
                if (pc == null || pc.IsDead)
                {
                    _inCombat = false;
                    _lastTeamHealth = -1f;
                    _combatUntil = 0f;
                    return;
                }

                Vector2 pPos = pc.WorldPosition;

                // ---- 判定 1：我方队伍掉血 ----
                var team = pc.TeamID;   // 1.15 是 CharacterTeamType 枚举
                float total = 0f;
                int count = 0;

                foreach (Character c in Character.CharacterList)
                {
                    if (c == null || c.IsDead || c.Removed) continue;
                    if (c.TeamID != team) continue;
                    total += GetHealth(c);
                    count++;
                }

                bool teamDamaged = false;
                if (count > 0)
                {
                    if (_lastTeamHealth >= 0f && total < _lastTeamHealth - 0.0001f)
                        teamDamaged = true;
                    _lastTeamHealth = total;
                }

                // ---- 判定 2：附近有怪物在攻击状态 ----
                bool enemyAttacking = false;
                if (!teamDamaged)
                {
                    foreach (Character c in Character.CharacterList)
                    {
                        if (c == null || c.IsDead || c.Removed) continue;
                        if (!(c.AIController is EnemyAIController eac)) continue;

                        AIState st = eac.State;
                        if (st != AIState.Attack
                            && st != AIState.Aggressive
                            && st != AIState.PassiveAggressive)
                            continue;

                        if (Vector2.DistanceSquared(c.WorldPosition, pPos) <= 3000f * 3000f)
                        {
                            enemyAttacking = true;
                            break;
                        }
                    }
                }

                // ---- 任一成立 → 战斗 ----
                if (teamDamaged || enemyAttacking)
                {
                    _combatUntil = now + CombatHoldSeconds;
                    // 只在「从非战斗变成战斗」时记一条 —— 原来每 0.5 秒一条，一小时 7200 行
                    bool wasCombat = (now < _combatUntil - CombatHoldSeconds + 0.01f);
                    if (!wasCombat)
                        Diag2($"战斗触发 | 掉血={teamDamaged} | 怪物攻击={enemyAttacking}");
                }

                bool wasIn = _inCombat;
                _inCombat = (now < _combatUntil);

                if (_inCombat != wasIn)
                {
                    LuaCsLogger.Log(
                        $"[LAPA-AILod] 战斗状态 {(_inCombat ? "开始" : "结束")} | " +
                        $"远场 {(_inCombat ? _farRadius * CombatFarScale : _farRadius):F0}px | t={now:F0}s");
                }
            }
            catch
            {
                _inCombat = false;
            }
        }

        // ---------- 到最近玩家的距离 ----------
        // 原来每个 AI 都遍历全场角色（30 AI × 50 角色 = 1500 次/帧），
        // 只为了挑出那 1~4 个玩家。改成缓存玩家位置，200ms 刷新一次。
        private static readonly List<Vector2> _playerPos = new List<Vector2>(8);
        private static float _playerPosAt = -999f;

        private static void RefreshPlayerPositions()
        {
            float now = (float)_clock.Elapsed.TotalSeconds;
            if (now - _playerPosAt < 0.2f) return;
            _playerPosAt = now;
            _playerPos.Clear();
            try
            {
                var list = Character.CharacterList;
                for (int i = 0; i < list.Count; i++)
                {
                    var other = list[i];
                    if (other == null || other.Removed) continue;
                    if (other.IsPlayer || other == Character.Controlled)
                        _playerPos.Add(other.WorldPosition);
                }
            }
            catch { }
        }

        private static float NearestPlayerDist(Character c)
        {
            RefreshPlayerPositions();
            float best = float.MaxValue;
            try
            {
                Vector2 p = c.WorldPosition;
                for (int i = 0; i < _playerPos.Count; i++)
                {
                    float dx = _playerPos[i].X - p.X;
                    float dy = _playerPos[i].Y - p.Y;
                    float d = (float)Math.Sqrt(dx * dx + dy * dy);
                    if (d < best) best = d;
                }
            }
            catch { }
            return best;
        }

        /// <summary>
        /// 统计输出。独立成方法，在 Prefix 最开头调用。
        /// 原来它写在「距离判定之后」——只要所有 AI 都在前面的关卡 return true，
        /// 就永远执行不到，漏斗和滞回一次都打不出来。
        /// </summary>
        private static void MaybeLogStats()
        {
            try
            {
                float now = (float)_clock.Elapsed.TotalSeconds;
                if (_nextStatsLog <= 0f) { _nextStatsLog = now + 30f; return; }
                if (now < _nextStatsLog) return;
                _nextStatsLog = now + 30f;
                // 先取快照再清零，否则下面打印出来的永远是 0。
                // （_next 本身不清：它是活跃状态，清了会让所有 AI 重新开始计时）
                long addsThisPeriod = _nextAdds;
                _nextAdds = 0;

                // 无条件打印漏斗（哪怕全 0，也能看出 patch 到底有没有在跑）
                DiagAndLog(
                    $"[LAPA-AILod] 漏斗 | Prefix命中 {_prefixHits} → 进入 {_entered} → 非玩家 {_notPlayer} → " +
                    $"活着 {_alive} → 有AI {_hasAI} → 非加压 {_pressureOk} → " +
                    $"操作中[排除] {_operatingOk} → Idle {_idleOk} → " +
                    $"静止 {_speedOk} → 远距 {_distOk}");

                long totalCalls = _skipped + _passed;
                if (totalCalls > 0)
                {
                    DiagAndLog(
                        $"[LAPA-AILod] 结果 | 跳过 {_skipped} | 通过 {_passed} | " +
                        $"跳过率 {(_skipped * 100.0 / totalCalls):F1}% | " +
                        $"受伤唤醒 {_damagedWake} | 计时表 {_next.Count} 个(本周期写入 {addsThisPeriod}) | " +
                        $"战斗={(_inCombat ? "是" : "否")} | 远场={(_inCombat ? _farRadius * CombatFarScale : _farRadius):F0}px | " +
                        $"间隔={(GameMain.IsMultiplayer ? Math.Min(_idleInterval, MultiplayerIdleIntervalCap) : _idleInterval):F2}s | " +
                        $"已patch {_patched} 个 | 视野保护 {_viewOk}");
                    DiagAndLog(
                        $"[LAPA-AILod] 滞回 | 切换 {_lodFlips} 次（其中移动退出 {_moveExit}） | 降频中 {_isLod.Count} 个 | " +
                        $"进入阈值={(_inCombat ? _farRadius * CombatFarScale : _farRadius):F0}px " +
                        $"退出阈值={(_inCombat ? _farRadius * CombatFarScale : _farRadius) * LodExitRatio:F0}px");
                }
                else
                {
                    DiagAndLog("[LAPA-AILod] 结果 | 还没有 AI 走到降频判定（看漏斗断在哪一步）");
                }
            }
            catch { }
        }

        // ---------- 节流 Prefix ----------
        /// <summary>
        /// Harmony 入口。只做线程内深度控制，真正的判断在 PrefixCore。
        ///
        /// 为什么需要这一层：
        ///   AICharacter.Update 内部调用 base.Update()，也就是 Character.Update。
        ///   PatchAll 把「Character 自己声明的 Update」和「AICharacter 自己声明的 Update」
        ///   都挂了 Prefix，所以一次 AI 逻辑更新会进这个方法两次。
        ///   不做深度控制的话，Prefix 命中数翻倍、降频判断被重复执行，
        ///   还会让「跳过率」这类统计失真。
        /// </summary>
        private static bool Prefix(Character __instance)
        {
            if (_aiDepth > 0) return true;   // 内层（base.Update）直接放行
            _aiDepth = 1;
            try
            {
                return PrefixCore(__instance);
            }
            finally
            {
                _aiDepth = 0;
            }
        }

        private static bool PrefixCore(Character __instance)
        {
            _prefixHits++;   // 无论后面走哪条路，先记账
            CheckConfigReload();
            if (!_enabled || __instance == null) return true;

            // 多人：只让权威（服务端 / 主机）降 AI 频率。
            // 纯客户端对 AICharacter.Update 降频，AI 的动画和音效会明显卡顿，
            // 而 AI 决策本来就在服务端跑，客户端降频没有任何收益。
            if (!IsAuthority()) return true;

            try
            {
                if (_entered == 0)
                {
                    DiagAndLog("[LAPA-AILod] Prefix 首次被调用 —— Harmony patch 已生效");
                }
                _entered++;

                // 统计输出放在最前面：不受后面任何 return true 影响
                MaybeLogStats();

                // 战斗状态判定（内部 0.5 秒节流）
                UpdateCombatState((float)_clock.Elapsed.TotalSeconds);

                if (__instance.IsPlayer) return true;
                if (__instance == Character.Controlled) return true;
                _notPlayer++;

                if (__instance.IsDead) return true;
                _alive++;

                if (__instance.AIController == null) return true;   // 非 AI 控制
                _hasAI++;

                // ★ 处于超压环境（潜艇外深水）→ 一律不降频。
                //   水压伤害的判定写在 Character.Update 里，跳过期间不扣血，
                //   等轮到时一次性补上，表现成「时不时突然被水压」。
                if (__instance.InPressure) return true;
                _pressureOk++;

                // ★ 正在操作某个物品/设施（炮台、装弹器、控制器、抓人、维修…）→ 一律不降频。
                //   AI 站着操作炮台时速度≈0、AIState 可能仍是 Idle，会被误判成「可降频」，
                //   跳过 Character.Update 后姿态/动画不刷新，表现就是「AI 在抽抽」。
                try
                {
                    // HasSelectedAnyItem：选中了主/副手持物品（炮台、装弹器、控制器…）
                    if (__instance.HasSelectedAnyItem)
                    {
                        _operatingOk++;
                        return true;
                    }
                    // SelectedCharacter：正在抓人 / 施救 / 被拖拽
                    if (__instance.SelectedCharacter != null)
                    {
                        _operatingOk++;
                        return true;
                    }
                }
                catch { }

                // 非闲置状态（战斗/追击/逃跑）→ 全速（用字符串比较，避免枚举值名不确定）
                try { if (!__instance.AIState.ToString().Contains("Idle")) return true; } catch { }
                _idleOk++;

                // ★ 在移动的单位一律不降频（怪物游动、NPC 走路都不会卡顿）
                //   用反射读 CurrentSpeed，避免类型不确定导致编译失败
                if (Math.Abs(GetSpeed(__instance)) > _movingSpeed) return true;
                _speedOk++;

                // 玩家附近 → 全速（带滞回，避免边界抖动）
                float effectiveFar = _inCombat ? (_farRadius * CombatFarScale) : _farRadius;
                float farIn = effectiveFar;                        // 超过这个 → 进入降频
                float farOut = effectiveFar * LodExitRatio;         // 低于这个 → 退出降频
                float distNow = NearestPlayerDist(__instance);

                // 视野硬保护 ①：固定距离内一律不降频。
                //
                // 多人时这个半径必须放大：NearestPlayerDist 覆盖所有玩家，
                // 但 900px 小于一个屏幕的高度，客户端玩家在 900px 外仍可能看得见
                // 被降频的 AI。主机的 IsVisible 只反映主机自己的相机，帮不上客户端，
                // 所以靠距离兜底 —— 多人用 1400px（约一个屏幕），单人保持 900px。
                float viewGuard = GameMain.IsMultiplayer
                    ? Math.Max(LodViewGuardPx, MultiplayerViewGuardPx)
                    : LodViewGuardPx;
                if (distNow < viewGuard) return true;

                // 视野硬保护 ②：只要在当前相机的可见范围内，一律不降频。
                //
                // 为什么单靠距离不够：900px 外但屏幕上能看到的 AI，
                // 一旦被降频就表现为「站着不动 0.35 秒」，玩家看到的就是卡住。
                //
                // Character.DoVisibilityCheck(Camera) 用相机 WorldView 与角色包围盒
                // （GetMaxExtent + 所有肢体灯光范围）做相交判断，比固定像素更贴近
                // 「玩家真的能看见」。服务端 / 专用服务器没有相机，IsVisible 恒为 false，
                // 这条不会误触发，也不影响服务端的降频收益。
                try { if (__instance.IsVisible) { _viewOk++; return true; } } catch { }

                bool wasLod;
                _isLod.TryGetValue(__instance, out wasLod);

                float lodNow = (float)_clock.Elapsed.TotalSeconds;
                float lastSwitchAt;
                _lodSwitchAt.TryGetValue(__instance, out lastSwitchAt);
                bool inHold = (lodNow - lastSwitchAt) < LodMinHoldSec;   // 切换 CD 中

                if (wasLod)
                {
                    // ① 位置检测：降频期间还在位移 → 它在动，立刻退出
                    try
                    {
                        Vector2 lastP;
                        if (_lodPos.TryGetValue(__instance, out lastP))
                        {
                            Vector2 curP = __instance.WorldPosition;
                            float dx = curP.X - lastP.X;
                            float dy = curP.Y - lastP.Y;
                            if (dx * dx + dy * dy > LodMoveExitSq)
                            {
                                _isLod[__instance] = false;
                                _lodSwitchAt[__instance] = lodNow;
                                _lodPos.Remove(__instance);
                                _lodFlips++;
                                _moveExit++;
                                return true;
                            }
                            _lodPos[__instance] = curP;
                        }
                        else
                        {
                            _lodPos[__instance] = __instance.WorldPosition;
                        }
                    }
                    catch { }

                    // ② 距离检测：明显靠近（< farOut）才恢复全速
                    if (distNow <= farOut)
                    {
                        if (inHold)
                        {
                            // CD 中：保持降频，等冷却结束再切
                        }
                        else
                        {
                            _isLod[__instance] = false;
                            _lodSwitchAt[__instance] = lodNow;
                            _lodPos.Remove(__instance);
                            _lodFlips++;
                            return true;
                        }
                    }
                    // 否则继续保持降频（继续往下走）
                }
                else
                {
                    if (distNow <= farIn)
                    {
                        return true;      // 全速
                    }
                    if (inHold)
                    {
                        return true;      // CD 中：保持全速
                    }
                    // 首次越界：标记为降频
                    _isLod[__instance] = true;
                    _lodSwitchAt[__instance] = lodNow;
                    _lodFlips++;
                }
                _distOk++;

                // 受伤检测：血量下降 → 立刻退出降频
                float hp = GetHealth(__instance);
                float lastHp;
                if (_lastHealth.TryGetValue(__instance, out lastHp))
                {
                    if (hp < lastHp - 0.0001f)
                    {
                        _next.Remove(__instance);   // 清掉降频计时
                        _lastHealth[__instance] = hp;
                        _damagedWake++;
                        return true;                // 立刻完整执行一次
                    }
                }
                _lastHealth[__instance] = hp;

                float now = (float)_clock.Elapsed.TotalSeconds;

                float next;
                if (_next.TryGetValue(__instance, out next) && now < next)
                {
                    _skipped++;
                    return false;      // 跳过这次 Update
                }

                if (_next.Count > 3000) { _next.Clear(); _isLod.Clear(); _lodSwitchAt.Clear(); _lodPos.Clear(); }
                // 多人时把间隔压到 0.12 秒以内：
                // 降频窗口本来就被视野保护收窄到 1600~2000px，
                // 再加上更短的间隔，客户端几乎察觉不到。
                float effIdle = GameMain.IsMultiplayer
                    ? Math.Min(_idleInterval, MultiplayerIdleIntervalCap)
                    : _idleInterval;
                _next[__instance] = now + effIdle;
                _nextAdds++;
                _passed++;

                if (_next.Count > 3000) _next.Clear();
                if (_lastHealth.Count > 3000) _lastHealth.Clear();
                return true;
            }
            catch
            {
                return true;           // 异常放行
            }
        }

        // ---------- 外部可调 ----------
        // ---------- 供 Lua 读取当前内存值（验证 GUI 是否真的调到了 C#） ----------
        public static bool GetEnabled() { return _enabled; }
        public static float GetFarRadius() { return _farRadius; }
        public static float GetIdleInterval() { return _idleInterval; }
        public static long GetSkipped() { return _skipped; }
        public static long GetPassed() { return _passed; }

        public static void SetEnabled(bool v) { _enabled = v; LuaCsLogger.Log("[LAPA-AILod] enabled=" + v); }
        public static void SetFarRadius(float r)
        {
            if (r < 100f) r = 100f;
            if (r > 100000f) r = 100000f;
            _farRadius = r;
            LuaCsLogger.Log("[LAPA-AILod] farRadius=" + r.ToString("F0"));
        }
        public static void SetIdleInterval(float s)
        {
            if (s < 0.05f) s = 0.05f;
            _idleInterval = s;
            LuaCsLogger.Log("[LAPA-AILod] idleInterval=" + s.ToString("F2"));
        }
        public static string Stats()
        {
            return string.Format("patched={0} passed={1} skipped={2} far={3:F0} interval={4:F2}s enabled={5}",
                _patched, _passed, _skipped, _farRadius, _idleInterval, _enabled);
        }
    }
}
