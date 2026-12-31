-- =====================================================================
-- cl_report — 一键生成诊断报告（TXT）
--
-- 用法：cl_report
-- 输出：<游戏目录>/cl_report.txt
--
-- 为什么存在：
--   控制台日志滚太快，复制不方便；这个指令把能读到的状态
--   全部写进一个文件，直接发给开发者定位问题。
--
-- 1.2 起：C# 层不再让你自己去翻控制台，而是直接解析同目录下的
--   StatusThrottle_diag.log / AILod_diag.log，把最后一次统计、探针、帧率
--   原样带进报告。
-- =====================================================================

-- 本文件所在目录（LuaCs 传入的第一个参数就是包目录）
local MOD_PATH = select(1, ...) or ""
-- 统一成正斜杠并补尾斜杠，避免拼接出 LocalMods\LAPAStatusThrottle_diag.log
MOD_PATH = MOD_PATH:gsub("\\", "/")
if MOD_PATH ~= "" and MOD_PATH:sub(-1) ~= "/" then MOD_PATH = MOD_PATH .. "/" end

local L = _G.LAPA_L or function(zh, en) return zh end

local function Safe(fn, default)
    local ok, v = pcall(fn)
    if ok then return v end
    return default
end

local function Fmt(f, ...)
    local ok, s = pcall(string.format, f, ...)
    if ok then return s end
    return f
end

