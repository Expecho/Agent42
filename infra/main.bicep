targetScope = 'resourceGroup'

// Deployed by .github/workflows/deploy.yml (ADR 0128). infra/shared.bicep runs first and yields the registry and
// Container Apps environment names, which this template requires. By hand:
//   az deployment group create -g <resource-group> -f infra/main.bicep \
//     -p containerRegistryName=... containerAppsEnvironmentName=... containerAppsEnvironmentResourceGroup=... \
//        authClientId=... acrAdminUsername=... acrAdminPassword=... imageTag=<git-sha> ...

@description('Location for resources created by this deployment. The referenced Container Apps environment and registry are fixed to their own existing locations.')
param location string = resourceGroup().location

@description('Name of the Container App running the Agent 42 backend/silo.')
param containerAppName string = 'ca-agent42-backend'

@description('Name of the Azure Container Apps environment (an output of shared.bicep). Required: there is no default, so a missing value fails validation instead of deploying somewhere unintended.')
param containerAppsEnvironmentName string

@description('Resource group containing the Azure Container Apps environment (an output of shared.bicep). Required, like containerAppsEnvironmentName.')
param containerAppsEnvironmentResourceGroup string

@description('Name of the Azure Container Registry (an output of shared.bicep). Required, like containerAppsEnvironmentName.')
param containerRegistryName string

@description('Repository name of the backend image (without registry host or tag).')
param imageName string = 'agent42-backend'

@description('Tag of the image to deploy, e.g. a git commit SHA.')
param imageTag string = 'latest'

@description('Repository name of the SearXNG sidecar image (without registry host or tag) — ADR 0011.')
param searxngImageName string = 'agent42-searxng'

@description('Tag of the SearXNG sidecar image to deploy, e.g. a git commit SHA.')
param searxngImageTag string = 'latest'

@secure()
@minLength(16)
@description('Secret key SearXNG signs its state with (the SEARXNG_SECRET GitHub Actions secret — any long random string). A manual prerequisite. @minLength is load-bearing: an absent GitHub secret expands to an EMPTY string, which would crash-loop the sidecar — and because Container Apps gates revision health on every container in the replica, that would take the BACKEND down with it. Failing here, at deployment validation, beats a dead revision in production.')
param searxngSecret string

@secure()
@description('Google Cloud API key with the Geocoding API enabled, for reverse-geocoding the user\'s position (ADR 0012 — the GOOGLE_MAPS_API_KEY GitHub Actions secret). A manual prerequisite, but deliberately OPTIONAL: unlike searxngSecret there is no @minLength guard and the default is empty, because an absent key must NOT fail the deployment. It is not on the availability path — the app starts fine without it and get_current_location simply reports coordinates with no street address.')
param googleMapsApiKey string = ''

@secure()
@description('Client secret of the GitHub OAuth App behind "Sign in with GitHub" (ADR 0108 - the GH_OAUTH_CLIENT_SECRET GitHub Actions secret). OPTIONAL like googleMapsApiKey (no @minLength, empty default): an absent secret must NOT fail the deployment, and the app starts fine; the GitHub Copilot provider is then not offered and /api/providers/github/start answers 503. The client id is public and committed in appsettings.json (GitHub:OAuth:ClientId). MANUAL PREREQ outside this repo: the OAuth App, whose callback URL is https://<your host>/api/providers/github/callback.')
param githubOAuthClientSecret string = ''

@description('API key for the Hindsight long-term-memory service (ADR 0056 - the HINDSIGHT_API_KEY GitHub Actions secret). A manual prerequisite, but deliberately OPTIONAL like googleMapsApiKey (no @minLength, empty default): an absent key must NOT fail the deployment. It is not on the availability path - the app starts fine without it and memory is simply off, with BuildAgent attaching no memory provider at all, so a turn makes zero Hindsight calls rather than calls that quietly fail. NOTE the reverse: SETTING this key turns on an always-on egress in which every non-incognito turn, user message and assistant reply both, is POSTed to a third party. Read ADR 0056 before supplying it.')
param hindsightApiKey string = ''

