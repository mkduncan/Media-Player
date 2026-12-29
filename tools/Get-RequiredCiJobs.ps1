<#
.SYNOPSIS
    Prints the jobs of ci.yml that a complete run on a release's commit has, one name per line.
    Releases up to v1.17.0 were built before the job "Media measurements" existed.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ReleaseTag
)

$ErrorActionPreference = 'Stop'

if ($ReleaseTag.Trim() -notmatch '^v(\d+\.\d+\.\d+)$') {
    throw "Invalid ReleaseTag '$ReleaseTag': expected vMAJOR.MINOR.PATCH."
}
$releaseVersion = [version]$Matches[1]

'Build and test'
if ($releaseVersion -gt [version]'1.17.0') {
    'Media measurements'
}
'Face accuracy floor check'
'Publish and smoke-test win-x64'
