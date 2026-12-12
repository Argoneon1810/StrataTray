# Build helper (Windows PowerShell 5.1): fetches the third-party files that the build embeds, exactly as their
# LOCK.json records them. The files are not kept in git; build.cmd and test.cmd call this first.
#   - A folder that already has fetched files is left alone (embed.ps1 checks their hashes).
#   - An empty folder is filled from the source in its LOCK.json. Every file must match its recorded hash,
#     otherwise nothing is written.
# To move to a new Strata version use tools/strata-web/update.py, which also runs the contract and UI tests.
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
. (Join-Path $PSScriptRoot 'Lock.ps1')
Add-Type -AssemblyName System.IO.Compression

# Where Strata keeps its chat page inside its repository. Same as WEB_PREFIX in tools/strata-web/update.py.
$StrataWebPrefix = 'terminal/serve/web/'

function Get-Download([string]$url) {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    $client = New-Object Net.WebClient
    $client.Headers.Add('User-Agent', 'StrataTray-build')
    try { return $client.DownloadData($url) } finally { $client.Dispose() }
}

function Open-Zip([byte[]]$bytes) {
    return New-Object IO.Compression.ZipArchive((New-Object IO.MemoryStream(, $bytes)), [IO.Compression.ZipArchiveMode]::Read)
}

function Read-Entry($entry) {
    $stream = $entry.Open()
    $buffer = New-Object IO.MemoryStream
    try { $stream.CopyTo($buffer); return , $buffer.ToArray() } finally { $stream.Dispose() }
}

# Strata's chat page: the repository archive at the locked commit, its LICENSE and the page folder.
function Get-StrataWeb($lock) {
    $repo = ([Uri]$lock.repo).AbsolutePath.Trim('/')
    $zip = Open-Zip (Get-Download "https://codeload.github.com/$repo/zip/$($lock.commit)")
    try {
        $out = @{}
        foreach ($entry in $zip.Entries) {
            $path = $entry.FullName.Substring($entry.FullName.IndexOf('/') + 1)
            if ($path -eq 'LICENSE') { $name = $path }
            elseif ($path.StartsWith($StrataWebPrefix) -and $entry.Name) { $name = 'web/' + $path.Substring($StrataWebPrefix.Length) }
            else { continue }
            $out[$name] = Read-Entry $entry
        }
        return $out
    } finally { $zip.Dispose() }
}

# The WebView2 SDK package from NuGet. The package hash is checked first; each file is the entry with the
# recorded name and hash (the package holds several builds of some files).
function Get-WebView2($lock) {
    $package = Get-Download $lock.source
    if ((Get-Sha256 $package) -ne $lock.packageSha256) { throw "webview2: the package from $($lock.source) does not match LOCK.json" }
    $zip = Open-Zip $package
    try {
        $out = @{}
        foreach ($p in $lock.files.PSObject.Properties) {
            foreach ($entry in $zip.Entries) {
                if ($entry.Name -ne $p.Name) { continue }
                $bytes = Read-Entry $entry
                if ((Get-Sha256 $bytes) -eq $p.Value) { $out[$p.Name] = $bytes; break }
            }
        }
        return $out
    } finally { $zip.Dispose() }
}

function Sync-Folder([string]$folder, [scriptblock]$fetch) {
    $dir = Join-Path $root $folder
    if (@(Get-FetchedName $dir).Count -gt 0) { return }
    $lock = Read-Lock $dir
    Write-Output "[fetch] $folder"
    $got = & $fetch $lock
    foreach ($p in $lock.files.PSObject.Properties) {
        if (-not $got.ContainsKey($p.Name)) { throw "$folder/$($p.Name) was not found at the source" }
        if ((Get-Sha256 $got[$p.Name]) -ne $p.Value) { throw "$folder/$($p.Name) from the source does not match LOCK.json" }
    }
    foreach ($p in $lock.files.PSObject.Properties) {
        $path = Join-Path $dir $p.Name.Replace('/', '\')
        [IO.Directory]::CreateDirectory((Split-Path $path)) | Out-Null
        [IO.File]::WriteAllBytes($path, $got[$p.Name])
    }
}

try {
    Sync-Folder 'third_party\strata-web' ${function:Get-StrataWeb}
    Sync-Folder 'third_party\webview2' ${function:Get-WebView2}
    exit 0
}
catch {
    [Console]::Error.WriteLine('[FAIL] fetch: ' + $_.Exception.Message)
    exit 1
}
