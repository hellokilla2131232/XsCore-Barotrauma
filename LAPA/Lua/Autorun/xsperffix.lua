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

local L = _G.LAPA_L or function(zh, en) return zh end

local CFG = {
    Enabled            = true,

    -- 独立模式下才生效（兼容模式下自动忽略）
    ManageIntervals    = true,   -- 是否自己设全局更新间隔
    FarCharacterInterval = 1,    -- 角色保持每帧（3 帧全局降频会让朝向/动画不同步）
    -- PF 卸载后由我们自己管。4 是 PF 原来的值，比 3 保守一档 ——
    -- 3 意味着每 3 帧更新一次地图实体，物品多的时候一帧的工作量会明显更重。
    MapEntityInterval    = 2,    -- 先只对物品降到 2 帧，避开 4 帧与角色朝向的节拍冲突
    PoweredInterval      = 2,
    AccumulatorMaxMs     = 80,

    -- 战斗判定
    CombatRadius       = 3000,
    CombatMinOthers    = 2,

    -- 调度
    -- 原来是 500ms。日志显示卡顿间隔集中在 1~2 秒，是这里和
    -- C# 侧的 SweepLights 撞在一起。战斗状态变化 1.2 秒才响应一次
    -- 完全够用（AI 的降频本来就在 0.35 秒量级）。
    -- 1200ms 还是太频繁：日志里 100~140ms 的卡顿间隔集中在 2~3 秒，
    -- 和这里（1200ms）+ ClearPriority（每 4 轮 = 4.8 秒）叠加吻合。
    -- 战斗状态变化 3 秒响应一次够用（AI 降频本身在 0.35 秒量级）。
    RescanIntervalMs   = 3000,

    -- 兼容模式下是否也提升手持物（默认开，开销很小）
    BoostItemsInCombat = true,

    -- 渲染侧（可选，默认关，留给 Shadow Culling 处理）
    CullShadows        = false,
    CullShadowMaxDist  = 6000,

    Debug              = false,
}

-- ===================== 关键物品优先级 =====================
--
-- 这段是接管 Performance Fix 的 clientItemHighPriority / clientComponentPriority。
-- PF 卸载后没有人给这些物品提权了，它们会被 mapEntityUpdateInterval 一起降频，
-- 结果就是开关门有延迟、潜水服响应慢、反应堆/泵的调节滞后。
--
-- 列表照 PF 的配置抄过来（它的值调得挺合理），再补几个我们自己常用到的。
-- 注意：PF 原版这里没有 nil 检查，它的 SetPriority 在文件加载末尾立即执行，
-- 那时 Item.ItemList 还在构建中，pairs 可能拿到 nil 元素 ——
-- 这就是它 performancefix.lua:(82,12-99) 报 attempt to index a nil value 的原因。
-- 我们这边每个元素都做 nil / Removed 检查。
local HIGH_PRIORITY_ITEMS = {
    -- 门与舱口
    "door", "doorwbuttons", "windoweddoorwbuttons", "windoweddoor", "hatchwbuttons",
    -- 声呐
    "sonartransducer",
    -- 潜水服
    "divingsuit", "combatdivingsuit", "abyssdivingsuit", "pucs", "slipsuit",
    -- 电池与逻辑
    "battery", "delaycomponent", "acidmistemitter", "supercapacitor",
    -- 我们自己补的
    "engine", "pump", "reactor", "fabricator", "deconstructor",
}

local HIGH_PRIORITY_COMPONENTS = {
    "Engine", "Pump", "Sonar", "Fabricator", "Deconstructor",
    "Reactor", "Turret", "Controller", "Steering", "Reactor",
    -- 穿戴类必须每帧更新：Wearable.Update 每帧重新施加 OnWearing 状态效果
    -- （SAFS 的 nightvision 靠它维持；被 mapEntityUpdateInterval 降频到 1/4
    --  后，状态强度掉到 0 再补回来，夜视开关/覆盖层就会闪）。
    -- 按组件判而不是按 SAFS 名字硬编码，其它 mod 的护甲/外骨骼/衣服也一起覆盖。
    "Wearable", "StatusHUD",
}

-- 按 prefab 缓存判定结果：同一个 prefab 的所有实例要么全优先、要么全不优先。
-- 没有缓存时，每 4 轮 Rescan 会对全部物品逐个调用 10+ 次 GetComponentString
-- （1.2 万件物品时就是每 12 秒一次几十毫秒的尖峰，主菜单场景也一样）。
local priorityPrefabCache = {}
local ctlPrefabCache = {}

local function PrefabKey(item)
    if item == nil then return nil end
    local p = item.Prefab
    if p == nil or p.Identifier == nil then return nil end
    return p.Identifier.Value
end

