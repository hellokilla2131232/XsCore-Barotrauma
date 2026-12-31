-- =====================================================================
-- cl_ailod — AILod 参数设置面板 + 控制台命令
--
-- 依赖：00_easysettings.lua（必须按文件名排在前面先加载）
--
-- 配置文件：AILod.cfg（游戏根目录，纯 key=value 格式）
--
-- 【四个已踩的坑，改代码时别踩回去】
--   1. TickBox / Slider 的 parent 必须传 list.Content，
--      不能传 list 本身。GUIListBox 不允许直接加子元素，
--      会抛 "Children were added to GUIListBox" 并让游戏崩溃。
--
--   2. GUIScrollBar.BarScrollValue 收发都是【实际值】，不是 0~1 比例。
--      源码：get => BarScroll * (Range.Y - Range.X) + Range.X;
--            set => BarScroll = (value - Range.X) / (Range.Y - Range.X);
--      如果误传比例（如 0.45），会被当成 0.45 这个实际值处理，
--      BarScroll 算出来是负数并 clamp 到 0，滑块贴最左端。
--
--   3. GUI.TextBlock 创建后文本是写死的，不会自动刷新。
--      要实时显示滑块的值，必须保存引用并改它的 .Text。
--
--   4. GUITextBox.OnEnterPressed 的签名是
--      Func<GUITextBox, string, bool>，Lua 里要 return true 表示已处理，
--      否则文本框会按默认逻辑处理（可能导致值被吃掉）。
-- =====================================================================

-- 配置文件路径
-- 【关键】LuaCs 的 File.* 只能写「模组目录」。
--   PF 的做法：PerformanceFix.Path = ...  然后 File.Write(Path .. "/config.json")
--   `...` 是 LuaCs 传给 Autorun 脚本的 varargs，值就是模组根目录。
--   游戏根目录对 Lua 是只读的（写了静默失败），必须用模组目录。
local MOD_PATH = select(1, ...)

-- 双语文案：英文时取英文，中文/未加载时取中文
local L = _G.LAPA_L or function(zh, en) return zh end

local function GetCfgPath()
    if type(MOD_PATH) == "string" and MOD_PATH ~= "" then
        return MOD_PATH .. "/AILod.cfg"
    end

    -- 拿不到 varargs 时退回游戏根目录（C# 那边也用同一逻辑）
    local ok, base = pcall(function()
        return System.AppDomain.CurrentDomain.BaseDirectory
    end)
    if ok and base and base ~= "" then
        return base .. "AILod.cfg"
    end

    return "AILod.cfg"
end

local CFG_PATH = GetCfgPath()
local CFG_FILE = CFG_PATH

-- 模组版本（发版时由 .github/scripts/bump-version.ps1 自动同步，别手改）
local MOD_VERSION = "1.6.0"

local defaults = {
    farRadius      = 1510,
    idleInterval   = 0.35,
    enabled        = true,
    combatAuto     = true,    -- 战斗时自动缩小远场半径
    statusMode     = "safe",   -- StatusEffect 节流强度：safe（默认，最保守）/ medium
    targetInterval = 5,       -- 目标重算间隔（帧），1=每帧
    itemsCacheTtl  = 0.50,    -- 物品表缓存 TTL（秒）
    behaviorExempt = 1,       -- 1=可手持/武器/引信 的效果不节流
    payloadExempt  = 1,       -- 1=带伤害/爆炸的效果不节流
    itemSpread     = 4,       -- 物品时间片分散：0=关 2/4/8/16（Controller 已豁免，椅子/炮塔不受影响）
    itemSpreadAccum = 0,      -- 1=累积 deltaTime 0=不累积
    modAttrib      = 0,       -- 1=启用模组级耗时归因（排查用）
    diag           = 0,       -- 诊断等级 0=关(默认，不写任何日志文件) 1=基础 2=全量
    applyInterval  = 3,       -- Character.ApplyStatusEffects 帧节流：0/1=关 N=每N帧一次
    seInterval     = 1,       -- StatusEffect.UpdateAll 帧节流：0/1=关 N=每N帧一次（默认每帧，避免炮塔瞄准/朝向表现打架）
    lightShadowOff = 0,       -- 1=关闭光源的阴影投射（默认关，保留原版画面）
    lightBehindOff = 0,       -- 1=关闭潜艇背光渲染（默认关，保留原版画面）
    visibleLightLimit = 0,    -- 0=不干预 16~512=参与光照贴图的光源上限
    particleLimit = 0,        -- 0=不干预 16~5000=粒子总数上限
    adaptiveQuality = 1,      -- 1=柔性自适应（卡了自动降质，默认开）
    experimental   = 1,       -- 1=允许实验性功能（默认开启，见面板说明）
    projInterval  = 3,       -- Character.UpdateProjSpecific 帧节流：0/1=关 N=每N帧
    cacheItemComponent = 0,    -- 1=缓存 Item.GetComponent<T> 结果
    cacheActiveEffect  = 0,    -- 1=缓存 Affliction.GetActiveEffect 档位
    cacheHulls         = 0,    -- 1=缓存 Submarine.GetHulls
    cachePlayerDist    = 1,    -- 1=缓存 GetDistanceToClosestPlayer（原版 O(n^2) 遍历）
    playerDistFrames   = 8,    -- 距离缓存多少帧重算一次
    language           = "auto", -- 界面语言：auto=跟随游戏/系统，zh=中文，en=English
}

-- statusMode 合法值（顺序即显示顺序）
-- 注意：标签必须在 BuildPanel 里用 L(m.zh, m.en) 现取，不能在这里提前求值。
-- 提前求值的话，进游戏后切换语言、重开面板时这两个标签还是旧语言（中文残留）。
local STATUS_MODES = {
    { key = "safe",   zh = "安全（只拦 Always，兼容所有 mod）", en = "Safe (Always only; works with all mods)" },
    { key = "medium", zh = "中等（排除反应堆/泵/照明/门）",       en = "Medium (excludes reactor/pump/lights/doors)" },
}

-- 滑块范围
local DIST_MIN, DIST_MAX = 1000, 12000
local IV_MIN,   IV_MAX   = 0.1,  2.0
local TI_MIN,   TI_MAX   = 1,    12      -- 目标重算间隔（帧）
local TTL_MIN,  TTL_MAX  = 0.1,  3.0     -- 物品表缓存 TTL（秒）

-- 建议范围（写进小贴士）
local DIST_SUGGEST = "1500 ~ 3000"
local IV_SUGGEST   = "0.20 ~ 0.35"

local cfg = {}
local _saveLogged = false

-- ---------- 接入 C# 的 AILodPlugin（直改内存字段，不依赖文件） ----------
-- 注意时序：Lua autorun 的执行早于 C# 插件类型注册，第一次绑定时类型往往还不存在。
-- 原来只试一次就放弃 → 面板永远退化成「只读 cfg」，控制台一路红字。
-- 这里改成：失败就逐帧重试，最多 60 帧（约 1 秒），成功即解绑。
local AILodCs = nil

