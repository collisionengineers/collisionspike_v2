# Shared platform abstraction for Pegasus repository scripts.
#
# Dot-source this file; it defines functions and performs no other work:
#   . (Join-Path $PSScriptRoot 'PegasusPlatform.ps1')
#
# Pegasus supports one platform per workstation: Windows with PowerShell 7, or
# Linux with PowerShell 7. Every function here resolves the current platform and
# refuses an unsupported one rather than degrading silently.
#
# This file is deliberately a .ps1 rather than a .psm1 so callers dot-source it
# without a module path or import step.

# Deliberately no Set-StrictMode here. This file is dot-sourced, so any strict
# mode it set would apply to the whole calling script and change the behaviour
# of code it does not own.

$script:PegasusDatabaseImage =
    'mcr.microsoft.com/mssql/server@sha256:ba4c8329f48fb8f02e1416be6a930ebfd71268caee78aa985f3af4315e457c89'
$script:PegasusDatabaseMemoryLimitMb = 2048

# ---------------------------------------------------------------------------
# Platform
# ---------------------------------------------------------------------------

function Get-PegasusPlatform {
    <#
        .SYNOPSIS
        Resolves the supported platform, or throws on an unsupported one.
    #>
    if ($IsWindows) {
        return [pscustomobject]@{
            Kind = 'Windows'
            IsWindows = $true
            IsLinux = $false
        }
    }

    if ($IsLinux) {
        return [pscustomobject]@{
            Kind = 'Linux'
            IsWindows = $false
            IsLinux = $true
        }
    }

    $described = if ($IsMacOS) { 'macOS' } else { 'this operating system' }
    throw "Pegasus supports Windows and Linux with PowerShell 7. It does not support $described."
}

function Test-PegasusMigrationSource {
    # A migration source is named yyyyMMddHHmmss_Name.cs; its Designer file,
    # the model snapshot and any other file beside them are not.
    param([Parameter(Mandatory)][string] $Name)
    return $Name -match '^\d{14}_[A-Za-z0-9]+\.cs$'
}

function Get-PegasusMigrationIdentity {
    # The newest migration in the folder, by its timestamped file name: only a
    # migration source can name the release identity.
    param([Parameter(Mandatory)][string] $MigrationsDirectory)
    $migration = Get-ChildItem -LiteralPath $MigrationsDirectory -Filter '*.cs' -File |
        Where-Object { Test-PegasusMigrationSource -Name $_.Name } |
        Sort-Object Name |
        Select-Object -Last 1
    if (-not $migration) { throw "No migration source found under $MigrationsDirectory." }
    return $migration.BaseName
}

function Get-PegasusMigrationClass {
    <#
        .SYNOPSIS
        Classifies a migration source by the operations its Up method runs.

        .DESCRIPTION
        Returns Class, one of Additive, NonAdditive or Undetermined, and
        Operations, the operations that made it other than additive in the
        order Up first runs them (engineering#migrations; #1845).
        Only Up is read: a Down routinely drops what its Up added, and a
        forward-only Down throws. Comments and string literals are blanked
        first, so SQL text and a commented-out call are never read as an
        operation and a brace inside them never unbalances the body; SQL held
        in a constant outside Up is reached only through Up's Sql call.
        A Drop, Rename or AlterColumn is non-additive whatever else Up runs;
        Sql, and any operation not named below, cannot be classified by
        keyword and leaves the class Undetermined.
    #>
    param([Parameter(Mandatory)][string] $Path)

    # Adds a table, column, index, key, constraint, sequence, schema or rows.
    # DropIndex is here too: a DropIndex and CreateIndex pair that swaps an
    # index for its filtered form is additive.
    $additive = @(
        'AddCheckConstraint', 'AddColumn', 'AddForeignKey', 'AddPrimaryKey', 'AddUniqueConstraint',
        'CreateIndex', 'CreateSequence', 'CreateTable', 'DropIndex', 'EnsureSchema', 'InsertData')
    # Drops, renames or may narrow: an AlterColumn's name cannot tell a
    # narrowing from a widening.
    $nonAdditive = @(
        'AlterColumn', 'DropCheckConstraint', 'DropColumn', 'DropForeignKey', 'DropPrimaryKey',
        'DropSchema', 'DropSequence', 'DropTable', 'DropUniqueConstraint',
        'RenameColumn', 'RenameIndex', 'RenameSequence', 'RenameTable')

    $source = Get-Content -LiteralPath $Path -Raw
    if ($null -eq $source) { $source = '' }
    # Comments, then raw ("""), verbatim (@", $@, @$), regular and character
    # literals; each becomes one space.
    $literal = '//[^\r\n]*|/\*[\s\S]*?\*/|(?<quotes>"{3,})[\s\S]*?\k<quotes>|(?:@\$*|\$+@)"(?:[^"]|"")*"|"(?:[^"\\\r\n]|\\.)*"|''(?:[^''\\\r\n]|\\.)+'''
    $code = [regex]::Replace($source, $literal, ' ')

    $signatures = [regex]::Matches($code, '\bvoid\s+Up\s*\(\s*MigrationBuilder\s+(?<builder>[A-Za-z_]\w*)\s*\)')
    if ($signatures.Count -ne 1) {
        throw "$Path has no single Up(MigrationBuilder) method to classify."
    }
    $signature = $signatures[0]
    $bodyStart = $signature.Index + $signature.Length
    # A block body ends at its matching brace; an expression body (=> ...;) at
    # the first semicolon outside parentheses, brackets and braces.
    $block = [regex]::new('\G\s*\{(?>[^{}]+|(?<open>\{)|(?<-open>\}))*(?(open)(?!))\}')
    $expression = [regex]::new('\G\s*=>(?>[^;(){}\[\]]+|(?<open>[({\[])|(?<-open>[)}\]])|(?(open);|(?!)))*(?(open)(?!));')
    $body = $block.Match($code, $bodyStart)
    if (-not $body.Success) { $body = $expression.Match($code, $bodyStart) }
    if (-not $body.Success) {
        throw "$Path has an Up method whose body cannot be read."
    }

    # Every call on the builder, with or without a type argument
    # (AddColumn<string>(...)), including calls inside a loop or a condition.
    $builder = [regex]::Escape($signature.Groups['builder'].Value)
    $calls = [regex]::Matches($body.Value, "\b$builder\s*\.\s*(?<operation>[A-Za-z_]\w*)\s*(?:<[^<>()]*>\s*)?\(")
    $class = 'Additive'
    $operations = [Collections.Generic.List[string]]::new()
    foreach ($call in $calls) {
        $operation = $call.Groups['operation'].Value
        if ($operation -cin $additive -or $operations.Contains($operation)) { continue }
        $operations.Add($operation)
        if ($operation -cin $nonAdditive) { $class = 'NonAdditive' }
        elseif ($class -ne 'NonAdditive') { $class = 'Undetermined' }
    }

    return [pscustomobject]@{
        Class = $class
        Operations = [string[]] $operations.ToArray()
    }
}

function Get-PegasusMigrationBundle {
    # The migration runs on the release workstation; deployed hosts stay Linux.
    $platform = Get-PegasusPlatform
    if ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne
        [Runtime.InteropServices.Architecture]::X64) {
        throw 'Release artifacts require a Windows x64 or Linux x64 workstation.'
    }

    return [pscustomobject]@{
        RuntimeIdentifier = if ($platform.IsWindows) { 'win-x64' } else { 'linux-x64' }
        Name = if ($platform.IsWindows) { 'efbundle.exe' } else { 'efbundle' }
        IsLinux = $platform.IsLinux
    }
}

