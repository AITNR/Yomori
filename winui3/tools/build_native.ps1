[CmdletBinding()]
param(
  [string]$RepoRoot = '',
  [string]$VcpkgRoot = '',
  [string]$InstallRoot = '',
  [string]$WorkRoot = '',
  [string]$BuildDir = '',
  [string]$OutDir = '',
  [string]$Triplet = 'x64-windows',
  [string]$Configuration = 'Release',
  [string]$PythonExe = '',
  [switch]$SkipInstall,
  [switch]$InstallOnly,
  [switch]$Clean,
  [switch]$NoCleanLoad,
  [switch]$DryRun,
  [switch]$PrintCacheKey
)

$ErrorActionPreference = 'Stop'
# Report native exit codes explicitly, including commands with a fallback.
$PSNativeCommandUseErrorActionPreference = $false
Set-StrictMode -Version 2.0

$PinnedVcpkgCommit = '10541e317a660f4165ba4ac2851ab54a8d4577b1'
$script:BuildStep = '解析构建目录与参数'

trap {
  $errorType = $_.Exception.GetType().Name
  $line = $_.InvocationInfo.ScriptLineNumber
  [Console]::Error.WriteLine("[native-build] 步骤=$script:BuildStep 类型=$errorType 行=$line")
  throw
}

function Write-Step([string]$Message) {
  $script:BuildStep = $Message
  Write-Host ''
  Write-Host "==> $Message" -ForegroundColor Cyan
}

function Invoke-BuildCommand([string]$Operation, [string]$Executable, [string[]]$CommandArguments,
    [switch]$AllowFailure) {
  $clock = [Diagnostics.Stopwatch]::StartNew()
  try {
    & $Executable @CommandArguments
    $code = $LASTEXITCODE
  }
  catch {
    $errorType = $_.Exception.GetType().Name
    $errorCode = '0x{0:X8}' -f $_.Exception.HResult
    [Console]::Error.WriteLine("[native-build] operation=$Operation exception=$errorType hresult=$errorCode elapsed_ms=$($clock.ElapsedMilliseconds)")
    throw
  }

  if ($code -ne 0) {
    [Console]::Error.WriteLine("[native-build] operation=$Operation exit=$code elapsed_ms=$($clock.ElapsedMilliseconds)")
    if (-not $AllowFailure) { throw "$Operation 失败（退出码 $code）" }
  }
}

function Get-FullPath([string]$Path) {
  return [System.IO.Path]::GetFullPath($Path)
}

