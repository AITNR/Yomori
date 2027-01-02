# No ci-build / ci-publish / agent target inputs. Only this lane writes the test project outputs.
$ErrorActionPreference = 'Stop'
# The parallel publish lane owns the server/client outputs. Check only sources here.
python -B winui3/tests/test_modular_host_delivery.py
if ($LASTEXITCODE -ne 0) { throw '原版 WinUI 与独立后台交付前检查失败' }

# ci.yml discovers test_modular_*.py separately. Run the other offline regressions here.
# Nested suites do not have __init__.py and are invisible to top-level discovery.
$offline = @(
    'OriginalUiStartupChecks/check_frontend_wiring.py',
    'OriginalUiStartupChecks/test_original_wizard.py',
    'OriginalChannelsChecks/test_channels.py',
    'OriginalUiShellChecks/check_shell.py',
    'HostSessionChecks/test_session_contract.py',
    'HostMigrationChecks/test_migration_contract.py',
    'HostOriginalSettingsChecks/check_settings.py',
    'test_run_control.py',
    'test_legacy_main_viewmodel_boundary.py',
    'test_workspace_rollback.py', 'test_workspace_media_rollback.py'
)
# Some source-only checks have their own directory but no .csproj. Run each once,
# including new nested fixtures that match the existing naming convention.
foreach ($folder in Get-ChildItem -LiteralPath winui3/tests -Directory) {
    if ($folder.Name -notmatch '^(Original|Host|RunControl).*Checks$') { continue }
    foreach ($file in Get-ChildItem -LiteralPath $folder.FullName -File -Filter '*.py') {
        if ($file.Name -notmatch '^(test|check)_') { continue }
        $name = "$($folder.Name)/$($file.Name)"
        if ($name -notin $offline) { $offline += $name }
    }
}
# Collect in the same mode as the commands below. Only those commands run the tests.
foreach ($entry in $offline) {
    python -X utf8 -B winui3/tools/ci_offline_guard.py "winui3/tests/$entry"
    if ($LASTEXITCODE -ne 0) { throw "$entry 用例收集失败（exit $LASTEXITCODE）" }
}
python -X utf8 -B winui3/tools/ci_offline_guard.py winui3/tests --pattern 'test_original_*.py'
if ($LASTEXITCODE -ne 0) { throw "原版界面用例收集失败（exit $LASTEXITCODE）" }

foreach ($suite in $offline) {
    python -X utf8 -B "winui3/tests/$suite"
    if ($LASTEXITCODE -ne 0) { throw "$suite 回归失败（exit $LASTEXITCODE）" }
}
python -X utf8 -B -m unittest discover -s winui3/tests -p 'test_original_*.py'
if ($LASTEXITCODE -ne 0) { throw "原版界面回归失败（exit $LASTEXITCODE）" }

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
    'WorkspaceLaunchStoreChecks', 'StartupRoutingChecks', 'OriginalUiStartupChecks',
    'HostSessionChecks', 'HostMigrationChecks', 'OriginalSkyChecks', 'OriginalUiShellChecks',
    'OriginalQueueMappingChecks',
    'HostProxyJournalChecks',
    'HostNoticeMatrixChecks',
    'OriginalA18Checks',
    'OriginalTrayControlChecks', 'OriginalTrayStartChecks', 'OriginalGraphicsInviteChecks', 'OriginalStepPermissionsChecks',
    'OriginalOperationHistoryChecks', 'OriginalHistoryParityChecks',
    'HostShutdownChecks', 'HostHistoryChecks', 'HostTaskEditorChecks', 'HostPlanApprovalChecks', 'RunControlChecks',
    'WorkspaceFrameReaderChecks', 'WorkspaceDelegationChecks', 'WorkspaceSkyConsoleChecks',
    'OriginalLocalPauseChecks',
    'WorkspaceLiveControlChecks', 'WorkspaceLiveWindowChecks', 'WorkspaceDesktopChecks',
    'HostLiveControlChecks', 'WorkspaceMirrorCredentialChecks'
)) {
    Write-Host "开始回归：$project"
    $timer = [Diagnostics.Stopwatch]::StartNew()
    if ($project -eq 'HostSessionChecks') {
        $sessionScratch = Join-Path ([IO.Path]::GetFullPath($env:RUNNER_TEMP)) ('host-session-' + [Guid]::NewGuid().ToString('N'))
        dotnet run --project "winui3/tests/$project/$project.csproj" --configuration Release -- $sessionScratch
    } else {
        dotnet run --project "winui3/tests/$project/$project.csproj" --configuration Release
    }
    if ($LASTEXITCODE -ne 0) { throw "$project 回归失败（exit $LASTEXITCODE）" }
    if ($project -eq 'HostMigrationChecks') {
        # The checks project links the production migration code and uses its friend assembly name.
        $checksDll = 'winui3/tests/HostMigrationChecks/bin/Release/net8.0-windows/Yomori.Host.dll'
        if (!(Test-Path -LiteralPath $checksDll -PathType Leaf)) { throw '缺少已构建的迁移检查程序集' }
        python -X utf8 -B winui3/tests/test_original_bundle_metadata.py --checks $checksDll
        if ($LASTEXITCODE -ne 0) { throw "离线回退单文件包检查失败（exit $LASTEXITCODE）" }
    }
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
