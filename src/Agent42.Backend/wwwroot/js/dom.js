/* Agent 42 — element handles — every getElementById lookup, in one place. Split out of app.js (ADR 0041). */

import { wireTabs } from "./tabs.js";

export const conversationList = document.getElementById("conversationList");
export const searchInput = document.getElementById("searchInput");
export const newChatBtn = document.getElementById("newChatBtn");
export const thread = document.getElementById("thread");
export const chatScroll = document.getElementById("chatScroll");
export const emptyState = document.getElementById("emptyState");
export const form = document.getElementById("composerForm");
export const input = document.getElementById("promptInput");
export const attachBtn = document.getElementById("attachBtn");
export const micBtn = document.getElementById("micBtn");
export const voiceBtn = document.getElementById("voiceBtn");
export const stopBtn = document.getElementById("stopBtn");
export const fileInput = document.getElementById("fileInput");
export const attachmentPreview = document.getElementById("attachmentPreview");
export const modelSelect = document.getElementById("modelSelect");
export const modelField = document.getElementById("modelField");
export const noModelHint = document.getElementById("noModelHint");
export const agentLabel = document.getElementById("agentLabel");
export const menuToggle = document.getElementById("menuToggle");
export const collapseSidebarBtn = document.getElementById("collapseSidebarBtn");
export const backdrop = document.getElementById("backdrop");
export const app = document.querySelector(".app");

// Token-usage dashboard (ADR 0031) — a dedicated full-page overlay, opened from the sidebar footer.
export const openUsageBtn = document.getElementById("openUsageBtn");
export const usageView = document.getElementById("usageView");
export const usageCloseBtn = document.getElementById("usageCloseBtn");
export const usageApplication = document.getElementById("usageApplication");
export const usageRange = document.getElementById("usageRange");
export const usageRefresh = document.getElementById("usageRefresh");
export const usageTiles = {
  toolCalls: document.getElementById("usageTileToolCalls"),
  input: document.getElementById("usageTileInput"),
  output: document.getElementById("usageTileOutput"),
  cached: document.getElementById("usageTileCached"),
  calls: document.getElementById("usageTileCalls"),
  errors: document.getElementById("usageTileErrors"),
  cost: document.getElementById("usageTileCost"),
};
export const usageModelsBody = document.getElementById("usageModelsBody");
export const usageModelsEmpty = document.getElementById("usageModelsEmpty");
export const usageToolsBody = document.getElementById("usageToolsBody");
export const usageToolsEmpty = document.getElementById("usageToolsEmpty");
export const usageUsersBody = document.getElementById("usageUsersBody");
export const usageUsersEmpty = document.getElementById("usageUsersEmpty");
export const agentList = document.getElementById("agentList");
export const addAgentBtn = document.getElementById("addAgentBtn");
export const agentDialog = document.getElementById("agentDialog");
export const agentForm = document.getElementById("agentForm");
export const agentFormTitle = document.getElementById("agentFormTitle");
export const agentNameInput = document.getElementById("agentName");
export const agentDescriptionInput = document.getElementById("agentDescription");
export const agentModelSelect = document.getElementById("agentModelSelect");
export const agentGitHubReconnectNote = document.getElementById("agentGitHubReconnectNote");
export const agentSystemPromptInput = document.getElementById("agentSystemPrompt");
export const agentContinuousInput = document.getElementById("agentContinuous");
export const agentContinuousNote = document.getElementById("agentContinuousNote");
export const agentRetentionSelect = document.getElementById("agentRetention");
export const agentKindField = document.getElementById("agentKindField");
export const agentKindSelect = document.getElementById("agentKindSelect");
export const agentMcpExposedInput = document.getElementById("agentMcpExposed");
export const agentMcpUrl = document.getElementById("agentMcpUrl");
export const agentMcpUrlCopyBtn = document.getElementById("agentMcpUrlCopyBtn");
export const agentKeySection = document.getElementById("agentKeySection");
export const agentRegenerateKeyBtn = document.getElementById("agentRegenerateKeyBtn");
export const agentKeyReveal = document.getElementById("agentKeyReveal");
export const agentKeyValue = document.getElementById("agentKeyValue");
export const agentKeyCopyBtn = document.getElementById("agentKeyCopyBtn");
export const agentEmailSection = document.getElementById("agentEmailSection");
export const agentEmailValue = document.getElementById("agentEmailValue");
export const agentEmailCopyBtn = document.getElementById("agentEmailCopyBtn");
export const agentRegenerateEmailBtn = document.getElementById("agentRegenerateEmailBtn");
export const agentEmailNote = document.getElementById("agentEmailNote");
export const agentEmailPlainRow = document.getElementById("agentEmailPlainRow");
export const agentEmailPlainInput = document.getElementById("agentEmailPlainInput");
export const agentEmailPlainHint = document.getElementById("agentEmailPlainHint");
export const agentEmailError = document.getElementById("agentEmailError");
export const agentRunUrl = document.getElementById("agentRunUrl");
export const agentRunUrlCopyBtn = document.getElementById("agentRunUrlCopyBtn");
export const agentCancelBtn = document.getElementById("agentCancelBtn");
// The agent's outbound webhook panel (ADR 0094).
export const agentWebhookUnsaved = document.getElementById("agentWebhookUnsaved");
export const agentWebhookSection = document.getElementById("agentWebhookSection");
export const agentWebhookUrl = document.getElementById("agentWebhookUrl");
export const agentWebhookSaveBtn = document.getElementById("agentWebhookSaveBtn");
export const agentWebhookTestBtn = document.getElementById("agentWebhookTestBtn");
export const agentWebhookRotateBtn = document.getElementById("agentWebhookRotateBtn");
export const agentWebhookRemoveBtn = document.getElementById("agentWebhookRemoveBtn");
export const agentWebhookStatus = document.getElementById("agentWebhookStatus");
export const agentWebhookSecretReveal = document.getElementById("agentWebhookSecretReveal");
export const agentWebhookSecretValue = document.getElementById("agentWebhookSecretValue");
export const agentWebhookSecretCopyBtn = document.getElementById("agentWebhookSecretCopyBtn");
export const agentWebhookLog = document.getElementById("agentWebhookLog");