-- 报告行收集
local lines = {}
local function W(s) lines[#lines + 1] = tostring(s or "") end
local function WL() W("") end

-- 时间戳
local function Now()
    return Safe(function()
        return os.date("%Y-%m-%d %H:%M:%S")
    end, "?")
end

-- 安全读取颜色/布尔
local function Bool(b) return b and L("是", "yes") or L("否", "no") end

---------------------------------------------------------------------
-- 分区：环境
---------------------------------------------------------------------
local function SectionEnv()
    W(L("========== 环境 ==========", "========== Environment =========="))
    W(L("生成时间      : ", "Generated at  : ") .. Now())
    -- 版本：多个候选
    -- 1.15 里 GameMain.Version 是 static Version 字段
    local ver = Safe(function() return GameMain.Version end, nil)
             or Safe(function() return Game.Version end, nil)
             or Safe(function() return Game.VersionString end, nil)
    W(L("游戏版本      : ", "Game version  : ") .. (ver and tostring(ver) or L("读不到", "unavailable")))

    -- LuaCs 版本：试多个入口
    local lv = Safe(function() return LuaCsSetup.Instance.Version end, nil)
            or Safe(function() return LuaCsSetup.Version end, nil)
    W(L("LuaCs 版本    : ", "LuaCs version : ") .. (lv and tostring(lv) or L("读不到", "unavailable")))

    -- 各 interval
    W("characterUpdateInterval : " .. tostring(Safe(function() return Game.characterUpdateInterval end, "?")))
    W("mapEntityUpdateInterval : " .. tostring(Safe(function() return Game.mapEntityUpdateInterval end, "?")))
    W("poweredUpdateInterval   : " .. tostring(Safe(function() return Game.poweredUpdateInterval end, "?")))
    W("Timer.AccumulatorMax    : " .. tostring(Safe(function() return Timer.AccumulatorMax end, "?")))
    WL()
end

---------------------------------------------------------------------
-- 分区：我们的模组
---------------------------------------------------------------------
local function SectionOurMods()
    W(L("========== 我们的优化模组 ==========", "========== Our optimization mods =========="))

    -- ---- Lua 层 ----
    W(L("[Lua 层]", "[Lua layer]"))

    local pf = Safe(function() return PerformanceFix ~= nil end, false)
    W(Fmt("  Performance Fix          : %s", pf and L("已加载", "loaded") or L("未加载", "not loaded")))

    local xp = Safe(function() return LAPAPerf ~= nil end, false)
    W(Fmt(L("  LAPAPerf（战斗感知）        : %s", "  LAPAPerf (combat awareness)  : %s"), xp and L("已加载", "loaded") or L("未加载", "not loaded")))
    if xp then
        local mode = Safe(function() return LAPAPerf.Mode end, nil)
        local radius = Safe(function() return LAPAPerf.CFG and LAPAPerf.CFG.CombatRadius end, nil)
        if mode then W(L("      模式                    : ", "      mode                  : ") .. tostring(mode)) end
        if radius then W(L("      战区半径                : ", "      combat radius         : ") .. tostring(radius)) end
    end

    local xl = Safe(function() return LAPALight ~= nil end, false)
    W(Fmt(L("  LAPALight（光照感知）        : %s", "  LAPALight (light awareness)  : %s"), xl and L("已加载", "loaded") or L("未加载", "not loaded")))
    if xl then
        local mf = Safe(function() return LAPALight.CFG and LAPALight.CFG.MinFactor end, nil)
        local ub = Safe(function() return LAPALight.CFG and LAPALight.CFG.UnlimitedBase end, nil)
        if mf then W(Fmt(L("      全黑系数                : %.2f", "      dark factor           : %.2f"), mf)) end
        if ub then W(L("      本地生物基数            : ", "      local creature base   : ") .. tostring(ub)) end
    end

    -- ---- C# 层：直接读诊断日志 ----
    WL()
    W(L("[C# 层]（读自 *_diag.log 最后一条统计）", "[C# layer] (last stats line from *_diag.log)"))

    -- 多路径回退：MOD_PATH → 游戏根目录 LocalMods → 工坊目录
    -- 返回 (内容, 成功的路径)
    local _diagProbe = {}
    local function ReadDiag(fileName)
        local candidates = {}

        if MOD_PATH ~= "" then
            candidates[#candidates + 1] = MOD_PATH .. fileName
        end

        local base = Safe(function() return System.AppDomain.CurrentDomain.BaseDirectory end, nil)
        if base then
            local bs = base:sub(-1)
            if bs ~= "/" and bs ~= "\\" then base = base .. "/" end
            candidates[#candidates + 1] = base .. "LocalMods/LAPA 性能优化/" .. fileName
            candidates[#candidates + 1] = base .. "LocalMods\\LAPA 性能优化\\" .. fileName
        end

        for _, path in ipairs(candidates) do
            local c = Safe(function() return System.IO.File.ReadAllText(path) end, nil)
            if not c then c = Safe(function() return File.Read(path) end, nil) end
            if c and #c > 0 then
                _diagProbe[#_diagProbe + 1] = path .. "  ✅"
                return c, path
            else
                _diagProbe[#_diagProbe + 1] = path .. "  ✗"
            end
        end
        return nil, nil
    end

    local function LastLine(content, keyword)
        if not content then return nil end
        local found = nil
        for line in content:gmatch("[^\r\n]+") do
            if line:find(keyword, 1, true) then found = line end
        end
        return found
    end

    local stLog = ReadDiag("StatusThrottle_diag.log")
    if stLog then
        local stat  = LastLine(stLog, "统计 |")
        local probe = LastLine(stLog, "探针 |")
        local fps   = LastLine(stLog, "帧率 |")
        W("  LAPA-StatusThrottle : " .. (stat or L("尚未产生统计（开局不足 30 秒）", "no stats yet (less than 30s into the round)")))
        if fps   then W(L("  帧率             : ", "  FPS             : ") .. fps) end
        if probe then W(L("  范围遍历探针     : ", "  range probe     : ") .. probe) end
    else
        W(L("  StatusThrottle_diag.log : 读不到", "  StatusThrottle_diag.log : unavailable"))
    end

    local alLog = ReadDiag("AILod_diag.log")
    if alLog then
        local loaded = LastLine(alLog, "OnLoadCompleted")
        W("  LAPA-AILod          : " .. (loaded or L("无 OnLoadCompleted 记录", "no OnLoadCompleted record")))
    else
        W(L("  AILod_diag.log   : 读不到", "  AILod_diag.log   : unavailable"))
    end

    -- 把尝试过的路径列出来，方便定位是路径错还是权限错
    if #_diagProbe > 0 then
        W(L("  --- 路径探测 ---", "  --- path probe ---"))
        W("  MOD_PATH = " .. (MOD_PATH ~= "" and MOD_PATH or L("(空)", "(empty)")))
        for _, p in ipairs(_diagProbe) do W("  " .. p) end
    end
    WL()
end

---------------------------------------------------------------------
-- 分区：运行时数据
---------------------------------------------------------------------
local function SectionRuntime()
    W(L("========== 运行时 ==========", "========== Runtime =========="))

    local chars = 0
    Safe(function()
        for _ in Character.CharacterList do chars = chars + 1 end
    end)
    W(L("角色总数        : ", "Characters      : ") .. chars)

    local items = 0
    Safe(function()
        for _ in Item.ItemList do items = items + 1 end
    end)
    W(L("物品总数        : ", "Items           : ") .. items)

    local subs = 0
    Safe(function()
        for _ in Submarine.Loaded do subs = subs + 1 end
    end)
    W(L("已加载潜艇      : ", "Loaded submarines: ") .. subs)

    -- 玩家位置
    local ctrl = Safe(function() return Character.Controlled end, nil)
    if ctrl then
        W(L("玩家角色        : ", "Player character: ") .. tostring(Safe(function() return ctrl.Name end, "?")))
        W(L("玩家位置        : ", "Player position : ") .. tostring(Safe(function()
            return string.format("%.0f, %.0f", ctrl.WorldPosition.X, ctrl.WorldPosition.Y)
        end, "?")))
    end
    WL()
end

---------------------------------------------------------------------
-- 分区：AI 状态抽样（判断 AILod 有没有用）
---------------------------------------------------------------------
local function SectionAI()
    W(L("========== AI 抽样（最多 15 个非玩家）==========", "========== AI sample (up to 15 non-players) =========="))
    W(Fmt("%-4s %-22s %-16s %-10s %-12s %s", "ID", L("名称", "Name"), "AIState", L("速度", "Speed"), L("距最近玩家", "Dist to player"), L("是否人类", "Human?")))

    local count = 0
    Safe(function()
        for c in Character.CharacterList do
            if count >= 15 then break end
            if c ~= nil and not c.Removed and not c.IsPlayer and c.AIController ~= nil then
                count = count + 1

                -- AIState：枚举要 ToString()，直接 tostring 会得到数字
                local st = Safe(function()
                    local s = c.AIState
                    if s == nil then return "nil" end
                    local okT, v = pcall(function() return s.ToString() end)
                    if okT and v ~= nil then return tostring(v) end
                    return tostring(s)
                end, "?")

                local sp = Safe(function() return c.CurrentSpeed or 0 end, 0)
                local hp = Safe(function() return c.IsHuman end, false)

                -- 名称：优先 Info.Name，回退 Name
                local nm = Safe(function()
                    local n = c.Info and c.Info.Name
                    if n ~= nil and tostring(n) ~= "" then return tostring(n) end
                    return tostring(c.Name)
                end, "?")

                -- 距最近玩家
                local dist = Safe(function()
                    local best = 1e9
                    for p in Character.CharacterList do
                        if p ~= nil and not p.Removed and (p.IsPlayer or p == Character.Controlled) then
                            local d = (p.WorldPosition - c.WorldPosition).Length()
                            if d < best then best = d end
                        end
                    end
                    return best
                end, -1)

                W(Fmt("%-4s %-22s %-16s %-10.2f %-12.0f %s",
                    tostring(Safe(function() return c.ID end, "?")),
                    nm,
                    st, sp, dist, Bool(hp)))
            end
        end
    end)

    if count == 0 then W(L("  （当前没有 AI 角色）", "  (no AI characters)")) end
    WL()
end

---------------------------------------------------------------------
-- 分区：潜艇电力（如果玩家在船上）
---------------------------------------------------------------------
local function SectionPower()
    W(L("========== 玩家潜艇电力 ==========", "========== Player submarine power =========="))

    local sub = Safe(function()
        local c = Character.Controlled
        return c and c.Submarine or nil
    end, nil)

    if not sub then
        W(L("  （玩家不在潜艇上）", "  (player is not on a submarine)"))
        WL()
        return
    end

    W(L("潜艇名称        : ", "Submarine name  : ") .. tostring(Safe(function() return sub.Info and sub.Info.Name end, "?")))

    Safe(function()
        local reactors, sc, jb = 0, 0, 0
        for item in Item.ItemList do
            if item ~= nil and not item.Removed and item.Submarine == sub then
                local idf = Safe(function() return tostring(item.Prefab.Identifier) end, "")
                if idf == "reactor1" then reactors = reactors + 1
                elseif idf == "supercapacitor" then sc = sc + 1
                elseif idf == "junctionbox" then jb = jb + 1
                end
            end
        end
        W(L("反应堆          : ", "Reactors        : ") .. reactors)
        W(L("超级电容器      : ", "Supercapacitors : ") .. sc)
        W(L("接线盒          : ", "Junction boxes  : ") .. jb)
    end)

    WL()
end

---------------------------------------------------------------------
-- 分区：已知问题提示
---------------------------------------------------------------------
local function SectionNotes()
    W(L("========== 已知提示 ==========", "========== Notes =========="))
    W(L("  1. GetItemsCache 命中率需要玩一会儿才有数据（刚启动 0% 正常）", "  1. GetItemsCache hit rate needs some play time (0% right after start is normal)"))
    W(L("  2. C# 层状态读自 StatusThrottle_diag.log / AILod_diag.log，若显示读不到请先确认插件已加载", "  2. C# status is read from StatusThrottle_diag.log / AILod_diag.log; if unavailable, confirm the plugins are loaded"))
    W(L("  3. 如果 EA 报 ambiguous method signature，是 EA 自己的兼容问题", "  3. If EA reports ambiguous method signature, it is EA's own compatibility issue"))
    WL()
end

---------------------------------------------------------------------
-- 写文件
---------------------------------------------------------------------
local function WriteFile(path, content)
    -- 方案 A：LuaCs 自带的 File 包装（MoonSharp 里可用）
    local okA = Safe(function()
        File.WriteAllText(path, content)
        return true
    end, false)
    if okA then return true end

    -- 方案 B：.NET System.IO（沙箱可能挡）
    local okB = Safe(function()
        System.IO.File.WriteAllText(path, content, System.Text.Encoding.UTF8)
        return true
    end, false)
    if okB then return true end

    -- 方案 C：标准 Lua io（若 LuaCs 开了 io 库）
    local okC = Safe(function()
        local f = io.open(path, "w")
        if f == nil then return false end
        f:write(content)
        f:close()
        return true
    end, false)

    return okC
end

---------------------------------------------------------------------
-- 主命令
---------------------------------------------------------------------
Game.AddCommand("cl_report", L("生成诊断报告到 cl_report.txt", "Write a diagnostic report to cl_report.txt"), function()
    lines = {}

    W("##############################################################")
    W(L("#  Barotrauma 诊断报告", "#  Barotrauma diagnostic report"))
    W(L("#  由 LAPA 的 cl_report 生成", "#  Generated by LAPA cl_report"))
    W("##############################################################")
    WL()

    SectionEnv()
    SectionOurMods()
    SectionRuntime()
    SectionAI()
    SectionPower()
    SectionNotes()

    W("##############################################################")
    W(L("#  报告结束", "#  End of report"))
    W("##############################################################")

    local content = table.concat(lines, "\n")

    -- 候选路径：模组目录优先（LuaCs 沙箱允许写模组目录，其它位置多半被拦）
    local modTxt = (MOD_PATH ~= "" and MOD_PATH or "LocalMods/LAPA 性能优化/") .. "cl_report.txt"
    local paths = {
        -- 1. 模组目录（沙箱内，必成）
        modTxt,
        -- 2. 桌面
        Safe(function()
            local d = System.Environment.GetFolderPath(System.Environment.SpecialFolder.Desktop)
            return d .. "\\cl_report.txt"
        end, nil),
        -- 3. 我的文档
        Safe(function()
            local d = System.Environment.GetFolderPath(System.Environment.SpecialFolder.MyDocuments)
            return d .. "\\cl_report.txt"
        end, nil),
        -- 4. 游戏目录
        Safe(function() return System.AppDomain.CurrentDomain.BaseDirectory .. "cl_report.txt" end, nil),
        -- 5. 当前工作目录
        "cl_report.txt",
    }

    local written = nil
    for _, p in ipairs(paths) do
        if p and WriteFile(p, content) then
            written = p
            break
        end
    end

    -- 控制台反馈
    print("")
    print("========================================")
    print(L("  诊断报告已生成", "  Diagnostic report generated"))
    print("========================================")
    if written then
        print(L("  路径: ", "  Path: ") .. written)
    else
        print(L("  !! 写文件失败，改为直接输出到控制台", "  !! Failed to write file; printing to console instead"))
        for _, l in ipairs(lines) do print(l) end
    end
    print(L("  行数: ", "  Lines: ") .. #lines)
    print("========================================")
    print("")
end)

---------------------------------------------------------------------
-- cl_fps：直接打印当前帧率，用于光照/特效/画质开关前后的对比
---------------------------------------------------------------------
Game.AddCommand("cl_fps", L("显示最近记录的帧率（读自诊断日志，最多延迟 30 秒）", "Show the latest recorded frame rate (from the diag log, up to 30s delay)"), function()
    -- LuaCs 不导出 GameMain 静态类，只能从 C# 侧写的日志里读
    local log = Safe(function() return System.IO.File.ReadAllText(MOD_PATH .. "StatusThrottle_diag.log") end, nil)
    if not log then log = Safe(function() return File.Read(MOD_PATH .. "StatusThrottle_diag.log") end, nil) end

    if not log then
        print(L("[cl_fps] 读不到 StatusThrottle_diag.log", "[cl_fps] Cannot read StatusThrottle_diag.log"))
        print(L("  请确认 LAPA-StatusThrottle 已加载（控制台搜 [LAPA-StatusThrottle] 已加载）", "  Confirm LAPA-StatusThrottle is loaded (search [LAPA-StatusThrottle] in the console)"))
        return
    end

    local last, prev
    for line in log:gmatch("[^\r\n]+") do
        if line:find("帧率 |", 1, true) then prev = last; last = line end
    end

    if not last then
        print(L("[cl_fps] 日志里还没有帧率记录（游戏跑满 30 秒后才会写第一条）", "[cl_fps] No FPS entry in the log yet (the first is written after 30s in game)"))
        return
    end

    print(L("[cl_fps] 最近记录的帧率：", "[cl_fps] Last recorded frame rate:"))
    if prev then print(L("  上一条: ", "  Previous: ") .. prev) end
    print(L("  最新  : ", "  Latest  : ") .. last)
    print("")
    print(L("  对比方法：改画质/光照后等 30 秒以上，再敲一次 cl_fps", "  To compare: change graphics/lighting, wait 30+ seconds, run cl_fps again"))
    print(L("  更快的办法：设置 → 图形 → 打开「显示帧率」，屏幕角落会实时显示", "  Faster: Settings → Graphics → enable Show FPS to see it live in the corner"))
end)
