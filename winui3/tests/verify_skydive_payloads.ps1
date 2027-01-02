using namespace System.Reflection.Metadata
using namespace System.Reflection.Metadata.Ecma335
using namespace System.Reflection.PortableExecutable
using namespace Microsoft.NET.HostModel.Bundle

# Exercise both delivery formats without installing or executing the payload.
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
& (Join-Path $PSScriptRoot '../tools/import_workspace_hostmodel.ps1')
$verifier = Join-Path $PSScriptRoot '../tools/verify_modular_artifacts.ps1'
$root = Join-Path ([IO.Path]::GetTempPath()) ('yomori-payload-' + [guid]::NewGuid().ToString('N'))
$source = Join-Path $root 'app'
$install = Join-Path $root 'installed'
$archive = Join-Path $root 'portable.zip'
$desktop = 'Yomori.exe', 'Yomori.Core.dll', 'Yomori.deps.json', 'Yomori.pri', 'Yomori.runtimeconfig.json',
    'agent-rust/Yomori.Agent.exe', 'Yomori.TaskLogWorker.exe', 'ycn_rdp.dll', 'ycn_rdp.capabilities.json',
    'freerdp3.dll', 'freerdp-client3.dll', 'winpr3.dll', 'Views/MainWindow.xbf', 'Views/HomePage.xbf',
    'Views/RdpMultiViewPage.xbf', 'Views/TaskWorkspacePage.xbf', 'Views/DailyOrchestrationPage.xbf',
    'Views/ChannelsPage.xbf', 'Views/StatsPage.xbf', 'Views/LogsPage.xbf', 'Views/SettingsPage.xbf'
$sky = 'yomori-skydive.exe', 'YomoriSkydive.dll', 'Skydive-NOTICES.txt'
$watchdog = 'Yomori.Watchdog.exe', 'Yomori.Watchdog.dll', 'Yomori.Watchdog.deps.json', 'Yomori.Watchdog.runtimeconfig.json'
$backend = 'Yomori.Client.dll', 'Yomori.Contracts.dll', 'Yomori.Transport.dll', 'Yomori.Shared.Windows.dll',
    'Yomori.Lan.dll', 'QRCoder.dll', 'server/Yomori.Host.exe', 'client/Yomori.Control.exe',
    'webbridge/Yomori.WebBridge.exe', 'web/Yomori.Web.exe', 'web/wwwroot/index.html',
    'web/wwwroot/assets/index-abcdEF_0.js', 'web/wwwroot/assets/index-12345678.css'
$script:checks = 0

# Write only the metadata consumed by PEReader. There are no methods or IL.
function Write-AssemblyFixture([string] $Path, [string] $Name, [hashtable] $Pins) {
    $meta = [MetadataBuilder]::new()
    $empty = [StringHandle]::new()
    $blob = [BlobHandle]::new()
    $guid = [GuidHandle]::new()
    $null = $meta.AddModule(0, $meta.GetOrAddString("$Name.dll"), $meta.GetOrAddGuid([guid]::NewGuid()), $guid, $guid)
    $assembly = $meta.AddAssembly($meta.GetOrAddString($Name), [version]'1.0.0.0', $empty, $blob, 0, 0)
    $runtime = $meta.AddAssemblyReference($meta.GetOrAddString('System.Runtime'), [version]'8.0.0.0', $empty, $blob, 0, $blob)
    $field = [MetadataTokens]::FieldDefinitionHandle(1)
    $method = [MetadataTokens]::MethodDefinitionHandle(1)
    $null = $meta.AddTypeDefinition(0, $empty, $meta.GetOrAddString('<Module>'), [EntityHandle]::new(), $field, $method)
    if ($Name -eq 'Yomori') {
        $base = $meta.AddTypeReference($runtime, $meta.GetOrAddString('System'), $meta.GetOrAddString('Object'))
        $null = $meta.AddTypeDefinition(1, $meta.GetOrAddString('Yomori'), $meta.GetOrAddString('MainWindow'), $base, $field, $method)
    }
    $type = $meta.AddTypeReference($runtime, $meta.GetOrAddString('System.Reflection'), $meta.GetOrAddString('AssemblyMetadataAttribute'))
    # Instance constructor with two string arguments and a void return type.
    $signature = $meta.GetOrAddBlob([byte[]](0x20, 2, 1, 0x0e, 0x0e))
    $ctor = $meta.AddMemberReference($type, $meta.GetOrAddString('.ctor'), $signature)
    foreach ($pin in $Pins.GetEnumerator()) {
        $value = [BlobBuilder]::new()
        $value.WriteUInt16(1)
        $value.WriteSerializedString($pin.Key)
        $value.WriteSerializedString($pin.Value)
        $value.WriteUInt16(0)
        $null = $meta.AddCustomAttribute($assembly, $ctor, $meta.GetOrAddBlob($value))
    }
    $pe = [ManagedPEBuilder]::new([PEHeaderBuilder]::CreateLibraryHeader(), [MetadataRootBuilder]::new($meta), [BlobBuilder]::new())
    $image = [BlobBuilder]::new()
    $null = $pe.Serialize($image)
    [IO.File]::WriteAllBytes($Path, $image.ToArray())
}

function Write-BundleFixture([string] $Directory, [string] $Name, [hashtable] $Pins) {
    $sdk = Split-Path -Parent ([Bundler].Assembly.Location)
    $dll = Join-Path $root "$Name.dll"
    Write-AssemblyFixture $dll $Name $Pins
    $files = [FileSpec[]]@(
        [FileSpec]::new((Join-Path $sdk 'AppHostTemplate/apphost.exe'), "$Name.exe")
        [FileSpec]::new($dll, "$Name.dll")
    )
    $bundler = [Bundler]::new("$Name.exe", $Directory, 'None', $null, $null, [version]'8.0')
    $null = $bundler.GenerateBundle($files)
}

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
    foreach ($name in ($desktop + $sky + $backend + $watchdog)) {
        [void][IO.Directory]::CreateDirectory((Split-Path -Parent (Join-Path $source $name)))
        [IO.File]::WriteAllText((Join-Path $source $name), $name)
    }
    $native = (Get-FileHash (Join-Path $source 'YomoriSkydive.dll')).Hash
    $peer = (Get-FileHash (Join-Path $source 'yomori-skydive.exe')).Hash
    $flags = @{ YomoriWebObservationVerified = 'false'; YomoriWebInputVerified = 'false' }
    Write-AssemblyFixture (Join-Path $source 'Yomori.dll') 'Yomori' ($flags + @{ SkydiveNativeHash = $native; SkydivePeerHash = $peer })
    Write-BundleFixture (Join-Path $source 'webbridge') 'Yomori.WebBridge' ($flags + @{ YomoriBuildWebMedia = 'false' })
    Write-BundleFixture (Join-Path $source 'server') 'Yomori.Host' @{}
    Copy-Item -LiteralPath $source -Destination $install -Recurse
    Assert-Pair $true 'baseline'
    $nested = [IO.Directory]::CreateDirectory((Join-Path $install 'nested')).FullName
    # Identical files in both directories can still fail the runtime integrity check.
    foreach ($name in 'YomoriSkydive.dll', 'yomori-skydive.exe') {
        foreach ($dir in $source, $install) { [IO.File]::WriteAllText((Join-Path $dir $name), 'changed') }
        Assert-Pair $false "metadata mismatch $name"
        foreach ($dir in $source, $install) { [IO.File]::WriteAllText((Join-Path $dir $name), $name) }
    }
    foreach ($name in (@('Yomori.dll') + $desktop + $sky + $backend + $watchdog)) {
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
