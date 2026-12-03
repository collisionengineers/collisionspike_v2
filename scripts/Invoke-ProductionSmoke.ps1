[CmdletBinding(DefaultParameterSetName = 'WebAndWorker')]
param(
    [Parameter(Mandatory, ParameterSetName = 'WebAndWorker')]
    [ValidatePattern('^https://')]
    [uri] $BaseUri,

    [Parameter(Mandatory, ParameterSetName = 'WebAndWorker')]
    [ValidatePattern('^[0-9a-f]{40}$')]
    [string] $ExpectedSourceRevision,

    [Parameter(Mandatory, ParameterSetName = 'WebAndWorker')]
    [string] $ExpectedVersion,

    # SHA-256 of the approved web.zip from the release manifest. When the
    # deployed package can be read back through Kudu it is compared; when it
    # cannot, the script says so rather than claiming byte verification.
    [Parameter(ParameterSetName = 'WebAndWorker')]
    [ValidatePattern('^[0-9a-fA-F]{64}$')]
    [string] $ExpectedWebPackageSha256,

    [Parameter(Mandatory)]
    [ValidatePattern('^rg-pegasus-prod$')]
    [string] $ResourceGroupName,

    [Parameter(Mandatory)]
    [ValidateSet('e6076573-23a5-46a8-acef-7e22d264e5db')]
    [string] $SubscriptionId,

    [Parameter(Mandatory)]
    [ValidateSet('disabled', 'approved-live-worker')]
    [string] $ExpectedWorkerActivation,

    # The release route's classifier Function App state: Stopped before
    # destructive SQL, Running after activation. An absent app passes.
    [ValidateSet('Running', 'Stopped')]
    [string] $ExpectedClassifierState,

    [Parameter(Mandatory, ParameterSetName = 'WorkerOnly')]
    [switch] $WorkerOnly,

    [Parameter(ParameterSetName = 'WorkerOnly')]
    [switch] $ActivationOnly,

    [ValidateRange(0, 60)]
    [int] $KeyVaultPollSeconds = 10
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'PegasusPlatform.ps1')
$expectedWorkerSettings = @(Get-PegasusWorkerDisabledSettingNames)
$workerAppName = 'pegasus-prod-worker-252ow37gij'
$webAppName = 'pegasus-prod-web-252ow37gij'
$classifierAppName = 'pegasus-prod-classifier-252ow37gij'

function Assert-SiteKeyVaultReferencesResolved {
    param([Parameter(Mandatory)][string] $AppName)
    $maxAttempts = 6
    for ($attempt = 1; $attempt -le $maxAttempts; $attempt++) {
        $refs = @(Get-PegasusLiveKeyVaultReferences -SubscriptionId $SubscriptionId -ResourceGroupName $ResourceGroupName -AppName $AppName)
        $unresolved = @($refs | Where-Object { $_.Status -cne 'Resolved' })
        if ($unresolved.Count -eq 0) {
            Write-Output "Key Vault reference smoke passed ($AppName`: $($refs.Count) resolved)."
            return
        }
        if ($attempt -eq $maxAttempts) {
            $details = @($unresolved | ForEach-Object { Format-PegasusKeyVaultReferenceIssue $_ })
            throw "Key Vault reference smoke failed for ${AppName}: $($details -join '; ')."
        }
        if ($KeyVaultPollSeconds -gt 0) { Start-Sleep -Seconds $KeyVaultPollSeconds }
    }
}

