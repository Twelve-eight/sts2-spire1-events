[CmdletBinding()]
param(
    [string]$JarPath = 'G:\steam\steamapps\common\SlayTheSpire\desktop-1.0.jar',
    [string]$StageRoot = 'G:\tmp\sts2-113-20261113\events-split\private-art'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -AssemblyName System.Drawing

# Only named ZIP members are opened. The central directory is inspected for ambiguous names.
# Extraction uses a 32 KiB buffer, one member at a time; no whole-JAR hash or bulk scan.
$privateBase = [IO.Path]::GetFullPath('G:\tmp\sts2-113-20261113\events-split\private-art').TrimEnd('\')
$installedJar = [IO.Path]::GetFullPath('G:\steam\steamapps\common\SlayTheSpire\desktop-1.0.jar')
$stage = [IO.Path]::GetFullPath($StageRoot).TrimEnd('\')
$jar = [IO.Path]::GetFullPath($JarPath)
$manifestPath = Join-Path $PSScriptRoot 'import-event-art.manifest.json'
$sourceRoot = Join-Path $stage 'source'
$packRoot = Join-Path $stage 'pack\Spire1Events'
$receiptPath = Join-Path $stage 'import-receipt.json'
$pageListPath = Join-Path $stage 'atlas-pages.tsv'
$maxTextBytes = 512KB
$maxMemberBytes = 32MB
$maxTotalBytes = 96MB
$maxTotalCompressedBytes = 96MB
$maxPixels = 16777216

function Test-Under([string]$Path, [string]$Root) {
    $p = [IO.Path]::GetFullPath($Path).TrimEnd('\')
    $r = [IO.Path]::GetFullPath($Root).TrimEnd('\')
    return $p.Equals($r, [StringComparison]::OrdinalIgnoreCase) -or
        $p.StartsWith($r + '\', [StringComparison]::OrdinalIgnoreCase)
}

function Assert-NoReparse([string]$Path) {
    $current = [IO.Path]::GetFullPath($Path)
    while ($current) {
        if ([IO.File]::Exists($current) -or [IO.Directory]::Exists($current)) {
            $item = Get-Item -LiteralPath $current -Force
            if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) {
                throw "PATH-REPARSE: $current"
            }
        }
        $parent = [IO.Path]::GetDirectoryName($current.TrimEnd('\'))
        if (-not $parent -or $parent -eq $current) { break }
        $current = $parent
    }
}

function Assert-RelativeName([string]$Name) {
    if ($Name -cnotmatch '^[A-Za-z0-9_.-]+(/[A-Za-z0-9_.-]+)*$') {
        throw "UNSAFE-ENTRY: $Name"
    }
    foreach ($segment in $Name.Split('/')) {
        if ($segment -eq '.' -or $segment -eq '..') { throw "UNSAFE-ENTRY: $Name" }
    }
}

function New-Parent([string]$Path) {
    Assert-NoReparse $Path
    $parent = [IO.Path]::GetDirectoryName($Path)
    [void][IO.Directory]::CreateDirectory($parent)
    Assert-NoReparse $Path
}

function Get-NamedEntry([IO.Compression.ZipArchive]$Archive, [string]$Name, [bool]$IsText) {
    Assert-RelativeName $Name
    $count = 0
    foreach ($candidate in $Archive.Entries) {
        if ($candidate.FullName.Equals($Name, [StringComparison]::OrdinalIgnoreCase)) { $count++ }
    }
    $entry = $Archive.GetEntry($Name)
    if ($count -ne 1 -or $null -eq $entry -or -not $entry.FullName.Equals($Name, [StringComparison]::Ordinal)) {
        throw "ENTRY-MISSING-OR-AMBIGUOUS: $Name (case-insensitive matches=$count)"
    }
    $cap = if ($IsText) { $maxTextBytes } else { $maxMemberBytes }
    if ($entry.Length -le 0 -or $entry.Length -gt $cap -or $entry.CompressedLength -le 0 -or $entry.CompressedLength -gt $cap) {
        throw "ENTRY-SIZE-DENY: $Name bytes=$($entry.Length) compressed=$($entry.CompressedLength) cap=$cap"
    }
    return $entry
}

function Read-PageList([string]$Path) {
    if (-not [IO.File]::Exists($Path) -or (Get-Item -LiteralPath $Path).Length -gt 32768) { throw 'CANONICAL-PAGE-LIST-MISSING-OR-TOO-LARGE' }
    $pages = @{
        power = [Collections.Generic.List[string]]::new()
        card = [Collections.Generic.List[string]]::new()
    }
    $prefixes = @{ power='powers/'; card='cards/' }
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($line in [IO.File]::ReadAllLines($Path, [Text.UTF8Encoding]::new($false, $true))) {
        $parts = $line.Split("`t")
        if ($parts.Count -ne 2 -or $parts[0] -cnotin @('power','card')) { throw 'CANONICAL-PAGE-LIST-INVALID' }
        $prefix = $prefixes[$parts[0]]
        if (-not $parts[1].StartsWith($prefix, [StringComparison]::Ordinal)) { throw 'CANONICAL-PAGE-PREFIX-DENY' }
        Assert-RelativeName $parts[1]
        $relativePage = $parts[1].Substring($prefix.Length)
        Assert-RelativeName $relativePage
        if ($relativePage -notmatch '\.(png|jpe?g)$' -or -not $seen.Add($parts[1])) { throw 'CANONICAL-PAGE-TYPE-OR-DUPLICATE' }
        $pages[$parts[0]].Add($relativePage)
        if ($pages[$parts[0]].Count -gt 32) { throw 'CANONICAL-PAGE-COUNT-DENY' }
    }
    if ($pages.power.Count -eq 0 -or $pages.card.Count -eq 0) { throw 'CANONICAL-PAGE-LIST-EMPTY' }
    return $pages
}

function Copy-Entry([IO.Compression.ZipArchiveEntry]$Entry, [string]$Path) {
    New-Parent $Path
    $memberStream = $Entry.Open()
    $output = $null
    $hash = [Security.Cryptography.SHA256]::Create()
    $count = 0L
    try {
        $output = [IO.File]::Open($Path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        $buffer = [byte[]]::new(32768)
        while (($n = $memberStream.Read($buffer, 0, $buffer.Length)) -gt 0) {
            $count += $n
            if ($count -gt $Entry.Length) { throw "ENTRY-LENGTH-OVERFLOW: $($Entry.FullName)" }
            $output.Write($buffer, 0, $n)
            [void]$hash.TransformBlock($buffer, 0, $n, $buffer, 0)
        }
        [void]$hash.TransformFinalBlock([byte[]]::new(0), 0, 0)
        if ($count -ne $Entry.Length) { throw "ENTRY-LENGTH-MISMATCH: $($Entry.FullName)" }
        return [pscustomobject]@{ Bytes = $count; Sha256 = ([BitConverter]::ToString($hash.Hash)).Replace('-', '').ToLowerInvariant() }
    } finally {
        if ($null -ne $output) { $output.Dispose() }
        $memberStream.Dispose()
        $hash.Dispose()
    }
}

function Get-ImageInfo([string]$Path, [string]$ExpectedFormat) {
    $image = [Drawing.Image]::FromFile($Path)
    try {
        $expected = if ($ExpectedFormat -eq 'jpeg') { [Drawing.Imaging.ImageFormat]::Jpeg.Guid } else { [Drawing.Imaging.ImageFormat]::Png.Guid }
        if ($image.RawFormat.Guid -ne $expected) { throw "IMAGE-FORMAT-MISMATCH: $Path" }
        if ($image.Width -le 0 -or $image.Height -le 0 -or $image.Width -gt 8192 -or $image.Height -gt 8192 -or ([long]$image.Width * $image.Height) -gt $maxPixels) {
            throw "IMAGE-DIMENSIONS-DENY: $Path ($($image.Width)x$($image.Height))"
        }
        return [pscustomobject]@{ Width = $image.Width; Height = $image.Height }
    } finally { $image.Dispose() }
}

function Get-FileIdentity([string]$Path) {
    $item = Get-Item -LiteralPath $Path
    return [pscustomobject]@{ Bytes = [long]$item.Length; Sha256 = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant() }
}

if (-not (Test-Under $stage $privateBase)) { throw "STAGE-OUTSIDE-PRIVATE-BASE: $stage" }
if (-not $jar.Equals($installedJar, [StringComparison]::OrdinalIgnoreCase) -and -not (Test-Under $jar $privateBase)) {
    throw "JAR-OUTSIDE-ALLOWED-ROOTS: $jar"
}
Assert-NoReparse $stage
Assert-NoReparse $jar
foreach ($path in @($sourceRoot, (Join-Path $stage 'pack'), $receiptPath, $pageListPath)) {
    if (Test-Path -LiteralPath $path) { throw "STAGE-ALREADY-EXISTS: $path" }
}
if (-not [IO.File]::Exists($jar)) { throw "JAR-MISSING: $jar" }
if (-not [IO.File]::Exists($manifestPath)) { throw "MANIFEST-MISSING: $manifestPath" }
$prepareRoot = Join-Path $stage 'prepare'
$preparedList = Join-Path $prepareRoot 'atlas-pages.tsv'
$prepareReceiptPath = Join-Path $prepareRoot 'prepare-receipt.json'
Assert-NoReparse $preparedList
if (-not [IO.File]::Exists($prepareReceiptPath)) { throw 'PREPARE-RECEIPT-MISSING' }
$prepareReceipt = Get-Content -LiteralPath $prepareReceiptPath -Raw | ConvertFrom-Json
if ($prepareReceipt.Schema -cne 'Spire1Events.AtlasPrepare.v2' -or @($prepareReceipt.Rows).Count -ne 2) { throw 'PREPARE-RECEIPT-DENY' }
$preparedPages = Read-PageList $preparedList
$powerPages = @($preparedPages.power.ToArray())
$cardPages = @($preparedPages.card.ToArray())
$manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
if ($manifest.schema -cne 'Spire1Events.ArtImport.v2' -or @($manifest.assets).Count -ne 13) { throw 'MANIFEST-SCHEMA-OR-COUNT-DENY' }
if ($manifest.powerAtlas -cne 'powers/powers.atlas' -or $manifest.cardAtlas -cne 'cards/cards.atlas') { throw 'ATLAS-MANIFEST-DENY' }
$expectedAssets = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($key in @(
    'event:Addict|images/events/addict.jpg|images/events/addict.png|jpeg-to-png',
    'event:BackToBasics|images/events/backToBasics.jpg|images/events/backToBasics.png|jpeg-to-png',
    'event:DrugDealer|images/events/drugDealer.jpg|images/events/drugDealer.png|jpeg-to-png',
    'event:FountainOfCurseRemoval|images/events/fountain.jpg|images/events/fountain.png|jpeg-to-png',
    'event:NoteForYourself|images/events/selfNote.jpg|images/events/selfNote.png|jpeg-to-png',
    'event:FaceTrader|images/events/facelessTrader.jpg|images/events/facelessTrader.png|jpeg-to-png',
    'card:JAX:inspect|images/1024Portraits/colorless/skill/jax.png|images/card_portraits/jax.png|copy',
    'relic:MutagenicStrength:icon|images/relics/mutagen.png|images/relics/mutagen.png|copy',
    'relic:MutagenicStrength:outline|images/relics/outline/mutagen.png|images/relics/outline/mutagen.png|copy',
    'relic:MutagenicStrength:large|images/largeRelics/mutagen.png|images/largeRelics/mutagen.png|copy',
    'sound:EVENT_ANCIENT|audio/sound/STS_SFX_AncientWriting_v1.ogg|audio/sound/STS_SFX_AncientWriting_v1.ogg|copy-audio',
    'sound:EVENT_FOUNTAIN|audio/sound/STS_SFX_CursedTome_v1.ogg|audio/sound/STS_SFX_CursedTome_v1.ogg|copy-audio',
    'sound:SHRINE|audio/music/STS_Shrine_NewMix_v1.ogg|audio/music/STS_Shrine_NewMix_v1.ogg|copy-audio'
)) { if (-not $expectedAssets.Add($key)) { throw 'INTERNAL-MANIFEST-WHITELIST-DUPLICATE' } }
foreach ($item in @($manifest.assets)) {
    $key = '{0}|{1}|{2}|{3}' -f $item.role, $item.entry, $item.pack, $item.conversion
    if (-not $expectedAssets.Remove($key)) { throw "MANIFEST-ASSET-DENY: $key" }
}
if ($expectedAssets.Count -ne 0) { throw 'MANIFEST-ASSET-MISSING' }

$stream = [IO.File]::Open($jar, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
$archive = $null
try {
    $archive = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Read, $true)
    $powerAtlas = Get-NamedEntry $archive $manifest.powerAtlas $true
    $preparedRows = @($prepareReceipt.Rows | Where-Object { $_.Entry -ceq $manifest.powerAtlas })
    $cardAtlas = Get-NamedEntry $archive $manifest.cardAtlas $true
    $preparedRows += @($prepareReceipt.Rows | Where-Object { $_.Entry -ceq $manifest.cardAtlas })
    if ($preparedRows.Count -ne 2) { throw 'PREPARE-ATLAS-ROWS-MISMATCH' }
    foreach ($atlasEntry in @($powerAtlas, $cardAtlas)) {
        $matched = @($preparedRows | Where-Object { $_.Entry -ceq $atlasEntry.FullName })
        if ($matched.Count -ne 1 -or [long]$matched[0].Bytes -ne $atlasEntry.Length) { throw 'PREPARE-ATLAS-ROW-MISMATCH' }
        $preparedSource = Join-Path (Join-Path $prepareRoot 'source') ($atlasEntry.FullName.Replace('/', '\'))
        Assert-NoReparse $preparedSource
        $memberStream = $atlasEntry.Open()
        try { $memberSha = (Get-FileHash -InputStream $memberStream -Algorithm SHA256).Hash.ToLowerInvariant() } finally { $memberStream.Dispose() }
        if ($memberSha -cne $matched[0].Sha256 -or $memberSha -cne (Get-FileHash -LiteralPath $preparedSource -Algorithm SHA256).Hash.ToLowerInvariant()) { throw "PREPARE-ATLAS-SHA-MISMATCH: $($atlasEntry.FullName)" }
    }
    $items = [Collections.Generic.List[object]]::new()
    $seenEntries = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $seenPack = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($item in @($manifest.assets)) {
        Assert-RelativeName ([string]$item.entry)
        Assert-RelativeName ([string]$item.pack)
        if ($item.conversion -cnotin @('jpeg-to-png', 'copy', 'copy-audio')) { throw "CONVERSION-DENY: $($item.conversion)" }
        if (-not $seenEntries.Add([string]$item.entry) -or -not $seenPack.Add([string]$item.pack)) { throw 'MANIFEST-DUPLICATE' }
        $entry = Get-NamedEntry $archive ([string]$item.entry) $false
        $items.Add([pscustomobject]@{ Role = [string]$item.role; Entry = $entry; Pack = [string]$item.pack; Conversion = [string]$item.conversion; Image = ($item.conversion -cne 'copy-audio') })
    }
    $name = [string]$manifest.powerAtlas
    if (-not $seenEntries.Add($name)) { throw "POWER-DUPLICATE: $name" }
    $items.Add([pscustomobject]@{ Role = 'power:atlas'; Entry = $powerAtlas; Pack = $null; Conversion = 'source-only'; Image = $false })
    foreach ($page in $powerPages) {
        $name = 'powers/' + $page
        if (-not $seenEntries.Add($name)) { throw "POWER-PAGE-DUPLICATE: $name" }
        $entry = Get-NamedEntry $archive $name $false
        $items.Add([pscustomobject]@{ Role = 'power:page'; Entry = $entry; Pack = $null; Conversion = 'source-only'; Image = $true })
    }
    $name = [string]$manifest.cardAtlas
    if (-not $seenEntries.Add($name)) { throw "CARD-DUPLICATE: $name" }
    $items.Add([pscustomobject]@{ Role = 'card:atlas'; Entry = $cardAtlas; Pack = $null; Conversion = 'source-only'; Image = $false })
    foreach ($page in $cardPages) {
        $name = 'cards/' + $page
        if (-not $seenEntries.Add($name)) { throw "CARD-PAGE-DUPLICATE: $name" }
        $entry = Get-NamedEntry $archive $name $false
        $items.Add([pscustomobject]@{ Role = 'card:page'; Entry = $entry; Pack = $null; Conversion = 'source-only'; Image = $true })
    }
    $totalBytes = 0L
    $totalCompressedBytes = 0L
    foreach ($item in $items) { $totalBytes += $item.Entry.Length; $totalCompressedBytes += $item.Entry.CompressedLength }
    if ($totalBytes -gt $maxTotalBytes -or $totalCompressedBytes -gt $maxTotalCompressedBytes) { throw "TOTAL-SIZE-DENY: bytes=$totalBytes compressed=$totalCompressedBytes" }

    $rows = [Collections.Generic.List[object]]::new()
    foreach ($item in $items) {
        $sourceRelative = 'source/' + $item.Entry.FullName
        $packedRelative = if ($null -eq $item.Pack) { $null } else { 'pack/Spire1Events/' + $item.Pack }
        $sourcePath = Join-Path $stage ($sourceRelative.Replace('/', '\'))
        $packedPath = if ($null -eq $packedRelative) { $null } else { Join-Path $stage ($packedRelative.Replace('/', '\')) }
        $identity = Copy-Entry $item.Entry $sourcePath
        $sourceImage = $null
        if ($item.Image) {
            $format = if ($item.Entry.FullName -match '\.jpe?g$') { 'jpeg' } else { 'png' }
            $sourceImage = Get-ImageInfo $sourcePath $format
        }
        $packedIdentity = $null
        if ($null -ne $packedPath) {
            New-Parent $packedPath
            if ($item.Conversion -ceq 'jpeg-to-png') {
                $image = [Drawing.Image]::FromFile($sourcePath)
                try { $image.Save($packedPath, [Drawing.Imaging.ImageFormat]::Png) } finally { $image.Dispose() }
            } else {
                [IO.File]::Copy($sourcePath, $packedPath, $false)
            }
            if ($item.Image) {
                $format = if ($packedPath -match '\.jpe?g$') { 'jpeg' } else { 'png' }
                $packedImage = Get-ImageInfo $packedPath $format
                if ($sourceImage.Width -ne $packedImage.Width -or $sourceImage.Height -ne $packedImage.Height) { throw "IMAGE-DIMENSION-MISMATCH: $($item.Entry.FullName)" }
            }
            $packedIdentity = Get-FileIdentity $packedPath
            if ($item.Conversion -cin @('copy', 'copy-audio') -and $identity.Sha256 -cne $packedIdentity.Sha256) { throw "COPY-HASH-MISMATCH: $($item.Entry.FullName)" }
        }
        $rows.Add([pscustomobject]@{
            Role = $item.Role; Entry = $item.Entry.FullName; SourcePath = $sourceRelative; PackPath = $packedRelative;
            Conversion = $item.Conversion; SourceBytes = $identity.Bytes; SourceSha256 = $identity.Sha256;
            PackBytes = if ($null -ne $packedIdentity) { $packedIdentity.Bytes } else { $null };
            PackSha256 = if ($null -ne $packedIdentity) { $packedIdentity.Sha256 } else { $null };
            Width = if ($null -ne $sourceImage) { $sourceImage.Width } else { $null };
            Height = if ($null -ne $sourceImage) { $sourceImage.Height } else { $null }
        })
    }
    New-Parent $pageListPath
    [IO.File]::Copy($preparedList, $pageListPath, $false)
    if ((Get-FileHash -LiteralPath $preparedList -Algorithm SHA256).Hash -cne (Get-FileHash -LiteralPath $pageListPath -Algorithm SHA256).Hash) { throw 'CANONICAL-PAGE-LIST-COPY-MISMATCH' }
    $jarInfo = Get-Item -LiteralPath $jar
    $receipt = [pscustomobject]@{
        Schema = 'Spire1Events.ArtImportReceipt.v2'; JarPath = $jar; JarBytes = [long]$jarInfo.Length;
        JarLastWriteTimeUtc = $jarInfo.LastWriteTimeUtc.ToString('o'); JarSha256 = $null;
        JarHashNote = 'Whole JAR intentionally not read; each selected member has SHA256.';
        ImporterSha256 = (Get-FileHash -LiteralPath $PSCommandPath -Algorithm SHA256).Hash.ToLowerInvariant();
        ManifestSha256 = (Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256).Hash.ToLowerInvariant();
        AtlasPageListSha256 = (Get-FileHash -LiteralPath $pageListPath -Algorithm SHA256).Hash.ToLowerInvariant();
        PowerPages = @($powerPages); CardPages = @($cardPages);
        TotalBytes = $totalBytes; TotalCompressedBytes = $totalCompressedBytes;
        AtlasValidation = 'PENDING_CANONICAL_LIBGDX'; Rows = @($rows.ToArray())
    }
    New-Parent $receiptPath
    $json = $receipt | ConvertTo-Json -Depth 8
    [IO.File]::WriteAllText($receiptPath, $json, [Text.UTF8Encoding]::new($false))
    Write-Host "IMPORT selected=$($rows.Count) powerPages=$($powerPages.Count) cardPages=$($cardPages.Count) receipt=$receiptPath"
} finally {
    if ($null -ne $archive) { $archive.Dispose() }
    $stream.Dispose()
}
