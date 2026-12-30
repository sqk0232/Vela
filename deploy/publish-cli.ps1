[CmdletBinding()]
param(
    [ValidateSet('win-x64','linux-x64','linux-arm64')]
    [string[]] $Runtime = @('win-x64','linux-x64','linux-arm64')
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$version = ([xml](Get-Content -LiteralPath (Join-Path $root 'Directory.Build.props') -Raw)).Project.PropertyGroup.Version
$release = Join-Path $root "out/$version"
$project = Join-Path $root 'src/Vela.Cli/Vela.Cli.csproj'
$cache = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path ([Environment]::GetFolderPath('UserProfile')) '.nuget/packages' }
$utf8 = [Text.UTF8Encoding]::new($false)
foreach ($rid in $Runtime) {
    $cli = Join-Path $release "$rid/cli"
    $type = if ($rid -eq 'win-x64') { 'zip' } else { 'tar.gz' }
    $archive = Join-Path $release "vela-$version-$rid-cli.$type"
    foreach ($target in @($cli,$archive,"$archive.sha256")) {
        if (Test-Path -LiteralPath $target) { throw "Choose a clean version directory. Already exists: $target" }
    }

    $options = @('-p:DebugType=None','-p:DebugSymbols=false')
    if ($rid -ne 'win-x64') { $options += @('-p:PublishAot=false','-p:PublishTrimmed=true') }
    dotnet publish $project -c Release -r $rid --self-contained true -o $cli @options
    if ($LASTEXITCODE -ne 0) { throw "Publish failed: $rid" }
    $cli = (Resolve-Path -LiteralPath $cli).Path
    foreach ($item in Get-ChildItem -LiteralPath $cli -Force) {
        if ($item.PSIsContainer -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw "Unexpected directory or link in $cli" }
        if ($item.Extension -in '.pdb','.dbg') {
            Remove-Item -LiteralPath $item.FullName
        } elseif ($item.Name -notmatch '^(?:(?:System(?:\..*)?|Vela\.Core|vela)\.dll|lib[\w.]+\.so|createdump|vela(?:\.exe|\.service|\.runtimeconfig\.json|\.deps\.json)?|(?:un)?install\.sh)$') {
            throw "Unexpected publish entry: $($item.Name)"
        }
    }
    Copy-Item -LiteralPath (Join-Path $root 'README.md') -Destination $cli
    [IO.File]::WriteAllText((Join-Path $cli 'VERSION'),"$version`n",$utf8)
    $runtimePackage = Join-Path $cache "microsoft.netcore.app.runtime.$rid/11.0.1"
    foreach ($name in @('LICENSE.TXT','THIRD-PARTY-NOTICES.TXT')) {
        Copy-Item -LiteralPath (Join-Path $runtimePackage $name) -Destination $cli
    }
    if ($rid -eq 'win-x64') {
        Compress-Archive -Path (Join-Path $cli '*') -DestinationPath $archive
    } else {
        $source = (wsl.exe --exec wslpath -a ($cli.Replace('\','/'))).Trim()
        $output = (wsl.exe --exec wslpath -a ($archive.Replace('\','/'))).Trim()
        if (!$source -or !$output) { throw 'WSL path conversion failed.' }
        wsl.exe --exec tar --owner=0 --group=0 --numeric-owner --mode=u+rwX,go+rX,go-w -czf $output -C $source .
        if ($LASTEXITCODE -ne 0) { throw "tar failed: $rid" }
        $entries = tar -tvf $archive
        foreach ($name in @('vela','install.sh','uninstall.sh')) {
            if (!($entries -match ('^-.{2}x.*\s\./' + [regex]::Escape($name) + '$'))) { throw "Missing execute bit: $name" }
        }
    }
    $hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText("$archive.sha256","$hash  $([IO.Path]::GetFileName($archive))`n",$utf8)
    Write-Output "$rid $hash $archive"
}