export const openProfileBtn = document.getElementById("openProfileBtn");
export const signOutLink = document.getElementById("signOutLink");
export const userMenu = document.getElementById("userMenu");
export const userMenuBtn = document.getElementById("userMenuBtn");
export const userMenuList = document.getElementById("userMenuList");
export const userMenuWho = document.getElementById("userMenuWho");
export const userAvatar = document.getElementById("userAvatar");
export const profileDialog = document.getElementById("profileDialog");
export const profileForm = document.getElementById("profileForm");
export const profileLanguage = document.getElementById("profileLanguage");
export const profileTimeZone = document.getElementById("profileTimeZone");
export const profileTimeZoneList = document.getElementById("profileTimeZoneList");
export const profileTimeZoneDeviceBtn = document.getElementById("profileTimeZoneDeviceBtn");
export const profileTheme = document.getElementById("profileTheme");
export const profilePalette = document.getElementById("profilePalette");
export const profileSuggest = document.getElementById("profileSuggest");
export const profileCancelBtn = document.getElementById("profileCancelBtn");
// The rail + drill-down shell. #profileNav is the element carrying role="tablist" — the rail click is
// delegated there rather than bound per tab, because the inline SVG icons mean e.target is usually a
// <path>. The back/detail-title pair and the × are the mobile chrome; the status line and the Tools
// badge are wired in profile.js.
export const profileNav = document.getElementById("profileNav");
export const prefsCloseBtn = document.getElementById("prefsCloseBtn");
export const prefsBackBtn = document.getElementById("prefsBackBtn");
export const prefsDetailTitle = document.getElementById("prefsDetailTitle");
export const prefsStatus = document.getElementById("prefsStatus");
export const toolsCount = document.getElementById("toolsCount");
export const locationEnableBtn = document.getElementById("locationEnableBtn");
export const locationStatus = document.getElementById("locationStatus");
export const pushSection = document.getElementById("pushSection");
export const pushStatus = document.getElementById("pushStatus");
export const pushToggleBtn = document.getElementById("pushToggleBtn");
export const pushTestBtn = document.getElementById("pushTestBtn");
export const pushTestStatus = document.getElementById("pushTestStatus");
// Preferences + agent dialog tabs. wireTabs (defined near openProfileDialog) takes [tab, panel]
// pairs in tablist order, attaches the click + keyboard nav, and returns a select(index, focus).
// Configuration and Skills are APPENDED, never inserted: initMcpOAuthReturn deep-links to
// select(3) (the MCP tab), so MCP must stay index 3 — a new tab placed before it would shift MCP and
// break the OAuth return. Append → MCP stays 3, Configuration is 4, Skills is 5, Chat apps is 6, Web search is 7.
// The Configuration tab starts [hidden] in index.html and is revealed for owners only (confighealth.js).
export const tabConfig = document.getElementById("tabConfig");
export const profileTabs = wireTabs([
  [document.getElementById("tabGeneral"), document.getElementById("panelGeneral")],
  [document.getElementById("tabTools"), document.getElementById("panelTools")],
  [document.getElementById("tabProviders"), document.getElementById("panelProviders")],
  [document.getElementById("tabMcp"), document.getElementById("panelMcp")],
  [document.getElementById("tabConfig"), document.getElementById("panelConfig")],
  [document.getElementById("tabSkills"), document.getElementById("panelSkills")],
  [document.getElementById("tabChat"), document.getElementById("panelChat")],
  [document.getElementById("tabWebSearch"), document.getElementById("panelWebSearch")],
  [document.getElementById("tabMaps"), document.getElementById("panelMaps")],
  [document.getElementById("tabApps"), document.getElementById("panelApps")],
]);

