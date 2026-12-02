[CmdletBinding()]
param(
    [ValidateSet('Start', 'Status', 'Smoke', 'Stop', 'Reset')]
    [string]$Action = 'Status',
    [ValidatePattern('^[0-9a-f]{32}$')]
    [string]$RunId,
    [ValidateSet('None', 'AfterWeb', 'StoragePressure')]
    [string]$FailureMode = 'None',
    [ValidateRange(1, 1024)]
    [int]$StoragePressureMegabytes = 32,
    [ValidateRange(15, 600)]
    [int]$StartupTimeoutSeconds = 120,
    # A fixed Web HTTPS port for a run whose origin must stay stable across
    # restarts (the Glass's callback origin, bookmarks). Valid only with Start
    # and only when the run is created; the other ports stay dynamic.
    [ValidateRange(1024, 65535)]
    [int]$WebPort,
    # The HTTPS origin a browser reaches this run at when a proxy in front of
    # it (tailscale serve) answers for a name other than localhost. Recorded in
    # the manifest and handed to the Glass's callback and the Automation MCP
    # resource; the owned probes stay on loopback. It needs
    # Features__PasswordSignIn, because a reachable run would otherwise sign
    # every caller in as the Administrator. Valid only with Start; omitted on a
    # restart, the recorded value stands.
    [ValidatePattern('^https://[A-Za-z0-9.-]+(:[0-9]{1,5})?/?$')]
    [string]$PublicOrigin,
    # The operator's word for a Reset of the hosted test instance's run (one
    # with a public origin) or of a run holding a production copy: Reset
    # removes the database, migrations go forward only, and the data is
    # people's. Valid only with Reset.
    [switch]$Approve
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$repositoryRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))

. (Join-Path $PSScriptRoot 'PegasusPlatform.ps1')
$localDevelopmentRoot = Join-Path $repositoryRoot 'artifacts/local-development'
$initializationPath = Join-Path $localDevelopmentRoot '.initialized.json'
# Operator-supplied live-integration settings. Read on every Start; the file
# is optional and its values reach only the started process environments.
$localSettingsPath = Get-PegasusLocalSettingsPath -LocalDevelopmentRoot $localDevelopmentRoot
$webDirectory = Join-Path $repositoryRoot 'src/Pegasus.Web'
$webAssembly = Join-Path $webDirectory 'bin/Debug/net10.0/Pegasus.Web.dll'
$workerDirectory = Join-Path $repositoryRoot 'src/Pegasus.Worker'
$workerAssembly = Join-Path $workerDirectory 'bin/Debug/net10.0/Pegasus.Worker.dll'
$azuriteProgram = Join-Path $repositoryRoot 'node_modules/azurite/dist/src/azurite.js'
$manifestName = 'run-manifest.json'
$azuriteAccountName = 'devstoreaccount1'
$azuriteAccountKey = 'Eby8vdM02xNOcqFeqCnf2w+X8m0y0V3O52SxG9uM91m0YF/XwoK+WkKzQAE3WZcX0Dne6ZaZR7sCMZ8DlQ=='

function ConvertTo-DeterministicJson {
    param([Parameter(Mandatory)][object]$Value)

    $json = $Value | ConvertTo-Json -Depth 30
    return (($json -replace "`r`n?", "`n").TrimEnd([char[]]@("`n")) + "`n")
}

function Write-AtomicJson {
    param(
        [Parameter(Mandatory)]
        [string]$Path,
        [Parameter(Mandatory)]
        [object]$Value
    )

    $parent = Split-Path -Parent $Path
    [System.IO.Directory]::CreateDirectory($parent) | Out-Null
    $temporaryPath = Join-Path $parent (".{0}.{1}.tmp" -f
        [System.IO.Path]::GetFileName($Path),
        [Guid]::NewGuid().ToString('N'))
    try {
        [System.IO.File]::WriteAllText(
            $temporaryPath,
            (ConvertTo-DeterministicJson -Value $Value),
            [System.Text.UTF8Encoding]::new($false))
        [System.IO.File]::Move($temporaryPath, $Path, $true)
    }
    finally {
        if ([System.IO.File]::Exists($temporaryPath)) {
            [System.IO.File]::Delete($temporaryPath)
        }
    }
}

function Get-RequiredApplication {
    param(
        [Parameter(Mandatory)]
        [string]$Name,
        [string]$Repair = 'Run pwsh ./scripts/Invoke-Doctor.ps1 -Profile Offline.'
    )

    $command = Get-Command $Name -CommandType Application -ErrorAction SilentlyContinue |
        Select-Object -First 1
    if ($null -eq $command) {
        throw "$Name is required. Repair: $Repair"
    }

    return [System.IO.Path]::GetFullPath([string]$command.Source)
}

function ConvertTo-OwnedTimestamp {
    <#
        .SYNOPSIS
        Returns an ownership timestamp in its canonical round-trip form.

        .DESCRIPTION
        ConvertFrom-Json converts an ISO-8601 string to [datetime], so a
        timestamp read back from a manifest is no longer the string that was
        written. Casting that value to [string] yields a culture-dependent form
        that neither the manifest contract nor the ownership comparison can
        match. Normalise instead of comparing whatever the parser produced.
    #>
    param([object]$Value)

    if ($Value -is [datetime]) {
        return ([datetime]$Value).ToUniversalTime().ToString('O')
    }

    return [string]$Value
}

function Get-Sha256 {
    param([Parameter(Mandatory)][string]$Path)

    return [System.Convert]::ToHexString(
        [System.Security.Cryptography.SHA256]::HashData(
            [System.IO.File]::ReadAllBytes($Path)))
}

function Assert-ExactPath {
    param(
        [Parameter(Mandatory)]
        [string]$Actual,
        [Parameter(Mandatory)]
        [string]$Expected,
        [Parameter(Mandatory)]
        [string]$Label
    )

    $actualFullPath = [System.IO.Path]::GetFullPath($Actual)
    $expectedFullPath = [System.IO.Path]::GetFullPath($Expected)
    if (-not $actualFullPath.Equals($expectedFullPath, (Get-PegasusPathComparison))) {
        throw "$Label does not match its run-owned path."
    }
}