local function TryBindAILod()
    -- 第一步：直接 CreateStatic（类型已注册时最快）
    local ok, v = pcall(function()
        return LuaUserData.CreateStatic("LAPA.AILod.AILodPlugin")
    end)
    if ok and v ~= nil then return v end

    -- 第二步：先 RegisterType 再 CreateStatic
    local ok2, v2 = pcall(function()
        LuaUserData.RegisterType("LAPA.AILod.AILodPlugin")
        return LuaUserData.CreateStatic("LAPA.AILod.AILodPlugin")
    end)
    if ok2 and v2 ~= nil then return v2 end

    return nil, (v2 ~= nil and v2 or v)
end

do
    local bound, err = TryBindAILod()
    if bound ~= nil then
        AILodCs = bound
        print(L("[AILod] C# 接入成功", "[AILod] C# plugin connected"))
    else
        -- LuaCs 的 RegisterType 只对自家加载的程序集有效，对动态编译的插件程序集无效，
        -- 所以这里多半拿不到静态类型。改成「配置同步模式」：面板写 cfg，C# 每 5 秒热重载。
        -- 仍保留少量重试（兼容某些 LuaCs 版本），但不再刷「未接入」。
        print(L("[AILod] 配置同步模式（面板改动经 AILod.cfg 生效，约 5 秒）", "[AILod] Config sync mode (panel changes apply via AILod.cfg, ~5s)"))
        local tries = 0
        Hook.Add("think", "LAPAAILodBindCs", function()
            tries = tries + 1
            local got = TryBindAILod()
            if got ~= nil then
                AILodCs = got
                print(L("[AILod] C# 接入成功（第 ", "[AILod] C# plugin connected (attempt ") .. tries .. L(" 次重试）", ")"))
                Hook.Remove("think", "LAPAAILodBindCs")
                return
            end
            if tries >= 60 then
                print(L("[AILod] 配置同步模式已确认（C# 每 5 秒读 AILod.cfg）", "[AILod] Config sync confirmed (C# reads AILod.cfg every 5s)"))
                Hook.Remove("think", "LAPAAILodBindCs")
            end
        end)
    end
end

-- 把当前值推给 C#（失败静默，不影响 GUI）
local function PushToCs()
    if not AILodCs then return end
    pcall(function() AILodCs.SetEnabled(cfg.enabled) end)
    pcall(function() AILodCs.SetFarRadius(cfg.farRadius) end)
    pcall(function() AILodCs.SetIdleInterval(cfg.idleInterval) end)
end

-- GUIComponent.ComponentState 用到的静态类。
-- 00_easysettings.lua 里虽然有一份，但那是 local 的，跨文件取不到 ——
-- 之前 PF 在的时候可能蹭到了它创建的全局，PF 卸载后就 nil 了，
-- 点勾选框直接报 "attempt to index a nil value"。
-- 这里自己建一份，失败也不影响（下面用 pcall 兜底）。
local GUIComponent = nil
pcall(function()
    if LuaUserData ~= nil and LuaUserData.CreateStatic ~= nil then
        GUIComponent = LuaUserData.CreateStatic("Barotrauma.GUIComponent")
    end
end)

local function Clamp(v, mn, mx)
    if v < mn then return mn end
    if v > mx then return mx end
    return v
end

---------------------------------------------------------------------
-- 创建可输入的文本框
-- Barotrauma 没有 GUI.TextBox，只有：
--   GUI.CreateTextBoxWithPlaceholder(rectT, text, LocalizedString placeholder)
-- 若创建失败则退化为只读 TextBlock，保证面板不会崩。
---------------------------------------------------------------------
local textBoxAvailable = nil   -- nil=未探测, true/false=结果

local function MakeValueBox(parent, value)
    local rectT = GUI.RectTransform(Vector2(0.35, 0.055), parent)

    -- 首次调用时探测
    if textBoxAvailable == nil then
        local ok = pcall(function()
            local probe = GUI.CreateTextBoxWithPlaceholder(rectT, "0", nil)
            if probe == nil then error("nil") end
            -- 探测用，立刻移除
            if probe.Parent then probe.Parent.RemoveChild(probe) end
        end)
        textBoxAvailable = ok and true or false
        if not textBoxAvailable then
            print(L("[AILod] 提示：本版本无可用输入框 API，改用手动输入模式（用 cl_ailod 命令设值）", "[AILod] Note: no text input API available; use cl_ailod commands to set values"))
        end
        -- 探测的 rectT 已被消耗，重建一个
        rectT = GUI.RectTransform(Vector2(0.35, 0.055), parent)
    end

    if textBoxAvailable then
        local ok, box = pcall(function()
            return GUI.CreateTextBoxWithPlaceholder(rectT, value, nil)
        end)
        if ok and box ~= nil then
            return box, true
        end
        textBoxAvailable = false
    end

    -- 退化：只读文本
    return GUI.TextBlock(rectT, value, nil, nil), false
end

---------------------------------------------------------------------
-- 读写配置
---------------------------------------------------------------------
local function ResetToDefaults()
    for k, v in pairs(defaults) do cfg[k] = v end
end

local function LoadCfg()


-- 配置文件存在性检查延后到 BuildPanel 之后
    ResetToDefaults()

    local ok, content = pcall(function()
        return System.IO.File.ReadAllText(CFG_PATH)
    end)
    if not ok or content == nil or content == "" then
        -- 退化：再试一次 LuaCs 的 File.Read
        local ok2, c2 = pcall(function() return File.Read(CFG_PATH) end)
        if not ok2 or c2 == nil then return end
        content = c2
    end

    for line in content:gmatch("[^\r\n]+") do
        local k, v = line:match("^%s*([%w_]+)%s*=%s*(.-)%s*$")
        if k and v and v ~= "" then
            if v == "true" then
                cfg[k] = true
            elseif v == "false" then
                cfg[k] = false
            else
                local n = tonumber(v)
                cfg[k] = n or v
            end
        end
    end
end

