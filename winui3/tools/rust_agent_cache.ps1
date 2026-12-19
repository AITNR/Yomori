[CmdletBinding()]
param(
  [Parameter(Mandatory)][ValidateSet('Prepare', 'Restore', 'Stage')][string]$Mode,
  [string]$Key,
  [string]$AgentDir = 'winui3/agent-rs/target/release'
)
$ErrorActionPreference = 'Stop'
$schema = 'yomori-agent-release-v1'
$cacheDir = Join-Path $env:RUNNER_TEMP $schema
$agentNames = @('yomori-agent.exe', 'yomori_agent.pdb')

function Get-AgentCacheKey {
  if (!$env:ImageOS -or !$env:ImageVersion -or $env:RUNNER_ARCH -ne 'X64') {
    throw 'Missing hosted Windows x64 image identity'
  }
  # Refuse untracked compiler overrides rather than accidentally reusing another binary.
  foreach ($name in 'RUSTC', 'RUSTC_WRAPPER', 'RUSTC_WORKSPACE_WRAPPER', 'RUSTFLAGS', 'CARGO_ENCODED_RUSTFLAGS',
                    'CARGO_TARGET_DIR', 'CARGO_BUILD_TARGET', 'CARGO_BUILD_RUSTFLAGS',
                    'CARGO_TARGET_X86_64_PC_WINDOWS_MSVC_RUSTFLAGS', 'CARGO_TARGET_X86_64_PC_WINDOWS_MSVC_LINKER',
                    'RUSTC_BOOTSTRAP', 'CC', 'CXX', 'CFLAGS', 'CXXFLAGS', 'LINK') {
    if ([Environment]::GetEnvironmentVariable($name)) { throw "Unsupported build override: $name" }
  }
  $cargoOverrides = @(Get-ChildItem Env: | Where-Object { $_.Name -match '^(CARGO_PROFILE_|CARGO_BUILD_RUSTC|CARGO_TARGET_.*_(LINKER|RUSTFLAGS)|CARGO_SOURCE_|CARGO_REGISTRIES_|RUSTC_LOG)' })
  if ($cargoOverrides.Count) { throw 'External Cargo compiler, profile, or source configuration present' }
  $cargoHome = if ($env:CARGO_HOME) { $env:CARGO_HOME } else { Join-Path $env:USERPROFILE '.cargo' }
  foreach ($config in 'config', 'config.toml') {
    if (Test-Path -LiteralPath (Join-Path $cargoHome $config) -PathType Leaf) { throw 'External Cargo configuration present' }
    for ($parent = (Get-Item -LiteralPath $PWD.Path).Parent; $null -ne $parent; $parent = $parent.Parent) {
      if (Test-Path -LiteralPath (Join-Path $parent.FullName ".cargo/$config") -PathType Leaf) { throw 'Ancestor Cargo configuration present' }
    }
  }

  $manifest = 'winui3/agent-rs/Cargo.toml'
  $metadataText = & cargo metadata --locked --no-deps --format-version 1 --manifest-path $manifest
  if ($LASTEXITCODE -ne 0) { throw 'Cargo input metadata unavailable' }
  $meta = $metadataText | ConvertFrom-Json
  if (@($meta.packages).Count -ne 1 -or $meta.packages[0].name -ne 'yomori-agent' -or
      @($meta.packages[0].targets | Where-Object { $_.kind -contains 'custom-build' }).Count -or
      @($meta.packages[0].dependencies | Where-Object { $_.path -or $_.source -ne 'registry+https://github.com/rust-lang/crates.io-index' }).Count) {
    throw 'Cargo workspace, external path, or build script needs cache review'
  }
  $lock = Get-Content -LiteralPath 'winui3/agent-rs/Cargo.lock' -Raw
  foreach ($source in [regex]::Matches($lock, '(?m)^source\s*=\s*"([^"]+)"')) {
    if ($source.Groups[1].Value -ne 'registry+https://github.com/rust-lang/crates.io-index') { throw 'Nonstandard Cargo lock source' }
  }

  # Git tree covers all tracked agent files, but never target/ or WinUI outputs.
  $inputs = @('winui3/agent-rs', '.cargo', 'winui3/.cargo', 'Cargo.toml', 'Cargo.lock', 'rust-toolchain', 'rust-toolchain.toml',
              'winui3/rust-toolchain', 'winui3/rust-toolchain.toml', '.github/workflows/build.yml',
              'winui3/tools/rust_agent_cache.ps1', 'winui3/tools/verify_native_symbols.py')
  $sourceStamp = & git ls-tree -r HEAD -- @inputs
  if ($LASTEXITCODE -ne 0 -or @($sourceStamp).Count -lt 10) { throw 'Tracked Rust inputs unavailable' }
  $changed = & git status --porcelain --untracked-files=normal -- @inputs
  if ($LASTEXITCODE -ne 0 -or $changed) { throw 'Agent source inputs are not a clean Git tree' }

  $rust = & rustc -vV
  if ($LASTEXITCODE -ne 0 -or $rust -notcontains 'host: x86_64-pc-windows-msvc') { throw 'Unexpected Rust target' }
  $cargo = & cargo --version
  if ($LASTEXITCODE -ne 0) { throw 'Cargo version unavailable' }
  $toolchain = & rustup show active-toolchain
  if ($LASTEXITCODE -ne 0) { throw 'Rust toolchain identity unavailable' }

  $programFilesX86 = [Environment]::GetEnvironmentVariable('ProgramFiles(x86)')
  $vswhere = Join-Path $programFilesX86 'Microsoft Visual Studio/Installer/vswhere.exe'
  $storesText = & $vswhere -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -format json
  if ($LASTEXITCODE -ne 0) { throw 'MSVC installation identity unavailable' }
  $stores = $storesText | ConvertFrom-Json
  $msvc = @(foreach ($store in $stores | Sort-Object installationVersion, installationPath) {
    foreach ($set in Get-ChildItem -LiteralPath (Join-Path $store.installationPath 'VC/Tools/MSVC') -Directory | Sort-Object Name) {
      foreach ($tool in 'link.exe', 'cl.exe', 'lib.exe') {
        $p = Join-Path $set.FullName "bin/Hostx64/x64/$tool"
        if (!(Test-Path -LiteralPath $p -PathType Leaf)) { throw 'MSVC x64 tools incomplete' }
        "$($store.installationVersion)/$($set.Name)/$tool/$((Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash)"
      }
    }
  })
  if ($msvc.Count -lt 3) { throw 'No MSVC x64 toolchain identified' }
  $sdkPath = Join-Path $programFilesX86 'Windows Kits/10/Lib'
  $sdks = @(Get-ChildItem -LiteralPath $sdkPath -Directory | Sort-Object Name | ForEach-Object { $_.Name })
  if (!$sdks.Count) { throw 'No Windows SDK library version identified' }
  $profile = 'cargo build --locked --release; x86_64-pc-windows-msvc; configuration from tracked inputs'
  $envStamp = @(foreach ($key in 'PATH', 'INCLUDE', 'LIB', 'LIBPATH', 'VCToolsVersion', 'WindowsSDKVersion', 'WindowsSdkDir', 'CARGO_HOME', 'RUSTUP_HOME') {
    "$key=$([Environment]::GetEnvironmentVariable($key))"
  })
  $stamp = ConvertTo-Json -Compress -Depth 8 -InputObject @($schema, $env:GITHUB_REPOSITORY, $env:GITHUB_REF, $env:ImageOS,
    $env:ImageVersion, $env:RUNNER_ARCH, $profile, $rust, $cargo, $toolchain, $msvc, $sdks, $envStamp, $sourceStamp)
  $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($stamp))).ToLowerInvariant()
  return "$schema-$digest"
}

