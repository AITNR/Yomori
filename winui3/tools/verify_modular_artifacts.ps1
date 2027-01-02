# 依赖记录由 package_release.py 自检。这里只比对最终交付物和合并后的 dist/app。
[CmdletBinding()]
param(
  [Parameter(Mandatory)] [string] $SourceDir,
  [Parameter(Mandatory, ParameterSetName='Install')] [string] $VerifyDir,
  [Parameter(Mandatory, ParameterSetName='Zip')] [string] $VerifyZip,
  [string] $Version,
  [string] $HeadSha,
  [switch] $SelfContained
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Get-RequiredFileHash([string] $Path) {
  $file = Get-Item -LiteralPath $Path
  if ($file.PSIsContainer -or $file.Length -eq 0) { throw "需要非空文件：$Path" }
  return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
}

function Assert-DesktopTypes([string[]] $Names) {
  if (@($Names -ceq 'Yomori.MainWindow').Count -ne 1 -or $Names -imatch '(^|\.)WorkspaceWindow(`[0-9]+)?$') {
    throw '桌面程序集必须只交付原版 MainWindow，不得保留 WorkspaceWindow 类型'
  }
}

function Assert-DesktopFiles([string[]] $Paths) {
  foreach ($name in 'Yomori.exe', 'Yomori.dll', 'server/Yomori.Host.exe', 'client/Yomori.Control.exe') {
    $leaf = [IO.Path]::GetFileName($name)
    if (@($Paths -ieq $name).Count -ne 1 -or @($Paths | Where-Object { $_.Split('/')[-1] -ieq $leaf }).Count -ne 1) {
      throw "入口位置错误或重复：$name"
    }
  }
  if ($Paths -imatch '(^|/)WorkspaceWindow([./]|$)') { throw '交付包含已移除的独立窗口资源' }
  if ($Paths -imatch '(^|/)(HostProgramFixture|HostWorker)[.]') { throw '交付包含隔离测试进程' }
}

function Assert-ProductVersion([string] $ProductVersion, [string] $Version, [string] $HeadSha) {
  if ($HeadSha -cnotmatch '^[0-9a-f]{40}$' -or !$Version -or $ProductVersion -cne "$Version+$HeadSha") {
    throw '桌面、Host、Control 必须与本次构建的版本号和完整提交 SHA 一致'
  }
}

# Read metadata without executing the packaged assembly or resolving its UI dependencies.
function Assert-SkydiveMetadata([string] $Directory) {
  $required = @{
    SkydiveNativeHash = Get-RequiredFileHash (Join-Path $Directory 'YomoriSkydive.dll')
    SkydivePeerHash = Get-RequiredFileHash (Join-Path $Directory 'yomori-skydive.exe')
  }
  $file = [IO.File]::OpenRead((Resolve-Path -LiteralPath (Join-Path $Directory 'Yomori.dll')).Path)
  $pe = $null
  try {
    $pe = [System.Reflection.PortableExecutable.PEReader]::new($file)
    $meta = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
    $types = foreach ($handle in $meta.TypeDefinitions) {
      $type = $meta.GetTypeDefinition($handle)
      $name = $meta.GetString($type.Name)
      if ($name -imatch '^(MainWindow|WorkspaceWindow)(`[0-9]+)?$') {
        $meta.GetString($type.Namespace) + '.' + $name
      }
    }
    Assert-DesktopTypes $types
    foreach ($handle in $meta.ManifestResources) {
      if ($meta.GetString($meta.GetManifestResource($handle).Name) -imatch 'WorkspaceWindow') {
        throw '桌面程序集仍含独立窗口资源'
      }
    }
    $seen = @{}
    foreach ($handle in $meta.GetAssemblyDefinition().GetCustomAttributes()) {
      $attr = $meta.GetCustomAttribute($handle)
      if ($attr.Constructor.Kind -ne 'MemberReference') { continue }
      $ctor = $meta.GetMemberReference([System.Reflection.Metadata.MemberReferenceHandle]$attr.Constructor)
      if ($ctor.Parent.Kind -ne 'TypeReference') { continue }
      $type = $meta.GetTypeReference([System.Reflection.Metadata.TypeReferenceHandle]$ctor.Parent)
      if ($meta.GetString($type.Name) -cne 'AssemblyMetadataAttribute' -or
          $meta.GetString($type.Namespace) -cne 'System.Reflection') { continue }
      $reader = $meta.GetBlobReader($attr.Value)
      if ($reader.ReadUInt16() -ne 1) { throw '无效的主程序元数据' }
      $key = $reader.ReadSerializedString()
      if ($required.Keys -cnotcontains $key) { continue }
      if ($seen.ContainsKey($key) -or $reader.ReadSerializedString() -cne $required[$key]) {
        throw "主程序记录的 Skydive 校验值重复或不匹配：$key"
      }
      $seen[$key] = $true
    }
    if ($seen.Count -ne $required.Count) { throw '主程序缺少 Skydive 校验值' }
  } finally {
    if ($null -ne $pe) { $pe.Dispose() }
    $file.Dispose()
  }
}

Assert-SkydiveMetadata $SourceDir
if ($HeadSha -or $Version) {
  foreach ($image in 'Yomori.exe', 'Yomori.dll', 'server/Yomori.Host.exe', 'client/Yomori.Control.exe') {
    $path = (Get-Item -LiteralPath (Join-Path $SourceDir $image)).FullName
    Assert-ProductVersion ([Diagnostics.FileVersionInfo]::GetVersionInfo($path).ProductVersion) $Version $HeadSha
  }
}
$pins = & (Join-Path $PSScriptRoot 'read_workspace_media.ps1') -Directory $SourceDir -AsObject
foreach ($key in 'YomoriWebObservationVerified', 'YomoriWebInputVerified') {
  if ($pins.bridge[$key] -notin 'true','false' -or $pins.desktop[$key] -ne $pins.bridge[$key]) {
    throw "桌面与 WebBridge 的编译记录缺失或不一致：$key"
  }
}
$observe = $pins.bridge.YomoriWebObservationVerified -eq 'true'
if ($pins.bridge['YomoriBuildWebMedia'] -ne $pins.bridge.YomoriWebObservationVerified -or
    (!$observe -and ($pins.bridge.YomoriWebInputVerified -eq 'true' -or $pins.embedded.Count -or $pins.server.ContainsKey('WebCaptureWindowsHash')))) {
  throw '观察、输入与媒体构建记录不一致'
}
$media = @{}
if ($observe) {
  $media['server/Yomori.WebCapture.Windows.dll'] = $pins.server.WebCaptureWindowsHash
  foreach ($dependency in 'WinRT.Runtime','Microsoft.Windows.SDK.NET','SharpGen.Runtime','SharpGen.Runtime.COM',
                           'Vortice.Mathematics','Vortice.DirectX','Vortice.DXGI','Vortice.Direct3D11') {
    $media["server/webcapture/$dependency.dll"] = $pins.server["WebCaptureDependency.$dependency"]
  }
  $media['webbridge/Yomori.WebMedia.Pion.exe'] = $pins.media.PionHash
  $media['webbridge/Yomori.WebMedia.NOTICES.txt'] = $pins.bridge.WebMediaNoticesHash
  if ($pins.server.SkydiveNativeHash -ne $pins.desktop.SkydiveNativeHash) { throw 'Host 与桌面原生编码库不一致' }
}
$zip = $null
try {
  if ($PSCmdlet.ParameterSetName -eq 'Zip') {
    $zip = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $VerifyZip).Path)
    $hosts = @($zip.Entries | Where-Object { $_.FullName.Replace('\','/') -imatch '\A(?:[^/]+/)?Yomori\.exe\z' })
    if ($hosts.Count -ne 1) { throw "便携包需要唯一的 Yomori.exe：$VerifyZip" }
    $prefix = $hosts[0].FullName.Replace('\','/') -replace 'Yomori\.exe$', ''
  }

  $paths = if ($null -eq $zip) {
    $root = (Resolve-Path -LiteralPath $VerifyDir).Path
    Get-ChildItem -LiteralPath $root -File -Recurse -Force | ForEach-Object {
      [IO.Path]::GetRelativePath($root, $_.FullName).Replace('\','/')
    }
  } else {
    $zip.Entries | Where-Object Name | ForEach-Object {
      $path = $_.FullName.Replace('\','/')
      if (!$path.StartsWith($prefix, [StringComparison]::Ordinal) -or $path -match '(^|/)\.{1,2}(/|$)|//|^/|:') {
        throw '绿色包文件必须在同一程序目录中'
      }
      $path.Substring($prefix.Length)
    }
  }
  Assert-DesktopFiles $paths
  $names = $paths | ForEach-Object { $_.Split('/')[-1] }
  if ($names -icontains 'WindowInputProbe.exe') { throw 'WindowInputProbe.exe must not be included in the application' }
  $sourceRoot = (Resolve-Path -LiteralPath $SourceDir).Path
  $site = @(Get-ChildItem -LiteralPath (Join-Path $sourceRoot 'web/wwwroot') -File -Recurse -Force | ForEach-Object {
    [IO.Path]::GetRelativePath($sourceRoot, $_.FullName).Replace('\','/')
  })
  if ($site -cnotcontains 'web/wwwroot/index.html' -or !($site -cmatch '\.js$') -or !($site -cmatch '\.css$') -or
      ($site -cnotmatch '^web/wwwroot/(index\.html|assets/[A-Za-z0-9_-]+\.(js|css))$')) {
    throw '远程 Web 暂存目录缺少生产入口、脚本或样式，或包含额外文件'
  }
  $web = @('webbridge/Yomori.WebBridge.exe', 'web/Yomori.Web.exe') + $site
  $web += @($media.Keys) + @('server/Yomori.Host.exe')
  if (Compare-Object -CaseSensitive -ReferenceObject $web -DifferenceObject @($paths -match '^(web|webbridge|server|webcapture)/')) {
    throw '远程 Web 交付文件与暂存目录不一致'
  }
  if (!$observe -and ($names -imatch '^Yomori\.(WebCapture\.Windows\.dll|WebMedia\.(Pion\.exe|NOTICES\.txt))$')) {
    throw '普通包包含专项媒体文件'
  }
  $required = 'Yomori.exe', 'Yomori.pri', 'Yomori.runtimeconfig.json', 'agent-rust/Yomori.Agent.exe',
      'Yomori.TaskLogWorker.exe', 'ycn_rdp.dll', 'ycn_rdp.capabilities.json', 'freerdp3.dll', 'freerdp-client3.dll', 'winpr3.dll',
      'Views/MainWindow.xbf', 'Views/HomePage.xbf', 'Views/RdpMultiViewPage.xbf', 'Views/TaskWorkspacePage.xbf',
      'Views/DailyOrchestrationPage.xbf', 'Views/ChannelsPage.xbf', 'Views/StatsPage.xbf', 'Views/LogsPage.xbf', 'Views/SettingsPage.xbf',
      'Yomori.dll', 'Yomori.Core.dll', 'Yomori.deps.json', 'yomori-skydive.exe', 'YomoriSkydive.dll', 'Skydive-NOTICES.txt',
      'Yomori.Watchdog.exe', 'Yomori.Watchdog.dll', 'Yomori.Watchdog.deps.json', 'Yomori.Watchdog.runtimeconfig.json',
      'Yomori.Client.dll', 'Yomori.Contracts.dll', 'Yomori.Transport.dll', 'Yomori.Shared.Windows.dll', 'Yomori.Lan.dll',
      'QRCoder.dll', 'client/Yomori.Control.exe'
  if ($SelfContained) {
    $required += 'System.Private.CoreLib.dll', 'coreclr.dll', 'hostfxr.dll', 'hostpolicy.dll'
  }
  foreach ($name in $required + $web) {
    $leaf = [System.IO.Path]::GetFileName($name)
    # WGC projects its own SDK/runtime versions in a private load context. The desktop
    # already ships DLLs with the same base names in its app root.
    if ($name -like 'server/webcapture/*') {
      if (@($paths | Where-Object { $_ -ieq $name }).Count -ne 1) { throw "采集依赖缺失或重复：$name" }
    } elseif ($name -notin $site -and @($names | Where-Object { $_ -ieq $leaf }).Count -ne 1) {
      throw "交付文件缺失或重复：$name"
    }
    $source = Join-Path $SourceDir $name
    $expected = Get-RequiredFileHash $source
    if ($media.ContainsKey($name) -and $media[$name] -ne $expected) { throw "媒体文件与构建记录不一致：$name" }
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