@secure()
@description('API key for Tavily web search (ADR 0155 - the TAVILY_API_KEY GitHub Actions secret). OPTIONAL like googleMapsApiKey/hindsightApiKey (no @minLength, empty default): an absent key must NOT fail the deployment. Not on the availability path: with no key the provider is skipped and search runs on the SearXNG sidecar. SETTING it sends web search queries to Tavily.')
param tavilyApiKey string = ''

@secure()
@description('API key for Firecrawl web search (ADR 0155 - the FIRECRAWL_API_KEY GitHub Actions secret). OPTIONAL like googleMapsApiKey/hindsightApiKey (no @minLength, empty default): an absent key must NOT fail the deployment. Not on the availability path: with no key the provider is skipped and search runs on the SearXNG sidecar. SETTING it sends web search queries to Firecrawl.')
param firecrawlApiKey string = ''

@description('Web search provider order (ADR 0155): comma-separated names from tavily, firecrawl; searxng is always last. OPTIONAL: when empty WebSearch__Providers is not emitted and the default order applies.')
param webSearchProviders string = ''

@description('Kill switch for Claude using Anthropic hosted web search (ADR 0156): the string false turns it off. OPTIONAL: when empty WebSearch__AnthropicHosted is not emitted and it stays on.')
param webSearchAnthropicHosted string = ''

@secure()
@description('Connection string of the existing Application Insights resource agent-42-appinsights (the APPLICATIONINSIGHTS_CONNECTION_STRING GitHub Actions secret). OPTIONAL, like googleMapsApiKey: when empty the app exports to the OTLP collector only. When set, traces with chat content stripped and metrics also go to Application Insights; logs never do. The resource is not managed here: it already exists, and connection-string ingestion needs no role assignment.')
param appInsightsConnectionString string = ''

@secure()
@description('VAPID private key for Web Push notifications (ADR 0028 — the VAPID_PRIVATE_KEY GitHub Actions secret). A manual prerequisite, but deliberately OPTIONAL like googleMapsApiKey (no @minLength, empty default): an absent key must NOT fail the deployment. It is not on the availability path — the app starts fine without it and push simply stays disabled (the UI hides the toggle). The matching public key + subject are non-secret and committed in appsettings.json.')
param vapidPrivateKey string = ''

@secure()
@description('Mailgun HTTP webhook signing key for inbound email (ADR 0096 - the MAILGUN_SIGNING_KEY GitHub Actions secret). OPTIONAL like googleMapsApiKey (no @minLength, empty default): an absent key must NOT fail the deployment, and the app starts fine. But NOT a graceful degradation: without it POST /api/email-in answers 503 and accepts nothing, because accepting unsigned webhooks would turn an optional secret into an optional security control. MANUAL PREREQS outside this repo: MX for the inbound subdomain pointing at Mailgun (DNS is at the registrar; this template only binds the ACA custom domain), and a Mailgun Route forwarding to https://<your host>/api/email-in.')
param mailgunSigningKey string = ''

@secure()
@description('Admin username for the Azure Container Registry (used for image pull).')
param acrAdminUsername string

@secure()
@description('Admin password for the Azure Container Registry (used for image pull).')
param acrAdminPassword string

@description('Name of the serverless Cosmos DB account to create. Must be globally unique, lowercase, 3-44 characters.')
param cosmosAccountName string = 'cosmos-agent42-${uniqueString(resourceGroup().id)}'

@description('Location for the Cosmos DB account. Defaults to the same location as other resources, but can be overridden independently if that region is temporarily out of capacity for new accounts.')
param cosmosLocation string = location

@description('Cosmos DB SQL database name used by the Orleans grain storage provider.')
param cosmosDatabaseName string = 'agent42'

