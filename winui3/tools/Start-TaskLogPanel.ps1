param(
    [Parameter(Mandatory)][string]$SourceLog,
    [Parameter(Mandatory)][string]$ProjectLabels,
    [Parameter(Mandatory)][string]$PanelLog,
    [string]$BundleDirectory,
    [string]$Python,
    [string]$VulkanServer,
    [switch]$Once
)

$ErrorActionPreference = 'Stop'
$experiments = Join-Path $env:LOCALAPPDATA 'Yomori/log-model-experiments'
if (!$BundleDirectory) { $BundleDirectory = Join-Path $experiments 'universal-v27/panel-revision' }
if (!$Python) { $Python = Join-Path $experiments 'venv-cuda128/Scripts/python.exe' }
if (!$VulkanServer) { $VulkanServer = Join-Path $experiments 'universal-v14/llama-vulkan/llama-server.exe' }

$bridge = Join-Path $BundleDirectory 'live_panel.py'
foreach ($required in $bridge, $Python, $VulkanServer, $ProjectLabels) {
    if (!(Test-Path -LiteralPath $required -PathType Leaf)) {
        throw "找不到任务日志助手所需的文件：$required"
    }
}

$arguments = @('-B', $bridge, '--log', $SourceLog, '--labels', $ProjectLabels,
    '--server', $VulkanServer, '--out', $PanelLog)
if ($Once) { $arguments += '--once' }

$start = [Diagnostics.ProcessStartInfo]::new()
$start.FileName = $Python
$start.UseShellExecute = $false
$start.Environment['HF_HUB_OFFLINE'] = '1'
$start.Environment['TRANSFORMERS_OFFLINE'] = '1'
$start.Environment['PYTHONUTF8'] = '1'
foreach ($argument in $arguments) {
    $start.ArgumentList.Add($argument)
}
$process = [Diagnostics.Process]::Start($start)
try {
    $process.WaitForExit()
    exit $process.ExitCode
}
finally {
    $process.Dispose()
}
