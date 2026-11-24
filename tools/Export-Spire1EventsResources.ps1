[CmdletBinding()]
param(
    [string]$EngineExe,
    [string]$WorkRoot,
    [string]$CanonicalRoot = (Join-Path (Split-Path -Parent $PSScriptRoot) 'mod'),
    [string]$Preset = 'BasicExport',
    [int]$EngineTimeoutSeconds = 180,
    [string]$SteamGuard = (Join-Path (Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $PSScriptRoot))) '.tooling\sts2-steam-guard.ps1'),
    [string]$VerifyPckOnly
)

# Isolated pack-only entry for the six ordinary Spire1Events resources.
#
# Main runs this file; it never builds C#, publishes, deploys or starts the game.
# Normal mode requires a fresh G: WorkRoot and the verified Godot 4.5.1 Mono console
# editor. It copies an exact allowlist from the canonical Godot project into
# WorkRoot\project, prunes every Heart/scene/audio/fragment/C#/.godot item by rule,
# runs exactly one --import and exactly one --export-pack BasicExport, then reads the
# resulting PCK directory (native format 2 or 3, unencrypted) with the same reader used
# for controls. The canonical project itself is never opened by the engine: the retained
# Heart scene may reference removed code, so its diagnostics are expected and are not
# part of this entry's result.
#
# Engine stdout/stderr are drained concurrently with bounded BaseStream.ReadAsync and
# written raw (no re-encoding) to per-stream logs, capped at 256 KiB per stream. Timeout
# or overflow terminates the started PID tree. Before each engine call the workspace
# Steam guard runs as an independent child process; only its exit code decides.
#
# VerifyPckOnly mode runs only the PCK directory reader. It exits 0 when no forbidden
# entries are present and exits 1 when forbidden entries are found; Main uses it as
# the known-positive control on a deliberately Heart-inclusive PCK (the control pack
# and any heart-sentinel.json live only under an isolated control WorkRoot and are
# never published).

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Initialize-Spire1BoundedProcess {
    if ($null -ne ('Spire1EventsBoundedProcess' -as [type])) { return }
    Add-Type -TypeDefinition @'
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

public sealed class Spire1EventsBoundedProcessResult {
    public int ExitCode;
    public bool TimedOut;
    public bool Overflow;
    public long StdoutBytes;
    public long StderrBytes;
}

public static class Spire1EventsBoundedProcess {
    public static Spire1EventsBoundedProcessResult Run(
        string fileName, string arguments, string workingDirectory,
        string stdoutPath, string stderrPath, int deadlineMilliseconds, int capBytes) {
        var result = new Spire1EventsBoundedProcessResult();
        var startInfo = new ProcessStartInfo(fileName, arguments) {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        using (var process = new Process()) {
            process.StartInfo = startInfo;
            if (!process.Start()) throw new InvalidOperationException("PROCESS-START-FAILED");
            int[] killed = new int[1];
            Action kill = () => {
                if (Interlocked.Exchange(ref killed[0], 1) != 0) return;
                try {
                    var killerInfo = new ProcessStartInfo(
                        Path.Combine(Environment.SystemDirectory, "taskkill.exe"),
                        "/PID " + process.Id + " /T /F");
                    killerInfo.UseShellExecute = false;
                    killerInfo.CreateNoWindow = true;
                    killerInfo.RedirectStandardOutput = true;
                    killerInfo.RedirectStandardError = true;
                    using (var killer = Process.Start(killerInfo)) {
                        if (killer != null) killer.WaitForExit(10000);
                    }
                } catch { }
                try { process.Kill(); } catch { }
            };
            using (var stdout = new FileStream(stdoutPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
            using (var stderr = new FileStream(stderrPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read)) {
                Task outTask = Pump(process.StandardOutput.BaseStream, stdout, capBytes, delegate { result.Overflow = true; kill(); });
                Task errTask = Pump(process.StandardError.BaseStream, stderr, capBytes, delegate { result.Overflow = true; kill(); });
                if (!process.WaitForExit(deadlineMilliseconds)) {
                    result.TimedOut = true;
                    kill();
                    process.WaitForExit(10000);
                }
                try { Task.WaitAll(new Task[] { outTask, errTask }, 10000); } catch { }
                try { result.ExitCode = process.ExitCode; } catch { result.ExitCode = -1; }
                stdout.Flush();
                stderr.Flush();
                result.StdoutBytes = stdout.Length;
                result.StderrBytes = stderr.Length;
            }
        }
        return result;
    }

    private static async Task Pump(Stream input, FileStream output, int capBytes, Action overflow) {
        byte[] buffer = new byte[32768];
        long written = 0;
        while (true) {
            int read = 0;
            try { read = await input.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false); }
            catch { return; }
            if (read <= 0) return;
            int take = (int)Math.Min((long)read, (long)capBytes - written);
            if (take > 0) {
                await output.WriteAsync(buffer, 0, take).ConfigureAwait(false);
                written += take;
            }
            if (take < read) { overflow(); return; }
        }
    }
}
'@
}

$script:MaxStreamBytes = 262144
$script:MaxPckBytes = 256MB
$script:ForbiddenPatterns = @(
    'images/npcs/heart/',
    'skeleton.png',
    'skeleton.json',
    'skeleton.atlas',
    'skeleton.spjson',
    'skeleton.spatlas',
    'heart_skel_data.tres',
    'sls_sfx_heartbeat_simple_v1.ogg',
    'spire1-spire_heart.tscn',
    'events-heart.json'
)

function Fail([string]$Message) { throw $Message }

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
            if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0) { Fail "PATH-REPARSE: $current" }
        }
        $parent = [IO.Path]::GetDirectoryName($current.TrimEnd('\'))
        if (-not $parent -or $parent -eq $current) { break }
        $current = $parent
    }
}

