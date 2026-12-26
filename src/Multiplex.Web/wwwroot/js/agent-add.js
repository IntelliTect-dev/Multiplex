// Add to ChatGPT and Add to Gemini, done for the person (#316). When they have connected their account there to Multiplex,
// a click asks Multiplex to add the "<Service> (Multiplex)" connector, opens the next step in a new tab, and shows
// "Connected" on the row once it is. On any failure the tab opens the agent's own page instead, with the address already
// copied, and the row says why. Without a connected account ChatGPT's link works as it always did, because this script then
// leaves the click alone; Gemini's opens Multiplex's page for the Google sign-in, which is asked for once.

const form = document.getElementById('chatgpt-agent');
// How often, and for how long, the row asks whether the sign-in finished. For ChatGPT each ask is two calls to it; for
// Gemini it is none, because Multiplex finishes the add and knows.
const pollEvery = 5000;
const pollFor = 5 * 60 * 1000;

function connectionsOf(slug) {
  return document.querySelector(`[data-service="${CSS.escape(slug)}"] [data-connections]`);
}

function token() {
  const input = form?.querySelector('input[name="__RequestVerificationToken"]');
  return input ? input.value : '';
}

// Copies inside the click, while the page still has the focus and the click's permission; later it would fail.
async function copyNow(text) {
  try {
    await navigator.clipboard.writeText(text);
    return true;
  } catch {
    return false;
  }
}

