# On Windows PowerShell 5.1 (.NET Framework 4.x) ZipFile may store "\" in entry names,
# which the updater does not read as folders; PowerShell 7 always writes "/".
#Requires -Version 7.0
<#
.SYNOPSIS
Creates a .cdpipatch from a portable build, in the format ApplicationUpdateService expects:

    requirements.json        {"patch_urls": [...], "version": "x.y.z.w"}
    CDPIUI/catalog.cat       catalog of every other file in CDPIUI/
    CDPIUI/update-manifest.json  authenticated requirements in signed manifest mode
    CDPIUI/...               files that differ from the previous portable build

Update.exe cannot replace itself, so a new updater is shipped as _Update.exe and the tray
renames it on its next start.

The application accepts only catalogs signed by a pinned certificate. Pass that certificate
with -CertificatePath, otherwise the patch is built with an unsigned catalog and is rejected.
#>
param(
    [Parameter(Mandatory = $true)] [string] $CurrentDir,
    [string] $PreviousZip = "",
    [Parameter(Mandatory = $true)] [string] $Version,
    [string[]] $PatchUrls = @(),
    [string] $OutPatch = "patch.cdpipatch",
    [string] $CertificatePath = "",
    [string] $CertificatePassword = "",
    [string] $TimestampServer = "",
    [switch] $SignedManifest,
    [string] $PatchDependenciesJson = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

# Match the version 1 reader in UpdatePackageManifest and the layer reader's 1 MiB limit.
$manifestMaxBytes = 1MB

function Read-PatchDependencies {
    param([string] $Json, [Version] $MainVersion)

    if ([Text.Encoding]::UTF8.GetByteCount($Json) -gt $manifestMaxBytes) {
        throw 'Patch dependencies exceed 1 MiB.'
    }

    $document = [Text.Json.JsonDocument]::Parse($Json)
    try {
        $root = $document.RootElement
        if ($root.ValueKind -ne [Text.Json.JsonValueKind]::Array -or $root.GetArrayLength() -gt 1024) {
            throw 'Patch dependencies must be a JSON array with at most 1024 entries.'
        }

        $previousVersion = $null
        $seenUrls = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        $seenCatalogs = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($entry in $root.EnumerateArray()) {
            if ($entry.ValueKind -ne [Text.Json.JsonValueKind]::Object) {
                throw 'Each patch dependency must be an object.'
            }
            $fields = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::Ordinal)
            foreach ($member in $entry.EnumerateObject()) {
                if ($member.Name -cnotin 'url', 'version', 'catalog_sha256' -or
                    $member.Value.ValueKind -ne [Text.Json.JsonValueKind]::String -or
                    -not $fields.TryAdd($member.Name, $member.Value.GetString())) {
                    throw 'Patch dependencies require unique string fields url, version and catalog_sha256.'
                }
            }
            if ($fields.Count -ne 3) { throw 'Patch dependencies require url, version and catalog_sha256.' }

            $uri = $null
            if (-not [Uri]::TryCreate($fields['url'], [UriKind]::Absolute, [ref]$uri) -or $uri.Scheme -cne 'https') {
                throw 'A patch dependency URL must be absolute HTTPS.'
            }
            $version = $null
            if (-not [Version]::TryParse($fields['version'], [ref]$version) -or
                $version.ToString() -cne $fields['version']) {
                throw 'A patch dependency version must be canonical, for example 1.2.3.4.'
            }
            if (($null -ne $previousVersion -and $version -le $previousVersion) -or $version -ge $MainVersion) {
                throw 'Patch dependency versions must be strictly increasing and older than the main version.'
            }
            if ($fields['catalog_sha256'] -cnotmatch '^[0-9a-f]{64}\z') {
                throw 'A patch dependency catalog SHA-256 must contain 64 lowercase hexadecimal characters.'
            }
            if (-not $seenUrls.Add($fields['url']) -or -not $seenCatalogs.Add($fields['catalog_sha256'])) {
                throw 'Patch dependency URLs and catalog SHA-256 values must be unique.'
            }

            [pscustomobject][ordered]@{
                url = $fields['url']
                version = $fields['version']
                catalog_sha256 = $fields['catalog_sha256']
            }
            $previousVersion = $version
        }
    } finally {
        $document.Dispose()
    }
}

if (-not (Test-Path -LiteralPath $CurrentDir -PathType Container)) { throw "CurrentDir not found: $CurrentDir" }
if ($Version -notmatch '^\d+(\.\d+){1,3}$') { throw "Version must look like 1.2.3.4: $Version" }

