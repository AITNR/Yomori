# Stage a verified app-local release, never build or fall back to the vendored runtime here.
[CmdletBinding(DefaultParameterSetName='Stage')]
param(
  [Parameter(Mandatory, ParameterSetName='Stage')] [string] $OutDir,
  [Parameter(Mandatory, ParameterSetName='VerifyDir')] [string] $VerifyDir,
  [Parameter(Mandatory, ParameterSetName='VerifyZip')] [string] $VerifyZip,
  [Parameter(Mandatory, ParameterSetName='VerifyDir')]
  [Parameter(Mandatory, ParameterSetName='VerifyZip')] [string] $Manifest,
  [Parameter(ParameterSetName='VerifyDir')]
  [Parameter(ParameterSetName='VerifyZip')] [switch] $VerifyVcRuntime
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$lock = Get-Content -LiteralPath (Join-Path $repo 'winui3/native-deps/rdp-runtime.lock.json') -Raw | ConvertFrom-Json
$names = @(
  'avcodec-63.dll', 'avutil-61.dll', 'cjson.dll', 'freerdp-client3.dll', 'freerdp3.dll',
  'legacy.dll', 'libcrypto-3-x64.dll', 'libssl-3-x64.dll', 'swresample-7.dll', 'swscale-10.dll',
  'winpr3.dll', 'ycn_rdp.dll', 'z.dll'
)
if ($lock.schema -ne 1 -or $lock.arch -cne 'win-x64' -or $lock.bridgeAbi -ne 1 -or
    $lock.version -cnotmatch '\A[0-9]+\.[0-9]+\.[0-9]+-rc\.[0-9]+\z' -or
    $lock.releaseSha256 -cnotmatch '\A[a-f0-9]{64}\z' -or
    $lock.validatorAbiWindowsSha256 -cnotmatch '\A[a-f0-9]{64}\z' -or
    $lock.validatorAbiSha256 -cnotmatch '\A[a-f0-9]{64}\z' -or
    $lock.validatorSha256 -cnotmatch '\A[a-f0-9]{64}\z' -or
    $lock.validatorCommit -cnotmatch '\A[a-f0-9]{40}\z' -or
    $lock.producerCommit -cnotmatch '\A[a-f0-9]{40}\z') {
  throw '共享 FreeRDP 锁文件格式错误'
}

function Assert-Sha([string] $Path, [string] $Expected) {
  if (-not (Test-Path -LiteralPath $Path -PathType Leaf) -or
      (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -ine $Expected) {
    throw "共享 FreeRDP 文件缺失或摘要不符：$Path"
  }
}

if ($PSCmdlet.ParameterSetName -ne 'Stage') {
  $expected = Get-Content -LiteralPath $Manifest -Raw | ConvertFrom-Json -AsHashtable
  if ($expected.version -cne $lock.version -or $expected.releaseSha256 -cne $lock.releaseSha256 -or
      $expected.producerCommit -cne $lock.producerCommit -or
      $expected.files.Count -ne $names.Count -or (Compare-Object $names @($expected.files.Keys))) {
    throw '共享 FreeRDP 文件清单与发布锁不符'
  }
  # 共享包保持原始 13 个 DLL，只有 Yomori 最终交付物需要额外核对本地 CRT。
  if ($VerifyVcRuntime) {
    $crt = Get-Content -LiteralPath (Join-Path $repo 'winui3/native-deps/vc-runtime.lock.json') -Raw | ConvertFrom-Json -AsHashtable
    foreach ($name in 'msvcp140.dll', 'vcruntime140.dll', 'vcruntime140_1.dll') {
      $names += $name
      $expected.files[$name] = $crt.files[$name]
    }
  }
  if ($PSCmdlet.ParameterSetName -eq 'VerifyDir') {
    foreach ($name in $names) { Assert-Sha (Join-Path $VerifyDir $name) $expected.files[$name] }
    if ($VerifyVcRuntime) {
      foreach ($name in $crt.files.Keys) {
        $path = (Resolve-Path -LiteralPath (Join-Path $VerifyDir $name)).Path
        $version = [Diagnostics.FileVersionInfo]::GetVersionInfo($path).FileVersionRaw
        if ($version -ne [version]$crt.version) { throw "VC++ 运行库版本不符：$path ($version)" }
      }
    }
  } else {
    $zip = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $VerifyZip).Path)
    try {
      $app = @($zip.Entries | Where-Object {
        $_.FullName -cmatch '\A(?:[^/]+/)?Yomori\.exe\z'
      })
      if ($app.Count -ne 1) { throw '便携包缺少唯一的 Yomori.exe' }
      $prefix = $app[0].FullName.Substring(0, $app[0].FullName.Length - $app[0].Name.Length)
      foreach ($name in $names) {
        $found = @($zip.Entries | Where-Object { $_.FullName -ieq "$prefix$name" })
        if ($found.Count -ne 1) { throw "便携包缺少唯一的共享 DLL：$name" }
        $stream = $found[0].Open()
        try {
          $value = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream))
          if ($value -ine $expected.files[$name]) { throw "便携包 DLL 摘要不符：$name" }
        } finally { $stream.Dispose() }
      }
    } finally { $zip.Dispose() }
  }
  Write-Host "已验证 $($names.Count) 个运行库 DLL，FreeRDP $($lock.version)"
  return
}