local function SaveCfg()
    local lines = {}
    local written = {}

    -- 1) 已知字段按固定顺序写，保证文件可读性
    local order = {
        "language", "farRadius", "idleInterval", "enabled", "combatAuto", "statusMode",
        "targetInterval", "itemsCacheTtl", "behaviorExempt", "payloadExempt",
        "itemSpread", "itemSpreadAccum", "modAttrib", "diag", "applyInterval", "projInterval", "seInterval", "lightShadowOff", "lightBehindOff", "visibleLightLimit", "particleLimit", "adaptiveQuality", "experimental", "cacheItemComponent", "cacheActiveEffect", "cacheHulls", "cachePlayerDist", "playerDistFrames",
    }
    for _, k in ipairs(order) do
        if cfg[k] ~= nil then
            lines[#lines + 1] = string.format("%s=%s", k, tostring(cfg[k]))
            written[k] = true
        end
    end

    -- 2) 未知字段原样保留（C# 侧或用户手工加的其它配置项，不能被冲掉）
    local extra = {}
    for k, v in pairs(cfg) do
        if not written[k] then extra[#extra + 1] = k end
    end
    table.sort(extra)
    for _, k in ipairs(extra) do
        lines[#lines + 1] = string.format("%s=%s", k, tostring(cfg[k]))
    end

    local content = table.concat(lines, "\n") .. "\n"

    -- 1) System.IO + UTF8（无 BOM）
    local ok = pcall(function()
        System.IO.File.WriteAllText(CFG_PATH, content,
            System.Text.UTF8Encoding(false))
        return true
    end)
    if ok then
        if not _saveLogged then
            _saveLogged = true
            print(L("[AILod] 配置已写入: ", "[AILod] Config written: ") .. tostring(CFG_PATH))
        end
        return true
    end

    -- 2) LuaCs 的 File.WriteAllText
    ok = pcall(function() File.WriteAllText(CFG_PATH, content) end)
    if ok then return true end

    -- 3) LuaCs 的 File.Write
    ok = pcall(function() File.Write(CFG_PATH, content) end)
    return ok
end

LoadCfg()

-- ===================== 实验性功能护栏 =====================
--
-- 有些功能能省一点，但代价不明确、或者会和其他 mod 打架。
-- 把它们收在 experimental 后面，默认全部关闭。
--
-- 为什么要在 LoadCfg 之后无条件跑一次：
--   用户可能手动改 AILod.cfg 把 itemSpread=4 写进去，绕过面板。
--   这里做一道兜底，只要 experimental=0，就无条件归零。
--
-- 面板上关闭 experimental 时也会调用同一个函数，保证当场生效。
local EXPERIMENTAL_KEYS = {
    "itemSpread",          -- 物品时间片
    "itemSpreadAccum",     -- 时间累积补偿
    "cacheItemComponent",  -- 缓存组件查找
    "cacheActiveEffect",   -- 缓存效果档位
    "cacheHulls",          -- 缓存船体列表
    "adaptiveQuality",     -- 柔性降质
}

local function EnforceExperimentalGuard()
    if (cfg.experimental or 0) ~= 0 then return false end
    local changed = false
    for _, k in ipairs(EXPERIMENTAL_KEYS) do
        if (cfg[k] or 0) ~= 0 then
            cfg[k] = 0
            changed = true
        end
    end
    return changed
end

-- 护栏改了值就立刻落盘：C# 侧读的是文件，不是 Lua 内存里的 cfg。
-- 不保存的话，手工写 experimental=0 + itemSpread=4 依然会被 C# 执行。
-- 只在确实有改动时保存，避免启动时每次重写触发热重载循环。
if EnforceExperimentalGuard() then
    SaveCfg()
end

---------------------------------------------------------------------
-- GUI 面板
---------------------------------------------------------------------
-- 高级面板在 easySettings.Settings 里的下标：语言切换时要同步刷新菜单名
local advancedMenuIndex = nil