function Get-Initialization {
    if (-not [System.IO.File]::Exists($initializationPath)) {
        throw 'Local development is not initialized. Run pwsh ./scripts/Initialize-LocalDevelopment.ps1.'
    }

    try {
        $initialization = [System.IO.File]::ReadAllText($initializationPath) |
            ConvertFrom-Json -Depth 20
    }
    catch {
        throw "The local initialization marker is invalid: $initializationPath"
    }

    if ($initialization.schemaVersion -ne 2 -or
        $initialization.kind -ne 'Pegasus.LocalDevelopment.Initialization' -or
        $initialization.profile -ne 'Offline' -or
        $initialization.sdkVersion -ne '10.0.302' -or
        $initialization.azuriteVersion -ne '3.36.0' -or
        $initialization.functionsCoreToolsVersion -ne '4.12.1' -or
        [string]$initialization.sourceSha -notmatch '^[0-9a-f]{40}$') {
        throw 'The local initialization marker does not satisfy the Offline profile contract. Re-run Initialize-LocalDevelopment.ps1.'
    }

    $packageLockPath = Join-Path $repositoryRoot 'package-lock.json'
    if (-not [System.IO.File]::Exists($packageLockPath) -or
        (Get-Sha256 -Path $packageLockPath) -ne [string]$initialization.packageLockSha256) {
        throw 'The root package lock changed after initialization. Re-run Initialize-LocalDevelopment.ps1.'
    }

    $git = Get-RequiredApplication -Name 'git'
    $sourceRevision = (& $git -C $repositoryRoot rev-parse --verify HEAD 2>$null | Out-String).Trim()
    if ($LASTEXITCODE -ne 0 -or
        -not $sourceRevision.Equals(
            [string]$initialization.sourceSha,
            [System.StringComparison]::OrdinalIgnoreCase)) {
        throw 'The checked-out source revision changed after initialization. Re-run Initialize-LocalDevelopment.ps1.'
    }

    foreach ($requiredPath in @($webAssembly, $workerAssembly, $azuriteProgram)) {
        if (-not [System.IO.File]::Exists($requiredPath)) {
            throw "Initialized local dependency is missing: $requiredPath. Re-run Initialize-LocalDevelopment.ps1."
        }
    }

    $runtimeArtifactPaths = [ordered]@{
        web = $webAssembly
        worker = $workerAssembly
    }
    foreach ($runtimeArtifact in $runtimeArtifactPaths.GetEnumerator()) {
        $record = $initialization.runtimeArtifacts.PSObject.Properties[$runtimeArtifact.Key].Value
        if ($null -eq $record -or
            [string]::IsNullOrWhiteSpace([string]$record.relativePath) -or
            $null -eq $record.byteLength -or
            [string]::IsNullOrWhiteSpace([string]$record.sha256)) {
            throw 'The local initialization marker does not contain complete runtime artifact evidence. Re-run Initialize-LocalDevelopment.ps1.'
        }

        Assert-ExactPath `
            -Actual (Join-Path $repositoryRoot ([string]$record.relativePath)) `
            -Expected $runtimeArtifact.Value `
            -Label "Initialized $($runtimeArtifact.Key) runtime artifact"

        $currentArtifact = [System.IO.FileInfo]::new($runtimeArtifact.Value)
        if ($currentArtifact.Length -ne [int64]$record.byteLength -or
            -not (Get-Sha256 -Path $currentArtifact.FullName).Equals(
                [string]$record.sha256,
                [System.StringComparison]::OrdinalIgnoreCase)) {
            throw "The initialized runtime artifact changed after the clean build: $($record.relativePath). Re-run Initialize-LocalDevelopment.ps1."
        }
    }

    return $initialization
}

function Get-ToolPaths {
    return [pscustomobject][ordered]@{
        PowerShell = Get-RequiredApplication -Name 'pwsh'
        DotNet = Get-RequiredApplication -Name 'dotnet'
        Node = Get-RequiredApplication -Name 'node'
        Functions = Get-RequiredApplication -Name 'func'
        Database = Get-RequiredApplication -Name (Get-PegasusDatabaseCommandName)
    }
}
function Get-ControlToolPaths {
    return [pscustomobject][ordered]@{
        Database = Get-RequiredApplication -Name (Get-PegasusDatabaseCommandName)
    }
}


function Get-RunPaths {
    param([Parameter(Mandatory)][string]$Id)

    $runRoot = Join-Path $localDevelopmentRoot $Id
    return [pscustomobject][ordered]@{
        RunRoot = $runRoot
        Manifest = Join-Path $runRoot $manifestName
        State = Join-Path $runRoot 'state'
        Logs = Join-Path $runRoot 'logs'
        Azurite = Join-Path $runRoot 'azurite'
        Intake = Join-Path $runRoot 'intake'
        Mailbox = Join-Path $runRoot 'mailbox'
        MailboxInbox = Join-Path $runRoot 'mailbox/inbox'
        MailboxSent = Join-Path $runRoot 'mailbox/sent'
    }
}

function Get-FreeTcpPort {
    # The first allocation of a run necessarily passes an empty set, and a
    # mandatory parameter rejects an empty collection unless this is declared.
    param(
        [Parameter(Mandatory)]
        [AllowEmptyCollection()]
        [System.Collections.Generic.HashSet[int]]$Reserved
    )

    do {
        $listener = [System.Net.Sockets.TcpListener]::new(
            [System.Net.IPAddress]::Loopback,
            0)
        try {
            $listener.Start()
            $port = ([System.Net.IPEndPoint]$listener.LocalEndpoint).Port
        }
        finally {
            $listener.Stop()
        }
    } while (-not $Reserved.Add($port))

    return $port
}

function Test-TcpPortAvailable {
    param([Parameter(Mandatory)][int]$Port)

    $listener = [System.Net.Sockets.TcpListener]::new(
        [System.Net.IPAddress]::Loopback,
        $Port)
    try {
        $listener.Start()
        return $true
    }
    catch [System.Net.Sockets.SocketException] {
        return $false
    }
    finally {
        $listener.Stop()
    }
}

function New-RunManifest {
    param(
        [Parameter(Mandatory)]
        [string]$Id,
        [Parameter(Mandatory)]
        [object]$Initialization,
        [int]$FixedWebPort = 0,
        [System.Collections.IDictionary]$LiveIntegrations = [ordered]@{},
        [bool]$LocalSettingsApplied = $false,
        [string]$RequestedPublicOrigin = ''
    )

    $paths = Get-RunPaths -Id $Id
    if ([System.IO.Directory]::Exists($paths.RunRoot) -or
        [System.IO.File]::Exists($paths.RunRoot)) {
        throw "The requested run root already exists without an owned restart: $($paths.RunRoot)"
    }

    foreach ($path in @(
            $paths.State,
            $paths.Logs,
            $paths.Azurite,
            $paths.Intake,
            $paths.MailboxInbox,
            $paths.MailboxSent)) {
        [System.IO.Directory]::CreateDirectory($path) | Out-Null
    }

    $reservedPorts = [System.Collections.Generic.HashSet[int]]::new()
    $webPort = if ($FixedWebPort -gt 0) {
        if (-not (Test-TcpPortAvailable -Port $FixedWebPort)) {
            throw "The requested Web port $FixedWebPort is not free on loopback."
        }
        $reservedPorts.Add($FixedWebPort) | Out-Null
        $FixedWebPort
    }
    else {
        Get-FreeTcpPort -Reserved $reservedPorts
    }
    $functionsPort = Get-FreeTcpPort -Reserved $reservedPorts
    $blobPort = Get-FreeTcpPort -Reserved $reservedPorts
    $queuePort = Get-FreeTcpPort -Reserved $reservedPorts
    $tablePort = Get-FreeTcpPort -Reserved $reservedPorts
    # Allocated on both platforms so the manifest contract has no platform
    # branch. Only the container engine binds it.
    $databasePort = Get-FreeTcpPort -Reserved $reservedPorts
    $databaseName = "PegasusDevelopment_$Id"
    $now = [DateTimeOffset]::UtcNow.ToString('O')

    $manifest = [pscustomobject][ordered]@{
        schemaVersion = 2
        kind = 'Pegasus.LocalDevelopment.Run'
        runId = $Id
        state = 'Starting'
        startAttempt = 1
        createdUtc = $now
        updatedUtc = $now
        sourceSha = ([string]$Initialization.sourceSha).ToLowerInvariant()
        ownership = [ordered]@{
            repositoryRoot = $repositoryRoot
            runRoot = $paths.RunRoot
            cloudOperations = 'disabled'
        }
        runtime = [ordered]@{
            profile = 'DevelopmentOffline'
            environment = 'Development'
            artifacts = $Initialization.runtimeArtifacts
            # Which real integrations this run opted into, as booleans only.
            # The settings themselves never enter the manifest.
            liveIntegrations = $LiveIntegrations
            localSettingsApplied = $LocalSettingsApplied
            webPortFixed = ($FixedWebPort -gt 0)
            # The origin a browser reaches the run at behind a proxy; null when
            # the run is reached on its own loopback origin.
            publicOrigin = $(if ([string]::IsNullOrWhiteSpace($RequestedPublicOrigin)) { $null } else { $RequestedPublicOrigin })
        }
        identity = [ordered]@{
            initializationCompleted = $false
            subjectId = 'd47fbbae-ea22-4ca6-b983-01e2ed1fbd13'
            userName = 'development-offline-administrator'
            role = 'Administrator'
        }
        verification = [ordered]@{
            readiness = $null
            smoke = $null
        }
        resources = [ordered]@{
            database = [ordered]@{
                provider = 'SqlServer'
                engine = Get-PegasusDatabaseEngineKind
                instanceName = $databaseName
                databaseName = $databaseName
                secretPath = $(if ((Get-PegasusDatabaseEngineKind) -eq 'LocalDb') {
                    $null
                }
                else {
                    Join-Path $paths.State 'mssql.env'
                })
                created = $false
            }
            ports = [ordered]@{
                webHttps = $webPort
                functions = $functionsPort
                azuriteBlob = $blobPort
                azuriteQueue = $queuePort
                azuriteTable = $tablePort
                database = $databasePort
            }
            paths = [ordered]@{
                state = $paths.State
                logs = $paths.Logs
                azurite = $paths.Azurite
                intake = $paths.Intake
                mailbox = $paths.Mailbox
                mailboxInbox = $paths.MailboxInbox
                mailboxSent = $paths.MailboxSent
            }
        }
        endpoints = [ordered]@{
            webBase = "https://localhost:$webPort"
            webLive = "https://localhost:$webPort/health/live"
            webReady = "https://localhost:$webPort/health/ready"
            webVersion = "https://localhost:$webPort/diagnostics/version"
            functionsStatus = "http://127.0.0.1:$functionsPort/admin/host/status"
            azuriteBlob = "http://127.0.0.1:$blobPort/$azuriteAccountName"
            azuriteQueue = "http://127.0.0.1:$queuePort/$azuriteAccountName"
            azuriteTable = "http://127.0.0.1:$tablePort/$azuriteAccountName"
        }
        processes = [ordered]@{
            azurite = $null
            web = $null
            worker = $null
        }
        failure = $null
    }

    Write-AtomicJson -Path $paths.Manifest -Value $manifest
    return $manifest
}

function Assert-OwnedManifest {
    param(
        [Parameter(Mandatory)]
        [object]$Manifest,
        [Parameter(Mandatory)]
        [string]$ManifestPath
    )

    $id = [string]$Manifest.runId
    if ($id -notmatch '^[0-9a-f]{32}$' -or
        $Manifest.schemaVersion -ne 2 -or
        $Manifest.kind -ne 'Pegasus.LocalDevelopment.Run' -or
        [string]$Manifest.state -notin @('Starting', 'Running', 'Stopped', 'Failed') -or
        $Manifest.startAttempt -lt 1 -or
        [string]$Manifest.sourceSha -notmatch '^[0-9a-f]{40}$' -or
        $Manifest.runtime.profile -ne 'DevelopmentOffline' -or
        $Manifest.runtime.environment -ne 'Development' -or
        $Manifest.ownership.cloudOperations -ne 'disabled' -or
        $Manifest.identity.initializationCompleted -isnot [bool] -or
        $Manifest.runtime.localSettingsApplied -isnot [bool] -or
        $Manifest.runtime.webPortFixed -isnot [bool] -or
        $null -eq $Manifest.runtime.liveIntegrations) {
        throw "The local development manifest has an invalid ownership contract: $ManifestPath"
    }
    foreach ($flag in (ConvertTo-FlagTable -Flags $Manifest.runtime.liveIntegrations).GetEnumerator()) {
        if ($flag.Value -isnot [bool]) {
            throw "The local development manifest records a non-boolean live integration '$($flag.Key)': $ManifestPath"
        }
    }
    # Absent (a manifest written before the value existed) or null means the
    # run is reached on its own loopback origin.
    $recordedOrigin = Get-ManifestRuntimeValue -Manifest $Manifest -Name 'publicOrigin'
    if ($null -ne $recordedOrigin -and -not (Test-PublicOrigin -Origin ([string]$recordedOrigin))) {
        throw "The local development manifest records an invalid public origin: $ManifestPath"
    }

    $paths = Get-RunPaths -Id $id
    Assert-ExactPath -Actual $ManifestPath -Expected $paths.Manifest -Label 'Manifest path'
    Assert-ExactPath -Actual ([string]$Manifest.ownership.repositoryRoot) -Expected $repositoryRoot -Label 'Repository root'
    Assert-ExactPath -Actual ([string]$Manifest.ownership.runRoot) -Expected $paths.RunRoot -Label 'Run root'

    $expectedPaths = [ordered]@{
        state = $paths.State
        logs = $paths.Logs
        azurite = $paths.Azurite
        intake = $paths.Intake
        mailbox = $paths.Mailbox
        mailboxInbox = $paths.MailboxInbox
        mailboxSent = $paths.MailboxSent
    }
    foreach ($name in $expectedPaths.Keys) {
        $actual = [string]$Manifest.resources.paths.$name
        Assert-ExactPath -Actual $actual -Expected $expectedPaths[$name] -Label "Owned path '$name'"
    }

    $databaseName = "PegasusDevelopment_$id"
    # A manifest created on one platform names resources the other cannot act
    # on, so refuse it rather than silently no-op.
    if ($Manifest.resources.database.engine -ne (Get-PegasusDatabaseEngineKind)) {
        throw "Run $id was created with the $($Manifest.resources.database.engine) database engine and cannot be operated on this platform."
    }
    if ($Manifest.resources.database.provider -ne 'SqlServer' -or
        $Manifest.resources.database.instanceName -ne $databaseName -or
        $Manifest.resources.database.databaseName -ne $databaseName -or
        $Manifest.resources.database.created -isnot [bool]) {
        throw "The LocalDB identity does not match run '$id'."
    }

    $ports = @(
        $Manifest.resources.ports.webHttps,
        $Manifest.resources.ports.functions,
        $Manifest.resources.ports.azuriteBlob,
        $Manifest.resources.ports.azuriteQueue,
        $Manifest.resources.ports.azuriteTable,
        $Manifest.resources.ports.database
    )
    if (@($ports | Where-Object {
            ($_ -isnot [int] -and $_ -isnot [long]) -or $_ -lt 1024 -or $_ -gt 65535
        }).Count -gt 0 -or
        @($ports | Sort-Object -Unique).Count -ne $ports.Count) {
        throw "The loopback port allocation is invalid for run '$id'."
    }

    $webPort = [int]$Manifest.resources.ports.webHttps
    $functionsPort = [int]$Manifest.resources.ports.functions
    $blobPort = [int]$Manifest.resources.ports.azuriteBlob
    $queuePort = [int]$Manifest.resources.ports.azuriteQueue
    $tablePort = [int]$Manifest.resources.ports.azuriteTable
    $expectedEndpoints = [ordered]@{
        webBase = "https://localhost:$webPort"
        webLive = "https://localhost:$webPort/health/live"
        webReady = "https://localhost:$webPort/health/ready"
        webVersion = "https://localhost:$webPort/diagnostics/version"
        functionsStatus = "http://127.0.0.1:$functionsPort/admin/host/status"
        azuriteBlob = "http://127.0.0.1:$blobPort/$azuriteAccountName"
        azuriteQueue = "http://127.0.0.1:$queuePort/$azuriteAccountName"
        azuriteTable = "http://127.0.0.1:$tablePort/$azuriteAccountName"
    }
    foreach ($name in $expectedEndpoints.Keys) {
        if ([string]$Manifest.endpoints.$name -ne $expectedEndpoints[$name]) {
            throw "Endpoint '$name' does not match run '$id'."
        }
    }
    foreach ($role in @('azurite', 'web', 'worker')) {
        $record = $Manifest.processes.PSObject.Properties[$role].Value
        if ($null -eq $record) {
            continue
        }
        $expectedMarker = Join-Path $paths.State "start-$role-$($Manifest.startAttempt).ps1"
        if ($record.role -ne $role -or
            ($record.pid -isnot [int] -and $record.pid -isnot [long]) -or
            $record.pid -le 0 -or
            (ConvertTo-OwnedTimestamp -Value $record.startedUtc) -notmatch '^\d{4}-\d{2}-\d{2}T' -or
            [string]::IsNullOrWhiteSpace([string]$record.executable)) {
            throw "Process ownership record '$role' is invalid for run '$id'."
        }
        Assert-ExactPath `
            -Actual ([string]$record.commandMarker) `
            -Expected $expectedMarker `
            -Label "Process marker '$role'"
    }
}

