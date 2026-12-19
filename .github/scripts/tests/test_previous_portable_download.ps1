$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$download = Join-Path $PSScriptRoot '../download_previous_portable.ps1'
if (-not (Test-Path -LiteralPath $download -PathType Leaf)) {
    throw 'The release workflow has no verified previous portable download command.'
}

$expectedHash = 'ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad'
$scratch = [IO.Directory]::CreateTempSubdirectory('cdpiui-previous-portable-test-').FullName
$output = Join-Path $scratch 'previous.zip'
$fixture = @{
    Digest = "sha256:$expectedHash"
    Tag = 'release/1.2.3'
    Bytes = 'abc'
    Calls = [Collections.Generic.List[object]]::new()
    MetadataExitCode = 0
    PortableCount = 1
    DownloadExitCode = 0
}

function gh {
    $fixture.Calls.Add(@($args))
    $global:LASTEXITCODE = 0
    switch ($args[0]) {
        'api' {
            $global:LASTEXITCODE = $fixture.MetadataExitCode
            if ($fixture.MetadataExitCode) { return }
            return @{
                tag_name = $fixture.Tag
                assets = @(
                    @{ name = 'Setup.msi'; digest = $null }
                    for ($i = 0; $i -lt $fixture.PortableCount; $i++) {
                        @{ name = '_portable.zip'; digest = $fixture.Digest }
                    }
                )
            } | ConvertTo-Json -Compress -Depth 5
        }
        'release' {
            $outputIndex = [Array]::IndexOf($args, '--output') + 1
            [IO.File]::WriteAllText($args[$outputIndex], $fixture.Bytes)
            $global:LASTEXITCODE = $fixture.DownloadExitCode
        }
        default { throw "Unexpected fake GitHub CLI command: $($args[0])" }
    }
}

function Assert-That([bool] $condition, [string] $message) {
    if (-not $condition) { throw $message }
}

function Assert-Rejected([string] $tag, [string] $legacyHash, [int] $expectedCalls, [string] $reason,
                         [hashtable] $options = @{ OutputPath = $output }, [string] $message = '*') {
    $fixture.Calls.Clear()
    $failure = $null
    try {
        & $download -Repository 'example/cdpiui' -Tag $tag -LegacySha256 $legacyHash @options | Out-Null
    }
    catch {
        $failure = $_
    }
    Assert-That ($null -ne $failure) "Expected rejection: $reason"
    Assert-That ($failure.Exception.Message -like $message) "Missing recovery guidance: $reason"
    Assert-That ($fixture.Calls.Count -eq $expectedCalls) "Wrong number of calls: $reason"
    Assert-That (-not (Test-Path -LiteralPath $output)) "Published rejected archive: $reason"
    Assert-That (@(Get-ChildItem -LiteralPath $scratch -Force).Count -eq 0) "Left temporary files: $reason"
}

