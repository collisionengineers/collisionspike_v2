#!/usr/bin/env pwsh
<#
.SYNOPSIS
Behaviour tests for the release validation scripts, against a fake Azure CLI.

.DESCRIPTION
Runs Invoke-ProductionSmoke.ps1 -WorkerOnly and Test-AzureDeploymentPlan.ps1
-Mode PreProvision in a child pwsh with a fake `az` and `azd` first on PATH.
The fakes record every argument list and answer from fixture files, so the
tests prove what the scripts refuse before any live read, what they accept,
and which exact target they bind to. No Azure call is made.

Then runs Invoke-Release.ps1 against a stateful fake estate (stop, start and
deploy change what later reads return), a bare Git repository standing in for
origin, a worktree with fixture artifacts that pass the manifest validator,
and PEGASUS_TEST_MIGRATION_HEAD for the one read a fake CLI cannot answer. The
cases prove the order of the containment writes, that nothing starts before the
new Web package is on the stopped site, that a resumed run never contains
twice, when provision runs, and that a stale or unapproved input is refused
before any write. The full smoke is stopped at its run-from-package read by
the fake, so no case reaches SQL or the public origin.

.EXAMPLE
pwsh ./scripts/Test-ReleaseValidation.ps1
#>
[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'PegasusPlatform.ps1')

$productionSmoke = Join-Path $PSScriptRoot 'Invoke-ProductionSmoke.ps1'
$deploymentPlan = Join-Path $PSScriptRoot 'Test-AzureDeploymentPlan.ps1'
$expectedSettingNames = @(Get-PegasusWorkerDisabledSettingNames)
# The fixture pull request's merge commit on dev, set once the fixture has
# merged it; New-Estate hands it to the fake gh.
$script:fixturePullMergeSha = ''
$approvedSubscription = 'e6076573-23a5-46a8-acef-7e22d264e5db'
$root = Join-Path ([IO.Path]::GetTempPath()) "pegasus-release-validation-$([guid]::NewGuid().ToString('N'))"

function Assert-True {
    param(
        [Parameter(Mandatory)][bool] $Condition,
        [Parameter(Mandatory)][string] $Case,
        [Parameter(Mandatory)][string] $Failure,
        [string] $Diagnostic = ''
    )

    if (-not $Condition) {
        throw "$Case`: $Failure`n$Diagnostic"
    }
}

function ConvertTo-SingleLine {
    param([AllowEmptyString()][string] $Value)

    # pwsh wraps error text at the console width and prefixes continuation
    # lines with '|'; collapse both so a sentence can be matched whole. On a
    # CI runner the error view is also ANSI-coloured, so strip that first.
    $plain = [regex]::Replace($Value, '\x1b\[[0-9;]*[A-Za-z]', '')
    return [regex]::Replace([regex]::Replace($plain, '\s*\|\s*', ' '), '\s+', ' ')
}

function New-ExactSettings {
    param([Parameter(Mandatory)][string] $Value)

    $settings = [System.Collections.Generic.List[hashtable]]::new()
    foreach ($name in $expectedSettingNames) {
        $settings.Add([ordered]@{ name = $name; value = $Value })
    }
    # The comma keeps the list whole instead of unrolling it into an array.
    return , $settings
}

function New-CompiledWorkerTemplate {
    $resources = @($expectedSettingNames | ForEach-Object {
        [ordered]@{ name = $_; value = "[if(variables('workerActivationApproved'), 'false', 'true')]" }
    })
    # Ordered: the validator's regexes read name before value and type before
    # defaultValue, and a plain hashtable serialises in hash order.
    return [ordered]@{
        resources = $resources
        variables = @{ workerActivationApproved = "[equals(parameters('workerActivation'), 'approved-live-worker')]" }
        parameters = @{ workerActivation = [ordered]@{ type = 'string'; defaultValue = 'disabled' } }
    } | ConvertTo-Json -Depth 6 -Compress
}

function New-ValidPreProvisionEnvironment {
    return [ordered]@{
        AZURE_SUBSCRIPTION_ID = $approvedSubscription
        AZURE_TENANT_ID = '858cf5b3-aa0a-47a6-9b40-4851fd0afa94'
        AZURE_RESOURCE_GROUP = 'rg-pegasus-prod'
        WORKER_APP_NAME = 'pegasus-prod-worker-252ow37gij'
        PEGASUS_WORKER_ACTIVATION = 'disabled'
        BOX_HOLDING_FOLDER_ID = 'test-holding-folder'
        AZURE_KEY_VAULT_NAME = 'pegasusprodkv252ow37g'
        GITHUB_PROBLEM_REPORT_TOKEN_SECRET_URI =
            'https://pegasusprodkv252ow37g.vault.azure.net/secrets/problem-report-token/version-one'
        GITHUB_PROBLEM_REPORT_REPOSITORY = 'example/private-problem-reports'
        EXPERIAN_BASE_URI = 'https://sandbox-uk-api.experian.com/ukci/automotive'
        EXPERIAN_TOKEN_URI = 'https://sandbox-uk-api.experian.com/oauth2/v1/token'
        ANTHROPIC_API_KEY_SECRET_URI =
            'https://pegasusprodkv252ow37g.vault.azure.net/secrets/anthropic-api-key/version-one'
        AUTOMATION_MCP_SIGNING_CERTIFICATE_SECRET_URIS =
            'https://pegasusprodkv252ow37g.vault.azure.net/secrets/signing-current/version-one,' +
            'https://pegasusprodkv252ow37g.vault.azure.net/secrets/signing-retained/version-two'
        AUTOMATION_MCP_ENCRYPTION_CERTIFICATE_SECRET_URIS =
            'https://pegasusprodkv252ow37g.vault.azure.net/secrets/encryption/version-three'
    }
}

function Write-FakeCli {
    <#
        The fake `az` appends its arguments to PEGASUS_TEST_AZ_ARGUMENTS_PATH,
        answers `bicep build` with the compiled-template fixture, a
        PendingWorkRecoverySchedule query with the once-per-minute cron,
        `functionapp list` and the classifier's `resource show` from the
        classifier-state fixture (empty: no classifier), and every other call
        with the settings fixture.
        The fake `azd` prints the environment fixture.
    #>
    param([Parameter(Mandatory)][string] $Directory)

    # PowerShell resolves a bare `az` to az.ps1 on PATH on Windows and Linux
    # alike, so one fake serves both platforms and no cmd or sh quoting is
    # involved. The scripts under test call `& az ...` from pwsh.
    Set-Content -LiteralPath (Join-Path $Directory 'az.ps1') -Value @'
param([Parameter(ValueFromRemainingArguments)][string[]] $Arguments)
$joined = $Arguments -join ' '
Add-Content -LiteralPath $env:PEGASUS_TEST_AZ_ARGUMENTS_PATH -Value $joined
if ($joined.Contains('bicep build')) { Get-Content -Raw -LiteralPath $env:PEGASUS_TEST_AZ_COMPILED_TEMPLATE_PATH; exit 0 }
if ($joined.Contains('PendingWorkRecoverySchedule')) { '0 * * * * *'; exit 0 }
if ($joined.Contains('functionapp list')) { if ($env:PEGASUS_TEST_AZ_CLASSIFIER_STATE) { 'pegasus-prod-classifier-252ow37gij' }; exit 0 }
if ($joined.Contains('resource show') -and $joined.Contains('pegasus-prod-classifier-252ow37gij')) { $env:PEGASUS_TEST_AZ_CLASSIFIER_STATE; exit 0 }
if ($joined.Contains('configreferences/appsettings')) {
    if ($env:PEGASUS_TEST_AZ_KV_WARNING) { [Console]::Error.WriteLine($env:PEGASUS_TEST_AZ_KV_WARNING) }
    if ($env:PEGASUS_TEST_AZ_KV_RESOLVE_ON_ATTEMPT -and $env:PEGASUS_TEST_AZ_KV_COUNTER_PATH) {
        $attempt = 1
        if (Test-Path -LiteralPath $env:PEGASUS_TEST_AZ_KV_COUNTER_PATH) {
            $attempt = ([int](Get-Content -Raw -LiteralPath $env:PEGASUS_TEST_AZ_KV_COUNTER_PATH).Trim()) + 1
        }
        Set-Content -LiteralPath $env:PEGASUS_TEST_AZ_KV_COUNTER_PATH -Value "$attempt" -Encoding ascii
        if ($attempt -ge [int]$env:PEGASUS_TEST_AZ_KV_RESOLVE_ON_ATTEMPT -and $env:PEGASUS_TEST_AZ_KV_RESOLVED_JSON) {
            $env:PEGASUS_TEST_AZ_KV_RESOLVED_JSON; exit 0
        }
    }
    if ($env:PEGASUS_TEST_AZ_KV_REFS_JSON) { $env:PEGASUS_TEST_AZ_KV_REFS_JSON; exit 0 }
    '{"value":[]}'; exit 0
}
Get-Content -Raw -LiteralPath $env:PEGASUS_TEST_AZ_SETTINGS_PATH
exit 0
'@ -Encoding ascii
    Set-Content -LiteralPath (Join-Path $Directory 'azd.ps1') -Value @'
Get-Content -LiteralPath $env:PEGASUS_TEST_AZD_VALUES_PATH
exit 0
'@ -Encoding ascii
}

# --- Invoke-Release.ps1 fixtures ---------------------------------------------

$releaseScript = Join-Path $PSScriptRoot 'Invoke-Release.ps1'
$repositoryRoot = Split-Path -Parent $PSScriptRoot
# The fixture release steps from the live v1.0.0 tag to 1.1.0.
$releaseVersion = '1.1.0'
$liveVersion = '1.0.0'
$releaseWebOrigin = 'https://pegasus-prod-web-252ow37gij.azurewebsites.net/'
$oldWebSha = 'a' * 40

function New-ReleaseEnvironment {
    # The PreProvision environment plus what PreMigration, the migration host
    # and the head read require.
    $environment = New-ValidPreProvisionEnvironment
    $environment['AZURE_SQL_SERVER_FQDN'] = 'pegasus-prod-sql-252ow37gij.database.windows.net'
    $environment['AZURE_SQL_DATABASE_NAME'] = 'pegasus'
    $environment['WEB_IDENTITY_CLIENT_ID'] = '00000000-0000-0000-0000-000000000001'
    $environment['WORKER_IDENTITY_CLIENT_ID'] = '00000000-0000-0000-0000-000000000002'
    $environment['TRANSPORT_STORAGE_ACCOUNT_NAME'] = 'pegtrans252ow37gij'
    $environment['CUSTODY_STORAGE_ACCOUNT_NAME'] = 'pegcustody252ow37gij'
    $environment['GLASS_MARKET_VALUE_ASSESSOR_BASE_URI'] = 'https://example.test/assessor/'
    $environment['GLASS_ESTIMATOR_BASE_URI'] = 'https://example.test/estimator/'
    $environment['GLASS_REPAIR_PROFILE_ID'] = 'profile'
    # Every key infra/main.parameters.json references without a default, which
    # the preflight requires before the approval (#1931); the estate holds a
    # classifier by default, so its activation is approved.
    $environment['PEGASUS_ENVIRONMENT_NAME'] = 'prod'
    $environment['AZURE_PRINCIPAL_ID'] = '00000000-0000-0000-0000-000000000003'
    $environment['AZURE_PRINCIPAL_NAME'] = 'operator@example.test'
    $environment['PEGASUS_DEPLOYMENT_MODE'] = 'production'
    $environment['PEGASUS_ALERT_EMAIL'] = 'alerts@example.test'
    $environment['PEGASUS_CLASSIFIER_ACTIVATION'] = 'approved'
    $environment['DVSA_TOKEN_URI'] = 'https://example.test/dvsa/token'
    $environment['DVSA_SCOPE'] = 'https://example.test/dvsa/.default'
    foreach ($key in 'GRAPH_CHANGE_NOTIFICATION_CLIENT_STATE_SECRET_URI', 'BOX_CONFIG_JSON_SECRET_URI',
        'BOX_CLIENT_SECRET_SECRET_URI', 'AUTOMATION_MCP_CLIENT_SECRET_URI', 'DVLA_API_KEY_SECRET_URI',
        'DVSA_CLIENT_ID_SECRET_URI', 'DVSA_CLIENT_SECRET_SECRET_URI', 'DVSA_API_KEY_SECRET_URI') {
        $environment[$key] = "https://pegasusprodkv252ow37g.vault.azure.net/secrets/$($key.ToLowerInvariant().Replace('_', '-'))/version-one"
    }
    return $environment
}

function New-Estate {
    # The fake estate's starting state. The fake `az` reads and rewrites it.
    param(
        [string] $WebState = 'Running',
        [bool] $WebServing = $true,
        [string] $WebSourceSha = $oldWebSha,
        [string] $WorkerState = 'Running',
        [string] $WorkerDisabled = 'false',
        [bool] $ClassifierPresent = $true,
        [string] $ClassifierState = 'Running',
        [bool] $StickyServing = $false,
        # What the hosted test instance serves; the candidate unless a case says otherwise.
        [string] $InstanceSourceSha = '',
        # What the Web App reports before the release; the release version once it serves the candidate.
        [string] $WebVersion = $liveVersion,
        # The one pull request's closing issue and its labels.
        [bool] $PullClosesIssue = $true,
        [string[]] $IssueLabels = @('type:feature'),
        # The push-to-dev run's conclusion, whether the pull request reports
        # any check, and the rulesets gh reads back.
        [string] $DevRunConclusion = 'success',
        [bool] $PullHasChecks = $true,
        # The pull request's rollup as gh returns it, when a case needs more than one green check.
        [string] $PullChecksJson = '',
        [string[]] $Rulesets = @('dev', 'main', 'release tags'),
        # The commit on dev that GitHub reports as the one pull request's merge;
        # empty until the fixture has merged it.
        [string] $PullMergeSha = $script:fixturePullMergeSha,
        [object[]] $WebKeyVaultReferences = @(),
        [object[]] $WorkerKeyVaultReferences = @(),
        [object[]] $ClassifierKeyVaultReferences = @(),
        [string[]] $DisabledSecrets = @(),
        [string[]] $MissingSecrets = @(),
        [string[]] $MissingSecretGrants = @(),
        [bool] $EmitKeyVaultWarning = $false,
        [Parameter(Mandatory)][string] $NewSha
    )
    return [ordered]@{
        web = [ordered]@{ state = $WebState; serving = $WebServing; sourceSha = $WebSourceSha; deployedSha = $WebSourceSha; version = $WebVersion; releaseVersion = $releaseVersion; stickyServing = $StickyServing }
        instance = [ordered]@{ sourceSha = $(if ($InstanceSourceSha) { $InstanceSourceSha } else { $NewSha }) }
        pullClosesIssue = $PullClosesIssue
        pullHasChecks = $PullHasChecks
        pullChecksJson = $PullChecksJson
        pullMergeSha = $PullMergeSha
        issueLabels = @($IssueLabels)
        devRunConclusion = $DevRunConclusion
        rulesets = @($Rulesets)
        worker = [ordered]@{ state = $WorkerState; disabled = $WorkerDisabled }
        classifier = [ordered]@{ present = $ClassifierPresent; state = $ClassifierState }
        keyVault = [ordered]@{
            webRefs = @($WebKeyVaultReferences)
            workerRefs = @($WorkerKeyVaultReferences)
            classifierRefs = @($ClassifierKeyVaultReferences)
            disabledSecrets = @($DisabledSecrets)
            missingSecrets = @($MissingSecrets)
            missingGrants = @($MissingSecretGrants)
            emitWarning = $EmitKeyVaultWarning
        }
        newSha = $NewSha
    }
}

