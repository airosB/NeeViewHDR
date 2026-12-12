param(
    [Parameter(Mandatory = $false)]
    [string]$LogPath,

    [Parameter(Mandatory = $false)]
    [string[]]$Patterns = @(
        'HDRVIS:',
        'HDRGEN:',
        'PFDBG:',
        'CreateImageSource Entry=',
        'Registered GPU payload Entry=',
        'GPU payload not found',
        'CreateLoadedContent page=',
        'Keep current HDR frame while next source is loading',
        'Page changed on recycled container',
        'useTrueHdrSwapChain=',
        'Swapchain eligibility reason=',
        'Suppress swapchain continuation for non-ready HDR source',
        'HDR transition overlay',
        'HDR transition layers prepared',
        'HDR transition committed',
        'watchdog observed timeout',
        'forcedCommit=false',
        'Recreate control',
        'Reuse HDR control',
        'PresentBitmap skipped',
        'DeferredPresent retry',
        'DeferredPresent give up',
        'HDRPATH:',
        'HDRHOLD:',
        'HDRTRACE:',
        'HDROUT:',
        'HDRVIEW:',
        'HDRTEX:',
        'HDRWIN:',
        'HDRPERF:',
        'HDRCHK:',
        'fit-viewport',
        'PresentCurrentBitmap done',
        'FirstFramePresented',
        'Reveal host in HDR-hold',
        'OnCurrentFramePresented stage=',
        'FramePresented filtered.',
        'Keep fallback until output stabilizes',
        'UpdateImage(HDR-overlay-hold',
        'UpdateImage(SDR-fallback)',
        'SwapChain created',
        'SwapChain colorspace set',
        'Exception',
        'Error'
    ),

    [Parameter(Mandatory = $false)]
    [int]$TailLines = 0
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

$regex = ($Patterns | ForEach-Object { [Regex]::Escape($_) }) -join '|'

$allLines = Get-Content -Path $LogPath
$startLine = 1
$targetLines = $allLines
if ($TailLines -gt 0 -and $allLines.Count -gt $TailLines) {
    $startIndex = $allLines.Count - $TailLines
    $startLine = $startIndex + 1
    $targetLines = $allLines[$startIndex..($allLines.Count - 1)]
}

function Count-Matches {
    param(
        [string[]]$Lines,
        [string]$Pattern
    )

    return @($Lines | Where-Object { $_ -match $Pattern }).Count
}

Write-Output ("LogPath: {0}" -f $LogPath)
for ($i = 0; $i -lt $targetLines.Count; $i++) {
    $line = $targetLines[$i]
    if ($line -match $regex) {
        "{0}: {1}" -f ($startLine + $i), $line
    }
}

$summaryPatterns = @(
    @{ Label = 'HDR transition committed reason=ready'; Regex = 'HDRDBG: HDR transition committed reason=ready' },
    @{ Label = 'HDR transition committed reason=watchdog'; Regex = 'HDRDBG: HDR transition committed reason=watchdog' },
    @{ Label = 'HDRGEN: requested generation='; Regex = 'HDRGEN: sid=.*requested generation=' },
    @{ Label = 'HDRGEN: ready generation='; Regex = 'HDRGEN: sid=.*ready generation=' },
    @{ Label = 'HDRGEN: committed generation='; Regex = 'HDRGEN: sid=.*committed generation=' },
    @{ Label = 'HDRGEN: invalidated-late-ready'; Regex = 'HDRGEN: sid=.*invalidated-late-ready' },
    @{ Label = 'HDRGEN: invalidated-watchdog'; Regex = 'HDRGEN: sid=.*invalidated-watchdog' },
    @{ Label = 'HDRGEN: watchdog-timeout'; Regex = 'HDRGEN: sid=.*watchdog-timeout' },
    @{ Label = 'HDRGEN: inactive-commit-suppressed'; Regex = 'HDRGEN: sid=.*inactive-commit-suppressed' },
    @{ Label = 'forcedCommit=false'; Regex = 'HDRDBG: HDR transition watchdog observed timeout\. forcedCommit=false' },
    @{ Label = 'Keep current HDR frame while next source is loading'; Regex = 'Keep current HDR frame while next source is loading' },
    @{ Label = 'Page changed on recycled container'; Regex = 'Page changed on recycled container' },
    @{ Label = 'Suppress swapchain continuation for non-ready HDR source'; Regex = 'Suppress swapchain continuation for non-ready HDR source' },
    @{ Label = 'HDR transition layers source=previous-visual-snapshot'; Regex = 'HDR transition layers prepared .*source=previous-visual-snapshot' },
    @{ Label = 'HDR transition layers source=previous-frame-snapshot'; Regex = 'HDR transition layers prepared .*source=previous-frame-snapshot' },
    @{ Label = 'PFDBG: ViewBox'; Regex = 'PFDBG: ViewBox' },
    @{ Label = 'PFDBG: UpdateFrame'; Regex = 'PFDBG: UpdateFrame' },
    @{ Label = 'PFDBG: Layout'; Regex = 'PFDBG: Layout' },
    @{ Label = 'PFDBG: TransformChanged'; Regex = 'PFDBG: TransformChanged' },
    @{ Label = 'PFDBG: ViewContentChanged'; Regex = 'PFDBG: ViewContentChanged range=' },
    @{ Label = 'PFDBG: ViewContentChanged action=Size'; Regex = 'PFDBG: ViewContentChanged range=.*action=Size' },
    @{ Label = 'PFDBG: ViewContentChanged action=ContentLoading'; Regex = 'PFDBG: ViewContentChanged range=.*action=ContentLoading' },
    @{ Label = 'PFDBG: ViewContentChanged action=ContentLoaded'; Regex = 'PFDBG: ViewContentChanged range=.*action=ContentLoaded' },
    @{ Label = 'PFDBG: ViewContentChanged action=ContentFailed'; Regex = 'PFDBG: ViewContentChanged range=.*action=ContentFailed' },
    @{ Label = 'PFDBG: ViewContentChanged action=Selection'; Regex = 'PFDBG: ViewContentChanged range=.*action=Selection' },
    @{ Label = 'PFDBG: ViewContentChanged force UpdateFrame'; Regex = 'PFDBG: ViewContentChanged force UpdateFrame' },
    @{ Label = 'PFDBG: Deferred UpdateFrame'; Regex = 'PFDBG: Deferred UpdateFrame reason=' },
    @{ Label = 'HDRCHK: aspect diagnostics'; Regex = 'HDRCHK: host=' },
    @{ Label = 'HDRCHK: aspect-mismatch-warning'; Regex = 'HDRCHK: aspect-mismatch-warning' },
    @{ Label = 'HDRCHK: fit-viewport'; Regex = 'HDRCHK: fit-viewport' },
    @{ Label = 'PresentBitmap skipped'; Regex = 'PresentBitmap skipped' },
    @{ Label = 'DeferredPresent retry'; Regex = 'DeferredPresent retry' },
    @{ Label = 'DeferredPresent give up'; Regex = 'DeferredPresent give up' }
)

Write-Output ''
Write-Output '--- Summary ---'
foreach ($entry in $summaryPatterns) {
    $count = Count-Matches -Lines $targetLines -Pattern $entry.Regex
    Write-Output ("{0}`t{1}" -f $entry.Label, $count)
}
