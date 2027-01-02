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
$backend = 'Yomori.Client.dll', 'Yomori.Contracts.dll', 'Yomori.Transport.dll', 'Yomori.Shared.Windows.dll',
    'Yomori.Lan.dll', 'QRCoder.dll', 'server/Yomori.Host.exe', 'client/Yomori.Control.exe',
    'webbridge/Yomori.WebBridge.exe', 'web/Yomori.Web.exe', 'web/wwwroot/index.html',
    'web/wwwroot/assets/index-abcdEF_0.js', 'web/wwwroot/assets/index-12345678.css'
$script:checks = 0
function Assert-Pair([bool] $Valid, [string] $Case) {
    [IO.Compression.ZipFile]::CreateFromDirectory($install, $archive, [IO.Compression.CompressionLevel]::Fastest, $true)
    foreach ($params in @(@{VerifyDir=$install}, @{VerifyZip=$archive})) {
        $accepted = $true
        try { & $verifier -SourceDir $source @params 6>$null }
        catch { if ($Valid) { throw }; $accepted = $false }
        if ($accepted -ne $Valid) { throw "Unexpected result: $Case $($params.Keys)" }
        $script:checks++
    }
    Remove-Item -LiteralPath $archive
}
try {
    [void][IO.Directory]::CreateDirectory($source)
    foreach ($name in (@('Yomori.exe','Yomori.Core.dll','Yomori.deps.json') + $sky + $backend + $watchdog)) {
        [void][IO.Directory]::CreateDirectory((Split-Path -Parent (Join-Path $source $name)))
        [IO.File]::WriteAllText((Join-Path $source $name), $name)
    }
    $native = (Get-FileHash (Join-Path $source 'YomoriSkydive.dll')).Hash
    $peer = (Get-FileHash (Join-Path $source 'yomori-skydive.exe')).Hash
    Add-Type -OutputAssembly (Join-Path $source 'Yomori.dll') -TypeDefinition @"
[assembly: System.Reflection.AssemblyMetadata("SkydiveNativeHash", "$native")]
[assembly: System.Reflection.AssemblyMetadata("SkydivePeerHash", "$peer")]
public class PayloadFixture { }
"@
    Copy-Item -LiteralPath $source -Destination $install -Recurse
    Assert-Pair $true 'baseline'
    $nested = [IO.Directory]::CreateDirectory((Join-Path $install 'nested')).FullName
    # Identical files in both directories can still fail the runtime integrity check.
    foreach ($name in 'YomoriSkydive.dll', 'yomori-skydive.exe') {
        foreach ($dir in $source, $install) { [IO.File]::WriteAllText((Join-Path $dir $name), 'changed') }
        Assert-Pair $false "metadata mismatch $name"
        foreach ($dir in $source, $install) { [IO.File]::WriteAllText((Join-Path $dir $name), $name) }
    }
    foreach ($name in (@('Yomori.dll') + $sky + $backend + $watchdog)) {
        $file = Join-Path $install $name
        Remove-Item -LiteralPath $file
        Assert-Pair $false "missing $name"
        [IO.File]::WriteAllText($file, 'changed')
        Assert-Pair $false "changed $name"
        Copy-Item -LiteralPath (Join-Path $source $name) -Destination $file -Force
        $extra = if ($name.StartsWith('web/wwwroot/')) { Join-Path $install 'web/wwwroot/extra' } else { $nested }
        [void][IO.Directory]::CreateDirectory($extra)
        Copy-Item -LiteralPath $file -Destination $extra
        Assert-Pair $false "duplicate $name"
        Remove-Item -LiteralPath (Join-Path $extra ([IO.Path]::GetFileName($name)))
    }
    $map = Join-Path $install 'web/wwwroot/assets/index-abcdEF_0.js.map'
    [IO.File]::WriteAllText($map, 'source map')
    Assert-Pair $false 'source map'
    Remove-Item -LiteralPath $map
    Assert-Pair $true 'restored'
    [IO.File]::WriteAllText((Join-Path $nested 'WindowInputProbe.exe'), 'probe')
    Assert-Pair $false 'probe'
    Write-Host "PASS $script:checks install/portable payload checks"
} finally {
    if (Test-Path -LiteralPath $root) { Remove-Item -LiteralPath $root -Recurse -Force }
}
