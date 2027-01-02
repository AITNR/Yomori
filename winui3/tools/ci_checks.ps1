# No ci-build / ci-publish / agent target inputs. Only this lane writes the test project outputs.
$ErrorActionPreference = 'Stop'
# The parallel publish lane owns the server/client outputs. Check only sources here.
python -B winui3/tests/test_modular_host_delivery.py
if ($LASTEXITCODE -ne 0) { throw '独立工作区交付前检查失败' }

$env:YOMORI_TASK_LOG_PACKAGE_TEST_DIR = Join-Path $env:RUNNER_TEMP 'task-log-model-preview-20261213'
New-Item -ItemType Directory -Force -Path $env:YOMORI_TASK_LOG_PACKAGE_TEST_DIR | Out-Null
$release = 'https://github.com/AITNR/Yomori/releases/download/task-log-model-preview-20261213'
foreach ($name in 'yomori-minimind3-q4_0-preview-20261213.zip', 'yomori-vulkan-int8-preview-20261213.zip') {
    $path = Join-Path $env:YOMORI_TASK_LOG_PACKAGE_TEST_DIR $name
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) {
        Invoke-WebRequest -Uri "$release/$name" -OutFile "$path.download" -MaximumRetryCount 2
        Move-Item -LiteralPath "$path.download" -Destination $path
    }
}

foreach ($project in @(
    'DailyOrchestrationChecks', 'RunnerMemoryChecks', 'DiagnosticChecks', 'HomeBannerPickerChecks',
    'Yomori.LogChecks', 'DecodeChecks', 'ProcessHelperChecks', 'NotificationChecks', 'AgentWindowChecks',
    'WorkspaceLaunchStoreChecks', 'StartupRoutingChecks',
    'WorkspaceFrameReaderChecks', 'WorkspaceDelegationChecks', 'WorkspaceSkyConsoleChecks',
    'WorkspaceLiveControlChecks', 'WorkspaceLiveWindowChecks', 'WorkspaceDesktopChecks',
    'HostLiveControlChecks', 'WorkspaceMirrorCredentialChecks'
)) {
    Write-Host "开始回归：$project"
    $timer = [Diagnostics.Stopwatch]::StartNew()
    dotnet run --project "winui3/tests/$project/$project.csproj" --configuration Release
    if ($LASTEXITCODE -ne 0) { throw "$project 回归失败（exit $LASTEXITCODE）" }
    Write-Host ("{0}: {1:N1}s" -f $project, $timer.Elapsed.TotalSeconds)
}

# Compile the reader only in this process, so the VS developer shell cannot alter the other lanes.
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
$vsRoot = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if ($LASTEXITCODE -ne 0 -or -not $vsRoot) { throw '未找到 Visual C++ 工具链' }
& (Join-Path $vsRoot 'Common7\Tools\Launch-VsDevShell.ps1') -Arch amd64 -HostArch amd64 -SkipAutomaticLocation | Out-Null
$scratch = Join-Path $env:RUNNER_TEMP ('window-pipe-check-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $scratch | Out-Null
$obj = Join-Path $scratch 'window_pipe_checks.obj'
$exe = Join-Path $scratch 'window_pipe_checks.exe'
& cl.exe /nologo /std:c++17 /EHsc /W4 "/Fo$obj" "/Fe$exe" winui3/tests/window_pipe_checks.cpp /link dxgi.lib d3d11.lib
if ($LASTEXITCODE -ne 0) { throw "C++ 取帧读者回归编译失败，退出码 $LASTEXITCODE" }
& $exe
if ($LASTEXITCODE -ne 0) { throw "C++ 取帧读者回归失败，退出码 $LASTEXITCODE" }
$reader = Join-Path $env:RUNNER_TEMP 'window_video_reader.exe'
& cl.exe /nologo /std:c++17 /EHsc /W4 /O2 /MT "/Fo$scratch\window_video_reader.obj" "/Fe$reader" winui3/tests/window_video_reader.cpp /link dxgi.lib d3d11.lib
if ($LASTEXITCODE -ne 0) { throw '窗口视频像素读者编译失败' }
& $reader --self-test
if ($LASTEXITCODE -ne 0) { throw '窗口视频像素标记回归失败' }

# 用动态 CRT 复现发布包的加载顺序。只在解压后的测试副本里运行。
$crtProbe = Join-Path $env:RUNNER_TEMP 'vc_runtime_smoke.exe'
$crtObject = Join-Path $scratch 'vc_runtime_smoke.obj'
& cl.exe /nologo /std:c++17 /EHsc /W4 /O2 /MD "/Fo$crtObject" "/Fe$crtProbe" winui3/tests/vc_runtime_smoke.cpp
if ($LASTEXITCODE -ne 0) { throw 'VC++ 运行库加锁测试编译失败' }