local function BuildPanel()
    if not _G.easySettings then
        print(L("[AILod] 警告：easysettings 未加载，设置面板不可用（命令仍可用）", "[AILod] Warning: easysettings not loaded; settings panel unavailable (commands still work)"))
        return
    end

    easySettings.AddMenu("LAPA · AI LOD", function (frame)
        local list = easySettings.BasicList(frame, Vector2(0.72, 0.85))
        local content = list.Content          -- 坑1：必须用 Content
        local rt = content.RectTransform

        -- 标题
        GUI.TextBlock(GUI.RectTransform(Vector2(1, 0.05), rt),
            "LAPA v" .. MOD_VERSION .. L("  ·  AI LOD 设置", "  ·  AI LOD Settings"), nil, nil)
        GUI.TextBlock(GUI.RectTransform(Vector2(1, 0.05), rt),
            L("远处站着不动的 AI 会被降频，减少 Update 调用。", "Distant idle AI are updated less often to reduce Update calls."), nil, nil)

        -------------------------------------------------------------
        -- 语言：勾选 = English；不勾选 = 跟随游戏/系统语言（auto）
        -------------------------------------------------------------
        easySettings.TickBox(content, L("English 界面（取消勾选 = 跟随游戏语言）", "English UI (unchecked = follow game language)"), function (state)
            cfg.language = state and "en" or "auto"
            SaveCfg()
            if _G.LAPA_SET_LANG then _G.LAPA_SET_LANG(cfg.language) end
            -- ESC 菜单里的「LAPA · 高级」按钮是每次打开暂停菜单时从 easySettings.Settings 现取的，
            -- 这里把名字换掉，下次打开暂停菜单就是新语言，不用重启。
            if advancedMenuIndex ~= nil and easySettings.Settings[advancedMenuIndex] ~= nil then
                easySettings.Settings[advancedMenuIndex].Name = L("LAPA · 高级", "LAPA · Advanced")
            end
        end, tostring(cfg.language or "auto"):lower() == "en")

        GUI.TextBlock(GUI.RectTransform(Vector2(1, 0.05), rt),
            L("切换语言后重开本面板（ESC → 再打开）即可生效。", "Reopen this panel (ESC, then open again) for the language change to take effect."), nil, nil)

        -- ---- 开关 ----
        easySettings.TickBox(content, L("启用 AILod", "Enable AILod"), function (state)
            cfg.enabled = state
            if AILodCs then
                pcall(function() AILodCs.SetEnabled(state) end)
            end
            SaveCfg()
        end, cfg.enabled)

        -- 战斗自适应开关
        easySettings.TickBox(content, L("战斗时自动缩小远场（推荐开启）", "Shrink far radius in combat (recommended)"), function (state)
            cfg.combatAuto = state
            SaveCfg()
        end, cfg.combatAuto)

        GUI.TextBlock(GUI.RectTransform(Vector2(1, 0.05), rt),
            L("玩家 3000px 内出现 >=2 个其他角色时判定为战斗中，\n", "Combat is counted when >=2 other characters are within 3000px of the player,\n") ..
            L("远场半径自动缩到 25%（例如 2000 → 500），打完自动恢复。", "the far radius shrinks to 25% (e.g. 2000 → 500) and restores after combat."), nil, nil)

        -------------------------------------------------------------
        -- StatusEffect 节流模式（三选一，互斥）
        -------------------------------------------------------------
        GUI.TextBlock(GUI.RectTransform(Vector2(1, 0.04), rt),
            L("StatusEffect 节流模式（修改后需重启游戏才生效）", "StatusEffect throttling mode (restart required)"), nil, nil)

        local modeTicks = {}
        for i, m in ipairs(STATUS_MODES) do
            modeTicks[i] = easySettings.TickBox(content, L(m.zh, m.en), function (state)
                if state then
                    cfg.statusMode = m.key
                    -- 互斥：取消其它两个
                    for j, _ in ipairs(STATUS_MODES) do
                        if j ~= i and modeTicks[j] then
                            modeTicks[j].Selected = false
                        end
                    end
                    SaveCfg()
                    print(L("[AILod] 节流模式 = ", "[AILod] throttle mode = ") .. m.key .. L("（重启游戏后生效）", " (takes effect after restart)"))
                else
                    -- 不允许全部取消：恢复当前选中的那个
                    local cur = tostring(cfg.statusMode or "safe")
                    if cur == m.key and modeTicks[i] then
                        modeTicks[i].Selected = true
                    end
                end
            end, tostring(cfg.statusMode or "safe") == m.key)
        end

        GUI.TextBlock(GUI.RectTransform(Vector2(1, 0.06), rt),
            L("安全 = 只拦 type=Always，任何 mod 都不会坏（默认，推荐）\n", "Safe = only throttle type=Always; should not break any mod (default, recommended)\n") ..
            L("中等 = 多拦 OnActive，但排除反应堆/泵/照明/门/潜水服等 30 类设备（拦截率约 35%）", "Medium = also throttles OnActive, excluding reactor/pump/lighting/door/suit and ~30 equipment types (~35% blocked)"),
            nil, nil)

        -------------------------------------------------------------
        -- 距离：输入框 + 滑块
        -------------------------------------------------------------
        local distBox, distSlider, distEditable
        local syncing = false

        local function ApplyDistance(v, fromSlider)
            if syncing then return end
            syncing = true
            -- 用 pcall 包住整个函数体：
            -- distBox.Text / distSlider.BarScrollValue 在面板已关闭或被 GC 时会抛异常，
            -- 一旦抛在 syncing = false 之前，这个标志就永久卡在 true，
            -- 之后所有拖动都被开头的 `if syncing then return end` 吃掉 ——
            -- 表现就是「改了没反应」。
            local ok, err = pcall(function()
                v = math.floor(Clamp(tonumber(v) or cfg.farRadius, DIST_MIN, DIST_MAX))
                cfg.farRadius = v
                if distBox then pcall(function() distBox.Text = tostring(v) end) end
                if not fromSlider and distSlider then
                    pcall(function() distSlider.BarScrollValue = v end)
                end
                if AILodCs then
                    pcall(function() AILodCs.SetFarRadius(cfg.farRadius) end)
                end
                local saved = SaveCfg()
                if not saved then
                    print(L("[AILod] 警告：配置写入失败，改动可能不会生效", "[AILod] Warning: failed to write config; changes may not take effect"))
                end
            end)
            syncing = false
            if not ok then
                print(L("[AILod] ApplyDistance 出错: ", "[AILod] ApplyDistance error: ") .. tostring(err))
            end
        end

        GUI.TextBlock(GUI.RectTransform(Vector2(1, 0.04), rt),
            L("远场半径（px）", "Far radius (px)"), nil, nil)

        distBox, distEditable = MakeValueBox(rt, tostring(math.floor(cfg.farRadius)))
        if distEditable and distBox then
            -- 坑4：返回 true 表示已处理
            distBox.OnEnterPressed = function (tb, text)
                local n = tonumber(text)
                if n then
                    ApplyDistance(n, false)
                else
                    tb.Text = tostring(math.floor(cfg.farRadius))   -- 无效则回滚
                end
                return true
            end
        end

        distSlider = easySettings.Slider(content, DIST_MIN, DIST_MAX, function (v)
            ApplyDistance(v, true)
        end, cfg.farRadius)

        GUI.TextBlock(GUI.RectTransform(Vector2(1, 0.03), rt),
            string.format(L("范围 %d ~ %d    │    建议 %s", "Range %d ~ %d    │    suggested %s"), DIST_MIN, DIST_MAX, DIST_SUGGEST),
            nil, nil)
        GUI.TextBlock(GUI.RectTransform(Vector2(1, 0.05), rt),
            L("超过此距离的站桩 AI 才降频。越大越省，但远处 AI 的动作会变迟钝。", "Only idle AI farther than this are throttled. Larger saves more, but distant AI react slower."), nil, nil)

        -------------------------------------------------------------
        -- 间隔：输入框 + 滑块
        -------------------------------------------------------------
        local ivBox, ivSlider, ivEditable
        local syncingIv = false

        local function ApplyInterval(v, fromSlider)
            if syncingIv then return end
            syncingIv = true
            -- 和 ApplyDistance 同样的原因：ivBox.Text / ivSlider.BarScrollValue
            -- 在面板关闭后会抛，一旦抛在 syncingIv = false 之前，
            -- 后面所有改动都会被开头的 return 吃掉。
            local ok, err = pcall(function()
                v = Clamp(tonumber(v) or cfg.idleInterval, IV_MIN, IV_MAX)
                -- 保留两位小数
                v = math.floor(v * 100 + 0.5) / 100
                cfg.idleInterval = v
                if ivBox then pcall(function() ivBox.Text = string.format("%.2f", v) end) end
                if not fromSlider and ivSlider then
                    pcall(function() ivSlider.BarScrollValue = v end)
                end
                if AILodCs then
                    pcall(function() AILodCs.SetIdleInterval(cfg.idleInterval) end)
                end
                local saved = SaveCfg()
                if not saved then
                    print(L("[AILod] 警告：配置写入失败，改动可能不会生效", "[AILod] Warning: failed to write config; changes may not take effect"))
                end
            end)
            syncingIv = false
            if not ok then
                print(L("[AILod] ApplyInterval 出错: ", "[AILod] ApplyInterval error: ") .. tostring(err))
            end
        end

        GUI.TextBlock(GUI.RectTransform(Vector2(1, 0.04), rt),
            L("闲置间隔（秒）", "Idle interval (s)"), nil, nil)

        ivBox, ivEditable = MakeValueBox(rt, string.format("%.2f", cfg.idleInterval))
        if ivEditable and ivBox then
            ivBox.OnEnterPressed = function (tb, text)
                local n = tonumber(text)
                if n then
                    ApplyInterval(n, false)
                else
                    tb.Text = string.format("%.2f", cfg.idleInterval)
                end
                return true
            end
        end

        ivSlider = easySettings.Slider(content, IV_MIN, IV_MAX, function (v)
            ApplyInterval(v, true)
        end, cfg.idleInterval)

        GUI.TextBlock(GUI.RectTransform(Vector2(1, 0.03), rt),
            string.format(L("范围 %.2f ~ %.2f    │    建议 %s", "Range %.2f ~ %.2f    │    suggested %s"), IV_MIN, IV_MAX, IV_SUGGEST),
            nil, nil)
        GUI.TextBlock(GUI.RectTransform(Vector2(1, 0.05), rt),
            L("降频后的更新频率。越大越省，但 AI 的反应会慢。", "Update interval after throttling. Larger saves more, but AI reacts slower."), nil, nil)

        -------------------------------------------------------------
        -- 条件说明
        -------------------------------------------------------------
        GUI.TextBlock(GUI.RectTransform(Vector2(1, 0.20), rt),
            L("降频条件（全部满足才会跳过 Update）:\n", "Throttling conditions (all must hold to skip Update):\n") ..
            L("  1. 不是玩家、活着、有 AIController、不在水压环境\n", "  1. Not a player, alive, has AIController, not in pressurized area\n") ..
            L("  2. 没在操作任何设备（炮台、装弹器、抓人…）\n", "  2. Not operating any device (turret, loader, grabbing...)\n") ..
            L("  3. AIState = Idle 且 当前速度 <= 0.01\n", "  3. AIState = Idle and current speed <= 0.01\n") ..
            L("  4. 距最近玩家 > 900px 且 超过远场半径\n", "  4. > 900px from the nearest player and beyond the far radius\n") ..
            L("  5. 切换有滞回死区（进入/退出不同阈值）+ 1.5 秒冷却", "  5. Hysteresis dead zone between enter/exit thresholds + 1.5s cooldown"), nil, nil)

        GUI.TextBlock(GUI.RectTransform(Vector2(1, 0.04), rt),
            L("回车确认输入。修改立刻写入 AILod.cfg，C# 侧 5 秒内重读。", "Press Enter to confirm. Changes are written to AILod.cfg; C# re-reads within 5s."), nil, nil)
    end)
