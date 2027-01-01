# Exercise the actual install/portable verifier with synthetic files, not a real installation.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$verifier = Join-Path $PSScriptRoot '../tools/verify_modular_artifacts.ps1'
$root = Join-Path ([IO.Path]::GetTempPath()) ('yomori-payload-' + [guid]::NewGuid().ToString('N'))
$source = Join-Path $root 'app'
$install = Join-Path $root 'installed'
$archive = Join-Path $root 'portable.zip'
$sky = 'yomori-skydive.exe', 'YomoriSkydive.dll', 'Skydive-NOTICES.txt'
$watchdog = 'Yomori.Watchdog.exe', 'Yomori.Watchdog.dll', 'Yomori.Watchdog.deps.json', 'Yomori.Watchdog.runtimeconfig.json'
$backend = 'Yomori.Client.dll', 'Yomori.Contracts.dll', 'Yomori.Transport.dll', 'Yomori.Shared.Windows.dll', 'server/Yomori.Host.exe', 'client/Yomori.Control.exe'
function Assert-Pair([bool] $Valid, [string] $Case) {
    [IO.Compression.ZipFile]::CreateFromDirectory($install, $archive, [IO.Compression.CompressionLevel]::Fastest, $true)
    foreach ($params in @(@{VerifyDir=$install}, @{VerifyZip=$archive})) {
        $accepted = $true
        try { & $verifier -SourceDir $source @params 6>$null }
        catch { if ($Valid) { throw }; $accepted = $false }
        if ($accepted -ne $Valid) { throw "Unexpected result: $Case $($params.Keys)" }
    }
    Remove-Item -LiteralPath $archive
}
try {
    [void][IO.Directory]::CreateDirectory($source)
    foreach ($name in (@('Yomori.exe','Yomori.Core.dll','Yomori.deps.json') + $sky + $backend + $watchdog)) {
        [void][IO.Directory]::CreateDirectory((Split-Path -Parent (Join-Path $source $name)))
        [IO.File]::WriteAllText((Join-Path $source $name), $name)
    }
    Copy-Item -LiteralPath $source -Destination $install -Recurse
    Assert-Pair $true 'baseline'
    $nested = [IO.Directory]::CreateDirectory((Join-Path $install 'nested')).FullName
    foreach ($name in ($sky + $backend + $watchdog)) {
        $file = Join-Path $install $name
        Remove-Item -LiteralPath $file
        Assert-Pair $false "missing $name"
        [IO.File]::WriteAllText($file, 'changed')
        Assert-Pair $false "changed $name"
        Copy-Item -LiteralPath (Join-Path $source $name) -Destination $file -Force
        Copy-Item -LiteralPath $file -Destination $nested
        Assert-Pair $false "duplicate $name"
        Remove-Item -LiteralPath (Join-Path $nested ([IO.Path]::GetFileName($name)))
    }
    Assert-Pair $true 'restored'
    [IO.File]::WriteAllText((Join-Path $nested 'WindowInputProbe.exe'), 'probe')
    Assert-Pair $false 'probe'
    Write-Host 'PASS 84 install/portable payload checks'
} finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}