function Assert-AgentFiles([string]$Directory) {
  $exe = Join-Path $Directory $agentNames[0]
  $pdb = Join-Path $Directory $agentNames[1]
  if (!(Test-Path -LiteralPath $exe -PathType Leaf) -or !(Test-Path -LiteralPath $pdb -PathType Leaf)) { throw 'Agent EXE or PDB missing' }
  foreach ($path in $exe, $pdb) {
    $item = Get-Item -LiteralPath $path -Force
    if (($item.Attributes -band [IO.FileAttributes]::ReparsePoint) -or $item.Length -gt 64MB) {
      throw 'Invalid agent payload file type or size'
    }
  }
  $data = [IO.File]::ReadAllBytes($exe)
  if ($data.Length -lt 128 -or $data.Length -gt 5MB -or $data[0] -ne 0x4d -or $data[1] -ne 0x5a) {
    throw 'Invalid Rust agent size or DOS signature'
  }
  $pe = [BitConverter]::ToInt32($data, 0x3c)
  if ($pe -lt 64 -or $pe -gt $data.Length - 96 -or [BitConverter]::ToUInt32($data, $pe) -ne 0x4550 -or
      [BitConverter]::ToUInt16($data, $pe + 4) -ne 0x8664 -or [BitConverter]::ToUInt16($data, $pe + 92) -ne 2) {
    throw 'Release agent is not a Windows x64 GUI PE'
  }
  & python winui3/tools/verify_native_symbols.py $exe $pdb | Out-Host
  if ($LASTEXITCODE -ne 0) { throw 'Agent symbols do not match executable' }
}

