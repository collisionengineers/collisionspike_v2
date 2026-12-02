targetScope = 'subscription'

@allowed([
  'prod'
])
@description('The only Azure target. Local development is not represented in Azure.')
param environmentName string = 'prod'

@allowed([
  'approved-live-deployment'
])
@description('Explicit fail-closed release mode required for a production preview or provision.')
param deploymentMode string

@allowed([
  'disabled'
  'approved'
])
@description('Fail-closed Web activation. Base provisioning leaves the public Web App absent.')
param webActivation string = 'disabled'

@description('Fail-closed Worker activation. Only approved-live-worker enables the five production functions.')
param workerActivation string = 'disabled'

@allowed([
  'disabled'
  'approved'
])
@description('Fail-closed classifier activation. Base provisioning leaves the classifier Function App absent.')
param classifierActivation string = 'disabled'

@allowed([
  'true'
  'false'
])
@description('CLASSIFIER_DRY_RUN app setting. true makes every classifier tick log its proposals and write nothing.')
param classifierDryRun string = 'false'

@description('Primary Azure region.')
param location string = 'uksouth'

@description('Region of the Web App Service plan and Web App; defaults to the primary region.')
param webLocation string = ''

@description('Object ID for the Microsoft Entra administrator of the Azure SQL logical server.')
param sqlAdministratorObjectId string

@description('Display name or UPN for the Microsoft Entra administrator of the Azure SQL logical server.')
param sqlAdministratorLogin string

@description('Email address for production platform and budget notifications.')
param alertEmailAddress string

@description('Versioned Key Vault secret URI containing the Microsoft Graph notification clientState.')
param graphChangeNotificationClientStateSecretUri string
@description('Versioned Key Vault secret URI containing the Box JWT configuration JSON.')
param boxConfigJsonSecretUri string
@description('Versioned Key Vault secret URI containing the Box client secret.')
param boxClientSecretSecretUri string
@description('Versioned Key Vault secret URI containing the fine-grained GitHub token that raises problem reports as issues.')
param gitHubProblemReportTokenSecretUri string
@description('The owner/name repository that receives problem reports as issues.')
param gitHubProblemReportRepository string
@description('Operator-created Box holding folder below the approved Pegasus root.')
@minLength(1)
param boxHoldingFolderId string
@description('Versioned Key Vault secret URI containing the Automation MCP OAuth client secret.')
param automationMcpClientSecretUri string
@description('Comma-separated versioned Key Vault secret URIs for current and retained OAuth signing certificates (passwordless PFX).')
@minLength(1)
param automationMcpSigningCertificateSecretUris string
@description('Comma-separated versioned Key Vault secret URIs for current and retained OAuth encryption certificates (passwordless PFX).')
@minLength(1)
param automationMcpEncryptionCertificateSecretUris string
@description('Exact redirect URIs (comma separated) of the external MCP connectors allowed to use the authorization-code flow; empty disables that flow.')
param automationMcpRedirectUris string = ''
@description('Versioned Key Vault secret URI containing the DVLA VES API key.')
param dvlaApiKeySecretUri string
@description('Versioned Key Vault secret URI containing the DVSA OAuth client ID.')
param dvsaClientIdSecretUri string
@description('Versioned Key Vault secret URI containing the DVSA OAuth client secret.')
param dvsaClientSecretSecretUri string
@description('Glass Market Value Assessor origin (absolute HTTPS); the sign-in, lookup, launch, relay and export routes are under it.')
param glassMarketValueAssessorBaseUri string
@description('Glass repair estimator origin (absolute HTTPS) that a launch is allowed to send the Engineer to.')
param glassEstimatorBaseUri string
@description('Numeric MVA repair-estimate profile id a new Glass estimate is started against. Account configuration; no default.')
param glassRepairProfileId string
@description('Versioned Key Vault secret URI containing the Glass valuation account user name.')
param glassValuationUsernameSecretUri string
@description('Versioned Key Vault secret URI containing the Glass valuation account password.')
param glassValuationPasswordSecretUri string
@description('Versioned Key Vault secret URI containing the Cazana Companion account e-mail.')
param cazanaCompanionEmailSecretUri string
@description('Versioned Key Vault secret URI containing the Cazana Companion account password.')
param cazanaCompanionPasswordSecretUri string
@description('Versioned Key Vault secret URI containing the Brego valuation account e-mail.')
param bregoValuationEmailSecretUri string
@description('Versioned Key Vault secret URI containing the Brego valuation account password.')
param bregoValuationPasswordSecretUri string
@description('Experian Automotive API root, for example https://sandbox-uk-api.experian.com/ukci/automotive.')
param experianBaseUri string
@description('Experian OAuth2 token endpoint, for example https://sandbox-uk-api.experian.com/oauth2/v1/token.')
param experianTokenUri string
@description('Versioned Key Vault secret URI containing the Experian vehicle history (condition records) account client ID.')
param experianHistoryClientIdSecretUri string
@description('Versioned Key Vault secret URI containing the Experian vehicle history (condition records) account client secret.')
param experianHistoryClientSecretSecretUri string
@description('Versioned Key Vault secret URI containing the Experian vehicle history (condition records) account user name.')
param experianHistoryUsernameSecretUri string
@description('Versioned Key Vault secret URI containing the Experian vehicle history (condition records) account password.')
param experianHistoryPasswordSecretUri string
@description('Versioned Key Vault secret URI containing the Experian CAP valuations account client ID.')
param experianCapClientIdSecretUri string
@description('Versioned Key Vault secret URI containing the Experian CAP valuations account client secret.')
param experianCapClientSecretSecretUri string
@description('Versioned Key Vault secret URI containing the Experian CAP valuations account user name.')
param experianCapUsernameSecretUri string
@description('Versioned Key Vault secret URI containing the Experian CAP valuations account password.')
param experianCapPasswordSecretUri string
@description('SMS-enabled UK mobile number in E.164 bought on the Communication Services resource by hand; empty leaves photo-link texting unavailable.')
param photoLinkTextFrom string = ''
@description('Versioned Key Vault secret URI containing the DVSA API key.')
param dvsaApiKeySecretUri string
@description('Approved DVSA OAuth token endpoint.')
param dvsaTokenUri string
@description('Approved DVSA OAuth scope.')
param dvsaScope string
@description('Versioned Key Vault secret URI containing the Anthropic API key the classifier agent uses.')
param anthropicApiKeySecretUri string