function Test-PegasusArtifactManifest {
    <#
        .SYNOPSIS
        Validates a release manifest and the artifacts beside it, or throws.

        .DESCRIPTION
        Checks the schema-3 manifest identity, that exactly the Web ZIP, Worker
        ZIP, classifier ZIP and this workstation's migration bundle are present
        with matching size and SHA-256, that each ZIP has its required root
        entries, and that a Linux migration bundle is executable. Never shells out (no
        image tooling is part of the release).
    #>
    param([Parameter(Mandatory)][string] $Path)

    function Assert-ZipRoot {
        param(
            [Parameter(Mandatory)][string] $ArchivePath,
            [Parameter(Mandatory)][string] $RequiredRoot
        )

        $archive = [IO.Compression.ZipFile]::OpenRead($ArchivePath)
        try {
            $hasRequiredRoot = @(
                $archive.Entries | Where-Object {
                    $_.FullName.StartsWith($RequiredRoot, [StringComparison]::Ordinal)
                }
            ).Count -gt 0
            if (-not $hasRequiredRoot) {
                throw "$(Split-Path -Leaf $ArchivePath) must contain $RequiredRoot at its root."
            }
        }
        finally {
            $archive.Dispose()
        }
    }

    function Assert-ZipRootFile {
        param(
            [Parameter(Mandatory)][string] $ArchivePath,
            [Parameter(Mandatory)][string] $RequiredFile
        )

        # App Service run-from-package mounts the zip root as the site root, so
        # the entry must be exactly the file name: no directory prefix.
        $archive = [IO.Compression.ZipFile]::OpenRead($ArchivePath)
        try {
            $hasRequiredFile = @(
                $archive.Entries | Where-Object {
                    [StringComparer]::Ordinal.Equals($_.FullName, $RequiredFile)
                }
            ).Count -eq 1
            if (-not $hasRequiredFile) {
                throw "$(Split-Path -Leaf $ArchivePath) must contain $RequiredFile at its root."
            }
        }
        finally {
            $archive.Dispose()
        }
    }

    $resolvedManifest = Resolve-Path -LiteralPath $Path
    $manifest = Get-Content -LiteralPath $resolvedManifest -Raw | ConvertFrom-Json
    if ($manifest.schemaVersion -ne 3) {
        throw 'The release manifest schemaVersion must be 3.'
    }
    if ($manifest.sourceRevision -notmatch '^[0-9a-f]{40}$') {
        throw 'The release manifest sourceRevision must be an exact Git SHA.'
    }
    if ($manifest.sourceStatus -ne 'clean') {
        throw 'The release manifest must record a clean source status.'
    }
    if (-not $manifest.artifacts -or $manifest.artifacts.Count -ne 4) {
        throw 'The release manifest must contain exactly the Web ZIP, Worker ZIP, classifier ZIP, and migration bundle.'
    }

    $manifestDirectory = Split-Path -Parent $resolvedManifest
    $migrationBundle = Get-PegasusMigrationBundle
    if ($manifest.migrationRuntimeIdentifier -cne $migrationBundle.RuntimeIdentifier -or
        $manifest.migrationBundleName -cne $migrationBundle.Name) {
        throw "The release manifest must carry $($migrationBundle.RuntimeIdentifier)/$($migrationBundle.Name) for this workstation."
    }
    $migrationBundleName = $migrationBundle.Name
    $requiredNames = @('web.zip', 'worker.zip', 'classifier.zip', $migrationBundleName)
    foreach ($name in $requiredNames) {
        $entry = @($manifest.artifacts | Where-Object name -eq $name)
        if ($entry.Count -ne 1) {
            throw "The release manifest must contain exactly one $name entry."
        }
        $artifactPath = Join-Path $manifestDirectory $name
        if (-not (Test-Path -LiteralPath $artifactPath -PathType Leaf)) {
            throw "Release artifact is missing: $artifactPath"
        }
        $file = Get-Item -LiteralPath $artifactPath
        $hash = (Get-FileHash -LiteralPath $artifactPath -Algorithm SHA256).Hash
        if ($file.Length -ne $entry[0].sizeBytes -or $hash -ne $entry[0].sha256) {
            throw "Release artifact identity mismatch: $name"
        }
    }

    if ($migrationBundle.IsLinux) {
        $migrationBundlePath = Join-Path $manifestDirectory $migrationBundleName
        $migrationBundleMode = [IO.File]::GetUnixFileMode($migrationBundlePath)
        if (($migrationBundleMode -band [IO.UnixFileMode]::UserExecute) -eq 0) {
            throw 'The Linux x64 migration bundle must be executable by its owner.'
        }
    }

    Assert-ZipRoot -ArchivePath (Join-Path $manifestDirectory 'worker.zip') -RequiredRoot '.azurefunctions/'
    # Web.zip is a framework-dependent ReadyToRun publish that App Service runs
    # from package on the platform DOTNETCORE|10.0 stack; the entry assembly and
    # its runtimeconfig must sit at the zip root.
    Assert-ZipRootFile -ArchivePath (Join-Path $manifestDirectory 'web.zip') -RequiredFile 'Pegasus.Web.dll'
    Assert-ZipRootFile -ArchivePath (Join-Path $manifestDirectory 'web.zip') -RequiredFile 'Pegasus.Web.runtimeconfig.json'
    # classifier.zip is the Node Functions app with its production node_modules;
    # the Agent SDK's Linux x64 native binary proves the modules target the host.
    Assert-ZipRootFile -ArchivePath (Join-Path $manifestDirectory 'classifier.zip') -RequiredFile 'host.json'
    Assert-ZipRootFile -ArchivePath (Join-Path $manifestDirectory 'classifier.zip') -RequiredFile 'package.json'
    Assert-ZipRootFile -ArchivePath (Join-Path $manifestDirectory 'classifier.zip') -RequiredFile (Get-PegasusClassifierNativeEntry)

    $webPackage = $manifest.PSObject.Properties['webPackage']
    if (
        $null -eq $webPackage -or
        $webPackage.Value.name -cne 'web.zip' -or
        $webPackage.Value.runtimeIdentifier -cne 'linux-x64' -or
        $webPackage.Value.selfContained -ne $false -or
        -not ($webPackage.Value.PSObject.Properties['readyToRun'] -and $webPackage.Value.readyToRun -eq $true) -or
        $webPackage.Value.hostStack -cne 'DOTNETCORE|10.0'
    ) {
        throw 'The release manifest Web package identity is incomplete or invalid.'
    }
}

function Get-PegasusClassifierNativeEntry {
    # The Claude Agent SDK runs this Linux x64 executable; the release ZIP marks
    # it executable and the manifest validator requires it.
    return 'node_modules/@anthropic-ai/claude-agent-sdk-linux-x64/claude'
}

function Get-PegasusWorkerDisabledSettingNames {
    <#
        .SYNOPSIS
        Returns the complete production Worker Disabled-setting census.

        .DESCRIPTION
        Bicep remains the deployment owner of these settings. Release validation
        and smoke use this one producer so their exact-name census cannot drift.
    #>
    return @(
        'AzureWebJobs.PendingWorkRecoveryFunction.Disabled',
        'AzureWebJobs.UnifiedWorkFunction.Disabled',
        'AzureWebJobs.UnifiedWorkPoisonFunction.Disabled',
        'AzureWebJobs.StagedArtifactReconciliationFunction.Disabled',
        'AzureWebJobs.SentEvidencePollFunction.Disabled'
    )
}