local function IsPriorityItem(item)
    if item == nil or item.Removed then return false end
    local key = PrefabKey(item)
    if key ~= nil then
        local cached = priorityPrefabCache[key]
        if cached ~= nil then return cached end
    end

    local ok, res = pcall(function()
        local prefab = item.Prefab
        if prefab ~= nil and prefab.Identifier ~= nil then
            local idv = prefab.Identifier.Value
            for i = 1, #HIGH_PRIORITY_ITEMS do
                if idv == HIGH_PRIORITY_ITEMS[i] then return true end
            end
        end

        for i = 1, #HIGH_PRIORITY_COMPONENTS do
            if item.GetComponentString(HIGH_PRIORITY_COMPONENTS[i]) ~= nil then
                return true
            end
        end
        return false
    end)
    local val = ok and res == true
    if key ~= nil then priorityPrefabCache[key] = val end
    return val
end

-- 是否带 Controller / Turret（同样按 prefab 缓存）
local function HasControllerOrTurret(item)
    local key = PrefabKey(item)
    if key ~= nil then
        local cached = ctlPrefabCache[key]
        if cached ~= nil then return cached end
    end
    local ok, res = pcall(function()
        return item.GetComponentString("Controller") ~= nil
            or item.GetComponentString("Turret") ~= nil
    end)
    local val = ok and res == true
    if key ~= nil then ctlPrefabCache[key] = val end
    return val
end

-- ===================== 运行环境判定 =====================
local CompatMode = false          -- true = 检测到 Performance Fix

local function DetectEnv()
    local ok, present = pcall(function()
        return PerformanceFix ~= nil and PerformanceFix.Config ~= nil
    end)
    CompatMode = ok and present or false
    if CompatMode then
        print(L("[LAPA-Perf] 检测到 Performance Fix，进入兼容模式：不接管间隔与优先级表，只追加战斗参与者", "[LAPA-Perf] Performance Fix detected: compatibility mode (keeps its intervals and priority table, only appends combat participants)"))
    else
        print(L("[LAPA-Perf] 未检测到 Performance Fix，进入独立模式：自行管理间隔与优先级", "[LAPA-Perf] Performance Fix not found: standalone mode (manages intervals and priority itself)"))
    end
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
        print(L("[LAPA-Perf] 应用全局间隔失败：", "[LAPA-Perf] failed to apply global intervals: ") .. tostring(err))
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

local rescanCount = 0

local function Rescan()
    if not CFG.Enabled then return end

    local players = GetPlayers()
    -- 主菜单 / 读图阶段没有可控角色：主菜单场景本身也有 AI 和物品，
    -- 不跳过的话每 12 秒的全量扫描会照常触发（表现为主菜单也周期性卡一下）。
    if Character.Controlled == nil and #players == 0 then
        lastScan = Timer.GetTime()
        return
    end

    local zone = FindCombatZones(players)

    -- 兼容模式下绝不清空（Performance Fix 的调度会保留，我们只追加）。
    --
    -- 独立模式下原来是每轮都清空重建。Game.ClearPriorityItem() 会把
    -- LuaCs 内部的 HashSet 整个清掉，然后下面再逐个 AddPriorityItem 加回来，
    -- 反复重建哈希表是实打实的开销，而且和 C# 侧 SweepLights 撞在一起，
    -- 实测表现为每 1~2 秒卡一下。
    --
    -- 改成计数驱动：每 4 轮（约 4.8 秒）全量重建一次，其余轮次只增量追加。
    --
    -- 全量重建的作用是清理「已经离开战斗 / 已经死掉 / 已经被删除」的条目，
    -- 因为 AddPriorityItem 是幂等去重，不清的话旧的永远不会消失。
    --
    -- 但不能每轮都清：ClearPriorityItem 会把 LuaCs 内部的 HashSet 整个清掉，
    -- 然后下面再逐个加回来，反复重建哈希表是实打实的开销。
    rescanCount = (rescanCount or 0) + 1
    local needRebuild = (rescanCount % 8 == 1)
    if needRebuild and not CompatMode then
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

            -- 正在操作/瞄准的物品（潜望镜控制器、炮塔）必须每帧更新，
            -- 否则 Controller.Update 隔帧才修正站位/朝向，操炮时会左右翻面
            local sel = c.SelectedItem
            if sel ~= nil and not sel.Removed then
                pcall(function() Game.AddPriorityItem(sel) end)
            end
        end
    end

    -- 关键物品提权（接管 Performance Fix 的 clientItemHighPriority）
    --
    -- 独立模式下才做：兼容模式时 PF 自己在管，我们插进去会打架。
    -- 节流：每 4 次 Rescan（约 2 秒）扫一轮 Item.ItemList，
    -- 因为 7000+ 个物品全遍历一次大约 1~2ms，每 500ms 扫一遍太频繁。
    -- 中间新创建的物品靠 item.created Hook 立刻补上，不用等下一轮。
    if not CompatMode then
        p0ItemScanTick = (p0ItemScanTick or 0) + 1
        if p0ItemScanTick >= 4 then
            p0ItemScanTick = 0
            local added = 0
            pcall(function()
                -- 第一遍：带 Controller / Turret 的物品不设上限，不能被 600 挤掉。
                -- 判定结果按 prefab 缓存，整轮扫描共用一次 pcall。
                for item in Item.ItemList do
                    if item ~= nil and not item.Removed and HasControllerOrTurret(item) then
                        Game.AddPriorityItem(item)
                    end
                end
                -- 第二遍：其余关键物品，保留上限保护
                for item in Item.ItemList do
                    if added >= 600 then break end
                    if item ~= nil and not item.Removed and IsPriorityItem(item) then
                        Game.AddPriorityItem(item)
                        added = added + 1
                    end
                end
            end)
            p0ItemCount = added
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
    modeTag = CompatMode and L("兼容(追加)", "compat(append)") or L("独立(接管)", "standalone(takeover)")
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
    print(string.format(L("[LAPA-Perf] 已启用 | 模式=%s | 战区半径=%d | %s", "[LAPA-Perf] enabled | mode=%s | combat radius=%d | %s"),
        modeTag, CFG.CombatRadius,
        CompatMode and L("间隔由 Performance Fix 管理", "intervals managed by Performance Fix") or (L("远场角色间隔=", "far character interval=") .. CFG.FarCharacterInterval)))
