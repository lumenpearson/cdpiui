function Assert-GitLabReleaseScopes([object] $Scopes) {
    $invalidScopeList = 'GitLab token scope response must contain an explicit scope list.'
    if ($Scopes -isnot [array]) {
        throw [IO.InvalidDataException]::new($invalidScopeList)
    }
    foreach ($scope in $Scopes) {
        if ($scope -isnot [string]) {
            throw [IO.InvalidDataException]::new($invalidScopeList)
        }
    }

    $unsupported = @($Scopes | Where-Object { $_ -notin @('read_api', 'read_repository', 'read_registry') })
    if ($unsupported.Count -gt 0) {
        throw "STORE_GITLAB_TOKEN has the scopes '$($unsupported -join ', ')'. Use read scopes only, because the application makes the token public."
    }
}