function Write-FakeReleaseCli {
    <#
        The stateful fakes. `az` answers reads from the estate file and
        rewrites it on stop, start, deploy and census writes; its HTTP probes
        (`az rest`) answer from the same file. `azd` reads and rewrites the
        environment fixture. `gh` answers one green pull request. Every call
        is appended to the arguments file with its command name first.
    #>
    param([Parameter(Mandatory)][string] $Directory)

    Set-Content -LiteralPath (Join-Path $Directory 'az.ps1') -Encoding ascii -Value @'
param([Parameter(ValueFromRemainingArguments)][string[]] $Arguments)
$joined = $Arguments -join ' '
Add-Content -LiteralPath $env:PEGASUS_TEST_AZ_ARGUMENTS_PATH -Value "az $joined"
$statePath = $env:PEGASUS_TEST_RELEASE_STATE_PATH
$state = Get-Content -Raw -LiteralPath $statePath | ConvertFrom-Json
function Save-State { $state | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $statePath -Encoding ascii }
function Get-Argument([string] $Name) {
    $index = [Array]::IndexOf($Arguments, $Name)
    if ($index -ge 0 -and $index + 1 -lt $Arguments.Count) { return $Arguments[$index + 1] }
    return ''
}
$name = Get-Argument '--name'
$web = 'pegasus-prod-web-252ow37gij'
$worker = 'pegasus-prod-worker-252ow37gij'
$classifier = 'pegasus-prod-classifier-252ow37gij'
$vaultId = '/subscriptions/e6076573-23a5-46a8-acef-7e22d264e5db/resourceGroups/rg-pegasus-prod/providers/Microsoft.KeyVault/vaults/pegasusprodkv252ow37g'
if ($joined.StartsWith('account show')) { '{"subscription":"e6076573-23a5-46a8-acef-7e22d264e5db","tenant":"858cf5b3-aa0a-47a6-9b40-4851fd0afa94","user":"operator@example.test"}'; exit 0 }
if ($joined.StartsWith('account get-access-token')) { 'fake-token'; exit 0 }
if ($joined.StartsWith('keyvault show')) { $vaultId; exit 0 }
if ($joined.StartsWith('identity show')) { "principal-$name"; exit 0 }
if ($joined.StartsWith('role assignment list')) {
    $scope = Get-Argument '--scope'
    $assignee = Get-Argument '--assignee'
    $identity = if ($assignee.StartsWith('principal-')) { $assignee.Substring('principal-'.Length) } else { $assignee }
    $secretName = ($scope.TrimEnd('/').Split('/'))[-1]
    if ($null -ne $state.keyVault -and @($state.keyVault.missingGrants) -contains "$identity/$secretName") { '[]'; exit 0 }
    @(@{ roleDefinitionName = 'Key Vault Secrets User'; scope = $scope }) | ConvertTo-Json -Compress -AsArray
    exit 0
}
if ($joined.Contains('bicep build')) { Get-Content -Raw -LiteralPath $env:PEGASUS_TEST_AZ_COMPILED_TEMPLATE_PATH; exit 0 }
if ($joined.StartsWith('rest ')) {
    $url = Get-Argument '--url'
    if ($url.StartsWith('https://cemattypc-1.tail432b53.ts.net/')) {
        # The test instance answers its version from its own state.
        if ($url.EndsWith('/diagnostics/version')) { @{ sourceSha = $state.instance.sourceSha; version = '0.0.0-dev' } | ConvertTo-Json -Compress; exit 0 }
        [Console]::Error.WriteLine('Not found'); exit 1
    }
    if ($url -match '/sites/([^/]+)/config/configreferences/appsettings') {
        if ($null -ne $state.keyVault -and $state.keyVault.emitWarning) {
            [Console]::Error.WriteLine('WARNING: az rest preview API notice')
        }
        $targetApp = $Matches[1]
        $refs = @(if ($null -eq $state.keyVault) { @() }
            elseif ($targetApp -eq $web) { $state.keyVault.webRefs }
            elseif ($targetApp -eq $worker) { $state.keyVault.workerRefs }
            elseif ($targetApp -eq $classifier) { $state.keyVault.classifierRefs }
            else { @() })
        @{ value = @($refs) } | ConvertTo-Json -Depth 6 -Compress; exit 0
    }
    if ($url -match '/providers/Microsoft\.KeyVault/vaults/[^/]+/secrets/([^/?]+)') {
        if ($null -ne $state.keyVault -and $state.keyVault.emitWarning) {
            [Console]::Error.WriteLine('WARNING: az rest secret notice')
        }
        $secretName = $Matches[1]
        if ($null -ne $state.keyVault -and @($state.keyVault.missingSecrets) -contains $secretName) {
            [Console]::Error.WriteLine("SecretNotFound: $secretName"); exit 1
        }
        $enabled = -not ($null -ne $state.keyVault -and @($state.keyVault.disabledSecrets) -contains $secretName)
        @{ name = $secretName; properties = @{ attributes = @{ enabled = $enabled } } } | ConvertTo-Json -Depth 4 -Compress; exit 0
    }
    if ($url.EndsWith('/health/live') -or $url.EndsWith('/health/ready')) {
        if ($state.web.serving) { exit 0 }
        [Console]::Error.WriteLine('Forbidden'); exit 1
    }
    if ($url.EndsWith('/diagnostics/version')) {
        # The bytes report the release version once the candidate serves.
        $reported = if ($state.web.sourceSha -eq $state.newSha) { $state.web.releaseVersion } else { $state.web.version }
        if ($state.web.serving) { @{ sourceSha = $state.web.sourceSha; version = $reported } | ConvertTo-Json -Compress; exit 0 }
        [Console]::Error.WriteLine('Forbidden'); exit 1
    }
    '{"value":[]}'; exit 0
}
# The restore point the migration records before SQL.
if ($joined.StartsWith('sql db show')) { '2026-11-01T00:00:00+00:00'; exit 0 }
if ($joined.StartsWith('webapp show')) {
    $siteHost = "$web.azurewebsites.net"
    @{ state = $state.web.state; stack = 'DOTNETCORE|10.0'; host = $siteHost; defaultHostName = $siteHost; hostNames = @($siteHost); enabledHostNames = @($siteHost); httpsOnly = $true } | ConvertTo-Json -Compress
    exit 0
}
if ($joined.StartsWith('webapp stop')) {
    $state.web.state = 'Stopped'
    if (-not $state.web.stickyServing) { $state.web.serving = $false }
    Save-State; exit 0
}
if ($joined.StartsWith('webapp start')) {
    $state.web.state = 'Running'; $state.web.serving = $true; $state.web.sourceSha = $state.web.deployedSha
    Save-State; exit 0
}
if ($joined.StartsWith('webapp deploy')) {
    $state.web.deployedSha = $state.newSha
    if ((Get-Argument '--restart') -eq 'true') { $state.web.state = 'Running'; $state.web.serving = $true; $state.web.sourceSha = $state.newSha }
    Save-State; '{"id":"web-deployment-1"}'; exit 0
}
# WEBSITE_RUN_FROM_PACKAGE answers 0 so the full smoke stops here, before its
# SQL and HTTP reads, which no fake can answer.
if ($joined.StartsWith('webapp config appsettings list')) { '0'; exit 0 }
if ($joined.StartsWith('functionapp list')) { if ($state.classifier.present) { $classifier }; exit 0 }
if ($joined.StartsWith('resource show')) { if ($name -eq $classifier) { $state.classifier.state } else { $state.worker.state }; exit 0 }
if ($joined.StartsWith('functionapp stop')) { if ($name -eq $classifier) { $state.classifier.state = 'Stopped' } else { $state.worker.state = 'Stopped' }; Save-State; exit 0 }
if ($joined.StartsWith('functionapp start')) { if ($name -eq $classifier) { $state.classifier.state = 'Running' } else { $state.worker.state = 'Running' }; Save-State; exit 0 }
if ($joined.StartsWith('functionapp config appsettings set')) {
    $state.worker.disabled = $Arguments[[Array]::IndexOf($Arguments, '--settings') + 1].Split('=')[1]
    Save-State; exit 0
}
if ($joined.StartsWith('functionapp config appsettings list')) {
    if ($joined.Contains('PendingWorkRecoverySchedule')) { '0 * * * * *'; exit 0 }
    if ($joined.Contains("contains(name,'Schedule')")) { "PendingWorkRecoverySchedule`t0 * * * * *"; exit 0 }
    $settings = @($env:PEGASUS_TEST_AZ_SETTING_NAMES.Split(',') | ForEach-Object { @{ name = $_; value = $state.worker.disabled } })
    ConvertTo-Json $settings -Compress; exit 0
}
if ($joined.StartsWith('functionapp deployment source config-zip')) {
    # As the CLI does for a Flex Consumption app: the id is a stderr warning
    # and stdout is the status poll's dictionary without one (#1932). The
    # error stream, not [Console]::Error, so the caller's 2>&1 sees it as it
    # sees a native command's stderr.
    Write-Error -Message "WARNING: Deployment endpoint responded with status code 202 for deployment id `"$name-deployment-1`"" -ErrorAction Continue
    '{"status":4}'; exit 0
}
[Console]::Error.WriteLine("fake az: unhandled call: $joined"); exit 2
'@
    Set-Content -LiteralPath (Join-Path $Directory 'azd.ps1') -Encoding ascii -Value @'
# No [Parameter()]: it would add the common parameters and make azd's -e ambiguous.
$Arguments = [string[]]$args
$joined = $Arguments -join ' '
Add-Content -LiteralPath $env:PEGASUS_TEST_AZ_ARGUMENTS_PATH -Value "azd $joined"
if ($joined.StartsWith('env get-values')) { Get-Content -LiteralPath $env:PEGASUS_TEST_AZD_VALUES_PATH; exit 0 }
if ($joined.StartsWith('env set')) {
    $lines = @(Get-Content -LiteralPath $env:PEGASUS_TEST_AZD_VALUES_PATH | Where-Object { -not $_.StartsWith("$($Arguments[2])=") })
    $lines += "$($Arguments[2])=$($Arguments[3])"
    Set-Content -LiteralPath $env:PEGASUS_TEST_AZD_VALUES_PATH -Value $lines -Encoding ascii
    exit 0
}
if ($joined.StartsWith('provision')) {
    # azd compares the template with its stored state and skips a provision
    # that shows no change; the census written outside Bicep is invisible to
    # it, so only --no-state renders the census here (#1857).
    if ($Arguments -notcontains '--no-state') { "  (-) Skipped: Didn't find new changes."; 'SUCCESS: There are no changes to provision for your application.'; exit 0 }
    # Provision renders the Worker Disabled census from PEGASUS_WORKER_ACTIVATION.
    $activation = @(Get-Content -LiteralPath $env:PEGASUS_TEST_AZD_VALUES_PATH | Where-Object { $_.StartsWith('PEGASUS_WORKER_ACTIVATION=') })
    $state = Get-Content -Raw -LiteralPath $env:PEGASUS_TEST_RELEASE_STATE_PATH | ConvertFrom-Json
    $state.worker.disabled = if ($activation.Count -eq 1 -and $activation[0].EndsWith('=approved-live-worker')) { 'false' } else { 'true' }
    $state | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $env:PEGASUS_TEST_RELEASE_STATE_PATH -Encoding ascii
    'provisioned'; exit 0
}
[Console]::Error.WriteLine("fake azd: unhandled call: $joined"); exit 2
'@
    Set-Content -LiteralPath (Join-Path $Directory 'gh.ps1') -Encoding ascii -Value @'
param([Parameter(ValueFromRemainingArguments)][string[]] $Arguments)
Add-Content -LiteralPath $env:PEGASUS_TEST_AZ_ARGUMENTS_PATH -Value "gh $($Arguments -join ' ')"
$state = Get-Content -Raw -LiteralPath $env:PEGASUS_TEST_RELEASE_STATE_PATH | ConvertFrom-Json
# The push-to-dev run with the estate's conclusion, the rulesets the
# estate names, one green pull request closing issue 7 when the estate
# says so, whose labels the estate holds.
if ($Arguments[0] -eq 'run') { "[{`"status`":`"completed`",`"conclusion`":`"$($state.devRunConclusion)`",`"url`":`"https://example.test/runs/1`"}]"; exit 0 }
# GitHub's answer for one commit: the pull request merged as that
# commit, beside an open one that merely contains it and is not counted.
if ($Arguments[0] -eq 'api' -and $Arguments[1] -match '/commits/([0-9a-f]{40})/pulls$') {
    $commit = $Matches[1]
    $pulls = @(@{ number = 9; merged_at = $null; merge_commit_sha = 'f' * 40 })
    if ($state.pullMergeSha -and $commit -ceq [string]$state.pullMergeSha) { $pulls += @{ number = 1; merged_at = '2026-11-25T09:00:00Z'; merge_commit_sha = $commit } }
    $pulls | ConvertTo-Json -Compress -AsArray -Depth 3
    exit 0
}
if ($Arguments[0] -eq 'api') {
    @(@($state.rulesets) | ForEach-Object { @{ name = $_; target = $(if ($_ -like '*tags*') { 'tag' } else { 'branch' }); enforcement = 'active' } }) | ConvertTo-Json -Compress -AsArray -Depth 3
    exit 0
}
if ($Arguments[0] -eq 'issue') { @{ labels = @(@($state.issueLabels) | ForEach-Object { @{ name = $_ } }) } | ConvertTo-Json -Compress -Depth 4; exit 0 }
# A pull request into dev carries no linked closing reference (GitHub links
# them on the default branch alone); its body says what it closes.
$body = if ($state.pullClosesIssue) { 'Summary. Closes #7' } else { 'Summary.' }
$checks = if ($state.pullChecksJson) { $state.pullChecksJson } elseif ($state.pullHasChecks) { '[{"name":"unit","conclusion":"SUCCESS"}]' } else { '[]' }
"{`"number`":1,`"title`":`"fixture`",`"state`":`"MERGED`",`"body`":`"$body`",`"statusCheckRollup`":$checks,`"closingIssuesReferences`":[]}"
exit 0
'@
}

function New-FixtureRepository {
    <#
        A small repository standing in for the checkout: the release scripts,
        the infrastructure the plan check reads, the migrations folder, and a
        placeholder and the real Program.cs for src/Pegasus.Web. main is the first commit; dev adds one
        documentation file. A bare clone is origin.
    #>
    param([Parameter(Mandatory)][string] $Directory)
    $seed = Join-Path $Directory 'seed'
    New-Item -ItemType Directory -Path $seed | Out-Null
    foreach ($relative in 'infra', 'src/Pegasus.Infrastructure/Persistence/Migrations') {
        $target = Join-Path $seed $relative
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $target) | Out-Null
        Copy-Item -Recurse -LiteralPath (Join-Path $repositoryRoot $relative) -Destination $target
    }
    # The scripts themselves, not the folders beside them (a local build may
    # have left output under the reference-data loader).
    New-Item -ItemType Directory -Force -Path (Join-Path $seed 'scripts') | Out-Null
    Copy-Item -Path (Join-Path $repositoryRoot 'scripts/*.ps1') -Destination (Join-Path $seed 'scripts')
    # The full smoke's SQL and HTTP reads have no fake, so the fixture's copy of
    # the smoke script answers the full smoke from the case (pass) and hands
    # everything else, the Worker-only and classifier reads included, to the
    # real script; the post-smoke promotion is then exercised end to end.
    Set-Content -LiteralPath (Join-Path $seed 'scripts/Invoke-ProductionSmoke.ps1') -Encoding ascii -Value @'
param([Parameter(ValueFromRemainingArguments)][string[]] $Arguments)
if ($env:PEGASUS_TEST_FULL_SMOKE -eq 'pass' -and $Arguments -contains '-BaseUri') { Write-Host 'fixture: full smoke passed'; exit 0 }
# -File binds -WorkerOnly and the named values as the real script's parameters;
# splatting a string array would pass them positionally.
& pwsh -NoLogo -NoProfile -File $env:PEGASUS_TEST_REAL_SMOKE_PATH @Arguments
exit $LASTEXITCODE
'@
    Copy-Item -LiteralPath (Join-Path $repositoryRoot 'azure.yaml') -Destination (Join-Path $seed 'azure.yaml')
    New-Item -ItemType Directory -Force -Path (Join-Path $seed 'src/Pegasus.Web') | Out-Null
    Set-Content -LiteralPath (Join-Path $seed 'src/Pegasus.Web/placeholder.txt') -Value 'fixture' -Encoding ascii
    # The Web host's own Production required keys, which the normal route
    # reads at the live SHA beside the template.
    Copy-Item -LiteralPath (Join-Path $repositoryRoot 'src/Pegasus.Web/Program.cs') -Destination (Join-Path $seed 'src/Pegasus.Web/Program.cs')
    Set-Content -LiteralPath (Join-Path $seed '.gitignore') -Value @('artifacts/', '.azure/') -Encoding ascii
    $git = @('-c', 'user.name=fixture', '-c', 'user.email=fixture@example.test', '-c', 'commit.gpgsign=false')
    & git -C $seed init --quiet -b main
    & git -C $seed @git add -A
    & git -C $seed @git commit --quiet -m 'main'
    $mainSha = (& git -C $seed rev-parse HEAD).Trim()
    & git -C $seed checkout --quiet -b dev
    New-Item -ItemType Directory -Force -Path (Join-Path $seed 'docs') | Out-Null
    Set-Content -LiteralPath (Join-Path $seed 'docs/fixture.md') -Value 'documentation only' -Encoding ascii
    & git -C $seed @git add -A
    & git -C $seed @git commit --quiet -m 'docs: fixture'
    $devSha = (& git -C $seed rev-parse HEAD).Trim()
    $bare = Join-Path $Directory 'origin.git'
    & git clone --quiet --bare $seed $bare
    $work = Join-Path $Directory 'work'
    & git clone --quiet $bare $work
    & git -C $work checkout --quiet dev
    if ($LASTEXITCODE -ne 0) { throw 'Unable to build the fixture repository.' }
    # The release script tags in this checkout as the operator's identity does;
    # the fixture's identity stands in for it.
    & git -C $work config user.name 'fixture'
    & git -C $work config user.email 'fixture@example.test'
    & git -C $work config commit.gpgsign false
    & git -C $work config tag.gpgsign false
    # The ignored azd environment the script hashes and copies.
    $environmentDirectory = Join-Path $work '.azure/pegasus-prod'
    New-Item -ItemType Directory -Force -Path $environmentDirectory | Out-Null
    Set-Content -LiteralPath (Join-Path $environmentDirectory '.env') -Value 'AZURE_ENV_NAME="pegasus-prod"' -Encoding ascii
    return [pscustomobject]@{ Work = $work; Bare = $bare; MainSha = $mainSha; DevSha = $devSha; Git = $git }
}