// User apps (ADR 0182).
export const tabApps = document.getElementById("tabApps");
export const appsList = document.getElementById("appsList");
export const appsSecrets = document.getElementById("appsSecrets");
export const appsStatus = document.getElementById("appsStatus");

// Google Maps key (ADR 0167 amendment). Maps is tab index 8.
export const mapsKeyInput = document.getElementById("mapsKeyInput");
export const mapsKeyState = document.getElementById("mapsKeyState");
export const mapsKeyStatus = document.getElementById("mapsKeyStatus");
export const mapsKeySaveBtn = document.getElementById("mapsKeySaveBtn");
export const mapsKeyTestBtn = document.getElementById("mapsKeyTestBtn");
export const mapsKeyRemoveBtn = document.getElementById("mapsKeyRemoveBtn");

// Web search (ADR 0157).
export const webSearchList = document.getElementById("webSearchList");
export const webSearchStatus = document.getElementById("webSearchStatus");
export const webSearchHostedInput = document.getElementById("webSearchHostedInput");
export const webSearchAnyUrlInput = document.getElementById("webSearchAnyUrlInput");

// Chat apps (ADR 0111).
export const addChatConnectionBtn = document.getElementById("addChatConnectionBtn");
export const chatConnectionList = document.getElementById("chatConnectionList");
export const chatDialog = document.getElementById("chatDialog");
export const chatForm = document.getElementById("chatForm");
export const chatFormTitle = document.getElementById("chatFormTitle");
export const chatPlatformSelect = document.getElementById("chatPlatform");
export const chatSetupNote = document.getElementById("chatSetupNote");
export const chatNameInput = document.getElementById("chatName");
export const chatBotTokenInput = document.getElementById("chatBotToken");
export const chatAppTokenField = document.getElementById("chatAppTokenField");
export const chatAppTokenInput = document.getElementById("chatAppToken");
export const chatTargetSelect = document.getElementById("chatTarget");
export const chatEnabledInput = document.getElementById("chatEnabled");
export const chatGroupsInput = document.getElementById("chatGroups");
export const chatVoiceNotesInput = document.getElementById("chatVoiceNotes");
export const chatNotificationsInput = document.getElementById("chatNotifications");
export const chatPairingSection = document.getElementById("chatPairingSection");
export const chatPairingText = document.getElementById("chatPairingText");
export const chatPairingCodeBox = document.getElementById("chatPairingCodeBox");
export const chatPairingCode = document.getElementById("chatPairingCode");
export const chatPairingCopyBtn = document.getElementById("chatPairingCopyBtn");
export const chatBotTokenField = document.getElementById("chatBotTokenField");
export const chatSignalSection = document.getElementById("chatSignalSection");
export const chatSignalNote = document.getElementById("chatSignalNote");
export const chatSignalRegister = document.getElementById("chatSignalRegister");
export const chatSignalNumber = document.getElementById("chatSignalNumber");
export const chatSignalCaptcha = document.getElementById("chatSignalCaptcha");
export const chatSignalVoice = document.getElementById("chatSignalVoice");
export const chatSignalRegisterBtn = document.getElementById("chatSignalRegisterBtn");
export const chatSignalVerify = document.getElementById("chatSignalVerify");
export const chatSignalVerifyText = document.getElementById("chatSignalVerifyText");
export const chatSignalCode = document.getElementById("chatSignalCode");
export const chatSignalPin = document.getElementById("chatSignalPin");
export const chatSignalVerifyBtn = document.getElementById("chatSignalVerifyBtn");
export const chatRepairBtn = document.getElementById("chatRepairBtn");
export const chatError = document.getElementById("chatError");
export const chatDeleteBtn = document.getElementById("chatDeleteBtn");
export const chatCancelBtn = document.getElementById("chatCancelBtn");
export const agentTabs = wireTabs([
  [document.getElementById("tabAgentGeneral"), document.getElementById("panelAgentGeneral")],
  [document.getElementById("tabAgentTools"), document.getElementById("panelAgentTools")],
  [document.getElementById("tabAgentApi"), document.getElementById("panelAgentApi")],
  // APPENDED, never inserted: saveAgent selects the API-key tab as index 2.
  [document.getElementById("tabAgentWebhook"), document.getElementById("panelAgentWebhook")],
  [document.getElementById("tabAgentEvals"), document.getElementById("panelAgentEvals")],
]);

