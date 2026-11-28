param(
    [Parameter(Mandatory = $false)]
    [string]$LogPath,

    [Parameter(Mandatory = $false)]
    [string[]]$Patterns = @(
        'HDRVIS:',
        'CreateImageSource Entry=',
        'Registered GPU payload Entry=',
        'GPU payload not found',
        'CreateLoadedContent page=',
        'useTrueHdrSwapChain=',
        'HDR transition overlay',
        'HDR transition committed',
        'Recreate control',
        'Reuse HDR control',
        'PresentBitmap skipped',
        'HDRPATH:',
        'PresentCurrentBitmap done',
        'FirstFramePresented',
        'Reveal host in HDR-hold',
        'UpdateImage(HDR-overlay-hold)',
        'UpdateImage(SDR-fallback)',
        'SwapChain created',
        'SwapChain colorspace set',
        'Exception',
        'Error'
    )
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

Write-Output ("LogPath: {0}" -f $LogPath)
Select-String -Path $LogPath -Pattern $regex |
    ForEach-Object { "{0}: {1}" -f $_.LineNumber, $_.Line }
