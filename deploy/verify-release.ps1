[CmdletBinding()]
param()
$ErrorActionPreference='Stop'
$root = Split-Path -Parent $PSScriptRoot
$version = ([xml](Get-Content -LiteralPath (Join-Path $root 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version
$release = Join-Path $root "out/$version"
$manifest = @()
foreach ($rid in @('win-x64','linux-x64','linux-arm64')) {
    $extension = if ($rid -eq 'win-x64') { 'zip' } else { 'tar.gz' }
    $cli = Join-Path $release "$rid/cli"
    $desktop = Join-Path $release "$rid/desktop"
    $cliFiles = @(Get-ChildItem -LiteralPath $cli -File -Force)
    $desktopCli = @(Get-ChildItem -LiteralPath (Join-Path $desktop 'cli') -File -Force)
    if ($cliFiles.Count -ne $desktopCli.Count) { throw "CLI file count differs: $rid" }
    foreach ($item in $cliFiles) {
        $copy = Join-Path $desktop "cli/$($item.Name)"
        if ((Get-FileHash -LiteralPath $item.FullName).Hash -ne (Get-FileHash -LiteralPath $copy).Hash) {
            throw "CLI mismatch in $rid : $($item.Name)"
        }
    }
    foreach ($edition in @('cli','desktop')) {
        $name="vela-$version-$rid-$edition.$extension"
        $archive=Join-Path $release $name
        $hash=(Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
        $line="$hash  $name"
        if ((Get-Content -LiteralPath "$archive.sha256" -Raw).Trim() -cne $line) { throw "Checksum mismatch: $name" }
        $entries=@(tar -tf $archive)
        if ($LASTEXITCODE -ne 0) { throw "Cannot list $name" }
        $files = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::OrdinalIgnoreCase)
        foreach($entry in $entries) {
            if ($entry -match '(?:^[/\\]|:|(?:^|[/\\])(?:\.\.|Config)(?:[/\\]|$)|\.(?:pdb|dbg|log|key|bin|pending|pem|pfx)$)' -or ($entry -match '\.json$' -and $entry -notmatch '\.(?:deps|runtimeconfig)\.json$')) { throw "Unexpected entry in $name : $entry" }
            if (!$entry.EndsWith('/') -and !$files.Add(($entry -replace '^\./',''))) { throw "Duplicate file: $entry" }
        }
        $base=Join-Path $release "$rid/$edition"
        $expected = @(Get-ChildItem -LiteralPath $base -Recurse -File -Force)
        if ($files.Count -ne $expected.Count) { throw "Entry count mismatch: $name" }
        foreach($file in $expected) {
            $relative=$file.FullName.Substring($base.Length+1).Replace('\','/')
            if (!$files.Contains($relative)) { throw "Missing from archive: $relative" }
        }
        $manifest+=$line
        Write-Output "$name entries=$($files.Count) matched-cli=$($cliFiles.Count) sha256=$hash"
    }
}
$utf8=[Text.UTF8Encoding]::new($false)
[IO.File]::WriteAllText((Join-Path $release 'SHA256SUMS'),($manifest -join "`n")+"`n",$utf8)
Copy-Item -LiteralPath (Join-Path $release 'win-x64/cli/README.md') -Destination (Join-Path $release 'README.md')