// The agent's evals panel (ADR 0172).
export const agentEvalsUnsaved = document.getElementById("agentEvalsUnsaved");
export const agentEvalsSection = document.getElementById("agentEvalsSection");
export const agentEvalsList = document.getElementById("agentEvalsList");
export const agentEvalsEditor = document.getElementById("agentEvalsEditor");
export const agentEvalsAddBtn = document.getElementById("agentEvalsAddBtn");
export const agentEvalsRunBtn = document.getElementById("agentEvalsRunBtn");
export const agentEvalsEstimate = document.getElementById("agentEvalsEstimate");
export const agentEvalsStatus = document.getElementById("agentEvalsStatus");
export const agentEvalsResults = document.getElementById("agentEvalsResults");

export const defaultModelSelect = document.getElementById("defaultModelSelect");
export const embeddingModelSelect = document.getElementById("embeddingModelSelect");
export const speechModelSelect = document.getElementById("speechModelSelect");
export const transcriptionModelSelect = document.getElementById("transcriptionModelSelect");
export const providerList = document.getElementById("providerList");
export const addProviderBtn = document.getElementById("addProviderBtn");
export const githubSignInBtn = document.getElementById("githubSignInBtn");
export const githubSignInNote = document.getElementById("githubSignInNote");
export const providerDialog = document.getElementById("providerDialog");
export const providerForm = document.getElementById("providerForm");
export const providerFormTitle = document.getElementById("providerFormTitle");
export const providerKeyInput = document.getElementById("providerKey");
export const providerKindSelect = document.getElementById("providerKind");
export const providerDisplayNameInput = document.getElementById("providerDisplayName");
export const providerEndpointInput = document.getElementById("providerEndpoint");
export const providerApiKeyInput = document.getElementById("providerApiKey");
export const providerResponsesField = document.getElementById("providerResponsesField");
export const providerAnthropicNote = document.getElementById("providerAnthropicNote");
export const providerDecisionNote = document.getElementById("providerDecisionNote");
export const providerResponsesApi = document.getElementById("providerResponsesApi");
export const providerModelList = document.getElementById("providerModelList");
export const addModelRowBtn = document.getElementById("addModelRowBtn");
export const providerError = document.getElementById("providerError");
export const providerCancelBtn = document.getElementById("providerCancelBtn");