function New-Parent([string]$Path) {
    Assert-NoReparse $Path
    $parent = [IO.Path]::GetDirectoryName($Path)
    [void][IO.Directory]::CreateDirectory($parent)
    Assert-NoReparse $Path
}

function Write-NewText([string]$Path, [string]$Text) {
    New-Parent $Path
    $stream = [IO.File]::Open($Path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
    try { $bytes = [Text.UTF8Encoding]::new($false).GetBytes($Text); $stream.Write($bytes, 0, $bytes.Length) } finally { $stream.Dispose() }
}

function Copy-NewFile([string]$Source, [string]$Destination) {
    New-Parent $Destination
    $input = [IO.File]::Open($Source, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    $output = $null
    $hash = [Security.Cryptography.SHA256]::Create()
    $count = 0L
    try {
        if ($input.Length -le 0) { Fail "SOURCE-EMPTY: $Source" }
        $output = [IO.File]::Open($Destination, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        $buffer = [byte[]]::new(32768)
        while (($n = $input.Read($buffer, 0, $buffer.Length)) -gt 0) {
            $count += $n
            $output.Write($buffer, 0, $n)
            [void]$hash.TransformBlock($buffer, 0, $n, $buffer, 0)
        }
        [void]$hash.TransformFinalBlock([byte[]]::new(0), 0, 0)
        if ($count -ne $input.Length) { Fail "COPY-LENGTH-MISMATCH: $Source" }
        return [pscustomobject]@{ Bytes = $count; Sha256 = ([BitConverter]::ToString($hash.Hash)).Replace('-', '').ToLowerInvariant() }
    } finally {
        if ($null -ne $output) { $output.Dispose() }
        $input.Dispose()
        $hash.Dispose()
    }
}

function Get-FileIdentity([string]$Path) {
    $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    $hash = [Security.Cryptography.SHA256]::Create()
    $count = 0L
    try {
        $buffer = [byte[]]::new(32768)
        while (($n = $stream.Read($buffer, 0, $buffer.Length)) -gt 0) {
            $count += $n
            [void]$hash.TransformBlock($buffer, 0, $n, $buffer, 0)
        }
        [void]$hash.TransformFinalBlock([byte[]]::new(0), 0, 0)
        return [pscustomobject]@{ Bytes = $count; Sha256 = ([BitConverter]::ToString($hash.Hash)).Replace('-', '').ToLowerInvariant() }
    } finally { $stream.Dispose(); $hash.Dispose() }
}

function Get-RelativeSlash([string]$Root, [string]$Path) {
    $r = [IO.Path]::GetFullPath($Root).TrimEnd('\') + '\'
    $p = [IO.Path]::GetFullPath($Path)
    if (-not $p.StartsWith($r, [StringComparison]::OrdinalIgnoreCase)) { Fail "PATH-OUTSIDE-ROOT: $p" }
    return $p.Substring($r.Length).Replace('\', '/')
}

function Get-TextTail([string]$Path, [int]$MaxBytes = 262144) {
    if (-not [IO.File]::Exists($Path)) { return '' }
    $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
    try {
        $take = [int][Math]::Min([long]$MaxBytes, $stream.Length)
        if ($take -le 0) { return '' }
        [void]$stream.Seek($stream.Length - $take, [IO.SeekOrigin]::Begin)
        $buffer = [byte[]]::new($take)
        $read = $stream.Read($buffer, 0, $take)
        return [Text.Encoding]::UTF8.GetString($buffer, 0, $read)
    } finally { $stream.Dispose() }
}

function Get-GFreeSpaceInfo([string]$Phase) {
    $free = [long]([IO.DriveInfo]::new('G')).AvailableFreeSpace
    if ($free -lt 10GB) { Fail "G-FREE-SPACE-DENY($Phase): $free" }
    $band = if ($free -lt 20GB) { 'SMALL-OUTPUT-ONLY' } else { 'NORMAL' }
    return [pscustomobject]@{ Bytes = $free; Band = $band }
}

function Test-ForbiddenPckPath([string]$Path) {
    $lower = $Path.Replace('\', '/').ToLowerInvariant()
    foreach ($pattern in $script:ForbiddenPatterns) {
        if ($lower.Contains($pattern)) { return $pattern }
    }
    if ($lower -match '(^|/)heart[-_.]') { return 'heart[-_.] sentinel token' }
    return $null
}

function Test-SourceOrBinaryPckPath([string]$Path) {
    return $Path.ToLowerInvariant() -match '\.(cs|csproj|dll|pdb|exe|sln)$'
}

function Read-PckEntries([string]$Path) {
    $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    $reader = [IO.BinaryReader]::new($stream, [Text.Encoding]::UTF8, $true)
    try {
        if ($stream.Length -lt 40) { Fail 'PCK-TOO-SMALL' }
        $magic = $reader.ReadUInt32()
        if ($magic -ne 0x43504447) { Fail ('PCK-MAGIC-DENY: 0x{0:X8}' -f $magic) }
        $format = $reader.ReadUInt32()
        if ($format -ne 2 -and $format -ne 3) { Fail "PCK-FORMAT-DENY: $format" }
        $major = $reader.ReadUInt32(); $minor = $reader.ReadUInt32(); $patch = $reader.ReadUInt32()
        $flags = $reader.ReadUInt32()
        if (($flags -band 0x1) -ne 0) { Fail ('PCK-DIR-ENCRYPTED-DENY: flags=0x{0:X8}' -f $flags) }
        $fileBase = [long]$reader.ReadUInt64()
        # Standalone PCK: the magic is at offset 0, so pck_start_pos is 0.
        # V3 reads dir_offset right after file_base and seeks; V2 skips the 16 reserved dwords.
        if ($format -eq 3) {
            $dirOffset = [long]$reader.ReadUInt64()
            if ($dirOffset -lt 40 -or $dirOffset -gt ($stream.Length - 4)) { Fail "PCK-DIR-OFFSET-DENY: $dirOffset" }
            [void]$stream.Seek($dirOffset, [IO.SeekOrigin]::Begin)
        } else {
            [void]$stream.Seek(64, [IO.SeekOrigin]::Current)
            if ($stream.Position -gt ($stream.Length - 4)) { Fail 'PCK-V2-RESERVED-TRUNCATED' }
        }
        $count = $reader.ReadUInt32()
        if ($count -le 0 -or $count -gt 500000) { Fail "PCK-COUNT-DENY: $count" }
        $entries = [Collections.Generic.List[string]]::new()
        $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        $utf8 = [Text.UTF8Encoding]::new($false, $true)
        for ($i = 0; $i -lt $count; $i++) {
            if ($stream.Position -ge $stream.Length) { Fail "PCK-TRUNCATED: entry $i" }
            $pathLength = $reader.ReadUInt32()
            if ($pathLength -le 0 -or $pathLength -gt 4096) { Fail "PCK-PATH-LENGTH-DENY: $pathLength" }
            $pathBytes = $reader.ReadBytes([int]$pathLength)
            if ($pathBytes.Length -ne $pathLength) { Fail "PCK-TRUNCATED: entry $i path" }
            # The producer aligns the stored string to 4 bytes and includes that NUL pad in
            # pathLength; the engine consumer reads pathLength bytes and trims at the NUL.
            $path = $utf8.GetString($pathBytes).TrimEnd([char[]]@([char]0)).Replace('\', '/')
            if ($path.Length -le 0) { Fail "PCK-EMPTY-PATH: entry $i" }
            if ($path.IndexOf([char]0) -ge 0) { Fail "PCK-PATH-NUL: entry $i" }
            $offset = [long]$reader.ReadUInt64()
            $size = [long]$reader.ReadUInt64()
            $md5 = $reader.ReadBytes(16)
            if ($md5.Length -ne 16) { Fail "PCK-TRUNCATED: entry $i md5" }
            $entryFlags = $reader.ReadUInt32()
            if (($entryFlags -band 0x2) -ne 0) { continue } # PACK_FILE_REMOVAL: path removal, not content.
            if (($entryFlags -band 0x1) -ne 0) { Fail "PCK-FILE-ENCRYPTED-DENY: $path" }
            $absolute = $fileBase + $offset
            if ($absolute -lt 0 -or $size -lt 0 -or $absolute -gt $stream.Length -or $size -gt ($stream.Length - $absolute)) {
                Fail "PCK-ENTRY-BOUNDS-DENY: $path"
            }
            if (-not $path.StartsWith('res://')) { $path = 'res://' + $path.TrimStart('/') }
            if (-not $seen.Add($path)) { Fail "PCK-DUPLICATE-PATH: $path" }
            $entries.Add($path)
        }
        return [pscustomobject]@{
            Format = $format; Engine = "$major.$minor.$patch"; Flags = $flags; FileBase = $fileBase;
            Count = $entries.Count; Entries = $entries.ToArray()
        }
    } finally {
        $reader.Dispose()
        $stream.Dispose()
    }
}

function Invoke-VerifyPckOnly([string]$Path) {
    $pck = [IO.Path]::GetFullPath($Path)
    if (-not [IO.File]::Exists($pck)) { Fail "PCK-MISSING: $pck" }
    Assert-NoReparse $pck
    $directory = Read-PckEntries $pck
    $forbidden = [Collections.Generic.List[string]]::new()
    $sourceOrBinary = [Collections.Generic.List[string]]::new()
    foreach ($entry in $directory.Entries) {
        $match = Test-ForbiddenPckPath $entry
        if ($null -ne $match) { $forbidden.Add("$match`t$entry") }
        if (Test-SourceOrBinaryPckPath $entry) { $sourceOrBinary.Add($entry) }
    }
    Write-Host ("VERIFY-PCK entries={0} forbidden={1} sourceOrBinary={2} format={3} engine={4} flags=0x{5:X8}" -f $directory.Count, $forbidden.Count, $sourceOrBinary.Count, $directory.Format, $directory.Engine, $directory.Flags)
    foreach ($line in @($forbidden | Select-Object -First 40)) { Write-Host "FORBIDDEN $line" }
    foreach ($line in @($sourceOrBinary | Select-Object -First 40)) { Write-Host "SOURCE-OR-BINARY $line" }
    if ($forbidden.Count -gt 0 -or $sourceOrBinary.Count -gt 0) {
        Write-Host 'VERIFY-KNOWN-POSITIVE-DETECTED'
        exit 1
    }
    Write-Host 'VERIFY-OK'
    exit 0
}

if (-not [string]::IsNullOrWhiteSpace($VerifyPckOnly)) {
    try {
        Invoke-VerifyPckOnly $VerifyPckOnly
    } catch {
        Write-Host ('VERIFY-FAILED: ' + $_.Exception.Message)
        exit 2
    }
}

if ([string]::IsNullOrWhiteSpace($EngineExe)) { Fail 'ENGINE-EXE-REQUIRED' }
if ([string]::IsNullOrWhiteSpace($WorkRoot)) { Fail 'WORKROOT-REQUIRED' }

$engine = [IO.Path]::GetFullPath($EngineExe)
$work = [IO.Path]::GetFullPath($WorkRoot).TrimEnd('\')
$canonical = [IO.Path]::GetFullPath($CanonicalRoot).TrimEnd('\')
$manifestPath = Join-Path $PSScriptRoot 'import-event-art.manifest.json'

if (-not [IO.File]::Exists($engine)) { Fail "ENGINE-MISSING: $engine" }
Assert-NoReparse $engine
if ([IO.Path]::GetPathRoot($engine) -ne 'G:\') { Fail "ENGINE-NOT-ON-G: $engine" }
if ([IO.Path]::GetFileName($engine) -cne 'MegaDot_v4.5.1-stable_mono_win64_console.exe') { Fail "ENGINE-NAME-DENY: $engine" }
$steamGuard = [IO.Path]::GetFullPath($SteamGuard)
if (-not [IO.File]::Exists($steamGuard)) { Fail "STEAM-GUARD-MISSING: $steamGuard" }
Assert-NoReparse $steamGuard
if ([IO.Path]::GetPathRoot($steamGuard) -ne 'G:\') { Fail "STEAM-GUARD-NOT-ON-G: $steamGuard" }
$guardHost = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
if (-not [IO.File]::Exists($guardHost)) { Fail "STEAM-GUARD-HOST-MISSING: $guardHost" }
if ([IO.Path]::GetPathRoot($work) -ne 'G:\') { Fail "WORKROOT-NOT-ON-G: $work" }
if ([IO.Directory]::Exists($work) -or [IO.File]::Exists($work)) { Fail "WORKROOT-ALREADY-EXISTS: $work" }
$workParent = [IO.Path]::GetDirectoryName($work)
if ([string]::IsNullOrWhiteSpace($workParent) -or -not [IO.Directory]::Exists($workParent)) { Fail "WORKROOT-PARENT-MISSING: $workParent" }
Assert-NoReparse $work
if (-not [IO.Directory]::Exists($canonical)) { Fail "CANONICAL-MISSING: $canonical" }
Assert-NoReparse $canonical
foreach ($required in @('project.godot', 'export_presets.cfg')) {
    if (-not [IO.File]::Exists((Join-Path $canonical $required))) { Fail "CANONICAL-FILE-MISSING: $required" }
}
if (-not [IO.File]::Exists($manifestPath)) { Fail "MANIFEST-MISSING: $manifestPath" }

$manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
if ($manifest.schema -cne 'Spire1Events.ArtImport.v2' -or @($manifest.assets).Count -ne 13) { Fail 'MANIFEST-SCHEMA-OR-COUNT-DENY' }
if ($manifest.powerAtlas -cne 'powers/powers.atlas' -or $manifest.cardAtlas -cne 'cards/cards.atlas') { Fail 'MANIFEST-ATLAS-DENY' }

$presetText = [IO.File]::ReadAllText((Join-Path $canonical 'export_presets.cfg'), [Text.Encoding]::UTF8)
if ($presetText -notmatch ('(?m)^name="' + [regex]::Escape($Preset) + '"$')) { Fail "PRESET-MISSING: $Preset" }
if ($presetText -notmatch '(?m)^export_filter="all_resources"$') { Fail 'PRESET-EXPORT-FILTER-DENY' }
if ($presetText -notmatch '(?m)^include_filter="[^"]*\*\.json[^"]*"$') { Fail 'PRESET-INCLUDE-JSON-DENY' }
$excludeMatch = [regex]::Match($presetText, '(?m)^exclude_filter="([^"]*)"$')
if (-not $excludeMatch.Success) { Fail 'PRESET-EXCLUDE-MISSING' }
$excludeTokens = @($excludeMatch.Groups[1].Value.Split(',') | ForEach-Object { $_.Trim() })
foreach ($requiredToken in @('*events-four.json', '*events-note.json', '*events-heart.json', '*spire1-spire_heart.tscn', '*images/npcs/heart/*', '*SLS_SFX_HeartBeat_Simple_v1.ogg*')) {
    if ($requiredToken -cnotin $excludeTokens) { Fail "PRESET-EXCLUDE-TOKEN-MISSING: $requiredToken" }
}
if ($presetText -notmatch '(?m)^encrypt_pck=false$' -or $presetText -notmatch '(?m)^encrypt_directory=false$') { Fail 'PRESET-ENCRYPTION-DENY' }

[void][IO.Directory]::CreateDirectory($work)
foreach ($dir in @('project', 'logs', 'receipts', 'env\AppData\Roaming', 'env\AppData\Local', 'env\Temp', 'env\UserProfile')) {
    [void][IO.Directory]::CreateDirectory((Join-Path $work $dir))
}

$stage = Join-Path $work 'project'
$logs = Join-Path $work 'logs'
$receipts = Join-Path $work 'receipts'
$pckPath = Join-Path $receipts 'Spire1Events.pck'
$receiptPath = Join-Path $receipts 'export-receipt.json'
$stageManifestPath = Join-Path $receipts 'stage-manifest.tsv'
$exclusionPath = Join-Path $receipts 'exclusions.tsv'
$engineSha = (Get-FileIdentity $engine).Sha256

$env:APPDATA = Join-Path $work 'env\AppData\Roaming'
$env:LOCALAPPDATA = Join-Path $work 'env\AppData\Local'
$env:TEMP = Join-Path $work 'env\Temp'
$env:TMP = Join-Path $work 'env\Temp'
$env:USERPROFILE = Join-Path $work 'env\UserProfile'
$env:HOME = Join-Path $work 'env\UserProfile'
$env:XDG_DATA_HOME = Join-Path $work 'env\AppData\Local'
$env:XDG_CACHE_HOME = Join-Path $work 'env\AppData\Local'
$env:XDG_CONFIG_HOME = Join-Path $work 'env\AppData\Roaming'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

Initialize-Spire1BoundedProcess

$receipt = [ordered]@{
    Schema = 'Spire1Events.ResourceExportReceipt.v1'
    Status = 'PREPARING'
    EngineExe = $engine
    EngineSha256 = $engineSha
    CanonicalRoot = $canonical
    WorkRoot = $work
    Preset = $Preset
    PckPath = $pckPath
    PckSha256 = $null
    PckBytes = 0
    PckFormat = $null
    MaxStreamBytes = $script:MaxStreamBytes
    MaxPckBytes = $script:MaxPckBytes
    SteamGuard = $steamGuard
    GFreeBytes = 0
    GFreeBand = 'UNKNOWN'
    ImportSteamGuardExit = $null
    ExportSteamGuardExit = $null
    StageManifest = $stageManifestPath
    Exclusions = $exclusionPath
    StagedFiles = 0
    StagedBytes = 0
    ExcludedPaths = 0
    ExpectedPckEntries = 0
    PckEntries = 0
    ForbiddenEntries = 0
    SourceOrBinaryEntries = 0
    ImportExitCode = $null
    ExportExitCode = $null
    ImportLogs = @()
    ExportLogs = @()
    EngineRequirements = @()
    Verification = 'NOT_RUN'
    RuntimeValidated = $false
    RuntimeNote = 'PCK directory verification only; native ResourceLoader and visual display are not performed by this entry.'
    Error = $null
}

$phaseLogs = @()
$failure = $null
try {
    $gfree = Get-GFreeSpaceInfo 'staging'
    $receipt.GFreeBytes = $gfree.Bytes
    $receipt.GFreeBand = $gfree.Band
$include = [ordered]@{}
$exclusions = [Collections.Generic.List[string]]::new()
$stagedRows = [Collections.Generic.List[string]]::new()

function Add-Include([string]$Relative) {
    if ($include.Contains($Relative)) { Fail "INCLUDE-DUPLICATE: $Relative" }
    $include[$Relative] = $true
}

function Add-Exclusion([string]$Relative, [string]$Reason) {
    $exclusions.Add("$Relative`t$Reason")
}

function Add-IncludeWithOptionalSidecar([string]$Relative, [bool]$SidecarRequired) {
    $source = Join-Path $canonical ($Relative.Replace('/', '\'))
    if (-not [IO.File]::Exists($source)) { Fail "CANONICAL-INCLUDE-MISSING: $Relative" }
    Add-Include $Relative
    $sidecar = $Relative + '.import'
    $sidecarPath = Join-Path $canonical ($sidecar.Replace('/', '\'))
    if ([IO.File]::Exists($sidecarPath)) { Add-Include $sidecar }
    elseif ($SidecarRequired) { Fail "CANONICAL-IMPORT-SIDECAR-MISSING: $Relative" }
}

Add-Include 'project.godot'
Add-Include 'export_presets.cfg'
foreach ($asset in @($manifest.assets)) {
    $pack = [string]$asset.pack
    if ($pack -cnotmatch '^[A-Za-z0-9_.-]+(/[A-Za-z0-9_.-]+)*$') { Fail "MANIFEST-PACK-NAME-DENY: $pack" }
    $requiresSidecar = $pack.EndsWith('.png', [StringComparison]::Ordinal)
    Add-IncludeWithOptionalSidecar ('Spire1Events/' + $pack) $requiresSidecar
}
foreach ($extra in @('images/powers/flex.png', 'images/powers/big/flex.png', 'images/card_portraits/jax-small.png')) {
    Add-IncludeWithOptionalSidecar ('Spire1Events/' + $extra) $true
}
$localizationRoot = Join-Path $canonical 'Spire1Events\localization'
if (-not [IO.Directory]::Exists($localizationRoot)) { Fail 'CANONICAL-LOCALIZATION-MISSING' }
foreach ($language in @('zhs', 'eng')) {
    $languageRoot = Join-Path $localizationRoot $language
    if (-not [IO.Directory]::Exists($languageRoot)) { Fail "CANONICAL-LANGUAGE-MISSING: $language" }
    $allowedTables = @('events.json', 'cards.json', 'relics.json', 'powers.json', 'settings_ui.json')
    foreach ($table in [IO.Directory]::GetFiles($languageRoot, '*.json', [IO.SearchOption]::TopDirectoryOnly)) {
        $name = [IO.Path]::GetFileName($table)
        if ($name -cin @('events-four.json', 'events-note.json', 'events-heart.json')) { continue }
        if ($name -cnotin $allowedTables) { Fail "CANONICAL-LOCALIZATION-UNCLASSIFIED: $language/$name" }
        Add-Include ('Spire1Events/localization/' + $language + '/' + $name)
    }
    foreach ($table in $allowedTables) {
        $tableKey = 'Spire1Events/localization/' + $language + '/' + $table
        if ($include[$tableKey] -ne $true) { Fail "CANONICAL-LOCALIZATION-TABLE-MISSING: $language/$table" }
    }
}

function Add-StagedFile([string]$Relative, [string]$Kind) {
    $source = Join-Path $canonical ($Relative.Replace('/', '\'))
    Assert-NoReparse $source
    $destination = Join-Path $stage ($Relative.Replace('/', '\'))
    $identity = Copy-NewFile $source $destination
    $stagedRows.Add(("{0}`t{1}`t{2}`t{3}" -f $Relative, $Kind, $identity.Bytes, $identity.Sha256))
}

foreach ($relative in @($include.Keys | Sort-Object -CaseSensitive)) {
    $kind = if ($relative -ceq 'project.godot') { 'project' } elseif ($relative -ceq 'export_presets.cfg') { 'preset' } elseif ($relative.EndsWith('.import', [StringComparison]::Ordinal)) { 'import-sidecar' } elseif ($relative -match '\.json$') { 'localization-json' } else { 'resource' }
    Add-StagedFile $relative $kind
}

$resourcesRoot = Join-Path $canonical 'Spire1Events'
if (-not [IO.Directory]::Exists($resourcesRoot)) { Fail 'CANONICAL-RESOURCES-MISSING' }
Assert-NoReparse $resourcesRoot
foreach ($file in [IO.Directory]::GetFiles($resourcesRoot, '*', [IO.SearchOption]::AllDirectories)) {
    $relative = Get-RelativeSlash $canonical $file
    if ($include.Contains($relative)) { continue }
    $lower = $relative.ToLowerInvariant()
    if ($lower.StartsWith('spire1events/images/npcs/heart/', [StringComparison]::Ordinal)) { Add-Exclusion $relative 'HEART-RAW-OR-IMPORT-EXCLUDED'; continue }
    if ($lower -ceq 'spire1events/audio/sound/sls_sfx_heartbeat_simple_v1.ogg' -or $lower -ceq 'spire1events/audio/sound/sls_sfx_heartbeat_simple_v1.ogg.import') { Add-Exclusion $relative 'HEART-AUDIO-EXCLUDED'; continue }
    if ($lower -match '^spire1events/localization/(zhs|eng)/events-(four|note|heart)\.json$') { Add-Exclusion $relative 'FRAGMENT-JSON-EXCLUDED'; continue }
    Fail "CANONICAL-UNCLASSIFIED: $relative"
}

$scenesRoot = Join-Path $canonical 'scenes'
if ([IO.Directory]::Exists($scenesRoot)) {
    foreach ($file in [IO.Directory]::GetFiles($scenesRoot, '*', [IO.SearchOption]::AllDirectories)) {
        $relative = Get-RelativeSlash $canonical $file
        if ($relative -ceq 'scenes/events/custom/spire1-spire_heart.tscn') { Add-Exclusion $relative 'HEART-SCENE-EXCLUDED'; continue }
        Fail "CANONICAL-UNCLASSIFIED-SCENE: $relative"
    }
}

$topLevel = [IO.Directory]::GetFileSystemEntries($canonical)
foreach ($entry in $topLevel) {
    $name = [IO.Path]::GetFileName($entry)
    if ([IO.Directory]::Exists($entry)) {
        switch -CaseSensitive ($name) {
            'Spire1Events' { }
            'scenes' { }
            'Spire1EventsCode' { Add-Exclusion ($name + '/') 'CSHARP-SOURCE-EXCLUDED' }
            '.godot' { Add-Exclusion ($name + '/') 'GODOT-CACHE-EXCLUDED' }
            'bin' { Add-Exclusion ($name + '/') 'BUILD-OUTPUT-EXCLUDED' }
            'obj' { Add-Exclusion ($name + '/') 'BUILD-OUTPUT-EXCLUDED' }
            'imported' { Add-Exclusion ($name + '/') 'IMPORTED-DIR-EXCLUDED' }
            default { Fail "CANONICAL-UNCLASSIFIED-DIR: $name" }
        }
    } else {
        switch -CaseSensitive ($name) {
            'project.godot' { }
            'export_presets.cfg' { }
            'Spire1Events.csproj' { Add-Exclusion $name 'CSHARP-PROJECT-EXCLUDED' }
            'Spire1Events.json' { Add-Exclusion $name 'MOD-MANIFEST-NOT-A-PACK-RESOURCE' }
            default { Fail "CANONICAL-UNCLASSIFIED-FILE: $name" }
        }
    }
}

$stageManifestText = ((@("relative`tkind`tbytes`tsha256") + @($stagedRows | Sort-Object -CaseSensitive)) -join "`n") + "`n"
$exclusionText = ((@("relative`treason") + @($exclusions | Sort-Object -CaseSensitive)) -join "`n") + "`n"
Write-NewText $stageManifestPath $stageManifestText
Write-NewText $exclusionPath $exclusionText
$receipt.StagedFiles = $stagedRows.Count
$receipt.StagedBytes = [long](($stagedRows | ForEach-Object { [long]($_.Split("`t")[2]) } | Measure-Object -Sum).Sum)
$receipt.ExcludedPaths = $exclusions.Count

function Invoke-SteamGuard([string]$Phase) {
    $stdout = Join-Path $logs ($Phase + '.steam-guard.stdout.log')
    $stderr = Join-Path $logs ($Phase + '.steam-guard.stderr.log')
    $arguments = '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "{0}"' -f $steamGuard
    $script:phaseLogs = @($stdout, $stderr)
    $result = [Spire1EventsBoundedProcess]::Run($guardHost, $arguments, $stage, $stdout, $stderr, 30000, $script:MaxStreamBytes)
    if ($result.TimedOut) { Fail "STEAM-GUARD-TIMEOUT: $Phase" }
    if ($result.Overflow) { Fail "STEAM-GUARD-OUTPUT-OVERFLOW: $Phase" }
    if ($result.ExitCode -ne 0) { Fail "STEAM-GUARD-BLOCKED: $Phase exit=$($result.ExitCode)" }
    return $result.ExitCode
}

function Invoke-EngineOnce([string]$Phase, [string]$ArgumentLine) {
    $script:phaseLogs = @()
    $gfree = Get-GFreeSpaceInfo $Phase
    $receipt.GFreeBytes = $gfree.Bytes
    $receipt.GFreeBand = $gfree.Band
    $guardExit = Invoke-SteamGuard $Phase
    $stdout = Join-Path $logs ($Phase + '.stdout.log')
    $stderr = Join-Path $logs ($Phase + '.stderr.log')
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $result = [Spire1EventsBoundedProcess]::Run($engine, $ArgumentLine, $stage, $stdout, $stderr, ($EngineTimeoutSeconds * 1000), $script:MaxStreamBytes)
    $timer.Stop()
    $script:phaseLogs = @($stdout, $stderr)
    if ($result.TimedOut) { Fail ("ENGINE-TIMEOUT: {0} after {1}s" -f $Phase, $EngineTimeoutSeconds) }
    if ($result.Overflow) { Fail ("ENGINE-LOG-OVERFLOW: {0} cap={1} bytes/stream" -f $Phase, $script:MaxStreamBytes) }
    if (-not [IO.File]::Exists($stdout) -or -not [IO.File]::Exists($stderr)) { Fail "ENGINE-LOG-MISSING: $Phase" }
    return [pscustomobject]@{
        ExitCode = $result.ExitCode; Seconds = [Math]::Round($timer.Elapsed.TotalSeconds, 3);
        Stdout = $stdout; Stderr = $stderr; StdoutBytes = $result.StdoutBytes; StderrBytes = $result.StderrBytes;
        SteamGuardExit = $guardExit
    }
}

    $receipt.Status = 'STAGED'
    $import = Invoke-EngineOnce 'import' ('--headless --path "{0}" --import' -f $stage)
    $receipt.ImportExitCode = $import.ExitCode
    $receipt.ImportSteamGuardExit = $import.SteamGuardExit
    $receipt.ImportLogs = @($import.Stdout, $import.Stderr)
    if ($import.ExitCode -ne 0) { Fail "IMPORT-EXIT-NONZERO: $($import.ExitCode)" }

    $expected = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $utf8 = [Text.UTF8Encoding]::new($false, $true)
    foreach ($image in [IO.Directory]::GetFiles($stage, '*.png', [IO.SearchOption]::AllDirectories)) {
        if (Test-Under $image (Join-Path $stage '.godot')) { continue }
        if (-not [IO.File]::Exists($image + '.import')) { Fail "IMAGE-IMPORT-SIDECAR-MISSING: $image" }
    }
    foreach ($audio in [IO.Directory]::GetFiles($stage, '*.ogg', [IO.SearchOption]::AllDirectories)) {
        if (Test-Under $audio (Join-Path $stage '.godot')) { continue }
        if (-not [IO.File]::Exists($audio + '.import')) { Fail "AUDIO-IMPORT-SIDECAR-MISSING: $audio" }
    }
    foreach ($sidecar in [IO.Directory]::GetFiles($stage, '*.import', [IO.SearchOption]::AllDirectories)) {
        if (Test-Under $sidecar (Join-Path $stage '.godot')) { continue }
        if ((Get-Item -LiteralPath $sidecar).Length -gt 65536) { Fail "IMPORT-SIDECAR-TOO-LARGE: $sidecar" }
        $text = [IO.File]::ReadAllText($sidecar, $utf8)
        $match = [regex]::Match($text, 'dest_files\s*=\s*\[(.*?)\]', [Text.RegularExpressions.RegexOptions]::Singleline)
        if (-not $match.Success) { Fail "IMPORT-SIDECAR-NO-DEST: $sidecar" }
        $destinations = [regex]::Matches($match.Groups[1].Value, '"([^"]+)"')
        if ($destinations.Count -le 0) { Fail "IMPORT-SIDECAR-EMPTY-DEST: $sidecar" }
        foreach ($destination in $destinations) {
            $resPath = $destination.Groups[1].Value
            if (-not $resPath.StartsWith('res://.godot/imported/', [StringComparison]::Ordinal)) { Fail "IMPORT-DEST-PATH-DENY: $resPath" }
            if (-not $expected.Add($resPath)) { Fail "IMPORT-DEST-DUPLICATE: $resPath" }
            $onDisk = Join-Path $stage ($resPath.Substring('res://'.Length).Replace('/', '\'))
            if (-not [IO.File]::Exists($onDisk)) { Fail "IMPORT-DEST-MISSING: $resPath" }
        }
    }
    foreach ($json in [IO.Directory]::GetFiles($stage, '*.json', [IO.SearchOption]::AllDirectories)) {
        if (Test-Under $json (Join-Path $stage '.godot')) { continue }
        $resPath = 'res://' + (Get-RelativeSlash $stage $json)
        if (-not $expected.Add($resPath)) { Fail "EXPECTED-DUPLICATE: $resPath" }
    }
    if ($expected.Count -le 0) { Fail 'EXPECTED-PCK-ENTRIES-EMPTY' }
    $receipt.ExpectedPckEntries = $expected.Count
    $receipt.Status = 'IMPORTED'

    $export = Invoke-EngineOnce 'export' ('--headless --path "{0}" --export-pack "{1}" "{2}"' -f $stage, $Preset, $pckPath)
    $receipt.ExportExitCode = $export.ExitCode
    $receipt.ExportSteamGuardExit = $export.SteamGuardExit
    $receipt.ExportLogs = @($export.Stdout, $export.Stderr)
    if ($export.ExitCode -ne 0) { Fail "EXPORT-EXIT-NONZERO: $($export.ExitCode)" }
    if (-not [IO.File]::Exists($pckPath)) { Fail "PCK-MISSING-AFTER-EXPORT: $pckPath" }
    $pckIdentity = Get-FileIdentity $pckPath
    if ($pckIdentity.Bytes -gt $script:MaxPckBytes) { Fail "PCK-SIZE-DENY: $($pckIdentity.Bytes) > $script:MaxPckBytes" }
    $receipt.PckSha256 = $pckIdentity.Sha256
    $receipt.PckBytes = $pckIdentity.Bytes

    $directory = Read-PckEntries $pckPath
    $receipt.PckFormat = $directory.Format
    $receipt.PckEntries = $directory.Count
    $pckSet = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($entry in $directory.Entries) { [void]$pckSet.Add($entry) }
    $forbidden = [Collections.Generic.List[string]]::new()
    $sourceOrBinary = [Collections.Generic.List[string]]::new()
    foreach ($entry in $directory.Entries) {
        $match = Test-ForbiddenPckPath $entry
        if ($null -ne $match) { $forbidden.Add("$match`t$entry") }
        if (Test-SourceOrBinaryPckPath $entry) { $sourceOrBinary.Add($entry) }
    }
    $receipt.ForbiddenEntries = $forbidden.Count
    $receipt.SourceOrBinaryEntries = $sourceOrBinary.Count
    if ($forbidden.Count -gt 0) { Fail ("PCK-NEGATIVE-FAIL: " + (($forbidden | Select-Object -First 10) -join '; ')) }
    if ($sourceOrBinary.Count -gt 0) { Fail ("PCK-SOURCE-OR-BINARY-FAIL: " + (($sourceOrBinary | Select-Object -First 10) -join '; ')) }
    $missing = [Collections.Generic.List[string]]::new()
    foreach ($entry in $expected) { if (-not $pckSet.Contains($entry)) { $missing.Add($entry) } }
    if ($missing.Count -gt 0) { Fail ("PCK-POSITIVE-FAIL: " + (($missing | Select-Object -First 10) -join '; ')) }
    $receipt.Verification = 'PCK-NEGATIVE-AND-POSITIVE-PASS'
    $receipt.Status = 'PCK_VERIFIED_RUNTIME_UNVERIFIED'
} catch {
    $failure = $_.Exception.Message
    $receipt.Status = 'FAILED'
    $receipt.Error = $failure
    $tail = ''
    foreach ($log in @($phaseLogs)) { $tail += (Get-TextTail $log 262144) + "`n" }
    $requirements = [Collections.Generic.List[string]]::new()
    if ($tail -match '(?i)export template') { $requirements.Add('Godot export templates are required for this preset; provision the verified 4.5.1 Mono templates or report to Main. No fast-packer fallback is permitted.') }
    if ($tail -match '(?i)(\.NET SDK|dotnet SDK|MSBuild|\.csproj)') { $requirements.Add('A .NET SDK or C# project build is required by the engine in this stage; this entry does not build C# and has no fallback.') }
    $receipt.EngineRequirements = $requirements.ToArray()
    foreach ($requirement in $requirements) { Write-Host ('ENGINE-REQUIREMENT: ' + $requirement) }
    foreach ($log in @($phaseLogs)) {
        if ([IO.File]::Exists($log)) {
            $snippet = Get-TextTail $log 4096
            if (-not [string]::IsNullOrWhiteSpace($snippet)) { Write-Host ("LOG-TAIL {0}`n{1}" -f $log, $snippet) }
        }
    }
} finally {
    Write-NewText $receiptPath ($receipt | ConvertTo-Json -Depth 8)
}

if ($null -ne $failure) {
    Write-Host ('EXPORT-FAILED: ' + $failure)
    Write-Host ('RECEIPT ' + $receiptPath)
    exit 1
}
Write-Host ("EXPORT-OK pck={0} bytes={1} entries={2} expected={3} staged={4} excluded={5} verification={6}" -f $pckPath, $receipt.PckBytes, $receipt.PckEntries, $receipt.ExpectedPckEntries, $receipt.StagedFiles, $receipt.ExcludedPaths, $receipt.Verification)
Write-Host ('RECEIPT ' + $receiptPath)
Write-Host 'RUNTIME-VALIDATED false (native ResourceLoader/display still required)'
