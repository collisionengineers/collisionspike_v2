<#
    .SYNOPSIS
    Copies the production database into a hosted test instance's run database
    for release rehearsal: a read-only SqlPackage extract of
    production to a local .dacpac, published over the run's own database, then
    every approved mailbox deactivated so the test Worker polls nothing until
    an Administrator re-enables a mailbox there.

    .DESCRIPTION
    Nothing is read until -Approve is given; without it the script prints the
    exact source, target and post-copy statement and exits 2. The extract is a
    live read of production under the operator's own az sign-in (the server is
    Entra-only; never a SQL login) and writes only beneath the run root; no
    storage account is written and nothing in Azure changes. The run must be
    Stopped; its database container is started for the publish and stopped
    again, and the run manifest is not touched.

    The hosted test instance's host only: the copy refuses any other
    machine before printing its plan, and the run must be the instance's (its
    manifest records the instance's public origin). The extract is removed
    once published, whether or not the publish succeeded, so the run database
    is the only copy of production on the machine; the record keeps the
    extract's size and SHA-256. Linux only: the hosted test instance runs on
    the container engine, and the post-copy statements run inside the
    container with sqlcmd reading the sa password from the container's own
    environment. SqlPackage's publish has no
    such route, so the run's sa password is on that one host command line;
    anyone who can query the container runtime can read it anyway (runbook,
    "Local database").

    Users, logins, role memberships and permissions are not published: the
    production users are Entra external users a SQL Server container cannot
    create, and the run's hosts connect as sa. Database options are not
    scripted either, since Azure SQL edition settings do not apply here. The
    data arrives with __EFMigrationsHistory, so the next Start migrates the
    copy forward to the checked-out source.

    .EXAMPLE
    pwsh ./scripts/Copy-ProductionDatabaseToRun.ps1 -RunId <run-id>
    pwsh ./scripts/Copy-ProductionDatabaseToRun.ps1 -RunId <run-id> -Approve
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^[0-9a-f]{32}$')]
    [string]$RunId,
    [string]$SqlPackage = 'sqlpackage',
    [ValidateRange(60, 7200)]
    [int]$TimeoutSeconds = 1800,
    [switch]$Approve
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$repositoryRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
. (Join-Path $PSScriptRoot 'PegasusPlatform.ps1')

# The fixed production source (the release skill's target table). Read only.
$subscriptionId = 'e6076573-23a5-46a8-acef-7e22d264e5db'
$tenantId = '858cf5b3-aa0a-47a6-9b40-4851fd0afa94'
$sqlServer = 'pegasus-prod-sql-252ow37gij.database.windows.net'
$sqlDatabase = 'pegasus'
$excludedObjectTypes = 'Users;Logins;RoleMembership;Permissions'

if ((Get-PegasusDatabaseEngineKind) -ne 'DockerSqlServer') {
    throw 'This copy supports the Linux container engine the hosted test instance runs on.'
}
Assert-PegasusTestInstanceHost -Operation 'The production copy'

$runRoot = Join-Path (Join-Path $repositoryRoot 'artifacts/local-development') $RunId
$manifestPath = Join-Path $runRoot 'run-manifest.json'
if (-not [System.IO.File]::Exists($manifestPath)) {
    throw "No owned run manifest exists for run '$RunId': $manifestPath"
}
$manifest = [System.IO.File]::ReadAllText($manifestPath) | ConvertFrom-Json -Depth 30
if ([string]$manifest.runId -ne $RunId -or $manifest.kind -ne 'Pegasus.LocalDevelopment.Run') {
    throw "The manifest at $manifestPath does not describe run '$RunId'."
}
if ([string]$manifest.state -ne 'Stopped') {
    throw "Run '$RunId' is '$($manifest.state)'; stop it first: pwsh ./scripts/Invoke-LocalDevelopment.ps1 -Action Stop -RunId $RunId"
}
if (-not $manifest.resources.database.created) {
    throw "Run '$RunId' has no database yet; Start it once so the lifecycle owns one, then Stop it."
}
$runOrigin = $manifest.runtime.PSObject.Properties['publicOrigin']
if ($null -eq $runOrigin -or -not (Test-PegasusTestInstanceOrigin -Origin ([string]$runOrigin.Value))) {
    throw "Run '$RunId' is not the hosted test instance's run: its manifest records no public origin of $(Get-PegasusTestInstanceOrigin). Production is copied only into the instance."
}

