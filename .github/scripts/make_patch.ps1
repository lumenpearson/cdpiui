# On Windows PowerShell 5.1 (.NET Framework 4.x) ZipFile may store "\" in entry names,
# which the updater does not read as folders; PowerShell 7 always writes "/".
#Requires -Version 7.0
<#
.SYNOPSIS
Creates a .cdpipatch from a portable build, in the format ApplicationUpdateService expects:

    CDPIUI/update-manifest.json  signed product, version and ordered dependency identities
    CDPIUI/catalog.cat           catalog of every other file in CDPIUI/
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
    [string] $TimestampServer = ""
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Read-PatchDependency {
    param(
        [Parameter(Mandatory = $true)] [string] $Url,
        [Parameter(Mandatory = $true)] [string] $Directory
    )

    $uri = $null
    if (-not [Uri]::TryCreate($Url, [UriKind]::Absolute, [ref]$uri) -or $uri.Scheme -cne "https") {
        throw "A patch dependency URL must be absolute HTTPS: $Url"
    }

    New-Item -ItemType Directory -Path $Directory -Force | Out-Null
    $archive = Join-Path $Directory "patch.cdpipatch"
    Invoke-WebRequest -Uri $Url -OutFile $archive | Out-Null

    $extracted = Join-Path $Directory "extracted"
    [IO.Compression.ZipFile]::ExtractToDirectory($archive, $extracted)
    $dependencyLayer = Join-Path $extracted "CDPIUI"
    $dependencyCatalog = Join-Path $dependencyLayer "catalog.cat"
    $dependencyManifest = Join-Path $dependencyLayer "update-manifest.json"
    if (-not (Test-Path -LiteralPath $dependencyCatalog -PathType Leaf) -or
        -not (Test-Path -LiteralPath $dependencyManifest -PathType Leaf)) {
        throw "Patch dependency has no signed manifest or catalog: $Url"
    }

    $check = Test-FileCatalog -CatalogFilePath $dependencyCatalog -Path $dependencyLayer -FilesToSkip catalog.cat
    if ($check -ne "Valid") { throw "Patch dependency catalog does not match its files: $Url ($check)" }

    $manifest = Get-Content -LiteralPath $dependencyManifest -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($manifest.format_version -ne 1 -or [string]$manifest.product -cne "CDPIUI") {
        throw "Patch dependency has an unsupported manifest: $Url"
    }
    $dependencyVersion = $null
    if (-not [Version]::TryParse([string]$manifest.version, [ref]$dependencyVersion) -or
        $dependencyVersion.ToString() -cne [string]$manifest.version) {
        throw "Patch dependency has a noncanonical version: $Url"
    }

    [pscustomobject][ordered]@{
        url            = $Url
        version        = $dependencyVersion.ToString()
        catalog_sha256 = (Get-FileHash -LiteralPath $dependencyCatalog -Algorithm SHA256).Hash.ToLowerInvariant()
    }
}

if (-not (Test-Path -LiteralPath $CurrentDir -PathType Container)) { throw "CurrentDir not found: $CurrentDir" }
if ($Version -notmatch '^\d+(\.\d+){1,3}$') { throw "Version must look like 1.2.3.4: $Version" }
$mainVersion = [Version]$Version
$Version = $mainVersion.ToString()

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
        if ($rel -ieq "catalog.cat" -or $rel -ieq "update-manifest.json") { continue }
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

    $dependencies = @()
    $dependencyIndex = 0
    foreach ($patchUrl in @($PatchUrls | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })) {
        $dependencyDirectory = Join-Path $work ("dependency_" + ($dependencyIndex++).ToString())
        $dependencies += Read-PatchDependency -Url $patchUrl -Directory $dependencyDirectory
    }
    $dependencies = @($dependencies | Sort-Object { [Version]$_.version })
    if ($dependencies.Count -gt 1024) { throw "A patch cannot have more than 1024 dependencies." }

    $seenUrls = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $seenCatalogs = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $previousDependencyVersion = $null
    foreach ($dependency in $dependencies) {
        $dependencyVersion = [Version]$dependency.version
        if (($null -ne $previousDependencyVersion -and $dependencyVersion -le $previousDependencyVersion) -or
            $dependencyVersion -ge $mainVersion) {
            throw "Patch dependency versions must be unique, increasing and older than $Version."
        }
        if (-not $seenUrls.Add($dependency.url) -or -not $seenCatalogs.Add($dependency.catalog_sha256)) {
            throw "Patch dependency URLs and catalog identities must be unique."
        }
        $previousDependencyVersion = $dependencyVersion
    }

    $manifest = [ordered]@{
        format_version = 1
        product        = "CDPIUI"
        version        = $Version
        dependencies   = @($dependencies)
    }
    $manifestJson = ConvertTo-Json -InputObject $manifest -Depth 5
    [IO.File]::WriteAllText(
        (Join-Path $layer "update-manifest.json"),
        $manifestJson,
        (New-Object System.Text.UTF8Encoding($false)))

    # The catalog is created after the manifest and outside the layer so it authenticates the
    # control data without listing itself.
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

    $outPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutPatch)
    if (Test-Path -LiteralPath $outPath) { Remove-Item -LiteralPath $outPath -Force }
    [IO.Compression.ZipFile]::CreateFromDirectory($payload, $outPath)
    Write-Output "Patch created: $OutPatch"
}
finally {
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}