end

-- 用 pcall 包裹，防止面板注册失败导致整个脚本中断
do
    local ok, err = pcall(BuildPanel)
    if ok then
        print(L("[AILod] 面板已注册（ESC 菜单：LAPA · AI LOD / LAPA · 高级）", "[AILod] Panel registered (ESC menu: LAPA · AI LOD / LAPA · Advanced)"))
    else
        print(L("[AILod] !! 面板注册失败: ", "[AILod] !! Panel registration failed: ") .. tostring(err))
    end
end
local function BuildAdvancedPanel()
    if not _G.easySettings then return end

    advancedMenuIndex = #easySettings.Settings + 1
    easySettings.AddMenu(L("LAPA · 高级", "LAPA · Advanced"), function (frame)
        local list = easySettings.BasicList(frame, Vector2(0.72, 0.85))
        local content = list.Content
        local rt = content.RectTransform

        -- 返回控件引用，方便回调里原地更新文本（否则拖滑块后数字不变）
        local function T(t, h)
            return GUI.TextBlock(GUI.RectTransform(Vector2(1, h or 0.04), rt), t, nil, nil)
        end

        -- 矮版勾选框：0.10 高（easySettings 默认 0.20 太占地方）
        local function MiniTick(text, cb, state)
            local tb = GUI.TickBox(GUI.RectTransform(Vector2(1, 0.10), rt), text)
            tb.Selected = state

            -- 用闭包变量自己维护勾选状态，完全不读 GUI 的东西。
            --
            -- 背景：原来的写法是
            --     cb(tb.State == GUIComponent.ComponentState.Selected)
            -- 它依赖两个外部条件：
            --   1) GUIComponent 这个静态类 —— 只在 00_easysettings.lua 里
            --      以 local 声明过，跨文件取不到。PF 在的时候可能蹭到了
            --      别的 mod 建的全局，PF 卸载后就是 nil，点一下直接报
            --        cl_ailod.lua:(540,18-68): attempt to index a nil value
            --   2) tb.Selected 在 OnSelected 触发时是否已经更新 —— 时序不确定
            --
            -- 回调一崩，cfg 就没更新，重开面板还是原来的勾选状态，
            -- 表现就是「关掉了又自己弹回来」。
            --
            -- 现在用 cur 这个闭包变量做唯一真相源：
            --   · 初始值来自 cfg（调用方传进来的 state）
            --   · 点击时翻转 cur，再同步写回 tb.Selected（纯显示）
            --   · cb 只吃 cur，不碰任何 GUI 属性
            local cur = state == true
            tb.OnSelected = function ()
                cur = not cur
                pcall(function() tb.Selected = cur end)   -- 同步显示，失败也不影响逻辑
                pcall(function() cb(cur) end)
            end
            return tb
        end

        -------------------------------------------------------------
        -- 目标重算间隔
        -------------------------------------------------------------
        T(L("目标重算间隔（帧）—— 敌人多久重新找一次目标", "Target re-evaluation interval (frames) — how often enemies look for targets"), 0.04)

        local tiSlider, tiLabel
        local function TiText(v)
            return string.format(L("当前 %d 帧  │  范围 1~12  │  建议 3~6  │  越大越省，AI 找目标会变慢", "Current %d frames  │  range 1~12  │  suggested 3~6  │  larger saves more, AI finds targets slower"), v)
        end
        -- fromSlider=true 时不回写 BarScrollValue，否则拖动会被强行拉回 → 感觉拖不动
        local function ApplyTi(v, fromSlider)
            v = Clamp(math.floor((tonumber(v) or 3) + 0.5), TI_MIN, TI_MAX)
            cfg.targetInterval = v
            if not fromSlider and tiSlider then tiSlider.BarScrollValue = v end
            if tiLabel then pcall(function() tiLabel.Text = TiText(v) end) end
            SaveCfg()
        end

        tiSlider = easySettings.Slider(content, TI_MIN, TI_MAX, function (v)
            ApplyTi(v, true)
        end, cfg.targetInterval or 3)

        tiLabel = T(TiText(cfg.targetInterval or 3), 0.04)

        -------------------------------------------------------------
        -- 物品表缓存 TTL
        -------------------------------------------------------------
        T(L("物品表缓存（秒）—— AI 记「附近有什么」能用多久", "Item list cache (s) — how long AI remembers nearby items"), 0.04)

        local ttlSlider, ttlLabel
        local function TtlText(v)
            return string.format(L("当前 %.2f 秒  │  范围 0.10~3.00  │  建议 0.20~1.00  │  记忆不需要快", "Current %.2f s  │  range 0.10~3.00  │  suggested 0.20~1.00  │  memory need not be fast"), v)
        end
        local function ApplyTtl(v, fromSlider)
            v = Clamp(tonumber(v) or 0.5, TTL_MIN, TTL_MAX)
            v = math.floor(v * 100 + 0.5) / 100
            cfg.itemsCacheTtl = v
            if not fromSlider and ttlSlider then ttlSlider.BarScrollValue = v end
            if ttlLabel then pcall(function() ttlLabel.Text = TtlText(v) end) end
            SaveCfg()
        end

        ttlSlider = easySettings.Slider(content, TTL_MIN, TTL_MAX, function (v)
            ApplyTtl(v, true)
        end, cfg.itemsCacheTtl or 0.5)

        ttlLabel = T(TtlText(cfg.itemsCacheTtl or 0.5), 0.04)

        -------------------------------------------------------------
        -- 豁免开关
        -------------------------------------------------------------
        MiniTick(L("手上的东西不受节流影响", "Items in hand are never throttled"), function (state)
            cfg.behaviorExempt = state and 1 or 0
            SaveCfg()
        end, (cfg.behaviorExempt or 1) ~= 0)

        MiniTick(L("会伤人的东西不受节流影响", "Damaging/explosive effects are never throttled"), function (state)
            cfg.payloadExempt = state and 1 or 0
            SaveCfg()
        end, (cfg.payloadExempt or 1) ~= 0)

        MiniTick(L("记录各模组耗时（排查用，平时关）", "Record per-mod timings (diagnostics only)"), function (state)
            cfg.modAttrib = state and 1 or 0
            SaveCfg()
        end, (cfg.modAttrib or 0) ~= 0)

        MiniTick(L("写诊断日志（反馈问题时才开）", "Write diagnostic logs (only when reporting issues)"), function (state)
            cfg.diag = state and 2 or 0
            SaveCfg()
        end, (cfg.diag or 0) >= 2)

        -------------------------------------------------------------
        -- 状态效果帧节流
        -------------------------------------------------------------
        T(L("状态效果节流（帧）—— 角色身上的 buff 多久结算一次", "Status effect throttling (frames) — how often character buffs are applied"), 0.04)

        local aiSlider, aiLabel
        local function AiText(v)
            if v <= 1 then return L("当前 1 帧  │  已关闭（每帧都执行）", "Current 1 frame  │  disabled (runs every frame)") end
            return string.format(L("当前 %d 帧（省 %.0f%%）  │  范围 1~8  │  建议 2~4  │  跳过的帧会补算，数值不会少", "Current %d frames (saves %.0f%%)  │  range 1~8  │  suggested 2~4  │  skipped frames are caught up; values unaffected"), v, (1 - 1 / v) * 100)
        end
        local function ApplyAi(v, fromSlider)
            v = Clamp(math.floor((tonumber(v) or 3) + 0.5), 1, 8)
            cfg.applyInterval = v
            if not fromSlider and aiSlider then aiSlider.BarScrollValue = v end
            if aiLabel then pcall(function() aiLabel.Text = AiText(v) end) end
            SaveCfg()
        end
        aiSlider = easySettings.Slider(content, 1, 8, function (v) ApplyAi(v, true) end, cfg.applyInterval or 3)
        aiLabel = T(AiText(cfg.applyInterval or 3), 0.03)

        -------------------------------------------------------------
        -- 表现层帧节流
        -------------------------------------------------------------
        T(L("表现层节流（帧）—— 声音和界面多久刷新一次", "Presentation throttling (frames) — how often audio/UI refresh"), 0.04)

        local piSlider, piLabel
        local function PiText(v)
            if v <= 1 then return L("当前 1 帧  │  已关闭", "Current 1 frame  │  disabled") end
            return string.format(L("当前 %d 帧（省 %.0f%%）  │  范围 0~8  │  建议 2~4  │  只影响观感和音效", "Current %d frames (saves %.0f%%)  │  range 0~8  │  suggested 2~4  │  visual/audio only"), v, (1 - 1 / v) * 100)
        end
        local function ApplyPi(v, fromSlider)
            v = Clamp(math.floor((tonumber(v) or 2) + 0.5), 0, 8)
            cfg.projInterval = v
            if not fromSlider and piSlider then piSlider.BarScrollValue = v end
            if piLabel then pcall(function() piLabel.Text = PiText(v) end) end
            SaveCfg()
        end
        piSlider = easySettings.Slider(content, 0, 8, function (v) ApplyPi(v, true) end, cfg.projInterval or 2)
        piLabel = T(PiText(cfg.projInterval or 2), 0.03)


        -------------------------------------------------------------
        -- 光源渲染开关
        -------------------------------------------------------------
        T(L("光源渲染 —— 只在画面偏暗/卡顿时调整", "Light rendering — adjust only when dark or lagging"), 0.04)

        MiniTick(L("关闭光源阴影投射 —— 画面会变亮、光影变平，但 Draw 大幅下降", "Disable light shadows — brighter and flatter look, but Draw drops a lot"), function (state)
            cfg.lightShadowOff = state and 1 or 0
            SaveCfg()
        end, (cfg.lightShadowOff or 0) ~= 0)

        MiniTick(L("关闭潜艇背光渲染 —— 从潜艇外部看不到内部灯光", "Disable behind-sub lighting — interior lights invisible from outside"), function (state)
            cfg.lightBehindOff = state and 1 or 0
            SaveCfg()
        end, (cfg.lightBehindOff or 0) ~= 0)

        T(L("      两项都不改变灯光本身的亮度计算，SAFS 夜视下的闪烁行为不受影响", "      Neither option changes light brightness math; SAFS night vision flicker is unaffected"), 0.03)

        -------------------------------------------------------------
        -- 图形引擎上限
        -------------------------------------------------------------
        T(L("图形引擎上限 —— 降低这些才真正减少 GPU 每帧的工作量", "Engine graphics limits — lower these to truly cut per-frame GPU work"), 0.04)

        local vlSlider, vlLabel
        local function VlText(v)
            if v <= 0 then return L("当前 不干预（用游戏自己的设置）", "Currently untouched (uses game settings)") end
            return string.format(L("当前 %d 个  │  范围 0~256  │  建议 64~128  │  参与光照贴图计算的光源数", "Current %d  │  range 0~256  │  suggested 64~128  │  lights used in lightmap"), v)
        end
        local function ApplyVl(v, fromSlider)
            v = Clamp(math.floor((tonumber(v) or 0) + 0.5), 0, 256)
            cfg.visibleLightLimit = v
            if not fromSlider and vlSlider then vlSlider.BarScrollValue = v end
            if vlLabel then pcall(function() vlLabel.Text = VlText(v) end) end
            SaveCfg()
        end
        vlSlider = easySettings.Slider(content, 0, 256, function (v) ApplyVl(v, true) end, cfg.visibleLightLimit or 0)
        vlLabel = T(VlText(cfg.visibleLightLimit or 0), 0.03)

        local plSlider, plLabel
        local function PlText(v)
            if v <= 0 then return L("当前 不干预", "Currently untouched") end
            return string.format(L("当前 %d 个  │  范围 0~2000  │  建议 300~600  │  粒子总数上限", "Current %d  │  range 0~2000  │  suggested 300~600  │  total particle limit"), v)
        end
        local function ApplyPl(v, fromSlider)
            v = Clamp(math.floor((tonumber(v) or 0) + 0.5), 0, 2000)
            cfg.particleLimit = v
            if not fromSlider and plSlider then plSlider.BarScrollValue = v end
            if plLabel then pcall(function() plLabel.Text = PlText(v) end) end
            SaveCfg()
        end
        plSlider = easySettings.Slider(content, 0, 2000, function (v) ApplyPl(v, true) end, cfg.particleLimit or 0)
        plLabel = T(PlText(cfg.particleLimit or 0), 0.03)

        T(L("      改了立刻生效（这两个值引擎每帧都读），不用重启", "      Applied immediately (read by the engine every frame); no restart needed"), 0.03)

        -------------------------------------------------------------
        -- 实验性功能（默认全部关闭）
        -------------------------------------------------------------
        T(L("实验性功能 —— 默认关闭，开启前请读完下面的说明", "Experimental features — off by default; read the notes below first"), 0.04)

        MiniTick(L("启用实验性功能（可能不稳定，详见下方逐项说明）", "Enable experimental features (may be unstable; see per-item notes below)"), function (state)
            cfg.experimental = state and 1 or 0
            -- 关闭时立刻把实验性功能全部归零，不用等下次加载
            if not state then
                cfg.itemSpread = 0
                cfg.itemSpreadAccum = 0
                cfg.cacheItemComponent = 0
                cfg.cacheActiveEffect = 0
                cfg.cacheHulls = 0
                cfg.adaptiveQuality = 0
            end
            SaveCfg()
        end, (cfg.experimental or 0) ~= 0)

        T(L("      ⚠ 关闭总开关会强制把下面所有项归零，配置里写了也没用", "      ⚠ Turning this off zeroes all items below, even if set in the config"), 0.03)

        if (cfg.experimental or 0) ~= 0 then
            -------------------------------------------------------------
            -- 物品时间片（itemSpread）
            -------------------------------------------------------------
            -------------------------------------------------------------
            -- 物品更新间隔（itemSpread）
            -------------------------------------------------------------
            -- 为什么放在「表现层节流」后面：它们同一类 ——
            -- 都是「看不见的优化，调错了才感觉到副作用」。
            -- 基础面板那几项（远场/间隔）调错立刻能看出来，不适合放这个。
            T(L("物品更新间隔（帧）—— 静止物品多久更新一次", "Item update interval (frames) — how often idle items update"), 0.04)

            local isSlider, isLabel
            local function IsText(v)
                if v <= 1 then return L("当前 0 帧  │  已关闭（每个物品每帧都更新）", "Current 0 frames  │  disabled (every item updates every frame)") end
                return string.format(
                    L("当前 %d 帧（省 %.0f%%）  │  范围 0~8  │  建议 0 或 2~4  │  装填 / 修复可能出现延迟", "Current %d frames (saves %.0f%%)  │  range 0~8  │  suggested 0 or 2~4  │  reloading/repair may lag"),
                    v, (1 - 1 / v) * 100)
            end
            local function ApplyIs(v, fromSlider)
                v = Clamp(math.floor((tonumber(v) or 0) + 0.5), 0, 8)
                if v <= 1 then v = 0 end
                cfg.itemSpread = v
                -- 累积时间补偿固定跟随：
                -- 开 = 跳过的帧把 deltaTime 攒着，下次一次补上（逻辑等价）
                -- 关 = 物品状态真的慢 N 倍（修复/装填会明显变慢）
                -- 这个选项不该让玩家碰，所以自动设置。
                cfg.itemSpreadAccum = (v > 1) and 1 or 0
                if not fromSlider and isSlider then isSlider.BarScrollValue = v end
                if isLabel then pcall(function() isLabel.Text = IsText(v) end) end
                SaveCfg()
            end
            isSlider = easySettings.Slider(content, 0, 8, function (v) ApplyIs(v, true) end, cfg.itemSpread or 0)
            isLabel = T(IsText(cfg.itemSpread or 0), 0.03)

            -- ===== 柔性降质 =====
            MiniTick(L("柔性降质 —— 卡了自动降低光照和粒子上限，流畅了自动升回", "Adaptive quality — lowers light/particle limits when lagging, raises back when smooth"), function (state)
                cfg.adaptiveQuality = state and 1 or 0
                SaveCfg()
            end, (cfg.adaptiveQuality or 0) ~= 0)

            T(L("      可能的问题：", "      Possible issues:"), 0.025)
            T(L("      · 画质会动态变化，远景明暗可能听到「呼吸感」", "      · Quality changes dynamically; distant lighting may breathe"), 0.025)
            T(L("      · 卡顿频繁时会反复降档升档，画面亮度跳动", "      · Frequent hitches cause repeated down/up shifts; brightness jumps"), 0.025)
            T(L("      · 光照上限被压低时，暗处的物体可能突然看不清", "      · With a low light limit, dark areas may suddenly be hard to see"), 0.025)
            T(L("      · 不适合截图、录屏、直播 —— 每次画面都不一样", "      · Not suitable for screenshots/recording/streaming — every frame differs"), 0.025)

            -- ===== 缓存组件查找 =====
            MiniTick(L("缓存组件查找 —— 记住物品有哪些零件", "Cache component lookup — remember which components an item has"), function (state)
                cfg.cacheItemComponent = state and 1 or 0
                SaveCfg()
            end, (cfg.cacheItemComponent or 0) ~= 0)

            T(L("      可能的问题：", "      Possible issues:"), 0.025)
            T(L("      · 模组运行时增删物品组件（改装、模块替换）时缓存不会自动失效", "      · Cache does not refresh when mods add/remove item components at runtime"), 0.025)
            T(L("      · 装配台、编辑器可能显示旧的组件列表", "      · Fabricators/editors may show stale component lists"), 0.025)
            T(L("      · 极少数情况下交互按钮会指向已经不存在的组件", "      · In rare cases interaction buttons may point at components that no longer exist"), 0.025)

            -- ===== 缓存效果档位 =====
            MiniTick(L("缓存效果档位 —— 记住 buff 当前在哪一档", "Cache effect tier — remember current buff tier"), function (state)
                cfg.cacheActiveEffect = state and 1 or 0
                SaveCfg()
            end, (cfg.cacheActiveEffect or 0) ~= 0)

            T(L("      可能的问题：", "      Possible issues:"), 0.025)
            T(L("      · buff 强度剧变时（瞬间大量掉血、突然中毒）档位显示延迟 1~2 帧", "      · On sudden buff changes (burst damage, sudden poisoning), tier display lags 1~2 frames"), 0.025)
            T(L("      · 依赖实时档位判定的 mod 可能出现逻辑错乱", "      · Mods relying on real-time tier checks may behave incorrectly"), 0.025)
            T(L("      · 界面上的 buff 图标可能短暂显示错误的强度", "      · Buff icons may briefly show the wrong strength"), 0.025)

            -- ===== 缓存船体列表 =====
            MiniTick(L("缓存船体列表 —— 记住潜艇有哪些舱室", "Cache hull list — remember submarine rooms"), function (state)
                cfg.cacheHulls = state and 1 or 0
                SaveCfg()
            end, (cfg.cacheHulls or 0) ~= 0)

            T(L("      可能的问题：", "      Possible issues:"), 0.025)
            T(L("      · 潜艇破损、修复、改造时舱室列表会变，缓存可能过期", "      · Hull list changes with damage/repair/edits; cache may go stale"), 0.025)
            T(L("      · 进水判定、压强调节、氧气分配可能短暂错误", "      · Flooding checks, pressure control and oxygen distribution may briefly be wrong"), 0.025)
            T(L("      · 编辑器里改潜艇结构后必须重进关卡才恢复正常", "      · After editing the sub in the editor, re-enter the level to restore normal behaviour"), 0.025)
        else
            T(L("      （总开关关闭中，下面所有实验性选项不可用）", "      (Master switch is off; all experimental options below are unavailable)"), 0.03)
        end

        -------------------------------------------------------------
        -- 距离缓存
        -------------------------------------------------------------
        MiniTick(L("距离缓存 —— 少算「谁离玩家多远」（省得最多的一项）", "Distance cache — avoid recalculating distance to nearest player (biggest saver)"), function (state)
            cfg.cachePlayerDist = state and 1 or 0
            SaveCfg()
        end, (cfg.cachePlayerDist or 1) ~= 0)

        local pdSlider, pdLabel
        local function PdText(v)
            return string.format(L("当前每 %d 帧重算  │  范围 1~60  │  建议 4~12  │  8 帧约 130ms，察觉不到", "Recompute every %d frames  │  range 1~60  │  suggested 4~12  │  8 frames ≈ 130ms, unnoticeable"), v)
        end
        local function ApplyPd(v, fromSlider)
            v = Clamp(math.floor((tonumber(v) or 8) + 0.5), 1, 60)
            cfg.playerDistFrames = v
            if not fromSlider and pdSlider then pdSlider.BarScrollValue = v end
            if pdLabel then pcall(function() pdLabel.Text = PdText(v) end) end
            SaveCfg()
        end
        pdSlider = easySettings.Slider(content, 1, 60, function (v) ApplyPd(v, true) end, cfg.playerDistFrames or 8)
        pdLabel = T(PdText(cfg.playerDistFrames or 8), 0.03)

        -------------------------------------------------------------
    end)