function New-FixtureArtifacts {
    # Artifacts that pass Test-PegasusArtifactManifest: the required root
    # entries, a bundle named for this workstation, and a schema-3 manifest
    # whose sizes and hashes match. Returns the manifest SHA-256.
    param([Parameter(Mandatory)][string] $Worktree, [Parameter(Mandatory)][string] $Sha)
    $releaseDirectory = Join-Path $Worktree "artifacts/releases/$releaseVersion"
    New-Item -ItemType Directory -Force -Path $releaseDirectory | Out-Null
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    function New-FixtureZip {
        param([Parameter(Mandatory)][string] $Path, [Parameter(Mandatory)][string[]] $Entries)
        $stream = [IO.File]::Create($Path)
        $archive = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Create)
        foreach ($entry in $Entries) {
            $writer = [IO.StreamWriter]::new($archive.CreateEntry($entry).Open())
            $writer.Write('fixture')
            $writer.Dispose()
        }
        $archive.Dispose()
        $stream.Dispose()
    }
    New-FixtureZip -Path (Join-Path $releaseDirectory 'web.zip') -Entries @('Pegasus.Web.dll', 'Pegasus.Web.runtimeconfig.json')
    New-FixtureZip -Path (Join-Path $releaseDirectory 'worker.zip') -Entries @('.azurefunctions/functions.metadata')
    New-FixtureZip -Path (Join-Path $releaseDirectory 'classifier.zip') -Entries @('host.json', 'package.json', (Get-PegasusClassifierNativeEntry))
    $bundle = Get-PegasusMigrationBundle
    $bundlePath = Join-Path $releaseDirectory $bundle.Name
    Set-Content -LiteralPath $bundlePath -Value 'fixture bundle: not executable by design' -Encoding ascii
    if ($bundle.IsLinux) { [IO.File]::SetUnixFileMode($bundlePath, [IO.UnixFileMode]::UserRead -bor [IO.UnixFileMode]::UserWrite -bor [IO.UnixFileMode]::UserExecute) }
    $artifacts = @('web.zip', 'worker.zip', 'classifier.zip', $bundle.Name) | ForEach-Object {
        $file = Get-Item -LiteralPath (Join-Path $releaseDirectory $_)
        [ordered]@{ name = $_; sizeBytes = $file.Length; sha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash }
    }
    $manifest = [ordered]@{
        schemaVersion = 3
        releaseVersion = $releaseVersion
        sourceRevision = $Sha
        sourceStatus = 'clean'
        createdAtUtc = [DateTimeOffset]::UtcNow.ToString('O')
        tools = [ordered]@{ dotnetSdk = 'fixture'; node = 'fixture'; npm = 'fixture'; azureCli = 'fixture'; azureDeveloperCli = 'fixture' }
        migrationIdentity = (Get-PegasusMigrationIdentity -MigrationsDirectory (Join-Path $Worktree 'src/Pegasus.Infrastructure/Persistence/Migrations'))
        webPackage = [ordered]@{ name = 'web.zip'; runtimeIdentifier = 'linux-x64'; selfContained = $false; readyToRun = $true; hostStack = 'DOTNETCORE|10.0' }
        migrationRuntimeIdentifier = $bundle.RuntimeIdentifier
        migrationBundleName = $bundle.Name
        artifacts = @($artifacts)
    }
    $manifestPath = Join-Path $releaseDirectory 'release-manifest.json'
    $manifest | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $manifestPath -Encoding utf8NoBOM
    return [pscustomobject]@{
        ManifestSha256 = (Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256).Hash
        MigrationIdentity = $manifest.migrationIdentity
    }
}

function Invoke-ReleaseCase {
    param(
        [Parameter(Mandatory)][string] $WorkRoot,
        [Parameter(Mandatory)][string[]] $Arguments,
        [Parameter(Mandatory)][System.Collections.IDictionary] $Estate,
        [string] $MigrationHead = '',
        # 'pass' makes the fixture's full smoke pass; otherwise the real smoke
        # runs and stops at its run-from-package read.
        [string] $FullSmoke = '',
        # The azd environment without one key, or with another classifier
        # activation than approved (#1931).
        [string] $EnvironmentWithout = '',
        [string] $ClassifierActivation = ''
    )
    $script:caseIndex++
    $caseRoot = Join-Path $root ("case-{0:D3}" -f $script:caseIndex)
    New-Item -ItemType Directory -Path $caseRoot | Out-Null
    Write-FakeReleaseCli -Directory $caseRoot
    $argumentsPath = Join-Path $caseRoot 'cli-arguments.txt'
    $statePath = Join-Path $caseRoot 'estate.json'
    Set-Content -LiteralPath $statePath -Value (ConvertTo-Json -InputObject $Estate -Depth 8) -Encoding ascii
    $environmentPath = Join-Path $caseRoot 'environment.txt'
    $environment = New-ReleaseEnvironment
    if ($EnvironmentWithout) { $environment.Remove($EnvironmentWithout) }
    if ($ClassifierActivation) { $environment['PEGASUS_CLASSIFIER_ACTIVATION'] = $ClassifierActivation }
    Set-Content -LiteralPath $environmentPath -Value @($environment.Keys | ForEach-Object { "$_=$($environment[$_])" }) -Encoding ascii
    $templatePath = Join-Path $caseRoot 'compiled-template.json'
    Set-Content -LiteralPath $templatePath -Value (New-CompiledWorkerTemplate) -Encoding ascii

    $savedPath = $env:PATH
    $env:PATH = $caseRoot + [IO.Path]::PathSeparator + $savedPath
    $env:PEGASUS_TEST_AZ_ARGUMENTS_PATH = $argumentsPath
    $env:PEGASUS_TEST_RELEASE_STATE_PATH = $statePath
    $env:PEGASUS_TEST_AZD_VALUES_PATH = $environmentPath
    $env:PEGASUS_TEST_AZ_COMPILED_TEMPLATE_PATH = $templatePath
    $env:PEGASUS_TEST_AZ_SETTING_NAMES = ($expectedSettingNames -join ',')
    $env:PEGASUS_TEST_MIGRATION_HEAD = $MigrationHead
    $env:PEGASUS_TEST_REAL_SMOKE_PATH = $productionSmoke
    $env:PEGASUS_TEST_FULL_SMOKE = $FullSmoke
    try {
        $output = @(& pwsh -NoLogo -NoProfile -File $releaseScript @Arguments -RepositoryRoot $WorkRoot -PollSeconds 0 2>&1 | ForEach-Object { "$_" })
        $exitCode = $LASTEXITCODE
    }
    finally {
        $env:PATH = $savedPath
        foreach ($name in 'PEGASUS_TEST_AZ_ARGUMENTS_PATH', 'PEGASUS_TEST_RELEASE_STATE_PATH', 'PEGASUS_TEST_AZD_VALUES_PATH',
            'PEGASUS_TEST_AZ_COMPILED_TEMPLATE_PATH', 'PEGASUS_TEST_AZ_SETTING_NAMES', 'PEGASUS_TEST_MIGRATION_HEAD',
            'PEGASUS_TEST_REAL_SMOKE_PATH', 'PEGASUS_TEST_FULL_SMOKE') {
            Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue
        }
    }
    $calls = @()
    if (Test-Path -LiteralPath $argumentsPath) { $calls = @(Get-Content -LiteralPath $argumentsPath) }
    return [pscustomobject]@{
        ExitCode = $exitCode
        Output = ConvertTo-SingleLine ($output -join "`n")
        Calls = $calls
        # The estate as the run left it.
        Estate = (Get-Content -Raw -LiteralPath $statePath | ConvertFrom-Json)
        Diagnostic = "$($output -join "`n")`nRecorded calls:`n$($calls -join "`n")"
    }
}

function Get-CallIndex {
    # The first recorded call matching the wildcard pattern, or -1.
    param([Parameter(Mandatory)][AllowEmptyCollection()][string[]] $Calls, [Parameter(Mandatory)][string] $Pattern)
    for ($index = 0; $index -lt $Calls.Count; $index++) {
        if ($Calls[$index] -like $Pattern) { return $index }
    }
    return -1
}

function Get-LastCallIndex {
    param([Parameter(Mandatory)][AllowEmptyCollection()][string[]] $Calls, [Parameter(Mandatory)][string] $Pattern)
    for ($index = $Calls.Count - 1; $index -ge 0; $index--) {
        if ($Calls[$index] -like $Pattern) { return $index }
    }
    return -1
}

function Get-CallCount {
    param([Parameter(Mandatory)][AllowEmptyCollection()][string[]] $Calls, [Parameter(Mandatory)][string] $Pattern)
    return @($Calls | Where-Object { $_ -like $Pattern }).Count
}

function Assert-NoCall {
    param([Parameter(Mandatory)][object] $Result, [Parameter(Mandatory)][string] $Case, [Parameter(Mandatory)][string[]] $Patterns)
    foreach ($pattern in $Patterns) {
        Assert-True ((Get-CallIndex $Result.Calls $pattern) -lt 0) $Case "issued '$pattern'." $Result.Diagnostic
    }
}

function Assert-Order {
    # Each pattern is matched after the previous one's match: a read the run
    # also makes earlier (the version read of the resume check) is not the
    # one the order is about.
    param([Parameter(Mandatory)][object] $Result, [Parameter(Mandatory)][string] $Case, [Parameter(Mandatory)][string[]] $Patterns)
    $previous = -1
    foreach ($pattern in $Patterns) {
        Assert-True ((Get-CallIndex $Result.Calls $pattern) -ge 0) $Case "never issued '$pattern'." $Result.Diagnostic
        $index = -1
        for ($candidate = $previous + 1; $candidate -lt $Result.Calls.Count; $candidate++) {
            if ($Result.Calls[$candidate] -like $pattern) { $index = $candidate; break }
        }
        Assert-True ($index -gt $previous) $Case "issued '$pattern' out of order." $Result.Diagnostic
        $previous = $index
    }
}

$script:caseIndex = 0