end)

Hook.Add("roundStart", "LAPAPerf.round", function()
    DetectEnv()
    ApplyGlobalIntervals()
    -- 兼容模式下延迟更久，确保 Performance Fix 先完成它自己的 SetPriority
    Timer.Wait(function() Rescan() end, CompatMode and 1600 or 800)
end)

local lastSelectedItem = nil

Hook.Add("think", "LAPAPerf.scheduler", function()
    TrackFrame()

    -- 玩家选中新物品（椅子/床/潜望镜…）时立刻提权，不等 3 秒一轮的 Rescan
    if CFG.Enabled and not CompatMode then
        local sel = nil
        local c = Character.Controlled
        if c ~= nil then sel = c.SelectedItem end
        if sel ~= lastSelectedItem then
            if sel ~= nil and not sel.Removed then
                pcall(function() Game.AddPriorityItem(sel) end)
            end
            lastSelectedItem = sel
        end
    end

    if Timer.GetTime() - lastScan >= (CFG.RescanIntervalMs / 1000) then
        Rescan()
    end
end)

Hook.Add("item.created", "LAPAPerf.newItem", function(item)
    if item == nil or CompatMode or not CFG.Enabled then return end
    pcall(function()
        if IsPriorityItem(item) then
            Game.AddPriorityItem(item)
        end
    end)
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
Game.AddCommand("cl_perf", L("LAPAPerf：打印帧时间统计与当前模式", "LAPAPerf: print frame time stats and current mode"), function()
    local avg, mx, n = FrameStats()
    if avg == nil then
        print(L("[LAPA-Perf] 还没有采样数据", "[LAPA-Perf] no samples yet"))
        return
    end
    local fps = 0
    if avg > 0 then fps = 1 / avg end
    print(string.format(L("[LAPA-Perf] 模式=%s | 采样 %d 帧 | 平均 %.2f ms (约 %.0f FPS) | 最长 %.1f ms | P0 实体 %d", "[LAPA-Perf] mode=%s | %d frames sampled | avg %.2f ms (~%.0f FPS) | max %.1f ms | P0 entities %d"),
        modeTag, n, avg * 1000, fps, mx * 1000, p0Count))
end)

Game.AddCommand("cl_perf_toggle", L("LAPAPerf：开关本模组（兼容模式下只停追加，不影响 Performance Fix）", "LAPAPerf: toggle this mod (in compatibility mode only stops appending; Performance Fix unaffected)"), function()
    CFG.Enabled = not CFG.Enabled
    if CFG.Enabled then
        ApplyGlobalIntervals()
        Rescan()
        print(L("[LAPA-Perf] 已开启（模式=", "[LAPA-Perf] enabled (mode=") .. modeTag .. "）")
    else
        if not CompatMode then
            RestoreGlobalIntervals()
            pcall(function() Game.ClearPriorityCharacter() end)
            pcall(function() Game.ClearPriorityItem() end)
        end
        print(L("[LAPA-Perf] 已关闭（兼容模式：Performance Fix 不受影响）", "[LAPA-Perf] disabled (compatibility mode: Performance Fix unaffected)"))
    end
end)

Game.AddCommand("cl_perf_mode", L("LAPAPerf：显示当前运行模式与冲突状态", "LAPAPerf: show current mode and conflict status"), function()
    print(string.format(L("[LAPA-Perf] 兼容模式=%s | ManageIntervals=%s | P0=%d", "[LAPA-Perf] compat=%s | ManageIntervals=%s | P0=%d"),
        tostring(CompatMode), tostring(CFG.ManageIntervals), p0Count))
    if CompatMode then
        print(L("  → 检测到 Performance Fix：间隔与静态优先级由它管理，本模组只追加战斗参与者", "  → Performance Fix detected: intervals and static priority are managed by it; this mod only appends combat participants"))
    else
        print(L("  → 未检测到 Performance Fix：本模组自行管理间隔与优先级", "  → Performance Fix not found: this mod manages intervals and priority itself"))
    end
end)
