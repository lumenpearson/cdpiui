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

function Read-VstestResult([string] $Path) {
    $settings = [System.Xml.XmlReaderSettings]::new()
    $settings.DtdProcessing = [System.Xml.DtdProcessing]::Prohibit
    $settings.MaxCharactersInDocument = 64MB
    $document = [System.Xml.XmlDocument]::new()
    $reader = [System.Xml.XmlReader]::Create($Path, $settings)
    try { $document.Load($reader) }
    finally { $reader.Dispose() }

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
        Inventory = $outcomes
        Passed = $passed
        Skipped = $skipped
        Other = $results.Count - $passed - $skipped
    }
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

function Invoke-TestSdkSuite($Suite, [string] $Directory, [string] $Scratch, [string] $ExpectedTestSdk) {
    $null = [System.IO.Directory]::CreateDirectory($Scratch)
    Push-Location -LiteralPath $Directory
    try {
        & ./.github/scripts/create_secret_stub.ps1 *> $null
        $arguments = @('test', $Suite.Project, '-c', 'Release') + $Suite.Options
        $discoveryPath = Join-Path $Scratch 'discovery.log'
        & dotnet @arguments --list-tests *> $discoveryPath
        if ($LASTEXITCODE -ne 0) { throw 'VSTest discovery failed.' }
        [string[]] $discovered = @(Read-VstestDiscovery $discoveryPath)
        if ($discovered.Count -eq 0) { throw 'VSTest discovered no tests.' }

        $assetsPath = Join-Path (Split-Path -Parent $Suite.Project) 'obj/project.assets.json'
        $assets = Get-Content -Raw -LiteralPath $assetsPath | ConvertFrom-Json -AsHashtable
        $adapter = Get-RestoredVersion $assets 'xunit.runner.visualstudio'
        $testSdk = Get-RestoredVersion $assets 'Microsoft.NET.Test.Sdk'
        $testHost = Get-RestoredVersion $assets 'Microsoft.TestPlatform.TestHost'
        $objectModel = Get-RestoredVersion $assets 'Microsoft.TestPlatform.ObjectModel'
        $framework = Get-RestoredVersion $assets 'xunit'
        if ($testSdk -ne $ExpectedTestSdk -or $testHost -ne $ExpectedTestSdk -or $objectModel -ne $ExpectedTestSdk -or
            $adapter -ne '4.0.1' -or $framework -ne '2.9.2') {
            throw 'The restored Test SDK or companion versions differ from the qualification contract.'
        }
        $collector = $null
        if ($Suite.Project -eq 'CDPIUI.Tests/CDPIUI.Tests.csproj') {
            $collector = Get-RestoredVersion $assets 'coverlet.collector'
            if ($collector -ne '6.0.4') { throw 'The restored coverage collector differs from the qualification contract.' }
        }

        $runLog = Join-Path $Scratch 'test.log'
        & dotnet @arguments --no-build --logger 'trx;LogFileName=results.trx' --results-directory $Scratch *> $runLog
        $success = $LASTEXITCODE -eq 0
        $result = Read-VstestResult (Join-Path $Scratch 'results.trx')
        return @{
            Discovery = $discovered
            Result = $result.Inventory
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
                succeeded = $success -and $result.Passed -gt 0 -and $result.Other -eq 0
            }
        }
    }
    finally { Pop-Location }
}

$suites = if ($Cohort -eq 'windows') {
    @(
        @{ Name = 'libraries'; Project = 'CDPIUI.Tests/CDPIUI.Tests.csproj'; Options = @() }
        @{ Name = 'tray-x64'; Project = 'CDPIUI.TrayIcon.Tests/CDPIUI.TrayIcon.Tests.csproj'; Options = @('-p:Platform=x64') }
    )
} else {
    @{
        Name = 'portable-updater'
        Project = 'CDPIUI.Tests/CDPIUI.Tests.csproj'
        Options = @('-p:EnableWindowsTargeting=true', '--filter', 'FullyQualifiedName~UpdateInstallHelperTests')
    }
}

$report = [ordered]@{ cohort = $Cohort; suites = [ordered]@{}; qualified = $false }
$owned = $null
$stage = 'prepare'
try {
    $owned = [System.IO.Directory]::CreateTempSubdirectory('cdpiui-test-sdk-')
    $stage = 'verify-checkouts'
    Confirm-Checkout './baseline' $BaselineRevision $owned.FullName
    Confirm-Checkout './candidate' $CandidateRevision $owned.FullName
    $report.checkoutsMatch = $true
    $stage = 'select-sdk'
    $report.baselineSdk = Read-SdkVersion './baseline' $owned.FullName
    $report.candidateSdk = Read-SdkVersion './candidate' $owned.FullName
    $report.sdkEqual = $report.baselineSdk -eq $report.candidateSdk
    if (-not $report.sdkEqual -or $report.baselineSdk -ne '8.0.428') { throw 'SDK selection differs from the qualification contract.' }

    $qualified = $true
    foreach ($suite in $suites) {
        $comparison = [ordered]@{}
        $report.suites[$suite.Name] = $comparison
        $stage = "$($suite.Name)-baseline"
        $baseline = Invoke-TestSdkSuite $suite './baseline' (Join-Path $owned.FullName $stage) '17.11.1'
        $comparison.baseline = $baseline.Summary
        $stage = "$($suite.Name)-candidate"
        $candidate = Invoke-TestSdkSuite $suite './candidate' (Join-Path $owned.FullName $stage) '18.12.0'
        $comparison.candidate = $candidate.Summary
        $comparison.discoveryEqual = Test-SameInventory $baseline.Discovery $candidate.Discovery
        $comparison.resultsEqual = Test-SameInventory $baseline.Result $candidate.Result
        $qualified = $qualified -and $baseline.Summary.succeeded -and $candidate.Summary.succeeded -and
            $comparison.discoveryEqual -and $comparison.resultsEqual
    }
    $report.qualified = $qualified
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

$json = $report | ConvertTo-Json -Depth 6
if ($env:GITHUB_STEP_SUMMARY) {
    @('## VSTest project SDK qualification', '', '```json', $json, '```') |
        Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Encoding utf8
}
Write-Output $json
if (-not $report.qualified) { exit 1 }
