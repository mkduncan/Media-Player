<#
.SYNOPSIS
    Measures seek-bar bookmark tick pixel coverage and WCAG 2.2 contrast from ON/OFF bitmaps.
.DESCRIPTION
    Dot-source this script to import Get-WcagContrast and Measure-SeekBarTickContrast,
    or run it directly with -OnBitmapPath and -OffBitmapPath to enforce the strict tick gate:
      - At least MinCoverageFraction (default 0.80) of expected tick pixels
        (BookmarkCount * TickWidthPx * TickHeightPx) must change (max RGB delta >= 12)
        AND meet >= MinContrast (default 3.0:1) WCAG 2.2 contrast.
      - The median WCAG 2.2 contrast computed across EVERY changed pixel (not only
        passing pixels) must be >= MinContrast (default 3.0:1).
#>
[CmdletBinding()]
param(
    [string]$OnBitmapPath,
    [string]$OffBitmapPath,
    [int]$BookmarkCount = 2,
    [int]$TickWidthPx = 3,
    [int]$TickHeightPx = 10,
    [double]$MinCoverageFraction = 0.80,
    [double]$MinContrast = 3.0,
    [int]$MinChannelDelta = 12,
    [string]$Context = 'ON vs OFF',
    [string]$ExpectedTickCentersPx = '',
    [int]$PositionTolerancePx = 1,
    [string]$ExpectedTickYRanges = '',
    [double]$MaxChangedFraction = 1.10
)

function Get-WcagContrast {
    param(
        [Parameter(Mandatory = $true)][System.Drawing.Color]$A,
        [Parameter(Mandatory = $true)][System.Drawing.Color]$B
    )
    $lin = {
        param([byte]$ch)
        $s = $ch / 255.0
        if ($s -le 0.04045) { return $s / 12.92 }
        return [Math]::Pow(($s + 0.055) / 1.055, 2.4)
    }
    $l1 = 0.2126 * (& $lin $A.R) + 0.7152 * (& $lin $A.G) + 0.0722 * (& $lin $A.B)
    $l2 = 0.2126 * (& $lin $B.R) + 0.7152 * (& $lin $B.G) + 0.0722 * (& $lin $B.B)
    $hi = [Math]::Max($l1, $l2)
    $lo = [Math]::Min($l1, $l2)
    return ($hi + 0.05) / ($lo + 0.05)
}

