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
    DownloadExitCode = 0
}

function gh {
    $fixture.Calls.Add(@($args))
    $global:LASTEXITCODE = 0
    switch ($args[0]) {
        'api' {
            return @{
                tag_name = $fixture.Tag
                assets = @(
                    @{ name = 'Setup.msi'; digest = $null }
                    @{ name = '_portable.zip'; digest = $fixture.Digest }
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

function Assert-Rejected([string] $tag, [string] $legacyHash, [int] $expectedCalls, [string] $reason) {
    $fixture.Calls.Clear()
    $failure = $null
    try {
        & $download -Repository 'example/cdpiui' -Tag $tag -LegacySha256 $legacyHash -OutputPath $output | Out-Null
    }
    catch {
        $failure = $_
    }
    Assert-That ($null -ne $failure) "Expected rejection: $reason"
    Assert-That ($fixture.Calls.Count -eq $expectedCalls) "Wrong number of calls: $reason"
    Assert-That (-not (Test-Path -LiteralPath $output)) "Published rejected archive: $reason"
    Assert-That (@(Get-ChildItem -LiteralPath $scratch -Force).Count -eq 0) "Left temporary files: $reason"
}

$completed = $false
try {
    $published = & $download -Repository 'example/cdpiui' -OutputPath $output
    Assert-That ($published -eq $output) 'Matching SHA-256 did not publish the path.'
    Assert-That ([IO.File]::ReadAllText($output) -ceq 'abc') 'The published bytes changed.'
    Assert-That ($fixture.Calls[0][-1] -eq '/repos/example/cdpiui/releases/latest') 'The default did not resolve the latest release.'
    Assert-That ($fixture.Calls[1][-1] -eq $fixture.Tag) 'The download did not use the resolved tag.'
    Remove-Item -LiteralPath $output

    $fixture.Digest = $null
    $fixture.Calls.Clear()
    $published = & $download -Repository 'example/cdpiui' -Tag $fixture.Tag -LegacySha256 $expectedHash -OutputPath $output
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
    $published = & $download -Repository 'example/cdpiui' -Tag 'none' -OutputPath $output
    Assert-That ($null -eq $published) 'Full patch mode returned a previous archive path.'
    Assert-That ($fixture.Calls.Count -eq 0) 'Full patch mode contacted GitHub.'
    Assert-That ([IO.File]::ReadAllText($output) -ceq 'existing file') 'Full patch mode changed an existing file.'
    Remove-Item -LiteralPath $output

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
