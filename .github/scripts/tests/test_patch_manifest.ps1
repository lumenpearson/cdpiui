#Requires -Version 7.0
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Catalog commands stand in for the Windows APIs. Test the files the writer presents
# for signing, and the final ZIP. Native catalog coverage needs a Windows fixture.
function New-FileCatalog {
    param($Path, $CatalogFilePath, $CatalogVersion)
    $manifest = Join-Path $Path 'update-manifest.json'
    $contents = if (Test-Path -LiteralPath $manifest) {
        (Get-FileHash -LiteralPath $manifest -Algorithm SHA256).Hash
    } else { 'legacy' }
    [IO.File]::WriteAllText($CatalogFilePath, $contents)
}

function Test-FileCatalog {
    param($CatalogFilePath, $Path, $FilesToSkip)
    return 'Valid'
}

function Get-PfxCertificate {
    param($FilePath, $Password)
    return [pscustomobject]@{ Subject = 'Test'; Thumbprint = 'Test' }
}

function Set-AuthenticodeSignature {
    param($FilePath, $Certificate, $HashAlgorithm)
    return [pscustomobject]@{ SignerCertificate = $Certificate }
}

$writer = Join-Path $PSScriptRoot '../make_patch.ps1'
$work = Join-Path ([IO.Path]::GetTempPath()) ('cdpipatch_test_' + [Guid]::NewGuid().ToString('N'))
try {
    $current = New-Item -ItemType Directory -Path (Join-Path $work 'current')
    Set-Content -LiteralPath (Join-Path $current.FullName 'CDPIUI.txt') -Value 'test payload'
    $patch = Join-Path $work 'candidate.cdpipatch'
    $arguments = @{
        CurrentDir = $current.FullName
        Version = '2.0.0.0'
        OutPatch = $patch
    }

    & $writer @arguments -PatchUrls 'https://example.test/legacy' | Out-Null
    $legacy = Join-Path $work 'legacy'
    [IO.Compression.ZipFile]::ExtractToDirectory($patch, $legacy)
    $legacyRequirements = Get-Content -Raw -LiteralPath (Join-Path $legacy 'requirements.json') | ConvertFrom-Json
    if ($legacyRequirements.patch_urls[0] -cne 'https://example.test/legacy' -or
        (Test-Path -LiteralPath (Join-Path $legacy 'CDPIUI/update-manifest.json'))) {
        throw 'The default patch no longer uses the legacy layout.'
    }

    $signedArguments = @{ CertificatePath = 'fixture.pfx'; CertificatePassword = 'fixture' }
    & $writer @arguments @signedArguments -SignedManifest | Out-Null
    $standalone = Join-Path $work 'standalone'
    [IO.Compression.ZipFile]::ExtractToDirectory($patch, $standalone)
    $standaloneManifest = Get-Content -Raw -LiteralPath (Join-Path $standalone 'CDPIUI/update-manifest.json') |
        ConvertFrom-Json
    if ($standaloneManifest.dependencies -isnot [array] -or $standaloneManifest.dependencies.Count -ne 0) {
        throw 'A standalone manifest requires an empty dependency array.'
    }

    $first = 'https://example.test/prior1'
    $second = 'https://example.test/prior2'
    $digest = 'a' * 64
    $dependencies = ConvertTo-Json -Compress -InputObject @(
        @{ url = $first; version = '1.0.0.0'; catalog_sha256 = $digest }
        @{ url = $second; version = '1.1.0.0'; catalog_sha256 = 'b' * 64 }
    )
    & $writer @arguments @signedArguments -SignedManifest -PatchDependenciesJson $dependencies | Out-Null
    $signed = Join-Path $work 'signed'
    [IO.Compression.ZipFile]::ExtractToDirectory($patch, $signed)
    $manifestPath = Join-Path $signed 'CDPIUI/update-manifest.json'
    $manifest = Get-Content -Raw -LiteralPath $manifestPath | ConvertFrom-Json
    $requirements = Get-Content -Raw -LiteralPath (Join-Path $signed 'requirements.json') | ConvertFrom-Json
    $catalog = Get-Content -Raw -LiteralPath (Join-Path $signed 'CDPIUI/catalog.cat')
    if ($manifest.format_version -cne 1 -or $manifest.product -cne 'CDPIUI' -or
        $manifest.version -cne $requirements.version -or $manifest.dependencies.Count -ne 2 -or
        $manifest.dependencies[0].catalog_sha256 -cne $digest -or
        $manifest.dependencies[1].version -cne '1.1.0.0' -or
        ($manifest.dependencies.url -join ' ') -cne "$first $second" -or
        ($requirements.patch_urls -join ' ') -cne "$first $second" -or
        $catalog -cne (Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256).Hash) {
        throw 'The catalog input or legacy projection differs from the signed manifest.'
    }

    $expectedPatch = (Get-FileHash -LiteralPath $patch -Algorithm SHA256).Hash
    try {
        & $writer @arguments @signedArguments -SignedManifest `
            -PatchDependenciesJson $dependencies.Replace('1.1.0.0', '1.0.0.0') | Out-Null
        throw 'The writer accepted dependencies with repeated versions.'
    } catch {
        if ($_.Exception.Message -notlike '*strictly increasing*') { throw }
    }
    if ((Get-FileHash -LiteralPath $patch -Algorithm SHA256).Hash -cne $expectedPatch) {
        throw 'Invalid dependencies changed the previous output.'
    }

    Write-Output 'Patch manifest writer fixture passed.'
} finally {
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
}