function ConvertTo-FlagTable {
    # The flags are an ordered hashtable when the manifest is being created and
    # a PSCustomObject once it has been read back; callers want one shape.
    param([Parameter(Mandatory)][object]$Flags)

    $table = [ordered]@{}
    if ($Flags -is [System.Collections.IDictionary]) {
        foreach ($key in $Flags.Keys) { $table[[string]$key] = $Flags[$key] }
    }
    else {
        foreach ($property in $Flags.PSObject.Properties) { $table[$property.Name] = $property.Value }
    }
    return $table
}

function Set-ManifestRuntimeValue {
    param(
        [Parameter(Mandatory)][object]$Manifest,
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][AllowNull()][object]$Value
    )

    if ($Manifest.runtime -is [System.Collections.IDictionary]) {
        $Manifest.runtime[$Name] = $Value
    }
    else {
        $Manifest.runtime | Add-Member -NotePropertyName $Name -NotePropertyValue $Value -Force
    }
}

function Get-ManifestRuntimeValue {
    # The counterpart of Set-ManifestRuntimeValue: one read for both manifest
    # shapes; $null when the value was never recorded.
    param(
        [Parameter(Mandatory)][object]$Manifest,
        [Parameter(Mandatory)][string]$Name
    )

    if ($Manifest.runtime -is [System.Collections.IDictionary]) {
        if ($Manifest.runtime.Contains($Name)) {
            return $Manifest.runtime[$Name]
        }
        return $null
    }
    $property = $Manifest.runtime.PSObject.Properties[$Name]
    if ($null -eq $property) {
        return $null
    }
    return $property.Value
}

function Test-PublicOrigin {
    <#
        .SYNOPSIS
        An absolute https origin with no path, query, fragment or user information,
        and not loopback: the run's own origin is already localhost.
    #>
    param([Parameter(Mandatory)][AllowEmptyString()][string]$Origin)

    $uri = $null
    if (-not [Uri]::TryCreate($Origin, [UriKind]::Absolute, [ref]$uri)) {
        return $false
    }
    return $uri.Scheme -eq 'https' -and
        -not $uri.IsLoopback -and
        [string]::IsNullOrEmpty($uri.UserInfo) -and
        $uri.AbsolutePath -eq '/' -and
        [string]::IsNullOrEmpty($uri.Query) -and
        [string]::IsNullOrEmpty($uri.Fragment)
}

function Get-RunPublicOrigin {
    <#
        .SYNOPSIS
        The recorded public origin with one trailing slash, or $null when the run
        is reached on its own loopback origin.
    #>
    param([Parameter(Mandatory)][object]$Manifest)

    $recorded = Get-ManifestRuntimeValue -Manifest $Manifest -Name 'publicOrigin'
    if ([string]::IsNullOrWhiteSpace([string]$recorded)) {
        return $null
    }
    return ([string]$recorded).TrimEnd('/') + '/'
}

function Read-OwnedManifest {
    param([Parameter(Mandatory)][string]$ManifestPath)

    if (-not [System.IO.File]::Exists($ManifestPath)) {
        throw "The owned run manifest does not exist: $ManifestPath"
    }
    try {
        $manifest = [System.IO.File]::ReadAllText($ManifestPath) |
            ConvertFrom-Json -Depth 30
    }
    catch {
        throw "The owned run manifest is invalid JSON: $ManifestPath"
    }
    Assert-OwnedManifest -Manifest $manifest -ManifestPath $ManifestPath
    return $manifest
}

function Write-OwnedManifest {
    param([Parameter(Mandatory)][object]$Manifest)

    $paths = Get-RunPaths -Id ([string]$Manifest.runId)
    $Manifest.updatedUtc = [DateTimeOffset]::UtcNow.ToString('O')
    Assert-OwnedManifest -Manifest $Manifest -ManifestPath $paths.Manifest
    Write-AtomicJson -Path $paths.Manifest -Value $Manifest
}

function Get-OwnedManifestPaths {
    if (-not [System.IO.Directory]::Exists($localDevelopmentRoot)) {
        return @()
    }

    return @(
        [System.IO.Directory]::EnumerateDirectories($localDevelopmentRoot) |
            Where-Object {
                [System.IO.Path]::GetFileName($_) -match '^[0-9a-f]{32}$' -and
                [System.IO.File]::Exists((Join-Path $_ $manifestName))
            } |
            ForEach-Object { Join-Path $_ $manifestName } |
            Sort-Object
    )
}

function Resolve-OwnedManifest {
    param([string]$RequestedRunId)

    if (-not [string]::IsNullOrWhiteSpace($RequestedRunId)) {
        return Read-OwnedManifest -ManifestPath (
            (Get-RunPaths -Id $RequestedRunId).Manifest)
    }

    # Wrap in an array subexpression: PowerShell unwraps a single-element array
    # returned from a function, which would make this a string and index the
    # first character of the path rather than the first element.
    $manifestPaths = @(Get-OwnedManifestPaths)
    if ($manifestPaths.Count -eq 0) {
        throw 'No owned local development run exists. Supply -RunId after starting a run.'
    }
    if ($manifestPaths.Count -ne 1) {
        throw "Run selection is ambiguous: found $($manifestPaths.Count) owned manifests. Supply -RunId."
    }

    return Read-OwnedManifest -ManifestPath $manifestPaths[0]
}

function Get-RunDatabaseContext {
    param([Parameter(Mandatory)][object]$Manifest)

    $instanceName = [string]$Manifest.resources.database.instanceName
    return [pscustomobject]@{
        InstanceName = $instanceName
        DatabaseName = [string]$Manifest.resources.database.databaseName
        RunId = [string]$Manifest.runId
        ContainerName = Get-PegasusDatabaseContainerName -RunId ([string]$Manifest.runId)
        Port = [int]$Manifest.resources.ports.database
        SecretPath = [string]$Manifest.resources.database.secretPath
    }
}

function Get-RunConnectionString {
    param([Parameter(Mandatory)][object]$Manifest)

    $context = Get-RunDatabaseContext -Manifest $Manifest
    $password = $null
    if ((Get-PegasusDatabaseEngineKind) -ne 'LocalDb') {
        $password = Read-PegasusDatabaseSecretFile -Path $context.SecretPath
    }

    return Get-PegasusDatabaseConnectionString `
        -InstanceName $context.InstanceName `
        -DatabaseName $context.DatabaseName `
        -Port $context.Port `
        -Password $password
}

function Get-AzuriteConnectionString {
    param([Parameter(Mandatory)][object]$Manifest)

    return @(
        'DefaultEndpointsProtocol=http',
        "AccountName=$azuriteAccountName",
        "AccountKey=$azuriteAccountKey",
        "BlobEndpoint=$($Manifest.endpoints.azuriteBlob)",
        "QueueEndpoint=$($Manifest.endpoints.azuriteQueue)",
        "TableEndpoint=$($Manifest.endpoints.azuriteTable)"
    ) -join ';'
}

function Get-WebEnvironment {
    param(
        [Parameter(Mandatory)][object]$Manifest,
        [System.Collections.IDictionary]$Settings = [ordered]@{}
    )

    $webBase = [string]$Manifest.endpoints.webBase
    $environment = @{
        ASPNETCORE_ENVIRONMENT = 'Development'
        DOTNET_ENVIRONMENT = 'Development'
        ASPNETCORE_URLS = $webBase
        DOTNET_CLI_TELEMETRY_OPTOUT = '1'
        Runtime__Profile = 'DevelopmentOffline'
        ConnectionStrings__Pegasus = Get-RunConnectionString -Manifest $Manifest
        # Web publishes intake work to the run's own Azurite queue, the one the
        # Worker's queue trigger reads.
        AzureWebJobsStorage = Get-AzuriteConnectionString -Manifest $Manifest
        Intake__LocalArtifactPath = [string]$Manifest.resources.paths.intake
        Features__LocalIntake = 'true'
        Features__LocalDocumentCustody = 'true'
    }
    $flags = Get-PegasusLiveIntegrationFlags -Settings $Settings
    if ($flags.boxCustody) {
        # Box custody and the local folder custody are alternatives; the host
        # refuses both, so the lifecycle hands over exactly one. An explicit
        # false is needed: the tracked appsettings.Development.json turns the
        # local store on, and an absent variable would not override it.
        $environment['Features__LocalDocumentCustody'] = 'false'
    }
    # The origin a browser reaches the run at: the recorded public origin behind
    # a proxy, else the run's own loopback base. The manifest owns it, not the
    # settings file, so the Glass's return and the MCP resource name one origin.
    $browserOrigin = Get-RunPublicOrigin -Manifest $Manifest
    if ($null -eq $browserOrigin) {
        $browserOrigin = $webBase.TrimEnd('/') + '/'
    }
    if ($flags.glass) {
        # The provider returns the staff browser to the origin it came from.
        $environment['Glass__CallbackBaseUri'] = $browserOrigin
    }
    if ($flags.automationMcp) {
        # The MCP resource identifier. OpenIddict issues tokens for the host a
        # request arrived on, so a classifier or connector must use this one
        # origin for both the token endpoint and the MCP endpoint.
        $environment['AutomationMcp__PublicOrigin'] = $browserOrigin
    }
    foreach ($entry in (Split-PegasusLocalSettings -Settings $Settings -HostKind Web).GetEnumerator()) {
        $environment[$entry.Key] = $entry.Value
    }
    return $environment
}