$databaseName = [string]$manifest.resources.database.databaseName
if ($databaseName -ne "PegasusDevelopment_$RunId") {
    throw "Unexpected run database name '$databaseName'."
}
$containerName = Get-PegasusDatabaseContainerName -RunId $RunId
$databasePort = [int]$manifest.resources.ports.database
$secretPath = [string]$manifest.resources.database.secretPath
$stamp = [DateTimeOffset]::UtcNow.ToString('yyyyMMddTHHmmssZ')
$dacpacPath = Join-Path $runRoot "state/pegasus-production-$stamp.dacpac"
$recordPath = Join-Path $runRoot "state/production-copy-$stamp.json"
$deactivateStatement = 'UPDATE dbo.ApprovedMailboxes SET ActivatedAtUtc = NULL WHERE ActivatedAtUtc IS NOT NULL;'
# A copied subscription row would make the instance renew production's
# subscription instead of creating its own under its own webhook.
$clearSubscriptionsStatement = 'DELETE FROM dbo.ApprovedMailboxSubscriptions;'
# Production's Principal API keys must not authenticate against the instance.
$pauseCredentialsStatement = "UPDATE dbo.PrincipalApiCredentials SET State = 'Paused', PausedAtUtc = SYSUTCDATETIME(), Version = Version + 1 WHERE State = 'Active';"
# The copied pending answered-instruction tidies are closed here, so
# enabling a production mailbox on the instance moves none of them. The tidy
# also moves only in an activated mailbox, so the instance's own send
# that answers a copied instruction moves nothing in a mailbox not enabled.
$closeTidiesStatement = "UPDATE dbo.StaffMailSendOperations SET InstructionMoveState = 'Failed', InstructionMoveFailureCode = 'production_copy' WHERE InstructionMoveState IS NULL AND Purpose = 'CaseReport' AND State = 'Sent';"
# The Delete case correspondence tidy moves only in an activated
# mailbox, but a copied ticked send would move production mail as soon
# as the operator enabled that mailbox on the instance, so the copied ticked
# sends are closed too, whatever their state: a copied Submitted send later
# seen as Sent must not move production mail. A copy from before the column
# existed has none to close.
$closeCorrespondenceTidiesStatement = "IF COL_LENGTH('dbo.StaffMailSendOperations', 'CorrespondenceMoveState') IS NOT NULL EXEC('UPDATE dbo.StaffMailSendOperations SET CorrespondenceMoveState = ''Failed'', CorrespondenceMoveFailureCode = ''production_copy'' WHERE TidiesCaseCorrespondence = 1 AND CorrespondenceMoveState IS NULL;');"
# Per-user external credentials (Glass's logins) are protected under
# production's key ring, which stays in production; the copied rows are cleared
# as Clear does, and the logins are re-entered on the instance.
$clearExternalCredentialsStatement = "UPDATE dbo.UserExternalCredentials SET Enabled = 0, ProtectedCredential = '', CredentialGeneration = CredentialGeneration + 1, Version = Version + 1, ConcurrencyToken = NEWID(), UpdatedBy = 'production_copy', UpdatedAtUtc = SYSUTCDATETIME() WHERE ProtectedCredential <> '';"
# The integrations' logins are protected under the key ring of the host
# that stored them, so production's copied rows are unreadable here.
# The instance keeps its own: they are set aside in the container's
# tempdb before the publish replaces the run database, and put back in place of
# production's after it; with none kept, production's rows are still removed,
# so the logins read as not set. Each statement passes over a schema without
# the table.
$keptIntegrationLoginsTable = 'tempdb.dbo.PegasusKeptIntegrationLogins'
$integrationLoginColumns = 'Id, ProtectedLogin, ProtectedPendingLink, PendingLinkExpiresAtUtc, Generation, UpdatedBy, UpdatedAtUtc, Version, ConcurrencyToken'
$keepIntegrationLoginsStatement = "IF OBJECT_ID('$keptIntegrationLoginsTable') IS NOT NULL DROP TABLE $keptIntegrationLoginsTable; DECLARE @kept int = 0; IF OBJECT_ID('dbo.IntegrationLogins') IS NOT NULL EXEC sp_executesql N'SELECT $integrationLoginColumns INTO $keptIntegrationLoginsTable FROM dbo.IntegrationLogins; SET @count = @@ROWCOUNT;', N'@count int OUTPUT', @count = @kept OUTPUT; SELECT @kept;"
$restoreIntegrationLoginsStatement = "DECLARE @restored int = 0; IF OBJECT_ID('dbo.IntegrationLogins') IS NOT NULL BEGIN DELETE FROM dbo.IntegrationLogins; IF OBJECT_ID('$keptIntegrationLoginsTable') IS NOT NULL EXEC sp_executesql N'INSERT INTO dbo.IntegrationLogins ($integrationLoginColumns) SELECT $integrationLoginColumns FROM $keptIntegrationLoginsTable; SET @count = @@ROWCOUNT;', N'@count int OUTPUT', @count = @restored OUTPUT; END; IF OBJECT_ID('$keptIntegrationLoginsTable') IS NOT NULL DROP TABLE $keptIntegrationLoginsTable; SELECT @restored;"

