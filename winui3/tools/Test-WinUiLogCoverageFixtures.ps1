# Run the syntax gate against isolated fixture source. No fixture is compiled.
[CmdletBinding()]
param([string] $RoslynDirectory)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$gate = Join-Path $PSScriptRoot 'Test-WinUiLogCoverage.ps1'
$temp = (Get-Item -LiteralPath ([IO.Path]::GetTempPath())).FullName.TrimEnd([IO.Path]::DirectorySeparatorChar)
$fixture = Join-Path $temp ('Yomori-Catch-Review-' + [Guid]::NewGuid().ToString('N'))
$fixtureApp = Join-Path $fixture 'winui3/src/Yomori.App'
$fixtureTools = Join-Path $fixture 'winui3/tools'
$catalog = Join-Path $fixtureTools 'winui-catch-review.json'
$report = Join-Path $fixture 'audit.json'
$program = Join-Path $fixtureApp 'Fixture.cs'
$checks = @{}
if ($RoslynDirectory) { $checks.RoslynDirectory = $RoslynDirectory }

function Assert-Case([bool] $Condition, [string] $Description) {
    if (!$Condition) { throw "Fixture failed: $Description" }
}

try {
    New-Item -ItemType Directory -Path $fixtureApp,$fixtureTools | Out-Null
    $code = @'
namespace Fixture;
static class Handler
{
    static void Direct() { try {} catch { FailureLog.Write("fixture.direct"); } }
    static void Nested() { try {} catch { try {} catch { FailureLog.Write("fixture.inner"); } } }
    static void Lambda() { try {} catch { System.Action unused = () => FailureLog.Write("fixture.lambda"); } }
    static void Local() { try {} catch { void Unused() { FailureLog.Write("fixture.local"); } } }
    static void Comment() { try {} catch { /* FailureLog.Write("fixture.comment"); */ } }
    static void Timestamped() { try {} catch { FailureLog.WriteAt(default, "fixture.at"); } }
    static void Delegated() { try {} catch { Report(); } }
    static void Report() { FailureLog.Write("fixture.verified-sink"); }
}
'@
    Set-Content -LiteralPath $program -Value $code -Encoding utf8NoBOM
    $ledger = [ordered]@{
        minimumObservedPercent=98; directTargetPercent=98; directBaseline=@{count=3;total=8}; groups=@(); catches=@()
    }
    function Save-Catalog {
        $ledger | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $catalog -Encoding utf8NoBOM
    }
    function Inspect([switch] $Verify) {
        & $gate -Root $fixture -JsonReport $report -Check:$Verify @checks 3>$null
        Get-Content -Raw -Encoding UTF8 -LiteralPath $report | ConvertFrom-Json
    }
    Save-Catalog
    $first = Inspect
    Assert-Case ($first.total -eq 8 -and $first.counts.direct -eq 3 -and $first.counts.unknown -eq 5) 'only own catch calls count'
    $ledger.groups = @(
        @{id='normal';kind='normal';reason='Synthetic expected fallback';evidence=@()},
        @{id='delegate';kind='propagated';reason='Synthetic verified reporting';evidence=@(
            @{file='Fixture.cs';marker='FailureLog.Write("fixture.verified-sink")'}
        )}
    )
    $ledger.catches = @($first.details | ForEach-Object {
        @{hash=$_.hash;count=1;file=$_.file;member=$_.member;group=$(if ($_.member -eq 'Delegated') { 'delegate' } else { 'normal' })}
    })
    Save-Catalog
    $reviewed = Inspect -Verify
    Assert-Case ($reviewed.eligible -eq 4 -and $reviewed.observed -eq 4 -and $reviewed.counts.direct -eq 3) 'direct and reviewed counts remain separate'
    Set-Content -LiteralPath $program -Value ($code.Replace('static void Direct() { try {} catch { FailureLog.Write("fixture.direct"); } }', 'static void Direct() {}')) -Encoding utf8NoBOM
    $blocked = $false
    try { Inspect -Verify | Out-Null } catch { $blocked = $_.Exception.Message -like 'WinUI catch review failed*' }
    Assert-Case $blocked 'removing a direct catch requires explicit baseline review'
    $ledger.directBaseline = @{count=2;total=7}
    Save-Catalog
    $updated = Inspect -Verify
    Assert-Case ($updated.total -eq 7 -and $updated.counts.direct -eq 2) 'reviewed baseline accepts removal of a direct catch'
    $ledger.directBaseline = @{count=3;total=8}
    Save-Catalog
    Set-Content -LiteralPath $program -Value $code -Encoding utf8NoBOM
    $blocked = $false
    try { & $gate -Root $fixture -RequireDirectTarget @checks }
    catch { $blocked = $_.Exception.Message -like 'Direct log target not met*' }
    Assert-Case $blocked 'reviewed paths cannot satisfy the legacy direct-log target'

    Set-Content -LiteralPath $program -Value ($code.Replace('Report();','Unknown();')) -Encoding utf8NoBOM
    $blocked = $false
    try { Inspect -Verify | Out-Null } catch { $blocked = $_.Exception.Message -like 'WinUI catch review failed*' }
    Assert-Case $blocked 'changed non-direct path requires review'

    Set-Content -LiteralPath $program -Value ($code.Replace('fixture.verified-sink','fixture.sink-replaced')) -Encoding utf8NoBOM
    $blocked = $false
    try { Inspect -Verify | Out-Null } catch { $blocked = $_.Exception.Message -like 'WinUI catch review failed*' }
    Assert-Case $blocked 'removing a reviewed sink fails even when its catch is unchanged'

    $routedCode = $code.Replace(
        'catch { Report(); }',
        'catch { if (FailureLog.HandledRouteTraceEnabled) FailureLog.Write("catch-route.forwarded.fixture.delegated.00000001", handledRoute: true); Report(); }')
    Set-Content -LiteralPath $program -Value $routedCode -Encoding utf8NoBOM
    $uncataloged = Inspect
    $routeDetail = @($uncataloged.details | Where-Object member -eq 'Delegated')[0]
    $old = @($first.details | Where-Object member -eq 'Delegated')[0]
    $ledger.routes = @(@{
        operation='catch-route.forwarded.fixture.delegated.00000001'; original=$old.hash; instrumented=$routeDetail.hash
    })
    Save-Catalog
    $routed = Inspect -Verify
    Assert-Case ($routed.legacyDirect -eq 4 -and $routed.counts.direct -eq 3 -and $routed.traceOnly -eq 1) 'real opt-in and default points are counted separately'
    Assert-Case ($routed.observed -eq 4 -and $routed.eligible -eq 4) 'opt-in does not inflate default diagnostics'
    $blocked = $false
    try { & $gate -Root $fixture -RequireDefaultDirectTarget @checks }
    catch { $blocked = $_.Exception.Message -like 'Default direct log target not met*' }
    Assert-Case $blocked 'a trace point cannot satisfy the default target'

    Set-Content -LiteralPath $program -Value ($routedCode.Replace('FailureLog.HandledRouteTraceEnabled', 'true')) -Encoding utf8NoBOM
    $blocked = $false
    try { Inspect -Verify | Out-Null } catch { $blocked = $_.Exception.Message -like 'WinUI catch review failed*' }
    Assert-Case $blocked 'removing the trace guard is rejected even though the old syntax metric is unchanged'

    Set-Content -LiteralPath $program -Value ($routedCode.Replace('handledRoute: true', 'handledRoute: true, code: 41')) -Encoding utf8NoBOM
    $blocked = $false
    try { Inspect -Verify | Out-Null } catch { $blocked = $_.Exception.Message -like 'WinUI catch review failed*' }
    Assert-Case $blocked 'route calls must not carry arbitrary metadata'


    # The typed extension observer needs the actual reviewed production binding, not just
    # a call that looks like a source-defined route. Copy only the six proof source files.
    $extensionRoot = Join-Path $fixture 'scoped-extension-proof'
    $extensionApp = Join-Path $extensionRoot 'winui3/src/Yomori.App'
    $extensionTools = Join-Path $extensionRoot 'winui3/tools'
    New-Item -ItemType Directory -Path $extensionApp,$extensionTools | Out-Null
    $realApp = Join-Path $PSScriptRoot '../src/Yomori.App'
    $proofFiles = @(
        'Modules/Extensions/ExtensionFileSystem.cs',
        'Modules/Extensions/ExtensionManifestValidator.cs',
        'Modules/Extensions/ExtensionPackageReader.cs',
        'Modules/Extensions/ExtensionCandidateRegistry.cs',
        'Modules/Extensions/ExtensionTraceSink.cs',
        'Views/SettingsPage.Extensions.cs'
    )
    foreach ($relative in $proofFiles) {
        $destination = Join-Path $extensionApp $relative
        New-Item -ItemType Directory -Path (Split-Path -Parent $destination) -Force | Out-Null
        Copy-Item -LiteralPath (Join-Path $realApp $relative) -Destination $destination
    }
    $actualReview = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PSScriptRoot 'winui-catch-review.json') | ConvertFrom-Json
    $proofPaths = @($proofFiles | ForEach-Object { "winui3/src/Yomori.App/$_" })
    $proofCatches = @($actualReview.catches | Where-Object { $_.file -cin $proofPaths })
    $extensionLedger = [ordered]@{
        minimumObservedPercent=98; directTargetPercent=98; directBaseline=@{count=0;total=1}
        groups=@($actualReview.groups | Where-Object { $_.id -cin $proofCatches.group })
        catches=$proofCatches
        routes=@($actualReview.routes | Where-Object { $_.original -cin $proofCatches.hash })
    }
    $extensionCatalog = Join-Path $extensionTools 'winui-catch-review.json'
    $extensionReport = Join-Path $extensionRoot 'audit.json'
    $extensionLedger | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $extensionCatalog -Encoding utf8NoBOM
    function Inspect-ExtensionProof {
        & $gate -Root $extensionRoot -JsonReport $extensionReport @checks 3>$null
        Get-Content -Raw -Encoding UTF8 -LiteralPath $extensionReport | ConvertFrom-Json
    }
    $verifiedScoped = Inspect-ExtensionProof
    Assert-Case ($verifiedScoped.counts.unknown -eq 0 -and $verifiedScoped.invalidRoutes -eq 0 -and
        $verifiedScoped.mismatchedReviews -eq 0 -and $verifiedScoped.scopedTraceOnly -eq 8 -and
        $verifiedScoped.traceOnly -eq 9 -and $verifiedScoped.counts.direct -eq 2 -and
        $verifiedScoped.legacyDirect -eq 3) 'real scoped sink credits exactly eight catches, not eight UI switch calls or default direct writes'
    function Reject-ScopedMutation([string] $Relative, [string] $Before, [string] $After, [string] $Description) {
        $path = Join-Path $extensionApp $Relative
        $source = [IO.File]::ReadAllText($path)
        Assert-Case ($source.Contains($Before, [StringComparison]::Ordinal)) "mutation is real: $Description"
        try {
            [IO.File]::WriteAllText($path, $source.Replace($Before, $After), [Text.UTF8Encoding]::new($false))
            $badScoped = Inspect-ExtensionProof
            Assert-Case ($badScoped.invalidRoutes -gt 0 -and $badScoped.scopedTraceOnly -lt 8) $Description
        } finally { [IO.File]::WriteAllText($path, $source, [Text.UTF8Encoding]::new($false)) }
    }
    Reject-ScopedMutation 'Views/SettingsPage.Extensions.cs' 'FailureLog.HandledRouteTraceEnabled ? new ExtensionTraceSink(WriteExtensionTrace) : null' 'true ? new ExtensionTraceSink(WriteExtensionTrace) : null' 'always-on observer is rejected'
    Reject-ScopedMutation 'Views/SettingsPage.Extensions.cs' 'new ExtensionTraceSink(WriteExtensionTrace)' 'new ExtensionTraceSink(_ => { })' 'fake no-op callback is rejected'
    Reject-ScopedMutation 'Views/SettingsPage.Extensions.cs' 'FailureLog.Write("catch-route.forwarded.extension-fs.open.afce6fcd", handledRoute: true)' 'FailureLog.Write("catch-route.forwarded.extension-fs.open.afce6fcd", handledRoute: false)' 'default error logging is not a route'
    Reject-ScopedMutation 'Views/SettingsPage.Extensions.cs' 'catch-route.forwarded.extension-fs.open.afce6fcd' 'catch-route.forwarded.extension-fs.open-directory.b976f52e' 'wrong fixed host operation is rejected'
    Reject-ScopedMutation 'Modules/Extensions/ExtensionFileSystem.cs' 'if (trace is not null)' 'if (true)' 'unguarded call is rejected'
    Reject-ScopedMutation 'Modules/Extensions/ExtensionFileSystem.cs' 'trace.Report(ExtensionTraceStage.OpenRoot);' 'trace.Report((ExtensionTraceStage)0);' 'dynamic or cast stage is rejected'
    Reject-ScopedMutation 'Modules/Extensions/ExtensionFileSystem.cs' 'trace.Report(ExtensionTraceStage.OpenRoot);' 'trace.Report(ExtensionTraceStage.OpenRoot); trace.Report(ExtensionTraceStage.OpenRoot);' 'duplicate scoped route is rejected'
    Reject-ScopedMutation 'Modules/Extensions/ExtensionFileSystem.cs' '_trace = trace;' '_trace = null;' 'lost child-directory trace is rejected'
    Reject-ScopedMutation 'Modules/Extensions/ExtensionManifestValidator.cs' 'CaptureIdentifier(root, captureId, trace);' 'CaptureIdentifier(root, captureId, null);' 'lost validator trace is rejected'
    Reject-ScopedMutation 'Modules/Extensions/ExtensionCandidateRegistry.cs' 'var discovery = reader.Discover(scanToken);' '/* var discovery = reader.Discover(scanToken); */ var discovery = new ExtensionDiscoveryResult([], null);' 'commented-out production registry dispatch is rejected'
    Reject-ScopedMutation 'Modules/Extensions/ExtensionTraceSink.cs' 'try { notify(stage); }' 'try { notify(stage); notify(stage); }' 'duplicate sink dispatch is rejected'

    # An alternate production factory is invalid even if the original six source files remain byte-identical.
    $alternate = Join-Path $extensionApp 'UnexpectedFactory.cs'
    [IO.File]::WriteAllText($alternate, 'class UnexpectedFactory { object New() => new ExtensionTraceSink(_ => {}); }')
    $extra = Inspect-ExtensionProof
    Assert-Case ($extra.invalidRoutes -gt 0) 'alternate scoped observer construction is rejected'
    [IO.File]::WriteAllText($alternate, 'class UnexpectedFactory { object New() => new ExtensionPackageReader("x", null); }')
    $extraReader = Inspect-ExtensionProof
    Assert-Case ($extraReader.invalidRoutes -gt 0) 'alternate unbound production reader is rejected'
    [IO.File]::Delete($alternate)
    $restoredScoped = Inspect-ExtensionProof
    Assert-Case ($restoredScoped.invalidRoutes -eq 0 -and $restoredScoped.scopedTraceOnly -eq 8) 'restored actual scoped trace proof passes'

    Write-Host 'WinUI catch gate fixtures passed.'
} finally {
    if (Test-Path -LiteralPath $fixture -PathType Container) {
        $item = Get-Item -LiteralPath $fixture
        if ($item.Parent.FullName -cne $temp -or $item.Name -notmatch '^Yomori-Catch-Review-[0-9a-f]{32}$' -or
            ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Unsafe fixture cleanup path.' }
        Remove-Item -LiteralPath $item.FullName -Recurse -Force
    }
}
