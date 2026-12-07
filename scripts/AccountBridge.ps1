# Offline account operations. RuntimeBridge owns the global writer lock and runtime/profile inventory.
function Assert-AccountsStopped($snapshot) {
    # A port held by a program that is no LocalExile server (PortsInUse) blocks a start, not this change of files.
    $blocking = @($snapshot.Conflicts | Where-Object { $_ -notin @($snapshot.PortsInUse) })
    Require (-not $blocking.Count) ($blocking -join "`n")
    Require (-not @($snapshot.Services | Where-Object { $_.ProcessId -or $_.WatchProcessId }).Count) 'Close the game and stop LocalExile services before changing player accounts.'
    Require (-not @($script:listeners | Where-Object LocalPort -eq 7000).Count) 'Stop the local account service before changing player accounts.'
    $writers = @($script:processes | Where-Object {
        (-not (Test-GatewayToolMode $_)) -and (
            $_.Name -match '^GameServer\.(Gateway|Auth|Host)(\.exe)?$' -or
            $_.CommandLine -match '(?i)GameServer\.(Gateway|Auth|Host)\.(dll|csproj)(?:["\s]|$)' -or
            ($_.CommandLine -match '(?i)dotnet.+watch' -and $_.CommandLine -match '(?i)GameServer\.(Gateway|Auth|Host)(?:["\s/\\]|$)')
        )
    })
    Require (-not $writers.Count) 'Account changes are read-only while any LocalExile login, Gateway or account-service process is running. Stop those services and close the game, then refresh. Nothing was changed.'
}

function Invoke-AccountData($request) {
    $databases = @(Get-AccountDatabases)
    foreach ($database in $databases) { Assert-Physical $database }
    $arguments = @($databases[0], $script:root) + @($databases | Select-Object -Skip 1)
    $helper = if (Get-Command Get-WaypointHelper -ErrorAction SilentlyContinue) { Get-WaypointHelper } else { $null }
    $OutputEncoding = [Text.UTF8Encoding]::new($false)
    if ($helper) {
        # The process pipe carries the request; credentials are never arguments or temporary files.
        $res = Invoke-WaypointHelper $helper (@('account-data') + $arguments) ($request | ConvertTo-Json -Depth 6 -Compress)
        try { $reply = $res.Stdout | ConvertFrom-Json } catch { throw 'The account-data helper did not return a valid result. No account result can be confirmed.' }
        Require ($res.ExitCode -eq 0 -and $reply.Ok) $(if ($reply.Message) { [string]$reply.Message } else { 'Account data could not be read or changed.' })
        return $reply.Catalog
    }
    $python = Get-Python
    $oldEncoding = $env:PYTHONIOENCODING
    try {
        $env:PYTHONIOENCODING = 'utf-8'
        # The process pipe carries the request; credentials are never arguments or temporary files.
        $raw = ($request | ConvertTo-Json -Depth 6 -Compress) | & $python (Join-Path $PSScriptRoot 'AccountData.py') @arguments
        $code = $LASTEXITCODE
        try { $reply = ($raw -join "`n") | ConvertFrom-Json } catch { throw 'The account-data helper did not return a valid result. No account result can be confirmed.' }
        Require ($code -eq 0 -and $reply.Ok) $(if ($reply.Message) { [string]$reply.Message } else { 'Account data could not be read or changed.' })
        return $reply.Catalog
    } finally { $env:PYTHONIOENCODING = $oldEncoding }
}

function Assert-AccountDatabase($request, [bool]$required) {
    Require ((-not $required -and -not $request.ExpectedDatabase) -or
        ($request.ExpectedDatabase -is [string] -and $request.ExpectedDatabase.Length -gt 0 -and
            (Same-Path $request.ExpectedDatabase $script:savePath))) 'The selected save database changed. Reload accounts and review the action again.'
}

function Manage-Account($snapshot) {
    Assert-AccountsStopped $snapshot
    [Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
    try { $request = [Console]::In.ReadLine() | ConvertFrom-Json } catch { throw 'Could not read the local account change request.' }
    Assert-AccountDatabase $request $true
    Apply-AccountChange $snapshot $request
}

function Apply-AccountChange($snapshot, $request) {
    Assert-AccountsStopped $snapshot
    Require ($request.Action -in @('Rename','Password','Duplicate','Delete')) 'Unknown account change.'
    Backup-Saves $snapshot
    # A backup can take time. Recheck all known writers immediately before beginning the database transaction.
    $checked = Get-Snapshot
    Assert-AccountsStopped $checked
    Set-Stage 'Changing account data' 'Applying the reviewed change in one SQLite transaction. Credentials are not logged.'
    $script:accountData = Invoke-AccountData $request
}