Write-Host "Source:   $sqlServer / $sqlDatabase (read-only extract under your az sign-in)"
Write-Host "Dacpac:   $dacpacPath (removed once published; the run database is the only copy)"
Write-Host "Target:   container $containerName, database $databaseName (replaced)"
Write-Host "First:    $keepIntegrationLoginsStatement"
Write-Host "Then:     $restoreIntegrationLoginsStatement"
Write-Host "          $deactivateStatement"
Write-Host "          $clearSubscriptionsStatement"
Write-Host "          $pauseCredentialsStatement"
Write-Host "          $closeTidiesStatement"
Write-Host "          $closeCorrespondenceTidiesStatement"
Write-Host "          $clearExternalCredentialsStatement"
Write-Host "Skipped:  $excludedObjectTypes; database options"
if (-not $Approve) {
    Write-Host 'Nothing was read or written. Re-run with -Approve to copy.'
    exit 2
}

function Get-RequiredApplication {
    param([Parameter(Mandatory)][string]$Name, [Parameter(Mandatory)][string]$Repair)

    $command = Get-Command $Name -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -eq $command) {
        throw "$Name is required. Repair: $Repair"
    }
    return [string]$command.Source
}

$sqlPackageCommand = Get-RequiredApplication -Name $SqlPackage -Repair 'dotnet tool install --global microsoft.sqlpackage'
$docker = Get-RequiredApplication -Name (Get-PegasusDatabaseCommandName) -Repair (Get-PegasusRepairHint -Id 'database-engine')
$az = Get-RequiredApplication -Name 'az' -Repair 'install the Azure CLI and sign in with az login'

$account = & $az account show --output json 2>$null | Out-String
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($account)) {
    throw 'az account show failed: sign in with az login before reading production.'
}
$accountInfo = $account | ConvertFrom-Json
if ([string]$accountInfo.id -ne $subscriptionId -or [string]$accountInfo.tenantId -ne $tenantId) {
    throw "The az account is not the Pegasus subscription: $($accountInfo.id) in tenant $($accountInfo.tenantId)."
}
Write-Host "Azure account: $($accountInfo.user.name) ($($accountInfo.name))"

function Invoke-RunSql {
    <#
        .SYNOPSIS
        Runs one statement inside the container against the run database; the
        sa password is read from the container's environment, never passed in.
    #>
    param([Parameter(Mandatory)][string]$Query)

    if ($Query.Contains('"')) {
        throw 'Run SQL statements may not contain double quotes.'
    }
    # -I: QUOTED_IDENTIFIER on. sqlcmd's default is off, and the copied schema's
    # filtered indexes refuse an UPDATE under it (first run, 3 November 2026).
    $script = 'exec 2>&1; /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P "$MSSQL_SA_PASSWORD" -C -b -I -l 30 -h -1 -W -d "' +
        $databaseName + '" -Q "SET NOCOUNT ON; ' + $Query + '"'
    $output = (& $docker exec $containerName bash -c $script 2>&1 | Out-String).Trim()
    if ($LASTEXITCODE -ne 0) {
        throw "A run SQL statement failed (exit $LASTEXITCODE): $output"
    }
    return $output
}

function Wait-RunDatabase {
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds(180)
    while ([DateTimeOffset]::UtcNow -lt $deadline) {
        if (Test-PegasusDatabaseReady -Command $docker -ContainerName $containerName -Port $databasePort -Database '') {
            return
        }
        Start-Sleep -Milliseconds 500
    }
    throw "The run database container '$containerName' did not become ready."
}

