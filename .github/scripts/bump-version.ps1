<#
.SYNOPSIS
    升版本号：同时更新 VERSION 和 XsCore/filelist.xml 的 name（mod 显示名带版本）。

.DESCRIPTION
    游戏 UI 完全不读 filelist 的 modversion 字段（Cecil 查证：没有任何代码读取
    ContentPackage.ModVersion），mod 列表里只显示 name。所以想让玩家在列表里
    直接看到版本，只能把版本号写进 name。

    这个脚本保证两处永远一致，避免只改一处导致名字和版本对不上。

.EXAMPLE
    .\bump-version.ps1 1.3.1
    .\bump-version.ps1 1.4.0 -NoPackage
#>
param(
    [Parameter(Mandatory=$true, Position=0)]
    [string]$NewVersion,

    # 只改文件，不跑打包门禁
    [switch]$NoPackage
)

$ErrorActionPreference = 'Stop'
$repoRoot = Resolve-Path (Join-Path $PSScriptRoot '..\..')
$versionFile = Join-Path $repoRoot 'VERSION'
$filelist = Join-Path $repoRoot 'XsCore\filelist.xml'
$utf8Bom = [System.Text.UTF8Encoding]::new($true)

if ($NewVersion -notmatch '^\d+\.\d+\.\d+(-[A-Za-z0-9.]+)?$') {
    throw "版本号格式不对：$NewVersion（应为 1.2.3 或 1.2.3-beta.1）"
}

$oldVersion = (Get-Content -LiteralPath $versionFile -Raw).Trim()
if ($oldVersion -eq $NewVersion) {
    Write-Host "VERSION 已经是 $NewVersion，无需修改" -ForegroundColor Yellow
    return
}

# 1) VERSION（无 BOM + LF）
[System.IO.File]::WriteAllText($versionFile, $NewVersion, [System.Text.UTF8Encoding]::new($false))
Write-Host "  VERSION: $oldVersion -> $NewVersion"

# 2) filelist.xml 的 name 与 modversion（BOM + CRLF）
$txt = [System.IO.File]::ReadAllText($filelist, [System.Text.Encoding]::UTF8)
$txt = $txt -replace 'name="[^"]*"', ('name="XsCore 性能优化 ' + $NewVersion + '"')
$txt = $txt -replace 'modversion="[^"]*"', ('modversion="' + $NewVersion + '"')
$txt = $txt -replace "`r?`n", "`r`n"
[System.IO.File]::WriteAllText($filelist, $txt, $utf8Bom)
Write-Host "  modversion: $NewVersion（name 不变）"
# 3) Lua 面板标题里的版本号（XsCore v1.3.0 · AI LOD 设置）
$luaFile = Join-Path $repoRoot 'XsCore\Lua\Autorun\cl_ailod.lua'
if (Test-Path $luaFile) {
    $luaTxt = [System.IO.File]::ReadAllText($luaFile, [System.Text.Encoding]::UTF8)
    $luaTxt = $luaTxt -replace 'local MOD_VERSION = "[^"]*"', ('local MOD_VERSION = "' + $NewVersion + '"')
    $luaTxt = $luaTxt -replace "`r?`n", "`n"
    [System.IO.File]::WriteAllText($luaFile, $luaTxt, [System.Text.UTF8Encoding]::new($false))
    Write-Host "  Lua MOD_VERSION: $NewVersion"
}
Write-Host "  modversion: $NewVersion"

# 3) 可选：跑打包门禁
if (-not $NoPackage) {
    Write-Host ""
    Write-Host "跑打包门禁..." -ForegroundColor Cyan
    & (Join-Path $PSScriptRoot 'package-release.ps1')
}

Write-Host ""
Write-Host "完成。别忘了同步到 LocalMods 再发布到创意工坊。" -ForegroundColor Green