$utf8 = [Text.UTF8Encoding]::new($false)
$legacyUrls = @($PatchUrls | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
$manifestJson = $null
if ($SignedManifest) {
    if ([string]::IsNullOrWhiteSpace($CertificatePath)) { throw 'Signed manifests require a catalog certificate.' }
    if ($legacyUrls.Count -ne 0) { throw 'Supply signed dependency identities instead of PatchUrls in signed manifest mode.' }
    $mainVersion = $null
    if (-not [Version]::TryParse($Version, [ref]$mainVersion) -or $mainVersion.ToString() -cne $Version) {
        throw 'The signed patch version must be canonical, for example 1.2.3.4.'
    }
    $dependencies = @(
        if (-not [string]::IsNullOrWhiteSpace($PatchDependenciesJson)) {
            Read-PatchDependencies -Json $PatchDependenciesJson -MainVersion $mainVersion
        }
    )
    # The outer legacy document is a projection of the same version and dependency list.
    $legacyUrls = @($dependencies | ForEach-Object { $_.url })
    $manifestJson = ConvertTo-Json -Depth 4 -InputObject ([ordered]@{
        format_version = 1
        product = 'CDPIUI'
        version = $Version
        dependencies = $dependencies
    })
    if ($utf8.GetByteCount($manifestJson) -gt $manifestMaxBytes) { throw 'The update manifest exceeds 1 MiB.' }
} elseif (-not [string]::IsNullOrWhiteSpace($PatchDependenciesJson)) {
    throw 'PatchDependenciesJson requires signed manifest mode.'
}

$CurrentDir = (Resolve-Path -LiteralPath $CurrentDir).Path
$work = Join-Path ([IO.Path]::GetTempPath()) ("cdpipatch_" + [Guid]::NewGuid().ToString("N"))
$prevDir = Join-Path $work "prev"
$payload = Join-Path $work "payload"
$layer = Join-Path $payload "CDPIUI"
New-Item -ItemType Directory -Path $prevDir, $layer -Force | Out-Null

try {
    if (-not [string]::IsNullOrWhiteSpace($PreviousZip)) {
        if (-not (Test-Path -LiteralPath $PreviousZip)) { throw "PreviousZip not found: $PreviousZip" }
        Write-Output "Comparing with $PreviousZip"
        Expand-Archive -LiteralPath $PreviousZip -DestinationPath $prevDir -Force
    } else {
        Write-Output "No previous build: the patch contains every file."
    }

    $changed = New-Object System.Collections.Generic.List[string]
    foreach ($file in Get-ChildItem -LiteralPath $CurrentDir -Recurse -File) {
        $rel = $file.FullName.Substring($CurrentDir.Length).TrimStart('\', '/')
        if ($rel -iin "catalog.cat", "update-manifest.json") { continue }
        $target = if ($rel -ieq "Update.exe") { "_Update.exe" } else { $rel }

        $prevPath = Join-Path $prevDir $target
        if ((Test-Path -LiteralPath $prevPath) -and
            (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash -eq (Get-FileHash -LiteralPath $prevPath -Algorithm SHA256).Hash) {
            continue
        }

        $dest = Join-Path $layer $target
        New-Item -ItemType Directory -Path (Split-Path $dest) -Force | Out-Null
        Copy-Item -LiteralPath $file.FullName -Destination $dest
        $changed.Add($target)
    }

    if ($changed.Count -eq 0) { throw "Nothing changed since the previous build." }
    Write-Output ("Changed files: {0}" -f $changed.Count)
    $changed | ForEach-Object { Write-Output " - $_" }

    if ($SignedManifest) {
        [IO.File]::WriteAllText((Join-Path $layer "update-manifest.json"), $manifestJson, $utf8)
    }

    # Create the catalog after the manifest so its signature covers the requirements.
    # The catalog is created outside the layer so that it does not list itself.
    $catalog = Join-Path $work "catalog.cat"
    New-FileCatalog -Path $layer -CatalogFilePath $catalog -CatalogVersion 2.0 | Out-Null

    if (-not [string]::IsNullOrWhiteSpace($CertificatePath)) {
        $password = ConvertTo-SecureString $CertificatePassword -AsPlainText -Force
        $cert = Get-PfxCertificate -FilePath $CertificatePath -Password $password
        $signArgs = @{ FilePath = $catalog; Certificate = $cert; HashAlgorithm = "SHA256" }
        if (-not [string]::IsNullOrWhiteSpace($TimestampServer)) { $signArgs.TimestampServer = $TimestampServer }
        $signature = Set-AuthenticodeSignature @signArgs
        if ($null -eq $signature.SignerCertificate) { throw "Cannot sign the catalog: $($signature.StatusMessage)" }
        Write-Output "Catalog signed by $($signature.SignerCertificate.Subject) ($($signature.SignerCertificate.Thumbprint))"
    } else {
        Write-Warning "No certificate given: the catalog is unsigned and the application will refuse this patch."
    }
    Move-Item -LiteralPath $catalog -Destination (Join-Path $layer "catalog.cat")

    $check = Test-FileCatalog -CatalogFilePath (Join-Path $layer "catalog.cat") -Path $layer -FilesToSkip catalog.cat
    if ($check -ne "Valid") { throw "The new catalog does not match the patch files: $check" }

    $requirements = [ordered]@{
        patch_urls = $legacyUrls
        version    = $Version
    }
    $json = ConvertTo-Json -InputObject $requirements -Depth 3
    [IO.File]::WriteAllText((Join-Path $payload "requirements.json"), $json, $utf8)

    $outPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutPatch)
    if (Test-Path -LiteralPath $outPath) { Remove-Item -LiteralPath $outPath -Force }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($payload, $outPath)
    Write-Output "Patch created: $OutPatch"
}
finally {
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