function Invoke-Isolated {
    <#
        Runs a script in a child pwsh with the fake CLI first on PATH. Returns
        the exit code, the combined output on one line, and the recorded
        Azure CLI arguments.
    #>
    param(
        [Parameter(Mandatory)][string] $Script,
        [Parameter(Mandatory)][string[]] $Arguments,
        [Parameter(Mandatory)][object[]] $Settings,
        [System.Collections.IDictionary] $AzdEnvironment,
        [string] $ClassifierState,
        [string] $KeyVaultRefsJson = '',
        [string] $KeyVaultResolvedJson = '',
        [int] $ResolveOnAttempt = 0,
        [string] $KeyVaultWarning = ''
    )

    $script:caseIndex++
    $caseRoot = Join-Path $root ("case-{0:D3}" -f $script:caseIndex)
    New-Item -ItemType Directory -Path $caseRoot | Out-Null
    Write-FakeCli -Directory $caseRoot

    $argumentsPath = Join-Path $caseRoot 'azure-arguments.txt'
    $settingsPath = Join-Path $caseRoot 'worker-settings.json'
    Set-Content -LiteralPath $settingsPath -Value (ConvertTo-Json @($Settings) -Compress -Depth 3) -Encoding ascii
    $environmentPath = Join-Path $caseRoot 'environment.txt'
    $lines = @()
    if ($null -ne $AzdEnvironment) {
        $lines = @($AzdEnvironment.Keys | ForEach-Object { "$_=$($AzdEnvironment[$_])" })
    }
    Set-Content -LiteralPath $environmentPath -Value $lines -Encoding ascii
    $templatePath = Join-Path $caseRoot 'compiled-template.json'
    Set-Content -LiteralPath $templatePath -Value (New-CompiledWorkerTemplate) -Encoding ascii

    $savedPath = $env:PATH
    $env:PATH = $caseRoot + [IO.Path]::PathSeparator + $savedPath
    $env:PEGASUS_TEST_AZ_ARGUMENTS_PATH = $argumentsPath
    $env:PEGASUS_TEST_AZ_SETTINGS_PATH = $settingsPath
    $env:PEGASUS_TEST_AZD_VALUES_PATH = $environmentPath
    $env:PEGASUS_TEST_AZ_COMPILED_TEMPLATE_PATH = $templatePath
    $env:PEGASUS_TEST_AZ_CLASSIFIER_STATE = $ClassifierState
    $env:PEGASUS_TEST_AZ_KV_REFS_JSON = $KeyVaultRefsJson
    $env:PEGASUS_TEST_AZ_KV_RESOLVED_JSON = $KeyVaultResolvedJson
    $env:PEGASUS_TEST_AZ_KV_RESOLVE_ON_ATTEMPT = if ($ResolveOnAttempt -gt 0) { "$ResolveOnAttempt" } else { '' }
    $env:PEGASUS_TEST_AZ_KV_COUNTER_PATH = Join-Path $caseRoot 'kv-attempts.txt'
    $env:PEGASUS_TEST_AZ_KV_WARNING = $KeyVaultWarning
    try {
        $output = @(& pwsh -NoLogo -NoProfile -File $Script @Arguments 2>&1 | ForEach-Object { "$_" })
        $exitCode = $LASTEXITCODE
    }
    finally {
        $env:PATH = $savedPath
        foreach ($name in 'PEGASUS_TEST_AZ_ARGUMENTS_PATH', 'PEGASUS_TEST_AZ_SETTINGS_PATH', 'PEGASUS_TEST_AZD_VALUES_PATH',
            'PEGASUS_TEST_AZ_COMPILED_TEMPLATE_PATH', 'PEGASUS_TEST_AZ_CLASSIFIER_STATE', 'PEGASUS_TEST_AZ_KV_REFS_JSON',
            'PEGASUS_TEST_AZ_KV_RESOLVED_JSON', 'PEGASUS_TEST_AZ_KV_RESOLVE_ON_ATTEMPT', 'PEGASUS_TEST_AZ_KV_COUNTER_PATH',
            'PEGASUS_TEST_AZ_KV_WARNING') {
            Remove-Item -LiteralPath "Env:$name" -ErrorAction SilentlyContinue
        }
    }

    $azureArguments = if (Test-Path -LiteralPath $argumentsPath) { Get-Content -Raw -LiteralPath $argumentsPath } else { '' }
    return [pscustomobject]@{
        ExitCode = $exitCode
        Output = ConvertTo-SingleLine ($output -join "`n")
        AzureArguments = $azureArguments
        Diagnostic = "$($output -join "`n")`nRecorded az calls:`n$azureArguments"
    }
}

function Invoke-WorkerSmoke {
    param(
        [Parameter(Mandatory)][object[]] $Settings,
        [Parameter(Mandatory)][string] $ExpectedActivation,
        [string] $SubscriptionId = $approvedSubscription,
        [string] $ExpectedClassifierState,
        [string] $ClassifierState,
        [string] $KeyVaultRefsJson = '',
        [string] $KeyVaultResolvedJson = '',
        [int] $ResolveOnAttempt = 0,
        [string] $KeyVaultWarning = ''
    )

    $arguments = @(
        '-WorkerOnly',
        '-SubscriptionId', $SubscriptionId,
        '-ResourceGroupName', 'rg-pegasus-prod',
        '-ExpectedWorkerActivation', $ExpectedActivation,
        '-KeyVaultPollSeconds', '0')
    if ($ExpectedClassifierState) {
        $arguments += '-ExpectedClassifierState', $ExpectedClassifierState
    }
    return Invoke-Isolated -Script $productionSmoke -Settings $Settings -Arguments $arguments -ClassifierState $ClassifierState `
        -KeyVaultRefsJson $KeyVaultRefsJson -KeyVaultResolvedJson $KeyVaultResolvedJson -ResolveOnAttempt $ResolveOnAttempt `
        -KeyVaultWarning $KeyVaultWarning
}

function Invoke-PreProvision {
    param(
        [Parameter(Mandatory)][System.Collections.IDictionary] $Environment
    )

    return Invoke-Isolated -Script $deploymentPlan -Settings (New-ExactSettings 'true') `
        -AzdEnvironment $Environment -Arguments @(
            '-Mode', 'PreProvision',
            '-Environment', 'test',
            '-WorkerActivation', 'disabled',
            '-ExpectedLiveWorkerActivation', 'disabled')
}

function Assert-CensusRejected {
    param(
        [Parameter(Mandatory)][string] $Case,
        [Parameter(Mandatory)][object[]] $Settings,
        [Parameter(Mandatory)][string] $ProtectedSettingName
    )

    $result = Invoke-WorkerSmoke -Settings $Settings -ExpectedActivation 'disabled'
    Assert-True ($result.ExitCode -ne 0) $Case 'should fail.' $result.Diagnostic
    Assert-True ($result.Output.Contains('census differs from the exact five-function release contract')) $Case 'did not report the census.' $result.Diagnostic
    # The rejection names no live setting: the diagnostic must not echo what
    # the production Worker carries.
    Assert-True (-not $result.Output.Contains($ProtectedSettingName)) $Case 'echoed a live setting name.' $result.Diagnostic
}

New-Item -ItemType Directory -Path $root | Out-Null
try {
    # --- Invoke-ProductionSmoke.ps1 -WorkerOnly -----------------------------

    $result = Invoke-WorkerSmoke -Settings (New-ExactSettings 'true') -ExpectedActivation 'disabled'
    $case = 'Exact disabled census'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Production Worker activation smoke passed (disabled).')) $case 'did not report success.' $result.Diagnostic
    foreach ($binding in "--subscription $approvedSubscription", '--name pegasus-prod-worker-252ow37gij', '--resource-group rg-pegasus-prod') {
        Assert-True ($result.AzureArguments.Contains($binding)) $case "did not bind $binding." $result.Diagnostic
    }

    $result = Invoke-WorkerSmoke -Settings (New-ExactSettings 'false') -ExpectedActivation 'approved-live-worker'
    $case = 'Exact approved census'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Production Worker activation smoke passed (approved-live-worker).')) $case 'did not report success.' $result.Diagnostic

    $result = Invoke-WorkerSmoke -Settings (New-ExactSettings 'true') -ExpectedActivation 'disabled' -SubscriptionId '00000000-0000-0000-0000-000000000000'
    $case = 'Unapproved subscription'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail.' $result.Diagnostic
    Assert-True ($result.Output.Contains('does not belong to the set')) $case 'was not refused by parameter validation.' $result.Diagnostic
    Assert-True ([string]::IsNullOrEmpty($result.AzureArguments)) $case 'reached Azure before refusing.' $result.Diagnostic

    $settings = New-ExactSettings 'true'
    $settings.Add([ordered]@{ name = 'AzureWebJobs.UnexpectedFunction.Disabled'; value = 'true' })
    Assert-CensusRejected -Case 'Extra disabled setting' -Settings $settings -ProtectedSettingName 'AzureWebJobs.UnexpectedFunction.Disabled'

    $settings = New-ExactSettings 'true'
    $settings.Add([ordered]@{ name = 'AzureWebJobs.Extra-Function.Disabled'; value = 'true' })
    Assert-CensusRejected -Case 'Malformed disabled setting' -Settings $settings -ProtectedSettingName 'AzureWebJobs.Extra-Function.Disabled'

    $settings = New-ExactSettings 'true'
    $settings.RemoveAll({ param($s) $s.name -eq 'AzureWebJobs.SentEvidencePollFunction.Disabled' }) | Out-Null
    $settings.Add([ordered]@{ name = 'AzureWebJobs.sentevidencepollfunction.Disabled'; value = 'true' })
    Assert-CensusRejected -Case 'Case-variant disabled setting' -Settings $settings -ProtectedSettingName 'AzureWebJobs.sentevidencepollfunction.Disabled'

    $settings = New-ExactSettings 'true'
    $settings.RemoveAll({ param($s) $s.name -eq 'AzureWebJobs.SentEvidencePollFunction.Disabled' }) | Out-Null
    Assert-CensusRejected -Case 'Missing disabled setting' -Settings $settings -ProtectedSettingName 'AzureWebJobs.SentEvidencePollFunction.Disabled'

    $settings = New-ExactSettings 'true'
    $settings.Add([ordered]@{ name = 'AzureWebJobs.SentEvidencePollFunction.Disabled'; value = 'true' })
    Assert-CensusRejected -Case 'Duplicate disabled setting' -Settings $settings -ProtectedSettingName 'AzureWebJobs.SentEvidencePollFunction.Disabled'

    $settings = New-ExactSettings 'true'
    ($settings | Where-Object { $_.name -eq 'AzureWebJobs.SentEvidencePollFunction.Disabled' }).value = 'false'
    $result = Invoke-WorkerSmoke -Settings $settings -ExpectedActivation 'disabled'
    $case = 'Mixed disabled values'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail.' $result.Diagnostic
    Assert-True ($result.Output.Contains("do not match the intended 'disabled' activation value")) $case 'did not report the value mismatch.' $result.Diagnostic
    Assert-True (-not $result.Output.Contains('SentEvidencePollFunction') -and -not $result.Output.Contains('false')) $case 'echoed a live setting.' $result.Diagnostic

    # #1490: the containment route reads the classifier Function App state.
    $result = Invoke-WorkerSmoke -Settings (New-ExactSettings 'true') -ExpectedActivation 'disabled' -ExpectedClassifierState 'Stopped' -ClassifierState 'Stopped'
    $case = 'Classifier Stopped as expected'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Classifier Function App state smoke passed (Stopped).')) $case 'did not report success.' $result.Diagnostic
    Assert-True ($result.AzureArguments.Contains('resource show') -and $result.AzureArguments.Contains('--name pegasus-prod-classifier-252ow37gij')) $case 'did not read the classifier state.' $result.Diagnostic

    $result = Invoke-WorkerSmoke -Settings (New-ExactSettings 'true') -ExpectedActivation 'disabled' -ExpectedClassifierState 'Stopped' -ClassifierState 'Running'
    $case = 'Classifier Running when Stopped is expected'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail.' $result.Diagnostic
    Assert-True ($result.Output.Contains("The classifier Function App state is 'Running', not Stopped.")) $case 'did not name the state.' $result.Diagnostic

    $result = Invoke-WorkerSmoke -Settings (New-ExactSettings 'false') -ExpectedActivation 'approved-live-worker' -ExpectedClassifierState 'Running' -ClassifierState 'Running'
    $case = 'Classifier Running as expected'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Classifier Function App state smoke passed (Running).')) $case 'did not report success.' $result.Diagnostic

    $unresolvedWorkerRef = @{ value = @(
        @{ name = 'Box__ClientSecret'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'box-client-secret'; details = '' } },
        @{ name = 'Dvla__ApiKey'; properties = @{ status = 'SecretNotFound'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'dvla-api-key'; details = 'Secret not found.' } }
    ) } | ConvertTo-Json -Depth 5 -Compress
    $result = Invoke-WorkerSmoke -Settings (New-ExactSettings 'false') -ExpectedActivation 'approved-live-worker' -KeyVaultRefsJson $unresolvedWorkerRef
    $case = 'Worker smoke with an unresolved Key Vault reference'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Dvla__ApiKey') -and $result.Output.Contains('dvla-api-key') -and $result.Output.Contains('SecretNotFound')) $case 'did not name the unresolved Worker secret.' $result.Diagnostic
    Assert-True (-not $result.Output.Contains('Box__ClientSecret')) $case 'blamed a resolved Worker reference.' $result.Diagnostic

    $transientWorkerRef = @{ value = @(
        @{ name = 'Box__ClientSecret'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'box-client-secret'; details = '' } },
        @{ name = 'Dvla__ApiKey'; properties = @{ status = 'Initialized'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'dvla-api-key'; details = 'Refreshing secret.' } }
    ) } | ConvertTo-Json -Depth 5 -Compress
    $resolvedWorkerRef = @{ value = @(
        @{ name = 'Box__ClientSecret'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'box-client-secret'; details = '' } },
        @{ name = 'Dvla__ApiKey'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'dvla-api-key'; details = '' } }
    ) } | ConvertTo-Json -Depth 5 -Compress
    $result = Invoke-WorkerSmoke -Settings (New-ExactSettings 'false') -ExpectedActivation 'approved-live-worker' `
        -KeyVaultRefsJson $transientWorkerRef -KeyVaultResolvedJson $resolvedWorkerRef -ResolveOnAttempt 3 -KeyVaultWarning 'WARNING: preview API notice'
    $case = 'Worker smoke retrying a transient unresolved Key Vault reference with stderr warnings'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass once the reference resolves.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Key Vault reference smoke passed (pegasus-prod-worker-252ow37gij: 2 resolved).')) $case 'did not report 2 resolved references.' $result.Diagnostic

    $workerAppSettingDuplicates = @{ value = @(
        @{ name = 'Box__ClientSecret'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'box-client-secret'; details = '' } },
        @{ name = 'APPSETTING_Box__ClientSecret'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'box-client-secret'; details = '' } },
        @{ name = 'Dvla__ApiKey'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'dvla-api-key'; details = '' } },
        @{ name = 'APPSETTING_Dvla__ApiKey'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'dvla-api-key'; details = '' } }
    ) } | ConvertTo-Json -Depth 5 -Compress
    $result = Invoke-WorkerSmoke -Settings (New-ExactSettings 'false') -ExpectedActivation 'approved-live-worker' -KeyVaultRefsJson $workerAppSettingDuplicates
    $case = 'Worker smoke deduplicating APPSETTING_ Key Vault references'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Key Vault reference smoke passed (pegasus-prod-worker-252ow37gij: 2 resolved).')) $case 'counted APPSETTING_ duplicates separately.' $result.Diagnostic

    $workerAppSettingDeniedDuplicates = @{ value = @(
        @{ name = 'Dvla__ApiKey'; properties = @{ status = 'AccessToKeyVaultDenied'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'dvla-api-key'; details = 'Denied.' } },
        @{ name = 'APPSETTING_Dvla__ApiKey'; properties = @{ status = 'AccessToKeyVaultDenied'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'dvla-api-key'; details = 'Denied.' } }
    ) } | ConvertTo-Json -Depth 5 -Compress
    $result = Invoke-WorkerSmoke -Settings (New-ExactSettings 'false') -ExpectedActivation 'approved-live-worker' -KeyVaultRefsJson $workerAppSettingDeniedDuplicates
    $case = 'Worker smoke reporting a denied APPSETTING_ duplicate once'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail.' $result.Diagnostic
    Assert-True (([regex]::Matches($result.Output, 'Dvla__ApiKey')).Count -eq 1 -and -not $result.Output.Contains('APPSETTING_')) $case 'reported APPSETTING_ prefix or duplicated the error.' $result.Diagnostic

    $workerAppSettingDeniedAlias = @{ value = @(
        @{ name = 'Dvla__ApiKey'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'dvla-api-key'; details = '' } },
        @{ name = 'APPSETTING_Dvla__ApiKey'; properties = @{ status = 'AccessToKeyVaultDenied'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'dvla-api-key'; details = 'Denied.' } }
    ) } | ConvertTo-Json -Depth 5 -Compress
    $result = Invoke-WorkerSmoke -Settings (New-ExactSettings 'false') -ExpectedActivation 'approved-live-worker' -KeyVaultRefsJson $workerAppSettingDeniedAlias
    $case = 'Worker smoke keeping the denied entry of a resolved name and its denied APPSETTING_ alias'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail: the first, resolved entry must not win.' $result.Diagnostic
    Assert-True (([regex]::Matches($result.Output, 'Dvla__ApiKey')).Count -eq 1 -and -not $result.Output.Contains('APPSETTING_')) $case 'reported APPSETTING_ prefix or duplicated the error.' $result.Diagnostic

    $result = Invoke-WorkerSmoke -Settings (New-ExactSettings 'true') -ExpectedActivation 'disabled' -ExpectedClassifierState 'Stopped'
    $case = 'Classifier absent'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Classifier Function App absent; no state to check.')) $case 'did not report the absent classifier.' $result.Diagnostic
    Assert-True (-not $result.AzureArguments.Contains('resource show')) $case 'read a state for an absent classifier.' $result.Diagnostic

    # --- Test-AzureDeploymentPlan.ps1 -Mode PreProvision ---------------------

    foreach ($key in 'BOX_HOLDING_FOLDER_ID', 'GITHUB_PROBLEM_REPORT_TOKEN_SECRET_URI',
        'GITHUB_PROBLEM_REPORT_REPOSITORY', 'EXPERIAN_BASE_URI', 'EXPERIAN_TOKEN_URI',
        'ANTHROPIC_API_KEY_SECRET_URI',
        'AUTOMATION_MCP_SIGNING_CERTIFICATE_SECRET_URIS',
        'AUTOMATION_MCP_ENCRYPTION_CERTIFICATE_SECRET_URIS') {
        foreach ($value in @($null, '', '   ')) {
            $environment = New-ValidPreProvisionEnvironment
            if ($null -eq $value) { $environment.Remove($key) } else { $environment[$key] = $value }
            $result = Invoke-PreProvision -Environment $environment
            $case = "Missing or empty $key ('$value')"
            Assert-True ($result.ExitCode -ne 0) $case 'should fail.' $result.Diagnostic
            Assert-True ($result.Output.Contains("missing $key")) $case 'did not name the missing key.' $result.Diagnostic
            Assert-True (-not $result.AzureArguments.Contains('functionapp config appsettings list')) $case 'reached the Worker smoke.' $result.Diagnostic
        }
    }

    foreach ($key in 'GITHUB_PROBLEM_REPORT_TOKEN_SECRET_URI',
        'ANTHROPIC_API_KEY_SECRET_URI') {
        foreach ($value in @(
            'http://pegasusprodkv252ow37g.vault.azure.net/secrets/a-secret/version-one',
            'https://pegasusprodkv252ow37g.vault.azure.net/secrets/a-secret',
            'https://pegasusprodkv252ow37g.vault.azure.net/secrets/a-secret/version-one?x=1',
            'https://another-vault.vault.azure.net/secrets/a-secret/version-one')) {
            $environment = New-ValidPreProvisionEnvironment
            $environment[$key] = $value
            $result = Invoke-PreProvision -Environment $environment
            $case = "Invalid $key $value"
            Assert-True ($result.ExitCode -ne 0) $case 'should fail.' $result.Diagnostic
            Assert-True ($result.Output.Contains("$key must be")) $case 'did not name the rule.' $result.Diagnostic
            Assert-True (-not $result.AzureArguments.Contains('functionapp config appsettings list')) $case 'reached the Worker smoke.' $result.Diagnostic
        }
    }

    foreach ($value in @(
        'http://pegasusprodkv252ow37g.vault.azure.net/secrets/signing/version',
        'https://operator@pegasusprodkv252ow37g.vault.azure.net/secrets/signing/version',
        'https://pegasusprodkv252ow37g.vault.azure.net:444/secrets/signing/version',
        'https://pegasusprodkv252ow37g.vault.azure.net/secrets/signing/version?query=value',
        'https://pegasusprodkv252ow37g.vault.azure.net/secrets/signing/version#fragment',
        'https://pegasusprodkv252ow37g.vault.azure.net/secrets/signing')) {
        $environment = New-ValidPreProvisionEnvironment
        $environment['AUTOMATION_MCP_SIGNING_CERTIFICATE_SECRET_URIS'] = $value
        $result = Invoke-PreProvision -Environment $environment
        $case = "Malformed certificate URI $value"
        Assert-True ($result.ExitCode -ne 0) $case 'should fail.' $result.Diagnostic
        Assert-True ($result.Output.Contains('AUTOMATION_MCP_SIGNING_CERTIFICATE_SECRET_URIS must contain')) $case 'did not name the rule.' $result.Diagnostic
        Assert-True (-not $result.AzureArguments.Contains('functionapp config appsettings list')) $case 'reached the Worker smoke.' $result.Diagnostic
    }

    $environment = New-ValidPreProvisionEnvironment
    $environment['AUTOMATION_MCP_ENCRYPTION_CERTIFICATE_SECRET_URIS'] = 'https://another-vault.vault.azure.net/secrets/encryption/version'
    $result = Invoke-PreProvision -Environment $environment
    $case = 'Cross-vault certificates'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail.' $result.Diagnostic
    Assert-True ($result.Output.Contains('same Azure Key Vault')) $case 'did not name the rule.' $result.Diagnostic
    Assert-True (-not $result.AzureArguments.Contains('functionapp config appsettings list')) $case 'reached the Worker smoke.' $result.Diagnostic

    $result = Invoke-PreProvision -Environment (New-ValidPreProvisionEnvironment)
    $case = 'Valid pre-provision environment'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Azure deployment plan validation passed (PreProvision')) $case 'did not report success.' $result.Diagnostic
    Assert-True ($result.AzureArguments.Contains('functionapp config appsettings list')) $case 'did not reach the Worker smoke.' $result.Diagnostic

    # --- Invoke-Release.ps1 ---------------------------------------------------

    $fixture = New-FixtureRepository -Directory (Join-Path $root 'release')
    $releaseSha = $fixture.DevSha
    $worktree = Join-Path (Split-Path -Parent $fixture.Work) "pegasus-worktrees/release-$($releaseSha.Substring(0, 8))"
    & git -C $fixture.Work worktree add --quiet --detach $worktree $releaseSha
    if ($LASTEXITCODE -ne 0) { throw 'Unable to add the fixture worktree.' }
    Copy-Item -Recurse -LiteralPath (Join-Path $fixture.Work '.azure') -Destination (Join-Path $worktree '.azure')
    $artifacts = New-FixtureArtifacts -Worktree $worktree -Sha $releaseSha
    $identity = $artifacts.MigrationIdentity
    $executeNormal = @('-Execute', '-Version', $releaseVersion, '-Route', 'Normal', '-ApprovedReleaseSha', $releaseSha, '-ApprovedManifestSha256', $artifacts.ManifestSha256)
    $executeDestructive = @('-Execute', '-Version', $releaseVersion, '-Route', 'Destructive', '-ApprovedReleaseSha', $releaseSha, '-ApprovedManifestSha256', $artifacts.ManifestSha256)
    $writes = @('az webapp deploy*', 'az webapp stop*', 'az webapp start*', 'az functionapp stop*', 'az functionapp start*',
        'az functionapp deployment source config-zip*', 'az functionapp config appsettings set*', 'azd provision*', 'azd env set*')

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') -Estate (New-Estate -NewSha $releaseSha -WebVersion '0.1.0-alpha.1') -MigrationHead $identity
    $case = 'Preflight only'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Route: promotion-only')) $case 'did not classify a documentation-only range as promotion only.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Live version: none (no v* tag on main); the Web App reports 0.1.0-alpha.1')) $case 'did not report the absent tag.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Version: none; a promotion-only range deploys nothing')) $case 'proposed a version for a promotion-only range.' $result.Diagnostic
    Assert-True ($result.Output.Contains("Migration head: $identity; candidate identity: $identity")) $case 'did not compare the head with the candidate identity.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Provision: needed (no retained release')) $case 'did not say provision is needed without a retained baseline.' $result.Diagnostic
    Assert-True ($result.Output.Contains("dev run for $($releaseSha): success")) $case 'did not read the push-to-dev run.' $result.Diagnostic
    Assert-True ($result.Output.Contains('ruleset dev: branch, active') -and $result.Output.Contains('ruleset main: branch, active') -and $result.Output.Contains('ruleset release tags: tag, active')) $case 'did not read the rulesets back.' $result.Diagnostic
    Assert-True (-not $result.Output.Contains('has no active ruleset')) $case 'warned about a ruleset the estate holds.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns ($writes + @('az rest*cemattypc-1*'))
    Assert-True ((& git -C $fixture.Bare rev-parse main).Trim() -eq $fixture.MainSha) $case 'moved main.' $result.Diagnostic

    # A missing ruleset is a warning in the read-only run, which still writes nothing.
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') -Estate (New-Estate -NewSha $releaseSha -WebVersion '0.1.0-alpha.1' -Rulesets @('dev')) -MigrationHead $identity
    $case = 'Preflight without a ruleset on main'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass: the preflight warns and writes nothing.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Warning: main has no active ruleset named main')) $case 'did not warn about the missing ruleset.' $result.Diagnostic
    Assert-True ($result.Output.Contains('ruleset dev: branch, active')) $case 'did not read the dev ruleset back.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes

    # main carries the first Semantic Version's tag: every
    # release after it is one step above the tag.
    & git -C $fixture.Work @($fixture.Git) tag -a -m 'Release 1.0.0' "v$liveVersion" $fixture.MainSha
    & git -C $fixture.Work push --quiet origin "refs/tags/v$liveVersion"
    if ($LASTEXITCODE -ne 0) { throw 'Unable to tag the fixture main branch.' }

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Estate (New-Estate -NewSha $releaseSha) -MigrationHead $identity `
        -Arguments @('-Execute', '-Version', $releaseVersion, '-Route', 'Normal', '-ApprovedReleaseSha', $releaseSha, '-ApprovedManifestSha256', ('0' * 64))
    $case = 'Manifest SHA-256 mismatch'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail.' $result.Diagnostic
    Assert-True ($result.Output.Contains('does not match the approved SHA-256')) $case 'did not name the mismatch.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes
    Assert-True ((& git -C $fixture.Bare rev-parse main).Trim() -eq $fixture.MainSha) $case 'promoted before refusing.' $result.Diagnostic

    # The approved version is one step above the live tag, and the one
    # the manifest was built with; both are read before any write.
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Estate (New-Estate -NewSha $releaseSha) -MigrationHead $identity `
        -Arguments @('-Execute', '-Version', '1.3.0', '-Route', 'Normal', '-ApprovedReleaseSha', $releaseSha, '-ApprovedManifestSha256', $artifacts.ManifestSha256)
    $case = 'Version not one step above the live one'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail.' $result.Diagnostic
    Assert-True ($result.Output.Contains('1.3.0 is not one step above the live v1.0.0: the next versions are 1.0.1 (PATCH), 1.1.0 (MINOR) or 2.0.0 (MAJOR)')) $case 'did not name the next versions.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes
    Assert-True ((& git -C $fixture.Bare rev-parse main).Trim() -eq $fixture.MainSha) $case 'promoted before refusing.' $result.Diagnostic

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Estate (New-Estate -NewSha $releaseSha) -MigrationHead $identity `
        -Arguments @('-Execute', '-Version', '2.0.0', '-Route', 'Normal', '-ApprovedReleaseSha', $releaseSha, '-ApprovedManifestSha256', $artifacts.ManifestSha256)
    $case = 'Version the manifest was not built for'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail.' $result.Diagnostic
    Assert-True ($result.Output.Contains('run the read-only run with -Version 2.0.0 first')) $case 'did not name the missing build.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes
    Assert-True ((& git -C $fixture.Bare rev-parse main).Trim() -eq $fixture.MainSha) $case 'promoted before refusing.' $result.Diagnostic

    # #1931: the approved run refuses an incomplete azd environment before any
    # write, as the preflight does before the approval request.
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments $executeNormal -Estate (New-Estate -NewSha $releaseSha) -MigrationHead $identity -EnvironmentWithout 'BOX_CONFIG_JSON_SECRET_URI'
    $case = 'Execute with a missing azd key'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail.' $result.Diagnostic
    Assert-True ($result.Output.Contains('azd environment is missing BOX_CONFIG_JSON_SECRET_URI')) $case 'did not name the missing key.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes
    Assert-True ((& git -C $fixture.Bare rev-parse main).Trim() -eq $fixture.MainSha) $case 'promoted before refusing.' $result.Diagnostic

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments $executeDestructive -Estate (New-Estate -NewSha $releaseSha) -MigrationHead $identity
    $case = 'Destructive route without the old Web SHA'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail.' $result.Diagnostic
    Assert-True ($result.Output.Contains('-ApprovedOldWebSourceSha')) $case 'did not name the missing parameter.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes
    Assert-True ((& git -C $fixture.Bare rev-parse main).Trim() -eq $fixture.MainSha) $case 'promoted before refusing.' $result.Diagnostic

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments ($executeDestructive + @('-ApprovedOldWebSourceSha', $oldWebSha)) `
        -Estate (New-Estate -NewSha $releaseSha -WebSourceSha ('c' * 40)) -MigrationHead $identity
    $case = 'Destructive route against a Web App at another SHA'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail.' $result.Diagnostic
    Assert-True ($result.Output.Contains('neither the approved old SHA nor the release')) $case 'did not name the SHA.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes
    Assert-True ((& git -C $fixture.Bare rev-parse main).Trim() -eq $fixture.MainSha) $case 'promoted before refusing.' $result.Diagnostic

    # The fresh destructive run: it reads the test instance, disables, stages,
    # stops in order, reads the containment back and reaches the migration
    # gate; the fixture bundle cannot run, so it stops there with nothing
    # deployed or started, and main has not moved: it moves after the smoke.
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments ($executeDestructive + @('-ApprovedOldWebSourceSha', $oldWebSha)) `
        -Estate (New-Estate -NewSha $releaseSha) -MigrationHead 'old'
    $case = 'Destructive route, fresh run'
    Assert-True ($result.ExitCode -ne 0) $case 'should stop at the fixture bundle.' $result.Diagnostic
    Assert-True ((& git -C $fixture.Bare rev-parse main).Trim() -eq $fixture.MainSha) $case 'promoted main before the smoke.' $result.Diagnostic
    Assert-Order -Result $result -Case $case -Patterns @(
        'az rest*cemattypc-1.tail432b53.ts.net/diagnostics/version*',
        'az functionapp config appsettings set*=true*',
        'az functionapp config appsettings list*AzureWebJobs*',
        'az functionapp deployment source config-zip*--name pegasus-prod-worker-252ow37gij*',
        'az functionapp stop*--name pegasus-prod-classifier-252ow37gij*',
        'az functionapp stop*--name pegasus-prod-worker-252ow37gij*',
        'az webapp stop*',
        'az rest*/health/live*',
        'azd env get-values*')
    Assert-True ((Get-CallCount $result.Calls 'az functionapp deployment source config-zip*') -eq 1) $case 'staged the Worker package more than once.' $result.Diagnostic
    # The environment is also read before any write (#1931); the migration gate's read is the last.
    Assert-True ((Get-LastCallIndex $result.Calls 'azd env get-values*') -gt (Get-CallIndex $result.Calls 'az rest*/health/live*')) $case 'reached the migration gate before the containment read-back.' $result.Diagnostic
    # The restore point is read after containment and before the bundle, and the record names it.
    Assert-True ((Get-CallIndex $result.Calls 'az sql db show*') -gt (Get-CallIndex $result.Calls 'az rest*/health/live*')) $case 'did not read the restore point after the containment read-back.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Restore point recorded:') -and $result.Output.Contains('earliestRestoreDate 2026-11-01T00:00:00+00:00')) $case 'did not record the restore point before SQL.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns @('az webapp deploy*', 'az webapp start*', 'az functionapp start*', 'azd provision*')
    $probe = @($result.Calls | Where-Object { $_ -like 'az rest*/health/live*' })[0]
    Assert-True ($probe.Contains("--url $($releaseWebOrigin)health/live")) $case 'probed something other than the origin plus health/live.' $result.Diagnostic

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments ($executeDestructive + @('-ApprovedOldWebSourceSha', $oldWebSha)) `
        -Estate (New-Estate -NewSha $releaseSha -StickyServing $true) -MigrationHead 'old'
    $case = 'Destructive route, old Web still serving after stop'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail.' $result.Diagnostic
    Assert-True ($result.Output.Contains('did not read back Stopped and unserved')) $case 'did not name the containment failure.' $result.Diagnostic
    # The environment is read before any write (#1931); nothing is set or provisioned after the containment failure.
    Assert-NoCall -Result $result -Case $case -Patterns @('azd env set*', 'azd provision*', 'az webapp deploy*', 'az webapp start*', 'az functionapp start*')

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments ($executeDestructive + @('-ApprovedOldWebSourceSha', $oldWebSha)) `
        -Estate (New-Estate -NewSha $releaseSha -WebState 'Stopped' -WebServing $false -WorkerState 'Stopped' -WorkerDisabled 'true' -ClassifierState 'Stopped') -MigrationHead 'old'
    $case = 'Destructive route resumed before SQL'
    Assert-True ($result.ExitCode -ne 0) $case 'should stop at the fixture bundle.' $result.Diagnostic
    Assert-True ($result.Output.Contains("continuing from 'migrate'")) $case 'did not resume at the migration.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns @('az webapp stop*', 'az functionapp stop*', 'az functionapp config appsettings set*', 'az webapp deploy*', 'az webapp start*', 'az functionapp start*')
    # The stage read calls azd first; the migration gate's read comes after the classifier Stopped read of the pre-SQL smoke.
    Assert-True ((Get-LastCallIndex $result.Calls 'azd env get-values*') -gt (Get-CallIndex $result.Calls 'az resource show*--name pegasus-prod-classifier-252ow37gij*')) $case 'reached the migration gate before the pre-SQL classifier read.' $result.Diagnostic

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments ($executeDestructive + @('-ApprovedOldWebSourceSha', $oldWebSha)) `
        -Estate (New-Estate -NewSha $releaseSha -WebState 'Stopped' -WebServing $false -WorkerState 'Stopped' -WorkerDisabled 'true' -ClassifierState 'Stopped') -MigrationHead $identity
    $case = 'Destructive route resumed after SQL'
    Assert-True ($result.ExitCode -ne 0) $case 'should stop at the full smoke run-from-package read.' $result.Diagnostic
    Assert-True ($result.Output.Contains('WEBSITE_RUN_FROM_PACKAGE')) $case 'did not reach the full smoke.' $result.Diagnostic
    Assert-True ((& git -C $fixture.Bare rev-parse main).Trim() -eq $fixture.MainSha) $case 'promoted main before the smoke passed.' $result.Diagnostic
    Assert-True ($result.Output.Contains("continuing from 'deploy-web'")) $case 'did not resume at the Web deploy.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns @('az webapp stop*', 'az functionapp stop*', 'az functionapp config appsettings set*', 'az sql db show*')
    Assert-Order -Result $result -Case $case -Patterns @(
        'az webapp deploy*--restart false*--track-status false*',
        'azd env set PEGASUS_WEB_ACTIVATION approved*',
        'azd env set PEGASUS_WORKER_ACTIVATION approved-live-worker*',
        'azd provision*',
        'az webapp start*',
        'az rest*/health/ready*',
        'az rest*azurewebsites.net/diagnostics/version*',
        'az functionapp start*--name pegasus-prod-worker-252ow37gij*',
        'az functionapp start*--name pegasus-prod-classifier-252ow37gij*',
        'az functionapp deployment source config-zip*--name pegasus-prod-classifier-252ow37gij*')
    Assert-True ((Get-CallCount $result.Calls 'azd provision*') -eq 1) $case 'provisioned other than once.' $result.Diagnostic
    Assert-True ((Get-CallIndex $result.Calls 'az webapp start*') -gt (Get-CallIndex $result.Calls 'az webapp deploy*')) $case 'started the site before the new package was on it.' $result.Diagnostic
    # #1857: the census written outside Bicep is invisible to azd's state
    # comparison, so the destructive provision applies the template.
    Assert-True ((Get-CallCount $result.Calls 'azd provision*--no-state*') -eq 1) $case 'did not provision with --no-state.' $result.Diagnostic
    Assert-True ([string]$result.Estate.worker.disabled -eq 'false') $case 'left the Worker census disabled after its provision.' $result.Diagnostic

    # #1930: the approved run reads the environment the operator repaired in
    # the primary checkout, not the copy the preflight took.
    $primaryEnvironment = Join-Path $fixture.Work '.azure/pegasus-prod/.env'
    $worktreeEnvironment = Join-Path $worktree '.azure/pegasus-prod/.env'
    Add-Content -LiteralPath $primaryEnvironment -Value 'REPAIRED_AFTER_PREFLIGHT="yes"' -Encoding ascii
    Assert-True ((Get-Content -Raw -LiteralPath $worktreeEnvironment) -ne (Get-Content -Raw -LiteralPath $primaryEnvironment)) 'Environment repaired after the preflight' 'the fixture copies already agree.' ''
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments $executeNormal -Estate (New-Estate -NewSha $releaseSha) -MigrationHead $identity
    $case = 'Normal route without provision'
    Assert-True ($result.Output.Contains("azd environment: refreshed into $(Join-Path $worktree '.azure/pegasus-prod') from $(Join-Path $fixture.Work '.azure/pegasus-prod').")) $case 'did not say which environment copy it read (#1930).' $result.Diagnostic
    Assert-True ((Get-Content -Raw -LiteralPath $worktreeEnvironment) -eq (Get-Content -Raw -LiteralPath $primaryEnvironment)) $case 'read the stale worktree copy of the azd environment (#1930).' $result.Diagnostic
    Assert-True ($result.ExitCode -ne 0) $case 'should stop at the full smoke run-from-package read.' $result.Diagnostic
    Assert-True ($result.Output.Contains('WEBSITE_RUN_FROM_PACKAGE')) $case 'did not reach the full smoke.' $result.Diagnostic
    Assert-True ($result.Output.Contains("Version: $releaseVersion (MINOR above v$liveVersion).")) $case 'did not accept the approved version as one step above the tag.' $result.Diagnostic
    Assert-True ($result.Output.Contains("Web App read back Running, ready and at $releaseSha / $releaseVersion")) $case 'did not read the release version back from the site.' $result.Diagnostic
    Assert-True ((& git -C $fixture.Bare rev-parse main).Trim() -eq $fixture.MainSha) $case 'promoted main before the smoke passed.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns @('azd provision*', 'azd env set*', 'az webapp stop*', 'az functionapp stop*', 'az functionapp config appsettings set*', '*--track-status*')
    Assert-Order -Result $result -Case $case -Patterns @(
        'az webapp deploy*--restart true*',
        'az rest*/health/ready*',
        'az rest*azurewebsites.net/diagnostics/version*',
        'az functionapp deployment source config-zip*--name pegasus-prod-worker-252ow37gij*',
        'az functionapp deployment source config-zip*--name pegasus-prod-classifier-252ow37gij*')
    $probe = @($result.Calls | Where-Object { $_ -like 'az rest*/health/ready*' })[0]
    Assert-True ($probe.Contains("--url $($releaseWebOrigin)health/ready")) $case 'probed something other than the origin plus health/ready.' $result.Diagnostic

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments ($executeNormal + @('-Provision')) -Estate (New-Estate -NewSha $releaseSha) -MigrationHead $identity
    $case = 'Normal route with provision'
    Assert-True ($result.ExitCode -ne 0) $case 'should stop at the full smoke run-from-package read.' $result.Diagnostic
    Assert-True ($result.Output.Contains('WEBSITE_RUN_FROM_PACKAGE')) $case 'did not reach the full smoke.' $result.Diagnostic
    Assert-Order -Result $result -Case $case -Patterns @('azd env set PEGASUS_WEB_ACTIVATION approved*', 'azd provision*', 'az webapp deploy*--restart true*')
    Assert-True ((Get-CallCount $result.Calls 'azd provision*') -eq 1) $case 'provisioned other than once.' $result.Diagnostic
    # A template that drops no setting the live package requires keeps
    # the ordinary order, and the site is never stopped.
    Assert-NoCall -Result $result -Case $case -Patterns @('*--no-state*', 'az webapp stop*', 'az webapp start*')

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments $executeNormal -Estate (New-Estate -NewSha $releaseSha -ClassifierPresent $false) -MigrationHead $identity
    $case = 'Normal route without a classifier'
    Assert-True ($result.ExitCode -ne 0) $case 'should stop at the full smoke run-from-package read.' $result.Diagnostic
    Assert-True ($result.Output.Contains('WEBSITE_RUN_FROM_PACKAGE')) $case 'did not reach the full smoke.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns @('*--name pegasus-prod-classifier-252ow37gij*')

    # An additive migration runs before anything is provisioned or deployed;
    # the fixture bundle cannot run, so the run stops there.
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments ($executeNormal + @('-Provision')) -Estate (New-Estate -NewSha $releaseSha) -MigrationHead 'old'
    $case = 'Normal route with an additive migration'
    Assert-True ($result.ExitCode -ne 0) $case 'should stop at the fixture bundle.' $result.Diagnostic
    Assert-True ($result.Output.Contains('applying the additive migration first')) $case 'did not reach the migration.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns @('az webapp deploy*', 'az functionapp deployment source config-zip*', 'azd provision*', 'azd env set*')

    # The instance is not serving the candidate: nothing is written.
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments $executeNormal -Estate (New-Estate -NewSha $releaseSha -InstanceSourceSha ('d' * 40)) -MigrationHead $identity
    $case = 'Test instance serving another SHA'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail.' $result.Diagnostic
    Assert-True ($result.Output.Contains("The test instance at https://cemattypc-1.tail432b53.ts.net/ is serving $('d' * 40), not the candidate $releaseSha")) $case 'did not name both SHAs.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes
    Assert-True ((& git -C $fixture.Bare rev-parse main).Trim() -eq $fixture.MainSha) $case 'moved main.' $result.Diagnostic

    # A candidate whose push-to-dev run is not green is refused before
    # any write; nothing is waived.
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments $executeNormal -Estate (New-Estate -NewSha $releaseSha -DevRunConclusion 'failure') -MigrationHead $identity
    $case = 'Candidate without a green dev run'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail.' $result.Diagnostic
    Assert-True ($result.Output.Contains('the candidate waits; nothing is waived')) $case 'did not refuse the non-green candidate.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes
    Assert-True ((& git -C $fixture.Bare rev-parse main).Trim() -eq $fixture.MainSha) $case 'moved main.' $result.Diagnostic

    # The promotion-only route: the exact SHA goes to main and dev in one push.
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PromoteOnly', '-ApprovedReleaseSha', $releaseSha) -Estate (New-Estate -NewSha $releaseSha)
    $case = 'Promotion only'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass.' $result.Diagnostic
    Assert-True ($result.Output.Contains("main and dev read back $releaseSha")) $case 'did not read both refs back.' $result.Diagnostic
    Assert-True ((& git -C $fixture.Bare rev-parse main).Trim() -eq $releaseSha -and (& git -C $fixture.Bare rev-parse dev).Trim() -eq $releaseSha) $case 'did not promote main and dev to the approved SHA.' $result.Diagnostic
    Assert-True ($result.Calls.Count -eq 0) $case 'called a CLI.' $result.Diagnostic

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PromoteOnly', '-ApprovedReleaseSha', $releaseSha) -Estate (New-Estate -NewSha $releaseSha)
    $case = 'Promotion already done'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass.' $result.Diagnostic
    Assert-True ($result.Output.Contains('promotion was done')) $case 'did not report the promotion as done.' $result.Diagnostic
    Assert-True ($result.Calls.Count -eq 0) $case 'called a CLI.' $result.Diagnostic

    # dev moves after the approval: the approved SHA is stale and nothing is
    # pushed or written.
    Set-Content -LiteralPath (Join-Path $fixture.Work 'docs/later.md') -Value 'a later change' -Encoding ascii
    & git -C $fixture.Work @($fixture.Git) add -A
    & git -C $fixture.Work @($fixture.Git) commit --quiet -m 'docs: later'
    & git -C $fixture.Work push --quiet origin dev
    if ($LASTEXITCODE -ne 0) { throw 'Unable to move the fixture dev branch.' }
    $movedSha = (& git -C $fixture.Work rev-parse HEAD).Trim()

    # A run that already promoted resumes although dev has moved on since.
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PromoteOnly', '-ApprovedReleaseSha', $releaseSha) -Estate (New-Estate -NewSha $releaseSha)
    $case = 'Promotion done, dev moved since'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass.' $result.Diagnostic
    Assert-True ($result.Output.Contains("promotion was done (origin/dev is at $movedSha)")) $case 'did not report the promotion as done.' $result.Diagnostic

    # An approval that was never promoted: main is put back before it.
    & git -C $fixture.Bare update-ref refs/heads/main $fixture.MainSha
    if ($LASTEXITCODE -ne 0) { throw 'Unable to reset the fixture main branch.' }
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PromoteOnly', '-ApprovedReleaseSha', $releaseSha) -Estate (New-Estate -NewSha $releaseSha)
    $case = 'Promotion of a stale SHA'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail.' $result.Diagnostic
    Assert-True ($result.Output.Contains("origin/dev is at $movedSha")) $case 'did not name where dev is.' $result.Diagnostic
    Assert-True ((& git -C $fixture.Bare rev-parse main).Trim() -eq $fixture.MainSha) $case 'moved main.' $result.Diagnostic
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments $executeNormal -Estate (New-Estate -NewSha $releaseSha) -MigrationHead $identity
    $case = 'Execute with a stale SHA'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail.' $result.Diagnostic
    Assert-True ($result.Output.Contains("origin/dev is at $movedSha")) $case 'did not name where dev is.' $result.Diagnostic
    Assert-True ((& git -C $fixture.Bare rev-parse main).Trim() -eq $fixture.MainSha) $case 'moved main.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes

    # A resumed run after dev moved on: the Web App is Stopped part way through
    # the approved SHA, which dev still contains, so the run continues; the
    # test instance was proved before the first write and is not read again.
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments ($executeDestructive + @('-ApprovedOldWebSourceSha', $oldWebSha)) `
        -Estate (New-Estate -NewSha $releaseSha -WebState 'Stopped' -WebServing $false -WorkerState 'Stopped' -WorkerDisabled 'true' -ClassifierState 'Stopped' -InstanceSourceSha $movedSha) -MigrationHead $identity
    $case = 'Destructive route resumed after dev moved'
    Assert-True ($result.ExitCode -ne 0) $case 'should stop at the full smoke run-from-package read.' $result.Diagnostic
    Assert-True ($result.Output.Contains("origin/dev has moved on to $movedSha and still contains the approved $releaseSha")) $case 'did not accept dev containing the SHA.' $result.Diagnostic
    Assert-True ($result.Output.Contains("continuing from 'deploy-web'")) $case 'did not resume at the Web deploy.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns @('az rest*cemattypc-1*')
    Assert-True ((& git -C $fixture.Bare rev-parse main).Trim() -eq $fixture.MainSha) $case 'promoted main before the smoke passed.' $result.Diagnostic

    # The smoke passes: main moves to the released SHA and the tag goes with
    # it in one push, after the smoke and not before; dev is not
    # pushed. Last of the cases on this worktree, because a completed release
    # removes it; dev is put back at the approved SHA first, and main and the
    # tag are put back after for the proposal cases.
    & git -C $fixture.Bare update-ref refs/heads/dev $releaseSha
    if ($LASTEXITCODE -ne 0) { throw 'Unable to put the fixture dev branch back.' }
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments $executeNormal -Estate (New-Estate -NewSha $releaseSha) -MigrationHead $identity -FullSmoke 'pass'
    $case = 'Normal route, smoke passed, promoted after the smoke'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass.' $result.Diagnostic
    Assert-True ($result.Output.Contains('fixture: full smoke passed')) $case 'did not run the full smoke.' $result.Diagnostic
    Assert-True ($result.Output.Contains("main and v$releaseVersion read back $releaseSha after the smoke")) $case 'did not promote and tag after the smoke.' $result.Diagnostic
    Assert-True ($result.Output.IndexOf('fixture: full smoke passed') -lt $result.Output.IndexOf("read back $releaseSha after the smoke")) $case 'promoted before the smoke.' $result.Diagnostic
    Assert-True ((& git -C $fixture.Bare rev-parse main).Trim() -eq $releaseSha) $case 'did not move main to the released SHA.' $result.Diagnostic
    Assert-True ((& git -C $fixture.Bare rev-parse "v$releaseVersion^{commit}").Trim() -eq $releaseSha) $case 'did not tag the released SHA.' $result.Diagnostic
    Assert-True ((& git -C $fixture.Bare cat-file -t "v$releaseVersion").Trim() -eq 'tag') $case 'the tag is not annotated.' $result.Diagnostic
    Assert-True ((& git -C $fixture.Bare rev-parse dev).Trim() -eq $releaseSha) $case 'moved dev.' $result.Diagnostic
    Assert-Order -Result $result -Case $case -Patterns @('az webapp deploy*--restart true*', 'az functionapp deployment source config-zip*--name pegasus-prod-worker-252ow37gij*')
    & git -C $fixture.Bare update-ref refs/heads/main $fixture.MainSha
    & git -C $fixture.Bare update-ref -d "refs/tags/v$releaseVersion"
    & git -C $fixture.Work tag -d "v$releaseVersion" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Unable to put the fixture refs back after the promotion.' }

    # #1945, #1932: a destructive release finished by a second run of the same
    # line prints the whole release's record, the rows of the first run
    # included, and the record names the Worker and classifier deployment ids
    # the CLI reported only on stderr. A fresh worktree, because the completed
    # release removed the last one.
    & git -C $fixture.Work worktree add --quiet --detach $worktree $releaseSha
    if ($LASTEXITCODE -ne 0) { throw 'Unable to add the fixture worktree again.' }
    Copy-Item -Recurse -LiteralPath (Join-Path $fixture.Work '.azure') -Destination (Join-Path $worktree '.azure')
    $artifacts = New-FixtureArtifacts -Worktree $worktree -Sha $releaseSha
    $executeDestructive = @('-Execute', '-Version', $releaseVersion, '-Route', 'Destructive', '-ApprovedReleaseSha', $releaseSha, '-ApprovedManifestSha256', $artifacts.ManifestSha256)
    $recordPath = Join-Path $worktree "artifacts/releases/$releaseVersion/release-record.json"
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments ($executeDestructive + @('-ApprovedOldWebSourceSha', $oldWebSha)) `
        -Estate (New-Estate -NewSha $releaseSha) -MigrationHead 'old'
    $case = 'Destructive route, fresh run before a resume'
    Assert-True ($result.ExitCode -ne 0) $case 'should stop at the fixture bundle.' $result.Diagnostic
    Assert-True (Test-Path -LiteralPath $recordPath -PathType Leaf) $case 'did not persist the record beside the manifest (#1945).' $result.Diagnostic
    $saved = Get-Content -Raw -LiteralPath $recordPath | ConvertFrom-Json
    foreach ($row in 'Packages', 'Worker deployment', 'Containment', 'Restore point') {
        Assert-True ($null -ne $saved.PSObject.Properties[$row]) $case "did not persist the '$row' row (#1945)." $result.Diagnostic
    }
    Assert-True ([string]$saved.'Worker deployment' -eq 'pegasus-prod-worker-252ow37gij-deployment-1') $case 'did not take the Worker deployment id from the CLI warning (#1932).' $result.Diagnostic

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments ($executeDestructive + @('-ApprovedOldWebSourceSha', $oldWebSha)) `
        -Estate (New-Estate -NewSha $releaseSha -WebState 'Stopped' -WebServing $false -WorkerState 'Stopped' -WorkerDisabled 'true' -ClassifierState 'Stopped') -MigrationHead $identity -FullSmoke 'pass'
    $case = 'Destructive route resumed after SQL, smoke passed'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass.' $result.Diagnostic
    Assert-True ($result.Output.Contains('read back from the earlier run of this release')) $case 'did not read the earlier run''s record back (#1945).' $result.Diagnostic
    # ConvertTo-SingleLine collapses the table's pipes to spaces.
    foreach ($row in 'Containment classifier, Worker and Web stopped and read back at',
        'Restore point ', 'before SQL; earliestRestoreDate 2026-11-01T00:00:00+00:00',
        'Worker deployment pegasus-prod-worker-252ow37gij-deployment-1',
        'Classifier deployment pegasus-prod-classifier-252ow37gij-deployment-1',
        'Web deployment web-deployment-1',
        "Migration head $identity, applied before this run",
        'Provision azd provision --no-state succeeded',
        'Smoke passed at') {
        Assert-True ($result.Output.Contains($row)) $case "the printed record lacks '$row'." $result.Diagnostic
    }
    Assert-True ([string]$result.Estate.worker.disabled -eq 'false') $case 'left the Worker census disabled (#1857).' $result.Diagnostic
    Assert-True ((& git -C $fixture.Bare rev-parse main).Trim() -eq $releaseSha) $case 'did not move main to the released SHA.' $result.Diagnostic
    Assert-True ((& git -C $fixture.Bare rev-parse "v$releaseVersion^{commit}").Trim() -eq $releaseSha) $case 'did not tag the released SHA.' $result.Diagnostic
    Assert-True (Test-Path -LiteralPath (Join-Path $fixture.Work "artifacts/releases/release-$releaseVersion-$($releaseSha.Substring(0, 8))/release-record.json") -PathType Leaf) $case 'did not retain the record with the packages.' $result.Diagnostic
    & git -C $fixture.Bare update-ref refs/heads/main $fixture.MainSha
    & git -C $fixture.Bare update-ref -d "refs/tags/v$releaseVersion"
    & git -C $fixture.Work tag -d "v$releaseVersion" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Unable to put the fixture refs back after the resumed promotion.' }

    # --- The version proposal on a deployable range ---------------
    # dev gains a merged pull request that changes src/; main stays tagged
    # v1.0.0. The proposal reads what the pull request closes and the issue's
    # type labels; the approval names the version, so -Version overrides.
    & git -C $fixture.Work @($fixture.Git) checkout --quiet -b fixture/change
    Set-Content -LiteralPath (Join-Path $fixture.Work 'src/Pegasus.Web/placeholder.txt') -Value 'changed' -Encoding ascii
    & git -C $fixture.Work @($fixture.Git) add -A
    & git -C $fixture.Work @($fixture.Git) commit --quiet -m 'feat: change'
    # The pull request is a combined one: its branch holds a member's
    # merge, titled as combine-prs titles it, and the merge into dev carries a
    # subject written by hand, not GitHub's default (#2189). The preflight
    # reads neither subject: it asks GitHub for the commit on dev's own line.
    & git -C $fixture.Work @($fixture.Git) checkout --quiet -b fixture/member
    Set-Content -LiteralPath (Join-Path $fixture.Work 'src/Pegasus.Web/member.txt') -Value 'member' -Encoding ascii
    & git -C $fixture.Work @($fixture.Git) add -A
    & git -C $fixture.Work @($fixture.Git) commit --quiet -m 'feat: member'
    & git -C $fixture.Work @($fixture.Git) checkout --quiet fixture/change
    & git -C $fixture.Work @($fixture.Git) merge --quiet --no-ff -m 'Merge PR #2 (fixture/member) into fixture/change' fixture/member
    & git -C $fixture.Work @($fixture.Git) checkout --quiet dev
    & git -C $fixture.Work @($fixture.Git) merge --quiet --no-ff -m 'Merge PR #1 (fixture/change) into dev' fixture/change
    & git -C $fixture.Work push --quiet origin dev
    if ($LASTEXITCODE -ne 0) { throw 'Unable to merge the fixture pull request.' }
    $proposalSha = (& git -C $fixture.Work rev-parse HEAD).Trim()
    $script:fixturePullMergeSha = $proposalSha

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') -Estate (New-Estate -NewSha $proposalSha) -MigrationHead $identity
    $case = 'Proposal for a feature'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass.' $result.Diagnostic
    Assert-True ($result.Output.Contains("Live version: $liveVersion (tag v$liveVersion on main); the Web App reports $liveVersion")) $case 'did not read the live tag.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Proposed: 1.1.0 (MINOR: #1 closes #7 (type:feature))')) $case 'did not propose a MINOR step for a feature.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Build version: 1.1.0 (proposed')) $case 'did not build the proposal.' $result.Diagnostic
    Assert-True ($result.Calls.Contains('gh issue view 7 --repo collisionengineers/pegasus --json labels')) $case 'did not read the closing issue.' $result.Diagnostic
    Assert-True ($result.Calls.Contains("gh api repos/collisionengineers/pegasus/commits/$proposalSha/pulls")) $case 'did not ask GitHub for the pull request merged as the commit on dev.' $result.Diagnostic
    Assert-True ($result.Output.Contains('#1 fixture: 1 checks, 0 not successful')) $case 'did not list the pull request merged into dev under a subject written by hand (#2189).' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns ($writes + @('gh pr view 2 *', 'gh pr view 9 *'))

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') -Estate (New-Estate -NewSha $proposalSha -IssueLabels @('type:bug')) -MigrationHead $identity
    $case = 'Proposal for bug fixes only'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Proposed: 1.0.1 (PATCH: every pull request in the range closes only type:bug issues)')) $case 'did not propose a PATCH step.' $result.Diagnostic

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') -Estate (New-Estate -NewSha $proposalSha -PullClosesIssue $false) -MigrationHead $identity
    $case = 'Proposal when a pull request closes nothing'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Proposed: 1.1.0 (MINOR: #1 closes no issue)')) $case 'did not propose a MINOR step.' $result.Diagnostic

    # A pull request that reports no check at all is not green.
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') -Estate (New-Estate -NewSha $proposalSha -PullHasChecks $false) -MigrationHead $identity
    $case = 'Preflight with a pull request reporting no check'
    Assert-True ($result.Output.Contains('#1 fixture: 0 checks, 0 not successful (no check reported: not green)')) $case 'did not count the check-less pull request.' $result.Diagnostic
    Assert-True ($result.Output.Contains('1 run(s) are not green: the candidate waits; nothing is waived')) $case 'did not report the candidate as waiting.' $result.Diagnostic

    # A run that a later run superseded is not judged; the latest run is.
    $runA = 'https://github.com/o/r/actions/runs/100/job/1'
    $runB = 'https://github.com/o/r/actions/runs/101/job/2'
    $superseded = (@(
        @{ name = 'changes'; conclusion = 'CANCELLED'; workflowName = 'repository-check'; detailsUrl = $runA; startedAt = '2026-11-10T02:42:47Z' },
        @{ name = 'sql-integration-result'; conclusion = 'FAILURE'; workflowName = 'repository-check'; detailsUrl = $runA; startedAt = '2026-11-10T02:42:48Z' },
        @{ name = 'changes'; conclusion = 'SUCCESS'; workflowName = 'repository-check'; detailsUrl = $runB; startedAt = '2026-11-10T02:43:02Z' },
        @{ name = 'sql-integration-result'; conclusion = 'SUCCESS'; workflowName = 'repository-check'; detailsUrl = $runB; startedAt = '2026-11-10T03:10:00Z' }
    ) | ConvertTo-Json -Compress -AsArray)
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') -Estate (New-Estate -NewSha $proposalSha -PullChecksJson $superseded) -MigrationHead $identity
    $case = 'Preflight with a superseded run on a pull request'
    Assert-True ($result.Output.Contains('#1 fixture: 2 checks, 0 not successful')) $case 'judged the superseded run.' $result.Diagnostic
    Assert-True (-not $result.Output.Contains('run(s) are not green')) $case 'reported the candidate as waiting.' $result.Diagnostic

    $failedLatest = (@(
        @{ name = 'unit'; conclusion = 'SUCCESS'; workflowName = 'repository-check'; detailsUrl = $runA; startedAt = '2026-11-10T02:42:47Z' },
        @{ name = 'unit'; conclusion = 'FAILURE'; workflowName = 'repository-check'; detailsUrl = $runB; startedAt = '2026-11-10T02:43:02Z' }
    ) | ConvertTo-Json -Compress -AsArray)
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') -Estate (New-Estate -NewSha $proposalSha -PullChecksJson $failedLatest) -MigrationHead $identity
    $case = 'Preflight with a failed latest run on a pull request'
    Assert-True ($result.Output.Contains('#1 fixture: 1 checks, 1 not successful')) $case 'did not count the failed latest run.' $result.Diagnostic
    Assert-True ($result.Output.Contains('1 run(s) are not green: the candidate waits; nothing is waived')) $case 'did not report the candidate as waiting.' $result.Diagnostic

    $queuedRerun = (@(
        @{ name = 'unit'; status = 'COMPLETED'; conclusion = 'SUCCESS'; workflowName = 'repository-check'; detailsUrl = $runB; startedAt = '2026-11-10T02:43:02Z' },
        @{ name = 'unit'; status = 'QUEUED'; conclusion = ''; workflowName = 'repository-check'; detailsUrl = $runB; startedAt = '0001-01-01T00:00:00Z' }
    ) | ConvertTo-Json -Compress -AsArray)
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') -Estate (New-Estate -NewSha $proposalSha -PullChecksJson $queuedRerun) -MigrationHead $identity
    $case = 'Preflight with a re-run still queued on a pull request'
    Assert-True ($result.Output.Contains('#1 fixture: 1 checks, 1 not successful')) $case 'passed on the finished attempt the re-run replaces.' $result.Diagnostic
    Assert-True ($result.Output.Contains('1 run(s) are not green: the candidate waits; nothing is waived')) $case 'did not report the candidate as waiting.' $result.Diagnostic

    # #1931: a deployable candidate's approval is given on a complete azd
    # environment; the read-only run refuses before the version and the
    # approval request, and writes nothing.
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') -Estate (New-Estate -NewSha $proposalSha) -MigrationHead $identity -EnvironmentWithout 'DVLA_API_KEY_SECRET_URI'
    $case = 'Preflight with a missing azd key'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail.' $result.Diagnostic
    Assert-True ($result.Output.Contains('azd environment is missing DVLA_API_KEY_SECRET_URI')) $case 'did not name the missing key.' $result.Diagnostic
    Assert-True (-not $result.Output.Contains('Proposed:') -and -not $result.Output.Contains('Preflight only: the route is')) $case 'went on to the version and the approval request.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') -Estate (New-Estate -NewSha $proposalSha) -MigrationHead $identity -ClassifierActivation 'disabled'
    $case = 'Preflight with the classifier present and its activation not approved'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail.' $result.Diagnostic
    Assert-True ($result.Output.Contains("PEGASUS_CLASSIFIER_ACTIVATION is 'disabled', not 'approved': a provision would delete pegasus-prod-classifier-252ow37gij")) $case 'did not name the classifier activation.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes

    # The same preflight without a classifier takes any activation value.
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') -Estate (New-Estate -NewSha $proposalSha -ClassifierPresent $false) -MigrationHead $identity -ClassifierActivation 'disabled'
    $case = 'Preflight without a classifier and its activation disabled'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass.' $result.Diagnostic
    Assert-True ($result.Output.Contains('azd environment: complete')) $case 'did not report the environment complete.' $result.Diagnostic

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly', '-Version', '2.0.0') -Estate (New-Estate -NewSha $proposalSha) -MigrationHead $identity
    $case = 'Preflight with a given version'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass.' $result.Diagnostic
    Assert-True (-not $result.Output.Contains('Web App settings:')) $case 'reported a dropped setting on a range that drops none.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Build version: 2.0.0 (MAJOR, given)')) $case 'did not take the given version.' $result.Diagnostic

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly', '-Version', '1.2.0') -Estate (New-Estate -NewSha $proposalSha) -MigrationHead $identity
    $case = 'Preflight with a version that is not one step'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail.' $result.Diagnostic
    Assert-True ($result.Output.Contains("1.2.0 is not one step above the live v$liveVersion")) $case 'did not refuse the version.' $result.Diagnostic

    # --- Key Vault reference and secret-scope RBAC preflight & smoke gates ---
    $fiveResolvedWebRefs = @(
        @{ name = 'Graph__ChangeNotificationClientState'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'graph-secret'; details = '' } },
        @{ name = 'Box__ConfigJson'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'box-config'; details = '' } },
        @{ name = 'Box__ClientSecret'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'box-secret'; details = '' } },
        @{ name = 'GitHub__ProblemReports__Token'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'problem-report-token'; details = '' } },
        @{ name = 'AutomationMcp__ClientSecret'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'automation-mcp-client-secret'; details = '' } }
    )
    $twoResolvedWorkerRefs = @(
        @{ name = 'Dvla__ApiKey'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'dvla-secret'; details = '' } },
        @{ name = 'Dvsa__ApiKey'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'dvsa-secret'; details = '' } }
    )
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') -MigrationHead $identity `
        -Estate (New-Estate -NewSha $proposalSha -WebKeyVaultReferences $fiveResolvedWebRefs -WorkerKeyVaultReferences $twoResolvedWorkerRefs -EmitKeyVaultWarning $true)
    $case = 'Preflight with multiple resolved references, an empty app, exact grant counts and az stderr warnings'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Key Vault references (live pegasus-prod-web-252ow37gij): 5 resolved.')) $case 'did not print exact Web resolved count.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Key Vault references (live pegasus-prod-worker-252ow37gij): 2 resolved.')) $case 'did not print exact Worker resolved count.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Key Vault references (live pegasus-prod-classifier-252ow37gij): 0 resolved.')) $case 'did not print exact Classifier 0 count.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Key Vault secret grants (pegasus-prod-web-252ow37gij / pegasus-prod-web-id-252ow37gij): 8 referenced secret(s) enabled with exact-scope Key Vault Secrets User.')) $case 'did not check all Web template secret grants.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Key Vault secret grants (pegasus-prod-worker-252ow37gij / pegasus-prod-worker-id-252ow37gij): 7 referenced secret(s) enabled with exact-scope Key Vault Secrets User.')) $case 'did not check all Worker template secret grants.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Key Vault secret grants (pegasus-prod-classifier-252ow37gij / pegasus-prod-classifier-id-252ow37gij): 2 referenced secret(s) enabled with exact-scope Key Vault Secrets User.')) $case 'did not check all Classifier template secret grants.' $result.Diagnostic

    $sevenResolvedWorkerWithDuplicates = @(
        @{ name = 'Graph__ChangeNotificationClientState'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'graph-secret'; details = '' } },
        @{ name = 'APPSETTING_Graph__ChangeNotificationClientState'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'graph-secret'; details = '' } },
        @{ name = 'Box__ConfigJson'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'box-config'; details = '' } },
        @{ name = 'APPSETTING_Box__ConfigJson'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'box-config'; details = '' } },
        @{ name = 'Box__ClientSecret'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'box-secret'; details = '' } },
        @{ name = 'APPSETTING_Box__ClientSecret'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'box-secret'; details = '' } },
        @{ name = 'Dvla__ApiKey'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'dvla-secret'; details = '' } },
        @{ name = 'APPSETTING_Dvla__ApiKey'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'dvla-secret'; details = '' } },
        @{ name = 'Dvsa__ClientId'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'dvsa-client-id'; details = '' } },
        @{ name = 'APPSETTING_Dvsa__ClientId'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'dvsa-client-id'; details = '' } },
        @{ name = 'Dvsa__ClientSecret'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'dvsa-client-secret'; details = '' } },
        @{ name = 'APPSETTING_Dvsa__ClientSecret'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'dvsa-client-secret'; details = '' } },
        @{ name = 'Dvsa__ApiKey'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'dvsa-secret'; details = '' } },
        @{ name = 'APPSETTING_Dvsa__ApiKey'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'dvsa-secret'; details = '' } }
    )
    $twoResolvedClassifierWithDuplicates = @(
        @{ name = 'PEGASUS_CLIENT_SECRET'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'automation-mcp-client-secret'; details = '' } },
        @{ name = 'APPSETTING_PEGASUS_CLIENT_SECRET'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'automation-mcp-client-secret'; details = '' } },
        @{ name = 'ANTHROPIC_API_KEY'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'anthropic-api-key'; details = '' } },
        @{ name = 'APPSETTING_ANTHROPIC_API_KEY'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'anthropic-api-key'; details = '' } }
    )
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') -MigrationHead $identity `
        -Estate (New-Estate -NewSha $proposalSha -WorkerKeyVaultReferences $sevenResolvedWorkerWithDuplicates -ClassifierKeyVaultReferences $twoResolvedClassifierWithDuplicates)
    $case = 'Preflight deduplicating Flex Consumption APPSETTING_ Key Vault references'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Key Vault references (live pegasus-prod-worker-252ow37gij): 7 resolved.')) $case 'did not report exact 7 Worker references.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Key Vault references (live pegasus-prod-classifier-252ow37gij): 2 resolved.')) $case 'did not report exact 2 Classifier references.' $result.Diagnostic
    Assert-True (-not $result.Output.Contains('dropped by candidate ignored')) $case 'counted APPSETTING_ duplicates as dropped.' $result.Diagnostic

    $deniedWorkerWithDuplicates = @(
        @{ name = 'Dvla__ApiKey'; properties = @{ status = 'AccessToKeyVaultDenied'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'dvla-api-key'; details = 'Denied.' } },
        @{ name = 'APPSETTING_Dvla__ApiKey'; properties = @{ status = 'AccessToKeyVaultDenied'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'dvla-api-key'; details = 'Denied.' } },
        @{ name = 'APPSETTING_Dvsa__ApiKey'; properties = @{ status = 'SecretNotFound'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'dvsa-api-key'; details = 'Missing.' } }
    )
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') -MigrationHead $identity `
        -Estate (New-Estate -NewSha $proposalSha -WorkerKeyVaultReferences $deniedWorkerWithDuplicates)
    $case = 'Preflight reporting denied Flex Consumption APPSETTING_ references cleanly under unprefixed names'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail.' $result.Diagnostic
    Assert-True (([regex]::Matches($result.Output, 'Dvla__ApiKey')).Count -eq 1 -and $result.Output.Contains('Dvsa__ApiKey') -and -not $result.Output.Contains('APPSETTING_')) $case 'reported APPSETTING_ prefix or duplicated an unresolved reference.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes

    $resolvedWorkerWithDeniedAlias = @(
        @{ name = 'Dvla__ApiKey'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'dvla-api-key'; details = '' } },
        @{ name = 'APPSETTING_Dvla__ApiKey'; properties = @{ status = 'AccessToKeyVaultDenied'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'dvla-api-key'; details = 'Denied.' } }
    )
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') -MigrationHead $identity `
        -Estate (New-Estate -NewSha $proposalSha -WorkerKeyVaultReferences $resolvedWorkerWithDeniedAlias)
    $case = 'Preflight keeping the denied entry of a resolved name and its denied APPSETTING_ alias'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail: the first, resolved entry must not win.' $result.Diagnostic
    Assert-True (([regex]::Matches($result.Output, 'Dvla__ApiKey')).Count -eq 1 -and -not $result.Output.Contains('APPSETTING_')) $case 'reported APPSETTING_ prefix or duplicated an unresolved reference.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes

    $mixedWebRefs = @(
        @{ name = 'Box__ClientSecret'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'box-client-secret'; details = '' } },
        @{ name = 'Box__ConfigJson'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'box-config-json'; details = '' } },
        @{ name = 'GitHub__ProblemReports__Token'; properties = @{ status = 'AccessToKeyVaultDenied'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'problem-report-token'; details = 'Managed identity lacks permission.' } }
    )
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') `
        -Estate (New-Estate -NewSha $proposalSha -WebKeyVaultReferences $mixedWebRefs -WorkerKeyVaultReferences $twoResolvedWorkerRefs) -MigrationHead $identity
    $case = 'Preflight with three Web Key Vault references where one is denied'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail.' $result.Diagnostic
    Assert-True ($result.Output.Contains('pegasus-prod-web-252ow37gij') -and $result.Output.Contains('GitHub__ProblemReports__Token') -and $result.Output.Contains('problem-report-token') -and $result.Output.Contains('AccessToKeyVaultDenied')) $case 'did not name the unresolved Web reference.' $result.Diagnostic
    Assert-True (-not $result.Output.Contains('Box__ClientSecret') -and -not $result.Output.Contains('Box__ConfigJson')) $case 'named resolved references in the failure.' $result.Diagnostic
    Assert-True (-not $result.Output.Contains('Proposed:') -and -not $result.Output.Contains('Preflight only: the route is')) $case 'went on to the version and the approval request.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes

    $twoDeniedWebRefs = @(
        @{ name = 'Box__ClientSecret'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'box-client-secret'; details = '' } },
        @{ name = 'GitHub__ProblemReports__Token'; properties = @{ status = 'AccessToKeyVaultDenied'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'problem-report-token'; details = 'Managed identity lacks permission.' } },
        @{ name = 'AutomationMcp__ClientSecret'; properties = @{ status = 'SecretNotFound'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'automation-mcp-client-secret'; details = 'Secret not found.' } }
    )
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') `
        -Estate (New-Estate -NewSha $proposalSha -WebKeyVaultReferences $twoDeniedWebRefs) -MigrationHead $identity
    $case = 'Preflight with two denied Web Key Vault references alongside a resolved one'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail.' $result.Diagnostic
    Assert-True ($result.Output.Contains('GitHub__ProblemReports__Token') -and $result.Output.Contains('problem-report-token') -and $result.Output.Contains('AutomationMcp__ClientSecret') -and $result.Output.Contains('automation-mcp-client-secret')) $case 'did not name both unresolved Web references.' $result.Diagnostic
    Assert-True (-not $result.Output.Contains('Box__ClientSecret')) $case 'named a resolved reference in the failure.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes

    # A provisioning release replacing a broken SecretUri with the candidate's repaired URI passes live check.
    # Complete-Release earlier retained release-1.1.0's azd-env.sha256 matching .env, so alter .env briefly to trigger provision.
    $repairedWebRefs = @(
        @{ name = 'Box__ClientSecret'; properties = @{ status = 'Resolved'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'box-client-secret'; reference = '@Microsoft.KeyVault(SecretUri=https://pegasusprodkv252ow37g.vault.azure.net/secrets/box-client-secret-secret-uri/version-one)'; details = '' } },
        @{ name = 'GitHub__ProblemReports__Token'; properties = @{ status = 'SecretNotFound'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'problem-report-token'; reference = '@Microsoft.KeyVault(SecretUri=https://pegasusprodkv252ow37g.vault.azure.net/secrets/problem-report-token/disabled-old-version)'; details = 'Secret version disabled.' } }
    )
    $workEnvPath = Join-Path $fixture.Work '.azure/pegasus-prod/.env'
    $savedWorkEnv = Get-Content -Raw -LiteralPath $workEnvPath
    Set-Content -LiteralPath $workEnvPath -Value ($savedWorkEnv + "`n# trigger provision`n") -Encoding ascii -NoNewline
    try {
        $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') `
            -Estate (New-Estate -NewSha $proposalSha -WebKeyVaultReferences $repairedWebRefs) -MigrationHead $identity
        $case = 'Preflight on a provisioning candidate replacing an unresolved SecretUri'
        Assert-True ($result.ExitCode -eq 0) $case 'should pass when provision replaces the broken URI.' $result.Diagnostic
        Assert-True ($result.Output.Contains('Key Vault references (live pegasus-prod-web-252ow37gij): 1 resolved; 1 replaced by the candidate.')) $case 'did not note the replaced reference.' $result.Diagnostic
        Assert-NoCall -Result $result -Case $case -Patterns $writes
    }
    finally {
        Set-Content -LiteralPath $workEnvPath -Value $savedWorkEnv -Encoding ascii -NoNewline
    }

    # With .env matching the retained release's hash and no infra change, no provision runs, so replaced references are refused.
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') `
        -Estate (New-Estate -NewSha $proposalSha -WebKeyVaultReferences $repairedWebRefs) -MigrationHead $identity
    $case = 'Preflight when no provision runs does not allow a replaced broken reference'
    Assert-True ($result.ExitCode -ne 0) $case 'should refuse without a provision to apply the replacement.' $result.Diagnostic
    Assert-True ($result.Output.Contains('GitHub__ProblemReports__Token') -and $result.Output.Contains('SecretNotFound')) $case 'did not refuse the unresolved reference.' $result.Diagnostic
    Assert-True (-not $result.Output.Contains('replaced by the candidate')) $case 'treated the reference as replaced without provisioning.' $result.Diagnostic

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') `
        -Estate (New-Estate -NewSha $proposalSha -MissingSecretGrants @('pegasus-prod-web-id-252ow37gij/problem-report-token')) -MigrationHead $identity
    $case = 'Preflight with a missing secret-scope Key Vault Secrets User grant'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail.' $result.Diagnostic
    Assert-True ($result.Output.Contains('pegasus-prod-web-252ow37gij') -and $result.Output.Contains('pegasus-prod-web-id-252ow37gij') -and $result.Output.Contains('GitHub__ProblemReports__Token') -and $result.Output.Contains('problem-report-token') -and $result.Output.Contains('Key Vault Secrets User')) $case 'did not name the missing RBAC grant.' $result.Diagnostic
    Assert-True (-not $result.Output.Contains('Proposed:') -and -not $result.Output.Contains('Preflight only: the route is')) $case 'went on to the version and the approval request.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') `
        -Estate (New-Estate -NewSha $proposalSha -MissingSecretGrants @('pegasus-prod-web-id-252ow37gij/signing-retained')) -MigrationHead $identity
    $case = 'Preflight with a missing certificate secret-scope grant'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail.' $result.Diagnostic
    Assert-True ($result.Output.Contains('AutomationMcp__SigningCertificateSecretUris__1') -and $result.Output.Contains('signing-retained')) $case 'did not name the missing certificate secret grant.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') `
        -Estate (New-Estate -NewSha $proposalSha -DisabledSecrets @('encryption')) -MigrationHead $identity
    $case = 'Preflight with a disabled Key Vault secret resource'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail.' $result.Diagnostic
    Assert-True ($result.Output.Contains('AutomationMcp__EncryptionCertificateSecretUris__0') -and $result.Output.Contains("secret 'encryption'") -and $result.Output.Contains('disabled')) $case 'did not name the disabled secret.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes

    # First activation: classifier does not exist live yet, PEGASUS_CLASSIFIER_ACTIVATION is 'approved',
    # and preflight must still verify classifierIdentity's secret-scope grants before provisioning creates it.
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') `
        -Estate (New-Estate -NewSha $proposalSha -ClassifierPresent $false -MissingSecretGrants @('pegasus-prod-classifier-id-252ow37gij/anthropic-api-key')) -MigrationHead $identity
    $case = 'Preflight on classifier first activation with a missing secret-scope grant'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail before creating classifier.' $result.Diagnostic
    Assert-True ($result.Output.Contains('pegasus-prod-classifier-252ow37gij') -and $result.Output.Contains('pegasus-prod-classifier-id-252ow37gij') -and $result.Output.Contains('ANTHROPIC_API_KEY') -and $result.Output.Contains('anthropic-api-key') -and $result.Output.Contains('Key Vault Secrets User')) $case 'did not name the missing classifier grant.' $result.Diagnostic
    Assert-True (-not $result.Output.Contains('Proposed:') -and -not $result.Output.Contains('Preflight only: the route is')) $case 'went on to the version and the approval request.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes

    # --- A template that drops a setting the live package requires (#2165) ---
    # dev gains a commit whose template no longer sets one of the settings the
    # package on main requires at start-up. Provisioning first would restart
    # that package onto settings it stops on (Release 5.2.0), so the read-only
    # run names the setting and the approved run stops the Web App, puts the
    # package on the stopped site, provisions and starts it.
    $fixtureTemplatePath = Join-Path $fixture.Work 'infra/modules/platform.bicep'
    $fixtureTemplate = Get-Content -Raw -LiteralPath $fixtureTemplatePath
    $fixtureSettings = Get-PegasusWebAppSettings -TemplateText $fixtureTemplate
    $droppedSetting = @(Get-PegasusWebRequiredKeys -ProgramText (Get-Content -Raw -LiteralPath (Join-Path $fixture.Work 'src/Pegasus.Web/Program.cs')) |
        ForEach-Object { $_.Replace(':', '__') } | Where-Object { $fixtureSettings.Contains($_) })[-1]
    $droppedLine = [regex]::new("(?m)^[^\r\n]*name: '$([regex]::Escape($droppedSetting))'[^\r\n]*\r?\n").Match($fixtureTemplate, $fixtureTemplate.IndexOf('resource webApp', [StringComparison]::Ordinal))
    if (-not $droppedLine.Success) { throw "The fixture template has no $droppedSetting line to drop." }
    Set-Content -LiteralPath $fixtureTemplatePath -Value $fixtureTemplate.Remove($droppedLine.Index, $droppedLine.Length) -NoNewline
    & git -C $fixture.Work @($fixture.Git) commit --quiet -am 'infra: drop a required Web App setting'
    & git -C $fixture.Work push --quiet origin dev
    if ($LASTEXITCODE -ne 0) { throw 'Unable to push the fixture commit that drops a setting.' }
    $lostSha = (& git -C $fixture.Work rev-parse HEAD).Trim()

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') -Estate (New-Estate -NewSha $lostSha) -MigrationHead $identity
    $case = 'Preflight with a template that drops a required setting'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass.' $result.Diagnostic
    Assert-True ($result.Output.Contains("Web App settings: the candidate's template drops or changes $droppedSetting, which the live package cannot start under")) $case 'did not name the dropped setting.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Provision: needed (the range touches infra/modules/platform.bicep')) $case 'did not say provision is needed.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes

    $lostWorktree = Join-Path (Split-Path -Parent $fixture.Work) "pegasus-worktrees/release-$($lostSha.Substring(0, 8))"
    & git -C $fixture.Work worktree add --quiet --detach $lostWorktree $lostSha
    if ($LASTEXITCODE -ne 0) { throw 'Unable to add the fixture worktree for the dropped setting.' }
    Copy-Item -Recurse -LiteralPath (Join-Path $fixture.Work '.azure') -Destination (Join-Path $lostWorktree '.azure')
    $lostArtifacts = New-FixtureArtifacts -Worktree $lostWorktree -Sha $lostSha
    $executeLost = @('-Execute', '-Version', $releaseVersion, '-Route', 'Normal', '-ApprovedReleaseSha', $lostSha, '-ApprovedManifestSha256', $lostArtifacts.ManifestSha256, '-Provision')

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments $executeLost -Estate (New-Estate -NewSha $lostSha) -MigrationHead $lostArtifacts.MigrationIdentity
    $case = 'Normal route with provision and a dropped required setting'
    Assert-True ($result.ExitCode -ne 0) $case 'should stop at the full smoke run-from-package read.' $result.Diagnostic
    Assert-True ($result.Output.Contains('WEBSITE_RUN_FROM_PACKAGE')) $case 'did not reach the full smoke.' $result.Diagnostic
    Assert-True ($result.Output.Contains("The template drops or changes $droppedSetting, which the live package cannot start under: stopping the Web App")) $case 'did not say why the Web App is stopped.' $result.Diagnostic
    Assert-Order -Result $result -Case $case -Patterns @('az webapp stop*', 'az rest*/health/live*', 'az webapp deploy*--restart false*', 'azd provision*', 'az webapp start*', 'az functionapp deployment source config-zip*')
    Assert-True ((Get-CallCount $result.Calls 'azd provision*') -eq 1) $case 'provisioned other than once.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns @('az webapp deploy*--restart true*', '*--no-state*')
    Assert-True ($result.Estate.web.state -eq 'Running' -and $result.Estate.web.sourceSha -eq $lostSha) $case 'did not leave the Web App Running at the release.' $result.Diagnostic

    # The same line run again with the site already Stopped (the first run
    # failed after the stop): it is not stopped again, and the run goes on.
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments $executeLost -Estate (New-Estate -NewSha $lostSha -WebState 'Stopped' -WebServing $false) -MigrationHead $lostArtifacts.MigrationIdentity
    $case = 'Normal route resumed with the Web App stopped for a dropped setting'
    Assert-True ($result.Output.Contains('WEBSITE_RUN_FROM_PACKAGE')) $case 'did not reach the full smoke.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Resuming: the Web App is already Stopped; it is not stopped again.')) $case 'did not report the resumed stop.' $result.Diagnostic
    Assert-Order -Result $result -Case $case -Patterns @('az webapp deploy*--restart false*', 'azd provision*', 'az webapp start*')
    Assert-NoCall -Result $result -Case $case -Patterns @('az webapp stop*', 'az webapp deploy*--restart true*')
    Assert-True ($result.Estate.web.state -eq 'Running' -and $result.Estate.web.sourceSha -eq $lostSha) $case 'did not leave the Web App Running at the release.' $result.Diagnostic

    $brokenSmokeWebRef = @(@{
        name = 'Box__ClientSecret'
        properties = @{ status = 'AccessToKeyVaultDenied'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'box-client-secret'; details = 'Access denied.' }
    })
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments $executeLost `
        -Estate (New-Estate -NewSha $lostSha -WebKeyVaultReferences $brokenSmokeWebRef) -MigrationHead $lostArtifacts.MigrationIdentity
    $case = 'Full smoke retrying and failing on an unresolved Web Key Vault reference'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Box__ClientSecret') -and $result.Output.Contains('box-client-secret') -and $result.Output.Contains('AccessToKeyVaultDenied')) $case 'did not report the unresolved reference in smoke.' $result.Diagnostic
    Assert-True ((Get-CallCount $result.Calls 'az rest*pegasus-prod-web-252ow37gij/config/configreferences/appsettings*') -eq 6) $case 'did not retry the smoke check 6 times.' $result.Diagnostic
    Assert-True (-not $result.Output.Contains('WEBSITE_RUN_FROM_PACKAGE')) $case 'passed the Key Vault reference check instead of stopping smoke.' $result.Diagnostic

    # A candidate dropping a broken live Key Vault reference is allowed through preflight on a provisioning release.
    $brokenDroppedRef = @(@{
        name = 'AutomationMcp__ClientSecret'
        properties = @{ status = 'AccessToKeyVaultDenied'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'automation-mcp-client-secret'; details = 'Managed identity lacks permission.' }
    })
    $kvTemplate = Get-Content -Raw -LiteralPath $fixtureTemplatePath
    $kvDroppedLine = [regex]::new("(?m)^[^\r\n]*name: 'AutomationMcp__ClientSecret'[^\r\n]*\r?\n").Match($kvTemplate, $kvTemplate.IndexOf('resource webApp', [StringComparison]::Ordinal))
    if (-not $kvDroppedLine.Success) { throw 'The fixture template has no AutomationMcp__ClientSecret line to drop.' }
    Set-Content -LiteralPath $fixtureTemplatePath -Value $kvTemplate.Remove($kvDroppedLine.Index, $kvDroppedLine.Length) -NoNewline
    & git -C $fixture.Work @($fixture.Git) commit --quiet -am 'infra: drop AutomationMcp__ClientSecret'
    & git -C $fixture.Work push --quiet origin dev
    if ($LASTEXITCODE -ne 0) { throw 'Unable to push the fixture commit that drops a Key Vault reference.' }
    $droppedKvSha = (& git -C $fixture.Work rev-parse HEAD).Trim()

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') `
        -Estate (New-Estate -NewSha $droppedKvSha -WebKeyVaultReferences $brokenDroppedRef) -MigrationHead $identity
    $case = 'Preflight ignoring an unresolved live Key Vault reference dropped by candidate'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass when candidate provision drops the broken reference.' $result.Diagnostic
    Assert-True ($result.Output.Contains('1 dropped by candidate ignored')) $case 'did not note the ignored dropped reference.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes

    # A reference seen only under the APPSETTING_ prefix may be a setting really named that way, so it is never read as dropped.
    $droppedRefWithPrefixedOnly = @($brokenDroppedRef) + @(@{
        name = 'APPSETTING_Custom__Secret'
        properties = @{ status = 'AccessToKeyVaultDenied'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'custom-secret'; details = 'Managed identity lacks permission.' }
    })
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') `
        -Estate (New-Estate -NewSha $droppedKvSha -WebKeyVaultReferences $droppedRefWithPrefixedOnly) -MigrationHead $identity
    $case = 'Preflight refusing an unresolved live Key Vault reference seen only under the APPSETTING_ prefix'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail: a prefixed-only reference is not dropped by the candidate.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Custom__Secret') -and $result.Output.Contains('custom-secret')) $case 'did not name the prefixed-only reference.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes

    # Retiring classifier from main.bicep and classifier.bicep while live ignores dropped classifier refs cleanly.
    $mainBicepPath = Join-Path $fixture.Work 'infra/main.bicep'
    $mainBicep = Get-Content -Raw -LiteralPath $mainBicepPath
    $cleanedMain = [regex]::Replace($mainBicep, "(?ms)^module classifier\b.*?\n\}\r?\n", '')
    Set-Content -LiteralPath $mainBicepPath -Value $cleanedMain -NoNewline
    $classifierTemplatePath = Join-Path $fixture.Work 'infra/modules/classifier.bicep'
    Set-Content -LiteralPath $classifierTemplatePath -Value '// retired' -Encoding ascii
    & git -C $fixture.Work @($fixture.Git) commit --quiet -am 'infra: retire classifierApp module and resource'
    & git -C $fixture.Work push --quiet origin dev
    if ($LASTEXITCODE -ne 0) { throw 'Unable to push the fixture commit that retires classifier.' }
    $retiredClassifierSha = (& git -C $fixture.Work rev-parse HEAD).Trim()

    $brokenClassifierRef = @(@{
        name = 'ANTHROPIC_API_KEY'
        properties = @{ status = 'AccessToKeyVaultDenied'; vaultName = 'pegasusprodkv252ow37g'; secretName = 'anthropic-api-key'; details = 'Denied.' }
    })
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') `
        -Estate (New-Estate -NewSha $retiredClassifierSha -ClassifierKeyVaultReferences $brokenClassifierRef) -MigrationHead $identity
    $case = 'Preflight when classifier module is retired from candidate templates'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass without crashing on an empty template secret array.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Key Vault references (live pegasus-prod-classifier-252ow37gij): 0 resolved; 1 dropped by candidate ignored.')) $case 'did not ignore the dropped classifier reference.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Key Vault secret grants (pegasus-prod-classifier-252ow37gij / pegasus-prod-classifier-id-252ow37gij): 0 referenced secret(s) enabled with exact-scope Key Vault Secrets User.')) $case 'did not report 0 classifier secrets.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes

    # Unparseable active site resource fails closed rather than ignoring live references or skipping grants.
    $unparseablePlatform = (Get-Content -Raw -LiteralPath $fixtureTemplatePath).Replace('resource webApp ', 'resource webAppRenamed ')
    Set-Content -LiteralPath $fixtureTemplatePath -Value $unparseablePlatform -NoNewline
    & git -C $fixture.Work @($fixture.Git) commit --quiet -am 'infra: rename webApp resource so parser misses it'
    & git -C $fixture.Work push --quiet origin dev
    if ($LASTEXITCODE -ne 0) { throw 'Unable to push the fixture commit with an unparseable webApp resource.' }
    $unparseableSha = (& git -C $fixture.Work rev-parse HEAD).Trim()

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') `
        -Estate (New-Estate -NewSha $unparseableSha -WebKeyVaultReferences $brokenDroppedRef) -MigrationHead $identity
    $case = 'Preflight fails closed when an active site resource cannot be parsed'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail closed instead of dropping all settings.' $result.Diagnostic
    Assert-True ($result.Output.Contains("Unable to parse appSettings for 'webApp'")) $case 'did not name the unparsed resource.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes

    # A completed release removes its worktree itself (Complete-Release).
    if (Test-Path -LiteralPath $worktree) { & git -C $fixture.Work worktree remove --force $worktree }
    # The last case ran a child pwsh that exited non-zero by design; the
    # script's own exit code is its verdict.
    $global:LASTEXITCODE = 0

    Write-Output "Release validation behaviour tests passed ($script:caseIndex isolated runs)."
}
finally {
    if (Test-Path -LiteralPath $root) {
        $resolvedRoot = [IO.Path]::GetFullPath($root)
        $temporaryRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\', '/')
        if ((Split-Path $resolvedRoot -Parent) -ne $temporaryRoot -or
            (Split-Path $resolvedRoot -Leaf) -notmatch '^pegasus-release-validation-[0-9a-f]{32}$') {
            throw "Refusing to remove unexpected directory '$resolvedRoot'."
        }
        Remove-Item -LiteralPath $resolvedRoot -Recurse -Force
    }
}
