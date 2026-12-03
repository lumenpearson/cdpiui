$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

. (Join-Path $PSScriptRoot '../gitlab_release_scope_policy.ps1')

Assert-GitLabReleaseScopes -Scopes @('read_api', 'read_repository', 'read_registry')
$singleScopeResponse = '{"scopes":["read_api"]}' | ConvertFrom-Json
Assert-GitLabReleaseScopes -Scopes $singleScopeResponse.scopes
Assert-GitLabReleaseScopes -Scopes @()

function Assert-InvalidScopeList([object] $Scopes) {
    try {
        Assert-GitLabReleaseScopes -Scopes $Scopes
    }
    catch [IO.InvalidDataException] {
        return
    }
    throw 'The scope policy accepted a value that was not an array of strings.'
}

Assert-InvalidScopeList -Scopes 'read_api'
Assert-InvalidScopeList -Scopes @('read_api', 7)
Assert-InvalidScopeList -Scopes (,@())
Assert-InvalidScopeList -Scopes $null

$rejected = $false
try {
    Assert-GitLabReleaseScopes -Scopes @('fixture-unlisted-scope')
}
catch {
    if ($_.Exception.Message -notlike '*Use read scopes only, because the application makes the token public.') {
        throw
    }
    $rejected = $true
}
if (-not $rejected) {
    throw 'The scope policy accepted a name outside the existing allowlist.'
}

Write-Output 'GitLab release scope-list tests passed.'