function Get-PegasusProvisionRequiredKeys {
    <#
        .SYNOPSIS
        Returns the azd environment keys a production provision requires.

        .DESCRIPTION
        One list for the release preflight, which refuses an incomplete
        environment before the approval request (#1931), and for the
        PreProvision gate of Test-AzureDeploymentPlan.ps1, which refuses it
        again before azd provision. The preflight adds to this list every key
        infra/main.parameters.json references without a default.
    #>
    return @(
        'AZURE_SUBSCRIPTION_ID',
        'AZURE_TENANT_ID',
        'AZURE_RESOURCE_GROUP',
        'WORKER_APP_NAME',
        'PEGASUS_WORKER_ACTIVATION',
        'BOX_HOLDING_FOLDER_ID',
        'AZURE_KEY_VAULT_NAME',
        'GITHUB_PROBLEM_REPORT_TOKEN_SECRET_URI',
        'GITHUB_PROBLEM_REPORT_REPOSITORY',
        'EXPERIAN_BASE_URI',
        'EXPERIAN_TOKEN_URI',
        'ANTHROPIC_API_KEY_SECRET_URI',
        'AUTOMATION_MCP_SIGNING_CERTIFICATE_SECRET_URIS',
        'AUTOMATION_MCP_ENCRYPTION_CERTIFICATE_SECRET_URIS'
    )
}

function Get-PegasusWebRequiredKeys {
    <#
        .SYNOPSIS
        The configuration keys the Web host refuses to start without under the
        Production runtime profile, read from the text of
        src/Pegasus.Web/Program.cs.

        .DESCRIPTION
        Program.cs is the one owner of the list: the loop whose body throws
        "<key> is required for the Production runtime profile.". The release
        route reads it at the live SHA to learn which settings the serving
        package cannot start without (#2165). An empty result means the
        loop was not found; the caller refuses instead of assuming none.
    #>
    param([Parameter(Mandatory)][AllowEmptyString()][string] $ProgramText)
    $loop = [regex]::Match($ProgramText,
        'foreach\s*\(\s*var\s+key\s+in\s+new\[\]\s*\{(?<keys>[^{}]*)\}\s*\)[\s\S]{0,300}?is required for the Production runtime profile')
    if (-not $loop.Success) { return @() }
    $keys = [regex]::Replace($loop.Groups['keys'].Value, '(?m)//.*$', '')
    return @([regex]::Matches($keys, '"([^"]+)"') | ForEach-Object { $_.Groups[1].Value })
}

function Get-PegasusSiteAppSettings {
    <#
        .SYNOPSIS
        A site resource's app settings as a Bicep module declares them:
        setting name to the value expression as written.
    #>
    param(
        [Parameter(Mandatory)][AllowEmptyString()][string] $TemplateText,
        [Parameter(Mandatory)][string] $ResourceName
    )
    $settings = [ordered]@{}
    $start = [regex]::Match($TemplateText, "(?m)^resource $([regex]::Escape($ResourceName))\b")
    if (-not $start.Success) { return $settings }
    $rest = $TemplateText.Substring($start.Index + $start.Length)
    $next = [regex]::Match($rest, '(?m)^resource\s')
    $resource = if ($next.Success) { $rest.Substring(0, $next.Index) } else { $rest }
    foreach ($entry in [regex]::Matches($resource, "(?m)^[ \t]*\{[ \t]*name:[ \t]*'([^']+)'[ \t]*,?[ \t]*value:[ \t]*(.*\S)[ \t]*\}[ \t]*\r?$")) {
        $settings[$entry.Groups[1].Value] = $entry.Groups[2].Value
    }
    return $settings
}

function Get-PegasusWebAppSettings {
    <#
        .SYNOPSIS
        The Web App's app settings as infra/modules/platform.bicep declares
        them: setting name to the value expression as written.

        .DESCRIPTION
        Read from the webApp resource alone, so a name the Worker also carries
        is the Web App's entry. A configuration key A:B is the setting A__B.
        An empty result means the resource or its settings were not found.
    #>
    param([Parameter(Mandatory)][AllowEmptyString()][string] $TemplateText)
    return Get-PegasusSiteAppSettings -TemplateText $TemplateText -ResourceName 'webApp'
}

function Get-PegasusSecretNameFromUri {
    <#
        .SYNOPSIS
        Parses an Azure Key Vault secret URI into vault name and secret name.
    #>
    param([Parameter(Mandatory)][AllowEmptyString()][string] $Uri)
    $parsed = $null
    if (-not [Uri]::TryCreate($Uri.Trim(), [UriKind]::Absolute, [ref]$parsed) -or
        $parsed.Scheme -ne 'https' -or
        -not $parsed.Host.EndsWith('.vault.azure.net', [StringComparison]::OrdinalIgnoreCase)) {
        return $null
    }
    $segments = @($parsed.AbsolutePath.Trim('/').Split('/', [StringSplitOptions]::RemoveEmptyEntries))
    if ($segments.Count -lt 2 -or $segments[0] -cne 'secrets') {
        return $null
    }
    return [pscustomobject]@{
        VaultName = $parsed.Host.Substring(0, $parsed.Host.Length - '.vault.azure.net'.Length)
        SecretName = $segments[1]
        SecretUri = $parsed.AbsoluteUri
    }
}

function Get-PegasusTemplateSecretReferences {
    <#
        .SYNOPSIS
        Extracts every Key Vault secret reference declared for a site in Bicep.
    #>
    param(
        [Parameter(Mandatory)][AllowEmptyString()][string] $MainTemplateText,
        [Parameter(Mandatory)][AllowEmptyString()][string] $MainParametersText,
        [Parameter(Mandatory)][AllowEmptyString()][string] $ModuleTemplateText,
        [Parameter(Mandatory)][string] $ModuleName,
        [Parameter(Mandatory)][string] $ResourceName,
        [Parameter(Mandatory)][hashtable] $AzdValues
    )

    $references = [System.Collections.Generic.List[object]]::new()
    $start = [regex]::Match($ModuleTemplateText, "(?m)^resource $([regex]::Escape($ResourceName))\b")
    if (-not $start.Success) { return $references.ToArray() }
    $rest = $ModuleTemplateText.Substring($start.Index + $start.Length)
    $next = [regex]::Match($rest, '(?m)^resource\s')
    $resourceText = if ($next.Success) { $rest.Substring(0, $next.Index) } else { $rest }

    $mainParamToEnvVar = @{}
    if (-not [string]::IsNullOrWhiteSpace($MainParametersText)) {
        $parametersDoc = $MainParametersText | ConvertFrom-Json
        if ($null -ne $parametersDoc -and $null -ne $parametersDoc.PSObject.Properties['parameters']) {
            foreach ($prop in $parametersDoc.parameters.PSObject.Properties) {
                if ($null -ne $prop.Value -and $null -ne $prop.Value.PSObject.Properties['value'] -and
                    ([string]$prop.Value.value) -match '^\$\{([A-Za-z0-9_]+)\}$') {
                    $mainParamToEnvVar[$prop.Name] = $Matches[1]
                }
            }
        }
    }

    $moduleParamToMainParam = @{}
    $moduleMatch = [regex]::Match(
        $MainTemplateText,
        "(?ms)^module $([regex]::Escape($ModuleName))\b.*?params:\s*\{(.*?)\n[ \t]*\}"
    )
    if ($moduleMatch.Success) {
        foreach ($binding in [regex]::Matches($moduleMatch.Groups[1].Value, '(?m)^[ \t]*([A-Za-z_][A-Za-z0-9_]*)[ \t]*:[ \t]*([A-Za-z_][A-Za-z0-9_]*)[ \t]*\r?$')) {
            $moduleParamToMainParam[$binding.Groups[1].Value] = $binding.Groups[2].Value
        }
    }

    $addResolved = {
        param([string] $SettingName, [string] $ModuleParam, [string] $SingleUri = '')
        $mainParam = if ($moduleParamToMainParam.ContainsKey($ModuleParam)) { $moduleParamToMainParam[$ModuleParam] } else { $ModuleParam }
        $envVar = if ($mainParamToEnvVar.ContainsKey($mainParam)) { $mainParamToEnvVar[$mainParam] } else { '' }
        $rawUri = if ($SingleUri) { $SingleUri } elseif ($envVar -and $AzdValues.ContainsKey($envVar)) { [string]$AzdValues[$envVar] } else { '' }
        $parsed = if ($rawUri) { Get-PegasusSecretNameFromUri -Uri $rawUri } else { $null }
        $references.Add([pscustomobject]@{
            SettingName = $SettingName
            EnvVar = $envVar
            VaultName = if ($null -ne $parsed) { $parsed.VaultName } else { '' }
            SecretName = if ($null -ne $parsed) { $parsed.SecretName } else { '' }
            SecretUri = if ($null -ne $parsed) { $parsed.SecretUri } else { $rawUri.Trim() }
        })
    }

    $siteSettings = Get-PegasusSiteAppSettings -TemplateText $ModuleTemplateText -ResourceName $ResourceName
    foreach ($entry in $siteSettings.GetEnumerator()) {
        if ($entry.Value -match "'@Microsoft\.KeyVault\(SecretUri=\$\{([A-Za-z_][A-Za-z0-9_]*)\}\)'") {
            & $addResolved $entry.Key $Matches[1] ''
        }
    }

    $arrayMatches = [regex]::Matches(
        $ModuleTemplateText,
        "(?ms)^[ \t]*var[ \t]+([A-Za-z_][A-Za-z0-9_]*)[ \t]*=[ \t]*\[for\s*\([^)]*\)\s+in\s+split\(([A-Za-z_][A-Za-z0-9_]*),\s*','\):\s*\{\s*name:\s*'([^']+)\$\{[^}]+\}'"
    )
    foreach ($arrayMatch in $arrayMatches) {
        $varName = $arrayMatch.Groups[1].Value
        $moduleParam = $arrayMatch.Groups[2].Value
        $namePrefix = $arrayMatch.Groups[3].Value
        if ($resourceText -cnotmatch "\b$([regex]::Escape($varName))\b") { continue }
        $mainParam = if ($moduleParamToMainParam.ContainsKey($moduleParam)) { $moduleParamToMainParam[$moduleParam] } else { $moduleParam }
        $envVar = if ($mainParamToEnvVar.ContainsKey($mainParam)) { $mainParamToEnvVar[$mainParam] } else { '' }
        $rawList = if ($envVar -and $AzdValues.ContainsKey($envVar)) { [string]$AzdValues[$envVar] } else { '' }
        $uris = @($rawList.Split(',') | ForEach-Object { $_.Trim() } | Where-Object { $_ })
        if ($uris.Count -eq 0) {
            & $addResolved "${namePrefix}0" $moduleParam ''
            continue
        }
        for ($index = 0; $index -lt $uris.Count; $index++) {
            & $addResolved "$namePrefix$index" $moduleParam $uris[$index]
        }
    }

    return $references.ToArray()
}

function Get-PegasusLiveKeyVaultReferences {
    <#
        .SYNOPSIS
        Reads live App Service or Function App Key Vault reference resolution status from ARM.
    #>
    param(
        [Parameter(Mandatory)][string] $SubscriptionId,
        [Parameter(Mandatory)][string] $ResourceGroupName,
        [Parameter(Mandatory)][string] $AppName
    )

    $url = "https://management.azure.com/subscriptions/$SubscriptionId/resourceGroups/$ResourceGroupName/providers/Microsoft.Web/sites/$AppName/config/configreferences/appsettings?api-version=2023-12-01"
    $json = (& az rest --method get --url $url --output json) -join "`n"
    if ($LASTEXITCODE -ne 0) {
        throw "Unable to read Key Vault references from $ResourceGroupName/$AppName."
    }
    try {
        $parsed = $json | ConvertFrom-Json
    }
    catch {
        throw "Key Vault reference read-back from $ResourceGroupName/$AppName was not valid JSON."
    }
    $rawItems = if ($null -ne $parsed -and $null -ne $parsed.PSObject.Properties['value'] -and $null -ne $parsed.value) {
        @($parsed.value)
    }
    else {
        @()
    }
    $results = [System.Collections.Generic.List[object]]::new()
    $indexByName = [Collections.Generic.Dictionary[string, int]]::new([StringComparer]::Ordinal)
    $seenUnprefixed = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($item in $rawItems) {
        $nameProp = $item.PSObject.Properties['name']
        $rawName = if ($null -ne $nameProp) { [string]$nameProp.Value } else { '' }
        # Flex Consumption Function Apps return each reference twice: once as
        # `<name>` and once as `APPSETTING_<name>`. Normalise and deduplicate.
        # An entry seen only under the prefix is marked AliasOnly: it may be a
        # setting really named that way, so the preflight never reads it as
        # dropped by the candidate.
        $settingName = if ($rawName.StartsWith('APPSETTING_', [StringComparison]::Ordinal)) {
            $rawName.Substring('APPSETTING_'.Length)
        }
        else {
            [void]$seenUnprefixed.Add($rawName)
            $rawName
        }
        $props = $item.PSObject.Properties['properties']
        $p = if ($null -ne $props) { $props.Value } else { $null }
        $reference = if ($null -ne $p -and $null -ne $p.PSObject.Properties['reference']) { [string]$p.reference } else { '' }
        $liveSecretUri = ''
        if ($reference -match '(?i)@Microsoft\.KeyVault\(\s*SecretUri\s*=\s*([^;)\s]+)\s*;?\s*\)') {
            $liveSecretUri = $Matches[1].Trim().TrimEnd('/')
        }
        $entry = [pscustomobject]@{
            AppName = $AppName
            SettingName = $settingName
            Status = if ($null -ne $p -and $null -ne $p.PSObject.Properties['status']) { [string]$p.status } else { '' }
            VaultName = if ($null -ne $p -and $null -ne $p.PSObject.Properties['vaultName']) { [string]$p.vaultName } else { '' }
            SecretName = if ($null -ne $p -and $null -ne $p.PSObject.Properties['secretName']) { [string]$p.secretName } else { '' }
            Details = if ($null -ne $p -and $null -ne $p.PSObject.Properties['details']) { [string]$p.details } else { '' }
            Reference = $reference
            LiveSecretUri = $liveSecretUri
            AliasOnly = $false
        }
        $existingIndex = 0
        if ($indexByName.TryGetValue($settingName, [ref]$existingIndex)) {
            if ($results[$existingIndex].Status -ceq 'Resolved' -and $entry.Status -cne 'Resolved') {
                $results[$existingIndex] = $entry
            }
            continue
        }
        $indexByName[$settingName] = $results.Count
        $results.Add($entry)
    }
    foreach ($result in $results) {
        $result.AliasOnly = -not $seenUnprefixed.Contains($result.SettingName)
    }
    return $results.ToArray()
}

function Format-PegasusKeyVaultReferenceIssue {
    <#
        .SYNOPSIS
        Formats one non-Resolved Key Vault reference entry concisely for diagnostics.
    #>
    param([Parameter(Mandatory)][object] $ReferenceItem)

    $secretDisplay = if ($ReferenceItem.SecretName) { "secret '$($ReferenceItem.SecretName)'" } else { 'secret ?' }
    $vaultDisplay = if ($ReferenceItem.VaultName) { ", vault '$($ReferenceItem.VaultName)'" } else { '' }
    $detailsDisplay = if ($ReferenceItem.Details) { " - $($ReferenceItem.Details)" } else { '' }
    return "$($ReferenceItem.AppName) setting '$($ReferenceItem.SettingName)' ($secretDisplay$vaultDisplay): status '$($ReferenceItem.Status)'$detailsDisplay"
}

function Get-PegasusPathComparison {
    <#
        .SYNOPSIS
        Returns the StringComparison that matches filesystem case semantics.

        .DESCRIPTION
        Ownership proofs compare recorded paths against observed paths. On a
        case-sensitive filesystem an ordinal-ignore-case comparison would let a
        different file satisfy the proof, so the comparison must follow the
        platform rather than being fixed.
    #>
    if ((Get-PegasusPlatform).IsWindows) {
        return [System.StringComparison]::OrdinalIgnoreCase
    }

    return [System.StringComparison]::Ordinal
}

function Get-PegasusExecutableName {
    <#
        .SYNOPSIS
        Applies the platform executable or shim suffix to a base name.
    #>
    param(
        [Parameter(Mandatory)]
        [string]$BaseName,
        [ValidateSet('Executable', 'NodeShim')]
        [string]$Kind = 'Executable'
    )

    if (-not (Get-PegasusPlatform).IsWindows) {
        return $BaseName
    }

    if ($Kind -eq 'NodeShim') {
        return "$BaseName.cmd"
    }

    return "$BaseName.exe"
}

# ---------------------------------------------------------------------------
# Native interop (Linux only)
# ---------------------------------------------------------------------------

function Initialize-PegasusPosixInterop {
    if ('Pegasus.Posix' -as [type]) {
        return
    }

    Add-Type -Namespace 'Pegasus' -Name 'Posix' -MemberDefinition @'
[DllImport("libc", SetLastError = true)]
public static extern int kill(int pid, int sig);

[DllImport("libc", SetLastError = true)]
public static extern int setpgid(int pid, int pgid);
'@
}

function Get-PegasusProcessGroupPreamble {
    <#
        .SYNOPSIS
        Returns launcher preamble that places a launched process in its own
        process group, or an empty string on Windows.

        .DESCRIPTION
        On Linux a process whose parent exits is reparented to init or to a
        subreaper, which removes it from any parent-chain closure. Placing the
        launcher in its own process group makes every descendant inherit that
        group, so the group identifies exactly the processes this repository
        started. POSIX only permits a process to join a group via itself or its
        own children within the same session, so an unrelated process cannot
        enter the group.
    #>
    if ((Get-PegasusPlatform).IsWindows) {
        return ''
    }

    return @'
Add-Type -Namespace 'PegasusLauncher' -Name 'Posix' -MemberDefinition @"
[DllImport("libc", SetLastError = true)] public static extern int setsid();
[DllImport("libc", SetLastError = true)] public static extern int setpgid(int pid, int pgid);
"@
# Start a new session. This detaches from the controlling terminal, so the
# hangup raised when the starting command exits cannot reach these processes,
# and it makes this process its own process group leader with a group
# identifier equal to its process identifier. Ownership and termination both
# rely on that group. Signal dispositions are not a usable alternative here
# because the runtime resets them when it starts a child.
if ([PegasusLauncher.Posix]::setsid() -lt 0) {
    # Already a process group leader, so a session cannot be created. The
    # process group is what ownership needs, and it already holds.
    if ([PegasusLauncher.Posix]::setpgid(0, 0) -ne 0) {
        throw 'Failed to create a process group for the owned Pegasus process.'
    }
}
'@
}

# ---------------------------------------------------------------------------
# Processes
# ---------------------------------------------------------------------------

function Get-PegasusProcessSnapshot {
    <#
        .SYNOPSIS
        Returns ProcessId, ParentProcessId and ProcessGroupId for live processes.

        .DESCRIPTION
        ProcessGroupId is always 0 on Windows, which has no process groups in
        this sense; callers must not use it there.
    #>
    if ((Get-PegasusPlatform).IsWindows) {
        return @(
            Get-CimInstance -ClassName Win32_Process -ErrorAction Stop |
                ForEach-Object {
                    [pscustomobject]@{
                        ProcessId = [int]$_.ProcessId
                        ParentProcessId = [int]$_.ParentProcessId
                        ProcessGroupId = 0
                    }
                }
        )
    }

    $snapshot = [System.Collections.Generic.List[object]]::new()
    foreach ($directory in [System.IO.Directory]::EnumerateDirectories('/proc')) {
        $name = [System.IO.Path]::GetFileName($directory)
        $processId = 0
        if (-not [int]::TryParse($name, [ref]$processId)) {
            continue
        }

        $stat = Read-PegasusProcessStat -ProcessId $processId
        if ($null -eq $stat) {
            continue
        }

        $snapshot.Add([pscustomobject]@{
            ProcessId = $processId
            ParentProcessId = $stat.ParentProcessId
            ProcessGroupId = $stat.ProcessGroupId
        })
    }

    return @($snapshot)
}

function Read-PegasusProcessStat {
    <#
        .SYNOPSIS
        Returns State, ParentProcessId and ProcessGroupId from /proc/<pid>/stat,
        or $null when the process is gone or its record cannot be read. Linux only.
    #>
    param([Parameter(Mandatory)][int]$ProcessId)

    try {
        $stat = [System.IO.File]::ReadAllText("/proc/$ProcessId/stat")
    }
    catch {
        # The process exited, or exited between enumeration and read.
        return $null
    }

    # Field 2 is the executable name in parentheses and may itself contain
    # spaces or a closing parenthesis, so parse from the LAST ')' rather
    # than splitting the whole line on spaces.
    $commEnd = $stat.LastIndexOf(')')
    if ($commEnd -lt 0 -or ($commEnd + 2) -ge $stat.Length) {
        return $null
    }

    $fields = $stat.Substring($commEnd + 2) -split ' '
    if ($fields.Count -lt 3) {
        return $null
    }

    $parentProcessId = 0
    $processGroupId = 0
    if (-not [int]::TryParse($fields[1], [ref]$parentProcessId)) { return $null }
    if (-not [int]::TryParse($fields[2], [ref]$processGroupId)) { return $null }

    return [pscustomobject]@{
        State = $fields[0]
        ParentProcessId = $parentProcessId
        ProcessGroupId = $processGroupId
    }
}

function Wait-PegasusProcessGroupLeader {
    <#
        .SYNOPSIS
        Waits until a launched process leads its own process group. Linux only.

        .DESCRIPTION
        A launcher is started through /bin/sh, which then execs PowerShell, and
        the PowerShell launcher's preamble (Get-PegasusProcessGroupPreamble)
        makes it the leader of a new group. Until then the process identifier
        belongs to the shell, or to a launcher whose descendants the group
        cannot yet reach, so neither its identity nor a group stop is reliable
        (#2093). Only that preamble can make the child lead a group whose
        identifier is its own, so Leader proves both the exec and the group.

        Returns Leader, Exited (the process is gone or a zombie) or TimedOut.
    #>
    param(
        [Parameter(Mandatory)][int]$ProcessId,
        [Parameter(Mandatory)][int]$TimeoutSeconds
    )

    $deadline = [DateTimeOffset]::UtcNow.AddSeconds($TimeoutSeconds)
    while ($true) {
        $stat = Read-PegasusProcessStat -ProcessId $ProcessId
        if ($null -eq $stat -or $stat.State -eq 'Z') {
            return 'Exited'
        }
        if ($stat.ProcessGroupId -eq $ProcessId) {
            return 'Leader'
        }
        if ([DateTimeOffset]::UtcNow -ge $deadline) {
            return 'TimedOut'
        }
        Start-Sleep -Milliseconds 50
    }
}

function Get-PegasusProcessCommandLine {
    <#
        .SYNOPSIS
        Returns the full command line of a live process, or $null.
    #>
    param([Parameter(Mandatory)][int]$ProcessId)

    if ((Get-PegasusPlatform).IsWindows) {
        $nativeProcess = Get-CimInstance `
            -ClassName Win32_Process `
            -Filter "ProcessId = $ProcessId" `
            -ErrorAction Stop
        if ($null -eq $nativeProcess) {
            return $null
        }

        return [string]$nativeProcess.CommandLine
    }

    $bytes = [System.IO.File]::ReadAllBytes("/proc/$ProcessId/cmdline")
    if ($bytes.Length -eq 0) {
        return $null
    }

    $arguments = [System.Text.Encoding]::UTF8.GetString($bytes) -split "`0" |
        Where-Object { -not [string]::IsNullOrEmpty($_) }
    return ($arguments -join ' ')
}

function Test-PegasusProcessStartTimeMatch {
    <#
        .SYNOPSIS
        Compares a recorded process start time with an observed one.

        .DESCRIPTION
        The comparison exists to defeat process-identifier reuse: a recycled
        identifier belongs to a process that started at a different time.

        On Windows the value is exact and is compared exactly. On Linux
        Process.StartTime is derived from the kernel boot time, which .NET
        re-estimates on each read, so two readers can observe the same process
        with times differing by microseconds. Requiring exact equality there
        would reject genuinely owned processes. A one-second tolerance keeps the
        reuse check meaningful while tolerating that estimate.
    #>
    param(
        [Parameter(Mandatory)][AllowEmptyString()][string]$Recorded,
        [Parameter(Mandatory)][AllowEmptyString()][string]$Actual
    )

    if ($Recorded -eq $Actual) {
        return $true
    }

    if ((Get-PegasusPlatform).IsWindows) {
        return $false
    }

    $recordedTime = [datetime]::MinValue
    $actualTime = [datetime]::MinValue
    $styles = [System.Globalization.DateTimeStyles]::RoundtripKind
    if (-not [datetime]::TryParse(
            $Recorded, [cultureinfo]::InvariantCulture, $styles, [ref]$recordedTime) -or
        -not [datetime]::TryParse(
            $Actual, [cultureinfo]::InvariantCulture, $styles, [ref]$actualTime)) {
        return $false
    }

    return [Math]::Abs(
        ($recordedTime.ToUniversalTime() - $actualTime.ToUniversalTime()).TotalSeconds) -le 1
}

function Test-PegasusProcessTreeAlive {
    <#
        .SYNOPSIS
        Returns $true while the root process or any member of its process group
        is still running.
    #>
    param([Parameter(Mandatory)][int]$RootProcessId)

    if ($null -ne (Get-Process -Id $RootProcessId -ErrorAction SilentlyContinue)) {
        return $true
    }

    if ((Get-PegasusPlatform).IsWindows) {
        return $false
    }

    return @(
        Get-PegasusProcessSnapshot | Where-Object { $_.ProcessGroupId -eq $RootProcessId }
    ).Count -gt 0
}

function Stop-PegasusProcessTree {
    <#
        .SYNOPSIS
        Stops a proved-owned process and every process it started.

        .DESCRIPTION
        On Windows this walks the transitive ParentProcessId closure and stops
        leaves before their parents. On Linux it signals the process group
        created by the launcher preamble, which also reaches descendants that
        were reparented away from the closure when an intermediate process
        exited.

        The caller is responsible for proving ownership of RootProcessId before
        calling this function.
    #>
    param(
        [Parameter(Mandatory)]
        [int]$RootProcessId,
        [int]$TimeoutSeconds = 10
    )

    $platform = Get-PegasusPlatform
    $snapshot = Get-PegasusProcessSnapshot
    $warnings = [System.Collections.Generic.List[string]]::new()

    $closure = [System.Collections.Generic.HashSet[int]]::new()
    $closure.Add($RootProcessId) | Out-Null
    $added = $true
    while ($added) {
        $added = $false
        foreach ($entry in $snapshot) {
            if (-not $closure.Contains($entry.ProcessId) -and
                $closure.Contains($entry.ParentProcessId)) {
                $closure.Add($entry.ProcessId) | Out-Null
                $added = $true
            }
        }
    }

    if ($platform.IsWindows) {
        $remaining = [System.Collections.Generic.HashSet[int]]::new()
        foreach ($childProcessId in @($closure | Where-Object { $_ -ne $RootProcessId })) {
            $remaining.Add($childProcessId) | Out-Null
        }

        while ($remaining.Count -gt 0) {
            $leaves = @(
                $remaining | Where-Object {
                    $candidateParentId = $_
                    @($snapshot | Where-Object {
                        $remaining.Contains($_.ProcessId) -and
                        $_.ParentProcessId -eq $candidateParentId
                    }).Count -eq 0
                }
            )
            if ($leaves.Count -eq 0) {
                $leaves = @($remaining)
            }
            foreach ($childProcessId in $leaves) {
                Stop-Process -Id $childProcessId -Force -ErrorAction SilentlyContinue
                $remaining.Remove($childProcessId) | Out-Null
            }
        }

        Stop-Process -Id $RootProcessId -Force -ErrorAction SilentlyContinue
    }
    else {
        Initialize-PegasusPosixInterop
        $groupMembers = @($snapshot | Where-Object { $_.ProcessGroupId -eq $RootProcessId })

        # The launcher preamble calls setpgid(0, 0), so the group identifier is
        # the root process identifier by construction. A live group therefore
        # proves ownership even after the root itself has exited, which is the
        # case that matters: an intermediate process can exit and leave its
        # children reparented but still inside the group.
        $useProcessGroup = $groupMembers.Count -gt 0

        if ($useProcessGroup) {
            # Membership of the group is the ownership proof: the kernel only
            # admits this process and its descendants. Members outside the
            # parent-chain closure are expected whenever an intermediate process
            # exited and its children were reparented, so record them rather
            # than refusing.
            foreach ($member in $groupMembers) {
                if (-not $closure.Contains($member.ProcessId)) {
                    $warnings.Add(
                        "PID $($member.ProcessId) was reparented away from the owned tree and was reaped by process group $RootProcessId.") |
                        Out-Null
                }
            }

            [Pegasus.Posix]::kill(-$RootProcessId, 15) | Out-Null
        }
        else {
            # No process carries the group, so the launcher preamble did not
            # take effect. Fall back to the parent chain, which is weaker
            # because it cannot see reparented descendants, and say so.
            $warnings.Add(
                "No process group was found for PID $RootProcessId; stopped using the parent-chain closure only.") |
                Out-Null
            foreach ($memberProcessId in @($closure | Where-Object { $_ -ne $RootProcessId })) {
                [Pegasus.Posix]::kill($memberProcessId, 15) | Out-Null
            }
            [Pegasus.Posix]::kill($RootProcessId, 15) | Out-Null
        }

        # Wait for both the root and every remaining group member to exit, then
        # escalate. Waiting only on the root would report success while a
        # reparented descendant still held the run's ports.
        $deadline = [DateTimeOffset]::UtcNow.AddSeconds($TimeoutSeconds)
        while ([DateTimeOffset]::UtcNow -lt $deadline -and
            (Test-PegasusProcessTreeAlive -RootProcessId $RootProcessId)) {
            Start-Sleep -Milliseconds 100
        }

        if (Test-PegasusProcessTreeAlive -RootProcessId $RootProcessId) {
            if ($useProcessGroup) {
                [Pegasus.Posix]::kill(-$RootProcessId, 9) | Out-Null
            }
            else {
                [Pegasus.Posix]::kill($RootProcessId, 9) | Out-Null
            }
        }
    }

    $deadline = [DateTimeOffset]::UtcNow.AddSeconds($TimeoutSeconds)
    while ([DateTimeOffset]::UtcNow -lt $deadline -and
        (Test-PegasusProcessTreeAlive -RootProcessId $RootProcessId)) {
        Start-Sleep -Milliseconds 100
    }

    $residual = @()
    if (-not $platform.IsWindows) {
        $residual = @(
            Get-PegasusProcessSnapshot |
                Where-Object { $_.ProcessGroupId -eq $RootProcessId } |
                ForEach-Object { $_.ProcessId }
        )
    }

    return [pscustomobject]@{
        Stopped = ($null -eq (Get-Process -Id $RootProcessId -ErrorAction SilentlyContinue)) -and
            $residual.Count -eq 0
        ResidualProcessIds = $residual
        Warnings = @($warnings)
    }
}

# ---------------------------------------------------------------------------
# Local database engine
# ---------------------------------------------------------------------------

function Get-PegasusDatabaseEngineKind {
    if ((Get-PegasusPlatform).IsWindows) {
        return 'LocalDb'
    }

    return 'DockerSqlServer'
}

function Get-PegasusDatabaseImageReference {
    return $script:PegasusDatabaseImage
}

function Get-PegasusDatabaseCommandName {
    if ((Get-PegasusDatabaseEngineKind) -eq 'LocalDb') {
        return 'sqllocaldb'
    }

    return 'docker'
}

function Get-PegasusDatabaseContainerName {
    param([Parameter(Mandatory)][string]$RunId)

    return "pegasus-localdev-$RunId"
}

function New-PegasusDatabasePassword {
    <#
        .SYNOPSIS
        Generates a SQL Server password meeting complexity requirements.

        .DESCRIPTION
        Excludes quotes, semicolons, backslashes, dollar signs and backticks so
        the value is safe in both connection strings and environment files.
    #>
    $upper = 'ABCDEFGHJKLMNPQRSTUVWXYZ'
    $lower = 'abcdefghijkmnopqrstuvwxyz'
    $digit = '23456789'
    $symbol = '!#%&*+-.:=?@^_~'
    $alphabet = ($upper + $lower + $digit + $symbol).ToCharArray()

    while ($true) {
        $buffer = [byte[]]::new(40)
        [System.Security.Cryptography.RandomNumberGenerator]::Fill($buffer)
        $candidate = -join ($buffer | ForEach-Object { $alphabet[$_ % $alphabet.Length] })

        if ($candidate.IndexOfAny($upper.ToCharArray()) -ge 0 -and
            $candidate.IndexOfAny($lower.ToCharArray()) -ge 0 -and
            $candidate.IndexOfAny($digit.ToCharArray()) -ge 0 -and
            $candidate.IndexOfAny($symbol.ToCharArray()) -ge 0) {
            return $candidate
        }
    }
}

function Write-PegasusDatabaseSecretFile {
    <#
        .SYNOPSIS
        Writes the container environment file readable only by its owner.
    #>
    param(
        [Parameter(Mandatory)]
        [string]$Path,
        [Parameter(Mandatory)]
        [string]$Password
    )

    $content = @(
        'ACCEPT_EULA=Y',
        'MSSQL_PID=Developer',
        "MSSQL_SA_PASSWORD=$Password"
    ) -join "`n"

    [System.IO.File]::WriteAllText($Path, $content + "`n")
    if (-not (Get-PegasusPlatform).IsWindows) {
        [System.IO.File]::SetUnixFileMode(
            $Path,
            [System.IO.UnixFileMode]::UserRead -bor [System.IO.UnixFileMode]::UserWrite)
    }
}

function Read-PegasusDatabaseSecretFile {
    param([Parameter(Mandatory)][string]$Path)

    foreach ($line in [System.IO.File]::ReadAllLines($Path)) {
        if ($line.StartsWith('MSSQL_SA_PASSWORD=')) {
            return $line.Substring('MSSQL_SA_PASSWORD='.Length)
        }
    }

    throw "Database secret file '$Path' does not contain MSSQL_SA_PASSWORD."
}

function Get-PegasusDatabaseState {
    <#
        .SYNOPSIS
        Returns Missing, Stopped, Running or Unknown for the local instance.
    #>
    param(
        [Parameter(Mandatory)]
        [string]$InstanceName,
        [Parameter(Mandatory)]
        [string]$Command,
        [string]$ContainerName
    )

    if ((Get-PegasusDatabaseEngineKind) -eq 'LocalDb') {
        $output = (& $Command info $InstanceName 2>&1 | Out-String)
        if ($LASTEXITCODE -ne 0) {
            return 'Missing'
        }

        $state = [regex]::Match(
            $output,
            '^\s*State:\s*(?<state>Running|Stopped)\s*$',
            [System.Text.RegularExpressions.RegexOptions]::IgnoreCase -bor
                [System.Text.RegularExpressions.RegexOptions]::Multiline)
        $missingPattern = '(?im)^[ \t]*LocalDB[ \t]+instance[ \t]+"' +
            [regex]::Escape($InstanceName) +
            '"[ \t]+doesn''t[ \t]+exist![ \t]*\r?$'
        $isExplicitlyMissing = [regex]::IsMatch($output, $missingPattern)

        if ($state.Success -and -not $isExplicitlyMissing) {
            return $state.Groups['state'].Value
        }
        if ($isExplicitlyMissing -and -not $state.Success) {
            return 'Missing'
        }
        return 'Unknown'
    }

    $status = (& $Command inspect -f '{{.State.Status}}' $ContainerName 2>&1 | Out-String).Trim()
    if ($LASTEXITCODE -ne 0) {
        return 'Missing'
    }

    switch ($status) {
        'running' { return 'Running' }
        'created' { return 'Stopped' }
        'exited' { return 'Stopped' }
        'paused' { return 'Stopped' }
        default { return 'Unknown' }
    }
}

function Assert-PegasusDatabaseContainerOwnership {
    <#
        .SYNOPSIS
        Refuses to act on a container that this repository did not create.
    #>
    param(
        [Parameter(Mandatory)]
        [string]$Command,
        [Parameter(Mandatory)]
        [string]$ContainerName,
        [Parameter(Mandatory)]
        [string]$RunId
    )

    $label = (& $Command inspect -f '{{index .Config.Labels "com.pegasus.runId"}}' $ContainerName 2>&1 |
        Out-String).Trim()
    if ($LASTEXITCODE -ne 0) {
        return
    }

    if ($label -ne $RunId) {
        throw "Container '$ContainerName' is not owned by run $RunId (found '$label'). Refusing to act on it."
    }
}

function Invoke-PegasusDatabaseCommand {
    param(
        [Parameter(Mandatory)]
        [string]$Command,
        [Parameter(Mandatory)]
        [string[]]$Arguments,
        [Parameter(Mandatory)]
        [string]$Description
    )

    & $Command @Arguments *> $null
    if ($LASTEXITCODE -ne 0) {
        throw "$Description failed with exit code $LASTEXITCODE."
    }
}

function New-PegasusDatabaseInstance {
    param(
        [Parameter(Mandatory)]
        [string]$InstanceName,
        [Parameter(Mandatory)]
        [string]$Command,
        [string]$ContainerName,
        [string]$RunId,
        [string]$RepositoryRoot,
        [string]$SecretPath,
        [int]$Port
    )

    if ((Get-PegasusDatabaseEngineKind) -eq 'LocalDb') {
        Invoke-PegasusDatabaseCommand `
            -Command $Command `
            -Arguments @('create', $InstanceName) `
            -Description "Creating LocalDB instance $InstanceName"
        return
    }

    # Bind to loopback explicitly. A bare published port listens on every
    # interface, and container publishing bypasses host firewall rules.
    Invoke-PegasusDatabaseCommand `
        -Command $Command `
        -Arguments @(
            'create',
            '--name', $ContainerName,
            '--publish', "127.0.0.1:${Port}:1433",
            '--env-file', $SecretPath,
            '--env', "MSSQL_MEMORY_LIMIT_MB=$script:PegasusDatabaseMemoryLimitMb",
            '--label', "com.pegasus.runId=$RunId",
            '--label', "com.pegasus.repositoryRoot=$RepositoryRoot",
            (Get-PegasusDatabaseImageReference)
        ) `
        -Description "Creating database container $ContainerName"
}

function Start-PegasusDatabaseInstance {
    param(
        [Parameter(Mandatory)]
        [string]$InstanceName,
        [Parameter(Mandatory)]
        [string]$Command,
        [string]$ContainerName,
        [string]$RunId
    )

    if ((Get-PegasusDatabaseEngineKind) -eq 'LocalDb') {
        Invoke-PegasusDatabaseCommand `
            -Command $Command `
            -Arguments @('start', $InstanceName) `
            -Description "Starting LocalDB instance $InstanceName"
        return
    }

    Assert-PegasusDatabaseContainerOwnership `
        -Command $Command -ContainerName $ContainerName -RunId $RunId
    Invoke-PegasusDatabaseCommand `
        -Command $Command `
        -Arguments @('start', $ContainerName) `
        -Description "Starting database container $ContainerName"
}

function Stop-PegasusDatabaseInstance {
    param(
        [Parameter(Mandatory)]
        [string]$InstanceName,
        [Parameter(Mandatory)]
        [string]$Command,
        [string]$ContainerName,
        [string]$RunId
    )

    if ((Get-PegasusDatabaseEngineKind) -eq 'LocalDb') {
        Invoke-PegasusDatabaseCommand `
            -Command $Command `
            -Arguments @('stop', $InstanceName, '-k') `
            -Description "Stopping LocalDB instance $InstanceName"
        return
    }

    Assert-PegasusDatabaseContainerOwnership `
        -Command $Command -ContainerName $ContainerName -RunId $RunId
    Invoke-PegasusDatabaseCommand `
        -Command $Command `
        -Arguments @('stop', '--time', '10', $ContainerName) `
        -Description "Stopping database container $ContainerName"
}

function Remove-PegasusDatabaseInstance {
    param(
        [Parameter(Mandatory)]
        [string]$InstanceName,
        [Parameter(Mandatory)]
        [string]$Command,
        [string]$ContainerName,
        [string]$RunId
    )

    if ((Get-PegasusDatabaseEngineKind) -eq 'LocalDb') {
        Invoke-PegasusDatabaseCommand `
            -Command $Command `
            -Arguments @('delete', $InstanceName) `
            -Description "Deleting LocalDB instance $InstanceName"
        return
    }

    Assert-PegasusDatabaseContainerOwnership `
        -Command $Command -ContainerName $ContainerName -RunId $RunId
    # Removing the container discards its writable layer, which is what deletes
    # the databases. This mirrors 'sqllocaldb delete'.
    Invoke-PegasusDatabaseCommand `
        -Command $Command `
        -Arguments @('rm', '--force', '--volumes', $ContainerName) `
        -Description "Removing database container $ContainerName"
}

function Test-PegasusDatabaseReady {
    <#
        .SYNOPSIS
        Returns $true when the local database accepts an authenticated query.

        .DESCRIPTION
        LocalDB start is synchronous, so it reports ready immediately. The
        container is not, so this performs a real login. The password is read
        from the container's own environment inside the container, so it never
        appears in a host command line.
    #>
    param(
        [Parameter(Mandatory)]
        [string]$Command,
        [string]$ContainerName,
        [int]$Port,
        # When a run database already exists, ready means that database itself
        # accepts a login: after a container restart the engine answers on
        # master, and even reports the database ONLINE, a moment before it
        # admits connections to it. A migration that cannot open it in that
        # window concludes it is absent and tries to create it over itself.
        [string]$Database
    )

    if ((Get-PegasusDatabaseEngineKind) -eq 'LocalDb') {
        return $true
    }

    $running = (& $Command inspect -f '{{.State.Running}}' $ContainerName 2>&1 | Out-String).Trim()
    if ($LASTEXITCODE -ne 0 -or $running -ne 'true') {
        return $false
    }

    try {
        $client = [System.Net.Sockets.TcpClient]::new()
        $connect = $client.ConnectAsync('127.0.0.1', $Port)
        if (-not $connect.Wait(1000)) {
            return $false
        }
    }
    catch {
        return $false
    }
    finally {
        if ($null -ne $client) { $client.Dispose() }
    }

    # Ready means the engine answers and no run database is still recovering:
    # after a container restart SQL Server accepts connections to master while
    # it brings user databases back, and a migration that cannot open the run
    # database in that window would try to create it over the existing one.
    $probe = 'exec 2>/dev/null; /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P "$MSSQL_SA_PASSWORD" -C -b -l 5 -Q "SET NOCOUNT ON; IF EXISTS (SELECT 1 FROM sys.databases WHERE name LIKE N''PegasusDevelopment[_]%'' AND state_desc <> N''ONLINE'') RAISERROR(N''A run database is still recovering.'', 16, 1); SELECT 1"'
    & $Command exec $ContainerName bash -c $probe *> $null
    if ($LASTEXITCODE -ne 0) {
        return $false
    }
    if ([string]::IsNullOrWhiteSpace($Database)) {
        return $true
    }
    if ($Database -notmatch '^PegasusDevelopment_[0-9a-f]{32}$') {
        throw "Unexpected run database name '$Database'."
    }

    # A run whose database the migration has not created yet is ready once the
    # engine answers; one whose database exists is ready only when that
    # database admits a login.
    $existsProbe = 'exec 2>/dev/null; /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P "$MSSQL_SA_PASSWORD" -C -b -l 5 -h -1 -W -Q "SET NOCOUNT ON; SELECT CASE WHEN DB_ID(N''' + $Database + ''') IS NULL THEN 0 ELSE 1 END"'
    $exists = (& $Command exec $ContainerName bash -c $existsProbe 2>$null | Out-String).Trim()
    if ($LASTEXITCODE -ne 0) {
        return $false
    }
    if ($exists -eq '0') {
        return $true
    }

    $databaseProbe = 'exec 2>/dev/null; /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P "$MSSQL_SA_PASSWORD" -C -b -l 5 -d "' + $Database + '" -Q "SET NOCOUNT ON; SELECT 1"'
    & $Command exec $ContainerName bash -c $databaseProbe *> $null
    return $LASTEXITCODE -eq 0
}

function Update-PegasusDatabaseStatistics {
    <#
        .SYNOPSIS
        Refreshes every statistic in a run database on the container engine.

        .DESCRIPTION
        A run database that is stopped and started keeps the statistics of its
        first days. On the hosted test instance they described ten-row tables
        that held three thousand rows, so an Inbox search read the whole search
        text once per message and timed out (16 November 2026). A refresh on
        each start costs about two seconds. LocalDB is left alone: it is not where
        this was seen.
    #>
    param(
        [Parameter(Mandatory)]
        [string]$Command,
        [string]$ContainerName,
        [Parameter(Mandatory)]
        [string]$Database
    )

    if ((Get-PegasusDatabaseEngineKind) -eq 'LocalDb') {
        return
    }
    if ($Database -notmatch '^PegasusDevelopment_[0-9a-f]{32}$') {
        throw "Unexpected run database name '$Database'."
    }

    $refresh = 'exec 2>&1; /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P "$MSSQL_SA_PASSWORD" -C -b -l 30 -d "' + $Database + '" -Q "SET NOCOUNT ON; EXEC sp_updatestats;"'
    $output = (& $Command exec $ContainerName bash -c $refresh | Out-String).Trim()
    if ($LASTEXITCODE -ne 0) {
        # The run still starts: stale statistics make searches slow, and a
        # stopped instance helps nobody find that out.
        Write-Warning "Statistics in '$Database' were not refreshed, so searches may be slow. $output"
    }
}

function Get-PegasusDatabaseDiagnostics {
    param(
        [Parameter(Mandatory)]
        [string]$Command,
        [string]$ContainerName,
        [int]$TailLines = 50
    )

    if ((Get-PegasusDatabaseEngineKind) -eq 'LocalDb') {
        return ''
    }

    $exitCode = (& $Command inspect -f '{{.State.ExitCode}}' $ContainerName 2>&1 | Out-String).Trim()
    $logs = (& $Command logs --tail $TailLines $ContainerName 2>&1 | Out-String).Trim()
    return "container exit code: $exitCode`n$logs"
}

function Get-PegasusDatabaseConnectionString {
    param(
        [Parameter(Mandatory)]
        [string]$InstanceName,
        [Parameter(Mandatory)]
        [string]$DatabaseName,
        [int]$Port,
        [string]$Password
    )

    if ((Get-PegasusDatabaseEngineKind) -eq 'LocalDb') {
        return "Server=(localdb)\$InstanceName;Database=$DatabaseName;Integrated Security=True;Encrypt=False;MultipleActiveResultSets=True"
    }

    # The container presents a self-signed certificate, so the connection is
    # encrypted but the certificate is not validated.
    return "Server=127.0.0.1,$Port;Database=$DatabaseName;User ID=sa;Password=$Password;Encrypt=True;TrustServerCertificate=True;MultipleActiveResultSets=True"
}

# ---------------------------------------------------------------------------
# Local live-integration settings
# ---------------------------------------------------------------------------
#
# An operator-supplied, ignored KEY=VALUE file that opts a DevelopmentOffline
# run into real vendor integrations (live DVLA/DVSA, Box custody, Glass's,
# Graph mail with parity, OCR on production's Document Intelligence account,
# the live classifier's runs from its storage account) and password sign-in. Its values reach only the Web and
# Worker process environments; the run manifest records the derived boolean
# flags and never a value. The lifecycle owns the keys named in
# Get-PegasusReservedLocalSettingKeys.

$script:PegasusLocalSettingsFileName = 'local.settings.env'

$script:PegasusLocalSettingsHostPrefixes = @{
    Web = @('Features__', 'Box__', 'Glass__', 'Experian__', 'Graph__', 'GitHub__', 'DevelopmentOffline__', 'AutomationMcp__', 'PhotoCapture__', 'ClassifierRuns__', 'WhatsApp__')
    Worker = @('Features__', 'Box__', 'Dvla__', 'Dvsa__', 'Graph__', 'DocumentIntelligence__', 'WhatsApp__')
}

$script:PegasusLiveIntegrationFlagKeys = [ordered]@{
    vehicleLookup = 'Features__LiveVehicleLookup'
    boxCustody = 'Features__LiveBoxCustody'
    glass = 'Features__LiveGlass'
    guideValuation = 'Features__LiveGuideValuation'
    experian = 'Features__LiveExperian'
    graphMail = 'Features__LiveGraphMail'
    ocr = 'Features__LiveOcr'
    classifierRuns = 'Features__LiveClassifierRuns'
    passwordSignIn = 'Features__PasswordSignIn'
    automationMcp = 'Features__AutomationMcp'
    principalApi = 'Features__PrincipalApi'
}

# ---------------------------------------------------------------------------
# The hosted test instance's host
# ---------------------------------------------------------------------------
#
# The hosted test instance is one instance, on one operator-owned Linux/WSL
# machine, reached at one Tailscale origin. The origin names the machine: only
# the Tailscale node that owns the name can serve it, so the lifecycle and the
# production copy accept that origin alone and refuse to run the instance on
# any other machine. Moving the instance is an operator decision that
# changes this constant, the Tailscale name and the operations record together.

$script:PegasusTestInstanceOrigin = 'https://cemattypc-1.tail432b53.ts.net/'

function Get-PegasusTestInstanceOrigin {
    <#
        .SYNOPSIS
        The one hosted test instance's public origin, with one trailing slash.
    #>
    return $script:PegasusTestInstanceOrigin
}

function Test-PegasusTestInstanceOrigin {
    <#
        .SYNOPSIS
        Whether an origin is the hosted test instance's, ignoring case and the
        trailing slash.
    #>
    param([Parameter(Mandatory)][AllowEmptyString()][string]$Origin)

    if ([string]::IsNullOrWhiteSpace($Origin)) {
        return $false
    }
    return ($Origin.TrimEnd('/') + '/').Equals($script:PegasusTestInstanceOrigin, [StringComparison]::OrdinalIgnoreCase)
}

function Test-PegasusTestInstanceHost {
    <#
        .SYNOPSIS
        Whether a Tailscale node name (tailscale status --json, Self.DNSName)
        owns the hosted test instance's origin. Pure, so the test exercises it.
    #>
    param([Parameter(Mandatory)][AllowEmptyString()][string]$NodeName)

    if ([string]::IsNullOrWhiteSpace($NodeName)) {
        return $false
    }
    $expected = ([uri]$script:PegasusTestInstanceOrigin).Host
    return $NodeName.TrimEnd('.').Equals($expected, [StringComparison]::OrdinalIgnoreCase)
}

function Get-PegasusTailscaleNodeName {
    <#
        .SYNOPSIS
        This machine's Tailscale node name, or $null when tailscale is absent,
        not running or not signed in.
    #>
    $tailscale = Get-Command 'tailscale' -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -eq $tailscale) {
        return $null
    }
    $json = (& $tailscale.Source status --json 2>$null) -join "`n"
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($json)) {
        return $null
    }
    try {
        $status = $json | ConvertFrom-Json -Depth 10
    }
    catch {
        return $null
    }
    $self = $status.PSObject.Properties['Self']
    if ($null -eq $self -or $null -eq $self.Value) {
        return $null
    }
    $name = $self.Value.PSObject.Properties['DNSName']
    if ($null -eq $name -or [string]::IsNullOrWhiteSpace([string]$name.Value)) {
        return $null
    }
    return ([string]$name.Value).TrimEnd('.')
}

function Assert-PegasusTestInstanceHost {
    <#
        .SYNOPSIS
        Throws unless this machine is the hosted test instance's host: Linux,
        with the Tailscale node that owns the instance's origin. The
        caller names what it refused to do.
    #>
    param([Parameter(Mandatory)][string]$Operation)

    $origin = $script:PegasusTestInstanceOrigin
    if (-not (Get-PegasusPlatform).IsLinux) {
        throw "$Operation runs only on the hosted test instance's Linux/WSL host, the Tailscale node that owns $origin. This machine is $((Get-PegasusPlatform).Kind)."
    }
    $nodeName = Get-PegasusTailscaleNodeName
    if ($null -eq $nodeName) {
        throw "$Operation runs only on the hosted test instance's host, the Tailscale node that owns $origin. This machine's Tailscale node name could not be read (tailscale status --json)."
    }
    if (-not (Test-PegasusTestInstanceHost -NodeName $nodeName)) {
        throw "$Operation runs only on the hosted test instance's host, the Tailscale node that owns $origin. This machine is the Tailscale node $nodeName; stop here."
    }
}

function Test-PegasusOnTestInstanceHost {
    <#
        .SYNOPSIS
        Whether this machine is the hosted test instance's host: Linux, with the
        Tailscale node that owns the instance's origin. Never throws.
    #>
    return (Get-PegasusPlatform).IsLinux -and
        (Test-PegasusTestInstanceHost -NodeName ([string](Get-PegasusTailscaleNodeName)))
}

# The test instance's classifier timer runs the ignored dist/ in the primary
# checkout (classifier-local-run.md), so a move of the checkout leaves it on
# whatever was last built (#2206). A build is identified by the Git tree of the
# classifier's folder, written beside the output once the build succeeds.
$script:PegasusClassifierRelativePath = 'src/pegasus-classifier-agent'

function Get-PegasusClassifierRoot {
    param([Parameter(Mandatory)][string]$RepositoryRoot)
    return Join-Path $RepositoryRoot $script:PegasusClassifierRelativePath
}

function Get-PegasusClassifierBuildStampPath {
    param([Parameter(Mandatory)][string]$ClassifierRoot)
    return Join-Path $ClassifierRoot 'dist/.source-tree'
}

function Get-PegasusClassifierSourceTree {
    <#
        .SYNOPSIS
        The Git tree hash of the classifier's folder at HEAD: it changes exactly
        when the classifier's source, tests, package files or tsconfigs change.
    #>
    param(
        [Parameter(Mandatory)][string]$Git,
        [Parameter(Mandatory)][string]$RepositoryRoot
    )

    $output = @(& $Git -C $RepositoryRoot rev-parse --verify "HEAD:$($script:PegasusClassifierRelativePath)" 2>$null)
    if ($LASTEXITCODE -ne 0 -or $output.Count -ne 1 -or ([string]$output[0]).Trim() -notmatch '^[0-9a-f]{40}$') {
        throw "The classifier folder's tree could not be read at HEAD ($($script:PegasusClassifierRelativePath))."
    }
    return ([string]$output[0]).Trim()
}

function Get-PegasusClassifierBuildState {
    <#
        .SYNOPSIS
        Whether the classifier's dist/ was built from a given source tree:
        'current', 'stale' (built from another tree) or 'not built'. Pure apart
        from reading the stamp, so the test exercises it.
    #>
    param(
        [Parameter(Mandatory)][string]$ClassifierRoot,
        [Parameter(Mandatory)][string]$SourceTree
    )

    $stampPath = Get-PegasusClassifierBuildStampPath -ClassifierRoot $ClassifierRoot
    $built = $null
    if ([System.IO.File]::Exists($stampPath) -and
        [System.IO.File]::Exists((Join-Path $ClassifierRoot 'dist/cli.js'))) {
        $built = ([System.IO.File]::ReadAllText($stampPath)).Trim()
        if ($built.Length -eq 0) { $built = $null }
    }
    $state = if ($null -eq $built) { 'not built' }
        elseif ($built.Equals($SourceTree, [StringComparison]::OrdinalIgnoreCase)) { 'current' }
        else { 'stale' }
    return [pscustomobject][ordered]@{
        SourceTree = $SourceTree
        BuiltTree = $built
        State = $state
    }
}

function Format-PegasusClassifierBuildState {
    param([Parameter(Mandatory)][object]$BuildState)
    switch ([string]$BuildState.State) {
        'stale' { return "stale (built $(([string]$BuildState.BuiltTree).Substring(0, [Math]::Min(9, ([string]$BuildState.BuiltTree).Length))) / checkout $(([string]$BuildState.SourceTree).Substring(0, 9)))" }
        default { return [string]$BuildState.State }
    }
}

function Get-PegasusLocalSettingsPath {
    <#
        .SYNOPSIS
        The settings file's owned location beneath the ignored local-development root.
    #>
    param([Parameter(Mandatory)][string]$LocalDevelopmentRoot)

    return Join-Path $LocalDevelopmentRoot $script:PegasusLocalSettingsFileName
}

function Get-PegasusReservedLocalSettingKeys {
    <#
        .SYNOPSIS
        Environment names the lifecycle decides itself; a settings file may not set them.
    #>
    return @(
        'Runtime__Profile',
        'ConnectionStrings__Pegasus',
        'ASPNETCORE_URLS',
        'ASPNETCORE_ENVIRONMENT',
        'DOTNET_ENVIRONMENT',
        'AZURE_FUNCTIONS_ENVIRONMENT',
        'FUNCTIONS_WORKER_RUNTIME',
        'AzureWebJobsStorage',
        'IntakeStorage__ConnectionString',
        'Intake__LocalArtifactPath',
        'Features__LocalIntake',
        'Features__LocalDocumentCustody',
        'Glass__CallbackBaseUri',
        'AutomationMcp__PublicOrigin',
        'PendingWorkRecoverySchedule',
        'IntakeStagedArtifactReconciliationSchedule',
        'SentEvidencePollSchedule'
    )
}

function Test-PegasusReservedLocalSettingKey {
    param([Parameter(Mandatory)][string]$Key)

    if ($Key -in (Get-PegasusReservedLocalSettingKeys)) {
        return $true
    }
    return $Key.StartsWith('ApprovedInbox__', [System.StringComparison]::Ordinal) -or
        $Key.StartsWith('ApprovedSent__', [System.StringComparison]::Ordinal)
}

function Assert-PegasusOwnerOnlyFile {
    <#
        .SYNOPSIS
        On Linux, refuses a file that any account other than its owner can read or write.
    #>
    param([Parameter(Mandatory)][string]$Path)

    if ((Get-PegasusPlatform).IsWindows) {
        return
    }

    $mode = [System.IO.File]::GetUnixFileMode($Path)
    $shared = [System.IO.UnixFileMode]::GroupRead -bor [System.IO.UnixFileMode]::GroupWrite -bor
        [System.IO.UnixFileMode]::GroupExecute -bor [System.IO.UnixFileMode]::OtherRead -bor
        [System.IO.UnixFileMode]::OtherWrite -bor [System.IO.UnixFileMode]::OtherExecute
    if (($mode -band $shared) -ne 0) {
        throw "The local settings file must be readable only by its owner (chmod 600): $Path"
    }
}

function Read-PegasusLocalSettingsFile {
    <#
        .SYNOPSIS
        Parses the KEY=VALUE settings file into an ordered hashtable.

        .DESCRIPTION
        Blank lines and lines starting with '#' are ignored. The first '=' splits
        a line; the value is taken verbatim after it (no quoting, no escaping),
        so a Box configuration JSON travels as one compact line. An absent file
        yields an empty table. Every key must be a plain environment name, be
        unique, match a host allowlist and not be a lifecycle-owned key.
    #>
    param([Parameter(Mandatory)][string]$Path)

    $settings = [ordered]@{}
    if (-not [System.IO.File]::Exists($Path)) {
        return $settings
    }

    Assert-PegasusOwnerOnlyFile -Path $Path
    $allowedPrefixes = @(
        $script:PegasusLocalSettingsHostPrefixes.Web + $script:PegasusLocalSettingsHostPrefixes.Worker |
            Select-Object -Unique
    )
    $lineNumber = 0
    foreach ($rawLine in [System.IO.File]::ReadAllLines($Path)) {
        $lineNumber++
        $line = $rawLine.TrimEnd("`r")
        if ([string]::IsNullOrWhiteSpace($line) -or $line.TrimStart().StartsWith('#')) {
            continue
        }

        $separator = $line.IndexOf('=')
        if ($separator -le 0) {
            throw "Local settings line $lineNumber is not KEY=VALUE."
        }

        $key = $line.Substring(0, $separator).Trim()
        $value = $line.Substring($separator + 1)
        if ($key -notmatch '^[A-Za-z_][A-Za-z0-9_]*$') {
            throw "Local settings line $lineNumber has an invalid key '$key'."
        }
        if ($settings.Contains($key)) {
            throw "Local settings key '$key' is set more than once."
        }
        if (Test-PegasusReservedLocalSettingKey -Key $key) {
            throw "Local settings key '$key' is owned by the run lifecycle and cannot be supplied."
        }
        $prefixed = @($allowedPrefixes | Where-Object { $key.StartsWith($_, [System.StringComparison]::Ordinal) }).Count -gt 0
        if (-not $prefixed) {
            throw "Local settings key '$key' is not a recognised Web or Worker setting prefix."
        }

        $settings[$key] = $value
    }

    return $settings
}

function Split-PegasusLocalSettings {
    <#
        .SYNOPSIS
        The subset of the settings one host receives, by its prefix allowlist.
    #>
    param(
        [Parameter(Mandatory)]
        [AllowEmptyCollection()]
        [System.Collections.IDictionary]$Settings,
        [Parameter(Mandatory)]
        [ValidateSet('Web', 'Worker')]
        [string]$HostKind
    )

    $prefixes = $script:PegasusLocalSettingsHostPrefixes[$HostKind]
    $subset = [ordered]@{}
    foreach ($key in $Settings.Keys) {
        if (Test-PegasusReservedLocalSettingKey -Key $key) {
            throw "Local settings key '$key' is owned by the run lifecycle and cannot be supplied."
        }
        $matched = @($prefixes | Where-Object { $key.StartsWith($_, [System.StringComparison]::Ordinal) }).Count -gt 0
        if ($matched) {
            $subset[$key] = [string]$Settings[$key]
        }
    }
    return $subset
}

function Get-PegasusLiveIntegrationFlags {
    <#
        .SYNOPSIS
        The boolean opt-ins a settings file expresses, by name only. Never a value.
    #>
    param(
        [Parameter(Mandatory)]
        [AllowEmptyCollection()]
        [System.Collections.IDictionary]$Settings
    )

    $flags = [ordered]@{}
    foreach ($name in $script:PegasusLiveIntegrationFlagKeys.Keys) {
        $key = $script:PegasusLiveIntegrationFlagKeys[$name]
        $flags[$name] = $Settings.Contains($key) -and
            ([string]$Settings[$key]).Trim().Equals('true', [System.StringComparison]::OrdinalIgnoreCase)
    }
    $flags['problemReports'] = $Settings.Contains('GitHub__ProblemReports__Token') -and
        -not [string]::IsNullOrWhiteSpace([string]$Settings['GitHub__ProblemReports__Token'])
    return $flags
}

function Format-PegasusLiveIntegrationFlags {
    <#
        .SYNOPSIS
        'none', or the comma-joined names of the flags that are on.
    #>
    param([AllowNull()][object]$Flags)

    if ($null -eq $Flags) {
        return 'none'
    }
    $names = [System.Collections.Generic.List[string]]::new()
    if ($Flags -is [System.Collections.IDictionary]) {
        foreach ($name in $Flags.Keys) {
            if ([bool]$Flags[$name]) { $names.Add([string]$name) }
        }
    }
    else {
        foreach ($property in $Flags.PSObject.Properties) {
            if ([bool]$property.Value) { $names.Add([string]$property.Name) }
        }
    }
    if ($names.Count -eq 0) {
        return 'none'
    }
    return ($names -join ',')
}

# ---------------------------------------------------------------------------
# Repair hints
# ---------------------------------------------------------------------------

$script:PegasusRepairHints = @{
    'powershell' = @{
        Windows = 'winget install --exact --id Microsoft.PowerShell --version 7.6.3 --scope user'
        Linux = 'Install PowerShell 7.6.3 or later from https://github.com/PowerShell/PowerShell/releases'
    }
    'git' = @{
        Windows = 'winget install --exact --id Git.Git --scope user'
        Linux = 'sudo apt-get install --yes git'
    }
    'dotnet-sdk' = @{
        Windows = 'winget install --exact --id Microsoft.DotNet.SDK.10 --version 10.0.302 --scope user'
        Linux = 'curl -fsSL https://dot.net/v1/dotnet-install.sh | bash -s -- --version 10.0.302 --install-dir "$HOME/.dotnet"; then export DOTNET_ROOT="$HOME/.dotnet" and add it to PATH'
    }
    'node' = @{
        Windows = 'winget install --exact --id OpenJS.NodeJS --version 24.0.0 --scope user'
        Linux = 'Install Node.js 24 with nvm: nvm install 24'
    }
    'npm' = @{
        Windows = 'npm install --global npm@11'
        Linux = 'npm install --global npm@11'
    }
    'python' = @{
        Windows = 'winget install --exact --id Python.Python.3.14 --scope user'
        Linux = 'sudo apt-get install --yes python3'
    }
    'func' = @{
        Windows = 'winget install --exact --id Microsoft.Azure.FunctionsCoreTools --version 4.12.1 --scope user'
        Linux = 'npm install --global azure-functions-core-tools@4'
    }
    'database-engine' = @{
        Windows = 'winget install --exact --id Microsoft.SQLServer.2022.Express --override "/ACTION=Install /QUIET /IACCEPTSQLSERVERLICENSETERMS /FEATURES=LocalDB"'
        Linux = "docker pull $script:PegasusDatabaseImage"
    }
    'container-runtime' = @{
        Windows = 'Install Docker Desktop and select Linux containers.'
        Linux = 'sudo apt-get install --yes docker.io && sudo usermod --append --groups docker "$USER" (log out and back in)'
    }
    'module-sqlserver' = @{
        Windows = 'Install-Module SqlServer -Scope CurrentUser -RequiredVersion 22.4.5.1 -Force -AllowClobber -Repository PSGallery'
        Linux = 'Install-Module SqlServer -Scope CurrentUser -RequiredVersion 22.4.5.1 -Force -AllowClobber -Repository PSGallery'
    }
    'module-exchange' = @{
        Windows = 'Install-Module ExchangeOnlineManagement -Scope CurrentUser -RequiredVersion 3.10.0 -Force -AllowClobber -Repository PSGallery'
        Linux = 'Install-Module ExchangeOnlineManagement -Scope CurrentUser -RequiredVersion 3.10.0 -Force -AllowClobber -Repository PSGallery'
    }
    'dev-certs' = @{
        Windows = 'dotnet dev-certs https --trust'
        Linux = 'dotnet dev-certs https'
    }
    'dev-certs-trust' = @{
        Windows = 'dotnet dev-certs https --trust'
        Linux = 'sudo apt-get install --yes libnss3-tools, then dotnet dev-certs https --trust (required for interactive browser clients)'
    }
    'az' = @{
        Windows = 'winget install --exact --id Microsoft.AzureCLI --version 2.88.0 --scope user'
        Linux = 'curl -sSL https://aka.ms/InstallAzureCLIDeb | sudo bash'
    }
    'azd' = @{
        Windows = 'winget install --exact --id Microsoft.Azd --version 1.28.0 --scope user'
        Linux = 'curl -fsSL https://aka.ms/install-azd.sh | sudo bash'
    }
    'bicep' = @{
        Windows = 'winget install --exact --id Microsoft.Bicep --version 0.45.15 --scope user'
        Linux = 'az bicep install'
    }
    'gh' = @{
        Windows = 'winget install --exact --id GitHub.cli --version 2.88.0 --scope user'
        Linux = 'sudo apt-get install --yes gh'
    }
    'infisical' = @{
        Windows = 'winget install --exact --id Infisical.cli --version 0.43.104 --scope user'
        Linux = 'npm install --global @infisical/cli@0.43.104'
    }
    'box' = @{
        Windows = 'npm install --global @box/cli@4.9.2'
        Linux = 'npm install --global @box/cli@4.9.2'
    }
    'sqlcmd' = @{
        Windows = 'winget install --exact --id Microsoft.Sqlcmd --version 1.10.0 --scope user'
        Linux = 'Download go-sqlcmd 1.10.0 from https://github.com/microsoft/go-sqlcmd/releases and place sqlcmd on PATH'
    }
    'platform' = @{
        Windows = 'Use the approved workstation-administration route to update this workstation to Windows 11.'
        Linux = 'Use a supported Linux distribution with PowerShell 7 and a reachable Docker daemon.'
    }
}

function Get-PegasusRepairHint {
    <#
        .SYNOPSIS
        Returns the platform-appropriate repair instruction for a check.
    #>
    param([Parameter(Mandatory)][string]$Id)

    if (-not $script:PegasusRepairHints.ContainsKey($Id)) {
        throw "No repair hint is defined for '$Id'."
    }

    return [string]$script:PegasusRepairHints[$Id][(Get-PegasusPlatform).Kind]
}