function agentAdd(agent) {
  const base = `/agents/${agent.key}/connectors`;
  const busy = new Set();
  const polling = new Set();
  let ready = false;
  let needsAccount = false;

  function statusOf(slug) {
    return document.querySelector(`[data-${agent.key}-status="${CSS.escape(slug)}"]`);
  }

  function show(slug, text) {
    const status = statusOf(slug);
    if (status) status.textContent = text;
  }

  // While the agent has the app but its sign-in is not finished, the row shows only the agent's note, not "Not added" beside
  // it (owner's N56). A list that names an agent stays. Any other outcome shows the list again.
  function showAddedNotSignedIn(slug, text) {
    const list = connectionsOf(slug);
    if (list && connections.agentsOn(slug).length === 0) list.hidden = true;
    show(slug, text);
  }

  function showConnections(slug) {
    const list = connectionsOf(slug);
    if (list) list.hidden = false;
  }

  // The row's list of connected agents (#398), from Multiplex's own sign-ins. The agent reporting a connection joins that
  // list instead of saying Connected a second time, and a row the agent is connected to never says "Not added". Where the
  // page shows no list (nobody signed in), the agent's status says Connected as before.
  function markConnected(slug) {
    const list = connectionsOf(slug);
    if (!list) {
      show(slug, 'Connected');
      return;
    }
    list.hidden = false;
    connections.addReported(slug, agent.name);
    show(slug, '');
  }

  // Which services are already connected; also whether this person can use the automatic add at all.
  async function load() {
    if (!form || form.dataset.signedIn !== 'true') return;
    try {
      const response = await fetch(base, { credentials: 'same-origin' });
      const body = await response.json();
      needsAccount = !!agent.connectPage && (body.reason === 'no-session' || body.reason === 'signed-out');
      if (!response.ok) return;
      ready = true;
      for (const service of body.services ?? []) {
        if (service.connected) markConnected(service.slug);
        else if (service.added) showAddedNotSignedIn(service.slug, agent.addedNote);
        else if (agent.listDecides && connections.isConnected(service.slug, agent.name)) show(service.slug, `${agent.name}'s own list does not have it any more. Add it again below.`);
      }
    } catch {
      // Not ready: the link keeps its old behaviour.
    } finally {
      document.body.dataset[`${agent.key}Ready`] = String(ready);
    }
  }

  // Asks until the agent reports the connector connected. Stops at the first refusal: a bot check is never retried.
  async function waitUntilConnected(slug) {
    if (polling.has(slug)) return;
    polling.add(slug);
    try {
      await poll(slug);
    } finally {
      polling.delete(slug);
    }
  }

  async function poll(slug) {
    const deadline = Date.now() + pollFor;
    const before = connections.isConnected(slug, agent.name);
    while (Date.now() < deadline) {
      await new Promise((resolve) => setTimeout(resolve, pollEvery));
      // Multiplex saw the sign-in finish first (connections.js), so the agent need not be asked.
      // Gemini may hold a sign-in with no app saved, so there Multiplex's answer below decides.
      if (!agent.listDecides && !before && connections.isConnected(slug, agent.name)) {
        markConnected(slug);
        return;
      }
      let body;
      try {
        const response = await fetch(`${base}/${encodeURIComponent(slug)}`, { credentials: 'same-origin' });
        body = await response.json();
      } catch {
        continue;
      }
      if (body.connected) {
        markConnected(slug);
        return;
      }
      if (body.fallback) {
        showConnections(slug);
        show(slug, agent.listDecides ? body.message : `${body.message} Reload this page after you finish the sign-in.`);
        return;
      }
    }
    showConnections(slug);
    show(slug, 'Not connected yet. Finish the sign-in, then reload this page.');
  }

  document.addEventListener('click', async (event) => {
    const link = event.target instanceof Element ? event.target.closest(`a[data-${agent.key}-slug]`) : null;
    // A connected service's button opens the agent's page to manage it (#506); there is nothing to add.
    if (!link || link.dataset.state === 'connected') return;
    const slug = link.dataset[`${agent.key}Slug`];
    if (needsAccount) {
      event.preventDefault();
      window.open(agent.connectPage, '_blank', 'noopener');
      show(slug, agent.connectNote);
      return;
    }
    if (!ready) return;
    if (busy.has(slug)) {
      event.preventDefault();
      return;
    }
    // Opened now, inside the click, so the browser does not block it; it is sent where it must go below. When the
    // browser blocks it anyway, the click is left to the link, which is the old flow.
    const tab = window.open('about:blank', '_blank');
    if (!tab) return;
    event.preventDefault();
    tab.opener = null;
    try { tab.document.title = `Adding to ${agent.name}...`; tab.document.body.textContent = `Adding to ${agent.name}...`; } catch { /* not ours to write */ }
    const copied = copyNow(link.dataset.copy);
    busy.add(slug);
    show(slug, `Adding to ${agent.name}...`);
    try {
      let body;
      try {
        const response = await fetch(`${base}/${encodeURIComponent(slug)}`, {
          method: 'POST',
          credentials: 'same-origin',
          headers: { RequestVerificationToken: token() },
        });
        body = await response.json();
      } catch {
        body = { fallback: true, message: 'Multiplex could not be reached.' };
      }
      if (body.connected) {
        tab.close();
        markConnected(slug);
      } else if (body.authorizeUrl) {
        tab.location.href = new URL(body.authorizeUrl, location.href).href;
        if (agent.addsAtOnce) showAddedNotSignedIn(slug, agent.startedNote);
        else show(slug, agent.startedNote);
        // This step is done: a second click now opens a fresh sign-in.
        busy.delete(slug);
        waitUntilConnected(slug);
      } else {
        tab.location.href = link.href;
        showConnections(slug);
        const how = (await copied) ? 'the address is copied' : 'copy the address shown above';
        show(slug, `${body.message ?? `${agent.name} could not add it.`} ${agent.name}'s page is open and ${how}: add it there by hand.`);
      }
    } finally {
      busy.delete(slug);
    }
  });

  // The person signs in to the agent on another tab: ask again when they come back.
  if (agent.connectPage) document.addEventListener('visibilitychange', () => { if (!document.hidden && needsAccount) load(); });
  load();
}

agentAdd({
  key: 'chatgpt',
  name: 'ChatGPT',
  addsAtOnce: true,
  addedNote: 'Added, not signed in yet',
  startedNote: 'Added. Sign in on the new tab; this row says Connected when ChatGPT has it.',
});

agentAdd({
  key: 'gemini',
  name: 'Gemini',
  // Gemini saves the app only after the sign-in, and its own list says what it has.
  addsAtOnce: false,
  listDecides: true,
  addedNote: 'In Gemini, but its sign-in here has ended. Add it again.',
  startedNote: 'Go on in the new tab: read Google\'s notice, then sign in. This row says Connected when Gemini has it.',
  connectPage: '/agents/gemini',
  connectNote: 'Sign in to Google on the new tab first. Then come back here and click again.',
});