switch ($Mode) {
  'Prepare' {
    try {
      $fingerprint = Get-AgentCacheKey
      "key=$fingerprint" >> $env:GITHUB_OUTPUT
      Write-Host "RUST_AGENT_CACHE_KEY=$fingerprint"
    } catch {
      Write-Host "::warning::Rust Agent cache ineligible; will build normally: $($_.Exception.Message)"
    }
  }
  'Restore' {
    try {
      if ($Key -notmatch '^yomori-agent-release-v1-[a-f0-9]{64}$') { throw 'Invalid expected key' }
      $manifest = Get-Content -LiteralPath (Join-Path $cacheDir 'manifest.json') -Raw | ConvertFrom-Json -AsHashtable
      if ($manifest.key -ne $Key -or @($manifest.files.Keys).Count -ne $agentNames.Count) { throw 'Cache manifest or key mismatch' }
      foreach ($name in $agentNames) {
        $path = Join-Path $cacheDir $name
        if (!(Test-Path -LiteralPath $path -PathType Leaf) -or (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $manifest.files[$name]) {
          throw "Cache byte hash differs: $name"
        }
      }
      Assert-AgentFiles $cacheDir
      New-Item -ItemType Directory -Path $AgentDir -Force | Out-Null
      foreach ($name in $agentNames) { Copy-Item -LiteralPath (Join-Path $cacheDir $name) -Destination (Join-Path $AgentDir $name) -Force }
      return $true
    } catch {
      Write-Host "::warning::Rust Agent cache rejected; will build normally: $($_.Exception.Message)"
      return $false
    }
  }
  'Stage' {
    if ($Key -notmatch '^yomori-agent-release-v1-[a-f0-9]{64}$') { throw 'Invalid cache key' }
    Assert-AgentFiles $AgentDir
    New-Item -ItemType Directory -Path $cacheDir -Force | Out-Null
    $hashes = [ordered]@{}
    foreach ($name in $agentNames) {
      $path = Join-Path $cacheDir $name
      Copy-Item -LiteralPath (Join-Path $AgentDir $name) -Destination $path -Force
      $hashes[$name]=(Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
    }
    @{key=$Key; files=$hashes} | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $cacheDir 'manifest.json') -Encoding utf8
  }
}
