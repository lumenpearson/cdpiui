param(
    [string] $MsiPath = (Join-Path $PSScriptRoot '../../../NewSetup/bin/x64/Release/NewSetup.msi')
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# Read the package that CI will upload. Do not start a Windows Installer session.
$installer = New-Object -ComObject WindowsInstaller.Installer
$database = $installer.OpenDatabase((Get-Item -LiteralPath $MsiPath).FullName, 0)

function Get-MsiRow([string] $Table, [string] $Key, [string] $Value, [string[]] $Fields) {
    $columns = ($Fields | ForEach-Object { '`' + $_ + '`' }) -join ','
    $query = 'SELECT {0} FROM `{1}` WHERE `{2}` = ?' -f $columns, $Table, $Key
    $parameter = $installer.CreateRecord(1)
    $parameter.StringData(1) = $Value
    $view = $database.OpenView($query)
    $null = $view.Execute($parameter)
    try {
        $record = $view.Fetch()
        if ($null -eq $record -or $null -ne $view.Fetch()) {
            throw "Expected one row in $Table with $Key = $Value."
        }
        $row = @{}
        for ($i = 0; $i -lt $Fields.Length; $i++) {
            $field = $Fields[$i]
            $row[$field] = if ($field -eq 'Data') { $record.DataSize($i + 1) } else { $record.StringData($i + 1) }
        }
        return $row
    }
    finally {
        $null = $view.Close()
    }
}

function Assert-InstalledImage([string] $FileId, [string] $Name, [string] $ComponentId) {
    $file = Get-MsiRow File File $FileId FileName,Component_
    $component = Get-MsiRow Component Component $file.Component_ ComponentId,Directory_,KeyPath
    if (($file.FileName -split '\|')[-1] -cne $Name -or $component.KeyPath -cne $FileId -or
        $component.Directory_ -cne 'INSTALLLOCATION' -or $component.ComponentId -ne $ComponentId) {
        throw "The registered key path or component identity changed for $Name."
    }
}

function Get-ActionSequence([string] $Action, [string] $Condition) {
    $row = Get-MsiRow InstallExecuteSequence Action $Action Sequence,Condition
    if ($PSBoundParameters.ContainsKey('Condition') -and $row.Condition -cne $Condition) {
        throw "Unexpected condition for $Action in InstallExecuteSequence: $($row.Condition)"
    }
    if ([int]$row.Sequence -le 0) { throw "Expected a positive sequence for $Action." }
    return [int]$row.Sequence
}

# Keep the identities of the previous per-machine installation that the guard resolves.
$upgradeCode = '{AB14590E-0D10-416F-9A0E-07E63074B603}'
$property = Get-MsiRow Property Property UpgradeCode Value
$upgrade = Get-MsiRow Upgrade ActionProperty WIX_UPGRADE_DETECTED UpgradeCode
if ($property.Value -ne $upgradeCode -or $upgrade.UpgradeCode -ne $upgradeCode) {
    throw 'The product and the major upgrade must use the existing CDPI UI UpgradeCode.'
}
Assert-InstalledImage TrayIconExe CDPIUI_TrayIcon.exe '{D7BDD049-C3FC-5C17-A81B-B74B79C276A8}'
Assert-InstalledImage CdpiUiExe CDPIUI.exe '{41978266-6791-54CF-9DF9-F59F40971A31}'

$cleanup = Get-ActionSequence UninstallCleanup 'REMOVE="ALL" AND NOT UPGRADINGPRODUCTCODE'
$launch = Get-ActionSequence LaunchApp 'NOT Installed AND NOT REMOVE AND UILevel >= 4'
if ($cleanup -ge (Get-ActionSequence RemoveFiles) -or $launch -le (Get-ActionSequence InstallFinalize)) {
    throw 'The normal uninstall cleanup or application launch changed order.'
}

$find = Get-ActionSequence FindRelatedProducts
$validate = Get-ActionSequence InstallValidate
$remove = Get-ActionSequence RemoveExistingProducts
$check = Get-ActionSequence CheckPriorTray 'WIX_UPGRADE_DETECTED AND NOT Installed AND NOT REMOVE'
if ($check -le $find -or $check -ge $validate -or $check -ge $remove) {
    throw 'CheckPriorTray must run after product discovery and before validation and removal.'
}

# Type 1 calls a DLL in the Binary table synchronously and checks its return code.
$action = Get-MsiRow CustomAction Action CheckPriorTray Type,Source,Target
if ($action.Type -ne '1' -or $action.Target -cne 'CheckPriorTray' -or !$action.Source) {
    throw 'Expected an immediate, checked CheckPriorTray DLL action.'
}
$binary = Get-MsiRow Binary Name $action.Source Data
if ($binary.Data -le 0) { throw 'The embedded Tray upgrade DLL is empty.' }

Write-Output "MSI Tray upgrade checks passed. Discovery $find, guard $check, validation $validate, removal $remove."
