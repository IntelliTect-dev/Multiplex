// Add to ChatGPT, done for the person (#316). When they have connected their ChatGPT account to Multiplex, a click
// asks Multiplex to create the "<Service> (Multiplex)" connector with its icon, then opens the connector's sign-in in
// a new tab and shows "Connected" on the row once ChatGPT reports it. On any failure the tab opens ChatGPT's own page
// instead and the address is copied, as before, with the reason on the row. Without a connected account the link
// works exactly as it always did, because this script then leaves the click alone.

const form = document.getElementById('chatgpt-agent');
const base = '/agents/chatgpt/connectors';
let ready = false;

function statusOf(slug) {
  return document.querySelector(`[data-chatgpt-status="${CSS.escape(slug)}"]`);
}

function show(slug, text) {
  const status = statusOf(slug);
  if (status) status.textContent = text;
}

function token() {
  const input = form?.querySelector('input[name="__RequestVerificationToken"]');
  return input ? input.value : '';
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
      if (service.connected) show(service.slug, 'Connected');
      else if (service.added) show(service.slug, 'Added, not signed in yet');
    }
  } catch {
    // Not ready: the link keeps its old behaviour.
  }
}

async function waitUntilConnected(slug) {
  const deadline = Date.now() + 10 * 60 * 1000;
  while (Date.now() < deadline) {
    await new Promise((resolve) => setTimeout(resolve, 3000));
    try {
      const response = await fetch(`${base}/${encodeURIComponent(slug)}`, { credentials: 'same-origin' });
      if (!response.ok) continue;
      if ((await response.json()).connected) {
        show(slug, 'Connected');
        return;
      }
    } catch {
      // Try again on the next tick.
    }
  }
  show(slug, 'Not connected yet. Finish the sign-in, then reload this page.');
}

async function fallBack(link, tab, slug, message) {
  if (tab) tab.location.href = link.href;
  else window.open(link.href, '_blank', 'noopener');
  try { await navigator.clipboard.writeText(link.dataset.copy); } catch { /* the address is shown on the row */ }
  show(slug, `${message} ChatGPT's page is open and the address is copied: add it there by hand.`);
}

document.addEventListener('click', async (event) => {
  const link = event.target instanceof Element ? event.target.closest('a[data-chatgpt-slug]') : null;
  if (!link || !ready) return;
  event.preventDefault();
  const slug = link.dataset.chatgptSlug;
  // Opened now, inside the click, so the browser does not block it; it is sent where it must go below.
  const tab = window.open('about:blank', '_blank');
  if (tab) tab.opener = null;
  show(slug, 'Adding to ChatGPT...');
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
    tab?.close();
    show(slug, 'Connected');
  } else if (body.authorizeUrl) {
    if (tab) tab.location.href = body.authorizeUrl;
    else window.open(body.authorizeUrl, '_blank', 'noopener');
    show(slug, 'Added. Sign in on the new tab; this row says Connected when ChatGPT has it.');
    waitUntilConnected(slug);
  } else {
    await fallBack(link, tab, slug, body.message ?? 'ChatGPT could not add it.');
  }
});

load();
