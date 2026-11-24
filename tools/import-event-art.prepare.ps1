[CmdletBinding()]
param(
    [string]$JarPath = 'G:\steam\steamapps\common\SlayTheSpire\desktop-1.0.jar',
    [string]$StageRoot = 'G:\tmp\sts2-113-20261113\events-split\private-art'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$base = [IO.Path]::GetFullPath('G:\tmp\sts2-113-20261113\events-split\private-art').TrimEnd('\')
$stage = [IO.Path]::GetFullPath($StageRoot).TrimEnd('\')
$jar = [IO.Path]::GetFullPath($JarPath)
$installedJar = [IO.Path]::GetFullPath('G:\steam\steamapps\common\SlayTheSpire\desktop-1.0.jar')
function Under([string]$Path, [string]$Root) {
    return $Path.Equals($Root, [StringComparison]::OrdinalIgnoreCase) -or $Path.StartsWith($Root + '\', [StringComparison]::OrdinalIgnoreCase)
}
function No-Reparse([string]$Path) {
    $current = [IO.Path]::GetFullPath($Path)
    while ($current) {
        if ([IO.File]::Exists($current) -or [IO.Directory]::Exists($current)) {
            $item = Get-Item -LiteralPath $current -Force
            if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { throw "PATH-REPARSE: $current" }
        }
        $parent = [IO.Path]::GetDirectoryName($current.TrimEnd('\'))
        if (-not $parent -or $parent -eq $current) { break }
        $current = $parent
    }
}
if (-not (Under $stage $base)) { throw 'STAGE-OUTSIDE-PRIVATE-BASE' }
if (-not $jar.Equals($installedJar, [StringComparison]::OrdinalIgnoreCase) -and -not (Under $jar $base)) { throw 'JAR-OUTSIDE-ALLOWED-ROOTS' }
No-Reparse $stage
No-Reparse $jar
if (-not [IO.File]::Exists($jar)) { throw "JAR-MISSING: $jar" }
$prepare = Join-Path $stage 'prepare'
foreach ($path in @($prepare, (Join-Path $stage 'source'), (Join-Path $stage 'pack'), (Join-Path $stage 'import-receipt.json'), (Join-Path $stage 'atlas-pages.tsv'))) {
    if (Test-Path -LiteralPath $path) { throw "STAGE-ALREADY-EXISTS: $path" }
}
$names = @('powers/powers.atlas', 'cards/cards.atlas')
$archiveStream = [IO.File]::Open($jar, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
$archive = $null
try {
    $archive = [IO.Compression.ZipArchive]::new($archiveStream, [IO.Compression.ZipArchiveMode]::Read, $true)
    $entries = [Collections.Generic.List[object]]::new()
    foreach ($name in $names) {
        $matches = 0
        foreach ($candidate in $archive.Entries) { if ($candidate.FullName.Equals($name, [StringComparison]::OrdinalIgnoreCase)) { $matches++ } }
        $entry = $archive.GetEntry($name)
        if ($matches -ne 1 -or $null -eq $entry -or -not $entry.FullName.Equals($name, [StringComparison]::Ordinal)) { throw "ENTRY-MISSING-OR-AMBIGUOUS: $name" }
        if ($entry.Length -le 0 -or $entry.Length -gt 512KB -or $entry.CompressedLength -le 0 -or $entry.CompressedLength -gt 512KB) { throw "ENTRY-SIZE-DENY: $name" }
        $entries.Add($entry)
    }
    $rows = [Collections.Generic.List[object]]::new()
    foreach ($entry in $entries) {
        $destination = Join-Path (Join-Path $prepare 'source') ($entry.FullName.Replace('/', '\'))
        No-Reparse $destination
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))
        No-Reparse $destination
        $inputStream = $entry.Open()
        $outputStream = $null
        $hash = [Security.Cryptography.SHA256]::Create()
        $count = 0L
        try {
            $outputStream = [IO.File]::Open($destination, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
            $buffer = [byte[]]::new(32768)
            while (($n = $inputStream.Read($buffer, 0, $buffer.Length)) -gt 0) {
                $count += $n
                if ($count -gt $entry.Length) { throw "ENTRY-LENGTH-OVERFLOW: $($entry.FullName)" }
                $outputStream.Write($buffer, 0, $n)
                [void]$hash.TransformBlock($buffer, 0, $n, $buffer, 0)
            }
            [void]$hash.TransformFinalBlock([byte[]]::new(0), 0, 0)
            if ($count -ne $entry.Length) { throw "ENTRY-LENGTH-MISMATCH: $($entry.FullName)" }
            $rows.Add([pscustomobject]@{ Entry=$entry.FullName; Bytes=$count; CompressedBytes=$entry.CompressedLength; Sha256=([BitConverter]::ToString($hash.Hash)).Replace('-', '').ToLowerInvariant() })
        } finally {
            if ($null -ne $outputStream) { $outputStream.Dispose() }
            $inputStream.Dispose()
            $hash.Dispose()
        }
    }
    $receipt = [ordered]@{ Schema='Spire1Events.AtlasPrepare.v2'; JarPath=$jar; PreparerSha256=(Get-FileHash -LiteralPath $PSCommandPath -Algorithm SHA256).Hash.ToLowerInvariant(); Rows=@($rows.ToArray()) }
    $receiptPath = Join-Path $prepare 'prepare-receipt.json'
    $file = [IO.File]::Open($receiptPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try { $bytes = [Text.UTF8Encoding]::new($false).GetBytes(($receipt | ConvertTo-Json -Depth 6)); $file.Write($bytes, 0, $bytes.Length) } finally { $file.Dispose() }
    Write-Host "PREPARE-OK atlases=$($rows.Count) receipt=$receiptPath"
} finally {
    if ($null -ne $archive) { $archive.Dispose() }
    $archiveStream.Dispose()
}