// Remote MCP servers (config-driven remote MCP servers) — mirrors the provider dialog.
export const mcpServerList = document.getElementById("mcpServerList");
export const addMcpServerBtn = document.getElementById("addMcpServerBtn");
// Uploaded agent skills (ADR 0049) — mirrors the MCP server list, minus an editor: a skill IS a file,
// so "edit" is "upload again" and the server replaces by name.
export const skillList = document.getElementById("skillList");
export const addSkillBtn = document.getElementById("addSkillBtn");
export const skillFileInput = document.getElementById("skillFile");
export const skillStatus = document.getElementById("skillStatus");
export const configHealthList = document.getElementById("configHealthList");
export const runConfigProbesBtn = document.getElementById("runConfigProbesBtn");
export const searxngUiLink = document.getElementById("searxngUiLink");
export const mcpDialog = document.getElementById("mcpDialog");
export const mcpForm = document.getElementById("mcpForm");
export const mcpFormTitle = document.getElementById("mcpFormTitle");
export const mcpNameInput = document.getElementById("mcpName");
export const mcpEndpointInput = document.getElementById("mcpEndpoint");
export const mcpEndpointField = document.getElementById("mcpEndpointField");
export const mcpBridgeSection = document.getElementById("mcpBridgeSection");
export const mcpBridgeRegenerateBtn = document.getElementById("mcpBridgeRegenerateBtn");
export const mcpBridgeKeyReveal = document.getElementById("mcpBridgeKeyReveal");
export const mcpBridgeKeyValue = document.getElementById("mcpBridgeKeyValue");
export const mcpBridgeKeyCopyBtn = document.getElementById("mcpBridgeKeyCopyBtn");
export const mcpBridgeCommand = document.getElementById("mcpBridgeCommand");
export const mcpEnabledInput = document.getElementById("mcpEnabled");
export const mcpSeedsUrlsInput = document.getElementById("mcpSeedsUrls");
export const mcpAppsEnabledInput = document.getElementById("mcpAppsEnabled");
export const mcpAuthSelect = document.getElementById("mcpAuth");
export const mcpHeaderNameField = document.getElementById("mcpHeaderNameField");
export const mcpHeaderNameInput = document.getElementById("mcpHeaderName");
export const mcpHeaderValueField = document.getElementById("mcpHeaderValueField");
export const mcpHeaderValueInput = document.getElementById("mcpHeaderValue");
export const mcpAuthorityField = document.getElementById("mcpAuthorityField");
export const mcpAuthorityInput = document.getElementById("mcpAuthority");
export const mcpClientIdField = document.getElementById("mcpClientIdField");
export const mcpClientIdInput = document.getElementById("mcpClientId");
export const mcpClientSecretField = document.getElementById("mcpClientSecretField");
export const mcpClientSecretInput = document.getElementById("mcpClientSecret");
export const mcpScopesField = document.getElementById("mcpScopesField");
export const mcpScopesInput = document.getElementById("mcpScopes");
export const mcpOAuthNote = document.getElementById("mcpOAuthNote");
export const mcpError = document.getElementById("mcpError");
export const mcpCancelBtn = document.getElementById("mcpCancelBtn");
export const mcpTestBtn = document.getElementById("mcpTestBtn");
export const mcpConnectBtn = document.getElementById("mcpConnectBtn");
export const mcpTestResult = document.getElementById("mcpTestResult");
export const mcpTabResult = document.getElementById("mcpTabResult");

// Selectable tools (ADR 0021): checkbox groups in the agent + preferences dialogs, and a per-chat popover.
export const agentToolChecks = document.getElementById("agentToolChecks");
export const profileToolChecks = document.getElementById("profileToolChecks");
export const toolsBtn = document.getElementById("toolsBtn");
// Run in background (ADR 0165): the composer toggle that detaches the next prompt to its own chat.
export const bgBtn = document.getElementById("bgBtn");
export const incognitoBtn = document.getElementById("incognitoBtn");
export const toolsDialog = document.getElementById("toolsDialog");
export const chatToolChecks = document.getElementById("chatToolChecks");
export const toolsDoneBtn = document.getElementById("toolsDoneBtn");

