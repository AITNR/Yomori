# Match the .NET 8 bundle format even when the runner also has a newer SDK.
$ErrorActionPreference = 'Stop'
if ('Microsoft.NET.HostModel.AppHost.HostWriter' -as [type]) { return }
$sdks = dotnet --list-sdks | Select-String '^(\d+\.\d+\.\d+)\s+\[(.+)\]$'
if (!$sdks) { throw 'A .NET SDK is required to inspect workspace bundles.' }
$sdk = $sdks | Where-Object { $_.Matches[0].Groups[1].Value.StartsWith('8.0.') } | Select-Object -Last 1
if (!$sdk) { $sdk = $sdks | Select-Object -Last 1 }
$groups = $sdk.Matches[0].Groups
# dotnet --list-sdks normally reports the sdk directory itself.
$sdkRoot = $groups[2].Value
if ((Split-Path -Leaf $sdkRoot) -ine 'sdk') { $sdkRoot = Join-Path $sdkRoot 'sdk' }
$hostModel = Join-Path $sdkRoot $groups[1].Value 'Microsoft.NET.HostModel.dll'
if (!(Test-Path -LiteralPath $hostModel -PathType Leaf)) { throw "Missing .NET HostModel: $hostModel" }
[void][Reflection.Assembly]::LoadFrom($hostModel)
