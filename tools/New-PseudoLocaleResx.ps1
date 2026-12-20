<#
.SYNOPSIS
    Generates a qps-ploc pseudo-localized .resx file from the neutral en-US Strings.resx.
    Accents ASCII letters, lengthens visible text by ~35% (minimum 3 padding glyphs), wraps
    values in [ ... ], and preserves {0} format placeholders, %ENV% tokens, and &/&& mnemonics.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$InputResx,

    [Parameter(Mandatory = $true)]
    [string]$OutputResx
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $InputResx)) {
    throw "Input resx not found: $InputResx"
}

$script:PseudoCharMap = @{
    [char]'A' = [char]0x00C1
    [char]'C' = [char]0x00C7
    [char]'D' = [char]0x0110
    [char]'E' = [char]0x00C9
    [char]'G' = [char]0x011E
    [char]'H' = [char]0x0126
    [char]'I' = [char]0x00CD
    [char]'J' = [char]0x0134
    [char]'K' = [char]0x0136
    [char]'L' = [char]0x0141
    [char]'N' = [char]0x00D1
    [char]'O' = [char]0x00D3
    [char]'R' = [char]0x0158
    [char]'S' = [char]0x0160
    [char]'T' = [char]0x0162
    [char]'U' = [char]0x00DA
    [char]'W' = [char]0x0174
    [char]'Y' = [char]0x00DD
    [char]'Z' = [char]0x017D
    [char]'a' = [char]0x00E1
    [char]'c' = [char]0x00E7
    [char]'d' = [char]0x0111
    [char]'e' = [char]0x00E9
    [char]'g' = [char]0x011F
    [char]'h' = [char]0x0127
    [char]'i' = [char]0x00ED
    [char]'j' = [char]0x0135
    [char]'k' = [char]0x0137
    [char]'l' = [char]0x0142
    [char]'n' = [char]0x00F1
    [char]'o' = [char]0x00F3
    [char]'r' = [char]0x0159
    [char]'s' = [char]0x0161
    [char]'t' = [char]0x0163
    [char]'u' = [char]0x00FA
    [char]'w' = [char]0x0175
    [char]'y' = [char]0x00FD
    [char]'z' = [char]0x017E
}

function ConvertTo-PseudoText {
    param([string]$InputText)
    if ([string]::IsNullOrEmpty($InputText)) {
        return ''
    }

    $sb = New-Object System.Text.StringBuilder ($InputText.Length + 16)
    [void]$sb.Append('[')

    $visibleLetters = 0
    $i = 0
    $len = $InputText.Length
    while ($i -lt $len) {
        $ch = $InputText[$i]

        if ($ch -eq '{') {
            if (($i + 1 -lt $len) -and $InputText[$i + 1] -eq '{') {
                [void]$sb.Append('{{')
                $i += 2
                continue
            }
            $closeIdx = $InputText.IndexOf('}', $i + 1)
            if ($closeIdx -gt $i) {
                [void]$sb.Append($InputText, $i, $closeIdx - $i + 1)
                $i = $closeIdx + 1
                continue
            }
        }
        elseif ($ch -eq '}' -and ($i + 1 -lt $len) -and $InputText[$i + 1] -eq '}') {
            [void]$sb.Append('}}')
            $i += 2
            continue
        }

        if ($ch -eq '%') {
            $nextPct = $InputText.IndexOf('%', $i + 1)
            if ($nextPct -gt ($i + 1)) {
                $bodyOk = $true
                for ($j = $i + 1; $j -lt $nextPct; $j++) {
                    $bc = $InputText[$j]
                    if (-not [char]::IsLetterOrDigit($bc) -and $bc -ne '_') {
                        $bodyOk = $false
                        break
                    }
                }
                if ($bodyOk) {
                    [void]$sb.Append($InputText, $i, $nextPct - $i + 1)
                    $i = $nextPct + 1
                    continue
                }
            }
        }

        if ($ch -eq '&') {
            if (($i + 1 -lt $len) -and $InputText[$i + 1] -eq '&') {
                [void]$sb.Append('&&')
                $i += 2
                continue
            }
            [void]$sb.Append('&')
            $i++
            continue
        }

        if ($ch -eq "`r" -or $ch -eq "`n" -or $ch -eq "`t") {
            [void]$sb.Append($ch)
            $i++
            continue
        }

        if ($script:PseudoCharMap.ContainsKey($ch)) {
            [void]$sb.Append($script:PseudoCharMap[$ch])
        }
        else {
            [void]$sb.Append($ch)
        }

        $code = [int]$ch
        if (($code -ge 65 -and $code -le 90) -or ($code -ge 97 -and $code -le 122)) {
            $visibleLetters++
        }
        $i++
    }

    $padCount = [Math]::Max(3, [int][Math]::Ceiling($visibleLetters * 0.35))
    [void]$sb.Append(' ')
    [void]$sb.Append([char]0x00B7, $padCount)
    [void]$sb.Append(']')
    return $sb.ToString()
}

$doc = New-Object System.Xml.XmlDocument
$doc.PreserveWhitespace = $true
$doc.Load((Resolve-Path -LiteralPath $InputResx).Path)

$dataNodes = $doc.SelectNodes('/root/data')
$count = 0
foreach ($node in $dataNodes) {
    $valNode = $node.SelectSingleNode('value')
    if ($null -ne $valNode) {
        $valNode.InnerText = ConvertTo-PseudoText -InputText $valNode.InnerText
        $count++
    }
}

$outDir = Split-Path -Parent $OutputResx
if (-not [string]::IsNullOrWhiteSpace($outDir) -and -not (Test-Path -LiteralPath $outDir)) {
    New-Item -ItemType Directory -Force -Path $outDir | Out-Null
}

$settings = New-Object System.Xml.XmlWriterSettings
$settings.Encoding = New-Object System.Text.UTF8Encoding ($false)
$settings.Indent = $false
$writer = [System.Xml.XmlWriter]::Create($OutputResx, $settings)
try {
    $doc.Save($writer)
}
finally {
    $writer.Close()
}

Write-Host "Generated pseudo-locale resx with $count entries: $OutputResx"