if ($env:GITHUB_ACTIONS -ne 'true' -or -not $env:RUNNER_TEMP -or $env:RUNNER_ARCH -ne 'X64' -or
    $env:RUNNER_OS -ne 'Windows') {
  throw '共享 FreeRDP 仅在 Windows x64 GitHub Actions 作业中准备'
}
$OutDir = [IO.Path]::GetFullPath($OutDir, $repo)
if (-not $OutDir.StartsWith($repo.TrimEnd('\', '/') + '\', [StringComparison]::OrdinalIgnoreCase)) {
  throw '共享 FreeRDP 暂存目录必须在当前 Git 工作区内'
}

$work = Join-Path $env:RUNNER_TEMP ('rdp-runtime-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
$asset = "rdp-runtime-$($lock.version)-win-x64.zip"
$bundle = Join-Path $work $asset
$tool = Join-Path $work 'runtime.py'
$abiLock = Join-Path $work 'abi-lock.json'
Invoke-WebRequest -Uri "https://github.com/Yomori-core/rdp-runtime/releases/download/v$($lock.version)/$asset" -OutFile $bundle -MaximumRetryCount 3
Assert-Sha $bundle $lock.releaseSha256
Invoke-WebRequest -Uri "https://raw.githubusercontent.com/Yomori-core/rdp-runtime/$($lock.validatorCommit)/runtime.py" -OutFile $tool -MaximumRetryCount 3
Assert-Sha $tool $lock.validatorSha256
Invoke-WebRequest -Uri "https://raw.githubusercontent.com/Yomori-core/rdp-runtime/$($lock.validatorCommit)/abi-lock.json" -OutFile $abiLock -MaximumRetryCount 3
Assert-Sha $abiLock $lock.validatorAbiSha256
# The official Windows producer archived its CRLF checkout; the validator compares ABI locks byte-for-byte.
$utf8 = [Text.UTF8Encoding]::new($false, $true)
$lf = [string][char]10
$crlf = [string][char]13 + $lf
$canonical = [IO.File]::ReadAllText($abiLock, $utf8)
[IO.File]::WriteAllText($abiLock, $canonical.Replace($crlf, $lf).Replace($lf, $crlf), $utf8)
Assert-Sha $abiLock $lock.validatorAbiWindowsSha256
python -B $tool stage --bundle $bundle --sha256 $lock.releaseSha256 --layout yomori --out $OutDir
if ($LASTEXITCODE -ne 0) { throw '共享 FreeRDP ABI 或构建来源校验失败；不回退本地编译' }
python -B $tool verify-stage --bundle $bundle --sha256 $lock.releaseSha256 --layout yomori --out $OutDir
if ($LASTEXITCODE -ne 0) { throw '共享 FreeRDP 暂存文件与发布包不一致' }

# Retain Yomori's verification of branch patch digests, imports and isolated loading.
python -B (Join-Path $PSScriptRoot 'verify_native_runtime.py') --dir $OutDir '--require-ffmpeg' '--expect-hwaccel' '--expect-ycn-h264-api' '--forbid-system-gpu' '--allow-vc-runtime-external' '--clean-load' --capabilities (Join-Path $OutDir 'ycn_rdp.capabilities.json') --lock (Join-Path $repo 'winui3/native-deps/native-deps.lock.json') --patches-dir (Join-Path $repo 'winui3/native-deps/patches')
if ($LASTEXITCODE -ne 0) { throw '共享 FreeRDP 与当前分支原生补丁不兼容' }
python -B (Join-Path $repo 'winui3/tests/native_decode_checks.py') --dll (Join-Path $OutDir 'ycn_rdp.dll') --policy 2
if ($LASTEXITCODE -ne 0) { throw '共享 FreeRDP 桥接 ABI 冒烟失败' }
python -B (Join-Path $repo 'winui3/tests/h264_decode_probe.py') --dll (Join-Path $OutDir 'freerdp3.dll')
if ($LASTEXITCODE -ne 0) { throw '共享 FreeRDP 软件解码冒烟失败' }

$hashes = [ordered]@{}
$dlls = @(Get-ChildItem -LiteralPath $OutDir -Filter '*.dll' -File | ForEach-Object Name)
if ($dlls.Count -ne $names.Count -or (Compare-Object $names $dlls)) {
  throw '共享 FreeRDP 发布包的 DLL 集合不符'
}
foreach ($name in $names) {
  $hashes[$name] = (Get-FileHash -LiteralPath (Join-Path $OutDir $name) -Algorithm SHA256).Hash.ToLowerInvariant()
}
[ordered]@{
  version = $lock.version
  releaseSha256 = $lock.releaseSha256
  producerCommit = $lock.producerCommit
  files = $hashes
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $OutDir 'shared-rdp-files.json') -Encoding utf8