# The extract is production's data in one file; it lives only between the
# extract and the publish, and is removed on any exit.
function Remove-Extract {
    if ([System.IO.File]::Exists($dacpacPath)) {
        [System.IO.File]::Delete($dacpacPath)
        Write-Host "Removed the extract $dacpacPath."
    }
}

# The record is written once the publish has replaced the run database,
# whether or not the statements after it complete: a run holding a copy whose
# deactivations failed is production's live configuration under a test Worker,
# and Start refuses it until the copy is re-run.
$published = $false
$statementsCompleted = $false
$deactivated = $subscriptionsCleared = $credentialsPaused = $tidiesClosed = $correspondenceTidiesClosed = $externalCredentialsCleared = $integrationLoginsKept = $migrationHead = $caseCount = $null
function Write-CopyRecord {
    $record = [ordered]@{
        kind = 'Pegasus.LocalDevelopment.ProductionCopy'
        runId = $RunId
        copiedUtc = [DateTimeOffset]::UtcNow.ToString('O')
        source = [ordered]@{ server = $sqlServer; database = $sqlDatabase; account = [string]$accountInfo.user.name }
        dacpac = [ordered]@{ sha256 = $dacpacSha256; bytes = [int64]$dacpacBytes; retained = $false }
        excludedObjectTypes = $excludedObjectTypes
        statementsCompleted = $statementsCompleted
        migrationHead = $migrationHead
        caseCount = $(if ($null -ne $caseCount) { [int]$caseCount } else { $null })
        mailboxesDeactivated = $(if ($null -ne $deactivated) { [int]$deactivated } else { $null })
        subscriptionsCleared = $(if ($null -ne $subscriptionsCleared) { [int]$subscriptionsCleared } else { $null })
        principalCredentialsPaused = $(if ($null -ne $credentialsPaused) { [int]$credentialsPaused } else { $null })
        instructionTidiesClosed = $(if ($null -ne $tidiesClosed) { [int]$tidiesClosed } else { $null })
        correspondenceTidiesClosed = $(if ($null -ne $correspondenceTidiesClosed) { [int]$correspondenceTidiesClosed } else { $null })
        externalCredentialsCleared = $(if ($null -ne $externalCredentialsCleared) { [int]$externalCredentialsCleared } else { $null })
        integrationLoginsKept = $(if ($null -ne $integrationLoginsKept) { [int]$integrationLoginsKept } else { $null })
    }
    [System.IO.File]::WriteAllText($recordPath, (($record | ConvertTo-Json -Depth 5) + "`n"), [System.Text.UTF8Encoding]::new($false))
    if (-not $statementsCompleted) {
        Write-Warning "The publish replaced the run database but the post-copy statements did not complete; record $recordPath says so, and Start refuses run $RunId until the copy is re-run."
    }
}

