param(
    [Parameter(Mandatory)] [string] $Repository,
    [string] $Tag = '',
    [string] $LegacySha256 = '',
    [Parameter(Mandatory)] [string] $OutputPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($Tag -eq 'none') { return }
if ($Repository -notmatch '\A[A-Za-z0-9][A-Za-z0-9-]*/[A-Za-z0-9_.-]+\z' -or
    ($Repository -split '/')[-1] -in '.', '..') {
    throw 'The previous repository must use the GitHub OWNER/REPO format.'
}
if ($LegacySha256 -and $LegacySha256 -notmatch '\A[0-9a-f]{64}\z') {
    throw 'The previous SHA-256 must contain exactly 64 hexadecimal characters.'
}

$output = [IO.Path]::GetFullPath($OutputPath)
if (Test-Path -LiteralPath $output) {
    throw "The previous archive output already exists: $output"
}

$hasTag = -not [string]::IsNullOrWhiteSpace($Tag)
$releasePath = if ($hasTag) { 'tags/' + [Uri]::EscapeDataString($Tag) } else { 'latest' }
$metadata = gh api --hostname github.com "/repos/$Repository/releases/$releasePath"
if ($LASTEXITCODE -ne 0) {
    throw "Cannot read release metadata from $Repository."
}
$release = ConvertFrom-Json -InputObject ($metadata -join [Environment]::NewLine)
$resolvedTag = [string] $release.tag_name
if ([string]::IsNullOrWhiteSpace($resolvedTag) -or ($hasTag -and $resolvedTag -cne $Tag)) {
    throw 'GitHub did not return the expected release tag.'
}

$assets = @($release.assets | Where-Object { $_.name -ceq '_portable.zip' })
if ($assets.Count -ne 1) {
    throw "Expected exactly one _portable.zip in release $resolvedTag."
}
$digestProperty = $assets[0].PSObject.Properties['digest']
$digest = if ($null -ne $digestProperty) { [string] $digestProperty.Value } else { '' }
if ($digest -match '\Asha256:([0-9a-f]{64})\z') {
    $expected = $Matches[1]
    if ($LegacySha256 -and $LegacySha256 -ne $expected) {
        throw 'The supplied previous SHA-256 differs from the published digest.'
    }
}
elseif ($digest) {
    throw 'GitHub returned an invalid SHA-256 digest for _portable.zip.'
}
elseif ($hasTag -and $LegacySha256) {
    $expected = $LegacySha256
}
else {
    throw 'The previous archive has no published SHA-256. Supply an exact tag and a trusted previous SHA-256, or select a full patch.'
}

# Stage beside the output so publishing the verified file is a same-volume move.
$temporary = Join-Path ([IO.Path]::GetDirectoryName($output)) ('.previous-portable-' + [Guid]::NewGuid() + '.zip')
try {
    gh release download --repo "github.com/$Repository" --pattern '_portable.zip' --output $temporary -- $resolvedTag | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "Cannot download _portable.zip from $Repository release $resolvedTag."
    }

    $actual = (Get-FileHash -LiteralPath $temporary -Algorithm SHA256).Hash
    if ($actual -ne $expected) {
        throw "SHA-256 mismatch for _portable.zip from $Repository release $resolvedTag."
    }

    [IO.File]::Move($temporary, $output)
    Write-Output $output
}
finally {
    if (Test-Path -LiteralPath $temporary) {
        Remove-Item -LiteralPath $temporary -Force
    }
}