function Measure-SeekBarTickContrast {
    param(
        [Parameter(Mandatory = $true)][System.Drawing.Bitmap]$OnBmp,
        [Parameter(Mandatory = $true)][System.Drawing.Bitmap]$OffBmp,
        [string]$Context = 'ON vs OFF',
        [int]$BookmarkCount = 2,
        [int]$TickWidthPx = 3,
        [int]$TickHeightPx = 10,
        [double]$MinCoverageFraction = 0.80,
        [double]$MinContrast = 3.0,
        [int]$MinChannelDelta = 12,
        [string]$ExpectedTickCentersPx = '',
        [int]$PositionTolerancePx = 1,
        [string]$ExpectedTickYRanges = '',
        [double]$MaxChangedFraction = 1.10,
        [scriptblock]$LogCallback = $null
    )
    if ($OnBmp.Width -ne $OffBmp.Width -or $OnBmp.Height -ne $OffBmp.Height) {
        throw "[S4] Seek bar capture size mismatch for ${Context}: $($OnBmp.Width)x$($OnBmp.Height) vs $($OffBmp.Width)x$($OffBmp.Height)."
    }
    if ($BookmarkCount -le 0 -or $TickWidthPx -le 0 -or $TickHeightPx -le 0) {
        throw "[S4] Expected tick geometry must be positive for ${Context}: count=$BookmarkCount width=$TickWidthPx height=$TickHeightPx."
    }

    $inv = [System.Globalization.CultureInfo]::InvariantCulture
    $centers = New-Object System.Collections.Generic.List[int]
    if (-not [string]::IsNullOrWhiteSpace($ExpectedTickCentersPx)) {
        foreach ($tok in ($ExpectedTickCentersPx -split '[,;\s]+')) {
            $trimmed = $tok.Trim()
            if ([string]::IsNullOrWhiteSpace($trimmed)) { continue }
            $centers.Add([int]::Parse($trimmed, $inv))
        }
        if ($centers.Count -ne $BookmarkCount) {
            throw "[S4] Expected $BookmarkCount tick center X coordinate(s) for ${Context}, got $($centers.Count) ('$ExpectedTickCentersPx')."
        }
    }

    $yRanges = New-Object System.Collections.Generic.List[int[]]
    if (-not [string]::IsNullOrWhiteSpace($ExpectedTickYRanges)) {
        foreach ($tok in ($ExpectedTickYRanges -split '[,;\s]+')) {
            $trimmed = $tok.Trim()
            if ([string]::IsNullOrWhiteSpace($trimmed)) { continue }
            if ($trimmed -match '^(\d+)-(\d+)$') {
                $yTop = [int]::Parse($Matches[1], $inv)
                $yBot = [int]::Parse($Matches[2], $inv)
                if ($yBot -lt $yTop) { throw "[S4] Invalid Y range '$trimmed' for ${Context}." }
                $yRanges.Add([int[]]@($yTop, $yBot))
            }
            else {
                throw "[S4] Malformed ExpectedTickYRanges token '$trimmed' for ${Context}."
            }
        }
    }

    $expectedPixels = $BookmarkCount * $TickWidthPx * $TickHeightPx
    $requiredPassing = [int][Math]::Ceiling($expectedPixels * $MinCoverageFraction)
    $maxAllowedChanged = [int][Math]::Floor($expectedPixels * $MaxChangedFraction)
    $halfWidth = [int][Math]::Floor($TickWidthPx / 2)
    $totalChanged = 0
    $changed = 0
    $passingCount = 0
    $allRatios = New-Object System.Collections.Generic.List[double]

    for ($py = 0; $py -lt $OnBmp.Height; $py++) {
        $yOk = ($yRanges.Count -eq 0)
        if (-not $yOk) {
            foreach ($yr in $yRanges) {
                if ($py -ge $yr[0] -and $py -le $yr[1]) { $yOk = $true; break }
            }
        }
        for ($px = 0; $px -lt $OnBmp.Width; $px++) {
            $cOn = $OnBmp.GetPixel($px, $py)
            $cOff = $OffBmp.GetPixel($px, $py)
            $dR = [Math]::Abs([int]$cOn.R - [int]$cOff.R)
            $dG = [Math]::Abs([int]$cOn.G - [int]$cOff.G)
            $dB = [Math]::Abs([int]$cOn.B - [int]$cOff.B)
            $delta = [Math]::Max($dR, [Math]::Max($dG, $dB))
            if ($delta -ge $MinChannelDelta) {
                $totalChanged++
                $inExpectedPos = ($centers.Count -eq 0)
                if (-not $inExpectedPos -and $yOk) {
                    foreach ($cx in $centers) {
                        if ([Math]::Abs($px - $cx) -le ($halfWidth + $PositionTolerancePx)) {
                            $inExpectedPos = $true
                            break
                        }
                    }
                }
                if ($inExpectedPos) {
                    $changed++
                    $ratio = Get-WcagContrast -A $cOn -B $cOff
                    $allRatios.Add($ratio)
                    if ($ratio -ge $MinContrast) {
                        $passingCount++
                    }
                }
            }
        }
    }

    if ($totalChanged -gt $maxAllowedChanged) {
        throw "[S4] Seek bar changed too many pixels ($Context): totalChanged=$totalChanged px exceeds max allowed $maxAllowedChanged px ($($MaxChangedFraction.ToString('P0', $inv)) of $expectedPixels expected; inPosChanged=$changed px)."
    }

    if ($changed -eq 0) {
        throw "[S4] Expected >= $requiredPassing of $expectedPixels expected tick pixels ($($MinCoverageFraction.ToString('P0', $inv))) to change at >= $($MinContrast.ToString('F1', $inv)):1 ($Context), got 0 in-position changed pixels (totalChanged=$totalChanged px)."
    }

    $allRatios.Sort()
    $mid = [int][Math]::Floor($allRatios.Count / 2)
    if (($allRatios.Count % 2) -eq 0) {
        $median = ($allRatios[$mid - 1] + $allRatios[$mid]) / 2.0
    }
    else {
        $median = $allRatios[$mid]
    }
    $summary = "[S4] Seek-bar bookmark ticks ($Context): totalChanged=$totalChanged px (max<=$maxAllowedChanged), inPosChanged=$changed px, >=$($MinContrast.ToString('F1', $inv)):1=$passingCount/$expectedPixels px (required>=$requiredPassing), median contrast (all in-position changed)=$($median.ToString('F2', $inv)):1"
    if ($LogCallback) {
        & $LogCallback $summary
    }

    if ($passingCount -lt $requiredPassing) {
        throw "[S4] Bookmark tick coverage below gate ($Context): $passingCount/$expectedPixels px at >= $($MinContrast.ToString('F1', $inv)):1 (required >= $requiredPassing; inPosChanged=$changed px, totalChanged=$totalChanged px, median all changed=$($median.ToString('F2', $inv)):1)."
    }
    if ($median -lt $MinContrast) {
        throw "[S4] Bookmark tick median contrast across all $changed changed pixels below $($MinContrast.ToString('F1', $inv)):1 ($Context): $($median.ToString('F2', $inv)):1 ($passingCount/$expectedPixels px passed)."
    }

    return [double]$median
}

