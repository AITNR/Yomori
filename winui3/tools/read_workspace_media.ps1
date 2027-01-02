# Read the staged .NET 8 single-file images without loading any application assembly.
# Only the SDK's HostModel locates the bundle. Never scan arbitrary bytes for hashes.
param([string] $Directory = '.', [switch] $AsObject)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$sdk = dotnet --list-sdks | Select-String '^([0-9.]+) \[(.+)\]$' | Select-Object -Last 1
if (!$sdk) { throw 'A .NET SDK is required to inspect workspace bundles.' }
$groups = $sdk.Matches[0].Groups
[void][Reflection.Assembly]::LoadFrom((Join-Path (Join-Path $groups[2].Value 'sdk') $groups[1].Value 'Microsoft.NET.HostModel.dll'))

function Read-BundleIndex([string] $Path) {
    [long]$header = 0
    if (![Microsoft.NET.HostModel.AppHost.HostWriter]::IsBundle($Path, [ref]$header)) {
        throw "Expected a single-file workspace image: $Path"
    }
    $reader = [IO.BinaryReader]::new([IO.File]::OpenRead($Path))
    try {
        $reader.BaseStream.Position = $header
        # .NET 6-8 bundle manifest v6.0. The four deps/runtimeconfig fields and flags are Int64.
        if ($reader.ReadUInt32() -ne 6 -or $reader.ReadUInt32() -ne 0) { throw 'Unsupported bundle format.' }
        $count = $reader.ReadInt32()
        if ($count -lt 1 -or $count -gt 10000) { throw 'Invalid bundle entry count.' }
        $null = $reader.ReadString()
        $reader.BaseStream.Position += 40
        $files = @{}
        for ($i = 0; $i -lt $count; $i++) {
            $offset = $reader.ReadInt64()
            $size = $reader.ReadInt64()
            $compressed = $reader.ReadInt64()
            $type = $reader.ReadByte()
            $name = $reader.ReadString().Replace('\', '/')
            if ($files.ContainsKey($name) -or $compressed -ne 0 -or $offset -lt 0 -or
                $size -lt 0 -or $size -gt ($header - $offset)) { throw "Invalid or compressed bundle entry: $name" }
            $files[$name] = @{ offset = $offset; size = $size; type = $type }
        }
        return $files
    } finally { $reader.Dispose() }
}

function Read-AssemblyPins([string] $Path, [hashtable] $Index, [string] $Name) {
    $entry = if ($null -eq $Index) {
        @{ offset = 0; size = (Get-Item -LiteralPath $Path).Length; type = 1 }
    } else { $Index["$Name.dll"] }
    if (!$entry -or $entry.type -ne 1 -or $entry.size -gt 16MB) { throw "Missing or invalid assembly: $Name" }
    $file = [IO.BinaryReader]::new([IO.File]::OpenRead($Path))
    try {
        $file.BaseStream.Position = $entry.offset
        $stream = [IO.MemoryStream]::new($file.ReadBytes($entry.size), $false)
    } finally { $file.Dispose() }
    $pe = [System.Reflection.PortableExecutable.PEReader]::new($stream)
    try {
        $meta = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
        $assembly = $meta.GetAssemblyDefinition()
        if ($meta.GetString($assembly.Name) -cne $Name) { throw "Wrong embedded assembly: $Name" }
        $pins = @{}
        foreach ($handle in $assembly.GetCustomAttributes()) {
            $attr = $meta.GetCustomAttribute($handle)
            if ($attr.Constructor.Kind -ne 'MemberReference') { continue }
            $ctor = $meta.GetMemberReference([System.Reflection.Metadata.MemberReferenceHandle]$attr.Constructor)
            if ($ctor.Parent.Kind -ne 'TypeReference') { continue }
            $type = $meta.GetTypeReference([System.Reflection.Metadata.TypeReferenceHandle]$ctor.Parent)
            if ($meta.GetString($type.Name) -cne 'AssemblyMetadataAttribute' -or
                $meta.GetString($type.Namespace) -cne 'System.Reflection') { continue }
            $blob = $meta.GetBlobReader($attr.Value)
            if ($blob.ReadUInt16() -ne 1) { throw 'Invalid assembly metadata.' }
            $key = $blob.ReadSerializedString()
            if ($key -cnotmatch '^(YomoriWebObservationVerified|YomoriWebInputVerified|YomoriBuildWebMedia|WebMediaNoticesHash|SkydiveNativeHash|WebCaptureWindowsHash|WebCaptureDependency\..+)$') { continue }
            if ($pins.ContainsKey($key)) { throw "Duplicate assembly metadata: $key" }
            $pins[$key] = $blob.ReadSerializedString()
        }
        if ($Name -eq 'Yomori.WebMedia') {
            foreach ($handle in $meta.ManifestResources) {
                $resource = $meta.GetManifestResource($handle)
                if ($meta.GetString($resource.Name) -cne 'Yomori.WebMedia.Pion.sha256') { continue }
                if (!$resource.Implementation.IsNil -or $pins.ContainsKey('PionHash')) { throw 'Invalid Pion hash resource.' }
                $rva = $pe.PEHeaders.CorHeader.ResourcesDirectory.RelativeVirtualAddress + $resource.Offset
                $blob = $pe.GetSectionData([int]$rva).GetReader()
                $length = $blob.ReadInt32()
                if ($length -lt 64 -or $length -gt 72) { throw 'Invalid Pion hash length.' }
                $pins.PionHash = $blob.ReadUTF8($length).Trim().TrimStart([char]0xfeff)
            }
        }
        return $pins
    } finally { $pe.Dispose() }
}

$bridge = (Resolve-Path -LiteralPath (Join-Path $Directory 'webbridge/Yomori.WebBridge.exe')).Path
$index = Read-BundleIndex $bridge
$flags = Read-AssemblyPins $bridge $index 'Yomori.WebBridge'
if ($index.ContainsKey('Yomori.WebMedia.Pion.exe')) { throw 'Publish the worker beside WebBridge.' }
$desktop = (Resolve-Path -LiteralPath (Join-Path $Directory 'Yomori.dll')).Path
$result = @{ bridge = $flags; desktop = Read-AssemblyPins $desktop $null 'Yomori' }
if ($flags['YomoriWebObservationVerified'] -eq 'true') {
    $result.media = Read-AssemblyPins $bridge $index 'Yomori.WebMedia'
}
$server = (Resolve-Path -LiteralPath (Join-Path $Directory 'server/Yomori.Host.exe')).Path
$index = Read-BundleIndex $server
$result.server = Read-AssemblyPins $server $index 'Yomori.Host'
$result.embedded = @{}
foreach ($name in $index.Keys) {
    if ($name -eq 'Yomori.WebCapture.Windows.dll' -or $name.StartsWith('webcapture/', [StringComparison]::OrdinalIgnoreCase)) {
        $result.embedded[$name] = $index[$name]
    }
}
if ($AsObject) { return $result }
$result | ConvertTo-Json -Depth 4 -Compress
