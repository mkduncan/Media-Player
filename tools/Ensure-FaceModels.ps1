<#
.SYNOPSIS
    Ensures all six SHA-256-pinned optional ONNX face-analysis models are present and
    verified under %LocalAppData%\MediaPlayer\Models (or a custom ModelsDir).
    Used by CI and release workflows so real-model tests and FaceEval accuracy floor
    checks execute with zero skipped tests.
#>
[CmdletBinding()]
param(
    [string]$ModelsDir = ''
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

if ([string]::IsNullOrWhiteSpace($ModelsDir)) {
    $ModelsDir = Join-Path $env:LOCALAPPDATA 'MediaPlayer\Models'
}

New-Item -ItemType Directory -Force -Path $ModelsDir | Out-Null

$openCvZooCommit = '48b10fa505aeb51fbd127fc60a5c660040e823b7'

$expected = @{
    'face_detection_yunet_2023mar.onnx'   = '8f2383e4dd3cfbb4553ea8718107fc0423210dc964f9f4280604804ed2552fa4'
    'face_recognition_sface_2021dec.onnx' = '0ba9fbfa01b5270c96627c4ef784da859931e02f04419c829e83484087c34e79'
    'det_10g.onnx'                        = '5838f7fe053675b1c7a08b633df49e7af5495cee0493c7dcf6697200b85b5b91'
    'w600k_r50.onnx'                      = '4c06341c33c2ca1f86781dab0e829f88ad5b64be9fba56e56bc9ebdefc619e43'
    'genderage.onnx'                      = '4fde69b1c810857b88c64a335084f1c3fe8f01246c9a191b48c7bb756d6652fb'
    'fairface_ethnicity.onnx'             = '9c8c47d437cd310538d233f2465f9ed0524cb7fb51882a37f74e8bc22437fdbf'
}

function Test-ModelHash([string]$name) {
    $path = Join-Path $ModelsDir $name
    if (-not (Test-Path $path)) { return $false }
    return ((Get-FileHash -Path $path -Algorithm SHA256).Hash.ToLowerInvariant() -eq $expected[$name])
}

if (-not (Test-ModelHash 'face_detection_yunet_2023mar.onnx')) {
    Write-Host 'Downloading OpenCV YuNet detector (MIT, ~233 KB)...'
    Invoke-WebRequest -UseBasicParsing -Uri "https://github.com/opencv/opencv_zoo/raw/$openCvZooCommit/models/face_detection_yunet/face_detection_yunet_2023mar.onnx" -OutFile (Join-Path $ModelsDir 'face_detection_yunet_2023mar.onnx')
}

if (-not (Test-ModelHash 'face_recognition_sface_2021dec.onnx')) {
    Write-Host 'Downloading OpenCV SFace recognition model (Apache-2.0, ~37 MB)...'
    Invoke-WebRequest -UseBasicParsing -Uri "https://github.com/opencv/opencv_zoo/raw/$openCvZooCommit/models/face_recognition_sface/face_recognition_sface_2021dec.onnx" -OutFile (Join-Path $ModelsDir 'face_recognition_sface_2021dec.onnx')
}

if (-not (Test-ModelHash 'det_10g.onnx') -or -not (Test-ModelHash 'w600k_r50.onnx') -or -not (Test-ModelHash 'genderage.onnx')) {
    Write-Host 'Downloading InsightFace buffalo_l archive (~288 MB)...'
    $zip = Join-Path ([System.IO.Path]::GetTempPath()) ("buffalo_l_" + [Guid]::NewGuid().ToString('N') + '.zip')
    $ext = Join-Path ([System.IO.Path]::GetTempPath()) ("buffalo_l_" + [Guid]::NewGuid().ToString('N'))
    try {
        Invoke-WebRequest -UseBasicParsing -Uri 'https://github.com/deepinsight/insightface/releases/download/v0.7/buffalo_l.zip' -OutFile $zip
        Expand-Archive -Path $zip -DestinationPath $ext -Force
        foreach ($f in @('det_10g.onnx', 'w600k_r50.onnx', 'genderage.onnx')) {
            $found = Get-ChildItem -Path $ext -Filter $f -Recurse | Select-Object -First 1
            if (-not $found) { throw "Missing $f in buffalo_l.zip" }
            Copy-Item -Path $found.FullName -Destination (Join-Path $ModelsDir $f) -Force
        }
    }
    finally {
        Remove-Item $zip, $ext -Recurse -Force -ErrorAction SilentlyContinue
    }
}

if (-not (Test-ModelHash 'fairface_ethnicity.onnx')) {
    Write-Host 'Downloading FairFace ONNX model (~81 MB)...'
    Invoke-WebRequest -UseBasicParsing -Uri 'https://github.com/yakhyo/fairface-onnx/releases/download/weights/fairface.onnx' -OutFile (Join-Path $ModelsDir 'fairface_ethnicity.onnx')
}

foreach ($name in ($expected.Keys | Sort-Object)) {
    if (-not (Test-ModelHash $name)) {
        throw "SHA-256 verification failed for $name in $ModelsDir"
    }
}

Write-Host "All 6 ONNX models verified against pinned SHA-256 digests in $ModelsDir."