if ($MyInvocation.InvocationName -ne '.') {
    Set-StrictMode -Version Latest
    $ErrorActionPreference = 'Stop'
    Add-Type -AssemblyName System.Drawing

    if ([string]::IsNullOrWhiteSpace($OnBitmapPath) -or [string]::IsNullOrWhiteSpace($OffBitmapPath)) {
        Write-Error 'Both -OnBitmapPath and -OffBitmapPath are required when invoking Measure-SeekBarTickContrast.ps1 directly.'
        exit 2
    }
    if (-not (Test-Path -LiteralPath $OnBitmapPath) -or -not (Test-Path -LiteralPath $OffBitmapPath)) {
        Write-Error "Bitmap file not found: on='$OnBitmapPath' off='$OffBitmapPath'"
        exit 2
    }

    $onBmp = $null
    $offBmp = $null
    try {
        $onBmp = New-Object System.Drawing.Bitmap ($OnBitmapPath)
        $offBmp = New-Object System.Drawing.Bitmap ($OffBitmapPath)
        $median = Measure-SeekBarTickContrast `
            -OnBmp $onBmp `
            -OffBmp $offBmp `
            -Context $Context `
            -BookmarkCount $BookmarkCount `
            -TickWidthPx $TickWidthPx `
            -TickHeightPx $TickHeightPx `
            -MinCoverageFraction $MinCoverageFraction `
            -MinContrast $MinContrast `
            -MinChannelDelta $MinChannelDelta `
            -ExpectedTickCentersPx $ExpectedTickCentersPx `
            -PositionTolerancePx $PositionTolerancePx `
            -ExpectedTickYRanges $ExpectedTickYRanges `
            -MaxChangedFraction $MaxChangedFraction `
            -LogCallback { param($msg) Write-Host $msg }
        Write-Host "TICK_GATE_PASS=True MEDIAN=$($median.ToString('F2', [System.Globalization.CultureInfo]::InvariantCulture))"
        exit 0
    }
    catch {
        Write-Host "TICK_GATE_PASS=False ERROR=$($_.Exception.Message)"
        exit 1
    }
    finally {
        if ($onBmp) { $onBmp.Dispose() }
        if ($offBmp) { $offBmp.Dispose() }
    }
}