var activationAllowed = environmentName == 'prod' && deploymentMode == 'approved-live-deployment'
var resourceGroupName = 'rg-pegasus-prod'
var commonTags = {
  app: 'pegasus'
  environment: 'prod'
  managedBy: 'azd-bicep'
}

resource resourceGroup 'Microsoft.Resources/resourceGroups@2024-11-01' = if (activationAllowed) {
  name: resourceGroupName
  location: location
  tags: commonTags
}

module platform 'modules/platform.bicep' = if (activationAllowed) {
  name: 'pegasus-prod'
  scope: resourceGroup
  params: {
    location: location
    webLocation: empty(webLocation) ? location : webLocation
    tags: commonTags
    sqlAdministratorObjectId: sqlAdministratorObjectId
    sqlAdministratorLogin: sqlAdministratorLogin
    alertEmailAddress: alertEmailAddress
    webActivation: webActivation
    workerActivation: workerActivation
    graphChangeNotificationClientStateSecretUri: graphChangeNotificationClientStateSecretUri
    boxConfigJsonSecretUri: boxConfigJsonSecretUri
    boxHoldingFolderId: boxHoldingFolderId
    boxClientSecretSecretUri: boxClientSecretSecretUri
    gitHubProblemReportTokenSecretUri: gitHubProblemReportTokenSecretUri
    gitHubProblemReportRepository: gitHubProblemReportRepository
    automationMcpClientSecretUri: automationMcpClientSecretUri
    automationMcpSigningCertificateSecretUris: automationMcpSigningCertificateSecretUris
    automationMcpEncryptionCertificateSecretUris: automationMcpEncryptionCertificateSecretUris
    automationMcpRedirectUris: automationMcpRedirectUris
    dvlaApiKeySecretUri: dvlaApiKeySecretUri
    dvsaClientIdSecretUri: dvsaClientIdSecretUri
    dvsaClientSecretSecretUri: dvsaClientSecretSecretUri
    glassMarketValueAssessorBaseUri: glassMarketValueAssessorBaseUri
    glassEstimatorBaseUri: glassEstimatorBaseUri
    glassRepairProfileId: glassRepairProfileId
    glassValuationUsernameSecretUri: glassValuationUsernameSecretUri
    glassValuationPasswordSecretUri: glassValuationPasswordSecretUri
    cazanaCompanionEmailSecretUri: cazanaCompanionEmailSecretUri
    cazanaCompanionPasswordSecretUri: cazanaCompanionPasswordSecretUri
    bregoValuationEmailSecretUri: bregoValuationEmailSecretUri
    bregoValuationPasswordSecretUri: bregoValuationPasswordSecretUri
    experianBaseUri: experianBaseUri
    experianTokenUri: experianTokenUri
    experianHistoryClientIdSecretUri: experianHistoryClientIdSecretUri
    experianHistoryClientSecretSecretUri: experianHistoryClientSecretSecretUri
    experianHistoryUsernameSecretUri: experianHistoryUsernameSecretUri
    experianHistoryPasswordSecretUri: experianHistoryPasswordSecretUri
    experianCapClientIdSecretUri: experianCapClientIdSecretUri
    experianCapClientSecretSecretUri: experianCapClientSecretSecretUri
    experianCapUsernameSecretUri: experianCapUsernameSecretUri
    experianCapPasswordSecretUri: experianCapPasswordSecretUri
    photoLinkTextFrom: photoLinkTextFrom
    dvsaApiKeySecretUri: dvsaApiKeySecretUri
    dvsaTokenUri: dvsaTokenUri
    dvsaScope: dvsaScope
  }
}

