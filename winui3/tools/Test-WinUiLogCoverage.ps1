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
# P12 has a pure-module, optional typed observer instead of an App-services dependency.
# This whitelist and source fingerprints bind the exact reviewed forwarding topology,
# callback implementation and actual SettingsPage production sink. Review these six
# proof files again if they change; changing just a ledger hash cannot approve a fake sink.
$extensionTraceStages = @{
    OpenRoot = @{ file='winui3/src/Yomori.App/Modules/Extensions/ExtensionFileSystem.cs'; member='Open'; receiver='trace'; operation='catch-route.forwarded.extension-fs.open.afce6fcd' }
    OpenDirectory = @{ file='winui3/src/Yomori.App/Modules/Extensions/ExtensionFileSystem.cs'; member='OpenDirectory'; receiver='_trace'; operation='catch-route.forwarded.extension-fs.open-directory.b976f52e' }
    ReadManifestCandidate = @{ file='winui3/src/Yomori.App/Modules/Extensions/ExtensionManifestValidator.cs'; member='ReadDataPackCandidate'; receiver='trace'; operation='catch-route.forwarded.extension-manifest.read-candidate.996bbf61' }
    ReadJson = @{ file='winui3/src/Yomori.App/Modules/Extensions/ExtensionManifestValidator.cs'; member='ReadJson'; receiver='trace'; operation='catch-route.forwarded.extension-manifest.read-json.c5f90293' }
    CaptureIdentifier = @{ file='winui3/src/Yomori.App/Modules/Extensions/ExtensionManifestValidator.cs'; member='CaptureIdentifier'; receiver='trace'; operation='catch-route.normal.extension-manifest.capture-id.ae4a0d9b' }
    Discover = @{ file='winui3/src/Yomori.App/Modules/Extensions/ExtensionPackageReader.cs'; member='Discover'; receiver='trace'; operation='catch-route.forwarded.extension-reader.discover.cb97b732' }
    Check = @{ file='winui3/src/Yomori.App/Modules/Extensions/ExtensionPackageReader.cs'; member='Check'; receiver='trace'; operation='catch-route.forwarded.extension-reader.check.7d4d38fc' }
    ReadCandidate = @{ file='winui3/src/Yomori.App/Modules/Extensions/ExtensionPackageReader.cs'; member='ReadCandidate'; receiver='trace'; operation='catch-route.forwarded.extension-reader.read-candidate.48cec53b' }
}
$extensionTraceTopology = @{
    'winui3/src/Yomori.App/Modules/Extensions/ExtensionCandidateRegistry.cs' = '077b2e0b3b55c37142181c4c050a0e996cc77ecaaf9db35121385c6385be10b9'
    'winui3/src/Yomori.App/Modules/Extensions/ExtensionFileSystem.cs' = '169431e2129e3bebeb25a0d68fe1ab9cb6ca19130c159c31f232e9c62ba23cb1'
    'winui3/src/Yomori.App/Modules/Extensions/ExtensionManifestValidator.cs' = 'b797bf2fc45d530616b4bdb60ea3d37d0088d042a9111fc5cc791523f6aa6106'
    'winui3/src/Yomori.App/Modules/Extensions/ExtensionPackageReader.cs' = '65ff93dbe78d842ae817a9d66e8af1ccb45e083276df07c5aa203b84a2d4799e'
    'winui3/src/Yomori.App/Modules/Extensions/ExtensionTraceSink.cs' = 'f8744721192a2d355f2693e01daa86c7df7352604038328011382c17ecad3964'
    'winui3/src/Yomori.App/Views/SettingsPage.Extensions.cs' = '877b4825e4b376838d02b9f6549afcff4b70d81cfdd547bb4266c00247e995b4'
}
$extensionTraceEnabled = @($extensionTraceStages.Values | Where-Object { $routes.ContainsKey($_.operation) }).Count -gt 0
$extensionTraceValid = $extensionTraceEnabled
if ($extensionTraceEnabled) {
    foreach ($stage in $extensionTraceStages.Values) {
        $entries = @($review.catches | Where-Object { $_.file -ceq $stage.file -and $_.member -ceq $stage.member })
        if (!$routes.ContainsKey($stage.operation) -or $entries.Count -ne 1 -or
            $routes[$stage.operation].original -cne $entries[0].hash) {
            $invalidRoutes.Add("Missing or mismatched scoped extension trace review $($stage.operation)")
            $extensionTraceValid = $false
        }
    }
    foreach ($proof in $extensionTraceTopology.GetEnumerator()) {
        $path = Join-Path $rootPath $proof.Key
        if (!(Test-Path -LiteralPath $path -PathType Leaf)) {
            $invalidRoutes.Add("Missing scoped extension trace production proof $($proof.Key)")
            $extensionTraceValid = $false
            continue
        }
        $source = [IO.File]::ReadAllText($path).Replace("`r`n","`n")
        $sha = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($source))).ToLowerInvariant()
        if ($sha -cne $proof.Value) {
            $invalidRoutes.Add("Changed scoped extension trace production proof $($proof.Key)")
            $extensionTraceValid = $false
        }
    }
}
function Get-ScopedExtensionRouteName($call, $catchBlock, [string] $relative, [string] $member) {
    if (!$extensionTraceValid -or $call.ArgumentList.Arguments.Count -ne 1) { return }
    $argument = $call.ArgumentList.Arguments[0].ToString()
    if ($argument -cnotmatch '^ExtensionTraceStage\.([a-zA-Z]+)$') { return }
    $stageKey = $Matches[1]
    if (!$extensionTraceStages.ContainsKey($stageKey)) { return }
    $stage = $extensionTraceStages[$stageKey]
    if ($relative -cne $stage.file -or $member -cne $stage.member -or
        $call.Expression.ToString().Trim() -cne "$($stage.receiver).Report") { return }
    $statement = $call.Parent
    $guard = $statement.Parent
    if ($statement -is [Microsoft.CodeAnalysis.CSharp.Syntax.ExpressionStatementSyntax] -and
        $guard -is [Microsoft.CodeAnalysis.CSharp.Syntax.IfStatementSyntax] -and !$guard.Else -and
        $guard.Condition.ToString() -ceq "$($stage.receiver) is not null" -and
        $guard.Parent.Span.Equals($catchBlock.Span)) {
        return $stage.operation
    }
}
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
$scopedTraceOnly = 0
$sourceFiles = @(Get-ChildItem -LiteralPath $sourceRoot -File -Filter '*.cs' -Recurse | Where-Object {
    [IO.Path]::GetRelativePath($sourceRoot, $_.FullName) -notmatch '(?:^|[/\\])(?:bin|obj)(?:[/\\]|$)'
} | Sort-Object FullName)
foreach ($file in $sourceFiles) {
    $tree = [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText([IO.File]::ReadAllText($file.FullName))
    $errors = @($tree.GetDiagnostics() | Where-Object Severity -eq ([Microsoft.CodeAnalysis.DiagnosticSeverity]::Error))
    if ($errors.Count) { throw "C# syntax errors in $($file.Name): $($errors[0])" }
    $relative = [IO.Path]::GetRelativePath($rootPath, $file.FullName).Replace('\','/')
    $rootNode = $tree.GetRoot()
    if ($extensionTraceEnabled -and !$extensionTraceTopology.ContainsKey($relative)) {
        # No alternate production observer, static slot or data-valued route outside the approved topology.
        foreach ($token in $rootNode.DescendantTokens()) {
            if ($token.ValueText -cin @('ExtensionTraceSink','ExtensionTraceStage','ExtensionPackageReader','ExtensionCandidateRegistry')) {
                $invalidRoutes.Add("Unexpected scoped extension trace binding $relative")
                break
            }
        }
    }
    foreach ($clause in $rootNode.DescendantNodes()) {
        if ($clause -isnot [Microsoft.CodeAnalysis.CSharp.Syntax.CatchClauseSyntax]) { continue }
        if (!$clause.Block.Statements.Count) { $empty++ }
        $direct = $false
        $routeName = $null
        $hasCall = $false
        $isScopedRoute = $false
        $owner = $clause.Parent
        while ($null -ne $owner -and $owner.Kind().ToString() -notin $ownerKinds) { $owner = $owner.Parent }
        $member = if ($null -ne $owner -and $owner.PSObject.Properties['Identifier']) {
            $owner.Identifier.ValueText
        } elseif ($null -ne $owner -and $owner.PSObject.Properties['Keyword']) { $owner.Keyword.ValueText } else { '' }
        $line = 1 + $tree.GetLineSpan($clause.Span).StartLinePosition.Line
        foreach ($node in $clause.Block.DescendantNodes($visit)) {
            if ($node -isnot [Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax]) { continue }
            $expression = $node.Expression.ToString().Trim()
            if ($relative -clike 'winui3/src/Yomori.App/Modules/Extensions/*' -and
                ($expression -cin @('trace.Report','_trace.Report') -or
                 $node.ArgumentList.ToString() -cmatch '\bExtensionTraceStage\b')) {
                $name = Get-ScopedExtensionRouteName $node $clause.Block $relative $member
                if (!$name -or $routeName) { $invalidRoutes.Add(("{0}:{1} invalid or duplicate scoped extension route call shape" -f $relative,$line)) }
                else { $routeName = $name; $isScopedRoute = $true }
                continue
            }
            if ($expression -cnotin @('FailureLog.Write','FailureLog.WriteAt')) { continue }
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
        $fingerprint = ($relative, $member, $clause.ToString() -join [char]31).Replace([string][char]13,'')
        $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($fingerprint))).ToLowerInvariant().Substring(0,20)
        if ($routeName) {
            if (!$routes.ContainsKey($routeName) -or $routes[$routeName].instrumented -cne $hash -or !$routeHits.Add($routeName)) {
                $invalidRoutes.Add(("{0}:{1} unreviewed or stale route stage {2}" -f $relative,$line,$routeName))
            } else {
                $hash = $routes[$routeName].original
                $routedDirect++
                if ($isScopedRoute) { $scopedTraceOnly++ }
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
Write-Host "Default direct writes: $($counts.direct) / $total ($defaultRate%); trace-only paths: $routedDirect (including scoped=$scopedTraceOnly); default target gap: $defaultGap."
Write-Host "Reviewed diagnostic paths: $observed / $eligible ($observedRate%); expected=$($counts.normal); protected=$($counts.protected); unclassified=$($counts.unknown)."
Write-Host "Breakdown: direct=$($counts.direct), verified sinks=$($counts.structured), verified propagation=$($counts.propagated)."
if ($unknown.Count) { $unknown | ForEach-Object { Write-Warning "Unclassified catch $_" } }
if ($mismatch.Count) { $mismatch | ForEach-Object { Write-Warning "Review count changed: $($_.file) $($_.member) ($($_.hash))" } }
if ($evidenceIssues.Count) { $evidenceIssues | ForEach-Object { Write-Warning "Stale evidence $_" } }
if ($invalidRoutes.Count) { $invalidRoutes | ForEach-Object { Write-Warning "Invalid route $_" } }
if ($JsonReport) {
    [pscustomobject]@{
        files=$sourceFiles.Count; total=$total; empty=$empty; legacyDirect=$legacyDirect; legacyDirectPercent=$rawRate;
        defaultDirectPercent=$defaultRate; traceOnly=$routedDirect; scopedTraceOnly=$scopedTraceOnly; directTargetGap=$directGap; defaultDirectTargetGap=$defaultGap;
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
