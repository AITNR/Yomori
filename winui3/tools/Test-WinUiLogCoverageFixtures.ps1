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

    Write-Host 'WinUI catch gate fixtures passed.'
} finally {
    if (Test-Path -LiteralPath $fixture -PathType Container) {
        $item = Get-Item -LiteralPath $fixture
        if ($item.Parent.FullName -cne $temp -or $item.Name -notmatch '^Yomori-Catch-Review-[0-9a-f]{32}$' -or
            ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) { throw 'Unsafe fixture cleanup path.' }
        Remove-Item -LiteralPath $item.FullName -Recurse -Force
    }
}
