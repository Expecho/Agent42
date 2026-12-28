/* Agent 42 — composition root. The ONLY module nobody imports, and the only caller of the
   per-feature wire*()/init*() entry points (ADR 0041).

   A wire*() that exists but is never called from here loads fine, throws nothing, and silently
   attaches no listeners — that feature's buttons just do nothing, and no build, lint or type check
   sees it. That is the frontend analogue of ADR 0040's composition-root failure mode, so the call
   list below is asserted by name in ProjectLayoutTests. */

import { agents, loadAgents, renderAgents, setAgents, setIncognito, wireAgents } from "./agents.js";
import { wireArtifacts } from "./artifacts.js";
import { wireAttachments } from "./attachments.js";
import { wireBackground } from "./background.js";
import { wireClientTools } from "./clienttools.js";
import { cacheGet } from "./cache.js";
import { wireComposer } from "./composer.js";
import { wireConfigHealth } from "./confighealth.js";
import { activeAgentId, activeId, openLinkedConversation, wireConversations } from "./conversations.js";
import { incognitoBtn, input, toolsBtn } from "./dom.js";
import { wireDrawer } from "./drawer.js";
import { wireEditFork } from "./editfork.js";
import { wireElicitation } from "./elicitation.js";
import { wireExport } from "./export.js";
import { groups, refreshGroups, setGroups, wireGroups } from "./groups.js";
import { initLocation } from "./location.js";
import { initMcpOAuthReturn, wireMcp } from "./mcp.js";
import { loadModels } from "./models.js";
import { profile, wireProfile } from "./profile.js";
import { initGitHubSignInReturn, loadProviders, wireProviders } from "./providers.js";
import { initPush } from "./push.js";
import { wirePwa } from "./pwa.js";
import { configureMcpApps } from "./mcpapps.js";
import { send, streaming, wireSend } from "./send.js";
import { wireSharedState } from "./sharedstate.js";
import { setTopbarShare, wireShareLinks } from "./sharelinks.js";
import { initShare } from "./sharetarget.js";
import { wireSearch } from "./search.js";
import { conversations, refreshConversations, renderSidebar, setConversations } from "./sidebar.js";
import { wireSkills } from "./skills.js";
import { wireChatGateway } from "./chatgateway.js";
import { wireWebSearch } from "./websearch.js";
import { wireMaps } from "./maps.js";
import { wireSpeech } from "./speech.js";
import { initTheme } from "./theme.js";
import { allToolKeys, loadTools, setChatTools, wireTools } from "./tools.js";
import { wireUsage } from "./usage.js";
import { wireUserMenu } from "./usermenu.js";
import { wireVoice } from "./voice.js";
import { wireWebhooks } from "./webhooks.js";
import { wireEvals } from "./agentevals.js";

// Paint the last-known agents + conversations from the cache at startup, so an offline (or slow)
// load shows the user's data before—or instead of—the network fetch resolving. The fire-and-forget
// loaders below overwrite both the arrays and the cache when the network succeeds; the length
// guards keep a cache paint from clobbering data the network already delivered (fast path wins).
async function hydrateFromCache() {
  const [cachedConvs, cachedAgents, cachedGroups] = await Promise.all([
    cacheGet("conversations"),
    cacheGet("agents"),
    cacheGet("groups"),
  ]);
  // Groups are seeded BEFORE the sidebar is painted, never after: renderSidebar partitions the
  // conversations by group id, so a paint with an empty group list would put every filed chat in the
  // recency walk and then visibly reflow it into its group a moment later (ADR 0073).
  if (cachedGroups && groups.length === 0) setGroups(cachedGroups);
  if (cachedConvs && conversations.length === 0) {
    setConversations(cachedConvs);
    renderSidebar();
  }
  if (cachedAgents && agents.length === 0) {
    setAgents(cachedAgents);
    renderAgents();
  }
}

/* ————— wiring ————— */

wireShareLinks();
wireExport();
wireAgents();
wireAttachments();
wireArtifacts();
wireConversations();
wireSearch();
wireGroups();
wireDrawer();
wireSend();
wireBackground();
// MCP App views can ask for a user turn (ADR 0133); the host module cannot import send.js, so it is handed these here.
configureMcpApps({ isStreaming: () => streaming, send });
wireEditFork();
wireClientTools();
wireElicitation();
wireSharedState();
wireComposer();
wireProfile();
wireUserMenu();
wireTools();
wireProviders();
wireConfigHealth();
wireMcp();
wireSkills();
wireChatGateway();
wireWebSearch();
wireMaps();
wireUsage();
wireSpeech();
wireVoice();
wireWebhooks();
wireEvals();
wirePwa();

/* ————— init ————— */

const modelsReady = loadModels();
void loadProviders(); // also sets userDefaultEmbeddingModel at startup, so the composer's document-attach gate works
void hydrateFromCache(); // paint cached agents + conversations first, so offline (or slow) loads aren't empty (ADR 0032)
const conversationsReady = refreshConversations();
void refreshGroups(); // the user's custom sidebar groups (ADR 0073)
const agentsReady = loadAgents();
const profileReady = initTheme(); // loads the profile and reconciles the theme (server wins over the pre-paint cache)
const toolsReady = loadTools();
// The initial state is a fresh regular chat, so the per-chat tools button is available (ADR 0021),
// and incognito can be chosen — off and interactive until the first send (ADR 0034).
toolsBtn.hidden = false;
incognitoBtn.hidden = false;
setIncognito(false, true);
// Same reason the tool seed below is needed: an empty boot chat has nothing to expose, and a link minted
// here would resolve to nothing.
setTopbarShare(null);
// The boot chat isn't created through startNewConversation(), so seed its composer tool selection
// from the user default once BOTH the profile (enabledTools) and the catalog (allToolKeys) have
// loaded — otherwise the Tools popover shows an empty set on startup instead of the saved default
// (ADR 0021). Guard on the chat still being the untouched boot chat with no agent, so a share
// hand-off (initShare → startNewConversation) or an opened conversation (selectConversation, which
// sets chatTools from the server) wins the race instead of being clobbered. null default = all.
const bootChatId = activeId;
void Promise.all([profileReady, toolsReady]).then(() => {
  if (activeId === bootChatId && activeAgentId === null) {
    setChatTools(profile.enabledTools ?? allToolKeys());
  }
});
void openLinkedConversation(Promise.allSettled([conversationsReady, modelsReady, agentsReady, profileReady, toolsReady]));
void initLocation();
void initPush(); // wires the push toggle + the SW open-conversation message handler (ADR 0028)
void initShare(); // opens the destination picker when this load is an Android share hand-off
void initMcpOAuthReturn(); // surfaces the result when this load is an OAuth callback return
void initGitHubSignInReturn(); // likewise for the GitHub sign-in callback (ADR 0108)
input.focus();