@description('Cosmos DB SQL container name used by the Orleans grain storage provider.')
param cosmosContainerName string = 'agent-state'

@description('Cosmos DB SQL container name used for Orleans cluster membership (ADR 0174). Must equal ClusteringRegistration.CosmosContainer.')
param cosmosMembershipContainerName string = 'membership'

@description('Cosmos DB SQL container name used by the Orleans durable reminders provider.')
param cosmosRemindersContainerName string = 'reminders'

@description('Cosmos DB SQL container name used for document RAG vector search (ADR 0007). Setting it also switches the app onto the Cosmos document index (vs the in-memory one).')
param cosmosDocChunksContainerName string = 'doc-chunks'

@description('Cosmos DB SQL container name used for the searchable chat-message projection (ADR 0061). Setting it also switches the app onto the Cosmos chat search index (vs the in-memory one).')
param cosmosChatMessagesContainerName string = 'chat-messages'

@description('Name of the storage account to create for image attachments. Must be globally unique, lowercase alphanumeric, 3-24 characters.')
param storageAccountName string = 'stagent42${uniqueString(resourceGroup().id)}'

@description('Name of the private blob container that holds conversation image attachments.')
param attachmentsContainerName string = 'attachments'

@description('Name of the storage account holding the Azure Files share of copilot chats\' workspaces (ADR 0107). Separate from the key-free attachments account, because Container Apps mounts Azure Files with the account key. Globally unique, 3-24 lowercase alphanumeric.')
param copilotFilesAccountName string = 'stagent42cp${uniqueString(resourceGroup().id)}'

@description('Size cap in GiB of the copilot workspaces share.')
param copilotFilesShareQuotaGiB int = 10

@description('Whether the chat gateway offers Signal (ADR 0111, phase 3). Off until the Azure Files measurement of plan Step 24 passed. On, the backend runs a signal-cli child process and gets +0.5 CPU / +1Gi for its JVM.')
param signalEnabled bool = false

@description('User apps (ADR 0182): agent-written .NET apps the user approves, running inside the app container. false registers no tool, endpoint or schedule.')
param appsEnabled bool = true

@description('Backend CPU while Signal is on (containerCpu plus the signal-cli JVM). With SearXNG it must stay an allowed pair.')
param signalBackendCpu string = '1.0'

@description('Backend memory while Signal is on (containerMemory plus the signal-cli JVM).')
param signalBackendMemory string = '2Gi'

@description('Endpoint of the existing Azure AI Foundry / Azure OpenAI resource. Kept only as the DORMANT Foundry-provider inheritance source (ProviderSettings.ResolveFoundry): baseline Models:Providers is empty (ADR 0019), so nothing reads it today; a user\'s Foundry provider declares its own. Non-secret; harmless if unused.')
param azureOpenAIEndpoint string = ''

@description('Entra ID tenant id bound to DefaultAzureCredential for blob storage (user-delegation SAS) and ARM. Still required.')
param azureOpenAITenantId string = tenant().tenantId

@description('OTLP endpoint for OpenTelemetry export. Leave empty to disable OTLP export.')
param otlpEndpoint string = ''

@description('Client id of the Entra ID app registration used by built-in authentication (Easy Auth). Required: infra/bootstrap.sh creates the registration and prints the id (the AUTH_CLIENT_ID repo variable).')
param authClientId string

@secure()
@description('Client secret of the agent42-easyauth app registration. Rotate with: az ad app credential reset --id <authClientId>, then update the AAD_CLIENT_SECRET GitHub secret.')
param authClientSecret string

@description('Entra ID tenant id that issues sign-in tokens for built-in authentication.')
param authTenantId string = tenant().tenantId

@description('How long an Easy Auth session lasts before Entra is asked again, as a .NET TimeSpan (ADR 0090). The platform default is 08:00:00.')
param authSessionLifetime string = '14.00:00:00'

