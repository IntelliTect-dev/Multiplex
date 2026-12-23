// Keeps each service row in step with the person's connections (#506). Multiplex issues every agent's sign-in, so it
// knows by itself when one finishes: after a click on an agent's button, and whenever the person comes back to this
// tab, the page asks Multiplex, and the row's text and buttons change without a reload. No agent is asked.

const connections = (() => {
  const followEvery = 3000;
  const followFor = 10 * 60 * 1000;
  const following = new Set();
  const signedIn = document.getElementById('chatgpt-agent')?.dataset.signedIn === 'true';

  const rowOf = (slug) => document.querySelector(`[data-service="${CSS.escape(slug)}"]`);
  const listOf = (slug) => rowOf(slug)?.querySelector('[data-connections]');
  const isNamed = (name) => (agent) => agent.name.toLowerCase() === name.toLowerCase();

  function agentsOn(slug) {
    try { return JSON.parse(listOf(slug)?.dataset.connections || '[]'); } catch { return []; }
  }

  // The same text the server writes (AgentStatus.Summary).
  function summary(agents) {
    const labels = (connected) => agents.filter((a) => a.connected === connected).map((a) => a.label).join(', ');
    const parts = [];
    if (labels(true)) parts.push(`Connected: ${labels(true)}`);
    if (labels(false)) parts.push(`Sign in again: ${labels(false)}`);
    return parts.join('. ') || 'Not added';
  }

  function showButton(button, agent) {
    const name = button.dataset.agent;
    const state = !agent ? 'add' : agent.connected ? 'connected' : 'ended';
    if (button.dataset.state === state) return;
    button.dataset.state = state;
    const again = button.closest('[data-service]').querySelector(`[data-add-again="${CSS.escape(name)}"]`);
    if (again) again.hidden = state === 'add';
    button.textContent = { add: `Add to ${name}`, connected: `Manage in ${name}`, ended: `Reconnect in ${name}` }[state];
    button.href = state === 'add' ? button.dataset.addPage : button.dataset.ownPage;
  }

  function show(slug, agents) {
    const list = listOf(slug);
    if (!list) return;
    const json = JSON.stringify(agents);
    if (list.dataset.connections !== json) {
      list.dataset.connections = json;
      const text = summary(agents);
      if (list.textContent !== text) list.textContent = text;
    }
    if (agents.length > 0) list.hidden = false;
    for (const button of rowOf(slug).querySelectorAll('[data-agent]')) {
      showButton(button, agents.find(isNamed(button.dataset.agent)));
    }
  }

  // ChatGPT itself says it is connected. It joins the row unless Multiplex already lists it, and stays there until
  // Multiplex has its own record of it.
  function addReported(slug, name) {
    let agents = agentsOn(slug);
    if (!isConnected(slug, name)) {
      agents = agents.filter((a) => !isNamed(name)(a));
      agents.push({ name, connected: true, label: name, reported: true });
      agents.sort((a, b) => a.name.localeCompare(b.name, undefined, { sensitivity: 'base' }));
    }
    show(slug, agents);
  }

  // One ask at a time, shared by all who want it, so an older answer never replaces a newer one.
  let asking = null;
  function refresh() {
    asking ??= ask().finally(() => { asking = null; });
    return asking;
  }

  async function ask() {
    if (!signedIn) return;
    let services;
    try {
      const response = await fetch('/agents/connections', { credentials: 'same-origin' });
      if (!response.ok) return;
      services = await response.json();
    } catch {
      return; // Tried again on the next turn, or when the person comes back.
    }
    for (const row of document.querySelectorAll('[data-service]')) {
      const slug = row.dataset.service;
      const agents = services[slug] ?? [];
      for (const kept of agentsOn(slug).filter((a) => a.reported && !agents.some(isNamed(a.name)))) {
        agents.push(kept);
        agents.sort((a, b) => a.name.localeCompare(b.name, undefined, { sensitivity: 'base' }));
      }
      show(slug, agents);
    }
  }

  const isConnected = (slug, name) => agentsOn(slug).some((a) => isNamed(name)(a) && a.connected);

  // Follows one sign-in until Multiplex has it. Only Claude's note is written here; chatgpt-add.js writes ChatGPT's.
  async function follow(slug, name, adding) {
    const key = `${slug} ${name}`;
    if (!signedIn || following.has(key)) return;
    following.add(key);
    const note = name === 'Claude' ? rowOf(slug).querySelector('[data-claude-status]') : null;
    // A connected row that adds again is already where it should be, so there is nothing to follow.
    if (note && !isConnected(slug, name)) {
      note.textContent = !adding
        ? 'In Claude, open this connector and connect it again. This row updates by itself.'
        : 'In Claude, click Continue, then sign in. This row updates by itself.';
    }
    const deadline = Date.now() + followFor;
    while (Date.now() < deadline && !isConnected(slug, name)) {
      await new Promise((resolve) => setTimeout(resolve, followEvery));
      await refresh();
    }
    if (note) note.textContent = isConnected(slug, name) ? '' : 'Not connected yet. Finish the sign-in in Claude, then come back to this page.';
    following.delete(key);
  }

  document.addEventListener('click', (event) => {
    const button = event.target instanceof Element ? event.target.closest('[data-agent]') : null;
    if (button && button.dataset.state !== 'connected') {
      follow(button.closest('[data-service]').dataset.service, button.dataset.agent, button.dataset.state === 'add');
    }
    const again = event.target instanceof Element ? event.target.closest('[data-add-again]') : null;
    if (again) follow(again.closest('[data-service]').dataset.service, again.dataset.addAgain, true);
  });
  document.addEventListener('visibilitychange', () => {
    if (!document.hidden) refresh().then(() => {
      for (const note of document.querySelectorAll('[data-claude-status]')) {
        if (note.textContent && isConnected(note.dataset.claudeStatus, 'Claude')) note.textContent = '';
      }
    });
  });

  return { agentsOn, addReported, isConnected };
})();