end

do
    local ok, err = pcall(BuildAdvancedPanel)
    if ok then
        print(L("[AILod] 高级面板已注册（LAPA · 高级）", "[AILod] Advanced panel registered (LAPA · Advanced)"))
    else
        print(L("[AILod] !! 高级面板注册失败: ", "[AILod] !! Advanced panel registration failed: ") .. tostring(err))
    end
end

---------------------------------------------------------------------
-- 命令
---------------------------------------------------------------------
local function ShowStatus()
    print("")
    print("========================================")
    print(L("  AILod 当前设置", "  AILod current settings"))
    print("========================================")
    print(L("  启用        : ", "  Enabled      : ") .. (cfg.enabled and L("是", "yes") or L("否", "no")))
    print(L("  远场半径    : ", "  Far radius   : ") .. tostring(math.floor(cfg.farRadius)) .. " px")
    print(L("                范围 ", "                range ") .. DIST_MIN .. " ~ " .. DIST_MAX .. L("，建议 ", ", suggested ") .. DIST_SUGGEST)
    print(L("  闲置间隔    : ", "  Idle interval: ") .. string.format("%.2f", cfg.idleInterval) .. L(" 秒", " s"))
    print(L("  战斗自适应  : ", "  Combat auto  : ") .. (cfg.combatAuto and L("开（战斗中远场缩到 25%）", "on (far radius 25% in combat)") or L("关", "off")))
    print(L("                范围 ", "                range ") .. string.format("%.2f", IV_MIN) .. " ~ " ..
          string.format("%.2f", IV_MAX) .. L("，建议 ", ", suggested ") .. IV_SUGGEST)
    print(L("  配置文件    : ", "  Config file  : ") .. CFG_FILE)
    print("")
    print(L("  改值方式：", "  How to change:"))
    print(L("    cl_ailod 8000           只改距离", "    cl_ailod 8000           distance only"))
    print(L("    cl_ailod 8000 0.3       改距离 + 间隔", "    cl_ailod 8000 0.3       distance + interval"))
    print(L("    cl_ailod on / off       开关", "    cl_ailod on / off       enable / disable"))
    print(L("    cl_ailod reload         重读配置文件", "    cl_ailod reload         reload config"))
    print(L("    cl_ailod reset          恢复默认", "    cl_ailod reset          restore defaults"))
    print(L("  或按 ESC 用「LAPA · AI LOD」/「LAPA · 高级」面板调", "  Or press ESC and use LAPA · AI LOD / LAPA · Advanced panels"))
    print("========================================")
    print("")
