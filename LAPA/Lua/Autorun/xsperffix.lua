-- =====================================================================
-- LAPA 性能补丁 · 动态优先级调度（兼容版）
--
-- 设计要点：
--   1) 若检测到 Performance Fix 已在运行 → 自动进入「兼容模式」
--      · 不碰 characterUpdateInterval / mapEntityUpdateInterval（交给它管）
--      · 不清空优先级表（它每 roundStart 会 Clear，清空会打架）
--      · 只做 Performance Fix 没做的事：战斗状态检测 + 追加战斗参与者
--   2) 若没有 Performance Fix → 进入「独立模式」，自己管间隔与优先级
--
-- 两种模式下都不 Hook.Patch 任何游戏方法，只用官方 LuaCs API
-- =====================================================================

LAPAPerf = LAPAPerf or {}
LAPAPerf.Path = table.pack(...)[1]

local CFG = {
    Enabled            = true,

    -- 独立模式下才生效（兼容模式下自动忽略）
    ManageIntervals    = true,   -- 是否自己设全局更新间隔
    FarCharacterInterval = 3,
    -- 默认值刻意和 Performance Fix 的配置对齐（4 / 100）。
    -- 原因：DetectEnv 可能因为加载顺序误判成「没有 PF」，
    -- 那时 ApplyGlobalIntervals 会把这些值写进引擎。
    -- 如果我们的值和 PF 不同（原来是 3 / 80，比 PF 的 4 / 100 更激进），
    -- 误判就会让引擎做更多工作 —— 反而更卡。
    -- 对齐之后，即使误判也不会比 PF 差。
    MapEntityInterval    = 4,
    PoweredInterval      = 1,
    AccumulatorMaxMs     = 100,

    -- 战斗判定
    CombatRadius       = 3000,
    CombatMinOthers    = 2,

    -- 调度
    RescanIntervalMs   = 500,

    -- 兼容模式下是否也提升手持物（默认开，开销很小）
    BoostItemsInCombat = true,

    -- 渲染侧（可选，默认关，留给 Shadow Culling 处理）
    CullShadows        = false,
    CullShadowMaxDist  = 6000,

    Debug              = false,
}

-- ===================== 运行环境判定 =====================
local CompatMode = false          -- true = 检测到 Performance Fix

local _detectLogged = nil

local function DetectEnv()
    local ok, present = pcall(function()
        return PerformanceFix ~= nil and PerformanceFix.Config ~= nil
    end)
    local wasCompat = CompatMode
    CompatMode = ok and present or false

    -- 只在状态变化时打印，避免 think 重试刷屏
    if _detectLogged ~= CompatMode then
        _detectLogged = CompatMode
        if CompatMode then
            print("[LAPA-Perf] 检测到 Performance Fix，进入兼容模式：不接管间隔与优先级表，只追加战斗参与者")
        else
            print("[LAPA-Perf] 未检测到 Performance Fix，进入独立模式：自行管理间隔与优先级")
        end
    end

    return (wasCompat ~= CompatMode)   -- 返回是否发生了切换
end

-- ===================== 全局间隔（仅独立模式）=====================
local function ApplyGlobalIntervals()
    if not CFG.Enabled then return end
    if CompatMode or not CFG.ManageIntervals then return end
    local ok, err = pcall(function()
        Game.characterUpdateInterval = CFG.FarCharacterInterval
        Game.mapEntityUpdateInterval = CFG.MapEntityInterval
        if Game.IsMultiplayer then
            Game.poweredUpdateInterval = CFG.PoweredInterval
        end
        Timer.AccumulatorMax = CFG.AccumulatorMaxMs / 1000
    end)
    if not ok then
        print("[LAPA-Perf] 应用全局间隔失败：" .. tostring(err))
    end
end

local function RestoreGlobalIntervals()
    pcall(function()
        Game.characterUpdateInterval = 1
        Game.mapEntityUpdateInterval = 1
        Game.poweredUpdateInterval = 1
    end)
end

-- ===================== 工具 =====================
local function Dist(a, b)
    return Vector2.Distance(a.WorldPosition, b.WorldPosition)
end

local function IsAlive(c)
    return c ~= nil and not c.IsDead and not c.Removed
end

