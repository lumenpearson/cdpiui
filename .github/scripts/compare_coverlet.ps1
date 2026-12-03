param(
    [Parameter(Mandatory)]
    [ValidateSet('windows', 'portable')]
    [string] $Cohort,

    [Parameter(Mandatory)]
    [ValidatePattern('\A[0-9a-f]{40}\z')]
    [string] $BaselineRevision,

    [Parameter(Mandatory)]
    [ValidatePattern('\A[0-9a-f]{40}\z')]
    [string] $CandidateRevision
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

function Read-VstestDiscovery([string] $Path) {
    if ((Get-Item -LiteralPath $Path).Length -gt 16MB) { throw 'Discovery output is too large.' }
    [string[]] $lines = @(Get-Content -LiteralPath $Path)
    $header = [Array]::IndexOf($lines, 'The following Tests are available:')
    if ($header -lt 0) { throw 'VSTest discovery output has no test list.' }

    for ($i = $header + 1; $i -lt $lines.Count; $i++) {
        $line = $lines[$i]
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        if (-not $line.StartsWith('    ')) { throw 'Unexpected content in the VSTest test list.' }
        $line.Trim().Normalize()
    }
}

function Read-BoundedXml([string] $Path) {
    $settings = [System.Xml.XmlReaderSettings]::new()
    $settings.DtdProcessing = [System.Xml.DtdProcessing]::Prohibit
    $settings.MaxCharactersInDocument = 64MB
    $document = [System.Xml.XmlDocument]::new()
    $reader = [System.Xml.XmlReader]::Create($Path, $settings)
    try { $document.Load($reader) }
    finally { $reader.Dispose() }

    return $document
}

function Read-VstestResult([string] $Path) {
    $document = Read-BoundedXml $Path
    $namespaces = [System.Xml.XmlNamespaceManager]::new($document.NameTable)
    $namespaces.AddNamespace('t', 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010')
    $counters = $document.SelectSingleNode('/t:TestRun/t:ResultSummary/t:Counters', $namespaces)
    $results = $document.SelectNodes('/t:TestRun/t:Results/t:UnitTestResult', $namespaces)
    if ($null -eq $counters -or $results.Count -eq 0 -or $results.Count -ne [int] $counters.GetAttribute('total')) {
        throw 'TRX results are empty or incomplete.'
    }

    $passed = 0
    $skipped = 0
    [string[]] $outcomes = foreach ($result in $results) {
        $name = $result.GetAttribute('testName').Trim().Normalize()
        $outcome = $result.GetAttribute('outcome')
        if ([string]::IsNullOrEmpty($name) -or [string]::IsNullOrEmpty($outcome)) {
            throw 'A TRX result has no name or outcome.'
        }
        if ($outcome -ceq 'Passed') { $passed++ }
        if ($outcome -ceq 'NotExecuted') { $skipped++ }
        "$outcome`u{001f}$name"
    }

    if ($passed -ne [int] $counters.GetAttribute('passed')) { throw 'TRX passed count differs from the inventory.' }
    return @{
        Document = $document
        Namespaces = $namespaces
        Inventory = $outcomes
        Passed = $passed
        Skipped = $skipped
        Other = $results.Count - $passed - $skipped
    }
}

function Get-LinkedCoberturaReport($Result, [string] $Scratch, $Progress = @{}) {
    $Progress.check = 'trx-deployment-root'
    $document = $Result.Document
    $namespaces = $Result.Namespaces
    $deployment = $document.SelectSingleNode('/t:TestRun/t:TestSettings/t:Deployment', $namespaces)
    if ($null -eq $deployment) { throw 'TRX does not record a run deployment root.' }
    $runDirectory = $deployment.GetAttribute('runDeploymentRoot')
    if ($runDirectory -notmatch '\A[^/\\:]+\z' -or $runDirectory -in @('.', '..')) {
        throw 'TRX run deployment root is not relative.'
    }

    $Progress.check = 'trx-coverlet-collector'
    $collectors = @($document.SelectNodes('/t:TestRun/t:ResultSummary/t:CollectorDataEntries/t:Collector', $namespaces) |
        Where-Object { $_.GetAttribute('uri') -ieq 'datacollector://microsoft/CoverletCodeCoverage/1.0' -and
            $_.GetAttribute('collectorDisplayName') -ieq 'XPlat code coverage' })
    $Progress.coverletCollectors = $collectors.Count
    if ($collectors.Count -ne 1) { throw 'TRX does not identify one run-level Coverlet collector.' }
    $Progress.check = 'trx-cobertura-link'
    $links = @($collectors[0].SelectNodes('t:UriAttachments/t:UriAttachment/t:A', $namespaces) |
        ForEach-Object { $_.GetAttribute('href').Replace('\', '/') } |
        Where-Object { $_.Split('/')[-1] -ceq 'coverage.cobertura.xml' })
    $Progress.coberturaLinks = $links.Count
    if ($links.Count -ne 1 -or $links[0] -notmatch '\A([^/:]+)/coverage\.cobertura\.xml\z' -or $Matches[1] -in @('.', '..')) {
        throw 'TRX does not identify one relative Cobertura attachment.'
    }

    # VSTest writes the run-level collector href relative to the run deployment's In directory.
    $Progress.check = 'trx-cobertura-file'
    $path = Join-Path $Scratch $runDirectory 'In' $links[0]
    if (-not [IO.File]::Exists($path)) { throw 'The TRX-linked Cobertura attachment is missing.' }
    return $path
}

function Get-CoverageCount($Element, [string] $Name) {
    [long] $count = 0
    if (-not [long]::TryParse($Element.GetAttribute($Name), [ref] $count) -or $count -lt 0) {
        throw 'Cobertura contains an invalid count.'
    }
    return $count
}

function Resolve-CoverageSource([string] $File, [string] $Module, [string] $Root, [string[]] $Sources, $Progress = @{}) {
    if ([string]::IsNullOrWhiteSpace($File)) { throw 'Cobertura contains an empty source name.' }
    $filePath = $File.Replace('\', '/')
    $matching = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($source in $Sources) {
        $base = [IO.Path]::GetFullPath($source.Replace('\', '/'), $Root)
        $path = [IO.Path]::GetFullPath($filePath, $base)
        $relative = [IO.Path]::GetRelativePath($Root, $path).Replace('\', '/')
        # Match the linked Compile items in Update.csproj and EditHostFile.csproj.
        $linkedLocalization = $Module -cin @('Update', 'EditHostFile') -and
            $relative -cmatch '\ACDPIUI\.Shared/Localization/[^/]+\.cs\z'
        $linkedUpdate = $Module -ceq 'Update' -and $relative -cin @(
            'CDPIUI.Shared/Basic/Filesystem/ArchivePaths.cs',
            'CDPIUI.Shared/Basic/Filesystem/UpdatePackageLayers.cs'
        )
        if (($relative.StartsWith("$Module/", [StringComparison]::Ordinal) -or $linkedLocalization -or $linkedUpdate) -and
            [IO.File]::Exists($path)) {
            $null = $matching.Add($relative)
        }
    }
    if ($matching.Count -ne 1) {
        $Progress.sourceMatches = $matching.Count
        throw 'A production coverage source does not resolve uniquely in its project.'
    }
    $relative = $matching | Select-Object -First 1
    if ($relative -match '(^|/)obj/|(?:\.g(?:\.i)?|\.designer)\.cs$') {
        $Progress.check = 'cobertura-generated-source'
        throw 'A generated source is present in the production coverage scope.'
    }
    return $relative
}

function Read-CoberturaCoverage([string] $Path, [string] $Root, [string[]] $RequiredHits, $Progress = @{}) {
    $Progress.check = 'cobertura-xml'
    $document = Read-BoundedXml $Path
    $coverage = $document.SelectSingleNode('/coverage')
    if ($null -eq $coverage) { throw 'The linked XML is not a Cobertura report.' }
    $Progress.check = 'cobertura-totals'
    $totals = [ordered]@{
        linesValid = Get-CoverageCount $coverage 'lines-valid'
        linesCovered = Get-CoverageCount $coverage 'lines-covered'
        branchesValid = Get-CoverageCount $coverage 'branches-valid'
        branchesCovered = Get-CoverageCount $coverage 'branches-covered'
    }
    if ($totals.linesCovered -lt 1 -or $totals.linesCovered -gt $totals.linesValid -or
        $totals.branchesCovered -gt $totals.branchesValid) {
        throw 'Cobertura reports no executed lines or inconsistent totals.'
    }
    $Progress.coberturaCounts = $totals
    $sources = @($Root) + @($coverage.SelectNodes('sources/source') | ForEach-Object { $_.InnerText } |
        Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    $modules = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $files = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $hitFiles = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $lines = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $hitLines = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $counts = [ordered]@{}
    foreach ($package in $coverage.SelectNodes('packages/package')) {
        $Progress.check = 'cobertura-module-inventory'
        $Progress.Remove('module')
        $name = $package.GetAttribute('name')
        if ([string]::IsNullOrWhiteSpace($name) -or $name -match '\.Tests$|^xunit\.' -or -not $modules.Add($name)) {
            throw 'Cobertura contains a test package or an invalid module inventory.'
        }
        if ($name -cnotin $productionModules) { continue }
        $Progress.module = $name
        $moduleFiles = $files.Count
        $moduleHitFiles = $hitFiles.Count
        $moduleLines = $lines.Count
        $moduleHitLines = $hitLines.Count
        foreach ($class in $package.SelectNodes('classes/class')) {
            $classLines = $class.SelectNodes('lines/line')
            if ($classLines.Count -eq 0) { continue }
            $Progress.check = 'cobertura-source-path'
            $file = Resolve-CoverageSource $class.GetAttribute('filename') $name $Root $sources $Progress
            $fileKey = "$name|$file"
            $null = $files.Add($fileKey)
            $Progress.check = 'cobertura-line-inventory'
            foreach ($line in $classLines) {
                $number = Get-CoverageCount $line 'number'
                $hits = Get-CoverageCount $line 'hits'
                if ($number -eq 0) { throw 'Cobertura contains an invalid source line.' }
                $key = "${fileKey}:$number"
                $null = $lines.Add($key)
                if ($hits -gt 0) {
                    $null = $hitFiles.Add($fileKey)
                    $null = $hitLines.Add($key)
                }
            }
        }
        $counts[$name] = [ordered]@{
            files = $files.Count - $moduleFiles
            hitFiles = $hitFiles.Count - $moduleHitFiles
            lines = $lines.Count - $moduleLines
            hitLines = $hitLines.Count - $moduleHitLines
        }
    }
    $Progress.check = 'cobertura-required-module-hits'
    foreach ($name in $RequiredHits) {
        $Progress.module = $name
        if (-not $counts.Contains($name) -or $counts[$name].hitFiles -eq 0) {
            throw 'An expected production module has no covered source file.'
        }
    }
    $Progress.Remove('module')
    $Progress.check = 'cobertura-updater-file-hits'
    if ($RequiredHits -contains 'Update' -and -not $hitFiles.Contains('Update|Update/InstallHelper.cs')) {
        throw 'The updater fixture recorded no hits in InstallHelper.cs.'
    }
    return @{
        Modules = $modules; Files = $files; HitFiles = $hitFiles; Lines = $lines; HitLines = $hitLines
        Summary = [ordered]@{ linked = $true; totals = $totals; repositoryModules = $counts; reportedModules = $modules.Count }
    }
}

function Count-CoverageDifference($Left, $Right) {
    $count = 0
    foreach ($value in $Left) { if (-not $Right.Contains($value)) { $count++ } }
    return $count
}

function Compare-CoverageScopes($Baseline, $Candidate) {
    $comparison = [ordered]@{
        baseline = $Baseline.Summary
        candidate = $Candidate.Summary
        modulesLost = Count-CoverageDifference $Baseline.Modules $Candidate.Modules
        modulesAdded = Count-CoverageDifference $Candidate.Modules $Baseline.Modules
        filesLost = Count-CoverageDifference $Baseline.Files $Candidate.Files
        filesAdded = Count-CoverageDifference $Candidate.Files $Baseline.Files
        hitFilesLost = Count-CoverageDifference $Baseline.HitFiles $Candidate.HitFiles
        hitFilesAdded = Count-CoverageDifference $Candidate.HitFiles $Baseline.HitFiles
        linesLost = Count-CoverageDifference $Baseline.Lines $Candidate.Lines
        linesAdded = Count-CoverageDifference $Candidate.Lines $Baseline.Lines
        hitLinesLost = Count-CoverageDifference $Baseline.HitLines $Candidate.HitLines
        hitLinesAdded = Count-CoverageDifference $Candidate.HitLines $Baseline.HitLines
    }
    $comparison.scopePreserved = $comparison.modulesLost -eq 0 -and $comparison.filesLost -eq 0 -and
        $comparison.hitFilesLost -eq 0
    $comparison.instrumentationReview = $comparison.modulesAdded -gt 0 -or $comparison.filesAdded -gt 0 -or
        $comparison.hitFilesAdded -gt 0 -or $comparison.linesLost -gt 0 -or $comparison.linesAdded -gt 0 -or
        $comparison.hitLinesLost -gt 0 -or $comparison.hitLinesAdded -gt 0 -or
        (@($Baseline.Summary.totals.Values) -join ',') -cne (@($Candidate.Summary.totals.Values) -join ',')
    return $comparison
}

function Get-RestoredVersion($Assets, [string] $Name) {
    $packageKeys = @($Assets.libraries.Keys | Where-Object { $_ -like "$Name/*" })
    if ($packageKeys.Count -ne 1 -or $packageKeys[0] -notmatch '/(\d+\.\d+\.\d+)$') {
        throw 'Could not identify one exact restored package version.'
    }
    return $Matches[1]
}

function Test-SameInventory([string[]] $Baseline, [string[]] $Candidate) {
    if ($Baseline.Count -eq 0 -or $Baseline.Count -ne $Candidate.Count) { return $false }
    [Array]::Sort($Baseline, [StringComparer]::Ordinal)
    [Array]::Sort($Candidate, [StringComparer]::Ordinal)
    for ($i = 0; $i -lt $Baseline.Count; $i++) {
        if (-not [string]::Equals($Baseline[$i], $Candidate[$i], [StringComparison]::Ordinal)) { return $false }
    }
    return $true
}

function Confirm-Checkout([string] $Directory, [string] $Revision, [string] $Scratch) {
    $log = Join-Path $Scratch 'checkout.log'
    & git -C $Directory rev-parse HEAD *> $log
    if ($LASTEXITCODE -ne 0 -or (Get-Content -Raw -LiteralPath $log).Trim() -cne $Revision) {
        throw 'Source checkout differs from the qualification contract.'
    }
}

function Read-SdkVersion([string] $Directory, [string] $Scratch) {
    Push-Location -LiteralPath $Directory
    try {
        $log = Join-Path $Scratch 'sdk.log'
        & dotnet --version *> $log
        if ($LASTEXITCODE -ne 0) { throw 'SDK selection failed.' }
        $version = (Get-Content -Raw -LiteralPath $log).Trim()
        if ($version -notmatch '\A8\.0\.\d+\z') { throw 'The selected SDK is not a stable .NET 8 SDK.' }
        return $version
    }
    finally { Pop-Location }
}

function Invoke-CoverletSuite($Suite, [string] $Directory, [string] $Scratch, [string] $ExpectedCollector, $Progress) {
    $Progress.check = 'suite-setup'
    $null = [System.IO.Directory]::CreateDirectory($Scratch)
    Push-Location -LiteralPath $Directory
    try {
        $Progress.check = 'secret-stub'
        & ./.github/scripts/create_secret_stub.ps1 *> $null
        $arguments = @('test', $Suite.Project, '-c', 'Release') + $Suite.Options
        $discoveryPath = Join-Path $Scratch 'discovery.log'
        $Progress.check = 'discovery-command'
        & dotnet @arguments --list-tests *> $discoveryPath
        $Progress.discoveryExit = $LASTEXITCODE
        if ($Progress.discoveryExit -ne 0) { throw 'VSTest discovery failed.' }
        $Progress.check = 'discovery-list'
        [string[]] $discovered = @(Read-VstestDiscovery $discoveryPath)
        if ($discovered.Count -eq 0) { throw 'VSTest discovered no tests.' }
        $Progress.discovered = $discovered.Count

        $Progress.check = 'restore-assets'
        $assetsPath = Join-Path (Split-Path -Parent $Suite.Project) 'obj/project.assets.json'
        $assets = Get-Content -Raw -LiteralPath $assetsPath | ConvertFrom-Json -AsHashtable
        $Progress.check = 'restore-versions'
        $adapter = Get-RestoredVersion $assets 'xunit.runner.visualstudio'
        $testSdk = Get-RestoredVersion $assets 'Microsoft.NET.Test.Sdk'
        $testHost = Get-RestoredVersion $assets 'Microsoft.TestPlatform.TestHost'
        $objectModel = Get-RestoredVersion $assets 'Microsoft.TestPlatform.ObjectModel'
        $framework = Get-RestoredVersion $assets 'xunit'
        if ($testSdk -ne '18.12.0' -or $testHost -ne $testSdk -or $objectModel -ne $testSdk -or
            $adapter -ne '4.0.1' -or $framework -ne '2.9.2') {
            throw 'The restored Test SDK or companion versions differ from the qualification contract.'
        }
        $collector = Get-RestoredVersion $assets 'coverlet.collector'
        if ($collector -ne $ExpectedCollector) { throw 'The restored coverage collector differs from the qualification contract.' }

        $runLog = Join-Path $Scratch 'test.log'
        $Progress.check = 'collection-command'
        & dotnet @arguments --no-build --collect 'XPlat Code Coverage' --settings coverage.runsettings `
            --logger 'trx;LogFileName=results.trx' --results-directory $Scratch *> $runLog
        $Progress.collectionExit = $LASTEXITCODE
        $success = $Progress.collectionExit -eq 0
        $Progress.check = 'trx-results'
        $result = Read-VstestResult (Join-Path $Scratch 'results.trx')
        $Progress.passed = $result.Passed
        $Progress.skipped = $result.Skipped
        $Progress.other = $result.Other
        $coveragePath = Get-LinkedCoberturaReport $result $Scratch $Progress
        $coverage = Read-CoberturaCoverage $coveragePath (Get-Location).ProviderPath $Suite.RequiredHits $Progress
        $Progress.check = 'complete'
        return @{
            Discovery = $discovered
            Result = $result.Inventory
            Coverage = $coverage
            Summary = [ordered]@{
                adapter = $adapter
                testSdk = $testSdk
                testHost = $testHost
                testObjectModel = $objectModel
                xunit = $framework
                coverletCollector = $collector
                discovered = $discovered.Count
                results = $result.Inventory.Count
                passed = $result.Passed
                skipped = $result.Skipped
                other = $result.Other
                succeeded = $success -and $discovered.Count -eq $Suite.ExpectedTests -and
                    $result.Passed -eq $Suite.ExpectedTests -and $result.Skipped -eq 0 -and $result.Other -eq 0
            }
        }
    }
    finally { Pop-Location }
}

$productionModules = @('CDPIUI.Shared', 'CDPIUI.Core', 'CDPIUI.AddOns', 'Update', 'EditHostFile')
# The exact baseline in #350 discovered and passed these counts without collection.
$suite = if ($Cohort -eq 'windows') {
    @{
        Name = 'libraries'; Project = 'CDPIUI.Tests/CDPIUI.Tests.csproj'
        # Core, Shared, and AddOns disable Release symbols. Coverlet needs them to find source lines.
        Options = @('-p:DebugType=portable', '-p:DebugSymbols=true')
        RequiredHits = $productionModules; ExpectedTests = 2939
    }
} else {
    @{
        Name = 'portable-updater'
        Project = 'CDPIUI.Tests/CDPIUI.Tests.csproj'
        Options = @('-p:EnableWindowsTargeting=true', '--filter', 'FullyQualifiedName~UpdateInstallHelperTests')
        RequiredHits = @('Update'); ExpectedTests = 39
    }
}

$report = [ordered]@{
    cohort = $Cohort
    suite = $suite.Name
    expectedTests = $suite.ExpectedTests
    baselineRevision = $BaselineRevision
    candidateRevision = $CandidateRevision
    qualified = $false
}
$owned = $null
$stage = 'prepare'
try {
    $owned = [System.IO.Directory]::CreateTempSubdirectory('cdpiui-coverlet-')
    $stage = 'verify-checkouts'
    Confirm-Checkout './baseline' $BaselineRevision $owned.FullName
    Confirm-Checkout './candidate' $CandidateRevision $owned.FullName
    $report.checkoutsMatch = $true
    $stage = 'select-sdk'
    $report.baselineSdk = Read-SdkVersion './baseline' $owned.FullName
    $report.candidateSdk = Read-SdkVersion './candidate' $owned.FullName
    $report.sdkEqual = $report.baselineSdk -eq $report.candidateSdk
    if (-not $report.sdkEqual -or $report.baselineSdk -ne '8.0.428') { throw 'SDK selection differs from the qualification contract.' }

    $stage = "$($suite.Name)-baseline"
    $report.baselineProgress = [ordered]@{}
    $baseline = Invoke-CoverletSuite $suite './baseline' (Join-Path $owned.FullName $stage) '6.0.4' $report.baselineProgress
    $report.baseline = $baseline.Summary
    $stage = "$($suite.Name)-candidate"
    $report.candidateProgress = [ordered]@{}
    $candidate = Invoke-CoverletSuite $suite './candidate' (Join-Path $owned.FullName $stage) '10.1.1' $report.candidateProgress
    $report.candidate = $candidate.Summary
    $stage = 'compare'
    $report.discoveryEqual = Test-SameInventory $baseline.Discovery $candidate.Discovery
    $report.resultsEqual = Test-SameInventory $baseline.Result $candidate.Result
    $report.coverage = Compare-CoverageScopes $baseline.Coverage $candidate.Coverage
    $report.qualified = $baseline.Summary.succeeded -and $candidate.Summary.succeeded -and
        $report.discoveryEqual -and $report.resultsEqual -and $report.coverage.scopePreserved
}
catch {
    # Keep paths, test names, and command output in the job's private scratch directory.
    $report.incompleteStage = $stage
}
finally {
    if ($null -ne $owned) {
        # Delete only the newly created directory returned by CreateTempSubdirectory.
        try { $owned.Delete($true) }
        catch { $report.qualified = $false; $report.incompleteStage = 'cleanup' }
    }
}

$json = $report | ConvertTo-Json -Depth 8
if ($env:GITHUB_STEP_SUMMARY) {
    @('## Coverlet collector qualification', '', '```json', $json, '```') |
        Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Encoding utf8
}
Write-Output $json
if (-not $report.qualified) { exit 1 }
