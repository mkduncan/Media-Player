<#
.SYNOPSIS
    Generates the four 30-second numbered-frame measurement test videos using FFmpeg:
      1. h264_1080p.mp4     - 1920x1080 H.264 (-g 60 -bf 3)
      2. vfr_1080p.mp4      - 1920x1080 H.264 variable frame rate (ExactFrame116Tests filter, -g 60)
      3. rotated90_1080p.mp4 - stream copy of h264_1080p.mp4 with -display_rotation 90
      4. hevc_4k.mp4        - 3840x2160 HEVC (-g 30, as phones record)
    Each frame encodes its 10-bit source frame index N in top bars with a bottom grey orientation strip,
    drawn at 160x90 and enlarged with nearest-neighbor scaling.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$OutputDirectory,

    [int]$DurationSeconds = 30
)

$ErrorActionPreference = 'Stop'

$ffmpegCmd = Get-Command ffmpeg -ErrorAction Stop
$ffprobeCmd = Get-Command ffprobe -ErrorAction Stop
Write-Host "MEASUREMENT_FFMPEG=$($ffmpegCmd.Source)"
Write-Host "MEASUREMENT_FFPROBE=$($ffprobeCmd.Source)"

New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
$outRoot = (Resolve-Path -LiteralPath $OutputDirectory).Path

# 10 binary bars (bits 0..9, up to 1023 frames) across top 70%, uniform grey (70) strip on bottom 30%.
$numberBars = "geq=lum='if(gt(Y,H*0.7),70,if(gt(mod(floor(N/pow(2,floor(X/16))),2),0),235,16))':cb=128:cr=128"
$vfrSelect = "select='if(lt(mod(t,4),2),1,not(mod(n,5)))'"

function Invoke-FfmpegChecked {
    param(
        [string]$Label,
        [string[]]$Arguments
    )
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    & $ffmpegCmd.Source -y -hide_banner -loglevel error @Arguments
    $exit = $LASTEXITCODE
    $sw.Stop()
    if ($exit -ne 0) {
        throw "ffmpeg failed for $Label with exit code $exit."
    }
    Write-Host ("GENERATED {0} in {1:F1}s" -f $Label, $sw.Elapsed.TotalSeconds)
}

$h264Path = Join-Path $outRoot 'h264_1080p.mp4'
Invoke-FfmpegChecked -Label 'h264_1080p.mp4' -Arguments @(
    '-f', 'lavfi', '-i', "color=c=black:s=160x90:r=30000/1001:d=$DurationSeconds",
    '-f', 'lavfi', '-i', "sine=frequency=440:sample_rate=48000:duration=$DurationSeconds",
    '-vf', "$numberBars,scale=1920:1080:flags=neighbor",
    '-c:v', 'libx264', '-preset', 'veryfast', '-g', '60', '-bf', '3', '-sc_threshold', '0',
    '-pix_fmt', 'yuv420p',
    '-c:a', 'aac', '-b:a', '64k',
    '-shortest',
    $h264Path
)

$vfrPath = Join-Path $outRoot 'vfr_1080p.mp4'
Invoke-FfmpegChecked -Label 'vfr_1080p.mp4' -Arguments @(
    '-f', 'lavfi', '-i', "color=c=black:s=160x90:r=30000/1001:d=$DurationSeconds",
    '-f', 'lavfi', '-i', "sine=frequency=440:sample_rate=48000:duration=$DurationSeconds",
    '-vf', "$numberBars,$vfrSelect,scale=1920:1080:flags=neighbor",
    '-fps_mode', 'vfr',
    '-c:v', 'libx264', '-preset', 'veryfast', '-g', '60', '-bf', '2', '-sc_threshold', '0',
    '-pix_fmt', 'yuv420p',
    '-c:a', 'aac', '-b:a', '64k',
    '-shortest',
    $vfrPath
)

$rotatedPath = Join-Path $outRoot 'rotated90_1080p.mp4'
Invoke-FfmpegChecked -Label 'rotated90_1080p.mp4' -Arguments @(
    '-display_rotation', '90',
    '-i', $h264Path,
    '-c', 'copy',
    $rotatedPath
)

$hevcPath = Join-Path $outRoot 'hevc_4k.mp4'
Invoke-FfmpegChecked -Label 'hevc_4k.mp4' -Arguments @(
    '-f', 'lavfi', '-i', "color=c=black:s=160x90:r=30000/1001:d=$DurationSeconds",
    '-f', 'lavfi', '-i', "sine=frequency=440:sample_rate=48000:duration=$DurationSeconds",
    '-vf', "$numberBars,scale=3840:2160:flags=neighbor",
    '-c:v', 'libx265', '-preset', 'ultrafast', '-g', '30',
    '-x265-params', 'log-level=error:keyint=30:min-keyint=30:scenecut=0:no-open-gop=1',
    '-tag:v', 'hvc1',
    '-pix_fmt', 'yuv420p',
    '-c:a', 'aac', '-b:a', '64k',
    '-shortest',
    $hevcPath
)

Write-Output "MEASUREMENT_MEDIA_READY=True dir=$outRoot"