try {
# 1. Extract production, read only, to the local file. The connection carries
#    no secret: Active Directory Default takes the operator's az sign-in.
[System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($dacpacPath)) | Out-Null
$env:AZURE_TOKEN_CREDENTIALS = 'AzureCliCredential'
try {
    $sourceConnection = "Server=tcp:$sqlServer,1433;Initial Catalog=$sqlDatabase;Authentication=Active Directory Default;Encrypt=True;TrustServerCertificate=False;Connect Timeout=60"
    Write-Host 'Extracting production (schema and all table data)...'
    & $sqlPackageCommand /Action:Extract `
        "/SourceConnectionString:$sourceConnection" `
        "/TargetFile:$dacpacPath" `
        /p:ExtractAllTableData=true `
        /p:IgnorePermissions=true `
        /p:IgnoreUserLoginMappings=true `
        /p:VerifyExtraction=true `
        "/p:CommandTimeout=$TimeoutSeconds"
    if ($LASTEXITCODE -ne 0) {
        throw "SqlPackage Extract failed with exit code $LASTEXITCODE."
    }
}
finally {
    Remove-Item Env:AZURE_TOKEN_CREDENTIALS -ErrorAction SilentlyContinue
}
$dacpacSha256 = (Get-FileHash -LiteralPath $dacpacPath -Algorithm SHA256).Hash.ToLowerInvariant()
$dacpacBytes = [System.IO.FileInfo]::new($dacpacPath).Length
Write-Host "Extracted $dacpacBytes bytes, SHA-256 $dacpacSha256."

# 2. Publish over the run database. CreateNewDatabase replaces the existing
#    run database, so no separate DROP is needed and the run keeps its name.
Start-PegasusDatabaseInstance -InstanceName $databaseName -Command $docker -ContainerName $containerName -RunId $RunId
try {
    Wait-RunDatabase
    # The instance's own integration logins, set aside before the
    # publish replaces the database that holds them.
    $integrationLoginsSetAside = Invoke-RunSql -Query $keepIntegrationLoginsStatement
    Write-Host "Set aside $integrationLoginsSetAside integration login row(s) of the instance."
    $password = Read-PegasusDatabaseSecretFile -Path $secretPath
    $targetConnection = Get-PegasusDatabaseConnectionString `
        -InstanceName $databaseName -DatabaseName $databaseName -Port $databasePort -Password $password
    Write-Host "Publishing into $databaseName..."
    & $sqlPackageCommand /Action:Publish `
        "/SourceFile:$dacpacPath" `
        "/TargetConnectionString:$targetConnection" `
        /p:CreateNewDatabase=true `
        /p:BlockOnPossibleDataLoss=false `
        /p:AllowIncompatiblePlatform=true `
        /p:ScriptDatabaseOptions=false `
        "/p:ExcludeObjectTypes=$excludedObjectTypes" `
        "/p:CommandTimeout=$TimeoutSeconds"
    if ($LASTEXITCODE -ne 0) {
        throw "SqlPackage Publish failed with exit code $LASTEXITCODE."
    }
    $published = $true

    # 3. Deactivate every approved mailbox: the copy carries production's
    #    activated rows, and the test Worker must poll nothing until an
    #    Administrator enables a mailbox on the instance. Then clear the copied
    # subscriptions, pause the copied Principal API keys and
    #    close the copied pending instruction and correspondence tidies and clear the copied
    # external credentials production's key ring protects. The
    # instance's own integration logins go back first, so a later
    #    statement that fails cannot leave them in the container's tempdb.
    $integrationLoginsKept = Invoke-RunSql -Query $restoreIntegrationLoginsStatement
    $deactivated = Invoke-RunSql -Query ($deactivateStatement + ' SELECT @@ROWCOUNT;')
    $subscriptionsCleared = Invoke-RunSql -Query ($clearSubscriptionsStatement + ' SELECT @@ROWCOUNT;')
    $credentialsPaused = Invoke-RunSql -Query ($pauseCredentialsStatement + ' SELECT @@ROWCOUNT;')
    $tidiesClosed = Invoke-RunSql -Query ($closeTidiesStatement + ' SELECT @@ROWCOUNT;')
    $correspondenceTidiesClosed = Invoke-RunSql -Query ($closeCorrespondenceTidiesStatement + ' SELECT @@ROWCOUNT;')
    $externalCredentialsCleared = Invoke-RunSql -Query ($clearExternalCredentialsStatement + ' SELECT @@ROWCOUNT;')
    $migrationHead = Invoke-RunSql -Query 'SELECT TOP 1 MigrationId FROM dbo.__EFMigrationsHistory ORDER BY MigrationId DESC;'
    $caseCount = Invoke-RunSql -Query 'SELECT COUNT(*) FROM dbo.Cases;'
    $statementsCompleted = $true
}
finally {
    Stop-PegasusDatabaseInstance -InstanceName $databaseName -Command $docker -ContainerName $containerName -RunId $RunId
}
}
finally {
    Remove-Extract
    if ($published) { Write-CopyRecord }
}

Write-Host "Copied. Migration head $migrationHead; $caseCount Cases; $deactivated mailbox row(s) deactivated; $subscriptionsCleared subscription row(s) cleared; $credentialsPaused Principal API key(s) paused; $tidiesClosed pending instruction tidy(ies) closed; $correspondenceTidiesClosed pending correspondence tidy(ies) closed; $externalCredentialsCleared external credential(s) cleared; $integrationLoginsKept integration login(s) of the instance kept."
Write-Host "Record: $recordPath"
Write-Host "Next: pwsh ./scripts/Invoke-LocalDevelopment.ps1 -Action Start -RunId $RunId  (migrates the copy forward), then enable a mailbox in Administration > Mailboxes for intake and send, and re-enter Glass's logins in Administration > Accounts."