// Container Apps bills the PER-REPLICA total, and the sum across all containers in the replica must
// land on an allowed CPU/memory combination (CPU in 0.25 steps, memory = 2 GiB per CPU). Backend
// 0.5/1Gi + SearXNG 0.5/1Gi = 1.0 CPU / 2Gi per replica — an allowed pair, and roughly double the
// app's previous compute cost. Replicas stay pinned at 1 (rule 12's in-process state, ADR 0174), so there is
// exactly one SearXNG per deployment.
@description('CPU cores allocated to the backend container.')
param containerCpu string = '0.5'

@description('Memory allocated to the backend container.')
param containerMemory string = '1Gi'

@description('CPU cores allocated to the SearXNG sidecar. Must keep the replica total (backend + sidecar) on an allowed CPU/memory combination.')
param searxngCpu string = '0.5'

@description('Memory allocated to the SearXNG sidecar. Must keep the replica total (backend + sidecar) on an allowed CPU/memory combination.')
param searxngMemory string = '1Gi'

@description('Minimum replica count. Stays 1: scale-to-zero would drop the only silo and every reminder with it. Membership is a real table (ADR 0174), so more than one replica forms one cluster.')
@minValue(1)
@maxValue(1)
param minReplicas int = 1

@description('Maximum replica count. Default 1: raising it is the operator\'s call (the first rollover to this version must run at 1, ADR 0180). Above 1 the app forms one Orleans cluster through the membership table; what is shared and what stays per replica is CLAUDE.md rule 12. Signal refuses to start above 1 (ADR 0179).')
@minValue(1)
@maxValue(10)
param maxReplicas int = 1

@description('Concurrent HTTP requests per replica that add a replica (the HTTP scale rule). 10 is what Container Apps applies when no rule is declared, so declaring it changes nothing until maxReplicas is above 1. Open SSE streams count as requests.')
@minValue(1)
param httpScaleConcurrentRequests int = 10

@description('Custom domain hostname bound to the Container App ingress. Leave empty to skip binding a custom domain. Set BOTH this and customDomainCertificateName, or neither: deploy.yml preflight rejects exactly one, and a deployment that omits a bound domain unbinds it.')
param customDomainName string = ''

@description('Name of the existing managed certificate resource in the Container Apps environment backing customDomainName. Look up with: az containerapp env certificate list -n <environment> -g <environment resource group>. Update if the certificate is ever recreated. Set BOTH this and customDomainName, or neither.')
param customDomainCertificateName string = ''

@description('Public VAPID key for Web Push (ADR 0028). OPTIONAL: when empty no env var is emitted and the committed Push:VapidPublicKey in appsettings.json stays in force. A fork must set it, with vapidSubject, to the key pair of its own VAPID private key.')
param vapidPublicKey string = ''

@description('VAPID subject (a mailto: or https: URL) for Web Push. OPTIONAL, like vapidPublicKey.')
param vapidSubject string = ''

@description('Client id of the GitHub OAuth App behind "Sign in with GitHub" (ADR 0108). OPTIONAL: when empty the committed GitHub:OAuth:ClientId stays in force.')
param githubOAuthClientId string = ''

@description('Domain that receives inbound email through Mailgun (ADR 0096). OPTIONAL: when empty Email:InboundDomain stays empty and inbound email is not offered.')
param emailInboundDomain string = ''

@description('Entra object ids of the owners (ADR 0121, amended by 0128). OPTIONAL: when empty Access:Owners stays empty, so nobody is an owner (fails closed). Never local-dev.')
param accessOwners array = []

@description('Identity aliases (ADR 0074): an object of additional Entra object id -> the object id that owns the data. OPTIONAL: when empty no alias exists. An entry is an authorization grant.')
param identityAliases object = {}

@description('Tags applied to all created resources.')
param tags object = {
  application: 'agent42'
}

var containerImage = '${containerRegistryName}.azurecr.io/${imageName}:${imageTag}'
var searxngImage = '${containerRegistryName}.azurecr.io/${searxngImageName}:${searxngImageTag}'