$completed = $false
try {
    $fixture.MetadataExitCode = 1
    Assert-Rejected '' '' 1 'missing release' @{ OutputPath = $output } '*previous_repository*previous_tag*none*'
    $check = @{ CheckOnly = $true }
    Assert-Rejected '' '' 1 'missing release at preflight' $check '*previous_repository*previous_tag*none*'
    $fixture.MetadataExitCode = 0
    foreach ($count in 0, 2) {
        $fixture.PortableCount = $count
        Assert-Rejected '' '' 1 "found $count portable assets" $check '*exactly one*'
    }
    $fixture.PortableCount = 1
    Assert-Rejected 'wrong-tag' '' 1 'unexpected tag' $check '*expected release tag*'
    Assert-Rejected 'None' '' 1 'a differently cased tag must not select a full patch' $check '*expected release tag*'

    $fixture.Calls.Clear()
    $baseline = & $download -Repository 'example/cdpiui' -CheckOnly
    Assert-That ($baseline -cmatch '^[0-9A-F]{64}$') 'The preflight output must be a single safe identifier.'
    Assert-That ($fixture.Calls.Count -eq 1 -and $fixture.Calls[0][0] -eq 'api') 'Preflight must only read metadata.'
    Assert-That (@(Get-ChildItem -LiteralPath $scratch -Force).Count -eq 0) 'Preflight wrote a file.'
    $pinned = @{ OutputPath = $output; ExpectedBaseline = $baseline }
    $tagBefore = $fixture.Tag
    $fixture.Tag = 'another-tag'
    Assert-Rejected '' '' 1 'latest release changed' $pinned '*changed*'
    $fixture.Tag = $tagBefore
    $fixture.Digest = 'sha256:' + ('b' * 64)
    Assert-Rejected '' '' 1 'asset digest changed' $pinned '*changed*'
    $fixture.Digest = "sha256:$expectedHash"
    Assert-Rejected 'none' '' 0 'unexpected switch to full patch' $pinned
    Assert-Rejected '' '' 0 'empty preflight output' @{ OutputPath = $output; ExpectedBaseline = '' }
    $fixture.Calls.Clear()
    $published = & $download -Repository 'example/cdpiui' @pinned
    Assert-That ($published -eq $output) 'Matching SHA-256 did not publish the path.'
    Assert-That ([IO.File]::ReadAllText($output) -ceq 'abc') 'The published bytes changed.'
    Assert-That ($fixture.Calls[0][-1] -eq '/repos/example/cdpiui/releases/latest') 'The default did not resolve the latest release.'
    Assert-That ($fixture.Calls[1][-1] -eq $fixture.Tag) 'The download did not use the resolved tag.'
    Remove-Item -LiteralPath $output

    $fixture.Digest = $null
    $fixture.Calls.Clear()
    Assert-Rejected $fixture.Tag '' 1 'legacy asset without a pin at preflight' $check '*trusted previous SHA-256*'
    $legacy = & $download -Repository 'example/cdpiui' -Tag $fixture.Tag -LegacySha256 $expectedHash -CheckOnly
    $fixture.Calls.Clear()
    $published = & $download -Repository 'example/cdpiui' -Tag $fixture.Tag -LegacySha256 $expectedHash -OutputPath $output -ExpectedBaseline $legacy
    Assert-That ($published -eq $output) 'A matching legacy pin for an exact tag did not publish.'
    Assert-That ($fixture.Calls[0][-1] -eq '/repos/example/cdpiui/releases/tags/release%2F1.2.3') 'Explicit release tag was not encoded.'
    Remove-Item -LiteralPath $output

    Assert-Rejected $fixture.Tag '' 1 'missing published digest'
    Assert-Rejected '' $expectedHash 1 'legacy pin without an explicit tag'
    Assert-Rejected $fixture.Tag 'wrong' 0 'malformed legacy pin'

    $fixture.Digest = "sha256:$expectedHash"
    Assert-Rejected $fixture.Tag ('b' * 64) 1 'legacy pin conflicts with the published digest'
    $fixture.Bytes = 'different ordinary bytes'
    Assert-Rejected $fixture.Tag '' 2 'downloaded bytes differ from the expected digest'

    $fixture.Bytes = 'abc'
    $fixture.DownloadExitCode = 1
    Assert-Rejected $fixture.Tag '' 2 'download fails after writing temporary data'
    $fixture.DownloadExitCode = 0

    $fixture.Digest = 'sha1:example'
    Assert-Rejected $fixture.Tag '' 1 'malformed published digest'

    $fixture.Calls.Clear()
    [IO.File]::WriteAllText($output, 'existing file')
    $full = & $download -Repository 'example/cdpiui' -Tag 'none' -CheckOnly
    Assert-That ($full -ceq 'none') 'Full patch mode must be explicit.'
    $published = & $download -Repository 'example/cdpiui' -Tag 'none' -OutputPath $output -ExpectedBaseline $full
    Assert-That ($null -eq $published) 'Full patch mode returned a previous archive path.'
    Assert-That ($fixture.Calls.Count -eq 0) 'Full patch mode contacted GitHub.'
    Assert-That ([IO.File]::ReadAllText($output) -ceq 'existing file') 'Full patch mode changed an existing file.'
    Remove-Item -LiteralPath $output

    $workflow = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot '../../workflows/build_and_patch.yml')
    $early = $workflow.IndexOf('-CheckOnly')
    $build = $workflow.IndexOf('  build:')
    Assert-That ($build -gt $early) 'The read-only previous release check must run in a separate job.'
    $verifyOnly = $workflow.Substring(0, $build)
    $buildJob = $workflow.Substring($build)
    Assert-That ($verifyOnly.Contains("if: inputs.operation == 'verify-previous'") -and
        $verifyOnly.Contains('$env:PREVIOUS_TAG -ceq ''none''') -and
        $verifyOnly.Contains('steps.baseline.outputs.selection') -and
        $verifyOnly.Contains('-ExpectedBaseline $env:PREVIOUS_BASELINE') -and
        $verifyOnly -notmatch 'secrets\.|upload-artifact|make_patch|create_release_secret') 'The archive check must not use the release job.'
    Assert-That ($buildJob.Contains('needs: previous') -and $buildJob.Contains("if: inputs.operation == 'build'")) 'Only the build selection can reach signing.'
    $verify = $workflow.LastIndexOf('-ExpectedBaseline $env:PREVIOUS_BASELINE')
    Assert-That ($early -ge 0 -and $early -lt $workflow.IndexOf('actions/setup-dotnet@') -and
        $early -lt $workflow.IndexOf('secrets.')) 'Resolve the previous release before setup and secrets.'
    Assert-That ($buildJob.Contains('needs.previous.outputs.selection') -and
        $verify -gt $workflow.IndexOf('Build Setup.msi') -and $verify -lt $workflow.IndexOf('make_patch.ps1')) 'Recheck the baseline before packaging.'
    $completed = $true
    Write-Output 'Verified previous portable download tests passed.'
}
finally {
    if ($completed) {
        Remove-Item -LiteralPath $scratch
    }
    else {
        Write-Warning "Retained failed fixture at $scratch"
    }
}
