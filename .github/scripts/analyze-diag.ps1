# XsCore 诊断日志速读
#   用法： powershell -NoProfile -ExecutionPolicy Bypass -File .github\scripts\analyze-diag.ps1
#          可选 -Path <日志文件>  默认读内测版的 StatusThrottle_diag.log
param(
    [string]$Path = "E:\SteamLibrary\steamapps\common\Barotrauma\LocalMods\XsCore\StatusThrottle_diag.log"
)

if (-not (Test-Path $Path)) {
    Write-Host "找不到日志：$Path" -ForegroundColor Red
    Write-Host "先跑一遍游戏，或确认 mod 是否加载成功。" -ForegroundColor Yellow
    exit 1
}

$lines = Get-Content $Path -Encoding UTF8
Write-Host "==== 日志概况 ====" -ForegroundColor Cyan
Write-Host ("文件：{0}" -f $Path)
Write-Host ("行数：{0}   大小：{1:N0} B" -f $lines.Count, (Get-Item $Path).Length)

# ---------- 1. 节流总账（看 计时器豁免 是否在涨）----------
$stats = @($lines | Where-Object { $_ -match '统计 \|' })
Write-Host "`n==== 节流总账（最后 5 次）====" -ForegroundColor Cyan
if ($stats.Count -eq 0) {
    Write-Host "没有统计行 —— patch 可能没挂上。" -ForegroundColor Red
} else {
    $stats | Select-Object -Last 5 | ForEach-Object { Write-Host "  $_" }

    $last = $stats[-1]
    $exempt = $null
    if ($last -match '计时器豁免=(\d+)') { $exempt = [int]$Matches[1] }
    Write-Host ""
    if ($exempt -eq $null) {
        Write-Host "  [判读] 本日志里没有「计时器豁免」列 —— 说明跑的是旧版插件。" -ForegroundColor Yellow
    } elseif ($exempt -eq 0) {
        Write-Host "  [判读] 豁免数为 0：没有任何 condition/charge 类效果被识别，手雷引信仍在被节流。" -ForegroundColor Red
    } else {
        Write-Host ("  [判读] 已豁免 {0} 次 —— 计时器类效果确实被放行了。" -f $exempt) -ForegroundColor Green
    }
}

# ---------- 2. 分散状态 ----------
$spread = @($lines | Where-Object { $_ -match '分散 \|' })
Write-Host "`n==== 时间片分散（最后一次）====" -ForegroundColor Cyan
if ($spread.Count -eq 0) { Write-Host "  （无）" } else { Write-Host "  $($spread[-1])" }

# ---------- 3. 卡顿与归因 ----------
$drops = @($lines | Where-Object { $_ -match '卡顿#' })
Write-Host "`n==== 卡顿 ====" -ForegroundColor Cyan
Write-Host ("  卡顿条数：{0}" -f $drops.Count)
$emptyAttrib = 0
foreach ($l in $lines) { if ($l -match '归因 \|' -and $l -match [regex]::Escape('Item=0.0ms(0/0.0%)')) { $emptyAttrib++ } }
Write-Host ("  空归因行：{0}（>0 说明有些卡顿没被任何系统覆盖）" -f $emptyAttrib)

# ---------- 4. 跳过 TOP20 ----------
$top = @($lines | Where-Object { $_ -match '跳过TOP20' })
Write-Host "`n==== 被跳过最多的物品（最后一次）====" -ForegroundColor Cyan
if ($top.Count -eq 0) {
    Write-Host "  （无 —— itemSpread 关着时本来就不会有）"
} else {
    $t = $top[-1]
    if ($t.Length -gt 240) { $t = $t.Substring(0, 240) + " ..." }
    Write-Host "  $t"
}

# ---------- 5. 报错 ----------
$errs = @($lines | Where-Object { $_ -match '失败|异常|Exception|Error' })
Write-Host "`n==== 报错 ====" -ForegroundColor Cyan
if ($errs.Count -eq 0) {
    Write-Host "  无" -ForegroundColor Green
} else {
    $errs | Select-Object -Last 8 | ForEach-Object { Write-Host "  $_" -ForegroundColor Red }
}

Write-Host "`n==== 怎么看手雷修好了 ====" -ForegroundColor Cyan
Write-Host "  1) 游戏里：扔一颗，约 4 秒炸（修之前是 4 分钟 = 等于不炸）"
Write-Host "  2) 日志里：计时器豁免= 每秒涨 60 左右"
Write-Host "  3) 拦截率会从 ~35% 掉下来几个点，这是正常的（引信不再被拦）"