function Get-WorkerEnvironment {
    param(
        [Parameter(Mandatory)][object]$Manifest,
        [System.Collections.IDictionary]$Settings = [ordered]@{}
    )

    $storageConnection = Get-AzuriteConnectionString -Manifest $Manifest
    # The schedules and mailbox identities are the values in
    # src/Pegasus.Worker/local.settings.example.json; the paths are this run's.
    $environment = @{
        AZURE_FUNCTIONS_ENVIRONMENT = 'Development'
        FUNCTIONS_WORKER_RUNTIME = 'dotnet-isolated'
        FUNCTIONS_CORE_TOOLS_TELEMETRY_OPTOUT = '1'
        DOTNET_CLI_TELEMETRY_OPTOUT = '1'
        Runtime__Profile = 'DevelopmentOffline'
        ConnectionStrings__Pegasus = Get-RunConnectionString -Manifest $Manifest
        AzureWebJobsStorage = $storageConnection
        IntakeStorage__ConnectionString = $storageConnection
        Intake__LocalArtifactPath = [string]$Manifest.resources.paths.intake
        PendingWorkRecoverySchedule = '0 * * * * *'
        IntakeStagedArtifactReconciliationSchedule = '0 * * * * *'
        SentEvidencePollSchedule = '0 * * * * *'
        ApprovedInbox__LocalRootPath = [string]$Manifest.resources.paths.mailbox
        ApprovedSent__MailboxId = 'instructions'
        ApprovedSent__MailboxAddress = 'instructions@collisionengineers.co.uk'
        ApprovedSent__SentFolderIdentity = 'sent-items'
        ApprovedSent__LocalRootPath = [string]$Manifest.resources.paths.mailboxSent
    }
    foreach ($entry in (Split-PegasusLocalSettings -Settings $Settings -HostKind Worker).GetEnumerator()) {
        $environment[$entry.Key] = $entry.Value
    }
    return $environment
}

function ConvertTo-SingleQuotedLiteral {
    param([Parameter(Mandatory)][string]$Value)

    return "'" + $Value.Replace("'", "''") + "'"
}

# Start-Process rejects -WindowStyle on non-Windows editions of PowerShell, so
# supply it only where it exists. On Linux the launched process also runs in its
# own process group, so it is no longer in the terminal's foreground group: any
# read from the inherited terminal would raise SIGTTIN, stop the process, and an
# orphaned stopped group is then sent SIGHUP. Detaching standard input avoids
# that entirely.
$hiddenWindowParameter = if ((Get-PegasusPlatform).IsWindows) {
    @{ WindowStyle = 'Hidden' }
}
else {
    @{ RedirectStandardInput = '/dev/null' }
}

function Write-Launcher {
    param(
        [Parameter(Mandatory)]
        [string]$Path,
        [Parameter(Mandatory)]
        [string]$Command,
        [string[]]$Arguments = @()
    )

    $lines = [System.Collections.Generic.List[string]]::new()
    $lines.Add('$ErrorActionPreference = ''Stop''')
    $lines.Add('$PSNativeCommandUseErrorActionPreference = $false')
    # On Linux this places the launcher, and therefore every process it starts,
    # in its own process group so the whole tree can be reaped even after an
    # intermediate process exits and its children are reparented.
    $groupPreamble = Get-PegasusProcessGroupPreamble
    if (-not [string]::IsNullOrWhiteSpace($groupPreamble)) {
        foreach ($preambleLine in ($groupPreamble -split "`n")) {
            $lines.Add($preambleLine)
        }
    }
    $lines.Add('$commandArguments = @(')
    foreach ($argument in $Arguments) {
        $lines.Add("    $(ConvertTo-SingleQuotedLiteral -Value $argument)")
    }
    $lines.Add(')')
    $lines.Add("& $(ConvertTo-SingleQuotedLiteral -Value $Command) @commandArguments")
    $lines.Add('exit $LASTEXITCODE')
    [System.IO.File]::WriteAllText(
        $Path,
        (($lines -join "`n") + "`n"),
        [System.Text.UTF8Encoding]::new($false))
}

function ConvertTo-ShellSingleQuoted {
    param([Parameter(Mandatory)][string]$Value)
    return "'" + $Value.Replace("'", "'\\''") + "'"
}

function Write-LauncherShellWrapper {
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string]$PowerShell,
        [Parameter(Mandatory)][string]$Launcher,
        [Parameter(Mandatory)][string]$StandardOutput,
        [Parameter(Mandatory)][string]$StandardError
    )

    $script = "exec $(ConvertTo-ShellSingleQuoted -Value $PowerShell) -NoLogo -NoProfile -NonInteractive -File " +
        "$(ConvertTo-ShellSingleQuoted -Value $Launcher) </dev/null " +
        ">>$(ConvertTo-ShellSingleQuoted -Value $StandardOutput) " +
        "2>>$(ConvertTo-ShellSingleQuoted -Value $StandardError)`n"
    [System.IO.File]::WriteAllText($Path, $script, [System.Text.UTF8Encoding]::new($false))
}

