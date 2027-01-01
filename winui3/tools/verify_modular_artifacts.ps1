# 依赖记录由 package_release.py 自检。这里只比对最终交付物和合并后的 dist/app。
[CmdletBinding()]
param(
  [Parameter(Mandatory)] [string] $SourceDir,
  [Parameter(Mandatory, ParameterSetName='Install')] [string] $VerifyDir,
  [Parameter(Mandatory, ParameterSetName='Zip')] [string] $VerifyZip
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Get-RequiredFileHash([string] $Path) {
  $file = Get-Item -LiteralPath $Path
  if ($file.PSIsContainer -or $file.Length -eq 0) { throw "需要非空文件：$Path" }
  return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
}

$zip = $null
try {
  if ($PSCmdlet.ParameterSetName -eq 'Zip') {
    $zip = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $VerifyZip).Path)
    $hosts = @($zip.Entries | Where-Object { $_.FullName.Replace('\','/') -imatch '\A(?:[^/]+/)?Yomori\.exe\z' })
    if ($hosts.Count -ne 1) { throw "便携包需要唯一的 Yomori.exe：$VerifyZip" }
    $prefix = $hosts[0].FullName.Replace('\','/') -replace 'Yomori\.exe$', ''
  }

  $names = if ($null -eq $zip) {
    Get-ChildItem -LiteralPath $VerifyDir -File -Recurse -Force | ForEach-Object { $_.Name }
  } else {
    $zip.Entries | ForEach-Object { $_.FullName.Replace('\','/').Split('/')[-1] }
  }
  if ($names -icontains 'WindowInputProbe.exe') { throw 'WindowInputProbe.exe must not be included in the application' }
  foreach ($name in 'Yomori.Core.dll', 'Yomori.deps.json', 'yomori-skydive.exe', 'YomoriSkydive.dll', 'Skydive-NOTICES.txt',
      'Yomori.Watchdog.exe', 'Yomori.Watchdog.dll', 'Yomori.Watchdog.deps.json', 'Yomori.Watchdog.runtimeconfig.json',
      'Yomori.Client.dll', 'Yomori.Contracts.dll', 'Yomori.Transport.dll', 'Yomori.Shared.Windows.dll', 'server/Yomori.Host.exe', 'client/Yomori.Control.exe') {
    $leaf = [System.IO.Path]::GetFileName($name)
    if (@($names | Where-Object { $_ -ieq $leaf }).Count -ne 1) { throw "交付文件缺失或重复：$name" }
    $source = Join-Path $SourceDir $name
    $expected = Get-RequiredFileHash $source
    if ($null -eq $zip) {
      $target = Join-Path $VerifyDir $name
      $actual = Get-RequiredFileHash $target
    } else {
      $target = "$prefix$name"
      $entries = @($zip.Entries | Where-Object { $_.FullName.Replace('\','/') -ieq $target })
      if ($entries.Count -ne 1) { throw "便携包内文件缺失或重复：$target" }
      $stream = $entries[0].Open()
      try { $actual = (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash }
      finally { $stream.Dispose() }
    }
    if ($actual -ne $expected) { throw "文件 SHA-256 与 $source 不符：$target" }
    Write-Host "已核对 $target SHA-256=$actual"
  }
} finally {
  if ($null -ne $zip) { $zip.Dispose() }
}