function Remove-TreeSafely([string]$Path, [string]$AllowedRoot) {
  $full = (Get-FullPath $Path).TrimEnd('\')
  $root = (Get-FullPath $AllowedRoot).TrimEnd('\')
  if (-not $full.StartsWith($root + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "拒绝删除不在允许目录内的路径：$full（允许根：$root）"
  }
  if (Test-Path -LiteralPath $full) {
    Remove-Item -LiteralPath $full -Recurse -Force
  }
}

function Get-Sha256([string]$Path) {
  return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Get-NativeCacheKey {
  $files = @(
    (Join-Path $RepoRoot 'winui3\src\Yomori.RdpNative\CMakeLists.txt'),
    (Join-Path $RepoRoot 'winui3\src\Yomori.RdpNative\verify_runtime_dlls.cmake'),
    (Join-Path $RepoRoot 'winui3\src\Yomori.RdpNative\ycn_rdp.c'),
    (Join-Path $RepoRoot 'winui3\src\Yomori.RdpNative\ycn_rdp.h'),
    (Join-Path $RepoRoot 'winui3\src\Yomori.RdpNative\ycn_probe_order.h'),
    (Join-Path $RepoRoot 'winui3\tests\ycn_probe_order_tests.c'),
    (Join-Path $RepoRoot 'winui3\src\Yomori.RdpNative\ycn_avc444_gpu.cpp'),
    (Join-Path $RepoRoot 'winui3\src\Yomori.RdpNative\ycn_avc444_gpu.h'),
    (Join-Path $RepoRoot 'winui3\src\Yomori.RdpNative\avc444.hlsl'),
    (Join-Path $RepoRoot 'winui3\src\Yomori.RdpNative\avc444_shader.h.in'),
    (Join-Path $RepoRoot 'winui3\src\Yomori.RdpNative\ycn_dirty_diag.c'),
    (Join-Path $RepoRoot 'winui3\src\Yomori.RdpNative\ycn_dirty_diag.h'),
    (Join-Path $RepoRoot 'winui3\tests\ycn_dirty_diag_tests.c'),
    (Join-Path $RepoRoot 'winui3\src\Yomori.RdpNative\ycn_dirty_snapshot.c'),
    (Join-Path $RepoRoot 'winui3\src\Yomori.RdpNative\ycn_dirty_snapshot.h'),
    (Join-Path $RepoRoot 'winui3\tests\ycn_dirty_snapshot_tests.c'),
    (Join-Path $RepoRoot 'winui3\src\Yomori.RdpNative\ycn_dirty_pending.c'),
    (Join-Path $RepoRoot 'winui3\src\Yomori.RdpNative\ycn_dirty_pending.h'),
    (Join-Path $RepoRoot 'winui3\tests\ycn_dirty_pending_tests.c'),
    (Join-Path $RepoRoot 'winui3\tests\ycn_dirty_pending_session_tests.c'),
    (Join-Path $RepoRoot 'winui3\src\Yomori.RdpNative\ycn_dirty_stats.c'),
    (Join-Path $RepoRoot 'winui3\src\Yomori.RdpNative\ycn_dirty_stats.h'),
    (Join-Path $RepoRoot 'winui3\tests\ycn_dirty_stats_tests.c'),
    (Join-Path $RepoRoot 'winui3\tools\build_native.ps1'),
    (Join-Path $RepoRoot 'winui3\tools\verify_native_runtime.py'),
    (Join-Path $RepoRoot 'winui3\tools\package_release.py')
  )

  $nativeDeps = Join-Path $RepoRoot 'winui3\native-deps'
  if (Test-Path -LiteralPath $nativeDeps) {
    $files += @(Get-ChildItem -LiteralPath $nativeDeps -Recurse -File | ForEach-Object { $_.FullName })
  }

  $seen = @{}
  foreach ($f in $files) {
    if (Test-Path -LiteralPath $f) { $seen[(Get-FullPath $f)] = $true }
  }

  $lines = New-Object System.Collections.Generic.List[string]
  $lines.Add('schema=ycn-native-cache-v1')
  $lines.Add('vcpkg_commit=' + $PinnedVcpkgCommit)
  $lines.Add('triplet=' + $Triplet)
  $lines.Add('configuration=' + $Configuration)

  $patchDir = Join-Path $nativeDeps 'patches'
  $patchFiles = @()
  if (Test-Path -LiteralPath $patchDir) {
    $patchFiles = @(Get-ChildItem -LiteralPath $patchDir -Filter '*.patch' -File | Sort-Object Name)
  }
  if ($patchFiles.Count -eq 0) {
    $lines.Add('patches=<none>')
  }

  foreach ($f in ($seen.Keys | Sort-Object)) {
    $rel = $f
    if ($f.StartsWith($RepoRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
      $rel = $f.Substring($RepoRoot.Length).TrimStart('\', '/')
    }
    $rel = $rel.Replace('\', '/')
    $lines.Add($rel + "`0" + (Get-Sha256 $f))
  }

  $text = [string]::Join("`n", $lines)
  $sha = [System.Security.Cryptography.SHA256]::Create()
  try {
    $bytes = [System.Text.Encoding]::UTF8.GetBytes($text)
    $hash = ($sha.ComputeHash($bytes) | ForEach-Object { $_.ToString('x2') }) -join ''
  }
  finally {
    $sha.Dispose()
  }
  return 'v1-' + $hash.Substring(0, 32)
}

if (-not $RepoRoot) {
  $RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
}
$RepoRoot = Get-FullPath $RepoRoot

if (-not $VcpkgRoot) {
  if ($env:VCPKG_ROOT) {
    $VcpkgRoot = $env:VCPKG_ROOT
  }
  elseif (Test-Path -LiteralPath (Join-Path $RepoRoot '.vcpkg\vcpkg.exe')) {
    $VcpkgRoot = Join-Path $RepoRoot '.vcpkg'
  }
  elseif (Test-Path -LiteralPath (Join-Path $env:USERPROFILE 'WorkBuddy\_tools\vcpkg\vcpkg.exe')) {
    # 本机已有的固定提交 vcpkg；依赖仍装进 ASCII WorkRoot，不写它的 installed。
    $VcpkgRoot = Join-Path $env:USERPROFILE 'WorkBuddy\_tools\vcpkg'
  }
  else {
    $VcpkgRoot = Join-Path $RepoRoot '.vcpkg'
  }
}
$VcpkgRoot = Get-FullPath $VcpkgRoot

$managedVcpkg = $VcpkgRoot.StartsWith($RepoRoot.TrimEnd('\') + '\', [System.StringComparison]::OrdinalIgnoreCase)

if (-not $WorkRoot) {
  if ($env:YCN_NATIVE_WORK_ROOT) {
    $WorkRoot = $env:YCN_NATIVE_WORK_ROOT
  }
  elseif ($RepoRoot -match '[^\x00-\x7F]') {
    # vcpkg still rejects some non-ASCII path layouts. Keep its roots ASCII.
    $WorkRoot = Join-Path $env:USERPROFILE 'WorkBuddy\_tools\ycn-hwdecode-20261031'
  }
  else {
    $WorkRoot = Join-Path $RepoRoot '.native-work'
  }
}
$WorkRoot = Get-FullPath $WorkRoot

if (-not $InstallRoot) {
  if ($managedVcpkg) {
    $InstallRoot = Join-Path $VcpkgRoot 'installed'
  }
  else {
    $InstallRoot = Join-Path $WorkRoot 'vcpkg-installed'
  }
}
$InstallRoot = Get-FullPath $InstallRoot

if (-not $BuildDir) { $BuildDir = Join-Path $WorkRoot 'build' }
if (-not $OutDir) { $OutDir = Join-Path $RepoRoot 'winui3\src\Yomori.RdpNative\build\Release' }
$BuildDir = Get-FullPath $BuildDir
$OutDir = Get-FullPath $OutDir

$installGuardRoots = @($RepoRoot, $WorkRoot)
$installInsideAllowed = $false
foreach ($root in $installGuardRoots) {
  $r = (Get-FullPath $root).TrimEnd('\')
  if ($InstallRoot.StartsWith($r + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
    $installInsideAllowed = $true
  }
}
if (-not $installInsideAllowed) {
  throw "InstallRoot 必须位于本仓库或 ASCII WorkRoot 内，绝不能覆盖外部 vcpkg 的 installed：$InstallRoot"
}

if ($PrintCacheKey) {
  Write-Output (Get-NativeCacheKey)
  return
}

$ManifestSource = Join-Path $RepoRoot 'winui3\native-deps'
$ManifestRoot = Join-Path $WorkRoot 'manifest'
$BuildtreesRoot = Join-Path $WorkRoot 'vcpkg-buildtrees'
$PackagesRoot = Join-Path $WorkRoot 'vcpkg-packages'
$DownloadsRoot = Join-Path $WorkRoot 'vcpkg-downloads'
$VcpkgInst = Join-Path $InstallRoot $Triplet
$VerifyTool = Join-Path $RepoRoot 'winui3\tools\verify_native_runtime.py'
$LockFile = Join-Path $ManifestSource 'native-deps.lock.json'
$PatchDir = Join-Path $ManifestSource 'patches'

New-Item -ItemType Directory -Force $WorkRoot | Out-Null
New-Item -ItemType Directory -Force $ManifestRoot | Out-Null

Write-Step '缓存身份'
Write-Host ("vcpkg commit : {0}" -f $PinnedVcpkgCommit)
Write-Host ("triplet      : {0}" -f $Triplet)
Write-Host ("manifest     : {0}" -f $ManifestSource)
Write-Host ("work root    : {0}" -f $WorkRoot)
Write-Host ("install root : {0}" -f $InstallRoot)
Write-Host ("cache key    : {0}" -f (Get-NativeCacheKey))

function Find-Git {
  $git = Get-Command git.exe -ErrorAction SilentlyContinue
  if ($git) { return $git.Source }
  $candidates = @(
    (Join-Path $env:ProgramFiles 'Git\cmd\git.exe'),
    (Join-Path ${env:ProgramFiles(x86)} 'Git\cmd\git.exe')
  )
  foreach ($c in $candidates) { if (Test-Path -LiteralPath $c) { return $c } }
  throw '找不到 git.exe'
}

function Ensure-VcpkgCheckout {
  $git = Find-Git
  $isRepo = Test-Path -LiteralPath (Join-Path $VcpkgRoot '.git')

  if (-not $isRepo) {
    if (-not $managedVcpkg) {
      throw "外部 vcpkg 根不存在或不是 git 仓库：$VcpkgRoot"
    }
    Write-Step "创建本仓库托管的 vcpkg：$VcpkgRoot"
    New-Item -ItemType Directory -Force $VcpkgRoot | Out-Null
    Invoke-BuildCommand 'git.init' $git @('init', $VcpkgRoot)
    Invoke-BuildCommand 'git.add-origin' $git @('-C', $VcpkgRoot, 'remote', 'add', 'origin', 'https://github.com/microsoft/vcpkg.git') -AllowFailure
    if ($LASTEXITCODE -ne 0) {
      Invoke-BuildCommand 'git.set-origin' $git @('-C', $VcpkgRoot, 'remote', 'set-url', 'origin', 'https://github.com/microsoft/vcpkg.git')
    }
    $fetch = @('-C', $VcpkgRoot, 'fetch', '--depth', '1', 'origin', $PinnedVcpkgCommit)
    Invoke-BuildCommand 'git.fetch-pinned' $git $fetch -AllowFailure
    if ($LASTEXITCODE -ne 0) {
      Write-Host '按提交号浅取失败，退回 blobless clone' -ForegroundColor Yellow
      Remove-TreeSafely $VcpkgRoot (Split-Path $VcpkgRoot -Parent)
      Invoke-BuildCommand 'git.clone-blobless' $git @('clone', '--filter=blob:none', '--no-checkout', 'https://github.com/microsoft/vcpkg.git', $VcpkgRoot)
      Invoke-BuildCommand 'git.fetch-after-clone' $git $fetch
    }
    Invoke-BuildCommand 'git.checkout-pinned' $git @('-C', $VcpkgRoot, 'checkout', '--detach', 'FETCH_HEAD')
  }

  $head = Read-VcpkgHead $git
  if ($head -ne $PinnedVcpkgCommit) {
    if (-not $managedVcpkg) {
      throw "外部 vcpkg HEAD=$head，与固定提交 $PinnedVcpkgCommit 不一致。请改用匹配的只读 vcpkg 根，或让它保持原样并使用本仓库托管的 .vcpkg。"
    }
    Write-Step "把本仓库托管的 vcpkg 切到固定提交"
    Invoke-BuildCommand 'git.fetch-pinned' $git @('-C', $VcpkgRoot, 'fetch', '--depth', '1', 'origin', $PinnedVcpkgCommit)
    Invoke-BuildCommand 'git.checkout-pinned' $git @('-C', $VcpkgRoot, 'checkout', '--detach', 'FETCH_HEAD')
    $head = Read-VcpkgHead $git
    if ($head -ne $PinnedVcpkgCommit) { throw "vcpkg HEAD 仍是 $head" }
  }

  Write-Host ("vcpkg HEAD   : {0} (固定提交一致)" -f $head) -ForegroundColor Green
  if (-not (Test-Path -LiteralPath (Join-Path $VcpkgRoot 'ports\freerdp\vcpkg.json'))) {
    throw "vcpkg 里找不到 ports\freerdp：$VcpkgRoot"
  }
}

function Read-VcpkgHead([string]$Git) {
  $lines = @(Invoke-BuildCommand 'git.read-head' $Git @('-C', $VcpkgRoot, 'rev-parse', 'HEAD'))
  if ($lines.Count -ne 1 -or $lines[0] -notmatch '\A[0-9a-f]{40}\z') {
    throw "git rev-parse HEAD 未返回有效提交号（输出 $($lines.Count) 行）"
  }
  return $lines[0]
}

function Ensure-VcpkgExe {
  $exe = Join-Path $VcpkgRoot 'vcpkg.exe'
  if (-not (Test-Path -LiteralPath $exe)) {
    if (-not $managedVcpkg) {
      throw "外部 vcpkg 没有 vcpkg.exe：$exe（不会修改外部安装）"
    }
    Write-Step 'bootstrap vcpkg'
    # Native command output enters PowerShell's success stream. Route it to the
    # host, otherwise Ensure-VcpkgExe returns bootstrap text plus the path and
    # the caller tries to execute the first output line as a program.
    Invoke-BuildCommand 'vcpkg.bootstrap' (Join-Path $VcpkgRoot 'bootstrap-vcpkg.bat') @('-disableMetrics') | Out-Host
  }
  if (-not (Test-Path -LiteralPath $exe)) { throw "bootstrap 后仍找不到 $exe" }
  return $exe
}

function Write-ManifestSnapshot {
  Write-Step "复制 manifest 到 ASCII 工作区：$ManifestRoot"
  Remove-TreeSafely $ManifestRoot $WorkRoot
  Copy-Item -LiteralPath $ManifestSource -Destination $ManifestRoot -Recurse -Force
  if (-not (Test-Path -LiteralPath (Join-Path $ManifestRoot 'vcpkg.json'))) {
    throw "manifest 快照缺少 vcpkg.json：$ManifestRoot"
  }
  $overlayDir = Join-Path $ManifestRoot 'ports\freerdp'
  if (-not (Test-Path -LiteralPath (Join-Path $overlayDir 'portfile.cmake'))) {
    throw "manifest 快照缺少 overlay port：$overlayDir"
  }
  # vcpkg 计算二进制缓存 ABI 哈希时只扫描 port 目录内的文件，不包含上级 ../../patches/*.patch；
  # 将补丁清单与 SHA-256 写入 overlay port 目录，确保补丁变动后绝不误命旧二进制缓存，同时保留 ffmpeg 等重依赖的秒级缓存。
  $stampLines = New-Object System.Collections.Generic.List[string]
  if (Test-Path -LiteralPath $PatchDir) {
    foreach ($pf in (Get-ChildItem -LiteralPath $PatchDir -Filter '*.patch' -File | Sort-Object Name)) {
      $stampLines.Add(("{0}  {1}" -f (Get-Sha256 $pf.FullName), $pf.Name))
    }
  }
  [System.IO.File]::WriteAllText(
    (Join-Path $overlayDir 'ycn-patches.sha256'),
    ([string]::Join("`n", $stampLines) + "`n"),
    (New-Object System.Text.UTF8Encoding($false))
  )
}

function Install-Deps {
  Ensure-VcpkgCheckout
  $vcpkg = Ensure-VcpkgExe
  Write-ManifestSnapshot

  New-Item -ItemType Directory -Force $InstallRoot | Out-Null
  New-Item -ItemType Directory -Force $BuildtreesRoot | Out-Null
  New-Item -ItemType Directory -Force $PackagesRoot | Out-Null
  New-Item -ItemType Directory -Force $DownloadsRoot | Out-Null

  $env:VCPKG_DEFAULT_TRIPLET = $Triplet
  $vcpkgArgs = @(
    'install',
    '--triplet', $Triplet,
    ('--x-install-root=' + $InstallRoot),
    ('--x-buildtrees-root=' + $BuildtreesRoot),
    ('--x-packages-root=' + $PackagesRoot),
    ('--downloads-root=' + $DownloadsRoot),
    ('--overlay-ports=' + (Join-Path $ManifestRoot 'ports')),
    '--clean-after-build'
  )
  if ($DryRun) { $vcpkgArgs += '--dry-run' }

  Write-Step "安装固定依赖：freerdp[client,ffmpeg]:$Triplet"
  Push-Location $ManifestRoot
  try {
    Invoke-BuildCommand 'vcpkg.install' $vcpkg $vcpkgArgs
  }
  finally {
    Pop-Location
  }

  if ($DryRun) {
    Write-Host 'dry-run 完成：manifest / overlay / patch 计划已解析，未安装文件。' -ForegroundColor Green
    return
  }

  foreach ($required in @('lib\freerdp3.lib', 'bin\freerdp3.dll', 'bin\freerdp-client3.dll', 'bin\winpr3.dll', 'include\freerdp3')) {
    if (-not (Test-Path -LiteralPath (Join-Path $VcpkgInst $required))) {
      throw "安装后缺少 $required：$VcpkgInst"
    }
  }
  foreach ($component in @('avcodec', 'avutil', 'swscale', 'swresample')) {
    $matches = @(Get-ChildItem -LiteralPath (Join-Path $VcpkgInst 'bin') -Filter ($component + '-*.dll') -File)
    if ($matches.Count -eq 0) { throw "安装后缺少 FFmpeg 组件 $component-*.dll：$VcpkgInst\bin" }
  }

  Write-Host "依赖安装完成：$VcpkgInst" -ForegroundColor Green
}

function Read-VsWhere([string]$Operation, [string[]]$CommandArguments) {
  $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
  if (Test-Path -LiteralPath $vswhere) {
    $results = @(Invoke-BuildCommand $Operation $vswhere $CommandArguments -AllowFailure)
    if ($LASTEXITCODE -eq 0) { $results | Select-Object -First 1 }
  }
}

function Import-VsDevEnv {
  $vsPath = Read-VsWhere 'vswhere.toolchain-path' @('-latest', '-products', '*', '-requires',
    'Microsoft.VisualStudio.Component.VC.Tools.x86.x64', '-property', 'installationPath')
  if (-not $vsPath) {
    foreach ($candidate in @(
      (Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\2022\BuildTools'),
      (Join-Path ${env:ProgramFiles} 'Microsoft Visual Studio\2022\BuildTools'),
      (Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\2022\Community'),
      (Join-Path ${env:ProgramFiles} 'Microsoft Visual Studio\2022\Community')
    )) {
      if (Test-Path -LiteralPath (Join-Path $candidate 'Common7\Tools\VsDevCmd.bat')) { $vsPath = $candidate; break }
    }
  }
  if (-not $vsPath) { throw '找不到 Visual Studio 2022 C++ 工具链（VsDevCmd.bat）' }

  $devCmd = Join-Path $vsPath 'Common7\Tools\VsDevCmd.bat'
  if (-not (Test-Path -LiteralPath $devCmd)) { throw "找不到 VsDevCmd.bat：$devCmd" }
  Write-Step "导入 VS 环境：$devCmd"
  $lines = Invoke-BuildCommand 'vsdevcmd.import-env' 'cmd.exe' @('/s', '/c', "`"$devCmd`" -arch=amd64 -host_arch=amd64 >nul && set")
  foreach ($line in $lines) {
    if ($line -match '^([^=]+)=(.*)$') {
      $name = $Matches[1]
      $value = $Matches[2]
      Set-Item -Path ('Env:' + $name) -Value $value
    }
  }
}

function Find-CMake {
  $cmd = Get-Command cmake.exe -ErrorAction SilentlyContinue
  if ($cmd) { return $cmd.Source }

  $candidates = New-Object System.Collections.Generic.List[string]
  $vsLatest = Read-VsWhere 'vswhere.cmake-path' @('-latest', '-products', '*', '-property', 'installationPath')
  if ($vsLatest) {
    $candidates.Add((Join-Path $vsLatest 'Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe'))
  }
  foreach ($vsRoot in @(
    (Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\2022\BuildTools'),
    (Join-Path ${env:ProgramFiles} 'Microsoft Visual Studio\2022\BuildTools'),
    (Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\2022\Community'),
    (Join-Path ${env:ProgramFiles} 'Microsoft Visual Studio\2022\Community')
  )) {
    $candidates.Add((Join-Path $vsRoot 'Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe'))
  }
  $vcpkgToolDir = Join-Path $VcpkgRoot 'downloads\tools'
  if (Test-Path -LiteralPath $vcpkgToolDir -PathType Container) {
    try {
      Get-ChildItem -LiteralPath $vcpkgToolDir -Filter 'cmake.exe' -Recurse -File |
        Sort-Object FullName -Descending | ForEach-Object { $candidates.Add($_.FullName) }
    }
    catch {
      [Console]::Error.WriteLine("[native-build] operation=find-cmake.vcpkg-tools error=$($_.Exception.GetType().Name) hresult=$('0x{0:X8}' -f $_.Exception.HResult)")
    }
  }

  foreach ($c in $candidates) {
    if (Test-Path -LiteralPath $c) { return $c }
  }
  throw '找不到 cmake.exe（PATH、VS2022 BuildTools、vcpkg downloads 都没有）'
}

function Find-Python {
  if ($PythonExe) {
    if (-not (Test-Path -LiteralPath $PythonExe)) { throw "指定的 Python 不存在：$PythonExe" }
    return (Get-FullPath $PythonExe)
  }
  $cmd = Get-Command python.exe -ErrorAction SilentlyContinue
  if ($cmd) { return $cmd.Source }
  foreach ($c in @(
    (Join-Path $env:ProgramFiles 'python\python.exe'),
    (Join-Path $env:LOCALAPPDATA 'Programs\Python\Python312\python.exe'),
    (Join-Path $env:LOCALAPPDATA 'Programs\Python\Python311\python.exe')
  )) {
    if (Test-Path -LiteralPath $c) { return $c }
  }
  throw '找不到 python.exe'
}

function Build-Native {
  if (-not (Test-Path -LiteralPath (Join-Path $VcpkgInst 'lib\freerdp3.lib'))) {
    throw "找不到 $VcpkgInst\lib\freerdp3.lib；先运行不带 -SkipInstall 的 build_native.ps1"
  }

  Import-VsDevEnv
  $cmake = Find-CMake
  $python = Find-Python

  if ($Clean) { Remove-TreeSafely $BuildDir $WorkRoot }
  New-Item -ItemType Directory -Force $BuildDir | Out-Null

  Write-Step 'CMake 配置 Yomori.RdpNative'
  $generator = 'Visual Studio 17 2022'
  $vsVersion = Read-VsWhere 'vswhere.toolchain-version' @('-latest', '-products', '*', '-requires',
    'Microsoft.VisualStudio.Component.VC.Tools.x86.x64', '-property', 'installationVersion')
  if ($vsVersion) {
    $major = ([string]$vsVersion).Split('.')[0]
    $helpText = @(Invoke-BuildCommand 'cmake.read-generators' $cmake @('--help'))
    $match = $helpText | Select-String -Pattern ("Visual Studio " + $major + " [0-9]{4}") | Select-Object -First 1
    if (-not $match) { throw "CMake 不支持已安装的 Visual Studio $vsVersion" }
    $generator = [regex]::Match([string]$match, 'Visual Studio [0-9]+ [0-9]{4}').Value
  }
  $configure = @(
    '-S', (Join-Path $RepoRoot 'winui3\src\Yomori.RdpNative'),
    '-B', $BuildDir,
    '-G', $generator,
    '-A', 'x64',
    ('-DVCPKG_INST=' + $VcpkgInst),
    ('-DYCN_VCPKG_COMMIT=' + $PinnedVcpkgCommit),
    ('-DYCN_VCPKG_TRIPLET=' + $Triplet),
    '-DYCN_FREERDP_FEATURES=client;ffmpeg',
    '-DYCN_EXPECTED_FREERDP_VERSION=3.32.0',
    '-DYCN_EXPECTED_FFMPEG_VERSION=9.0.2',
    ('-DYCN_VERIFY_TOOL=' + $VerifyTool),
    ('-DYCN_PYTHON_EXECUTABLE=' + $python)
  )
  Invoke-BuildCommand 'cmake.configure' $cmake $configure

  Write-Step "编译 ycn_rdp.dll（$Configuration / x64）"
  Invoke-BuildCommand 'cmake.build' $cmake @('--build', $BuildDir, '--config', $Configuration, '--parallel')

  Write-Step "复制原生层产物到 $OutDir"
  New-Item -ItemType Directory -Force $OutDir | Out-Null
  $builtDir = Join-Path $BuildDir $Configuration
  Get-ChildItem -LiteralPath $builtDir -Filter '*.dll' -File | ForEach-Object {
    Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $OutDir $_.Name) -Force
  }
  $bridgePdb = Join-Path $builtDir 'ycn_rdp.pdb'
  if (Test-Path -LiteralPath $bridgePdb) {
    Copy-Item -LiteralPath $bridgePdb -Destination (Join-Path $OutDir 'ycn_rdp.pdb') -Force
  } elseif ($Configuration -eq 'Release') {
    throw '缺少与 ycn_rdp.dll 同次构建的 PDB'
  }
  $capSrc = Join-Path $builtDir 'ycn_rdp.capabilities.json'
  if (-not (Test-Path -LiteralPath $capSrc)) { throw "CMake 没有生成 $capSrc" }
  Copy-Item -LiteralPath $capSrc -Destination (Join-Path $OutDir 'ycn_rdp.capabilities.json') -Force

  Write-Step '把 native-deps patch 哈希写入能力信息'
  $patches = @()
  if (Test-Path -LiteralPath $PatchDir) {
    $patches = @(Get-ChildItem -LiteralPath $PatchDir -Filter '*.patch' -File | Sort-Object Name | ForEach-Object {
      [pscustomobject]@{ name = $_.Name; sha256 = (Get-Sha256 $_.FullName) }
    })
  }
  $capPath = Join-Path $OutDir 'ycn_rdp.capabilities.json'
  $cap = Get-Content -LiteralPath $capPath -Raw | ConvertFrom-Json
  $cap | Add-Member -NotePropertyName patches -NotePropertyValue $patches -Force
  $cap | Add-Member -NotePropertyName generated_by -NotePropertyValue 'winui3/tools/build_native.ps1' -Force
  $cap | Add-Member -NotePropertyName cache_key -NotePropertyValue (Get-NativeCacheKey) -Force
  $capJson = $cap | ConvertTo-Json -Depth 16
  [System.IO.File]::WriteAllText($capPath, $capJson + "`n", (New-Object System.Text.UTF8Encoding($false)))

  Write-Step '验证 PE 传递依赖 / FFmpeg 组件 / 硬件解码编译证据 / 干净加载'
  $verifyArgs = @(
    $VerifyTool,
    '--dir', $OutDir,
    '--require-ffmpeg',
    '--expect-hwaccel',
    '--forbid-system-gpu',
    '--allow-vc-runtime-external',
    '--capabilities', $capPath,
    '--lock', $LockFile,
    '--patches-dir', $PatchDir
  )
  if (-not $NoCleanLoad) { $verifyArgs += @('--clean-load', '--expect-ycn-h264-api') }
  Invoke-BuildCommand 'python.verify-native-runtime' $python $verifyArgs

  Write-Host ''
  Write-Host '原生层构建完成：' -ForegroundColor Green
  Write-Host ("  DLL 目录 : {0}" -f $OutDir)
  Write-Host ("  能力信息 : {0}" -f $capPath)
  Write-Host ("  vcpkg    : {0}" -f $VcpkgInst)
}

if ($InstallOnly) {
  Install-Deps
  if ($DryRun) { return }
  Write-Host ''
  Write-Host ("依赖已安装：{0}" -f $VcpkgInst) -ForegroundColor Green
  return
}

if (-not $SkipInstall) {
  Install-Deps
}
if ($DryRun) {
  Write-Host 'dry-run 完成：跳过 CMake 配置、编译和发布验证。' -ForegroundColor Green
  return
}

if (-not (Test-Path -LiteralPath $VerifyTool)) {
  throw "缺少验证工具：$VerifyTool"
}

Build-Native
