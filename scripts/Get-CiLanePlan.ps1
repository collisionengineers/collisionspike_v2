[CmdletBinding()]
param(
    [string] $RepositoryPath = (Get-Location).Path,

    [string] $Revision = 'HEAD',

    [string[]] $ChangedFiles = @(),

    [switch] $AllLanes,

    [switch] $AsJson
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

# Code is every path except the ones no .NET build or test reads:
# Markdown, docs/ (bar the brand logo the report renderer embeds and the
# report-sending SOP YAML PrincipalReportSendingSeedTests hashes), the skills,
# the Python helper tests, the reference-data generator, the classifier agent,
# and the scripts under scripts/ other than the ones the Architecture tests
# read or the shards/CI planner run.
$prose = '\.md$|^docs/(?!design/brand/logos/|principal-profiles/sop-guides/report_sending_sop\.v5\.yaml$)|^\.agents/|^scripts/skill_scripts/|^scripts/reference_data/|^src/pegasus-classifier-agent/|^scripts/(?!(Get-CiLanePlan|Invoke-TestShard|Update-TestShardDurations|Test-MainBranchHistory|Test-MigrationClass|PegasusPlatform|Test-PegasusPlatform|Invoke-LocalDevelopment)\.ps1$)[^/]+\.ps1$'
$infrastructure = '^infra/|^azure\.yaml$|^src/Pegasus\.Web/Program\.cs$|^src/Pegasus\.Infrastructure/Persistence/Migrations/|^scripts/(Get-CiLanePlan|Test-AzureDeploymentPlan|Test-ReleaseValidation|Invoke-ProductionSmoke|Build-ReleaseArtifacts|Invoke-ProductionAdministratorBootstrap|Invoke-AzureDatabaseBootstrap|Invoke-Release|PegasusPlatform|Test-MigrationClass)\.ps1$|^\.github/workflows/ci\.yml$|^\.github/actions/lane-passed/'
$classifier = '^src/pegasus-classifier-agent/|^\.github/workflows/ci\.yml$|^\.github/actions/lane-passed/|^scripts/Get-CiLanePlan\.ps1$'
$migrationPattern = '^src/Pegasus\.Infrastructure/Persistence/Migrations/\d{14}_[A-Za-z0-9]+\.cs$'

function Get-GitBlobHash {
    param([string[]] $Lines)

    $payload = if ($Lines.Count -gt 0) { ($Lines -join "`n") + "`n" } else { '' }
    $payloadBytes = [System.Text.Encoding]::UTF8.GetBytes($payload)
    $headerBytes = [System.Text.Encoding]::ASCII.GetBytes("blob $($payloadBytes.Length)`0")
    $combined = [byte[]]::new($headerBytes.Length + $payloadBytes.Length)
    [System.Buffer]::BlockCopy($headerBytes, 0, $combined, 0, $headerBytes.Length)
    [System.Buffer]::BlockCopy($payloadBytes, 0, $combined, $headerBytes.Length, $payloadBytes.Length)
    $hash = [System.Security.Cryptography.SHA1]::HashData($combined)
    return ([System.Convert]::ToHexString($hash)).ToLowerInvariant()
}

$entries = @(& git -C $RepositoryPath -c core.quotePath=false ls-tree -r $Revision 2>&1)
if ($LASTEXITCODE -ne 0) {
    throw "git ls-tree -r $Revision failed: $($entries -join [Environment]::NewLine)"
}

$codeEntries = [System.Collections.Generic.List[string]]::new()
$infrastructureEntries = [System.Collections.Generic.List[string]]::new()
$classifierEntries = [System.Collections.Generic.List[string]]::new()

foreach ($entry in $entries) {
    $line = [string]$entry
    if (-not $line) { continue }
    $tab = $line.IndexOf("`t")
    if ($tab -lt 0) {
        throw "Unexpected git ls-tree line: $line"
    }
    $path = $line.Substring($tab + 1)
    if ($path -notmatch $prose) { $codeEntries.Add($line) }
    if ($path -match $infrastructure) { $infrastructureEntries.Add($line) }
    if ($path -match $classifier) { $classifierEntries.Add($line) }
}

$code = [bool]$AllLanes -or [bool]($ChangedFiles | Where-Object { $_ -notmatch $prose } | Select-Object -First 1)
$infra = [bool]$AllLanes -or [bool]($ChangedFiles | Where-Object { $_ -match $infrastructure } | Select-Object -First 1)
$node = [bool]$AllLanes -or [bool]($ChangedFiles | Where-Object { $_ -match $classifier } | Select-Object -First 1)
$migrations = if ($AllLanes) { '' } else { @($ChangedFiles | Where-Object { $_ -match $migrationPattern }) -join ' ' }

$plan = [pscustomobject]@{
    code                = $code
    infrastructure      = $infra
    classifier          = $node
    migrations          = $migrations
    code_tree           = Get-GitBlobHash -Lines $codeEntries.ToArray()
    infrastructure_tree = Get-GitBlobHash -Lines $infrastructureEntries.ToArray()
    classifier_tree     = Get-GitBlobHash -Lines $classifierEntries.ToArray()
}

if ($AsJson) {
    $plan | ConvertTo-Json -Compress
}
else {
    $plan
}