$settingsJson = (& az functionapp config appsettings list `
    --subscription $SubscriptionId `
    --resource-group $ResourceGroupName `
    --name $workerAppName `
    --query "[?starts_with(name, 'AzureWebJobs.') && ends_with(name, '.Disabled')].{name:name,value:value}" `
    --output json) -join "`n"
if ($LASTEXITCODE -ne 0) {
    throw "Unable to read Worker app settings from $ResourceGroupName/$workerAppName."
}

$workerSettings = @($settingsJson | ConvertFrom-Json)
if ($workerSettings.Count -eq 0) {
    throw 'The live Worker has no AzureWebJobs settings to validate.'
}

$expectedNames = [Collections.Generic.HashSet[string]]::new(
    [StringComparer]::Ordinal
)
foreach ($expectedName in $expectedWorkerSettings) {
    [void]$expectedNames.Add($expectedName)
}
$actualNames = [Collections.Generic.HashSet[string]]::new(
    [StringComparer]::Ordinal
)
$censusIsExact = $workerSettings.Count -eq $expectedWorkerSettings.Count
foreach ($setting in $workerSettings) {
    $nameProperty = $setting.PSObject.Properties['name']
    if ($null -eq $nameProperty) {
        $censusIsExact = $false
        continue
    }

    $name = [string]$nameProperty.Value
    if (-not $expectedNames.Contains($name) -or -not $actualNames.Add($name)) {
        $censusIsExact = $false
    }
}
foreach ($expectedName in $expectedWorkerSettings) {
    if (-not $actualNames.Contains($expectedName)) {
        $censusIsExact = $false
    }
}
if (-not $ActivationOnly -and -not $censusIsExact) {
    throw 'The live Worker disabled-setting census differs from the exact five-function release contract.'
}

$expectedDisabledValue = if ($ExpectedWorkerActivation -eq 'approved-live-worker') {
    'false'
}
else {
    'true'
}
$valuesAreExact = $true
foreach ($setting in $workerSettings) {
    $valueProperty = $setting.PSObject.Properties['value']
    if ($null -eq $valueProperty -or
        -not [StringComparer]::Ordinal.Equals(
            [string]$valueProperty.Value,
            $expectedDisabledValue
        )) {
        $valuesAreExact = $false
    }
}
if (-not $valuesAreExact) {
    throw "The live Worker settings do not match the intended '$ExpectedWorkerActivation' activation value."
}

Write-Output "Production Worker activation smoke passed ($ExpectedWorkerActivation)."
if (-not $ActivationOnly) {
    $recoverySchedule = (& az functionapp config appsettings list `
        --subscription $SubscriptionId `
        --resource-group $ResourceGroupName `
        --name $workerAppName `
        --query "[?name == 'PendingWorkRecoverySchedule'].value | [0]" `
        --output tsv) -join "`n"
    if ($LASTEXITCODE -ne 0 -or
        -not [StringComparer]::Ordinal.Equals($recoverySchedule.Trim(), '0 * * * * *')) {
        throw 'The live PendingWorkRecoverySchedule is not configured to run once per minute.'
    }
    if ($ExpectedWorkerActivation -ceq 'approved-live-worker') {
        Assert-SiteKeyVaultReferencesResolved -AppName $workerAppName
    }
}

if (-not [string]::IsNullOrEmpty($ExpectedClassifierState)) {
    $classifierNames = @(& az functionapp list `
        --subscription $SubscriptionId `
        --resource-group $ResourceGroupName `
        --query "[?name=='$classifierAppName'].name" `
        --output tsv)
    if ($LASTEXITCODE -ne 0) {
        throw 'Unable to read whether the classifier Function App exists.'
    }
    if ($classifierNames -cnotcontains $classifierAppName) {
        Write-Output 'Classifier Function App absent; no state to check.'
    }
    else {
        # A Flex Consumption app reports no state through az functionapp show.
        $classifierState = ((& az resource show `
            --subscription $SubscriptionId `
            --resource-group $ResourceGroupName `
            --name $classifierAppName `
            --resource-type 'Microsoft.Web/sites' `
            --api-version 2024-04-01 `
            --query properties.state `
            --output tsv) -join '').Trim()
        if ($LASTEXITCODE -ne 0) {
            throw "Unable to read the classifier Function App state from $ResourceGroupName/$classifierAppName."
        }
        if ($classifierState -cne $ExpectedClassifierState) {
            throw "The classifier Function App state is '$classifierState', not $ExpectedClassifierState."
        }
        Write-Output "Classifier Function App state smoke passed ($ExpectedClassifierState)."
        if (-not $ActivationOnly -and $classifierState -ceq 'Running') {
            Assert-SiteKeyVaultReferencesResolved -AppName $classifierAppName
        }
    }
}

if ($WorkerOnly) {
    return
}

# Web is a code-deployed App Service Web App. Read the site back
# (read-only) and bind the smoke target to it before touching any endpoint.
$webSiteJson = (& az webapp show `
    --subscription $SubscriptionId `
    --resource-group $ResourceGroupName `
    --name $webAppName `
    --query '{state:state,stack:siteConfig.linuxFxVersion,defaultHostName:defaultHostName,hostNames:hostNames,enabledHostNames:enabledHostNames,httpsOnly:httpsOnly}' `
    --output json) -join "`n"
if ($LASTEXITCODE -ne 0) {
    throw "Unable to read the Web App $ResourceGroupName/$webAppName."
}
try { $webSite = $webSiteJson | ConvertFrom-Json }
catch { throw 'The Web App read-back was not valid JSON.' }
if ([string]$webSite.state -cne 'Running') {
    throw "The Web App state is '$($webSite.state)', not Running."
}
if ([string]$webSite.stack -cne 'DOTNETCORE|10.0') {
    throw "The Web App stack is '$($webSite.stack)', not DOTNETCORE|10.0."
}
if ($webSite.httpsOnly -ne $true) {
    throw 'The Web App is not HTTPS only.'
}
$acceptedHosts = @(@($webSite.hostNames) + @($webSite.defaultHostName) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
if (@($acceptedHosts | Where-Object { [string]$_ -ieq $BaseUri.Host }).Count -eq 0) {
    throw "The smoke target host '$($BaseUri.Host)' is not a hostname of the Web App ($($acceptedHosts -join ', '))."
}
Write-Output "Web App read-back passed: $webAppName is Running on $($webSite.stack) at $($webSite.defaultHostName)."
Assert-SiteKeyVaultReferencesResolved -AppName $webAppName

$runFromPackage = (& az webapp config appsettings list `
    --subscription $SubscriptionId `
    --resource-group $ResourceGroupName `
    --name $webAppName `
    --query "[?name == 'WEBSITE_RUN_FROM_PACKAGE'].value | [0]" `
    --output tsv) -join "`n"
if ($LASTEXITCODE -ne 0 -or $runFromPackage.Trim() -cne '1') {
    throw 'The Web App is not configured to run from the deployed package (WEBSITE_RUN_FROM_PACKAGE=1).'
}

# Guided photo capture is composition-gated; the smoke below checks
# whichever state the deployed setting names, so it is read back, not assumed.
$photoCaptureSetting = (& az webapp config appsettings list `
    --subscription $SubscriptionId `
    --resource-group $ResourceGroupName `
    --name $webAppName `
    --query "[?name == 'Features__PhotoCapture'].value | [0]" `
    --output tsv) -join "`n"
if ($LASTEXITCODE -ne 0) {
    throw 'Unable to read the Web App Features__PhotoCapture setting.'
}
$photoCaptureEnabled = $photoCaptureSetting.Trim() -ieq 'true'

# Deployment record (read-only ARM view of the Kudu deployment log). Status 4
# is Kudu's Success. The record binds the site to the last zip deployment; it
# does not carry the zip hash.
$deploymentsJson = (& az rest --method get `
    --url "https://management.azure.com/subscriptions/$SubscriptionId/resourceGroups/$ResourceGroupName/providers/Microsoft.Web/sites/$webAppName/deployments?api-version=2024-04-01" `
    --output json) -join "`n"
if ($LASTEXITCODE -ne 0) {
    throw "Unable to read the Web App deployment records for $webAppName."
}
$activeDeployment = $null
try {
    $deploymentRecords = @(($deploymentsJson | ConvertFrom-Json).value)
    $activeDeployment = @($deploymentRecords | Where-Object { $_.properties.active -eq $true } | Select-Object -First 1)
}
catch { throw 'The Web App deployment record read-back was not valid JSON.' }
if ($activeDeployment.Count -eq 1) {
    $record = $activeDeployment[0]
    if ([int]$record.properties.status -ne 4) {
        throw "The active Web App deployment $($record.name) has status $($record.properties.status), not Success (4)."
    }
    Write-Output "Web App deployment record: $($record.name) succeeded at $($record.properties.end_time) ($($record.properties.deployer))."
}
else {
    Write-Output 'Web App deployment record: none marked active was returned; the running bytes are proved only by /diagnostics/version below.'
}

# Deployed package bytes. Run-from-package keeps the uploaded zip under
# /home/data/SitePackages and names the active one in packagename.txt. Kudu
# accepts the caller's Entra token (basic publishing credentials are off).
# Nothing else read-only exposes the zip hash, so this is best effort and says
# which outcome occurred.
if (-not [string]::IsNullOrWhiteSpace($ExpectedWebPackageSha256)) {
    $scmHost = @($webSite.enabledHostNames | Where-Object { [string]$_ -like '*.scm.azurewebsites.net' } | Select-Object -First 1)
    $packageVerified = $false
    $packageDetail = 'no SCM hostname was reported for the Web App'
    if ($scmHost.Count -eq 1) {
        $packageName = (& az rest --method get `
            --resource 'https://management.azure.com/' `
            --url "https://$($scmHost[0])/api/vfs/data/SitePackages/packagename.txt" 2>$null) -join ''
        if ($LASTEXITCODE -eq 0 -and $packageName.Trim() -match '^[A-Za-z0-9._-]+\.zip$') {
            $packageName = $packageName.Trim()
            $downloadPath = Join-Path ([IO.Path]::GetTempPath()) ("pegasus-deployed-web-" + [guid]::NewGuid().ToString('N') + '.zip')
            try {
                & az rest --method get `
                    --resource 'https://management.azure.com/' `
                    --url "https://$($scmHost[0])/api/vfs/data/SitePackages/$packageName" `
                    --output-file $downloadPath 2>$null | Out-Null
                if ($LASTEXITCODE -eq 0 -and (Test-Path -LiteralPath $downloadPath -PathType Leaf)) {
                    $deployedHash = (Get-FileHash -LiteralPath $downloadPath -Algorithm SHA256).Hash
                    if (-not $deployedHash.Equals($ExpectedWebPackageSha256, [StringComparison]::OrdinalIgnoreCase)) {
                        throw "The deployed package $packageName has SHA-256 $deployedHash; the approved web.zip is $($ExpectedWebPackageSha256.ToUpperInvariant())."
                    }
                    $packageVerified = $true
                    $packageDetail = "$packageName SHA-256 equals the approved web.zip"
                }
                else {
                    $packageDetail = "the active package $packageName could not be downloaded through Kudu"
                }
            }
            finally {
                Remove-Item -LiteralPath $downloadPath -Force -ErrorAction SilentlyContinue
            }
        }
        else {
            $packageDetail = 'Kudu did not return packagename.txt (token, permission or path)'
        }
    }
    if ($packageVerified) {
        Write-Output "Deployed Web package bytes verified: $packageDetail."
    }
    else {
        Write-Output "Deployed Web package bytes NOT verified: $packageDetail. The running bytes are proved only by /diagnostics/version below."
    }
}
else {
    Write-Output 'Deployed Web package bytes NOT verified: no -ExpectedWebPackageSha256 was supplied. The running bytes are proved only by /diagnostics/version below.'
}

# Inbox intake liveness (MAIL-019). Releases 33 and 34 passed every gate above
# while no Graph subscription existed and no inbound poll ran, because a
# setting readback proves configuration, not that the recovery timer did its
# job. This reads the live rows (read-only, same access-token pattern as
# Invoke-AzureDatabaseBootstrap.ps1) and fails when an intake mailbox is
# approved but never activated (the release-33 defect), when no unexpired
# Active subscription exists, or when the newest completed poll is older than
# three recovery intervals (15 min, RetainedMail.StaleAfter) — one interval of
# grace is expected right after a deploy.
if (-not (Get-Command Invoke-Sqlcmd -ErrorAction SilentlyContinue)) {
    throw 'The SqlServer PowerShell module is required for the inbox intake liveness smoke.'
}
$accessToken = (& az account get-access-token --resource https://database.windows.net/ --query accessToken --output tsv).Trim()
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($accessToken)) {
    throw 'Unable to obtain an Azure SQL access token from the approved Azure CLI identity.'
}
$intake = Invoke-Sqlcmd `
    -ServerInstance 'tcp:pegasus-prod-sql-252ow37gij.database.windows.net,1433' `
    -Database 'pegasus' `
    -AccessToken $accessToken `
    -AbortOnError `
    -ErrorAction Stop `
    -Query @'
SET NOCOUNT ON;
SELECT
    (SELECT COUNT(*) FROM ApprovedMailboxes
     WHERE State = N'Approved' AND AllowIncoming = 1 AND ActivatedAtUtc IS NULL) AS UnactivatedIntakeMailboxes,
    (SELECT COUNT(*) FROM ApprovedMailboxSubscriptions
     WHERE LifecycleState = N'Active' AND ExpiresAtUtc > SYSDATETIMEOFFSET()) AS ActiveSubscriptions,
    (SELECT MIN(ExpiresAtUtc) FROM ApprovedMailboxSubscriptions
     WHERE LifecycleState = N'Active' AND ExpiresAtUtc > SYSDATETIMEOFFSET()) AS EarliestSubscriptionExpiryUtc,
    (SELECT MAX(LastCompletedAtUtc) FROM ApprovedInboxPollStates) AS LastPollCompletedAtUtc,
    SYSDATETIMEOFFSET() AS DatabaseNowUtc;
'@
if ([int]$intake.UnactivatedIntakeMailboxes -ne 0) {
    throw "$($intake.UnactivatedIntakeMailboxes) approved intake mailbox(es) have no ActivatedAtUtc: inbound intake never started."
}
if ([int]$intake.ActiveSubscriptions -eq 0) {
    throw 'No unexpired Active row exists in ApprovedMailboxSubscriptions: the Graph webhook has no subscription.'
}
if ($intake.LastPollCompletedAtUtc -is [DBNull]) {
    throw 'No inbound poll has ever completed (ApprovedInboxPollStates.LastCompletedAtUtc is NULL).'
}
$pollAge = [DateTimeOffset]$intake.DatabaseNowUtc - [DateTimeOffset]$intake.LastPollCompletedAtUtc
if ($pollAge -gt [TimeSpan]::FromMinutes(15)) {
    throw "The newest inbound poll completed $([int]$pollAge.TotalMinutes) minutes ago; the recovery timer is not running."
}
Write-Output "Inbox intake liveness smoke passed (last poll $(([DateTimeOffset]$intake.LastPollCompletedAtUtc).ToString('u')), subscription expires $(([DateTimeOffset]$intake.EarliestSubscriptionExpiryUtc).ToString('u')))."

# Redirects must surface raw: with auto-redirect on, the anonymous-denial
# check would follow the sign-in redirect and mistake the login page's 200
# for anonymous access (it only "passed" before release 3 because the
# broken http:// redirect could not be followed from https).
$handler = [Net.Http.HttpClientHandler]::new()
$handler.AllowAutoRedirect = $false
$client = [Net.Http.HttpClient]::new($handler)
$client.Timeout = [TimeSpan]::FromSeconds(30)
try {
    foreach ($path in @('health/live', 'health/ready')) {
        $response = $client.GetAsync([uri]::new($BaseUri, $path)).GetAwaiter().GetResult()
        if (-not $response.IsSuccessStatusCode) { throw "$path returned $([int]$response.StatusCode)." }
    }
    $version = $client.GetStringAsync([uri]::new($BaseUri, 'diagnostics/version')).GetAwaiter().GetResult() | ConvertFrom-Json
    if ($version.sourceSha -ne $ExpectedSourceRevision -or $version.version -ne $ExpectedVersion) {
        throw 'The deployed version endpoint does not match the immutable release manifest.'
    }
    $validationToken = 'pegasus-release-validation'
    $graphValidation = $client.PostAsync(
        [uri]::new($BaseUri, "hooks/microsoft-graph/mail?validationToken=$validationToken"),
        [Net.Http.StringContent]::new('')).GetAwaiter().GetResult()
    $graphValidationBody = $graphValidation.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    if (-not $graphValidation.IsSuccessStatusCode -or $graphValidationBody -cne $validationToken) {
        throw 'The Microsoft Graph webhook validation handshake is not active on the deployed Web revision.'
    }
    $anonymous = $client.GetAsync([uri]::new($BaseUri, 'Cases')).GetAwaiter().GetResult()
    if ($anonymous.StatusCode -notin @([Net.HttpStatusCode]::Redirect, [Net.HttpStatusCode]::Unauthorized, [Net.HttpStatusCode]::Forbidden)) {
        throw "The authenticated Cases surface was anonymously accessible ($([int]$anonymous.StatusCode))."
    }
    if ($anonymous.StatusCode -eq [Net.HttpStatusCode]::Redirect -and $anonymous.Headers.Location.Scheme -ne 'https') {
        throw "The sign-in redirect downgraded to $($anonymous.Headers.Location.Scheme) (forwarded headers are not applied)."
    }
    # The security headers are added only outside Development, so no test in the
    # suite ever sees them and a wrong value reaches production green. That is
    # exactly how frame-ancestors 'none' shipped and silently blocked the
    # same-origin PDF preview. Asserted here because here is the only
    # place the real header exists.
    $csp = ($anonymous.Headers.GetValues('Content-Security-Policy') | Select-Object -First 1)
    if (-not $csp) { throw 'The deployed response carries no Content-Security-Policy header.' }
    foreach ($directive in @("default-src 'self'", "object-src 'none'", "base-uri 'self'", "frame-ancestors 'self'")) {
        if ($csp -notlike "*$directive*") {
            throw "The deployed Content-Security-Policy is missing ""$directive"": $csp"
        }
    }

    # Guided photo capture's public surface, write-free: a
    # well-shaped random token reaches the store and finds nothing, so the
    # page answers the one "no longer active" 404 with the capture headers and
    # no cookie, and the API answers a problem 404. With the flag off, the
    # gate answers 404 before routing.
    $randomBytes = [byte[]]::new(32)
    [Security.Cryptography.RandomNumberGenerator]::Fill($randomBytes)
    $randomToken = [Convert]::ToBase64String($randomBytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
    if ($photoCaptureEnabled) {
        $capturePage = $client.GetAsync([uri]::new($BaseUri, "c/$randomToken")).GetAwaiter().GetResult()
        if ($capturePage.StatusCode -ne [Net.HttpStatusCode]::NotFound) {
            throw "An unknown photo link returned $([int]$capturePage.StatusCode), not 404."
        }
        if ($capturePage.Content.Headers.ContentType.MediaType -cne 'text/html') {
            throw "An unknown photo link answered $($capturePage.Content.Headers.ContentType), not text/html."
        }
        $captureCsp = ($capturePage.Headers.GetValues('Content-Security-Policy') | Select-Object -First 1)
        if ($captureCsp -notlike "*frame-ancestors 'none'*") {
            throw "The capture page's Content-Security-Policy does not refuse framing: $captureCsp"
        }
        $referrerPolicy = ($capturePage.Headers.GetValues('Referrer-Policy') | Select-Object -First 1)
        if ($referrerPolicy -cne 'no-referrer') {
            throw "The capture page's Referrer-Policy is '$referrerPolicy', not no-referrer."
        }
        $permissionsPolicy = ($capturePage.Headers.GetValues('Permissions-Policy') | Select-Object -First 1)
        if ($permissionsPolicy -notlike '*camera=(self)*') {
            throw "The capture page's Permissions-Policy does not admit its own camera: $permissionsPolicy"
        }
        if ([string]$capturePage.Headers.CacheControl -cne 'no-store') {
            throw "The capture page's Cache-Control is '$($capturePage.Headers.CacheControl)', not no-store."
        }
        if ($capturePage.Headers.Contains('Set-Cookie')) {
            throw 'The capture page set a cookie.'
        }
        $contextRequest = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Get, [uri]::new($BaseUri, 'capture/api/v1/context'))
        $contextRequest.Headers.Add('X-Capture-Link', "c.$randomToken")
        $captureContext = $client.SendAsync($contextRequest).GetAwaiter().GetResult()
        if ($captureContext.StatusCode -ne [Net.HttpStatusCode]::NotFound -or
            $captureContext.Content.Headers.ContentType.MediaType -cne 'application/problem+json') {
            throw "An unknown capture credential answered $([int]$captureContext.StatusCode) $($captureContext.Content.Headers.ContentType), not a 404 problem."
        }
        Write-Output 'Photo capture smoke passed (an unknown link answers the designed 404 with the capture headers).'
    }
    else {
        $capturePage = $client.GetAsync([uri]::new($BaseUri, 'c/x')).GetAwaiter().GetResult()
        if ($capturePage.StatusCode -ne [Net.HttpStatusCode]::NotFound) {
            throw "With photo capture off, /c/x returned $([int]$capturePage.StatusCode), not 404."
        }
        Write-Output 'Photo capture smoke passed (off: the surface answers 404).'
    }

    Write-Output 'Production smoke passed.'
}
finally {
    $client.Dispose()
}
