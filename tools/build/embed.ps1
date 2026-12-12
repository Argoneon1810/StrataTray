# Build helper (Windows PowerShell 5.1): checks fetched files against their LOCK.json and writes the csc response file
# that embeds them. A fetched file that was edited by hand, is missing, or is not in the record stops the build.
param([Parameter(Mandatory = $true)][string]$Out)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
. (Join-Path $PSScriptRoot 'Lock.ps1')

try {
    $lines = New-Object Collections.Generic.List[string]
    foreach ($f in Get-LockedFile $root 'third_party\strata-web') { $lines.Add('/resource:"' + $f.Path + '",strata/' + $f.Name) }
    foreach ($f in Get-LockedFile $root 'third_party\webview2') { $lines.Add('/resource:"' + $f.Path + '",webview2/' + $f.Name) }
    $lines.Add('/resource:"' + (Join-Path $root 'src\UI\Chat\adapter.js') + '",chat/adapter.js')
    [IO.File]::WriteAllLines($Out, $lines, (New-Object Text.UTF8Encoding($true)))
    exit 0
}
catch {
    [Console]::Error.WriteLine('[FAIL] ' + $_.Exception.Message)
    exit 1
}
