#!/usr/bin/env pwsh
<#
.SYNOPSIS
Behaviour tests for the release validation scripts, against a fake Azure CLI.

.DESCRIPTION
Runs Invoke-ProductionSmoke.ps1 -WorkerOnly, the full smoke's Function App
version read-back and Test-AzureDeploymentPlan.ps1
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
the fake and the database bootstrap is the fixture's own stand-in, so no case
reaches SQL or the public origin.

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
    $workerDisabled = @($expectedSettingNames | ForEach-Object {
        "createObject('name', '$_', 'value', if(variables('workerActivationApproved'), 'false', 'true'))"
    }) -join ', '
    $ownNumbersGate = "if(empty(trim(parameters('whatsAppOwnNumbers'))), createArray(), createArray(createObject('name', 'WhatsApp__OwnNumbers', 'value', trim(parameters('whatsAppOwnNumbers')))))"
    $resources = @(
        [ordered]@{
            name = 'webApp'
            appSettings = "[concat(createArray(), if(empty(trim(parameters('whatsAppReaders'))), createArray(), variables('whatsAppReaderEnvironment')), $ownNumbersGate)]"
        },
        [ordered]@{
            name = 'workerApp'
            appSettings = "[concat(createArray($workerDisabled), $ownNumbersGate)]"
        },
        [ordered]@{
            name = 'classifierApp'
            appSettings = @(
                [ordered]@{ name = 'AzureWebJobs.classifyWhatsApp.Disabled'; value = "[parameters('whatsAppClassifierDisabled')]" }
            )
        }
    )
    # Ordered: the validator's regexes read name before value and type before
    # defaultValue, and a plain hashtable serialises in hash order.
    return [ordered]@{
        resources = $resources
        variables = @{ workerActivationApproved = "[equals(parameters('workerActivation'), 'approved-live-worker')]" }
        parameters = [ordered]@{
            workerActivation = [ordered]@{ type = 'string'; defaultValue = 'disabled' }
            whatsAppClassifierDisabled = [ordered]@{ type = 'string'; defaultValue = 'false' }
            whatsAppReaders = [ordered]@{ type = 'string'; defaultValue = '' }
            whatsAppOwnNumbers = [ordered]@{ type = 'string'; defaultValue = '' }
        }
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
        classifier-state fixture (empty: no classifier), `functionapp function
        list` from the function-lists fixture in order, the last one repeating
        (both timers when there is none), and every other call with the settings
        fixture.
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
if ($joined.Contains('functionapp function list')) {
    $list = 'both'
    if ($env:PEGASUS_TEST_AZ_FUNCTION_LISTS) {
        $lists = @($env:PEGASUS_TEST_AZ_FUNCTION_LISTS.Split(','))
        $asked = @(Get-Content -LiteralPath $env:PEGASUS_TEST_AZ_ARGUMENTS_PATH | Where-Object { $_.Contains('functionapp function list') }).Count
        $list = $lists[[Math]::Min($asked, $lists.Count) - 1]
    }
    if ($list -eq 'fail') { [Console]::Error.WriteLine('ERROR: fixture function list unavailable'); exit 1 }
    if ($list -in 'mail', 'both') { 'pegasus-prod-classifier-252ow37gij/classify' }
    if ($list -eq 'both') { 'pegasus-prod-classifier-252ow37gij/classifyWhatsApp' }
    exit 0
}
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
    $environment['WHATSAPP_CLASSIFIER_CLIENT_SECRET_URI'] = 'https://pegasusprodkv252ow37g.vault.azure.net/secrets/whatsapp-classifier-client-secret/version-one'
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

    Set-Content -LiteralPath (Join-Path $Directory 'Invoke-Sqlcmd.ps1') -Encoding ascii -Value @'
[CmdletBinding()]
param($ServerInstance, $Database, $AccessToken, $Query, [switch]$AbortOnError)
if ($env:PEGASUS_TEST_SQL_MODE -eq 'forbid') { throw 'Schedule SQL must not be called.' }
if ($Query -like '*INSERT dbo.ShutdownSchedule*') {
    Add-Content $env:PEGASUS_TEST_AZ_ARGUMENTS_PATH 'sql countdown-acquire'
    if ($Query -notlike '*DATEADD(second, 75, @now)*') { throw 'Missing 75-second lead-in.' }
    if ($Query -notlike '*DATEADD(minute, 60, EndsAt) <= SYSUTCDATETIME()*') { throw 'Missing 60-minute maintenance safety ceiling.' }
    if ($env:PEGASUS_TEST_SQL_MODE -eq 'fail-acquire') { throw 'Fixture acquisition failed.' }
    if ($env:PEGASUS_TEST_SQL_MODE -eq 'other-scheduled') { throw 'A shutdown countdown is already scheduled.' }
    return
}
if ($Query -like '*AS Active*') {
    Add-Content $env:PEGASUS_TEST_AZ_ARGUMENTS_PATH 'sql maintenance-check-own'
    $active = if ($env:PEGASUS_TEST_SQL_MODE -eq 'own-active') { 1 } else { 0 }
    [pscustomobject]@{ Active = $active }
    return
}
if ($Query -like '*AS Remaining*') {
    Add-Content $env:PEGASUS_TEST_AZ_ARGUMENTS_PATH 'sql countdown-wait'
    if ($env:PEGASUS_TEST_SQL_MODE -in @('fail-wait', 'fail-wait-and-clear')) { throw 'Fixture wait failed.' }
    [pscustomobject]@{ Remaining = 0 }
    return
}
if ($Query -like '*SELECT ReleaseId FROM dbo.ShutdownSchedule WHERE Slot = 1*') {
    Add-Content $env:PEGASUS_TEST_AZ_ARGUMENTS_PATH 'sql maintenance-readback'
    if ($env:PEGASUS_TEST_SQL_MODE -eq 'clear-leftover') { [pscustomobject]@{ ReleaseId = '11111111-1111-1111-1111-111111111111' } }
    return
}
if ($Query -like '*DELETE FROM dbo.ShutdownSchedule*') {
    if ($Query -match "WHERE Slot = 1 AND ReleaseId = '([0-9a-fA-F-]{36})'") {
        Add-Content $env:PEGASUS_TEST_AZ_ARGUMENTS_PATH "sql countdown-clear $($Matches[1])"
    }
    elseif ($Query -ceq 'DELETE FROM dbo.ShutdownSchedule WHERE Slot = 1') {
        Add-Content $env:PEGASUS_TEST_AZ_ARGUMENTS_PATH 'sql maintenance-clear-all'
    }
    else {
        throw 'Unexpected DELETE against dbo.ShutdownSchedule.'
    }
    if ($env:PEGASUS_TEST_SQL_MODE -in @('fail-clear', 'fail-wait-and-clear')) { throw 'Fixture clear failed.' }
    return
}
throw 'Unexpected SQL query in release fixture.'
'@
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
        if ($env:PEGASUS_TEST_FULL_SMOKE_REFS -and $state.classifier.present -and $targetApp -in @($web, $classifier)) {
            $key = if ($targetApp -eq $web) { 'AutomationMcp__WhatsAppClassifierClientSecret' } else { 'WA_CLASSIFIER_CLIENT_SECRET' }
            $refs += @{ name = $key; properties = @{ status = 'Resolved'; secretName = 'whatsapp-classifier-client-secret' } }
        }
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
    if ($env:PEGASUS_TEST_WEB_DEPLOY -eq 'fail') { [Console]::Error.WriteLine('Fixture Web deployment failed.'); exit 1 }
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
    # sees a native command's stderr. The deployment ends with a health check
    # that a stopped app fails (#3128).
    # An app that does not exist refuses the package.
    if ($name -eq $classifier -and -not $state.classifier.present) {
        Write-Error -Message "ERROR: $name was not found." -ErrorAction Continue
        exit 1
    }
    $appState = if ($name -eq $classifier) { $state.classifier.state } else { $state.worker.state }
    if ($appState -ceq 'Stopped') {
        Write-Error -Message "ERROR: the deployment health check failed: $name is Stopped." -ErrorAction Continue
        exit 1
    }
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
    # it, so only --no-state renders the census here (#1857). An approved
    # classifier the estate lacks is a change azd does see, and creates the app.
    $state = Get-Content -Raw -LiteralPath $env:PEGASUS_TEST_RELEASE_STATE_PATH | ConvertFrom-Json
    $createsClassifier = -not $state.classifier.present -and
        @(Get-Content -LiteralPath $env:PEGASUS_TEST_AZD_VALUES_PATH) -ccontains 'PEGASUS_CLASSIFIER_ACTIVATION=approved'
    if ($Arguments -notcontains '--no-state' -and -not $createsClassifier) { "  (-) Skipped: Didn't find new changes."; 'SUCCESS: There are no changes to provision for your application.'; exit 0 }
    # Provision renders the Worker Disabled census from PEGASUS_WORKER_ACTIVATION.
    $activation = @(Get-Content -LiteralPath $env:PEGASUS_TEST_AZD_VALUES_PATH | Where-Object { $_.StartsWith('PEGASUS_WORKER_ACTIVATION=') })
    if ($createsClassifier) { $state.classifier.present = $true; $state.classifier.state = 'Running' }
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
if ($env:PEGASUS_TEST_FULL_SMOKE -eq 'pass' -and $Arguments -contains '-BaseUri') {
    Write-Host 'fixture: full smoke passed'
    Write-Host "fixture: smoke arguments $($Arguments -join ' ')"
    exit 0
}
# -File binds -WorkerOnly and the named values as the real script's parameters;
# splatting a string array would pass them positionally.
if ($Arguments -contains '-BaseUri') { $env:PEGASUS_TEST_FULL_SMOKE_REFS = '1' }
& pwsh -NoLogo -NoProfile -File $env:PEGASUS_TEST_REAL_SMOKE_PATH @Arguments
exit $LASTEXITCODE
'@
    # The database bootstrap reads and writes SQL, so the fixture's copy of it
    # records the call and passes or fails as the case says.
    Set-Content -LiteralPath (Join-Path $seed 'scripts/Invoke-AzureDatabaseBootstrap.ps1') -Encoding ascii -Value @'
param([string] $Environment, [string] $ManifestPath, [string] $ManifestSha256)
Add-Content -LiteralPath $env:PEGASUS_TEST_AZ_ARGUMENTS_PATH -Value "bootstrap $Environment $ManifestSha256"
if ($env:PEGASUS_TEST_BOOTSTRAP -eq 'fail') { [Console]::Error.WriteLine('Fixture database bootstrap refused.'); exit 1 }
exit 0
'@
    # A real build needs the SDKs; a case that builds places its artifacts
    # with New-FixtureArtifacts first.
    Set-Content -LiteralPath (Join-Path $seed 'scripts/Build-ReleaseArtifacts.ps1') -Value 'exit 0' -Encoding ascii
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
    New-FixtureZip -Path (Join-Path $releaseDirectory 'classifier.zip') -Entries @(
        'host.json', 'package.json', 'dist/build-version.json', (Get-PegasusClassifierNativeEntry),
        'functions.mjs', 'dist/function.js', 'dist/mail-classifier.md',
        'node_modules/@pegasus/classifier-common/index.js',
        'whatsapp/package.json', 'whatsapp/dist/run.js',
        'whatsapp/dist/non-content-types.json', 'whatsapp/dist/whatsapp-classifier.md')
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
        [string] $ClassifierActivation = '',
        [string] $WhatsAppReaders = '',
        [string] $SqlMode = '',
        # 'fail' makes the fixture's database bootstrap fail.
        [string] $Bootstrap = '',
        # 'fail' leaves the old Web package running at its original SHA.
        [string] $WebDeploy = '',
        [switch] $WithoutCountdownChoice
    )
    if (-not $WithoutCountdownChoice -and $Arguments -contains '-Execute' -and $Arguments -notcontains '-CountdownMinutes' -and $Arguments -notcontains '-SkipCountdown') { $Arguments += '-SkipCountdown' }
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
    if ($WhatsAppReaders) { $environment['PEGASUS_WHATSAPP_READERS'] = $WhatsAppReaders }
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
    $env:PEGASUS_TEST_SQL_MODE = $SqlMode
    $env:PEGASUS_TEST_BOOTSTRAP = $Bootstrap
    $env:PEGASUS_TEST_WEB_DEPLOY = $WebDeploy
    try {
        $output = @(& pwsh -NoLogo -NoProfile -File $releaseScript @Arguments -RepositoryRoot $WorkRoot -PollSeconds 0 2>&1 | ForEach-Object { "$_" })
        $exitCode = $LASTEXITCODE
    }
    finally {
        $env:PATH = $savedPath
        foreach ($name in 'PEGASUS_TEST_AZ_ARGUMENTS_PATH', 'PEGASUS_TEST_RELEASE_STATE_PATH', 'PEGASUS_TEST_AZD_VALUES_PATH',
            'PEGASUS_TEST_AZ_COMPILED_TEMPLATE_PATH', 'PEGASUS_TEST_AZ_SETTING_NAMES', 'PEGASUS_TEST_MIGRATION_HEAD',
            'PEGASUS_TEST_REAL_SMOKE_PATH', 'PEGASUS_TEST_FULL_SMOKE', 'PEGASUS_TEST_SQL_MODE', 'PEGASUS_TEST_BOOTSTRAP', 'PEGASUS_TEST_WEB_DEPLOY') {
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
        [string] $KeyVaultWarning = '',
        # The classifier's function lists in order: empty, fail, mail or both.
        [string[]] $FunctionLists = @()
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
    $env:PEGASUS_TEST_AZ_FUNCTION_LISTS = $FunctionLists -join ','
    try {
        $output = @(& pwsh -NoLogo -NoProfile -File $Script @Arguments 2>&1 | ForEach-Object { "$_" })
        $exitCode = $LASTEXITCODE
    }
    finally {
        $env:PATH = $savedPath
        foreach ($name in 'PEGASUS_TEST_AZ_ARGUMENTS_PATH', 'PEGASUS_TEST_AZ_SETTINGS_PATH', 'PEGASUS_TEST_AZD_VALUES_PATH',
            'PEGASUS_TEST_AZ_COMPILED_TEMPLATE_PATH', 'PEGASUS_TEST_AZ_CLASSIFIER_STATE', 'PEGASUS_TEST_AZ_KV_REFS_JSON',
            'PEGASUS_TEST_AZ_KV_RESOLVED_JSON', 'PEGASUS_TEST_AZ_KV_RESOLVE_ON_ATTEMPT', 'PEGASUS_TEST_AZ_KV_COUNTER_PATH',
            'PEGASUS_TEST_AZ_KV_WARNING', 'PEGASUS_TEST_AZ_FUNCTION_LISTS') {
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

function Invoke-VersionReadBack {
    # The full smoke's Function App read-back, alone: the rest of the full smoke
    # reads SQL and the public origin, which no fake can answer. The probe
    # replaces the one HTTP read: each app answers in order, the last answer
    # repeating. An answer is a source SHA, at version 1.1.0 unless another
    # follows it after a space; an empty one is a 503 with an error page.
    param(
        [Parameter(Mandatory)][System.Collections.IDictionary] $Answers,
        [Parameter(Mandatory)][string] $ExpectedSourceRevision,
        [string] $ClassifierState = 'Running',
        [string[]] $FunctionLists = @(),
        [int] $TimeoutSeconds = 60,
        [int] $PollSeconds = 0
    )

    $probe = Join-Path $root 'read-versions.ps1'
    $answersPath = Join-Path $root 'version-answers.json'
    $readsPath = Join-Path $root 'version-reads.txt'
    Set-Content -LiteralPath $answersPath -Value (ConvertTo-Json -InputObject $Answers -Depth 3) -Encoding ascii
    Remove-Item -LiteralPath $readsPath -ErrorAction SilentlyContinue
    Set-Content -LiteralPath $probe -Encoding ascii -Value @'
param([string] $Platform, [string] $Sha, [int] $TimeoutSeconds, [int] $PollSeconds, [string] $AnswersPath, [string] $ReadsPath)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. $Platform
function Read-PegasusVersionEndpoint {
    param([uri] $Uri, [int] $TimeoutSeconds)
    $app = if ($Uri.Host.Contains('-worker-')) { 'worker' } else { 'classifier' }
    Add-Content -LiteralPath $ReadsPath -Value "$app $($Uri.AbsoluteUri) $TimeoutSeconds"
    $queued = @((Get-Content -Raw -LiteralPath $AnswersPath | ConvertFrom-Json).$app)
    $asked = @(Get-Content -LiteralPath $ReadsPath | Where-Object { $_.StartsWith("$app ") }).Count
    $sha, $version = ([string]$queued[[Math]::Min($asked, $queued.Count) - 1]) -split ' ', 2
    if (-not $version) { $version = '1.1.0' }
    if (-not $sha) {
        return [pscustomobject]@{ Status = 503; Body = "<!DOCTYPE html>`n<title>Unavailable</title>"; Error = '' }
    }
    $body = @{ version = $version; sourceSha = $sha } | ConvertTo-Json -Compress
    return [pscustomobject]@{ Status = 200; Body = $body; Error = '' }
}
Assert-PegasusFunctionAppVersions -SubscriptionId 'e6076573-23a5-46a8-acef-7e22d264e5db' `
    -ResourceGroupName 'rg-pegasus-prod' -ExpectedSourceRevision $Sha -ExpectedVersion '1.1.0' `
    -WorkerBaseUri 'https://pegasus-prod-worker-252ow37gij.azurewebsites.net/' `
    -ClassifierAppName 'pegasus-prod-classifier-252ow37gij' `
    -ClassifierBaseUri 'https://pegasus-prod-classifier-252ow37gij.azurewebsites.net/' `
    -TimeoutSeconds $TimeoutSeconds -PollSeconds $PollSeconds
'@
    $result = Invoke-Isolated -Script $probe -Settings (New-ExactSettings 'true') -ClassifierState $ClassifierState `
        -FunctionLists $FunctionLists -Arguments @(
            '-Platform', (Join-Path $PSScriptRoot 'PegasusPlatform.ps1'), '-Sha', $ExpectedSourceRevision,
            '-TimeoutSeconds', "$TimeoutSeconds", '-PollSeconds', "$PollSeconds",
            '-AnswersPath', $answersPath, '-ReadsPath', $readsPath)
    $reads = @(if (Test-Path -LiteralPath $readsPath) { Get-Content -LiteralPath $readsPath })
    $result | Add-Member -NotePropertyName VersionReads -NotePropertyValue $reads
    return $result
}

function Get-VersionReadCount {
    param([Parameter(Mandatory)][object] $Result, [Parameter(Mandatory)][ValidateSet('worker', 'classifier')][string] $App)
    $url = "https://pegasus-prod-$App-252ow37gij.azurewebsites.net/api/diagnostics/version"
    return @($Result.VersionReads | Where-Object { $_.StartsWith("$App $url ") }).Count
}

function Get-FunctionListCount {
    param([Parameter(Mandatory)][object] $Result)
    return [regex]::Matches($Result.AzureArguments, 'functionapp function list').Count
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
    # Doctor's feed probe must not be satisfied by the machine's package cache,
    # and it reports a failed restore without echoing command output.
    $doctorBin = Join-Path $root 'doctor-bin'
    New-Item -ItemType Directory -Force -Path $doctorBin | Out-Null
    if ($IsWindows) {
        Set-Content -LiteralPath (Join-Path $doctorBin 'dotnet.cmd') -Encoding ascii -Value @'
@echo off
if "%1"=="--list-sdks" (echo 10.0.302 [fixture]& exit /b 0)
if "%1"=="restore" (echo fixture-sensitive-output& exit /b %PEGASUS_TEST_FEED_EXIT%)
exit /b 0
'@
    }
    else {
        $fakeDotnet = Join-Path $doctorBin 'dotnet'
        Set-Content -LiteralPath $fakeDotnet -Encoding ascii -Value @'
#!/bin/sh
if [ "$1" = "--list-sdks" ]; then echo '10.0.302 [fixture]'; exit 0; fi
if [ "$1" = "restore" ]; then echo 'fixture-sensitive-output'; exit "$PEGASUS_TEST_FEED_EXIT"; fi
exit 0
'@
        & chmod +x $fakeDotnet
        if ($LASTEXITCODE -ne 0) { throw 'Unable to make the fake dotnet executable.' }
    }
    $savedDoctorPath = $env:PATH
    try {
        $env:PATH = $doctorBin + [IO.Path]::PathSeparator + $savedDoctorPath
        $doctorFailures = @()
        foreach ($feedExit in '0', '1') {
            $env:PEGASUS_TEST_FEED_EXIT = $feedExit
            $doctorOutput = ConvertTo-SingleLine (@(& pwsh -NoLogo -NoProfile -File (Join-Path $PSScriptRoot 'Invoke-Doctor.ps1') -Profile Offline 2>&1 | ForEach-Object { "$_" }) -join "`n")
            $expectedLabel = if ($feedExit -eq '0') { '[PASS]' } else { '[WARN]' }
            Assert-True ($doctorOutput.Contains("$expectedLabel Collision Engineers NuGet feed:")) 'Doctor shared feed probe' 'did not report the restore result.' $doctorOutput
            Assert-True (-not $doctorOutput.Contains('fixture-sensitive-output')) 'Doctor shared feed probe' 'printed restore output.' $doctorOutput
            $failureMatch = [regex]::Match($doctorOutput, 'failed (\d+) prerequisite check\(s\)')
            Assert-True ($failureMatch.Success -or $doctorOutput.Contains('Pegasus Doctor Offline passed.')) 'Doctor shared feed probe' 'did not complete its report.' $doctorOutput
            $doctorFailures += if ($failureMatch.Success) { [int]$failureMatch.Groups[1].Value } else { 0 }
        }
        Assert-True ($doctorFailures[0] -eq $doctorFailures[1]) 'Doctor shared feed probe' 'counted the failed feed as a required check.'
    }
    finally {
        $env:PATH = $savedDoctorPath
        Remove-Item Env:PEGASUS_TEST_FEED_EXIT -ErrorAction SilentlyContinue
    }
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
    $case = 'Running classifier with no WhatsApp credential'
    Assert-True ($result.ExitCode -ne 0 -and $result.Output.Contains('Missing WA_CLASSIFIER_CLIENT_SECRET')) $case 'did not refuse a missing reference.' $result.Diagnostic

    $result = Invoke-WorkerSmoke -Settings (New-ExactSettings 'false') -ExpectedActivation 'approved-live-worker' -ExpectedClassifierState 'Running' -ClassifierState 'Running' `
        -KeyVaultRefsJson '{"value":[{"name":"WA_CLASSIFIER_CLIENT_SECRET","properties":{"status":"Resolved"}}]}'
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

    $result = Invoke-WorkerSmoke -Settings (New-ExactSettings 'true') -ExpectedActivation 'disabled' -ExpectedClassifierState 'Stopped'
    $case = 'Classifier absent'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Classifier Function App absent; no state to check.')) $case 'did not report the absent classifier.' $result.Diagnostic
    Assert-True (-not $result.AzureArguments.Contains('resource show')) $case 'read a state for an absent classifier.' $result.Diagnostic

    # --- The Function Apps' version read-back ---------------------------------

    $released = 'b' * 40
    $stale = 'c' * 40

    $result = Invoke-VersionReadBack -ExpectedSourceRevision $released -Answers @{ worker = @($released); classifier = @($released) }
    $case = 'Worker and classifier at the release'
    Assert-True ($result.Output.Contains('Mail and WhatsApp classifier timers indexed.')) $case 'did not check both timers.' $result.Diagnostic
    Assert-True ($result.ExitCode -eq 0) $case 'should pass.' $result.Diagnostic
    foreach ($app in 'Worker', 'Classifier') {
        Assert-True ($result.Output.Contains("$app version read-back passed: $released")) $case "did not report the $app." $result.Diagnostic
    }
    Assert-True (@($result.VersionReads | Where-Object { $_.EndsWith(' 30') }).Count -eq 2) $case 'did not limit each read to 30 seconds.' $result.Diagnostic

    # An app at the release can still be indexing: an empty list and one that
    # cannot be read are read again, within the app's bound.
    $result = Invoke-VersionReadBack -ExpectedSourceRevision $released -FunctionLists @('empty', 'fail', 'both') `
        -Answers @{ worker = @($released); classifier = @($released) }
    $case = 'Classifier timers indexed on a later read'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass once both timers are listed.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Mail and WhatsApp classifier timers indexed.')) $case 'did not report both timers.' $result.Diagnostic
    Assert-True ((Get-FunctionListCount $result) -eq 3) $case 'did not read the list until both timers were in it.' $result.Diagnostic

    $result = Invoke-VersionReadBack -ExpectedSourceRevision $released -FunctionLists @('mail') -TimeoutSeconds 2 -PollSeconds 1 `
        -Answers @{ worker = @($released); classifier = @($released) }
    $case = 'WhatsApp timer never indexed'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail at the bound.' $result.Diagnostic
    Assert-True ($result.Output.Contains('did not index classifyWhatsApp within 2 seconds; last seen: indexed classify.')) $case 'did not name the missing timer and what was listed.' $result.Diagnostic
    Assert-True ((Get-FunctionListCount $result) -gt 1) $case 'did not keep reading until the bound.' $result.Diagnostic

    $result = Invoke-VersionReadBack -ExpectedSourceRevision $released -FunctionLists @('fail') -TimeoutSeconds 0 `
        -Answers @{ worker = @($released); classifier = @($released) }
    $case = 'Classifier function list never readable'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail at the bound.' $result.Diagnostic
    Assert-True ($result.Output.Contains('did not index classify and classifyWhatsApp within 0 seconds; last seen: the function list could not be read.')) $case 'did not say the list could not be read.' $result.Diagnostic

    $result = Invoke-VersionReadBack -ExpectedSourceRevision $released -Answers @{ worker = @($stale, $released); classifier = @('', $released) }
    $case = 'First answer stale or missing, then the release'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass.' $result.Diagnostic
    foreach ($app in 'worker', 'classifier') {
        Assert-True ((Get-VersionReadCount $result $app) -eq 2) $case "did not read the $app again." $result.Diagnostic
    }

    $result = Invoke-VersionReadBack -ExpectedSourceRevision $released -TimeoutSeconds 0 -Answers @{ worker = @($stale); classifier = @($released) }
    $case = 'Stale Worker'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail.' $result.Diagnostic
    Assert-True ($result.Output.Contains("The Worker did not report version 1.1.0 at source SHA $released")) $case 'did not name the app and the expected SHA.' $result.Diagnostic
    Assert-True ($result.Output.Contains("last seen: version 1.1.0, source SHA $stale")) $case 'did not name the SHA last seen.' $result.Diagnostic

    $result = Invoke-VersionReadBack -ExpectedSourceRevision $released -TimeoutSeconds 0 -Answers @{ worker = @("$released 1.0.0"); classifier = @($released) }
    $case = 'Worker at the commit under an earlier version'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail.' $result.Diagnostic
    Assert-True ($result.Output.Contains("last seen: version 1.0.0, source SHA $released")) $case 'did not name the version last seen.' $result.Diagnostic

    $result = Invoke-VersionReadBack -ExpectedSourceRevision $released -TimeoutSeconds 2 -PollSeconds 1 -Answers @{ worker = @(''); classifier = @($released) }
    $case = 'Worker not answering until the bound'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail.' $result.Diagnostic
    Assert-True ($result.Output.Contains("The Worker did not report version 1.1.0 at source SHA $released")) $case 'did not name the app and the expected SHA.' $result.Diagnostic
    Assert-True ($result.Output.Contains('last seen: HTTP status 503 <!DOCTYPE html>.')) $case 'did not name the status and first line last seen.' $result.Diagnostic
    Assert-True (-not $result.Output.Contains('<title>')) $case 'echoed the whole error page.' $result.Diagnostic
    Assert-True ((Get-VersionReadCount $result 'worker') -gt 1) $case 'did not keep reading until the bound.' $result.Diagnostic

    $result = Invoke-VersionReadBack -ExpectedSourceRevision $released -TimeoutSeconds 0 -Answers @{ worker = @($released); classifier = @($stale) }
    $case = 'Stale classifier'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail.' $result.Diagnostic
    Assert-True ($result.Output.Contains("The Classifier did not report version 1.1.0 at source SHA $released")) $case 'did not name the app and the expected SHA.' $result.Diagnostic
    Assert-True ($result.Output.Contains("last seen: version 1.1.0, source SHA $stale")) $case 'did not name the SHA last seen.' $result.Diagnostic

    $result = Invoke-VersionReadBack -ExpectedSourceRevision $released -ClassifierState '' -Answers @{ worker = @($released) }
    $case = 'No classifier app to read back'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Classifier Function App absent; no version to read.')) $case 'did not report the absent classifier.' $result.Diagnostic
    Assert-True ((Get-VersionReadCount $result 'classifier') -eq 0) $case 'read a version from an absent classifier.' $result.Diagnostic

    # A listener that accepts the connection and never answers.
    $case = 'A hung version read'
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    try {
        $waited = [Diagnostics.Stopwatch]::StartNew()
        $read = Read-PegasusVersionEndpoint -TimeoutSeconds 1 `
            -Uri "http://127.0.0.1:$($listener.LocalEndpoint.Port)/api/diagnostics/version"
        Assert-True ($read.Status -eq 0 -and [bool]$read.Error) $case 'should report an error.' "$read"
        Assert-True ($waited.Elapsed.TotalSeconds -lt 15) $case 'outlasted its time limit.' "$($waited.Elapsed)"
    }
    finally { $listener.Stop() }

    # No fake can run the whole full smoke, so this reads its syntax tree: the
    # read-back is called, after the Web App's version check.
    $case = 'Full smoke reads the Function App versions'
    $tokens = $null
    $parseErrors = $null
    $smoke = [Management.Automation.Language.Parser]::ParseFile($productionSmoke, [ref]$tokens, [ref]$parseErrors)
    $calls = @($smoke.FindAll({
                param($node)
                $node -is [Management.Automation.Language.CommandAst] -and
                    $node.GetCommandName() -ceq 'Assert-PegasusFunctionAppVersions'
            }, $true))
    $webCheck = $smoke.Extent.Text.IndexOf('The deployed version endpoint does not match', [StringComparison]::Ordinal)
    Assert-True ($calls.Count -eq 1) $case 'does not call the read-back once.'
    Assert-True ($webCheck -ge 0 -and $calls[0].Extent.StartOffset -gt $webCheck) $case 'does not call it after the Web App version check.'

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

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments $executeNormal -Estate (New-Estate -NewSha $releaseSha) -MigrationHead $identity -WithoutCountdownChoice
    Assert-True ($result.ExitCode -ne 0 -and $result.Output.Contains('Choose exactly one')) 'Countdown choice required' 'did not refuse a missing choice.' $result.Diagnostic
    Assert-NoCall -Result $result -Case 'Countdown choice required' -Patterns $writes
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments ($executeNormal + @('-CountdownMinutes', '15', '-SkipCountdown')) -Estate (New-Estate -NewSha $releaseSha) -MigrationHead $identity
    Assert-True ($result.ExitCode -ne 0 -and $result.Output.Contains('Choose exactly one')) 'Countdown choices conflict' 'did not refuse both choices.' $result.Diagnostic
    Assert-NoCall -Result $result -Case 'Countdown choices conflict' -Patterns $writes

    foreach ($invalid in '0', '16') {
        $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments ($executeNormal + @('-CountdownMinutes', $invalid)) -Estate (New-Estate -NewSha $releaseSha) -MigrationHead $identity
        Assert-True ($result.ExitCode -ne 0) "Invalid countdown $invalid" 'did not reject the duration.' $result.Diagnostic
        Assert-NoCall -Result $result -Case "Invalid countdown $invalid" -Patterns $writes
    }
    foreach ($choice in 'skip', 'minutes') {
        $option = if ($choice -eq 'skip') { @('-SkipCountdown') } else { @('-CountdownMinutes', '1') }
        $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments (@('-PromoteOnly', '-ApprovedReleaseSha', $releaseSha) + $option) -Estate (New-Estate -NewSha $releaseSha)
        Assert-True ($result.ExitCode -ne 0) 'Promotion-only rejects countdown options' 'did not reject the option.' $result.Diagnostic
        Assert-NoCall -Result $result -Case 'Promotion-only rejects countdown options' -Patterns $writes
    }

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

    $firstRelease = @('-Execute', '-Version', '1.0.0', '-Route', 'Normal', '-ApprovedReleaseSha', $releaseSha, '-ApprovedManifestSha256', $artifacts.ManifestSha256)
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments $firstRelease -Estate (New-Estate -NewSha $releaseSha) -MigrationHead $identity
    $case = 'Normal route refuses a missing retained environment without provision'
    Assert-True ($result.ExitCode -ne 0 -and $result.Output.Contains('Provision is needed')) $case 'did not refuse the missing baseline.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns ($writes + @('sql countdown*', 'bootstrap *'))

    # Subsequent no-provision cases have a retained environment matching the
    # fixture, as a previous release would have left it.
    $baseline = Join-Path $fixture.Work 'artifacts/releases/release-1.0.0-aaaaaaaa'
    New-Item -ItemType Directory -Force -Path $baseline | Out-Null
    $baselineHash = (Get-FileHash -LiteralPath (Join-Path $fixture.Work '.azure/pegasus-prod/.env') -Algorithm SHA256).Hash
    Set-Content -LiteralPath (Join-Path $baseline 'azd-env.sha256') -Value $baselineHash -Encoding ascii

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

    $sharedRecordPath = Join-Path $worktree "artifacts/releases/$releaseVersion/release-record.json"
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments ($executeNormal + @('-CountdownMinutes', '1')) -Estate (New-Estate -NewSha $releaseSha) -MigrationHead $identity
    $case = 'Countdown precedes normal deployment and retains maintenance row on post-T=0 failure'
    Assert-True ((Get-CallIndex -Calls $result.Calls -Pattern 'sql countdown-acquire') -ge 0) $case 'did not schedule.' $result.Diagnostic
    Assert-True ((Get-CallIndex -Calls $result.Calls -Pattern 'sql countdown-wait') -gt (Get-CallIndex -Calls $result.Calls -Pattern 'sql countdown-acquire')) $case 'did not wait.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns @('sql countdown-clear*')
    Assert-True ($result.Output.Contains('Down for maintenance page remains active') -and $result.Output.Contains('-ClearMaintenance -ReleaseId')) $case 'did not print the maintenance retention guidance.' $result.Diagnostic
    $normalWrite = Get-CallIndex -Calls $result.Calls -Pattern 'az webapp deploy*'
    $normalWait = Get-CallIndex -Calls $result.Calls -Pattern 'sql countdown-wait'
    Assert-True ($normalWrite -ge 0 -and $normalWait -ge 0 -and $normalWrite -gt $normalWait) $case 'the first Web deployment did not follow the wait.' $result.Diagnostic
    Remove-Item -LiteralPath $sharedRecordPath -Force -ErrorAction SilentlyContinue

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments ($executeDestructive + @('-ApprovedOldWebSourceSha', $oldWebSha, '-CountdownMinutes', '1')) -Estate (New-Estate -NewSha $releaseSha) -MigrationHead $identity
    $case = 'Countdown precedes destructive containment and retains maintenance row on failure'
    $waitIndex = Get-CallIndex -Calls $result.Calls -Pattern 'sql countdown-wait'
    $workerIndex = Get-CallIndex -Calls $result.Calls -Pattern 'az functionapp config appsettings set*'
    Assert-True ($waitIndex -ge 0 -and $workerIndex -ge 0 -and $waitIndex -lt $workerIndex) $case 'did not precede worker changes.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns @('sql countdown-clear*')
    Assert-True ($result.Output.Contains('-ClearMaintenance -ReleaseId')) $case 'did not print the clear command.' $result.Diagnostic
    Remove-Item -LiteralPath $sharedRecordPath -Force -ErrorAction SilentlyContinue

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments ($executeNormal + @('-CountdownMinutes', '1')) -Estate (New-Estate -NewSha $releaseSha) -MigrationHead $identity -SqlMode 'fail-wait'
    $case = 'Pre-T=0 failure clears the countdown row with read-back and deploys nothing'
    Assert-True ($result.ExitCode -ne 0 -and $result.Output.Contains('Fixture wait failed')) $case 'did not fail during wait.' $result.Diagnostic
    Assert-Order -Result $result -Case $case -Patterns @('sql countdown-acquire', 'sql countdown-wait', 'sql countdown-clear*', 'sql maintenance-readback')
    Assert-NoCall -Result $result -Case $case -Patterns $writes
    Remove-Item -LiteralPath $sharedRecordPath -Force -ErrorAction SilentlyContinue

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments ($executeNormal + @('-CountdownMinutes', '1')) -Estate (New-Estate -NewSha $releaseSha) -MigrationHead $identity -SqlMode 'fail-wait-and-clear'
    $case = 'Pre-T=0 failed clear retries and prints ACTION REQUIRED -ClearMaintenance'
    Assert-True ($result.ExitCode -ne 0 -and $result.Output.Contains('ACTION REQUIRED') -and $result.Output.Contains('-ClearMaintenance -ReleaseId') -and $result.Output.Contains('will go up at the deadline')) $case 'did not warn loudly about failed pre-T=0 clear.' $result.Diagnostic
    Assert-True ((Get-CallCount $result.Calls 'sql countdown-clear*') -eq 4) $case 'did not retry the clear four times.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes
    Remove-Item -LiteralPath $sharedRecordPath -Force -ErrorAction SilentlyContinue

    # H1: A release that failed after T=0 while old Web is still Running resumes under its own
    # persisted ReleaseId without a second countdown; a different release's row still refuses.
    $ownId = '33333333-3333-3333-3333-333333333333'
    ConvertTo-Json -InputObject ([ordered]@{ _maintenanceReleaseId = $ownId }) -Depth 2 | Set-Content -LiteralPath $sharedRecordPath -Encoding utf8NoBOM
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments ($executeNormal + @('-CountdownMinutes', '1')) -Estate (New-Estate -NewSha $releaseSha) -MigrationHead $identity -SqlMode 'own-active'
    $case = 'Resumed release with own active row while old Web is Running skips countdown'
    Assert-True ((Get-CallIndex -Calls $result.Calls -Pattern 'sql maintenance-check-own') -ge 0) $case 'did not verify own maintenance row.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns @('sql countdown-acquire', 'sql countdown-wait', 'sql countdown-clear*')
    Assert-True ((Get-CallIndex -Calls $result.Calls -Pattern 'az webapp deploy*') -ge 0) $case 'did not continue into Web deployment.' $result.Diagnostic
    Remove-Item -LiteralPath $sharedRecordPath -Force -ErrorAction SilentlyContinue

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments ($executeNormal + @('-CountdownMinutes', '1')) -Estate (New-Estate -NewSha $releaseSha) -MigrationHead $identity -SqlMode 'other-scheduled'
    $case = 'Different release active row still refuses acquisition'
    Assert-True ($result.ExitCode -ne 0 -and $result.Output.Contains('A shutdown countdown is already scheduled.')) $case 'did not refuse a foreign active row.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns ($writes + @('sql countdown-clear*'))
    Remove-Item -LiteralPath $sharedRecordPath -Force -ErrorAction SilentlyContinue

    # H2: Post-smoke failed clear retries, writes Maintenance clear record row, prints ACTION REQUIRED, and does NOT promote main.
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments ($executeNormal + @('-CountdownMinutes', '1')) -Estate (New-Estate -NewSha $releaseSha) -MigrationHead $identity -FullSmoke 'pass' -SqlMode 'fail-clear'
    $case = 'Post-smoke failed clear retries, warns loudly, records failure and stops before promotion'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail when post-smoke clear fails.' $result.Diagnostic
    Assert-True ((Get-CallCount $result.Calls 'sql countdown-clear*') -eq 4) $case 'did not retry the post-smoke clear four times.' $result.Diagnostic
    Assert-True ($result.Output.Contains('ACTION REQUIRED') -and $result.Output.Contains('-ClearMaintenance -ReleaseId') -and $result.Output.Contains('Promotion of main was NOT run')) $case 'did not warn loudly about failed post-smoke clear.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Maintenance clear FAILED')) $case 'did not print the failed Maintenance clear record row.' $result.Diagnostic
    Assert-True ((& git -C $fixture.Bare rev-parse main).Trim() -eq $fixture.MainSha) $case 'promoted main despite failed maintenance clear.' $result.Diagnostic
    $failedClearRecord = Get-Content -Raw -LiteralPath $sharedRecordPath | ConvertFrom-Json
    Assert-True ($null -ne $failedClearRecord.PSObject.Properties['Maintenance clear'] -and ([string]$failedClearRecord.'Maintenance clear').Contains('FAILED')) $case 'did not record Maintenance clear failure in release-record.json.' $result.Diagnostic
    Remove-Item -LiteralPath $sharedRecordPath -Force -ErrorAction SilentlyContinue

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments ($executeNormal + @('-SkipCountdown')) -Estate (New-Estate -NewSha $releaseSha) -MigrationHead $identity -SqlMode 'forbid'
    Assert-NoCall -Result $result -Case 'Skip touches no schedule' -Patterns @('sql countdown-*')
    Assert-True ((Get-CallIndex -Calls $result.Calls -Pattern 'az webapp deploy*') -ge 0) 'Skip touches no schedule' 'did not reach deployment.' $result.Diagnostic
    Remove-Item -LiteralPath $sharedRecordPath -Force -ErrorAction SilentlyContinue

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments ($executeNormal + @('-CountdownMinutes', '1')) -Estate (New-Estate -NewSha $releaseSha) -MigrationHead $identity -SqlMode 'fail-acquire'
    Assert-True ($result.ExitCode -ne 0 -and $result.Output.Contains('Fixture acquisition failed')) 'Failed acquisition' 'did not fail.' $result.Diagnostic
    Assert-NoCall -Result $result -Case 'Failed acquisition' -Patterns ($writes + @('sql countdown-clear*'))
    Remove-Item -LiteralPath $sharedRecordPath -Force -ErrorAction SilentlyContinue

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments ($executeNormal + @('-CountdownMinutes', '1')) -Estate (New-Estate -NewSha $releaseSha -WebSourceSha $releaseSha) -MigrationHead $identity -SqlMode 'forbid'
    Assert-NoCall -Result $result -Case 'Already activated release does not wait again' -Patterns @('sql countdown-*')
    Remove-Item -LiteralPath $sharedRecordPath -Force -ErrorAction SilentlyContinue

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments ($executeDestructive + @('-ApprovedOldWebSourceSha', $oldWebSha, '-CountdownMinutes', '1')) -Estate (New-Estate -NewSha $releaseSha -WebState 'Stopped' -WebServing $false) -MigrationHead $identity
    Assert-NoCall -Result $result -Case 'Resumed stopped release does not wait again' -Patterns @('sql countdown-acquire', 'sql countdown-wait', 'sql countdown-clear*')
    Remove-Item -LiteralPath $sharedRecordPath -Force -ErrorAction SilentlyContinue

    $manualId = '22222222-2222-2222-2222-222222222222'
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-ClearMaintenance', '-ReleaseId', $manualId) -Estate (New-Estate -NewSha $releaseSha) -MigrationHead $identity -WithoutCountdownChoice
    $case = 'Manual -ClearMaintenance with -ReleaseId clears and reads back empty'
    Assert-True ($result.ExitCode -eq 0 -and $result.Output.Contains('Maintenance schedule cleared and read back empty')) $case 'did not clear and read back.' $result.Diagnostic
    Assert-Order -Result $result -Case $case -Patterns @("sql countdown-clear $manualId", 'sql maintenance-readback')
    Assert-NoCall -Result $result -Case $case -Patterns $writes

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-ClearMaintenance') -Estate (New-Estate -NewSha $releaseSha) -MigrationHead $identity -WithoutCountdownChoice
    $case = 'Manual -ClearMaintenance without -ReleaseId clears Slot 1 and reads back empty'
    Assert-True ($result.ExitCode -eq 0 -and $result.Output.Contains('Maintenance schedule cleared and read back empty')) $case 'did not clear all.' $result.Diagnostic
    Assert-Order -Result $result -Case $case -Patterns @('sql maintenance-clear-all', 'sql maintenance-readback')

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-ClearMaintenance', '-ReleaseId', $manualId) -Estate (New-Estate -NewSha $releaseSha) -MigrationHead $identity -SqlMode 'clear-leftover' -WithoutCountdownChoice
    $case = 'Manual -ClearMaintenance fails when read-back still finds a row'
    Assert-True ($result.ExitCode -ne 0 -and $result.Output.Contains('still holds ReleaseId 11111111-1111-1111-1111-111111111111')) $case 'did not fail on non-empty read-back.' $result.Diagnostic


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
    Assert-True ($result.Output.Contains('1.3.0 is not one step above the live v1.0.0: the next versions are 1.0.1 (PATCH), 1.1.0 (MINOR) or 2.0.0 (MAJOR, only on the operator''s word)')) $case 'did not name the next versions.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes
    Assert-True ((& git -C $fixture.Bare rev-parse main).Trim() -eq $fixture.MainSha) $case 'promoted before refusing.' $result.Diagnostic

    # The explicitly named MAJOR is valid after operator approval; this case
    # then proves it still needs a manifest built with that exact version.
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Estate (New-Estate -NewSha $releaseSha) -MigrationHead $identity `
        -Arguments @('-Execute', '-Version', '2.0.0', '-Route', 'Normal', '-ApprovedReleaseSha', $releaseSha, '-ApprovedManifestSha256', $artifacts.ManifestSha256)
    $case = 'MAJOR version the manifest was not built for'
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

    # #3128: a run that failed between the two stops left the old Web Running
    # and the Worker Stopped. The same line starts the Worker, its census
    # disabled, publishes the package, contains again and reaches the migration.
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments ($executeDestructive + @('-ApprovedOldWebSourceSha', $oldWebSha)) `
        -Estate (New-Estate -NewSha $releaseSha -WorkerState 'Stopped' -WorkerDisabled 'true' -ClassifierState 'Stopped') -MigrationHead 'old'
    $case = 'Destructive route resumed with the Worker stopped and the old Web running'
    Assert-True ($result.ExitCode -ne 0) $case 'should stop at the fixture bundle.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Restore point recorded:')) $case 'did not reach the migration.' $result.Diagnostic
    Assert-Order -Result $result -Case $case -Patterns @(
        'az functionapp config appsettings set*=true*',
        'az functionapp config appsettings list*AzureWebJobs*',
        'az functionapp start*--name pegasus-prod-worker-252ow37gij*',
        'az functionapp deployment source config-zip*--name pegasus-prod-worker-252ow37gij*',
        'az functionapp stop*--name pegasus-prod-worker-252ow37gij*',
        'az webapp stop*')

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
        'az functionapp deployment source config-zip*--name pegasus-prod-worker-252ow37gij*',
        'az functionapp start*--name pegasus-prod-classifier-252ow37gij*',
        'az functionapp deployment source config-zip*--name pegasus-prod-classifier-252ow37gij*')
    Assert-True ((Get-CallCount $result.Calls 'azd provision*') -eq 1) $case 'provisioned other than once.' $result.Diagnostic
    Assert-True ((Get-CallIndex $result.Calls 'az webapp start*') -gt (Get-CallIndex $result.Calls 'az webapp deploy*')) $case 'started the site before the new package was on it.' $result.Diagnostic
    # #1857: the census written outside Bicep is invisible to azd's state
    # comparison, so the destructive provision applies the template.
    Assert-True ((Get-CallCount $result.Calls 'azd provision*--no-state*') -eq 1) $case 'did not provision with --no-state.' $result.Diagnostic
    Assert-True ([string]$result.Estate.worker.disabled -eq 'false') $case 'left the Worker census disabled after its provision.' $result.Diagnostic

    # #3128: the migration applied and the database bootstrap failed. A resumed
    # run finds the head at the candidate's, and runs the bootstrap again before
    # web.zip deploys until the record shows it passed.
    Remove-Item -LiteralPath $sharedRecordPath -Force -ErrorAction SilentlyContinue
    $resumedAfterSql = $executeDestructive + @('-ApprovedOldWebSourceSha', $oldWebSha)
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments $resumedAfterSql -MigrationHead $identity -Bootstrap 'fail' `
        -Estate (New-Estate -NewSha $releaseSha -WebState 'Stopped' -WebServing $false -WorkerState 'Stopped' -WorkerDisabled 'true' -ClassifierState 'Stopped')
    $case = 'Destructive route resumed with the database bootstrap still failing'
    Assert-True ($result.ExitCode -ne 0 -and $result.Output.Contains('Database bootstrap failed.')) $case 'did not stop at the bootstrap.' $result.Diagnostic
    Assert-True ((Get-CallIndex $result.Calls 'bootstrap pegasus-prod *') -ge 0) $case 'did not run the bootstrap again.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns @('az webapp deploy*', 'azd provision*', 'az webapp start*', 'az functionapp start*')

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments $resumedAfterSql -MigrationHead $identity `
        -Estate (New-Estate -NewSha $releaseSha -WebState 'Stopped' -WebServing $false -WorkerState 'Stopped' -WorkerDisabled 'true' -ClassifierState 'Stopped')
    $case = 'Destructive route resumed until the database bootstrap passes'
    Assert-Order -Result $result -Case $case -Patterns @('bootstrap pegasus-prod *', 'az webapp deploy*--restart false*')
    $saved = Get-Content -Raw -LiteralPath $sharedRecordPath | ConvertFrom-Json
    Assert-True ($null -ne $saved.PSObject.Properties['Database bootstrap']) $case 'did not record the bootstrap pass.' $result.Diagnostic

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments $resumedAfterSql -MigrationHead $identity `
        -Estate (New-Estate -NewSha $releaseSha -WebState 'Stopped' -WebServing $false -WorkerState 'Stopped' -WorkerDisabled 'true' -ClassifierState 'Stopped')
    $case = 'Destructive route resumed after a recorded database bootstrap'
    Assert-True ((Get-CallIndex $result.Calls 'az webapp deploy*') -ge 0) $case 'did not deploy the Web package.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns @('bootstrap *')
    Remove-Item -LiteralPath $sharedRecordPath -Force -ErrorAction SilentlyContinue

    # #1930: the approved run reads the environment the operator repaired in
    # the primary checkout, not the copy the preflight took.
    $primaryEnvironment = Join-Path $fixture.Work '.azure/pegasus-prod/.env'
    $worktreeEnvironment = Join-Path $worktree '.azure/pegasus-prod/.env'
    Add-Content -LiteralPath $primaryEnvironment -Value 'REPAIRED_AFTER_PREFLIGHT="yes"' -Encoding ascii
    # The retained baseline matches the repaired environment: this case tests
    # refreshing the stale worktree copy without requiring a provision.
    Set-Content -LiteralPath (Join-Path $baseline 'azd-env.sha256') -Value (Get-FileHash -LiteralPath $primaryEnvironment -Algorithm SHA256).Hash -Encoding ascii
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
    Assert-NoCall -Result $result -Case $case -Patterns @('azd provision*', 'azd env set*', 'az webapp stop*', 'az functionapp stop*', 'az functionapp config appsettings set*', '*--track-status*', 'bootstrap *')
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
    Assert-Order -Result $result -Case $case -Patterns @('az webapp stop*', 'az rest*/health/live*', 'az webapp deploy*--restart false*', 'azd provision*', 'az webapp start*', 'az rest*/health/ready*', 'az functionapp deployment source config-zip*')
    Assert-True ((Get-CallCount $result.Calls 'azd provision*') -eq 1) $case 'provisioned other than once.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns @('*--no-state*', 'az webapp deploy*--restart true*')

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments ($executeNormal + @('-Provision')) `
        -Estate (New-Estate -NewSha $releaseSha -WebState 'Stopped' -WebServing $false) -MigrationHead $identity
    $case = 'Normal provision resumes with Web stopped'
    Assert-True ($result.Output.Contains('WEBSITE_RUN_FROM_PACKAGE')) $case 'did not reach full smoke.' $result.Diagnostic
    Assert-Order -Result $result -Case $case -Patterns @('az rest*/health/live*', 'az webapp deploy*--restart false*', 'azd provision*', 'az webapp start*')
    Assert-NoCall -Result $result -Case $case -Patterns @('az webapp stop*', 'az webapp deploy*--restart true*')

    foreach ($withProvision in @($false, $true)) {
        $arguments = @($executeNormal)
        if ($withProvision) { $arguments += '-Provision' }
        $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments $arguments `
            -Estate (New-Estate -NewSha $releaseSha -WebSourceSha $releaseSha) -MigrationHead $identity
        $case = "Normal resume already serving, provision=$withProvision"
        Assert-True ($result.Output.Contains('WEBSITE_RUN_FROM_PACKAGE')) $case 'did not reach full smoke.' $result.Diagnostic
        Assert-NoCall -Result $result -Case $case -Patterns @('az webapp stop*', 'az webapp start*', 'az webapp deploy*')
        Assert-Order -Result $result -Case $case -Patterns @('az rest*/health/ready*', 'az rest*azurewebsites.net/diagnostics/version*', 'az functionapp deployment source config-zip*')
        Assert-True ((Get-CallCount $result.Calls 'azd provision*') -eq [int]$withProvision) $case 'did not honour the approved provision choice.' $result.Diagnostic
    }

    $wrongVersion = New-Estate -NewSha $releaseSha -WebSourceSha $releaseSha
    $wrongVersion.web.releaseVersion = '9.9.9'
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments $executeNormal -Estate $wrongVersion -MigrationHead $identity
    $case = 'Matching SHA with wrong version is not an activated release'
    Assert-True ((Get-CallCount $result.Calls 'az webapp deploy*--restart true*') -eq 1) $case 'skipped a site at the wrong version.' $result.Diagnostic

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments $executeNormal -Estate (New-Estate -NewSha $releaseSha -ClassifierPresent $false) -MigrationHead $identity -ClassifierActivation 'disabled' -EnvironmentWithout 'WHATSAPP_CLASSIFIER_CLIENT_SECRET_URI'
    $case = 'Normal route without a classifier'
    Assert-True ($result.ExitCode -ne 0) $case 'should stop at the full smoke run-from-package read.' $result.Diagnostic
    Assert-True ($result.Output.Contains('WEBSITE_RUN_FROM_PACKAGE')) $case 'did not reach the full smoke.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns @('*--name pegasus-prod-classifier-252ow37gij*')

    # First activation: approved, and no app until the provision makes it. The
    # classifier package goes to that app, and the smoke requires it Running
    # with its WhatsApp reference; the version read-back cases above prove the
    # two functions the smoke then requires of an app that exists.
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments ($executeNormal + @('-Provision')) `
        -Estate (New-Estate -NewSha $releaseSha -ClassifierPresent $false) -MigrationHead $identity
    $case = 'Normal route on classifier first activation'
    Assert-True ($result.ExitCode -ne 0) $case 'should stop at the full smoke run-from-package read.' $result.Diagnostic
    Assert-True ($result.Output.Contains('WEBSITE_RUN_FROM_PACKAGE')) $case 'did not reach the full smoke.' $result.Diagnostic
    Assert-Order -Result $result -Case $case -Patterns @(
        'az webapp stop*',
        'az webapp deploy*--restart false*',
        'azd provision*',
        'az webapp start*',
        'az functionapp deployment source config-zip*--name pegasus-prod-worker-252ow37gij*',
        'az functionapp deployment source config-zip*--name pegasus-prod-classifier-252ow37gij*',
        'az resource show*--name pegasus-prod-classifier-252ow37gij*')
    Assert-True ((Get-CallCount $result.Calls 'azd provision*') -eq 1) $case 'provisioned other than once.' $result.Diagnostic
    Assert-True ([bool]$result.Estate.classifier.present) $case 'the provision did not create the classifier.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Classifier Function App state smoke passed (Running).')) $case 'did not require the classifier Running.' $result.Diagnostic
    foreach ($app in 'classifier', 'web') {
        Assert-True ($result.Output.Contains("Key Vault reference smoke passed (pegasus-prod-$app-252ow37gij: 1 resolved).")) $case "did not require the WhatsApp reference on $app." $result.Diagnostic
    }

    # An additive migration runs before anything is provisioned or deployed;
    # the fixture bundle cannot run, so the run stops there.
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments ($executeNormal + @('-Provision')) -Estate (New-Estate -NewSha $releaseSha) -MigrationHead 'old'
    $case = 'Normal route with an additive migration'
    Assert-True ($result.ExitCode -ne 0) $case 'should stop at the fixture bundle.' $result.Diagnostic
    Assert-True ($result.Output.Contains('applying the additive migration first')) $case 'did not reach the migration.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns @('az webapp deploy*', 'az functionapp deployment source config-zip*', 'azd provision*', 'azd env set*')
    $saved = Get-Content -Raw -LiteralPath $sharedRecordPath | ConvertFrom-Json
    Assert-True ([string]$saved._releaseSqlStarted -ceq "Normal|$releaseSha|$($artifacts.ManifestSha256)") $case 'did not record the release before the migration bundle.' $result.Diagnostic
    Remove-Item -LiteralPath $sharedRecordPath -Force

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
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PromoteOnly', '-ApprovedReleaseSha', $releaseSha) -Estate (New-Estate -NewSha $releaseSha) -SqlMode 'forbid'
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
    Remove-Item -LiteralPath $sharedRecordPath -Force -ErrorAction SilentlyContinue
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments ($executeNormal + @('-CountdownMinutes', '1')) -Estate (New-Estate -NewSha $releaseSha) -MigrationHead $identity -FullSmoke 'pass'
    $case = 'Normal route, smoke passed, clears maintenance after smoke and promotes'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass.' $result.Diagnostic
    Assert-True ($result.Output.Contains('fixture: full smoke passed')) $case 'did not run the full smoke.' $result.Diagnostic
    foreach ($argument in "-ExpectedSourceRevision $releaseSha", '-WorkerBaseUri https://pegasus-prod-worker-252ow37gij.azurewebsites.net/',
        '-ClassifierBaseUri https://pegasus-prod-classifier-252ow37gij.azurewebsites.net/') {
        Assert-True ($result.Output.Contains($argument)) $case "did not give the full smoke $argument." $result.Diagnostic
    }
    Assert-True ($result.Output.Contains("main and v$releaseVersion read back $releaseSha after the smoke")) $case 'did not promote and tag after the smoke.' $result.Diagnostic
    Assert-True ($result.Output.IndexOf('fixture: full smoke passed') -lt $result.Output.IndexOf("read back $releaseSha after the smoke")) $case 'promoted before the smoke.' $result.Diagnostic
    Assert-True ((& git -C $fixture.Bare rev-parse main).Trim() -eq $releaseSha) $case 'did not move main to the released SHA.' $result.Diagnostic
    Assert-True ((& git -C $fixture.Bare rev-parse "v$releaseVersion^{commit}").Trim() -eq $releaseSha) $case 'did not tag the released SHA.' $result.Diagnostic
    Assert-True ((& git -C $fixture.Bare cat-file -t "v$releaseVersion").Trim() -eq 'tag') $case 'the tag is not annotated.' $result.Diagnostic
    Assert-True ((& git -C $fixture.Bare rev-parse dev).Trim() -eq $releaseSha) $case 'moved dev.' $result.Diagnostic
    Assert-Order -Result $result -Case $case -Patterns @('sql countdown-acquire', 'sql countdown-wait', 'az webapp deploy*--restart true*', 'az functionapp deployment source config-zip*--name pegasus-prod-worker-252ow37gij*', 'sql countdown-clear*')
    Assert-True (-not $result.Output.Contains('_maintenanceReleaseId')) $case 'leaked internal maintenance id into printed record.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Maintenance clear cleared at ')) $case 'did not print the Maintenance clear record row.' $result.Diagnostic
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
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments ($executeDestructive + @('-ApprovedOldWebSourceSha', $oldWebSha, '-CountdownMinutes', '1')) `
        -Estate (New-Estate -NewSha $releaseSha) -MigrationHead 'old'
    $case = 'Destructive route, fresh run before a resume'
    Assert-True ($result.ExitCode -ne 0) $case 'should stop at the fixture bundle.' $result.Diagnostic
    Assert-True (Test-Path -LiteralPath $recordPath -PathType Leaf) $case 'did not persist the record beside the manifest (#1945).' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns @('sql countdown-clear*')
    $saved = Get-Content -Raw -LiteralPath $recordPath | ConvertFrom-Json
    foreach ($row in 'Packages', 'Worker deployment', 'Containment', 'Restore point', '_maintenanceReleaseId') {
        Assert-True ($null -ne $saved.PSObject.Properties[$row]) $case "did not persist the '$row' row (#1945)." $result.Diagnostic
    }
    $persistedMaintenanceId = [string]$saved._maintenanceReleaseId
    Assert-True ([string]$saved.'Worker deployment' -eq 'pegasus-prod-worker-252ow37gij-deployment-1') $case 'did not take the Worker deployment id from the CLI warning (#1932).' $result.Diagnostic

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments ($executeDestructive + @('-ApprovedOldWebSourceSha', $oldWebSha, '-CountdownMinutes', '1')) `
        -Estate (New-Estate -NewSha $releaseSha -WebState 'Stopped' -WebServing $false -WorkerState 'Stopped' -WorkerDisabled 'true' -ClassifierState 'Stopped') -MigrationHead $identity -FullSmoke 'pass'
    $case = 'Destructive route resumed after SQL, smoke passed and clears persisted maintenance id'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns @('sql countdown-acquire', 'sql countdown-wait')
    Assert-True ((Get-CallIndex -Calls $result.Calls -Pattern "sql countdown-clear $persistedMaintenanceId") -ge 0) $case 'did not clear the maintenance id persisted by the first run.' $result.Diagnostic
    Assert-True (-not $result.Output.Contains('_maintenanceReleaseId')) $case 'leaked internal maintenance id into printed record.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Maintenance clear cleared at ')) $case 'did not print the Maintenance clear record row.' $result.Diagnostic
    Assert-True ($result.Output.Contains('read back from the earlier run of this release')) $case 'did not read the earlier run''s record back (#1945).' $result.Diagnostic
    # ConvertTo-SingleLine collapses the table's pipes to spaces.
    foreach ($row in 'Containment classifier, Worker and Web stopped and read back at',
        'Restore point ', 'before SQL; earliestRestoreDate 2026-11-01T00:00:00+00:00',
        'Worker deployment pegasus-prod-worker-252ow37gij-deployment-1',
        'Classifier deployment pegasus-prod-classifier-252ow37gij-deployment-1',
        'Web deployment web-deployment-1',
        "Migration head $identity, applied before this run",
        'Provision azd provision --no-state succeeded',
        'Database bootstrap passed at',
        'Smoke passed at') {
        Assert-True ($result.Output.Contains($row)) $case "the printed record lacks '$row'." $result.Diagnostic
    }
    Assert-True ([string]$result.Estate.worker.disabled -eq 'false') $case 'left the Worker census disabled (#1857).' $result.Diagnostic
    Assert-True ((& git -C $fixture.Bare rev-parse main).Trim() -eq $releaseSha) $case 'did not move main to the released SHA.' $result.Diagnostic
    Assert-True ((& git -C $fixture.Bare rev-parse "v$releaseVersion^{commit}").Trim() -eq $releaseSha) $case 'did not tag the released SHA.' $result.Diagnostic
    Assert-True (Test-Path -LiteralPath (Join-Path $fixture.Work "artifacts/releases/release-$releaseVersion-$($releaseSha.Substring(0, 8))/release-record.json") -PathType Leaf) $case 'did not retain the record with the packages.' $result.Diagnostic
    $completedRecord = Get-Content -Raw -LiteralPath (Join-Path $fixture.Work "artifacts/releases/release-$releaseVersion-$($releaseSha.Substring(0, 8))/release-record.json") | ConvertFrom-Json
    Assert-True ($null -eq $completedRecord.PSObject.Properties['_releaseSqlStarted']) $case 'retained the in-progress SQL marker after completion.' $result.Diagnostic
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
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') -Estate (New-Estate -NewSha $proposalSha -ClassifierPresent $false) -MigrationHead $identity -ClassifierActivation 'disabled' -EnvironmentWithout 'WHATSAPP_CLASSIFIER_CLIENT_SECRET_URI'
    $case = 'Preflight without a classifier and its activation disabled'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass.' $result.Diagnostic
    Assert-True ($result.Output.Contains('azd environment: complete')) $case 'did not report the environment complete.' $result.Diagnostic

    # The operator may name a MAJOR when declaring a new generation; the
    # proposal itself never chooses one.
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
    Assert-True ($result.Output.Contains('Key Vault secret grants (pegasus-prod-web-252ow37gij / pegasus-prod-web-id-252ow37gij): 13 referenced secret(s) enabled with exact-scope Key Vault Secrets User.')) $case 'did not check all Web template secret grants.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Key Vault secret grants (pegasus-prod-worker-252ow37gij / pegasus-prod-worker-id-252ow37gij): 7 referenced secret(s) enabled with exact-scope Key Vault Secrets User.')) $case 'did not check all Worker template secret grants.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Key Vault secret grants (pegasus-prod-classifier-252ow37gij / pegasus-prod-classifier-id-252ow37gij): 3 referenced secret(s) enabled with exact-scope Key Vault Secrets User.')) $case 'did not check all Classifier template secret grants.' $result.Diagnostic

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
        $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-Execute', '-Version', $releaseVersion, '-Route', 'Normal', '-ApprovedReleaseSha', $proposalSha, '-ApprovedManifestSha256', ('0' * 64)) `
            -Estate (New-Estate -NewSha $proposalSha) -MigrationHead $identity
        $case = 'Normal route refuses environment drift without provision'
        Assert-True ($result.ExitCode -ne 0 -and $result.Output.Contains('Provision is needed')) $case 'did not refuse the changed environment.' $result.Diagnostic
        Assert-NoCall -Result $result -Case $case -Patterns ($writes + @('sql countdown*', 'bootstrap *'))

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

    # #3128: the destructive route provisions whatever the preflight's "needed"
    # test finds, and the approval request says so.
    $proposalWorktree = Join-Path (Split-Path -Parent $fixture.Work) "pegasus-worktrees/release-$($proposalSha.Substring(0, 8))"
    & git -C $fixture.Work worktree add --quiet --detach $proposalWorktree $proposalSha
    if ($LASTEXITCODE -ne 0) { throw 'Unable to add the fixture worktree for the approval request.' }
    Copy-Item -Recurse -LiteralPath (Join-Path $fixture.Work '.azure') -Destination (Join-Path $proposalWorktree '.azure')
    New-FixtureArtifacts -Worktree $proposalWorktree -Sha $proposalSha | Out-Null
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-Version', $releaseVersion) -Estate (New-Estate -NewSha $proposalSha) -MigrationHead $identity
    $case = 'Approval request when no provision is needed'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Provision no on the normal route; yes on the destructive route, which always provisions')) $case 'did not say that the destructive route provisions.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes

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

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') `
        -Estate (New-Estate -NewSha $proposalSha) -MigrationHead $identity -EnvironmentWithout 'WHATSAPP_CLASSIFIER_CLIENT_SECRET_URI'
    $case = 'Approved classifier requires the WhatsApp secret URI'
    Assert-True ($result.ExitCode -ne 0 -and $result.Output.Contains('WHATSAPP_CLASSIFIER_CLIENT_SECRET_URI')) $case 'did not refuse the missing URI.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') `
        -Estate (New-Estate -NewSha $proposalSha -DisabledSecrets @('whatsapp-classifier-client-secret')) -MigrationHead $identity
    $case = 'Disabled WhatsApp classifier secret'
    Assert-True ($result.ExitCode -ne 0 -and $result.Output.Contains("secret 'whatsapp-classifier-client-secret'") -and $result.Output.Contains('disabled')) $case 'did not refuse the disabled secret.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes

    foreach ($site in 'web', 'classifier') {
        $principal = "pegasus-prod-$site-id-252ow37gij"
        $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') `
            -Estate (New-Estate -NewSha $proposalSha -MissingSecretGrants @("$principal/whatsapp-classifier-client-secret")) -MigrationHead $identity
        $case = "Missing WhatsApp classifier secret grant for $site"
        Assert-True ($result.ExitCode -ne 0 -and $result.Output.Contains($principal) -and $result.Output.Contains('whatsapp-classifier-client-secret') -and $result.Output.Contains('Key Vault Secrets User')) $case 'did not refuse the missing grant.' $result.Diagnostic
        Assert-NoCall -Result $result -Case $case -Patterns $writes
    }

    # First activation: classifier does not exist live yet, PEGASUS_CLASSIFIER_ACTIVATION is 'approved',
    # and preflight must still verify classifierIdentity's secret-scope grants before provisioning creates it.
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') `
        -Estate (New-Estate -NewSha $proposalSha -ClassifierPresent $false -MissingSecretGrants @('pegasus-prod-classifier-id-252ow37gij/anthropic-api-key')) -MigrationHead $identity
    $case = 'Preflight on classifier first activation with a missing secret-scope grant'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail before creating classifier.' $result.Diagnostic
    Assert-True ($result.Output.Contains('pegasus-prod-classifier-252ow37gij') -and $result.Output.Contains('pegasus-prod-classifier-id-252ow37gij') -and $result.Output.Contains('ANTHROPIC_API_KEY') -and $result.Output.Contains('anthropic-api-key') -and $result.Output.Contains('Key Vault Secrets User')) $case 'did not name the missing classifier grant.' $result.Diagnostic
    Assert-True (-not $result.Output.Contains('Proposed:') -and -not $result.Output.Contains('Preflight only: the route is')) $case 'went on to the version and the approval request.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes

    # The same first activation without one of the WhatsApp client's hand-made
    # inputs: the azd key, the secret, or either app's grant.
    $clientSecret = 'whatsapp-classifier-client-secret'
    foreach ($gap in 'key', 'secret', 'web', 'classifier') {
        $withoutKey = if ($gap -eq 'key') { 'WHATSAPP_CLASSIFIER_CLIENT_SECRET_URI' } else { '' }
        $missingSecrets = @(if ($gap -eq 'secret') { $clientSecret })
        $missingGrants = @(if ($gap -in 'web', 'classifier') { "pegasus-prod-$gap-id-252ow37gij/$clientSecret" })
        $named = switch ($gap) {
            'key' { 'azd environment is missing WHATSAPP_CLASSIFIER_CLIENT_SECRET_URI' }
            'secret' { "secret '$clientSecret' is missing or unreadable" }
            default { "pegasus-prod-$gap-id-252ow37gij" }
        }
        $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') -MigrationHead $identity -EnvironmentWithout $withoutKey `
            -Estate (New-Estate -NewSha $proposalSha -ClassifierPresent $false -MissingSecrets $missingSecrets -MissingSecretGrants $missingGrants)
        $case = "Preflight on classifier first activation without the WhatsApp client's $gap input"
        Assert-True ($result.ExitCode -ne 0) $case 'should fail before creating classifier.' $result.Diagnostic
        Assert-True ($result.Output.Contains($named)) $case "did not name '$named'." $result.Diagnostic
        Assert-NoCall -Result $result -Case $case -Patterns $writes
    }

    # WhatsApp readers opt-in: when PEGASUS_WHATSAPP_READERS is set, preflight verifies
    # both hyphenated Key Vault secrets and exact-scope grants on the Web identity.
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') `
        -Estate (New-Estate -NewSha $proposalSha) -MigrationHead $identity -WhatsAppReaders 'cealex_may25,ce_lisa_oct2025'
    $case = 'Preflight with PEGASUS_WHATSAPP_READERS set checks both reader secrets and grants'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass when both secrets and grants exist.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Key Vault secret grants (pegasus-prod-web-252ow37gij / pegasus-prod-web-id-252ow37gij): 15 referenced secret(s) enabled with exact-scope Key Vault Secrets User.')) $case 'did not check both WhatsApp reader secret grants alongside the 13 existing Web secrets.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') `
        -Estate (New-Estate -NewSha $proposalSha -MissingSecretGrants @('pegasus-prod-web-id-252ow37gij/whatsapp-reader-ce-lisa-oct2025-token')) `
        -MigrationHead $identity -WhatsAppReaders 'cealex_may25,ce_lisa_oct2025'
    $case = 'Preflight with PEGASUS_WHATSAPP_READERS set refuses a missing reader secret grant'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail when a reader secret grant is missing.' $result.Diagnostic
    Assert-True ($result.Output.Contains('WhatsApp__Readers__ce_lisa_oct2025__Token') -and $result.Output.Contains('whatsapp-reader-ce-lisa-oct2025-token') -and $result.Output.Contains('Key Vault Secrets User')) $case 'did not name the missing WhatsApp reader secret grant.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') `
        -Estate (New-Estate -NewSha $proposalSha -MissingSecrets @('whatsapp-reader-cealex-may25-token')) `
        -MigrationHead $identity -WhatsAppReaders 'cealex_may25,ce_lisa_oct2025'
    $case = 'Preflight with PEGASUS_WHATSAPP_READERS set refuses a missing reader secret'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail when a reader secret is missing.' $result.Diagnostic
    Assert-True ($result.Output.Contains('WhatsApp__Readers__cealex_may25__Token') -and $result.Output.Contains('whatsapp-reader-cealex-may25-token')) $case 'did not name the missing WhatsApp reader secret.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-PreflightOnly') `
        -Estate (New-Estate -NewSha $proposalSha -DisabledSecrets @('whatsapp-reader-cealex-may25-token')) `
        -MigrationHead $identity -WhatsAppReaders 'cealex_may25,ce_lisa_oct2025'
    $case = 'Preflight with PEGASUS_WHATSAPP_READERS set refuses a disabled reader secret'
    Assert-True ($result.ExitCode -ne 0) $case 'should fail when a reader secret is disabled.' $result.Diagnostic
    Assert-True ($result.Output.Contains('WhatsApp__Readers__cealex_may25__Token') -and $result.Output.Contains("secret 'whatsapp-reader-cealex-may25-token'") -and $result.Output.Contains('disabled')) $case 'did not name the disabled WhatsApp reader secret.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes

    # --- A template that drops a setting the live package requires (#2165) ---
    # dev gains a commit whose template no longer sets one of the settings the
    # package on main requires at start-up. Provisioning first would restart
    # that package onto settings it stops on (Release 1.10.0), so the read-only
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

    $withoutProvision = @('-Execute', '-Version', $releaseVersion, '-Route', 'Normal', '-ApprovedReleaseSha', $lostSha, '-ApprovedManifestSha256', $lostArtifacts.ManifestSha256, '-CountdownMinutes', '1')
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments $withoutProvision -Estate (New-Estate -NewSha $lostSha) -MigrationHead $lostArtifacts.MigrationIdentity
    $case = 'Normal route refuses a needed provision omitted from the approved command'
    Assert-True ($result.ExitCode -ne 0 -and $result.Output.Contains('Provision is needed')) $case 'did not refuse the missing provision.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns ($writes + @('sql countdown*', 'bootstrap *'))
    Assert-True (-not (Test-Path -LiteralPath (Join-Path $lostWorktree "artifacts/releases/$releaseVersion/release-record.json"))) $case 'wrote a release record.' $result.Diagnostic

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments @('-Version', $releaseVersion) -Estate (New-Estate -NewSha $lostSha) -MigrationHead $lostArtifacts.MigrationIdentity
    $case = 'Approval request for a release that provisions'
    Assert-True ($result.ExitCode -eq 0) $case 'should pass.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Provision yes')) $case 'did not name the provision.' $result.Diagnostic
    Assert-True ($result.Output.Contains('Web App stopped on the normal route, for the package deploy and provision')) $case 'did not name the Web App stop.' $result.Diagnostic
    Assert-True ($result.Output.Contains("Settings changed $droppedSetting, which the live package cannot start under")) $case 'did not name the changed setting.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns $writes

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

    # #3128, the Normal route: the release adds a migration, the first run
    # applied it and failed at the database bootstrap, and the resumed run finds
    # the head at the candidate's.
    $addedMigration = Join-Path $fixture.Work 'src/Pegasus.Infrastructure/Persistence/Migrations/20991231000000_FixtureAddition.cs'
    Set-Content -LiteralPath $addedMigration -Value '// fixture migration' -Encoding ascii
    & git -C $fixture.Work @($fixture.Git) add -A
    & git -C $fixture.Work @($fixture.Git) commit --quiet -m 'feat: add a migration'
    & git -C $fixture.Work push --quiet origin dev
    if ($LASTEXITCODE -ne 0) { throw 'Unable to push the fixture commit that adds a migration.' }
    $addedSha = (& git -C $fixture.Work rev-parse HEAD).Trim()
    $addedWorktree = Join-Path (Split-Path -Parent $fixture.Work) "pegasus-worktrees/release-$($addedSha.Substring(0, 8))"
    & git -C $fixture.Work worktree add --quiet --detach $addedWorktree $addedSha
    if ($LASTEXITCODE -ne 0) { throw 'Unable to add the fixture worktree for the added migration.' }
    Copy-Item -Recurse -LiteralPath (Join-Path $fixture.Work '.azure') -Destination (Join-Path $addedWorktree '.azure')
    $addedArtifacts = New-FixtureArtifacts -Worktree $addedWorktree -Sha $addedSha
    $executeAdded = @('-Execute', '-Version', $releaseVersion, '-Route', 'Normal', '-ApprovedReleaseSha', $addedSha, '-ApprovedManifestSha256', $addedArtifacts.ManifestSha256, '-Provision')

    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments $executeAdded -Estate (New-Estate -NewSha $addedSha) -MigrationHead $addedArtifacts.MigrationIdentity -Bootstrap 'fail'
    $case = 'Normal route resumed after its migration with the database bootstrap failing'
    Assert-True ($result.ExitCode -ne 0 -and $result.Output.Contains('Database bootstrap failed.')) $case 'did not stop at the bootstrap.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns @('az webapp deploy*', 'az functionapp deployment source config-zip*')

    Set-Content -LiteralPath (Join-Path $fixture.Work 'docs/after-migration.md') -Value 'dev moved' -Encoding ascii
    & git -C $fixture.Work @($fixture.Git) add 'docs/after-migration.md'
    & git -C $fixture.Work @($fixture.Git) commit --quiet -m 'docs: move dev after bootstrap failure'
    & git -C $fixture.Work push --quiet origin dev
    if ($LASTEXITCODE -ne 0) { throw 'Unable to move fixture dev after bootstrap failure.' }
    $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments $executeAdded -Estate (New-Estate -NewSha $addedSha -InstanceSourceSha ('d' * 40)) -MigrationHead $addedArtifacts.MigrationIdentity
    $case = 'Normal route resumes after bootstrap failure with dev moved'
    Assert-True ($result.Output.Contains('origin/dev has moved on')) $case 'did not recognize the resumed release.' $result.Diagnostic
    Assert-NoCall -Result $result -Case $case -Patterns @('az rest*cemattypc-1*')
    Assert-Order -Result $result -Case $case -Patterns @('bootstrap pegasus-prod *', 'az webapp deploy*')
    $saved = Get-Content -Raw -LiteralPath (Join-Path $addedWorktree "artifacts/releases/$releaseVersion/release-record.json") | ConvertFrom-Json
    Assert-True ($null -ne $saved.PSObject.Properties['Database bootstrap']) $case 'did not record the bootstrap pass.' $result.Diagnostic
    Assert-True ([string]$saved.Migration -eq "head $($addedArtifacts.MigrationIdentity), applied before this run") $case 'did not record the migration.' $result.Diagnostic

    # This candidate differs from the temporary live head only by its migration,
    # so a Normal line without -Provision can reach the bootstrap and deploy.
    $movedDev = (& git -C $fixture.Bare rev-parse dev).Trim()
    $addedRecordPath = Join-Path $addedWorktree "artifacts/releases/$releaseVersion/release-record.json"
    $previousAddedRecord = Get-Content -Raw -LiteralPath $addedRecordPath
    try {
        & git -C $fixture.Bare update-ref refs/heads/main $lostSha
        & git -C $fixture.Bare update-ref refs/heads/dev $addedSha
        Remove-Item -LiteralPath $addedRecordPath -Force
        $executeAddedWithoutProvision = @($executeAdded | Where-Object { $_ -ne '-Provision' })
        $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments $executeAddedWithoutProvision `
            -Estate (New-Estate -NewSha $addedSha) -MigrationHead $addedArtifacts.MigrationIdentity -WebDeploy 'fail'
        $case = 'Web deployment fails after the bootstrap passed'
        Assert-True ($result.ExitCode -ne 0 -and $result.Output.Contains('Web package deployment failed.')) $case 'did not fail at the Web deployment.' $result.Diagnostic
        Assert-Order -Result $result -Case $case -Patterns @('bootstrap pegasus-prod *', 'az webapp deploy*--restart true*')
        Assert-True ($result.Estate.web.sourceSha -eq $oldWebSha -and $result.Estate.web.state -eq 'Running') $case 'did not leave the old Web running.' $result.Diagnostic
        $startedRecord = Get-Content -Raw -LiteralPath $addedRecordPath | ConvertFrom-Json
        $marker = "Normal|$addedSha|$($addedArtifacts.ManifestSha256)"
        Assert-True ([string]$startedRecord._releaseSqlStarted -ceq $marker) $case 'did not retain the release-bound SQL marker.' $result.Diagnostic
        Assert-True ($null -ne $startedRecord.PSObject.Properties['Database bootstrap']) $case 'did not retain the bootstrap pass.' $result.Diagnostic

        & git -C $fixture.Bare update-ref refs/heads/dev $movedDev
        # A later release cannot inherit an old record's marker for either a
        # different SHA or a different approved manifest.
        foreach ($otherMarker in @("Normal|$('a' * 40)|$($addedArtifacts.ManifestSha256)", "Normal|$addedSha|$('b' * 64)", "Destructive|$addedSha|$($addedArtifacts.ManifestSha256)")) {
            $startedRecord._releaseSqlStarted = $otherMarker
            Set-Content -LiteralPath $addedRecordPath -Value (ConvertTo-Json -InputObject $startedRecord -Depth 3) -Encoding utf8NoBOM
            $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments $executeAddedWithoutProvision `
                -Estate (New-Estate -NewSha $addedSha -InstanceSourceSha ('d' * 40)) -MigrationHead $addedArtifacts.MigrationIdentity
            $case = 'A different release marker does not authorize resume'
            Assert-True ($result.ExitCode -ne 0 -and $result.Output.Contains('not the approved')) $case 'accepted a different SHA or manifest marker.' $result.Diagnostic
            Assert-NoCall -Result $result -Case $case -Patterns @('az webapp deploy*', 'bootstrap *')
        }
        $startedRecord._releaseSqlStarted = $marker
        Set-Content -LiteralPath $addedRecordPath -Value (ConvertTo-Json -InputObject $startedRecord -Depth 3) -Encoding utf8NoBOM
        $lowercaseManifestLine = @($executeAddedWithoutProvision | ForEach-Object { if ($_ -ceq $addedArtifacts.ManifestSha256) { $_.ToLowerInvariant() } else { $_ } })
        $result = Invoke-ReleaseCase -WorkRoot $fixture.Work -Arguments $lowercaseManifestLine `
            -Estate (New-Estate -NewSha $addedSha -InstanceSourceSha ('d' * 40)) -MigrationHead $addedArtifacts.MigrationIdentity
        $case = 'Web deployment failure resumes after bootstrap with dev moved'
        Assert-True ($result.Output.Contains('origin/dev has moved on')) $case 'did not resume the approved release.' $result.Diagnostic
        Assert-NoCall -Result $result -Case $case -Patterns @('bootstrap *', 'az rest*cemattypc-1*', 'azd provision*')
        Assert-True ((Get-CallIndex $result.Calls 'az webapp deploy*--restart true*') -ge 0) $case 'did not retry the Web deployment.' $result.Diagnostic
    }
    finally {
        & git -C $fixture.Bare update-ref refs/heads/main $fixture.MainSha
        & git -C $fixture.Bare update-ref refs/heads/dev $movedDev
        Set-Content -LiteralPath $addedRecordPath -Value $previousAddedRecord -Encoding utf8NoBOM -NoNewline
    }

    # The cases after this one are about templates: dev loses the migration.
    & git -C $fixture.Work @($fixture.Git) rm --quiet -- 'src/Pegasus.Infrastructure/Persistence/Migrations/20991231000000_FixtureAddition.cs'
    & git -C $fixture.Work @($fixture.Git) commit --quiet -m 'chore: remove the fixture migration'
    & git -C $fixture.Work push --quiet origin dev
    if ($LASTEXITCODE -ne 0) { throw 'Unable to push the fixture commit that removes the migration.' }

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
