// Add to ChatGPT, done for the person (#316). When they have connected their ChatGPT account to Multiplex, a click
// asks Multiplex to create the "<Service> (Multiplex)" connector with its icon, then opens the connector's sign-in in
// a new tab and shows "Connected" on the row once ChatGPT reports it. On any failure the tab opens ChatGPT's own page
// instead, with the address already copied, as before, and the row says why. Without a connected account the link
// works exactly as it always did, because this script then leaves the click alone.

const form = document.getElementById('chatgpt-agent');
const base = '/agents/chatgpt/connectors';
const busy = new Set();
const polling = new Set();
let ready = false;

// How often, and for how long, the row asks whether the sign-in finished. Each ask is two calls to ChatGPT.
const pollEvery = 5000;
const pollFor = 5 * 60 * 1000;

function statusOf(slug) {
  return document.querySelector(`[data-chatgpt-status="${CSS.escape(slug)}"]`);
}

function show(slug, text) {
  const status = statusOf(slug);
  if (status) status.textContent = text;
}

function connectionsOf(slug) {
  return document.querySelector(`[data-service="${CSS.escape(slug)}"] [data-connections]`);
}

// While ChatGPT has the app but its sign-in is not finished, the row shows only ChatGPT's note, not "Not added" beside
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

// The row's list of connected agents (#398), from Multiplex's own sign-ins. ChatGPT reporting a connection joins that
// list instead of saying Connected a second time, and a row ChatGPT is connected to never says "Not added". Where the
// page shows no list (nobody signed in), the ChatGPT status says Connected as before.
function markConnected(slug) {
  const list = connectionsOf(slug);
  if (!list) {
    show(slug, 'Connected');
    return;
  }
  list.hidden = false;
  connections.addReported(slug, 'ChatGPT');
  show(slug, '');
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

// Which services are already connected; also whether this person can use the automatic add at all.
async function load() {
  if (!form || form.dataset.signedIn !== 'true') return;
  try {
    const response = await fetch(base, { credentials: 'same-origin' });
    if (!response.ok) return;
    const body = await response.json();
    ready = true;
    for (const service of body.services ?? []) {
      if (service.connected) markConnected(service.slug);
      else if (service.added) showAddedNotSignedIn(service.slug, 'Added, not signed in yet');
    }
  } catch {
    // Not ready: the link keeps its old behaviour.
  } finally {
    document.body.dataset.chatgptReady = String(ready);
  }
}

// Asks until ChatGPT reports the connector connected. Stops at the first refusal: a bot check is never retried.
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
  const before = connections.isConnected(slug, 'ChatGPT');
  while (Date.now() < deadline) {
    await new Promise((resolve) => setTimeout(resolve, pollEvery));
    // Multiplex saw the sign-in finish first (connections.js), so ChatGPT need not be asked.
    if (!before && connections.isConnected(slug, 'ChatGPT')) {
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
      show(slug, `${body.message} Reload this page after you finish the sign-in.`);
      return;
    }
  }
  showConnections(slug);
  show(slug, 'Not connected yet. Finish the sign-in, then reload this page.');
}

document.addEventListener('click', async (event) => {
  const link = event.target instanceof Element ? event.target.closest('a[data-chatgpt-slug]') : null;
  // A connected service's button opens ChatGPT's page to manage it (#506); there is nothing to add.
  if (!link || !ready || link.dataset.state === 'connected') return;
  const slug = link.dataset.chatgptSlug;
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
  try { tab.document.title = 'Adding to ChatGPT...'; tab.document.body.textContent = 'Adding to ChatGPT...'; } catch { /* not ours to write */ }
  const copied = copyNow(link.dataset.copy);
  busy.add(slug);
  show(slug, 'Adding to ChatGPT...');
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
      tab.location.href = body.authorizeUrl;
      showAddedNotSignedIn(slug, 'Added. Sign in on the new tab; this row says Connected when ChatGPT has it.');
      // The add is done: a second click now reuses this connector and opens a fresh sign-in.
      busy.delete(slug);
      waitUntilConnected(slug);
    } else {
      tab.location.href = link.href;
      showConnections(slug);
      const how = (await copied) ? 'the address is copied' : 'copy the address shown above';
      show(slug, `${body.message ?? 'ChatGPT could not add it.'} ChatGPT's page is open and ${how}: add it there by hand.`);
    }
  } finally {
    busy.delete(slug);
  }
});

load();
