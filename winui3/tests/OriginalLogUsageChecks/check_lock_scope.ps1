# Parse source with PowerShell's bundled Roslyn. No compilation or application processes.
$ErrorActionPreference = 'Stop'
$hostFolder = Join-Path $PSScriptRoot '../../src/Yomori.Host'
[void][Reflection.Assembly]::LoadFrom((Join-Path $PSHOME 'Microsoft.CodeAnalysis.dll'))
[void][Reflection.Assembly]::LoadFrom((Join-Path $PSHOME 'Microsoft.CodeAnalysis.CSharp.dll'))
$options = [Microsoft.CodeAnalysis.CSharp.CSharpParseOptions]::Default.WithLanguageVersion([Microsoft.CodeAnalysis.CSharp.LanguageVersion]::CSharp12)
function Get-ParsedHostMethod([string]$source, [string]$methodName) {
    $tree = [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($source, $options)
    if (@($tree.GetDiagnostics()).Count -gt 0) { throw "$methodName contains syntax diagnostics" }
    $foundMethods = @($tree.GetRoot().DescendantNodes() | Where-Object { $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax] -and $_.Identifier.ValueText -eq $methodName })
    if ($foundMethods.Count -ne 1) { throw "method count for $methodName" }
    return $foundMethods[0]
}

function Assert-LogUsageLockScope([string]$settingsSource, [string]$usageSource) {
    $dispatch = Get-ParsedHostMethod $settingsSource 'SettingsRequestAsync'
    $read = Get-ParsedHostMethod $usageSource 'ReadSettingsLogUsageAsync'
    $entry = @($dispatch.DescendantNodes() | Where-Object { $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax] -and $_.Expression.ToString() -eq 'ReadSettingsLogUsageAsync' })
    if ($entry.Count -ne 1) { throw 'shared entry count' }
    $guard = $entry[0].Parent.Parent.Parent
    if ($guard -isnot [Microsoft.CodeAnalysis.CSharp.Syntax.IfStatementSyntax] -or $guard.Condition.ToString() -ne 'c == expected && c.Method == "settings-usage" && c.Target == "logs"') { throw 'entry guard' }
    if ($guard.Parent.Parent.Finally.Block.Statements[0].ToString() -ne '_gate.Release();') { throw 'outer gate balance' }
    $worker = @($read.DescendantNodes() | Where-Object { $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax] -and $_.Expression.ToString() -eq 'Task.Run' })
    if ($worker.Count -ne 1) { throw 'worker count' }
    $critical = $worker[0].Ancestors() | Where-Object { $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.TryStatementSyntax] } | Select-Object -First 1
    $statements = $critical.Parent.Statements
    $index = $statements.IndexOf($critical)
    if ($index -lt 1 -or $statements[$index - 1].ToString() -ne '_gate.Release();') { throw 'release is not the preceding sibling' }
    if ($critical.Finally.Block.Statements[0].ToString() -ne 'await _gate.WaitAsync(CancellationToken.None);') { throw 'lost unconditional reacquire' }
    if ($critical.Block.Statements[1].ToString() -ne 'result = await worker.WaitAsync(token);') { throw 'lost cancellable wait' }
    $pin = @($read.DescendantNodes() | Where-Object { $_ -is [Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax] -and $_.Expression.ToString() -eq '_config.PinCurrent' })
    if ($pin.Count -ne 1 -or $pin[0].SpanStart -lt $critical.Span.End) { throw 'configuration pin escaped boundary' }
}

$settings = Get-Content -LiteralPath (Join-Path $hostFolder 'HostState.Settings.cs') -Raw
$usage = Get-Content -LiteralPath (Join-Path $hostFolder 'HostState.LogUsage.cs') -Raw
Assert-LogUsageLockScope $settings $usage

# Mutate strings in memory only. Each syntactically valid regression must fail the intended check.
$cases = @(
    @{ Reason = 'entry guard'; Settings = $settings.Replace('&& c.Target == "logs"', ''); Usage = $usage }
    @{ Reason = 'release is not the preceding sibling'; Settings = $settings; Usage = $usage.Replace('_gate.Release();', '') }
    @{ Reason = 'lost unconditional reacquire'; Settings = $settings; Usage = $usage.Replace('CancellationToken.None', 'wait') }
    @{ Reason = 'lost cancellable wait'; Settings = $settings; Usage = $usage.Replace('worker.WaitAsync(token)', 'worker') }
    @{ Reason = 'configuration pin escaped boundary'; Settings = $settings; Usage = $usage.Replace('var basis = Position;', 'using var early = _config.PinCurrent(); var basis = Position;') }
)
foreach ($case in $cases) {
    try { Assert-LogUsageLockScope $case.Settings $case.Usage }
    catch {
        if ($_.Exception.Message -ne $case.Reason) { throw }
        continue
    }
    throw "Missed mutation: $($case.Reason)"
}
Write-Output "C# 12 syntax and lock scope OK. Rejected $($cases.Count) in-memory regressions."
