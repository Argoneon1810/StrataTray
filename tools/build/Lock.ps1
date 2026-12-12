# Shared by embed.ps1 and fetch.ps1 (Windows PowerShell 5.1): reads a third_party folder's LOCK.json and checks the
# fetched files against it. Dot-source this file; it defines functions only.

$script:LockSha = [Security.Cryptography.SHA256]::Create()

function Get-Sha256([byte[]]$bytes) {
    return [BitConverter]::ToString($script:LockSha.ComputeHash($bytes)).Replace('-', '').ToLowerInvariant()
}

function Read-Lock([string]$dir) {
    return [IO.File]::ReadAllText((Join-Path $dir 'LOCK.json')) | ConvertFrom-Json
}

# Every file in the folder except LOCK.json, as forward-slash names relative to the folder.
function Get-FetchedName([string]$dir) {
    foreach ($file in [IO.Directory]::GetFiles($dir, '*', 'AllDirectories')) {
        $name = $file.Substring($dir.Length + 1).Replace('\', '/')
        if ($name -ne 'LOCK.json') { $name }
    }
}

# The fetched files, checked: each is in LOCK.json with the same hash, and none is missing. Throws otherwise.
function Get-LockedFile([string]$root, [string]$folder) {
    $dir = Join-Path $root $folder
    $known = @{}
    foreach ($p in (Read-Lock $dir).files.PSObject.Properties) { $known[$p.Name] = $p.Value }
    $seen = 0
    foreach ($name in Get-FetchedName $dir) {
        if (-not $known.ContainsKey($name)) { throw "$folder/$name is not in LOCK.json" }
        $path = Join-Path $dir $name.Replace('/', '\')
        if ((Get-Sha256 ([IO.File]::ReadAllBytes($path))) -ne $known[$name]) { throw "$folder/$name was changed: fetched files are not edited by hand" }
        $seen++
        [pscustomobject]@{ Name = $name; Path = $path }
    }
    if ($seen -ne $known.Count) { throw "$folder has $seen files, LOCK.json has $($known.Count)" }
}