module cosmos 'modules/cosmos.bicep' = {
  name: 'agent42-cosmos'
  params: {
    location: cosmosLocation
    accountName: cosmosAccountName
    databaseName: cosmosDatabaseName
    containerName: cosmosContainerName
    membershipContainerName: cosmosMembershipContainerName
    remindersContainerName: cosmosRemindersContainerName
    docChunksContainerName: cosmosDocChunksContainerName
    chatMessagesContainerName: cosmosChatMessagesContainerName
    tags: tags
  }
}

module storage 'modules/storage.bicep' = {
  name: 'agent42-storage'
  params: {
    location: location
    accountName: storageAccountName
    containerName: attachmentsContainerName
    tags: tags
  }
}

// Copilot chats' workspaces (ADR 0107): an Azure Files share, linked into the shared Container Apps environment and
// mounted into the backend container only.
module copilotFiles 'modules/copilot-files.bicep' = {
  name: 'agent42-copilot-files'
  params: {
    location: location
    accountName: copilotFilesAccountName
    shareName: 'copilot-workspaces'
    shareQuotaGiB: copilotFilesShareQuotaGiB
    signalShareName: 'signal-data'
    signalShareQuotaGiB: 1
    tags: tags
  }
}

resource copilotFilesAccount 'Microsoft.Storage/storageAccounts@2023-05-01' existing = {
  name: copilotFilesAccountName
  dependsOn: [copilotFiles]
}

module copilotEnvironmentStorage 'modules/copilot-environment-storage.bicep' = {
  name: 'agent42-copilot-environment-storage'
  scope: resourceGroup(containerAppsEnvironmentResourceGroup)
  params: {
    environmentName: containerAppsEnvironmentName
    storageName: 'agent42-copilot'
    accountName: copilotFiles.outputs.accountName
    accountKey: copilotFilesAccount.listKeys().keys[0].value
    shareName: copilotFiles.outputs.shareName
  }
}

// The chat gateway's signal-cli store (ADR 0111, phase 3): a second link, on the same account, to its own share. Always
// declared, so turning Signal on later changes no infra but the flag.
module signalEnvironmentStorage 'modules/copilot-environment-storage.bicep' = {
  name: 'agent42-signal-environment-storage'
  scope: resourceGroup(containerAppsEnvironmentResourceGroup)
  params: {
    environmentName: containerAppsEnvironmentName
    storageName: 'agent42-signal'
    accountName: copilotFiles.outputs.accountName
    accountKey: copilotFilesAccount.listKeys().keys[0].value
    shareName: copilotFiles.outputs.signalShareName
  }
}

// signal-cli's JVM (186 MiB idle, measured in plan Step 24b) gets its own headroom only while Signal is on: 0.75/1.5Gi
// + SearXNG 0.5/1Gi = 1.25 CPU / 2.5Gi, an allowed pair. Off, the replica stays at 1.0 / 2Gi.
var backendCpu = signalEnabled ? signalBackendCpu : containerCpu
var backendMemory = signalEnabled ? signalBackendMemory : containerMemory

