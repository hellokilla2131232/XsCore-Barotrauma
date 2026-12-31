-- =====================================================================
-- 00_i18n — LAPA 多语言支持（中文 / English）
--
-- 语言来源（优先级从高到低）：
--   1) AILod.cfg 里的 language=zh / en（手动覆盖，auto = 自动）
--   2) 游戏设置里的语言（游戏根目录 config_player.xml 的 language="..."）
--   3) Windows 系统语言（CultureInfo.CurrentUICulture）
--   4) 兜底：中文
--
-- 用法：
--   local L = _G.LAPA_L or function(zh, en) return zh end
--   L("中文", "English")
--
-- 文件名以 00_ 开头，保证在 cl_ailod / cl_status / cl_report / xsperffix 之前加载。
-- =====================================================================

local MOD_PATH = select(1, ...)

-- ---------- 读 AILod.cfg 里的 language 覆盖 ----------
local function ReadOverride()
    local path
    if type(MOD_PATH) == "string" and MOD_PATH ~= "" then
        path = MOD_PATH .. "/AILod.cfg"
    else
        path = "AILod.cfg"
    end

    local ok, content = pcall(function() return System.IO.File.ReadAllText(path) end)
    if not ok or not content then
        ok, content = pcall(function() return File.Read(path) end)
    end
    if not ok or not content then return nil end

    for line in content:gmatch("[^\r\n]+") do
        local s = line:gsub("^%s+", ""):gsub("%s+$", "")
        if s ~= "" and s:sub(1, 1) ~= "#" then
            local k, v = s:match("^([%w_]+)%s*=%s*(.-)%s*$")
            if k == "language" and v and v ~= "" then
                return v:lower()
            end
        end
    end
    return nil
end

-- ---------- 语言标签判定 ----------
local function IsChineseTag(tag)
    if tag == nil then return nil end
    local t = tostring(tag):lower()
    if t == "" then return nil end
    if t:find("chinese", 1, true) or t:sub(1, 2) == "zh" then return true end
    return false
end

-- ---------- 游戏语言（config_player.xml） ----------
local function DetectGameLanguage()
    local ok, base = pcall(function()
        return System.AppDomain.CurrentDomain.BaseDirectory
    end)
    if not ok or not base then return nil end

    local candidates = {
        base .. "config_player.xml",
        base .. "config_gameclient.xml",
    }
    pcall(function()
        local appdata = System.Environment.GetFolderPath(
            System.Environment.SpecialFolder.LocalApplicationData)
        if appdata and appdata ~= "" then
            candidates[#candidates + 1] =
                appdata .. "\\Daedalic Entertainment GmbH\\Barotrauma\\config_player.xml"
        end
    end)

    for _, p in ipairs(candidates) do
        local okr, content = pcall(function() return System.IO.File.ReadAllText(p) end)
        if okr and content then
            local lang = content:match('language="([^"]*)"')
            local zh = IsChineseTag(lang)
            if zh ~= nil then return zh and "zh" or "en" end
        end
    end
    return nil
end

-- ---------- 系统语言兜底 ----------
local function DetectSystemLanguage()
    local ok, name = pcall(function()
        return System.Globalization.CultureInfo.CurrentUICulture.Name
    end)
    if ok and name then
        local zh = IsChineseTag(name)
        if zh ~= nil then return zh and "zh" or "en" end
    end
    return "zh"
end

-- ---------- 解析最终语言 ----------
local autoLang = DetectGameLanguage() or DetectSystemLanguage()

local function Resolve(v)
    if v == "zh" or v == "en" then return v end
    return autoLang
end

_G.LAPA_AUTO_LANG = autoLang
_G.LAPA_LANG = Resolve((ReadOverride() or ""))

-- 面板切换语言时调用：立即更新当前语言（下次打开面板即可重新翻译）
_G.LAPA_SET_LANG = function(v)
    _G.LAPA_LANG = Resolve(v)
end

-- 取当前语言对应的文案。en 缺失时退回中文。
_G.LAPA_L = function(zh, en)
    if _G.LAPA_LANG == "en" then
        if en ~= nil then return en end
    end
    return zh
end
