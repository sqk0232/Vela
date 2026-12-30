[CmdletBinding()]
param(
    [ValidateSet('win-x64', 'linux-x64', 'linux-arm64')]
    [string[]] $Runtime = @('win-x64', 'linux-x64', 'linux-arm64')
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$release = Join-Path $root 'out/0.1.0'
$project = Join-Path $root 'src/Vela.AwAUI/Vela.AwAUI.csproj'
$cache = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path ([Environment]::GetFolderPath('UserProfile')) '.nuget/packages' }
$license = @'
MIT License

Copyright (c) 2026 AwAUI

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:
The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.
THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
'@

foreach ($rid in $Runtime) {
    $cli = Join-Path $release "$rid/cli"
    $desktop = Join-Path $release "$rid/desktop"
    $extension = if ($rid -eq 'win-x64') { 'zip' } else { 'tar.gz' }
    $archive = Join-Path $release "vela-0.1.0-$rid-desktop.$extension"
    if (!(Test-Path -LiteralPath $cli -PathType Container)) { throw "Missing CLI: $cli" }
    if ((Test-Path -LiteralPath $desktop) -or (Test-Path -LiteralPath $archive)) {
        throw "Refusing to overwrite existing desktop output: $desktop or $archive"
    }
    foreach ($name in @('README.md', 'VERSION', 'LICENSE.TXT', 'THIRD-PARTY-NOTICES.TXT')) {
        if (!(Test-Path -LiteralPath (Join-Path $cli $name) -PathType Leaf)) { throw "Missing $name in $cli" }
    }
    New-Item -ItemType Directory -Path $desktop | Out-Null
    $serviceOptions = @()
    if ($rid -eq 'win-x64') {
        $serviceOptions = @("-p:VelaServiceCli=$cli", '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true')
    }
    dotnet publish $project -c Release -r $rid --self-contained true "-p:RestoreSources=$cache" -p:DebugType=None -p:DebugSymbols=false @serviceOptions -o $desktop
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $rid ($LASTEXITCODE)" }
    $suffix = if ($rid -eq 'win-x64') { '.exe' } else { '' }
    Rename-Item -LiteralPath (Join-Path $desktop "Vela.AwAUI$suffix") -NewName "Vela$suffix"
    Copy-Item -LiteralPath $cli -Destination (Join-Path $desktop 'cli') -Recurse
    foreach ($name in @('README.md', 'VERSION', 'LICENSE.TXT', 'THIRD-PARTY-NOTICES.TXT')) {
        Copy-Item -LiteralPath (Join-Path $cli $name) -Destination $desktop
    }
    if ($rid -ne 'win-x64') {
        foreach ($name in @('install.sh', 'uninstall.sh', 'vela.service')) {
            $source = Join-Path $cli $name
            if (!(Test-Path -LiteralPath $source -PathType Leaf)) { throw "Missing $source" }
            Copy-Item -LiteralPath $source -Destination $desktop
        }
    }
    [IO.File]::WriteAllText((Join-Path $desktop 'LICENSE-AwAUI.txt'), $license + "`n", [Text.UTF8Encoding]::new($false))
    $forbidden = Get-ChildItem -LiteralPath $desktop -Recurse -Force | Where-Object {
        $_.Name -eq 'Config' -or $_.Extension -in @('.pdb', '.log')
    }
    if ($forbidden) { throw "Unexpected runtime configuration, log, or debug symbols in $desktop" }
    if ($rid -eq 'win-x64') {
        Compress-Archive -Path (Join-Path $desktop '*') -DestinationPath $archive
    } else {
        $linuxDesktop = (wsl.exe --exec wslpath -a $desktop | Out-String).Trim()
        $linuxArchive = (wsl.exe --exec wslpath -a $archive | Out-String).Trim()
        if (!$linuxDesktop -or !$linuxArchive) { throw 'WSL path conversion failed.' }
        wsl.exe --exec tar --mode=u+rwX,go+rX,go-w -czf $linuxArchive -C $linuxDesktop .
        if ($LASTEXITCODE -ne 0) { throw "tar failed for $rid" }
        $entries = tar -tvf $archive
        foreach ($name in @('Vela', 'cli/vela', 'install.sh', 'uninstall.sh')) {
            $line = $entries | Where-Object { $_ -match ('(?:^|\s)\./' + [regex]::Escape($name) + '$') } | Select-Object -First 1
            if (!$line -or $line.Substring(0, 10) -notmatch 'x') { throw "Archive entry lacks executable permission: $name; inspect $archive" }
        }
    }
    $hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText("$archive.sha256", "$hash  $([IO.Path]::GetFileName($archive))`n", [Text.UTF8Encoding]::new($false))
}