module containerApp 'modules/container-app.bicep' = {
  name: 'agent42-container-app'
  params: {
    location: location
    containerAppName: containerAppName
    environmentName: containerAppsEnvironmentName
    environmentResourceGroup: containerAppsEnvironmentResourceGroup
    registryLoginServer: '${containerRegistryName}.azurecr.io'
    registryUsername: acrAdminUsername
    registryPassword: acrAdminPassword
    containerImage: containerImage
    searxngImage: searxngImage
    searxngCpu: searxngCpu
    searxngMemory: searxngMemory
    searxngSecret: searxngSecret
    googleMapsApiKey: googleMapsApiKey
    githubOAuthClientSecret: githubOAuthClientSecret
    hindsightApiKey: hindsightApiKey
    tavilyApiKey: tavilyApiKey
    firecrawlApiKey: firecrawlApiKey
    webSearchProviders: webSearchProviders
    webSearchAnthropicHosted: webSearchAnthropicHosted
    appInsightsConnectionString: appInsightsConnectionString
    vapidPrivateKey: vapidPrivateKey
    mailgunSigningKey: mailgunSigningKey
    cosmosAccountEndpoint: cosmos.outputs.documentEndpoint
    blobEndpoint: storage.outputs.blobEndpoint
    azureOpenAIEndpoint: azureOpenAIEndpoint
    cosmosDocChunksContainerName: cosmosDocChunksContainerName
    cosmosChatMessagesContainerName: cosmosChatMessagesContainerName
    azureOpenAITenantId: azureOpenAITenantId
    otlpEndpoint: otlpEndpoint
    authClientId: authClientId
    authClientSecret: authClientSecret
    authTenantId: authTenantId
    authSessionLifetime: authSessionLifetime
    customDomainName: customDomainName
    customDomainCertificateName: customDomainCertificateName
    vapidPublicKey: vapidPublicKey
    vapidSubject: vapidSubject
    githubOAuthClientId: githubOAuthClientId
    emailInboundDomain: emailInboundDomain
    accessOwners: accessOwners
    identityAliases: identityAliases
    copilotEnvironmentStorageName: copilotEnvironmentStorage.outputs.name
    signalEnvironmentStorageName: signalEnvironmentStorage.outputs.name
    signalEnabled: signalEnabled
    appsEnabled: appsEnabled
    cpu: backendCpu
    memory: backendMemory
    minReplicas: minReplicas
    maxReplicas: maxReplicas
    httpScaleConcurrentRequests: httpScaleConcurrentRequests
    tags: tags
  }
}

// Deployed after the Container App exists so its managed identity's principal id
// is known; deployed after Cosmos so the account exists to attach the role to.
module cosmosRoleAssignment 'modules/cosmos-role-assignment.bicep' = {
  name: 'agent42-cosmos-role-assignment'
  params: {
    accountName: cosmos.outputs.accountName
    principalId: containerApp.outputs.principalId
  }
}

// Grants the Container App identity Storage Blob Data Contributor on the attachments account.
// This is classic Azure RBAC (Microsoft.Authorization/roleAssignments), so it works here ONLY
// because the deploy service principal was granted "Role Based Access Control Administrator" on
// this resource group (a one-time manual step — see the gotchas file). If that elevation is ever
// removed, or the SP recreated, fall back to the manual `az role assignment create` grant.
module storageRoleAssignment 'modules/storage-role-assignment.bicep' = {
  name: 'agent42-storage-role-assignment'
  params: {
    accountName: storage.outputs.accountName
    principalId: containerApp.outputs.principalId
  }
}

@description('The URL of the deployed Agent 42 backend.')
output backendUrl string = 'https://${containerApp.outputs.fqdn}'

@description('Principal id of the system-assigned managed identity of the Container App. As of ADR 0017 the Foundry data plane (chat, Responses, embeddings) authenticates with azureOpenAIApiKey, and ARM model discovery is off, so the AI Foundry account grants "Cognitive Services OpenAI User" and "Reader" are NO LONGER REQUIRED for the app to function (leaving any existing grants is harmless). The identity is still used for blob storage (Storage Blob Data Contributor, handled in Bicep — modules/storage-role-assignment.bicep) and Cosmos (cosmos-role-assignment.bicep).')
output containerAppPrincipalId string = containerApp.outputs.principalId

@description('Name of the Cosmos DB account created for grain state.')
output cosmosAccountName string = cosmos.outputs.accountName

@description('Name of the storage account created for image attachments. Its blob endpoint is passed to the container app as Storage__BlobEndpoint; the container app identity is granted Storage Blob Data Contributor on it in Bicep (modules/storage-role-assignment.bicep).')
output storageAccountName string = storage.outputs.accountName