// Web Share Target picker (Android PWA, ADR 0023): a shared payload lands on a /?share=1 load.
export const shareDialog = document.getElementById("shareDialog");
export const shareAgentList = document.getElementById("shareAgentList");
export const shareNewChatBtn = document.getElementById("shareNewChatBtn");
export const shareCancelBtn = document.getElementById("shareCancelBtn");

// Read-only share link (ADR 0035): mint/share-or-copy/revoke a public, no-login link to one conversation.
// Distinct from the ADR 0023 Web Share Target above (which shares INTO the app).
export const shareLinkDialog = document.getElementById("shareLinkDialog");
export const shareLinkConvTitle = document.getElementById("shareLinkConvTitle");
export const shareLinkCreateBtn = document.getElementById("shareLinkCreateBtn");
export const shareLinkResult = document.getElementById("shareLinkResult");
export const shareLinkUrl = document.getElementById("shareLinkUrl");
export const shareLinkShareBtn = document.getElementById("shareLinkShareBtn");
export const shareLinkCopyBtn = document.getElementById("shareLinkCopyBtn");
export const shareLinkRevokeBtn = document.getElementById("shareLinkRevokeBtn");
export const shareLinkCloseBtn = document.getElementById("shareLinkCloseBtn");
export const exportMarkdownLink = document.getElementById("exportMarkdownLink");
export const exportJsonLink = document.getElementById("exportJsonLink");
export const exportZipLink = document.getElementById("exportZipLink");
export const exportAllBtn = document.getElementById("exportAllBtn");
export const exportAllStatus = document.getElementById("exportAllStatus");
// Second entry point into the same dialog, in the persistent topbar cluster beside #incognitoBtn.
export const topbarShareBtn = document.getElementById("topbarShareBtn");
// The chat's artifacts list (ADR 0084): reaches the artifact pane without a card. Hidden until the chat has one.
export const artifactsBtn = document.getElementById("artifactsBtn");

// Custom conversation groups (ADR 0073): the transmissions-header "+", the shared create/rename name
// dialog, and the move-to-group picker that is the touch path for what a mouse does by dragging.
export const addGroupBtn = document.getElementById("addGroupBtn");
export const groupNameDialog = document.getElementById("groupNameDialog");
export const groupNameTitle = document.getElementById("groupNameTitle");
export const groupNameInput = document.getElementById("groupNameInput");
export const groupNameSaveBtn = document.getElementById("groupNameSaveBtn");
export const groupNameCancelBtn = document.getElementById("groupNameCancelBtn");
export const moveToGroupDialog = document.getElementById("moveToGroupDialog");
export const moveToGroupConvTitle = document.getElementById("moveToGroupConvTitle");
export const moveToGroupList = document.getElementById("moveToGroupList");
export const moveToGroupSaveBtn = document.getElementById("moveToGroupSaveBtn");
export const moveToGroupCancelBtn = document.getElementById("moveToGroupCancelBtn");
// Client tools (ADR 0089): the model asks the user to approve an action.
export const confirmActionDialog = document.getElementById("confirmActionDialog");
export const confirmActionText = document.getElementById("confirmActionText");
export const confirmActionApproveBtn = document.getElementById("confirmActionApproveBtn");
export const confirmActionDeclineBtn = document.getElementById("confirmActionDeclineBtn");
// MCP elicitation (ADR 0095).
export const mcpElicitationDialog = document.getElementById("mcpElicitationDialog");
export const mcpElicitationServer = document.getElementById("mcpElicitationServer");
export const mcpElicitationMessage = document.getElementById("mcpElicitationMessage");
export const mcpElicitationFields = document.getElementById("mcpElicitationFields");
export const mcpElicitationUrlBox = document.getElementById("mcpElicitationUrlBox");
export const mcpElicitationHost = document.getElementById("mcpElicitationHost");
export const mcpElicitationUrl = document.getElementById("mcpElicitationUrl");
export const mcpElicitationDeclineBtn = document.getElementById("mcpElicitationDeclineBtn");
export const mcpElicitationSubmitBtn = document.getElementById("mcpElicitationSubmitBtn");
// Shared state (ADR 0089): the panel above the composer.
export const sharedStatePanel = document.getElementById("sharedStatePanel");