local function GetPlayers()
    local list = {}
    for c in Character.CharacterList do
        if IsAlive(c) and (c.IsPlayer or Character.Controlled == c) then
            list[#list + 1] = c
        end
    end
    return list
end

local function FindCombatZones(players)
    local inZone = {}
    if #players == 0 then return inZone end
    for _, p in ipairs(players) do
        local nearby = {}
        for c in Character.CharacterList do
            if c ~= p and IsAlive(c) and Dist(c, p) <= CFG.CombatRadius then
                nearby[#nearby + 1] = c
            end
        end
        if #nearby >= CFG.CombatMinOthers then
            inZone[p] = true
            for _, c in ipairs(nearby) do inZone[c] = true end
        end
    end
    return inZone
end

-- ===================== 调度 =====================
local lastScan = -1
local p0Count = 0
local modeTag = "?"

local function Rescan()
    if not CFG.Enabled then return end

    local players = GetPlayers()
    local zone = FindCombatZones(players)

    -- ★ 关键：兼容模式下绝不清空（Performance Fix 的调度会保留，我们只追加）
    if not CompatMode then
        pcall(function() Game.ClearPriorityCharacter() end)
        pcall(function() Game.ClearPriorityItem() end)
    end

    p0Count = 0

    for c in Character.CharacterList do
        if IsAlive(c) and (zone[c] or c.IsPlayer or Character.Controlled == c) then
            pcall(function() Game.AddPriorityCharacter(c) end)
            p0Count = p0Count + 1

            if CFG.BoostItemsInCombat and c.Inventory ~= nil then
                local r = c.Inventory.GetItemInLimbSlot(InvSlotType.RightHand)
                local l = c.Inventory.GetItemInLimbSlot(InvSlotType.LeftHand)
                if r ~= nil then pcall(function() Game.AddPriorityItem(r) end) end
                if l ~= nil then pcall(function() Game.AddPriorityItem(l) end) end
            end
        end
    end

    -- 阴影剔除（默认关；若装了 Shadow Culling 就别开）
    if CFG.CullShadows and CLIENT then
        local ref = Character.Controlled
        pcall(function()
            for item in Item.ItemList do
                if not item.Removed then
                    local light = item.GetComponentString("LightComponent")
                    if light ~= nil then
                        local far = (ref == nil) or (Dist(item, ref) > CFG.CullShadowMaxDist)
                        if far ~= light.CastShadows then
                            light.CastShadows = not far
                        end
                    end
                end
            end
        end)
    end

    lastScan = Timer.GetTime()
    modeTag = CompatMode and "兼容(追加)" or "独立(接管)"
end

-- ===================== 帧时间统计 =====================
-- 环形缓冲：固定 600 帧循环覆盖
-- 原实现用 table.remove(t, 1)，每帧要搬 599 个元素（O(n)），
-- 60FPS 下等于每秒 3.6 万次数组搬移，纯浪费。
local FRAME_CAP = 600
local frameTimes = {}
local frameIdx = 0
local lastFrameTime = Timer.GetTime()

local function TrackFrame()
    local now = Timer.GetTime()
    frameIdx = frameIdx % FRAME_CAP + 1
    frameTimes[frameIdx] = now - lastFrameTime
    lastFrameTime = now
end

local function FrameStats()
    local n = 0
    local sum, mx = 0, 0
    for i = 1, FRAME_CAP do
        local v = frameTimes[i]
        if v ~= nil then
            n = n + 1
            sum = sum + v
            if v > mx then mx = v end
        end
    end
    if n == 0 then return nil end
    return sum / n, mx, n
end

-- ===================== 钩子 =====================
Hook.Add("loaded", "LAPAPerf.init", function()
    DetectEnv()
    ApplyGlobalIntervals()
    Timer.Wait(function() Rescan() end, 1500)
    print(string.format("[LAPA-Perf] 已启用 | 模式=%s | 战区半径=%d | %s",
        modeTag, CFG.CombatRadius,
        CompatMode and "间隔由 Performance Fix 管理" or ("远场角色间隔=" .. CFG.FarCharacterInterval)))
end)

Hook.Add("roundStart", "LAPAPerf.round", function()
    DetectEnv()
    ApplyGlobalIntervals()
    -- 兼容模式下延迟更久，确保 Performance Fix 先完成它自己的 SetPriority
    Timer.Wait(function() Rescan() end, CompatMode and 1600 or 800)
end)

-- ===================== 延迟检测 Performance Fix =====================
--
-- 为什么需要：DetectEnv 原来只在 loaded / roundStart 两个时机跑一次。
-- 但 Performance Fix 的 ForcedAutorun 里 performancefix.lua 会报错
--   performancefix.lua:(82,12-99): attempt to index a nil value
-- 初始化被打断，到 loaded 时 PerformanceFix.Config 可能还是 nil。
-- 结果我们误判成「独立模式」，把 PF 设好的 mapEntityUpdateInterval=4
-- 覆盖成自己的值 —— 而原来的值是 3（比 4 更频繁），等于让引擎干更多活。
--
-- 这里用 think 每帧重试，最多 120 次（约 2 秒）。
-- 一旦检测到 PF，立刻把引擎间隔还原成 PF 的配置。
local _detectRetry = 0

Hook.Add("think", "LAPAPerf.detect", function()
    if CompatMode then
        Hook.Remove("think", "LAPAPerf.detect")
        return
    end

    _detectRetry = _detectRetry + 1
    if _detectRetry > 120 then
        Hook.Remove("think", "LAPAPerf.detect")
        return
    end

    if DetectEnv() and CompatMode then
        -- 刚刚从「独立模式」切到「兼容模式」：把引擎间隔还给 PF
        pcall(function()
            local pc = PerformanceFix and PerformanceFix.Config
            if not pc then return end
            if pc.clientMapEntityUpdateInterval then
                Game.mapEntityUpdateInterval = pc.clientMapEntityUpdateInterval
            end
            if pc.clientCharacterUpdateInterval then
                Game.characterUpdateInterval = pc.clientCharacterUpdateInterval
            end
            if pc.accumulatorMax then
                Timer.AccumulatorMax = pc.accumulatorMax / 1000
            end
            print(string.format("[LAPA-Perf] 延迟检测到 Performance Fix，已还原它的间隔设置 | mapEntity=%s character=%s accum=%s",
                tostring(pc.clientMapEntityUpdateInterval),
                tostring(pc.clientCharacterUpdateInterval),
                tostring(pc.accumulatorMax)))
        end)
        Hook.Remove("think", "LAPAPerf.detect")
    end
end)

Hook.Add("think", "LAPAPerf.scheduler", function()
    TrackFrame()
    if Timer.GetTime() - lastScan >= (CFG.RescanIntervalMs / 1000) then
        Rescan()
    end
end)

Hook.Add("item.equip", "LAPAPerf.equip", function(item, character)
    if item == nil then return end
    pcall(function()
        Game.RemovePriorityItem(item)
        Game.AddPriorityItem(item)
    end)
end)

Hook.Add("characterCreated", "LAPAPerf.spawn", function(character)
    if not IsAlive(character) then return end
    local p = Character.Controlled
    if p ~= nil and Dist(character, p) <= CFG.CombatRadius then
        pcall(function() Game.AddPriorityCharacter(character) end)
    end
end)

-- ===================== 控制台 =====================
Game.AddCommand("cl_perf", "LAPAPerf：打印帧时间统计与当前模式", function()
    local avg, mx, n = FrameStats()
    if avg == nil then
        print("[LAPA-Perf] 还没有采样数据")
        return
    end
    local fps = 0
    if avg > 0 then fps = 1 / avg end
    print(string.format("[LAPA-Perf] 模式=%s | 采样 %d 帧 | 平均 %.2f ms (约 %.0f FPS) | 最长 %.1f ms | P0 实体 %d",
        modeTag, n, avg * 1000, fps, mx * 1000, p0Count))
end)

Game.AddCommand("cl_perf_toggle", "LAPAPerf：开关本模组（兼容模式下只停追加，不影响 Performance Fix）", function()
    CFG.Enabled = not CFG.Enabled
    if CFG.Enabled then
        ApplyGlobalIntervals()
        Rescan()
        print("[LAPA-Perf] 已开启（模式=" .. modeTag .. "）")
    else
        if not CompatMode then
            RestoreGlobalIntervals()
            pcall(function() Game.ClearPriorityCharacter() end)
            pcall(function() Game.ClearPriorityItem() end)
        end
        print("[LAPA-Perf] 已关闭（兼容模式：Performance Fix 不受影响）")
    end
end)

Game.AddCommand("cl_perf_mode", "LAPAPerf：显示当前运行模式与冲突状态", function()
    print(string.format("[LAPA-Perf] 兼容模式=%s | ManageIntervals=%s | P0=%d",
        tostring(CompatMode), tostring(CFG.ManageIntervals), p0Count))
    if CompatMode then
        print("  → 检测到 Performance Fix：间隔与静态优先级由它管理，本模组只追加战斗参与者")
    else
        print("  → 未检测到 Performance Fix：本模组自行管理间隔与优先级")
    end
end)