function Start-OwnedLauncher {
    param(
        [Parameter(Mandatory)]
        [object]$Manifest,
        [Parameter(Mandatory)]
        [ValidateSet('azurite', 'web', 'worker')]
        [string]$Role,
        [Parameter(Mandatory)]
        [string]$Command,
        [string[]]$Arguments = @(),
        [Parameter(Mandatory)]
        [string]$WorkingDirectory,
        [Parameter(Mandatory)]
        [hashtable]$Environment,
        [Parameter(Mandatory)]
        [object]$Tools
    )

    $attempt = [int]$Manifest.startAttempt
    $launcher = Join-Path $Manifest.resources.paths.state "start-$Role-$attempt.ps1"
    Write-Launcher -Path $launcher -Command $Command -Arguments $Arguments
    $stdout = Join-Path $Manifest.resources.paths.logs "$Role-$attempt.stdout.log"
    $stderr = Join-Path $Manifest.resources.paths.logs "$Role-$attempt.stderr.log"
    if ((Get-PegasusPlatform).IsWindows) {
        $process = Start-Process `
            -FilePath $Tools.PowerShell `
            -ArgumentList @(
                '-NoLogo',
                '-NoProfile',
                '-NonInteractive',
                '-File',
                "`"$launcher`""
            ) `
            -WorkingDirectory $WorkingDirectory `
            -Environment $Environment `
            -RedirectStandardOutput $stdout `
            -RedirectStandardError $stderr `
            @hiddenWindowParameter `
            -PassThru
    }
    else {
        # On Linux, Start-Process redirection is pumped through this process:
        # the child writes to pipes this command reads and copies to the files.
        # When this command exits those pipes close, every later line of output
        # is lost, and a node process (Azurite) exits on the broken pipe. Let
        # the shell open the log files itself and exec the launcher over them,
        # so the owned process writes straight to disk for as long as it lives.
        # exec keeps the process identifier and start time, so the ownership
        # record below describes the launcher, not a shell in front of it,
        # once the exec has happened: until then the identifier is the shell's.
        # The record is therefore handed over only after the launcher leads its
        # own process group, which proves the exec and lets Stop reach the
        # whole tree (#2093).
        $wrapper = Join-Path $Manifest.resources.paths.state "start-$Role-$attempt.sh"
        Write-LauncherShellWrapper `
            -Path $wrapper `
            -PowerShell $Tools.PowerShell `
            -Launcher $launcher `
            -StandardOutput $stdout `
            -StandardError $stderr
        $process = Start-Process `
            -FilePath '/bin/sh' `
            -ArgumentList @("`"$wrapper`"") `
            -WorkingDirectory $WorkingDirectory `
            -Environment $Environment `
            -PassThru
    }
    try {
        if (-not (Get-PegasusPlatform).IsWindows) {
            $handover = Wait-PegasusProcessGroupLeader `
                -ProcessId $process.Id `
                -TimeoutSeconds $StartupTimeoutSeconds
            if ($handover -eq 'Exited') {
                throw "The $Role launcher exited before it started. See $stdout and $stderr."
            }
            if ($handover -eq 'TimedOut') {
                throw "The $Role launcher did not take its own process group within $StartupTimeoutSeconds seconds. See $stdout and $stderr."
            }
        }
        $process.Refresh()
        return [pscustomobject][ordered]@{
            role = $Role
            pid = $process.Id
            startedUtc = $process.StartTime.ToUniversalTime().ToString('O')
            # Record the executable this script launched. Process.Path can be
            # empty until Windows publishes the main module, so it is not read
            # back here; Test-OwnedProcessIdentity compares the live process
            # against this value.
            executable = [System.IO.Path]::GetFullPath($Tools.PowerShell)
            commandMarker = $launcher
            stdout = $stdout
            stderr = $stderr
        }
    }
    catch {
        if (-not $process.HasExited) {
            $process.Kill($true)
            $process.WaitForExit()
        }
        throw
    }
}

function Invoke-OwnedOneShot {
    param(
        [Parameter(Mandatory)]
        [object]$Manifest,
        [Parameter(Mandatory)]
        [string]$Name,
        [Parameter(Mandatory)]
        [string]$Command,
        [string[]]$Arguments = @(),
        [Parameter(Mandatory)]
        [string]$WorkingDirectory,
        [Parameter(Mandatory)]
        [hashtable]$Environment,
        [Parameter(Mandatory)]
        [object]$Tools
    )

    $attempt = [int]$Manifest.startAttempt
    $launcher = Join-Path $Manifest.resources.paths.state "$Name-$attempt.ps1"
    Write-Launcher -Path $launcher -Command $Command -Arguments $Arguments
    $stdout = Join-Path $Manifest.resources.paths.logs "$Name-$attempt.stdout.log"
    $stderr = Join-Path $Manifest.resources.paths.logs "$Name-$attempt.stderr.log"
    $process = Start-Process `
        -FilePath $Tools.PowerShell `
        -ArgumentList @(
            '-NoLogo',
            '-NoProfile',
            '-NonInteractive',
            '-File',
            "`"$launcher`""
        ) `
        -WorkingDirectory $WorkingDirectory `
        -Environment $Environment `
        -RedirectStandardOutput $stdout `
        -RedirectStandardError $stderr `
        @hiddenWindowParameter `
        -Wait `
        -PassThru
    if ($process.ExitCode -ne 0) {
        throw "$Name failed with exit code $($process.ExitCode). See $stdout and $stderr."
    }
}

function Wait-OwnedProcessExit {
    param(
        [Parameter(Mandatory)]
        [int[]]$ProcessIds,
        [int]$TimeoutSeconds = 10
    )

    $deadline = [DateTimeOffset]::UtcNow.AddSeconds($TimeoutSeconds)
    while ([DateTimeOffset]::UtcNow -lt $deadline) {
        $alive = @($ProcessIds | Where-Object {
                $null -ne (Get-Process -Id $_ -ErrorAction SilentlyContinue)
            })
        if ($alive.Count -eq 0) {
            return
        }
        Start-Sleep -Milliseconds 100
    }
}

function Get-HeldFiles {
    param(
        [Parameter(Mandatory)]
        [string]$Root,
        [int]$Limit = 5
    )

    $held = [System.Collections.Generic.List[string]]::new()
    foreach ($file in Get-ChildItem -LiteralPath $Root -Recurse -File -Force -ErrorAction SilentlyContinue) {
        try {
            $stream = [System.IO.File]::Open(
                $file.FullName,
                [System.IO.FileMode]::Open,
                [System.IO.FileAccess]::ReadWrite,
                [System.IO.FileShare]::None)
            $stream.Dispose()
        }
        catch [System.IO.IOException], [System.UnauthorizedAccessException] {
            $held.Add($file.FullName)
            if ($held.Count -ge $Limit) {
                break
            }
        }
    }

    return @($held)
}

function Remove-OwnedRunRoot {
    <#
        .SYNOPSIS
        Removes a run directory, retrying while a stopped process still holds a file.

        .DESCRIPTION
        A log or launcher can stay open for a moment after its process is
        stopped. The removal retries a bounded number of times on an I/O
        failure, then names the held files instead of failing opaquely.
    #>
    param(
        [Parameter(Mandatory)]
        [string]$RunRoot,
        [int]$Attempts = 20,
        [int]$DelayMilliseconds = 500
    )

    for ($attempt = 1; $attempt -le $Attempts; $attempt++) {
        try {
            Remove-Item -LiteralPath $RunRoot -Recurse -Force -ErrorAction Stop
            return
        }
        catch {
            $failure = $_.Exception
            if ($failure -isnot [System.IO.IOException] -and
                $failure -isnot [System.UnauthorizedAccessException]) {
                throw
            }
            if ($attempt -eq $Attempts) {
                $held = @(Get-HeldFiles -Root $RunRoot)
                $detail = if ($held.Count -gt 0) {
                    "Held file(s): $($held -join ', ')."
                }
                else {
                    "No single held file was found. $($failure.Message)"
                }
                throw "Could not remove run directory '$RunRoot' after $Attempts attempts. $detail Close whatever holds it and run Reset again."
            }
            Start-Sleep -Milliseconds $DelayMilliseconds
        }
    }
}

function Test-OwnedProcessIdentity {
    param([object]$Record)

    if ($null -eq $Record) {
        return [pscustomobject]@{
            Exists = $false
            Owned = $true
            Detail = 'not recorded'
        }
    }

    $process = Get-Process -Id ([int]$Record.pid) -ErrorAction SilentlyContinue
    if ($null -eq $process) {
        return [pscustomobject]@{
            Exists = $false
            Owned = $true
            Detail = 'not running'
        }
    }

    try {
        $process.Refresh()
        # Windows publishes the main module shortly after Start-Process, so an
        # empty Path is not yet a mismatch. Wait a bounded time for it; a
        # published Path that differs still fails closed below.
        $pathDeadline = [DateTimeOffset]::UtcNow.AddSeconds(5)
        while ([string]::IsNullOrWhiteSpace($process.Path) -and
            [DateTimeOffset]::UtcNow -lt $pathDeadline -and
            -not $process.HasExited) {
            Start-Sleep -Milliseconds 100
            $process.Refresh()
        }
        $actualStart = $process.StartTime.ToUniversalTime().ToString('O')
        $actualExecutable = [System.IO.Path]::GetFullPath($process.Path)
        $commandLine = Get-PegasusProcessCommandLine -ProcessId ([int]$Record.pid)
        $pathComparison = Get-PegasusPathComparison
        $expectedMarker = [System.IO.Path]::GetFullPath([string]$Record.commandMarker)
        $commandLineContainsMarker = -not [string]::IsNullOrWhiteSpace($commandLine) -and
            $commandLine.Contains($expectedMarker, $pathComparison)
        $owned = (Test-PegasusProcessStartTimeMatch `
                -Recorded (ConvertTo-OwnedTimestamp -Value $Record.startedUtc) `
                -Actual $actualStart) -and
            $actualExecutable.Equals(
                [System.IO.Path]::GetFullPath([string]$Record.executable),
                $pathComparison) -and
            $commandLineContainsMarker
        return [pscustomobject]@{
            Exists = $true
            Owned = $owned
            Detail = $(if ($owned) { 'owned process is running' } else { 'PID identity does not match ownership record' })
        }
    }
    catch {
        # Proving identity now reads several process sources, so a process that
        # exits mid-check raises here. That is not an ownership failure: treat a
        # vanished process as gone, and keep failing closed for anything else.
        if ($null -eq (Get-Process -Id ([int]$Record.pid) -ErrorAction SilentlyContinue)) {
            return [pscustomobject]@{
                Exists = $false
                Owned = $true
                Detail = 'not running'
            }
        }

        return [pscustomobject]@{
            Exists = $true
            Owned = $false
            Detail = 'PID identity could not be proved'
        }
    }
}

function Stop-OwnedProcessTree {
    param(
        [Parameter(Mandatory)]
        [object]$Manifest,
        [Parameter(Mandatory)]
        [ValidateSet('azurite', 'web', 'worker')]
        [string]$Role
    )

    $record = $Manifest.processes.PSObject.Properties[$Role].Value
    if ($null -eq $record) {
        return
    }

    $identity = Test-OwnedProcessIdentity -Record $record
    if ($identity.Exists -and -not $identity.Owned) {
        throw "Refusing to stop PID $($record.pid): $($identity.Detail)."
    }
    $rootPid = [int]$record.pid
    # A launcher that has exited can leave its descendants running in its
    # process group, which still proves ownership; reap them rather than
    # forget them. Windows has no such group, so this is false there.
    if (-not $identity.Exists -and -not (Test-PegasusProcessTreeAlive -RootProcessId $rootPid)) {
        $Manifest.processes.$Role = $null
        return
    }

    $result = Stop-PegasusProcessTree -RootProcessId $rootPid
    foreach ($warning in $result.Warnings) {
        Write-Warning $warning
    }
    if (-not $result.Stopped) {
        $residual = if ($result.ResidualProcessIds.Count -gt 0) {
            " Residual process identifiers: $($result.ResidualProcessIds -join ', ')."
        }
        else {
            ''
        }
        throw "Owned $Role process $rootPid did not stop.$residual"
    }

    $Manifest.processes.$Role = $null
}

function Get-RunDatabaseState {
    param(
        [Parameter(Mandatory)][object]$Manifest,
        [Parameter(Mandatory)][object]$Tools
    )

    $context = Get-RunDatabaseContext -Manifest $Manifest
    return Get-PegasusDatabaseState `
        -InstanceName $context.InstanceName `
        -Command $Tools.Database `
        -ContainerName $context.ContainerName
}

function Test-RunDatabaseExists {
    param(
        [Parameter(Mandatory)][object]$Manifest,
        [Parameter(Mandatory)][object]$Tools
    )

    return (Get-RunDatabaseState -Manifest $Manifest -Tools $Tools) -ne 'Missing'
}

function Wait-RunDatabaseReady {
    param(
        [Parameter(Mandatory)][object]$Manifest,
        [Parameter(Mandatory)][object]$Tools,
        [int]$TimeoutSeconds = 120
    )

    $context = Get-RunDatabaseContext -Manifest $Manifest
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds($TimeoutSeconds)
    while ([DateTimeOffset]::UtcNow -lt $deadline) {
        if (Test-PegasusDatabaseReady `
                -Command $Tools.Database `
                -ContainerName $context.ContainerName `
                -Port $context.Port `
                -Database $(if ($Manifest.resources.database.created) { $context.DatabaseName } else { '' })) {
            return
        }
        Start-Sleep -Milliseconds 500
    }

    $diagnostics = Get-PegasusDatabaseDiagnostics `
        -Command $Tools.Database -ContainerName $context.ContainerName
    throw "Run-owned database '$($context.InstanceName)' did not become ready within $TimeoutSeconds seconds. $diagnostics"
}

function Stop-RunResources {
    param(
        [Parameter(Mandatory)]
        [object]$Manifest,
        [Parameter(Mandatory)]
        [object]$Tools
    )

    foreach ($role in @('worker', 'web', 'azurite')) {
        Stop-OwnedProcessTree -Manifest $Manifest -Role $role
    }

    $context = Get-RunDatabaseContext -Manifest $Manifest
    $instance = $context.InstanceName
    $instanceState = Get-RunDatabaseState -Manifest $Manifest -Tools $Tools
    if (-not $Manifest.resources.database.created) {
        if ($instanceState -ne 'Missing') {
            throw "Database instance '$instance' exists without completed run ownership."
        }
        return
    }
    if ($instanceState -eq 'Running') {
        Stop-PegasusDatabaseInstance `
            -InstanceName $instance `
            -Command $Tools.Database `
            -ContainerName $context.ContainerName `
            -RunId $context.RunId
    }
    elseif ($instanceState -eq 'Unknown') {
        throw "The state of run-owned database instance '$instance' could not be proved."
    }
}

function Invoke-LoopbackRequest {
    param(
        [Parameter(Mandatory)]
        [string]$Uri,
        [switch]$SkipCertificateCheck
    )

    $parsed = [Uri]$Uri
    if (-not $parsed.IsLoopback -or
        $parsed.Host -notin @('localhost', '127.0.0.1', '::1') -or
        $parsed.Scheme -notin @('http', 'https')) {
        throw "Refusing a non-loopback health request: $Uri"
    }

    return Invoke-WebRequest `
        -Uri $parsed `
        -Method Get `
        -TimeoutSec 3 `
        -SkipCertificateCheck:$SkipCertificateCheck `
        -SkipHttpErrorCheck
}

function Test-AzuriteReady {
    param([Parameter(Mandatory)][object]$Manifest)

    try {
        foreach ($endpoint in @(
                [string]$Manifest.endpoints.azuriteBlob,
                [string]$Manifest.endpoints.azuriteQueue,
                [string]$Manifest.endpoints.azuriteTable)) {
            $response = Invoke-LoopbackRequest -Uri $endpoint
            if ($response.StatusCode -lt 200 -or $response.StatusCode -ge 500) {
                return $false
            }
        }
        return $true
    }
    catch {
        return $false
    }
}

function Test-WebHealth {
    param([Parameter(Mandatory)][object]$Manifest)

    try {
        $live = Invoke-LoopbackRequest `
            -Uri ([string]$Manifest.endpoints.webLive) `
            -SkipCertificateCheck
        $ready = Invoke-LoopbackRequest `
            -Uri ([string]$Manifest.endpoints.webReady) `
            -SkipCertificateCheck
        return $live.StatusCode -eq 200 -and $ready.StatusCode -eq 200
    }
    catch {
        return $false
    }
}

function Test-FunctionsRunning {
    param([Parameter(Mandatory)][object]$Manifest)

    try {
        $response = Invoke-LoopbackRequest -Uri ([string]$Manifest.endpoints.functionsStatus)
        if ($response.StatusCode -ne 200) {
            return $false
        }
        $status = $response.Content | ConvertFrom-Json
        if ([string]$status.state -ne 'Running') {
            return $false
        }
        # A host answers Running with no functions at all when it was started
        # outside the built output, so readiness also requires that it found
        # the Worker's functions: the queue trigger and the timers are the run.
        $functionsResponse = Invoke-LoopbackRequest -Uri (
            ([string]$Manifest.endpoints.functionsStatus) -replace '/admin/host/status$', '/admin/functions')
        if ($functionsResponse.StatusCode -ne 200) {
            return $false
        }
        return @($functionsResponse.Content | ConvertFrom-Json).Count -gt 0
    }
    catch {
        return $false
    }
}

function Wait-ForReadiness {
    param(
        [Parameter(Mandatory)]
        [scriptblock]$Probe,
        [Parameter(Mandatory)]
        [object]$ProcessRecord,
        [Parameter(Mandatory)]
        [string]$Description
    )

    $deadline = [DateTimeOffset]::UtcNow.AddSeconds($StartupTimeoutSeconds)
    while ([DateTimeOffset]::UtcNow -lt $deadline) {
        $identity = Test-OwnedProcessIdentity -Record $ProcessRecord
        if (-not $identity.Exists -or -not $identity.Owned) {
            throw "$Description exited before readiness. $($identity.Detail)."
        }
        if (& $Probe) {
            return
        }
        Start-Sleep -Milliseconds 250
    }

    throw "$Description did not become ready within $StartupTimeoutSeconds seconds."
}

function Test-RunStatus {
    param([Parameter(Mandatory)][object]$Manifest)

    $azuriteIdentity = Test-OwnedProcessIdentity -Record $Manifest.processes.azurite
    $webIdentity = Test-OwnedProcessIdentity -Record $Manifest.processes.web
    $workerIdentity = Test-OwnedProcessIdentity -Record $Manifest.processes.worker
    $azuriteReady = $azuriteIdentity.Exists -and
        $azuriteIdentity.Owned -and
        (Test-AzuriteReady -Manifest $Manifest)
    $webReady = $webIdentity.Exists -and
        $webIdentity.Owned -and
        (Test-WebHealth -Manifest $Manifest)
    $functionsRunning = $workerIdentity.Exists -and
        $workerIdentity.Owned -and
        (Test-FunctionsRunning -Manifest $Manifest)

    return [pscustomobject][ordered]@{
        RunId = [string]$Manifest.runId
        State = [string]$Manifest.state
        SourceSha = [string]$Manifest.sourceSha
        AzuriteProcess = $azuriteIdentity.Owned -and $azuriteIdentity.Exists
        AzuriteReady = $azuriteReady
        WebProcess = $webIdentity.Owned -and $webIdentity.Exists
        WebReady = $webReady
        WorkerProcess = $workerIdentity.Owned -and $workerIdentity.Exists
        FunctionsRunning = $functionsRunning
        WebUrl = [string]$Manifest.endpoints.webBase
        PublicOrigin = $(if ($null -ne ($origin = Get-RunPublicOrigin -Manifest $Manifest)) { $origin } else { 'none' })
        FunctionsStatusUrl = [string]$Manifest.endpoints.functionsStatus
        LiveIntegrations = Format-PegasusLiveIntegrationFlags -Flags $Manifest.runtime.liveIntegrations
    }
}

function Invoke-RunSmoke {
    param([Parameter(Mandatory)][object]$Manifest)
    if (-not $Manifest.identity.initializationCompleted) {
        throw "Run '$($Manifest.runId)' has no completed local identity initialization evidence."
    }


    $status = Test-RunStatus -Manifest $Manifest
    if ($Manifest.state -ne 'Running' -or
        -not $status.AzuriteReady -or
        -not $status.WebReady -or
        -not $status.FunctionsRunning) {
        throw "Run '$($Manifest.runId)' is not ready for smoke."
    }

    $versionResponse = Invoke-LoopbackRequest `
        -Uri ([string]$Manifest.endpoints.webVersion) `
        -SkipCertificateCheck
    if ($versionResponse.StatusCode -ne 200) {
        throw "Run '$($Manifest.runId)' version diagnostic returned HTTP $($versionResponse.StatusCode)."
    }
    $version = $versionResponse.Content | ConvertFrom-Json
    if ([string]::IsNullOrWhiteSpace([string]$version.version) -or
        [string]$version.sourceSha -notmatch '^[0-9a-fA-F]{40}$' -or
        -not ([string]$version.sourceSha).Equals(
            [string]$Manifest.sourceSha,
            [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Run '$($Manifest.runId)' version diagnostic does not match its initialized source."
    }


    $smokeEvidence = [pscustomobject][ordered]@{
        RunId = [string]$Manifest.runId
        Result = 'Passed'
        StartAttempt = [int]$Manifest.startAttempt
        ObservedUtc = [DateTimeOffset]::UtcNow.ToString('O')
        WebReady = $true
        FunctionsRunning = $true
        Version = [string]$version.version
        SourceSha = ([string]$version.sourceSha).ToLowerInvariant()
        IdentityInitialized = [bool]$Manifest.identity.initializationCompleted
        HttpsOriginValidated = $true
        # Recorded, not probed: the smoke proves the loopback origin only; the
        # proxy in front of a public origin is the operator's to check.
        PublicOrigin = $(if ($null -ne ($origin = Get-RunPublicOrigin -Manifest $Manifest)) { $origin } else { 'none' })
        PublicOriginProbed = $false
        AdministratorRouteValidated = $true
        SubjectId = [string]$Manifest.identity.subjectId
        UserName = [string]$Manifest.identity.userName
        # Flags only. Smoke still probes no vendor; the verification walk does.
        LiveIntegrations = [pscustomobject](ConvertTo-FlagTable -Flags $Manifest.runtime.liveIntegrations)
    }
    $Manifest.verification.smoke = $smokeEvidence
    Write-OwnedManifest -Manifest $Manifest
    return $smokeEvidence
}

function Assert-NoReparsePoints {
    param([Parameter(Mandatory)][string]$RunRoot)

    $rootItem = Get-Item -LiteralPath $RunRoot -Force
    if (($rootItem.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
        throw "Reset refuses the run-root reparse point: $RunRoot"
    }
    $reparsePoint = Get-ChildItem -LiteralPath $RunRoot -Force -Recurse |
        Where-Object {
            ($_.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0
        } |
        Select-Object -First 1
    if ($null -ne $reparsePoint) {
        throw "Reset refuses the run-owned reparse point: $($reparsePoint.FullName)"
    }
}

function Enter-LifecycleMutex {
    $rootBytes = [System.Text.Encoding]::UTF8.GetBytes($repositoryRoot.ToUpperInvariant())
    $rootHash = [System.Convert]::ToHexString(
        [System.Security.Cryptography.SHA256]::HashData($rootBytes))
    $mutex = [System.Threading.Mutex]::new(
        $false,
        "Local\Pegasus.LocalDevelopment.$($rootHash.Substring(0, 32))")
    try {
        if (-not $mutex.WaitOne([TimeSpan]::FromSeconds(30))) {
            $mutex.Dispose()
            throw 'Another local lifecycle mutation is in progress.'
        }
    }
    catch [System.Threading.AbandonedMutexException] {
        # The abandoned owner is gone; this caller now owns the mutex.
    }
    return $mutex
}

function Start-LocalRun {
    $initialization = Get-Initialization
    $tools = Get-ToolPaths
    # Parsed before anything is created: a malformed settings file refuses the
    # Start rather than failing a half-started run.
    $localSettings = Read-PegasusLocalSettingsFile -Path $localSettingsPath
    $liveIntegrations = Get-PegasusLiveIntegrationFlags -Settings $localSettings
    $localSettingsApplied = $localSettings.Count -gt 0
    $publicOriginNeedsPasswordSignIn = 'A run with a public origin needs Features__PasswordSignIn=true in the local settings file: ' +
        'without it every caller on that origin is signed in as the Administrator.'
    if (-not [string]::IsNullOrWhiteSpace($PublicOrigin)) {
        if (-not (Test-PublicOrigin -Origin $PublicOrigin)) {
            throw "-PublicOrigin must be an absolute https origin with no path, and not loopback: $PublicOrigin"
        }
        # One hosted test instance: the only public origin is its
        # own, and only its host serves it. A run on another machine
        # stays on loopback.
        if (-not (Test-PegasusTestInstanceOrigin -Origin $PublicOrigin)) {
            throw "-PublicOrigin accepts only the hosted test instance's origin $(Get-PegasusTestInstanceOrigin); a run anywhere else is reached on its own loopback origin."
        }
        Assert-PegasusTestInstanceHost -Operation 'A run with the public origin'
        if (-not $liveIntegrations.passwordSignIn) {
            throw $publicOriginNeedsPasswordSignIn
        }
    }

    if ([string]::IsNullOrWhiteSpace($RunId)) {
        do {
            $id = [Guid]::NewGuid().ToString('N')
            $paths = Get-RunPaths -Id $id
        } while ([System.IO.Directory]::Exists($paths.RunRoot))
        $manifest = New-RunManifest `
            -Id $id `
            -Initialization $initialization `
            -FixedWebPort $WebPort `
            -LiveIntegrations $liveIntegrations `
            -LocalSettingsApplied $localSettingsApplied `
            -RequestedPublicOrigin $PublicOrigin
    }
    else {
        $paths = Get-RunPaths -Id $RunId
        if ([System.IO.File]::Exists($paths.Manifest)) {
            $manifest = Read-OwnedManifest -ManifestPath $paths.Manifest
            if ($manifest.state -notin @('Stopped', 'Failed')) {
                throw "Run '$RunId' is in state '$($manifest.state)' and cannot be started."
            }
            if ($WebPort -gt 0 -and [int]$manifest.resources.ports.webHttps -ne $WebPort) {
                throw "Run '$RunId' owns Web port $($manifest.resources.ports.webHttps); ports belong to the manifest and cannot change on restart."
            }
            # The flags follow the settings file as it is now, so a restart
            # after editing the file records what this attempt actually runs.
            Set-ManifestRuntimeValue -Manifest $manifest -Name 'liveIntegrations' -Value ([pscustomobject]$liveIntegrations)
            Set-ManifestRuntimeValue -Manifest $manifest -Name 'localSettingsApplied' -Value $localSettingsApplied
            # $PSBoundParameters here is this function's own (empty), so the
            # script-scope capture says whether -PublicOrigin was given.
            if ($script:PublicOriginGiven) {
                Set-ManifestRuntimeValue -Manifest $manifest -Name 'publicOrigin' -Value $PublicOrigin
            }
            # A production copy whose post-copy statements did not complete
            # still holds production's active mailboxes, subscriptions,
            # Principal keys and pending tidies: the copy is re-run
            # before the run serves anything.
            $copyRecords = @(
                if ([System.IO.Directory]::Exists([string]$manifest.resources.paths.state)) {
                    [System.IO.Directory]::GetFiles([string]$manifest.resources.paths.state, 'production-copy-*.json') | Sort-Object
                }
            )
            if ($copyRecords.Count -gt 0) {
                $latestCopy = Get-Content -LiteralPath $copyRecords[-1] -Raw | ConvertFrom-Json
                if (($latestCopy.PSObject.Properties.Name -contains 'statementsCompleted') -and -not [bool]$latestCopy.statementsCompleted) {
                    throw "Run '$RunId' holds a production copy whose post-copy statements did not complete ($([System.IO.Path]::GetFileName($copyRecords[-1]))): its mailboxes, subscriptions, Principal API keys, pending instruction tidies and external credentials are still production's. Re-run scripts/Copy-ProductionDatabaseToRun.ps1 -RunId $RunId before Start."
                }
            }
            if ($null -ne (Get-RunPublicOrigin -Manifest $manifest)) {
                # The recorded origin is the instance's; a restart elsewhere
                # (a copied run root on another machine) is refused.
                Assert-PegasusTestInstanceHost -Operation "Restarting run '$RunId' with its public origin"
                if (-not $liveIntegrations.passwordSignIn) {
                    throw $publicOriginNeedsPasswordSignIn
                }
            }
            # A restart runs whatever Initialize last built, so the manifest's
            # source and artifact evidence follow the marker; the smoke that
            # compared the old build is no longer evidence of this one.
            $manifest.sourceSha = ([string]$initialization.sourceSha).ToLowerInvariant()
            Set-ManifestRuntimeValue -Manifest $manifest -Name 'artifacts' -Value $initialization.runtimeArtifacts
            $manifest.verification.smoke = $null
            foreach ($role in @('azurite', 'web', 'worker')) {
                $record = $manifest.processes.PSObject.Properties[$role].Value
                $identity = Test-OwnedProcessIdentity -Record $record
                if ($identity.Exists) {
                    throw "Run '$RunId' still has a recorded $role process; stop it before restart."
                }
                $manifest.processes.$role = $null
            }
            $manifest.startAttempt = [int]$manifest.startAttempt + 1
            $manifest.state = 'Starting'
            $manifest.failure = $null
            Write-OwnedManifest -Manifest $manifest
        }
        else {
            $manifest = New-RunManifest `
                -Id $RunId `
                -Initialization $initialization `
                -FixedWebPort $WebPort `
                -LiveIntegrations $liveIntegrations `
                -LocalSettingsApplied $localSettingsApplied `
                -RequestedPublicOrigin $PublicOrigin
        }
    }

    $paths = Get-RunPaths -Id ([string]$manifest.runId)
    $databaseContext = Get-RunDatabaseContext -Manifest $manifest
    $instance = $databaseContext.InstanceName
    $databaseExists = Test-RunDatabaseExists -Manifest $manifest -Tools $tools

    try {
        foreach ($port in @(
                $manifest.resources.ports.webHttps,
                $manifest.resources.ports.functions,
                $manifest.resources.ports.azuriteBlob,
                $manifest.resources.ports.azuriteQueue,
                $manifest.resources.ports.azuriteTable,
                $manifest.resources.ports.database)) {
            if (-not (Test-TcpPortAvailable -Port ([int]$port))) {
                throw "Run '$($manifest.runId)' cannot bind owned loopback port $port."
            }
        }


        $azuriteEnvironment = @{
            AZURITE_ACCOUNTS = "$azuriteAccountName`:$azuriteAccountKey"
            FUNCTIONS_CORE_TOOLS_TELEMETRY_OPTOUT = '1'
        }
        $manifest.processes.azurite = Start-OwnedLauncher `
            -Manifest $manifest `
            -Role 'azurite' `
            -Command $tools.Node `
            -Arguments @(
                $azuriteProgram,
                '--location',
                [string]$manifest.resources.paths.azurite,
                '--debug',
                (Join-Path $manifest.resources.paths.logs "azurite-$($manifest.startAttempt).debug.log"),
                '--blobHost',
                '127.0.0.1',
                '--blobPort',
                [string]$manifest.resources.ports.azuriteBlob,
                '--queueHost',
                '127.0.0.1',
                '--queuePort',
                [string]$manifest.resources.ports.azuriteQueue,
                '--tableHost',
                '127.0.0.1',
                '--tablePort',
                [string]$manifest.resources.ports.azuriteTable
            ) `
            -WorkingDirectory $repositoryRoot `
            -Environment $azuriteEnvironment `
            -Tools $tools
        Write-OwnedManifest -Manifest $manifest
        Wait-ForReadiness `
            -Description 'Azurite' `
            -ProcessRecord $manifest.processes.azurite `
            -Probe { Test-AzuriteReady -Manifest $manifest }

        if (-not $manifest.resources.database.created) {
            if ($databaseExists) {
                throw "Database instance '$instance' exists without completed run ownership."
            }
            if ((Get-PegasusDatabaseEngineKind) -ne 'LocalDb') {
                # The credential reaches the engine through an owner-only file
                # and the started process environment, never through a command
                # line, which is world-readable on Linux.
                Assert-ExactPath `
                    -Actual $databaseContext.SecretPath `
                    -Expected (Join-Path $paths.State 'mssql.env') `
                    -Label 'Run-owned database secret'
                Write-PegasusDatabaseSecretFile `
                    -Path $databaseContext.SecretPath `
                    -Password (New-PegasusDatabasePassword)
            }
            New-PegasusDatabaseInstance `
                -InstanceName $instance `
                -Command $tools.Database `
                -ContainerName $databaseContext.ContainerName `
                -RunId $databaseContext.RunId `
                -RepositoryRoot $repositoryRoot `
                -SecretPath $databaseContext.SecretPath `
                -Port $databaseContext.Port
            $manifest.resources.database.created = $true
            Write-OwnedManifest -Manifest $manifest
        }
        elseif (-not $databaseExists) {
            throw "Run '$($manifest.runId)' lost its owned database instance; restart ownership is ambiguous."
        }
        Start-PegasusDatabaseInstance `
            -InstanceName $instance `
            -Command $tools.Database `
            -ContainerName $databaseContext.ContainerName `
            -RunId $databaseContext.RunId
        # LocalDB start is synchronous; a container start is not.
        Wait-RunDatabaseReady -Manifest $manifest -Tools $tools -TimeoutSeconds $StartupTimeoutSeconds

        $webEnvironment = Get-WebEnvironment -Manifest $manifest -Settings $localSettings
        Invoke-OwnedOneShot `
            -Manifest $manifest `
            -Name 'initialize-web' `
            -Command $tools.DotNet `
            -Arguments @(
                $webAssembly,
                '--initialize-development',
                "--Lifecycle:RunId=$($manifest.runId)"
            ) `
            -WorkingDirectory $webDirectory `
            -Environment $webEnvironment `
            -Tools $tools
        Update-PegasusDatabaseStatistics `
            -Command $tools.Database `
            -ContainerName $databaseContext.ContainerName `
            -Database $databaseContext.DatabaseName

        $manifest.identity.initializationCompleted = $true
        Write-OwnedManifest -Manifest $manifest
        $manifest.processes.web = Start-OwnedLauncher `
            -Manifest $manifest `
            -Role 'web' `
            -Command $tools.DotNet `
            -Arguments @(
                $webAssembly,
                "--Lifecycle:RunId=$($manifest.runId)"
            ) `
            -WorkingDirectory $webDirectory `
            -Environment $webEnvironment `
            -Tools $tools
        Write-OwnedManifest -Manifest $manifest
        Wait-ForReadiness `
            -Description 'Pegasus Web' `
            -ProcessRecord $manifest.processes.web `
            -Probe { Test-WebHealth -Manifest $manifest }

        if ($FailureMode -eq 'AfterWeb') {
            throw 'Injected run-scoped failure after Web readiness.'
        }
        if ($FailureMode -eq 'StoragePressure') {
            $pressurePath = Join-Path $manifest.resources.paths.state 'storage-pressure.bin'
            $stream = [System.IO.File]::Open(
                $pressurePath,
                [System.IO.FileMode]::CreateNew,
                [System.IO.FileAccess]::Write,
                [System.IO.FileShare]::None)
            try {
                $stream.SetLength([int64]$StoragePressureMegabytes * 1MB)
            }
            finally {
                $stream.Dispose()
            }
            throw "Injected run-scoped bounded storage pressure ($StoragePressureMegabytes MiB)."
        }

        # The Functions host runs from the Worker's built output and reads
        # host.json there. The SDK copies the project's file with
        # PreserveNewest, and Core Tools writes a default (base64 queue
        # encoding, no Pegasus settings) when it finds none; once that newer
        # default exists no rebuild replaces it, and every queue message the
        # Web sends is poisoned. The run's input is the project's host.json.
        $workerOutputDirectory = [System.IO.Path]::GetDirectoryName($workerAssembly)
        $projectHostJson = Join-Path $workerDirectory 'host.json'
        $outputHostJson = Join-Path $workerOutputDirectory 'host.json'
        if (-not [System.IO.File]::Exists($outputHostJson) -or
            (Get-Sha256 -Path $outputHostJson) -ne (Get-Sha256 -Path $projectHostJson)) {
            [System.IO.File]::Copy($projectHostJson, $outputHostJson, $true)
            Write-Host "Restored the Worker's host.json in its build output from $projectHostJson."
        }
        $workerEnvironment = Get-WorkerEnvironment -Manifest $manifest -Settings $localSettings
        $manifest.processes.worker = Start-OwnedLauncher `
            -Manifest $manifest `
            -Role 'worker' `
            -Command $tools.Functions `
            -Arguments @(
                'start',
                '--port',
                [string]$manifest.resources.ports.functions,
                '--no-build'
            ) `
            -WorkingDirectory ([System.IO.Path]::GetDirectoryName($workerAssembly)) `
            -Environment $workerEnvironment `
            -Tools $tools
        Write-OwnedManifest -Manifest $manifest
        Wait-ForReadiness `
            -Description 'Pegasus Functions host' `
            -ProcessRecord $manifest.processes.worker `
            -Probe { Test-FunctionsRunning -Manifest $manifest }

        $manifest.verification.readiness = [pscustomobject][ordered]@{
            Result = 'Passed'
            StartAttempt = [int]$manifest.startAttempt
            ObservedUtc = [DateTimeOffset]::UtcNow.ToString('O')
            AzuriteReady = $true
            WebReady = $true
            FunctionsRunning = $true
        }
        $manifest.state = 'Running'
        $manifest.failure = $null
        Write-OwnedManifest -Manifest $manifest
        return [pscustomobject][ordered]@{
            RunId = [string]$manifest.runId
            State = 'Running'
            WebUrl = [string]$manifest.endpoints.webBase
            WebReadyUrl = [string]$manifest.endpoints.webReady
            PublicOrigin = $(if ($null -ne ($origin = Get-RunPublicOrigin -Manifest $manifest)) { $origin } else { 'none' })
            FunctionsStatusUrl = [string]$manifest.endpoints.functionsStatus
            LiveIntegrations = Format-PegasusLiveIntegrationFlags -Flags $manifest.runtime.liveIntegrations
            ManifestPath = $paths.Manifest
        }
    }
    catch {
        $originalError = $_
        $cleanupErrors = [System.Collections.Generic.List[string]]::new()
        foreach ($role in @('worker', 'web', 'azurite')) {
            try {
                Stop-OwnedProcessTree -Manifest $manifest -Role $role
            }
            catch {
                $cleanupErrors.Add($_.Exception.Message)
            }
        }
        try {
            $failedContext = Get-RunDatabaseContext -Manifest $manifest
            $instanceState = Get-RunDatabaseState -Manifest $manifest -Tools $tools
            if ($instanceState -eq 'Running') {
                Stop-PegasusDatabaseInstance `
                    -InstanceName $instance `
                    -Command $tools.Database `
                    -ContainerName $failedContext.ContainerName `
                    -RunId $failedContext.RunId
            }
        }
        catch {
            $cleanupErrors.Add($_.Exception.Message)
        }

        $detail = $originalError.Exception.Message -replace '[\r\n]+', ' '
        if ($detail.Length -gt 500) {
            $detail = $detail.Substring(0, 500)
        }
        $manifest.state = 'Failed'
        $manifest.failure = [pscustomobject][ordered]@{
            code = 'START_FAILED'
            detail = $detail
            cleanup = @($cleanupErrors)
        }
        try {
            Write-OwnedManifest -Manifest $manifest
        }
        catch {
            $cleanupErrors.Add("Manifest update failed: $($_.Exception.Message)")
        }

        throw "Local run '$($manifest.runId)' failed. Diagnostics remain at $($paths.RunRoot). $detail"
    }
}

Get-PegasusPlatform | Out-Null
if ($Action -ne 'Start' -and $FailureMode -ne 'None') {
    throw '-FailureMode is valid only with -Action Start.'
}
if ($Action -eq 'Status' -and -not [string]::IsNullOrWhiteSpace($RunId)) {
    throw 'Status enumerates all owned runs and does not accept -RunId.'
}
if ($Action -ne 'Start' -and $PSBoundParameters.ContainsKey('WebPort')) {
    throw '-WebPort is valid only with -Action Start.'
}
$script:PublicOriginGiven = $PSBoundParameters.ContainsKey('PublicOrigin')
if ($Action -ne 'Start' -and $script:PublicOriginGiven) {
    throw '-PublicOrigin is valid only with -Action Start.'
}
if ($Action -ne 'Reset' -and $Approve) {
    throw '-Approve is valid only with -Action Reset.'
}

$mutex = $null
try {
    switch ($Action) {
        'Start' {
            $mutex = Enter-LifecycleMutex
            Start-LocalRun
        }
        'Status' {
            $manifestPaths = @(Get-OwnedManifestPaths)
            if ($manifestPaths.Count -eq 0) {
                Write-Host 'No owned local development runs exist.'
                break
            }

            # On the hosted test instance's host the classifier timer runs this
            # checkout's dist/; Status says whether that build is the
            # checkout's (#2206). Read only: Initialize rebuilds it.
            $classifierBuild = $null
            if (Test-PegasusOnTestInstanceHost) {
                try {
                    $classifierBuild = Format-PegasusClassifierBuildState -BuildState (
                        Get-PegasusClassifierBuildState `
                            -ClassifierRoot (Get-PegasusClassifierRoot -RepositoryRoot $repositoryRoot) `
                            -SourceTree (Get-PegasusClassifierSourceTree -Git (Get-RequiredApplication -Name 'git') -RepositoryRoot $repositoryRoot))
                }
                catch {
                    $classifierBuild = "unreadable: $($_.Exception.Message)"
                }
            }

            $invalid = $false
            foreach ($manifestPath in $manifestPaths) {
                try {
                    $manifest = Read-OwnedManifest -ManifestPath $manifestPath
                    $status = Test-RunStatus -Manifest $manifest
                    if ($null -ne $classifierBuild) {
                        $status | Add-Member -NotePropertyName ClassifierBuild -NotePropertyValue $classifierBuild
                    }
                    $status
                }
                catch {
                    $invalid = $true
                    [pscustomobject][ordered]@{
                        RunId = [System.IO.Path]::GetFileName(
                            [System.IO.Path]::GetDirectoryName($manifestPath))
                        State = 'Invalid'
                        Detail = $_.Exception.Message
                    }
                }
            }
            if ($invalid) {
                throw 'One or more owned local development manifests are invalid.'
            }
        }
        'Smoke' {
            $manifest = Resolve-OwnedManifest -RequestedRunId $RunId
            Invoke-RunSmoke -Manifest $manifest
        }
        'Stop' {
            $mutex = Enter-LifecycleMutex
            $manifest = Resolve-OwnedManifest -RequestedRunId $RunId
            $tools = Get-ControlToolPaths
            Stop-RunResources -Manifest $manifest -Tools $tools
            $manifest.state = 'Stopped'
            Write-OwnedManifest -Manifest $manifest
            [pscustomobject][ordered]@{
                RunId = [string]$manifest.runId
                State = 'Stopped'
                ManifestPath = (Get-RunPaths -Id ([string]$manifest.runId)).Manifest
            }
        }
        'Reset' {
            $mutex = Enter-LifecycleMutex
            $manifest = Resolve-OwnedManifest -RequestedRunId $RunId
            $paths = Get-RunPaths -Id ([string]$manifest.runId)
            Assert-NoReparsePoints -RunRoot $paths.RunRoot
            # The hosted test instance's run and any run holding a production
            # copy carry data that is not disposable: Reset needs the
            # operator's word, given as -Approve, and says first what it
            # removes. Nothing is changed before this check.
            $hostedOrigin = Get-RunPublicOrigin -Manifest $manifest
            $productionCopies = @(
                if ([System.IO.Directory]::Exists([string]$manifest.resources.paths.state)) {
                    [System.IO.Directory]::GetFiles([string]$manifest.resources.paths.state, 'production-copy-*.json') |
                        ForEach-Object { [System.IO.Path]::GetFileName($_) } | Sort-Object
                }
            )
            if (($null -ne $hostedOrigin -or $productionCopies.Count -gt 0) -and -not $Approve) {
                $what = @(
                    if ($null -ne $hostedOrigin) { "the hosted test instance's run (public origin $hostedOrigin)" }
                    if ($productionCopies.Count -gt 0) { "a run holding $($productionCopies.Count) production copy record(s): $($productionCopies -join ', ')" }
                ) -join ' and '
                throw "Run '$($manifest.runId)' is $what. Reset removes its database and everything under $($paths.RunRoot), and migrations go forward only, so nothing brings that data back. Nothing was changed. Stop the run instead to keep it, or re-run with -Approve after the operator's word for this exact run."
            }
            $tools = Get-ControlToolPaths
            $ownedPids = @(
                foreach ($role in @('worker', 'web', 'azurite')) {
                    $record = $manifest.processes.PSObject.Properties[$role].Value
                    if ($null -ne $record) {
                        [int]$record.pid
                    }
                }
            )
            Stop-RunResources -Manifest $manifest -Tools $tools
            if ($ownedPids.Count -gt 0) {
                Wait-OwnedProcessExit -ProcessIds $ownedPids
            }
            $resetContext = Get-RunDatabaseContext -Manifest $manifest
            $instance = $resetContext.InstanceName
            if ($manifest.resources.database.created -and
                (Test-RunDatabaseExists -Manifest $manifest -Tools $tools)) {
                # Removing the instance discards its databases. For the
                # container engine that is the writable layer, which is why
                # Reset needs no DROP DATABASE and no SQL client.
                Remove-PegasusDatabaseInstance `
                    -InstanceName $instance `
                    -Command $tools.Database `
                    -ContainerName $resetContext.ContainerName `
                    -RunId $resetContext.RunId
            }
            Remove-OwnedRunRoot -RunRoot $paths.RunRoot
            [pscustomobject][ordered]@{
                RunId = [string]$manifest.runId
                State = 'Reset'
                RemovedPath = $paths.RunRoot
            }
        }
    }
}
finally {
    if ($null -ne $mutex) {
        try {
            $mutex.ReleaseMutex()
        }
        finally {
            $mutex.Dispose()
        }
    }
}
