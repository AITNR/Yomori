# Keep each invocation's temporary files and build output together.
param(
    [string]$BuildRoot,
    [Parameter(Mandatory)][string]$Name,
    [Parameter(Mandatory)][scriptblock]$Run
)
$ErrorActionPreference = 'Stop'
$custom = $PSBoundParameters.ContainsKey('BuildRoot')
if ($custom) {
    if ([string]::IsNullOrWhiteSpace($BuildRoot)) { throw 'BuildRoot cannot be blank.' }
    $path = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($BuildRoot)
    if ($path -notmatch '^[a-z]:[\\/]' -or [IO.DriveInfo]::new($path).DriveType -eq 'Network' -or
        -not [IO.Directory]::Exists($path)) {
        throw 'BuildRoot must be an existing local directory.'
    }
    $target = Join-Path $path ("$Name-" + [guid]::NewGuid().ToString('N'))
} else {
    $stamp = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
    $target = switch ($Name) {
        'WebDualBrowserChecks'   { Join-Path $env:LOCALAPPDATA "Yomori-LocalChecks/dual-$stamp" }
        'WebInputBrowserChecks'  { Join-Path ([IO.Path]::GetTempPath()) "Yomori-WebInputBrowserChecks/$stamp" }
        'WebPairedBrowserChecks' { Join-Path $env:LOCALAPPDATA "Yomori/tests/paired-web-$stamp" }
        default { throw "Unknown check: $Name" }
    }
}
$archive = (New-Item -ItemType Directory -Path $target).FullName
if ($Name -eq 'WebDualBrowserChecks') { Write-Output "Archive $archive" } else { Write-Output $archive }

$saved = @{}
foreach ($key in 'TEMP','TMP','TMPDIR','http_proxy','https_proxy','DOTNET_CLI_TELEMETRY_OPTOUT',
    'DOTNET_NOLOGO','GOTELEMETRY','YomoriBuildWebMedia','YomoriWebObservationVerified',
    'YomoriWebInputVerified','YOMORI_WEB_DIST','npm_config_cache') {
    $saved[$key] = [Environment]::GetEnvironmentVariable($key)
}
try {
    if ($custom -or $Name -eq 'WebDualBrowserChecks') {
        $env:TEMP = $env:TMP = (New-Item -ItemType Directory -Path "$archive/temp").FullName
        if ($custom) { $env:TMPDIR = $env:TEMP }
    }
    & $Run $archive
} finally {
    foreach ($key in $saved.Keys) {
        Set-Item -LiteralPath "Env:$key" -Value $saved[$key]
    }
}
