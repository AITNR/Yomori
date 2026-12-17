# Syntax inspection only. This script does not compile or run Yomori.
[CmdletBinding()]
param(
    [string] $Root = (Join-Path $PSScriptRoot '..\..'),
    [string] $RoslynDirectory,
    [string] $JsonReport,
    [switch] $Check,
    [switch] $RequireDirectTarget,
    [switch] $RequireDefaultDirectTarget
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$rootPath = (Resolve-Path -LiteralPath $Root).Path
$sourceRoot = (Join-Path $rootPath 'winui3/src/Yomori.App')
$reviewPath = (Join-Path $rootPath 'winui3/tools/winui-catch-review.json')
$review = Get-Content -Raw -Encoding UTF8 -LiteralPath $reviewPath | ConvertFrom-Json
if (!$RoslynDirectory) {
    # Use SDK 8's Roslyn, matching Yomori's source checks and compatible with PowerShell 7.4.
    $sdk = @(dotnet --list-sdks | ForEach-Object {
        if ($_ -match '^(8\.\d+\.\d+)\s+\[(.*?)\]$') {
            [pscustomobject]@{Version=[version]$Matches[1]; Directory=(Join-Path $Matches[2] $Matches[1])}
        }
    } | Sort-Object Version -Descending | Select-Object -First 1)
    if (!$sdk.Count) { throw 'A .NET 8 SDK or -RoslynDirectory is required for C# syntax inspection.' }
    $RoslynDirectory = Join-Path $sdk[0].Directory 'Roslyn/bincore'
}
foreach ($assembly in @('Microsoft.CodeAnalysis.dll', 'Microsoft.CodeAnalysis.CSharp.dll')) {
    [Reflection.Assembly]::LoadFrom((Join-Path $RoslynDirectory $assembly)) | Out-Null
}

$byHash = @{}
$groups = @{}
$evidenceIssues = [Collections.Generic.List[string]]::new()
foreach ($group in $review.groups) {
    if ($groups.ContainsKey($group.id) -or $group.kind -notin @('normal','protected','structured','propagated') -or
        [string]::IsNullOrWhiteSpace($group.reason) -or ($group.kind -ne 'normal' -and !$group.evidence.Count)) {
        throw "Invalid review group: $($group.id)"
    }
    $groups.Add($group.id, $group)
    foreach ($evidence in $group.evidence) {
        $file = Join-Path $sourceRoot $evidence.file
        if (!(Test-Path -LiteralPath $file -PathType Leaf) -or
            ![IO.File]::ReadAllText($file).Contains($evidence.marker, [StringComparison]::Ordinal)) {
            $evidenceIssues.Add("$($group.id): $($evidence.file) missing reviewed marker")
        }
    }
}
foreach ($entry in $review.catches) {
    if ($byHash.ContainsKey($entry.hash) -or $entry.hash -notmatch '^[0-9a-f]{20}$' -or
        $entry.count -lt 1 -or !$groups.ContainsKey($entry.group)) { throw "Invalid review entry: $($entry.hash)" }
    $byHash.Add($entry.hash, $entry)
}
$routes = @{}
if ($review.PSObject.Properties['routes']) {
    foreach ($route in $review.routes) {
        if ($routes.ContainsKey($route.operation) -or $route.operation.Length -gt 80 -or
            $route.operation -cnotmatch '^catch-route\.(normal|delegated|forwarded)\.[a-z0-9.-]+$' -or
            $route.instrumented -cnotmatch '^[0-9a-f]{20}$' -or !$byHash.ContainsKey($route.original)) {
            throw "Invalid handled-route review: $($route.operation)"
        }
        $routes.Add($route.operation, $route)
    }
}
$routeHits = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$invalidRoutes = [Collections.Generic.List[string]]::new()
# Check shape as well as text. The opted-in call must be guarded, source-defined, and carry no error data.
function Get-HandledRouteName($call, $catchBlock) {
    if ($call.Expression.ToString().Trim() -cne 'FailureLog.Write' -or $call.ArgumentList.Arguments.Count -ne 2) { return }
    $literal = $call.ArgumentList.Arguments[0].Expression
    if ($literal -isnot [Microsoft.CodeAnalysis.CSharp.Syntax.LiteralExpressionSyntax] -or
        $literal.Token.ValueText -cnotmatch '^catch-route\.(normal|delegated|forwarded)\.[a-z0-9.-]+$' -or
        $call.ArgumentList.Arguments[1].ToString() -cnotmatch '^handledRoute:\s*true$') { return }
    $statement = $call.Parent
    $guard = $statement.Parent
    if ($statement -is [Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionStatementSyntax] -and
        $guard -is [Microsoft.CodeAnalysis.CSharp.Syntax.IfStatementSyntax] -and !$guard.Else -and
        $guard.Condition.ToString() -ceq 'FailureLog.HandledRouteTraceEnabled' -and
        $guard.Parent.Span.Equals($catchBlock.Span)) {
        return $literal.Token.ValueText
    }
}
# Every catch owns exactly one block. Nested catches, lambdas and local functions are independent.
$skip = @('CatchClause','LocalFunctionStatement','SimpleLambdaExpression','ParenthesizedLambdaExpression','AnonymousMethodExpression')
$visit = [Func[Microsoft.CodeAnalysis.SyntaxNode,bool]] { param($node) $node.Kind().ToString() -notin $skip }
$ownerKinds = @('MethodDeclaration','ConstructorDeclaration','LocalFunctionStatement','AccessorDeclaration','OperatorDeclaration','PropertyDeclaration','IndexerDeclaration')
$counts = [ordered]@{ direct=0; structured=0; propagated=0; normal=0; protected=0; unknown=0 }
$hits = @{}
$details = [Collections.Generic.List[object]]::new()
$unknown = [Collections.Generic.List[string]]::new()
$empty = 0
$legacyDirect = 0
$routedDirect = 0
$sourceFiles = @(Get-ChildItem -LiteralPath $sourceRoot -File -Filter '*.cs' -Recurse | Where-Object {
    [IO.Path]::GetRelativePath($sourceRoot, $_.FullName) -notmatch '(?:^|[/\\])(?:bin|obj)(?:[/\\]|$)'
} | Sort-Object FullName)
foreach ($file in $sourceFiles) {
    $tree = [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText($file.FullName))
    $errors = @($tree.GetDiagnostics() | Where-Object Severity -eq ([Microsoft.CodeAnalysis.DiagnosticSeverity]::Error))
    if ($errors.Count) { throw "C# syntax errors in $($file.Name): $($errors[0])" }
    $relative = [IO.Path]::GetRelativePath($rootPath, $file.FullName).Replace('\','/')
    foreach ($clause in $tree.GetRoot().DescendantNodes()) {
        if ($clause -isnot [Microsoft.CodeAnalysis.CSharp.Syntax.CatchClauseSyntax]) { continue }
        if (!$clause.Block.Statements.Count) { $empty++ }
        $direct = $false
        $routeName = $null
        $hasCall = $false
        $line = 1 + $tree.GetLineSpan($clause.Span).StartLinePosition.Line
        foreach ($node in $clause.Block.DescendantNodes($visit)) {
            if ($node -isnot [Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax] -or
                $node.Expression.ToString().Trim() -cnotin @('FailureLog.Write','FailureLog.WriteAt')) { continue }
            $hasCall = $true
            $arguments = $node.ArgumentList.ToString()
            if ($arguments -match 'handledRoute\s*:|"catch-route\.') {
                $name = Get-HandledRouteName $node $clause.Block
                if (!$name -or $routeName) { $invalidRoutes.Add(("{0}:{1} invalid or duplicate route call shape" -f $relative,$line)) }
                else { $routeName = $name }
            } else { $direct = $true }
        }
        if ($hasCall) { $legacyDirect++ }
        if ($direct) {
            if ($routeName) { $invalidRoutes.Add(("{0}:{1} route duplicates a default direct catch" -f $relative,$line)) }
            $counts.direct++
            continue
        }
        $owner = $clause.Parent
        while ($null -ne $owner -and $owner.Kind().ToString() -notin $ownerKinds) { $owner = $owner.Parent }
        $member = if ($null -ne $owner -and $owner.PSObject.Properties['Identifier']) {
            $owner.Identifier.ValueText
        } elseif ($null -ne $owner -and $owner.PSObject.Properties['Keyword']) { $owner.Keyword.ValueText } else { '' }
        $fingerprint = ($relative, $member, $clause.ToString() -join [char]31).Replace([string][char]13,'')
        $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($fingerprint))).ToLowerInvariant().Substring(0,20)
        if ($routeName) {
            if (!$routes.ContainsKey($routeName) -or $routes[$routeName].instrumented -cne $hash -or !$routeHits.Add($routeName)) {
                $invalidRoutes.Add(("{0}:{1} unreviewed or stale route stage {2}" -f $relative,$line,$routeName))
            } else {
                $hash = $routes[$routeName].original
                $routedDirect++
            }
        }
        if ($byHash.ContainsKey($hash) -and $byHash[$hash].file -ceq $relative -and $byHash[$hash].member -ceq $member) {
            $entry = $byHash[$hash]
            if (!$hits.ContainsKey($hash)) { $hits.Add($hash, 0) }
            $hits[$hash]++
            $group = $groups[$entry.group]
            $counts[$group.kind]++
            $details.Add([pscustomobject]@{file=$relative; line=$line; member=$member; hash=$hash; kind=$group.kind; group=$group.id; route=$routeName})
        } else {
            $counts.unknown++
            $unknown.Add(('{0}:{1} {2} ({3})' -f $relative,$line,$member,$hash))
            $details.Add([pscustomobject]@{file=$relative; line=$line; member=$member; hash=$hash; kind='unknown'; group=''})
        }
    }
}
$mismatch = @($review.catches | Where-Object { !$hits.ContainsKey($_.hash) -or $hits[$_.hash] -ne $_.count })
foreach ($key in $routes.Keys) {
    if (!$routeHits.Contains($key)) { $invalidRoutes.Add("Missing reviewed route $key") }
}
$enforceTrace = $review.PSObject.Properties['requireTraceTarget'] -and $review.requireTraceTarget
if ($enforceTrace) {
    $logger = [IO.File]::ReadAllText((Join-Path $sourceRoot 'Services/FailureLog.cs'))
    $capacity = [regex]::Match($logger, 'const int HandledRouteTraceCapacity = ([1-9][0-9]*);')
    if (!$capacity.Success -or [int]$capacity.Groups[1].Value -lt $routes.Count -or
        !$logger.Contains('Environment.GetEnvironmentVariable("YOMORI_TRACE_HANDLED_ROUTES") == "1"') -or
        !$logger.Contains('HandledRouteTraceEnabled => HandledRoutes is not null;')) {
        $invalidRoutes.Add('Reviewed trace source exceeds the runtime capacity or no longer uses its default-off switch.')
    }
}
$total = [int](($counts.Values | Measure-Object -Sum).Sum)
$eligible = $total - $counts.normal
$observed = $counts.direct + $counts.structured + $counts.propagated
if ($total -lt 1 -or $eligible -lt 1) { throw 'No C# catch clauses were inspected.' }
$rawRate = [Math]::Round(100.0 * $legacyDirect / $total, 2)
$defaultRate = [Math]::Round(100.0 * $counts.direct / $total, 2)
$observedRate = [Math]::Round(100.0 * $observed / $eligible, 2)
$targetCount = [int][Math]::Ceiling($review.directTargetPercent * $total / 100.0)
$directGap = [Math]::Max(0, $targetCount - $counts.direct - $routedDirect)
$defaultGap = [Math]::Max(0, $targetCount - $counts.direct)
Write-Host "Source files: $($sourceFiles.Count); empty catches: $empty."
Write-Host "Direct writes (legacy syntax including opt-in paths): $legacyDirect / $total ($rawRate%); validated target gap: $directGap."
Write-Host "Default direct writes: $($counts.direct) / $total ($defaultRate%); trace-only paths: $routedDirect; default target gap: $defaultGap."
Write-Host "Reviewed diagnostic paths: $observed / $eligible ($observedRate%); expected=$($counts.normal); protected=$($counts.protected); unclassified=$($counts.unknown)."
Write-Host "Breakdown: direct=$($counts.direct), verified sinks=$($counts.structured), verified propagation=$($counts.propagated)."
if ($unknown.Count) { $unknown | ForEach-Object { Write-Warning "Unclassified catch $_" } }
if ($mismatch.Count) { $mismatch | ForEach-Object { Write-Warning "Review count changed: $($_.file) $($_.member) ($($_.hash))" } }
if ($evidenceIssues.Count) { $evidenceIssues | ForEach-Object { Write-Warning "Stale evidence $_" } }
if ($invalidRoutes.Count) { $invalidRoutes | ForEach-Object { Write-Warning "Invalid route $_" } }
if ($JsonReport) {
    [pscustomobject]@{
        files=$sourceFiles.Count; total=$total; empty=$empty; legacyDirect=$legacyDirect; legacyDirectPercent=$rawRate;
        defaultDirectPercent=$defaultRate; traceOnly=$routedDirect; directTargetGap=$directGap; defaultDirectTargetGap=$defaultGap;
        observed=$observed; eligible=$eligible; observedPercent=$observedRate; counts=$counts;
        mismatchedReviews=$mismatch.Count; staleEvidence=$evidenceIssues.Count; invalidRoutes=$invalidRoutes.Count; details=$details.ToArray()
    } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $JsonReport -Encoding utf8NoBOM
}
if ($Check -and ($unknown.Count -or $mismatch.Count -or $evidenceIssues.Count -or $invalidRoutes.Count -or
    ($enforceTrace -and $directGap -gt 0) -or $observed * 100 -lt $review.minimumObservedPercent * $eligible -or
    $counts.direct * $review.directBaseline.total -lt $review.directBaseline.count * $total)) {
    throw 'WinUI catch review failed. Fix missing diagnostics or review the changed catch with a traceable reason before updating the catalog.'
}
if ($RequireDirectTarget -and ($directGap -gt 0 -or $invalidRoutes.Count)) {
    throw "Direct log target not met. $directGap more validated direct writes needed to reach $($review.directTargetPercent)%."
}
if ($RequireDefaultDirectTarget -and $defaultGap -gt 0) {
    throw "Default direct log target not met. $defaultGap more default writes needed to reach $($review.directTargetPercent)%."
}
