# Requires PowerShell 7. Run while Yomori is closed.
param(
    [Parameter(Mandatory)][string]$AppDirectory,
    [Parameter(Mandatory)][string]$Model,
    [string]$Tokenizer,
    [Parameter(Mandatory)][string]$VulkanDirectory
)

$ErrorActionPreference = 'Stop'
$app = (Resolve-Path -LiteralPath $AppDirectory).Path
$runtime = (Resolve-Path -LiteralPath $VulkanDirectory).Path
$weights = (Resolve-Path -LiteralPath $Model).Path
if (!(Test-Path -LiteralPath (Join-Path $app 'Yomori.exe') -PathType Leaf)) {
    throw 'AppDirectory 必须指向包含 Yomori.exe 的目录。'
}
$manifest = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'task_log_model_manifest.json') -Raw | ConvertFrom-Json
$expected = $manifest.files.'model-q4_0.gguf'
if ((Get-FileHash -LiteralPath $weights -Algorithm SHA256).Hash -ne $expected) {
    throw "模型与已验证的 MiniMind3 $($manifest.version) 权重不匹配。"
}
if (!$Tokenizer) { $Tokenizer = Join-Path (Split-Path $weights) 'tokenizer/tokenizer.json' }
$tokenizerPath = (Resolve-Path -LiteralPath $Tokenizer).Path
$expectedTokenizer = $manifest.files.'tokenizer.json'
if ((Get-FileHash -LiteralPath $tokenizerPath -Algorithm SHA256).Hash -ne $expectedTokenizer) {
    throw "分词器与已验证的 MiniMind3 $($manifest.version) 不匹配。"
}

$required = 'llama-server.exe','llama-server-impl.dll','llama-common.dll','llama.dll','mtmd.dll',
    'ggml.dll','ggml-base.dll','ggml-vulkan.dll','ggml-cpu-x64.dll','libomp.dll'
foreach ($name in $required) {
    if (!(Test-Path -LiteralPath (Join-Path $runtime $name) -PathType Leaf)) {
        throw "Vulkan 目录缺少 b12977 运行文件：$name"
    }
}

$destination = Join-Path $app 'assets/task-log-model'
if (Test-Path -LiteralPath $destination) {
    throw "目标目录已存在，请先移走这一份运行包：$destination"
}
$assetRoot = Split-Path $destination
New-Item -ItemType Directory -Path $assetRoot -Force | Out-Null
$stage = Join-Path $assetRoot ('.task-log-model-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $stage | Out-Null
foreach ($name in $required) {
    Copy-Item -LiteralPath (Join-Path $runtime $name) -Destination $stage
}
foreach ($name in 'LICENSE','LICENSE-MIT','LICENSE-LLVM-OpenMP') {
    $license = Join-Path $runtime $name
    if (Test-Path -LiteralPath $license -PathType Leaf) { Copy-Item -LiteralPath $license -Destination $stage }
}
Copy-Item -LiteralPath $weights -Destination (Join-Path $stage 'model-q4_0.gguf')
Copy-Item -LiteralPath $tokenizerPath -Destination (Join-Path $stage 'tokenizer.json')
Move-Item -LiteralPath $stage -Destination $destination
Write-Output $destination
