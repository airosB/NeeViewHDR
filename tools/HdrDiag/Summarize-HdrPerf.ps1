# HDRPERF の行を集計し、HDR 表示のコントロールを作り直すときの所要時間をまとめる。
# 使い方: powershell -ExecutionPolicy Bypass -File .\tools\HdrDiag\Summarize-HdrPerf.ps1 [-LogPath <path>] [-TailLines <n>] [-Detail]
param(
    [Parameter(Mandatory = $false)]
    [string]$LogPath,

    [Parameter(Mandatory = $false)]
    [int]$TailLines = 0,

    # コントロールごと、ページ移動ごとの一覧も出す。
    [switch]$Detail,

    # ページ移動の操作よりこれ以上前に作られていたら、先読みで作られたとみなす（ミリ秒）。
    [Parameter(Mandatory = $false)]
    [double]$PrefetchMarginMs = 20
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Resolve-LatestLogPath {
    param([string]$Root)

    $profileDir = Join-Path $Root 'NeeView\bin\x64\Debug\net10.0-windows\win-x64\Profile'
    if (-not (Test-Path $profileDir)) {
        throw "Profile directory not found: $profileDir"
    }

    $latest = Get-ChildItem -Path $profileDir -Filter 'Log-*.txt' -File |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1

    if ($null -eq $latest) {
        throw "No log file found in $profileDir"
    }

    return $latest.FullName
}

$repoRoot = Resolve-Path (Join-Path $PSScriptRoot '..\..')
if ([string]::IsNullOrWhiteSpace($LogPath)) {
    $LogPath = Resolve-LatestLogPath -Root $repoRoot
}

if (-not (Test-Path $LogPath)) {
    throw "Log file not found: $LogPath"
}

$lines = @(Get-Content -Path $LogPath)
if ($TailLines -gt 0 -and $lines.Count -gt $TailLines) {
    $lines = $lines[($lines.Count - $TailLines)..($lines.Count - 1)]
}

$invariant = [System.Globalization.CultureInfo]::InvariantCulture

function ConvertTo-Number {
    param([object]$Text)

    if ($null -eq $Text) {
        return $null
    }

    $value = 0.0
    if ([double]::TryParse([string]$Text, [System.Globalization.NumberStyles]::Float, $invariant, [ref]$value)) {
        return $value
    }

    return $null
}

# 1 行を「時刻、イベント名、key=value の組」に分ける。
$events = New-Object System.Collections.Generic.List[object]
foreach ($line in $lines) {
    if ($line -notmatch 'HDRPERF: t=(\S+) (.*)$') {
        continue
    }

    $time = ConvertTo-Number $Matches[1]
    $body = $Matches[2]
    $fields = @{}
    $name = $null

    # page= はファイル名で空白を含むことがあるので、行の最後に置き、残りを丸ごと値にする。
    $pageIndex = $body.IndexOf(' page=')
    if ($pageIndex -ge 0) {
        $fields['page'] = $body.Substring($pageIndex + 6)
        $body = $body.Substring(0, $pageIndex)
    }

    $tokens = $body -split ' '
    foreach ($token in $tokens) {
        if ($token -match '^([^=]+)=(.*)$') {
            $fields[$Matches[1]] = $Matches[2]
        }
        elseif ($null -eq $name -and $token -ne '') {
            $name = $token
        }
    }

    $events.Add([pscustomobject]@{ T = $time; Name = $name; Fields = $fields })
}

Write-Output ("LogPath: {0}" -f $LogPath)
Write-Output ("HDRPERF lines: {0}" -f $events.Count)
if ($events.Count -eq 0) {
    Write-Output 'HDRPERF の行がありません。HDR 表示を有効にして画像を切り替えてから実行してください。'
    return
}

# コントロールごとにまとめる。
$controls = [ordered]@{}
function Get-ControlRecord {
    param([string]$Id)

    if (-not $controls.Contains($Id)) {
        $controls[$Id] = [pscustomobject]@{
            Ctrl = $Id
            Page = ''
            CreatedAt = $null
            Ctor = $null
            FallbackImage = $null
            WaitBuild = $null
            Window = $null
            Device = $null
            Shader = $null
            Compile = $null
            Present1 = $null
            Texture1 = $null
            SwapChain1 = $null
            PresentCall1 = $null
            PresentCount = 0
            Shown = $null
            ShownAt = $null
            Ready = $null
            Committed = $null
        }
    }

    return $controls[$Id]
}

$moves = New-Object System.Collections.Generic.List[object]
$pendingMove = $null
$pendingRange = $null

foreach ($e in $events) {
    $f = $e.Fields
    switch ($e.Name) {
        'prewarm' {
            Write-Output ("prewarm at t={0}: device={1} ms, shader={2} ms, total={3} ms" -f $e.T, $f['device'], $f['shader'], $f['total'])
        }
        'move' {
            # 遅延移動では同じページへの move が読み込みの前後で 2 回出る。最初の 1 回を操作の時刻とみなす。
            if ($null -eq $pendingMove -or $pendingRange -ne $f['next']) {
                $pendingMove = $e
                $pendingRange = $f['next']
            }
        }
        'move-done' {
            $requestAt = $e.T
            if ($null -ne $pendingMove -and $pendingRange -eq $f['next']) {
                $requestAt = $pendingMove.T
            }
            $moves.Add([pscustomobject]@{
                Range = $f['next']
                RequestAt = $requestAt
                DoneAt = $e.T
                ShownAt = $null
                ShownCtrl = ''
                Prefetched = ''
            })
            $pendingMove = $null
            $pendingRange = $null
        }
        'create' {
            $c = Get-ControlRecord $f['ctrl']
            $c.Page = $f['page']
            $c.Ctor = ConvertTo-Number $f['ctor']
            $c.FallbackImage = ConvertTo-Number $f['fallbackImage']
            # create の行は new が終わったあとに出るので、作り始めた時刻はそこから ctor を引いたものになる。
            $c.CreatedAt = $e.T - $c.Ctor
        }
        'build-window' {
            $c = Get-ControlRecord $f['ctrl']
            $c.WaitBuild = ConvertTo-Number $f['sinceCreate']
            $c.Window = ConvertTo-Number $f['window']
            $c.Device = ConvertTo-Number $f['device']
            $c.Shader = ConvertTo-Number $f['shader']
            $c.Compile = ConvertTo-Number $f['compile']
        }
        'present' {
            $c = Get-ControlRecord $f['ctrl']
            $c.PresentCount++
            if ($f['n'] -eq '1') {
                $c.Present1 = ConvertTo-Number $f['total']
                $c.Texture1 = ConvertTo-Number $f['texture']
                $c.SwapChain1 = ConvertTo-Number $f['swapchain']
                $c.PresentCall1 = ConvertTo-Number $f['present']
            }
        }
        'shown' {
            $c = Get-ControlRecord $f['ctrl']
            $c.Shown = ConvertTo-Number $f['sinceCreate']
            $c.ShownAt = $e.T
        }
        'ready' {
            $c = Get-ControlRecord $f['ctrl']
            $c.Ready = ConvertTo-Number $f['sinceCreate']
        }
        'committed' {
            $c = Get-ControlRecord $f['ctrl']
            $c.Committed = ConvertTo-Number $f['sinceCreate']
        }
    }
}

# ページ移動ごとに、選択が切り替わったあと最初に見えた子ウィンドウを結びつける。
$shownList = @($controls.Values | Where-Object { $null -ne $_.ShownAt } | Sort-Object ShownAt)
for ($i = 0; $i -lt $moves.Count; $i++) {
    $m = $moves[$i]
    $limit = [double]::MaxValue
    if ($i + 1 -lt $moves.Count) {
        $limit = $moves[$i + 1].DoneAt
    }

    $hit = $shownList | Where-Object { $_.ShownAt -ge $m.DoneAt -and $_.ShownAt -lt $limit } | Select-Object -First 1
    if ($null -ne $hit) {
        $m.ShownAt = $hit.ShownAt
        $m.ShownCtrl = $hit.Ctrl
        if ($null -ne $hit.CreatedAt) {
            # 同じキー操作の中で作られたコントロールは、move の行より少しだけ前の時刻になる。
            # その分は先読みとみなさない。
            if ($hit.CreatedAt -lt $m.RequestAt - $PrefetchMarginMs) {
                $m.Prefetched = 'yes'
            }
            else {
                $m.Prefetched = 'no'
            }
        }
    }
}

function Get-Stats {
    param(
        [string]$Metric,
        [object[]]$Values
    )

    $sorted = @($Values | Where-Object { $null -ne $_ } | Sort-Object)
    if ($sorted.Count -eq 0) {
        return
    }

    $median = $sorted[[int][math]::Floor(($sorted.Count - 1) * 0.5)]
    $p90 = $sorted[[int][math]::Floor(($sorted.Count - 1) * 0.9)]
    [pscustomobject]@{
        Metric = $Metric
        Count = $sorted.Count
        Median = [math]::Round($median, 1)
        P90 = [math]::Round($p90, 1)
        Max = [math]::Round($sorted[-1], 1)
    }
}

$all = @($controls.Values)
$created = @($all | Where-Object { $null -ne $_.CreatedAt })

Write-Output ''
Write-Output '--- Controls ---'
Write-Output ("created`t{0}" -f $created.Count)
Write-Output ("shown`t{0}" -f @($created | Where-Object { $null -ne $_.Shown }).Count)
Write-Output ("ready`t{0}" -f @($created | Where-Object { $null -ne $_.Ready }).Count)
Write-Output ("committed`t{0}" -f @($created | Where-Object { $null -ne $_.Committed }).Count)
Write-Output ("never-shown`t{0}" -f @($created | Where-Object { $null -eq $_.Shown }).Count)

Write-Output ''
Write-Output '--- Control lifetime (ms) ---'
$stats = @(
    Get-Stats 'create: new (ctor)' ($all | ForEach-Object { $_.Ctor })
    Get-Stats 'create: fallback image' ($all | ForEach-Object { $_.FallbackImage })
    Get-Stats 'create -> BuildWindowCore' ($all | ForEach-Object { $_.WaitBuild })
    Get-Stats 'build: CreateWindowEx' ($all | ForEach-Object { $_.Window })
    Get-Stats 'build: device' ($all | ForEach-Object { $_.Device })
    Get-Stats 'build: shader pipeline' ($all | ForEach-Object { $_.Shader })
    Get-Stats 'build: shader compile' ($all | ForEach-Object { $_.Compile })
    Get-Stats 'present#1: total' ($all | ForEach-Object { $_.Present1 })
    Get-Stats 'present#1: texture' ($all | ForEach-Object { $_.Texture1 })
    Get-Stats 'present#1: swapchain' ($all | ForEach-Object { $_.SwapChain1 })
    Get-Stats 'present#1: Present()' ($all | ForEach-Object { $_.PresentCall1 })
    Get-Stats 'create -> shown' ($all | ForEach-Object { $_.Shown })
    Get-Stats 'create -> ready' ($all | ForEach-Object { $_.Ready })
    Get-Stats 'create -> committed' ($all | ForEach-Object { $_.Committed })
)
$stats | Format-Table -AutoSize | Out-String -Width 200 | Write-Output

Write-Output '--- Page moves (ms) ---'
Write-Output ("moves`t{0}" -f $moves.Count)
Write-Output ("prefetched (control created more than {0} ms before the move)`t{1}" -f $PrefetchMarginMs, @($moves | Where-Object { $_.Prefetched -eq 'yes' }).Count)
Write-Output ("created on the move`t{0}" -f @($moves | Where-Object { $_.Prefetched -eq 'no' }).Count)
$moveStats = @(
    Get-Stats 'request -> selection switched' ($moves | ForEach-Object { $_.DoneAt - $_.RequestAt })
    Get-Stats 'selection switched -> shown' ($moves | Where-Object { $null -ne $_.ShownAt } | ForEach-Object { $_.ShownAt - $_.DoneAt })
    Get-Stats 'request -> shown' ($moves | Where-Object { $null -ne $_.ShownAt } | ForEach-Object { $_.ShownAt - $_.RequestAt })
)
$moveStats | Format-Table -AutoSize | Out-String -Width 200 | Write-Output

if ($Detail) {
    Write-Output '--- Controls (detail) ---'
    $all | Select-Object Ctrl, Page, Ctor, FallbackImage, WaitBuild, Window, Shader, Compile, Present1, Texture1, SwapChain1, Shown, Ready, Committed |
        Format-Table -AutoSize | Out-String -Width 400 | Write-Output

    Write-Output '--- Page moves (detail) ---'
    $moves | Select-Object Range,
        @{ Name = 'Wait'; Expression = { [math]::Round($_.DoneAt - $_.RequestAt, 1) } },
        @{ Name = 'ToShown'; Expression = { if ($null -ne $_.ShownAt) { [math]::Round($_.ShownAt - $_.DoneAt, 1) } } },
        ShownCtrl, Prefetched |
        Format-Table -AutoSize | Out-String -Width 300 | Write-Output
}