end

Game.AddCommand("cl_ailod", L("查看/设置 AILod 参数", "View/set AILod parameters"), function (args)

    -- LuaCs 的 AddCommand 回调第一个参数是 table（参数数组）
    local parts = {}
    if type(args) == "table" then
        local i = 1
        while args[i] ~= nil do
            parts[#parts + 1] = tostring(args[i])
            i = i + 1
        end
    elseif args ~= nil then
        parts[1] = tostring(args)
    end
    local a = table.concat(parts, " ")
    a = a:gsub("^%s+", ""):gsub("%s+$", "")

    if a == "" then
        ShowStatus()
        return
    end

    if a == "reload" then
        LoadCfg()
        if EnforceExperimentalGuard() then SaveCfg() end
        print(L("[AILod] 已重读 ", "[AILod] Reloaded ") .. CFG_FILE)
        ShowStatus()
        return
    end

    if a == "reset" then
        ResetToDefaults()
        SaveCfg()
        print(L("[AILod] 已恢复默认值", "[AILod] Defaults restored"))
        ShowStatus()
        return
    end

    if a == "on" then
        cfg.enabled = true
        SaveCfg()
        print(L("[AILod] 已启用", "[AILod] Enabled"))
        return
    end

    if a == "off" then
        cfg.enabled = false
        SaveCfg()
        print(L("[AILod] 已禁用", "[AILod] Disabled"))
        return
    end

    local nums = {}
    for w in a:gmatch("%S+") do
        local n = tonumber(w)
        if n then nums[#nums + 1] = n end
    end

    if #nums == 0 then
        print(L("[AILod] 参数无效，输入 cl_ailod 查看用法", "[AILod] Invalid argument; run cl_ailod for usage"))
        return
    end

    if #nums >= 1 then
        local d = nums[1]
        if d < 100 or d > 100000 then
            print(L("[AILod] 距离应在 100 ~ 100000 之间", "[AILod] Distance must be between 100 and 100000"))
            return
        end
        cfg.farRadius = math.floor(d)
    end

    if #nums >= 2 then
        local iv = nums[2]
        if iv < 0.05 or iv > 5.0 then
            print(L("[AILod] 间隔应在 0.05 ~ 5.0 之间", "[AILod] Interval must be between 0.05 and 5.0"))
            return
        end
        cfg.idleInterval = iv
    end

    SaveCfg()
    print(L("[AILod] 已更新并写入 ", "[AILod] Updated and written to ") .. CFG_FILE)
    ShowStatus()
end)