module classifier 'modules/classifier.bicep' = if (activationAllowed) {
  name: 'pegasus-prod-classifier'
  scope: resourceGroup
  params: {
    location: location
    tags: commonTags
    classifierActivation: classifierActivation
    classifierDryRun: classifierDryRun
    webPublicOrigin: platform!.outputs.webPublicOrigin
    applicationInsightsName: platform!.outputs.applicationInsightsName
    automationMcpClientSecretUri: automationMcpClientSecretUri
    anthropicApiKeySecretUri: anthropicApiKeySecretUri
  }
}

resource productionBudget 'Microsoft.Consumption/budgets@2023-11-01' = if (activationAllowed) {
  name: 'pegasus-prod-monthly'
  properties: {
    amount: 75
    category: 'Cost'
    timeGrain: 'Monthly'
    timePeriod: {
      startDate: '2026-08-01T00:00:00Z'
      endDate: '2036-08-01T00:00:00Z'
    }
    filter: {
      dimensions: {
        name: 'ResourceGroupName'
        operator: 'In'
        values: [
          resourceGroupName
        ]
      }
    }
    notifications: {
      Actual50: {
        enabled: true
        operator: 'GreaterThan'
        threshold: 50
        thresholdType: 'Actual'
        contactEmails: [alertEmailAddress]
        contactGroups: []
        contactRoles: []
      }
      Actual80: {
        enabled: true
        operator: 'GreaterThan'
        threshold: 80
        thresholdType: 'Actual'
        contactEmails: [alertEmailAddress]
        contactGroups: []
        contactRoles: []
      }
      Actual100: {
        enabled: true
        operator: 'GreaterThan'
        threshold: 100
        thresholdType: 'Actual'
        contactEmails: [alertEmailAddress]
        contactGroups: []
        contactRoles: []
      }
      Forecast100: {
        enabled: true
        operator: 'GreaterThan'
        threshold: 100
        thresholdType: 'Forecasted'
        contactEmails: [alertEmailAddress]
        contactGroups: []
        contactRoles: []
      }
    }
  }
}

output DEPLOYMENT_MODE string = deploymentMode
output AZURE_RESOURCE_GROUP string = activationAllowed ? resourceGroup!.name : ''
output AZURE_LOCATION string = location
output WEB_APP_NAME string = activationAllowed ? platform!.outputs.webAppName : ''
output WEB_APP_HOST_NAME string = activationAllowed ? platform!.outputs.webAppHostName : ''
output WEB_PLAN_NAME string = activationAllowed ? platform!.outputs.webPlanName : ''
output WEB_LOCATION string = empty(webLocation) ? location : webLocation
output WEB_IDENTITY_NAME string = activationAllowed ? platform!.outputs.webIdentityName : ''
output WEB_IDENTITY_CLIENT_ID string = activationAllowed ? platform!.outputs.webIdentityClientId : ''
output WORKER_APP_NAME string = activationAllowed ? platform!.outputs.workerAppName : ''
output WORKER_IDENTITY_NAME string = activationAllowed ? platform!.outputs.workerIdentityName : ''
output WORKER_IDENTITY_CLIENT_ID string = activationAllowed ? platform!.outputs.workerIdentityClientId : ''
output DOCUMENT_INTELLIGENCE_ACCOUNT_ID string = activationAllowed ? platform!.outputs.documentIntelligenceAccountId : ''
output DOCUMENT_INTELLIGENCE_ENDPOINT string = activationAllowed ? platform!.outputs.documentIntelligenceEndpoint : ''
output AZURE_SQL_SERVER_FQDN string = activationAllowed ? platform!.outputs.sqlServerFqdn : ''
output AZURE_SQL_DATABASE_NAME string = activationAllowed ? platform!.outputs.sqlDatabaseName : ''
output TRANSPORT_STORAGE_ACCOUNT_NAME string = activationAllowed ? platform!.outputs.transportStorageAccountName : ''
output CUSTODY_STORAGE_ACCOUNT_NAME string = activationAllowed ? platform!.outputs.custodyStorageAccountName : ''
output AZURE_KEY_VAULT_NAME string = activationAllowed ? platform!.outputs.keyVaultName : ''
output APPLICATION_INSIGHTS_NAME string = activationAllowed ? platform!.outputs.applicationInsightsName : ''
output LOG_ANALYTICS_WORKSPACE_NAME string = activationAllowed ? platform!.outputs.logAnalyticsWorkspaceName : ''
output ACTION_GROUP_NAME string = activationAllowed ? platform!.outputs.actionGroupName : ''
output CLASSIFIER_APP_NAME string = activationAllowed ? classifier!.outputs.classifierAppName : ''
output CLASSIFIER_IDENTITY_NAME string = activationAllowed ? classifier!.outputs.classifierIdentityName : ''
output CLASSIFIER_IDENTITY_PRINCIPAL_ID string = activationAllowed ? classifier!.outputs.classifierIdentityPrincipalId : ''
output CLASSIFIER_IDENTITY_CLIENT_ID string = activationAllowed ? classifier!.outputs.classifierIdentityClientId : ''
output CLASSIFIER_STORAGE_ACCOUNT_NAME string = activationAllowed ? classifier!.outputs.classifierStorageAccountName : ''
