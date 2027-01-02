// Runs inside WhatsApp Web's own signed-in page and answers one question at a time with plain JSON. It reads the message
// store and the search index that the page already keeps, so it opens no chat and marks nothing read.
// Called by WhatsAppPage.cs as (operation, arguments). Answers { ok } or { error, message }.
async (operation, a) => {
  class Refusal extends Error { constructor(code, message) { super(message); this.code = code; } }
  const load = name => {
    let m = null;
    try { m = window.require(name); } catch { }
    if (!m) throw new Refusal('layout', 'the page module ' + name);
    return m;
  };
  const text = v => (typeof v === 'string' && v.length ? v : null);
  const wid = w => (w ? String(w._serialized ?? w) : null);
  const collections = () => load('WAWebCollections');

  const contactName = id => {
    const c = id && collections().Contact.get(id);
    return c ? text(c.name) ?? text(c.verifiedName) ?? text(c.pushname) : null;
  };
  const phoneOf = id => {
    if (!id) return null;
    if (id.server === 'c.us') return '+' + id.user;
    if (id.server !== 'lid') return null;
    try { const pn = load('WAWebApiContact').getPhoneNumber(id); return pn ? '+' + pn.user : null; } catch { return null; }
  };
  const mediaTypes = { image: 'photo', video: 'video', ptv: 'video', ptt: 'voice', audio: 'audio', document: 'file', sticker: 'sticker' };

  // How far WhatsApp says a message of the person's own got.
  const statusOf = ack => (typeof ack !== 'number' ? null : ack < 0 ? 'failed' : ack === 0 ? 'pending' : ack === 1 ? 'sent' : ack === 2 ? 'delivered' : 'read');

  const viewMessage = m => {
    const media = mediaTypes[m.type] ?? null;
    const chatId = wid(m.id.remote);
    const sender = m.id.fromMe ? null : m.author ?? m.id.participant ?? m.from;
    const chat = collections().Chat.get(m.id.remote);
    return {
      messageId: wid(m.id),
      chatId,
      chatName: text(chat?.formattedTitle),
      time: m.t,
      fromMe: !!m.id.fromMe,
      senderName: m.id.fromMe ? null : contactName(sender) ?? text(m.notifyName),
      senderPhone: m.id.fromMe ? null : phoneOf(sender),
      kind: media ?? (m.type === 'chat' ? 'text' : m.type === 'revoked' ? 'deleted' : String(m.type)),
      // A photo's body is its thumbnail, so only a caption is text there.
      text: media ? text(m.caption) : ['chat', 'location', 'poll_creation', 'list_response', 'buttons_response'].includes(m.type)
        ? text(m.body) ?? text(m.pollName) ?? text(m.loc) : null,
      fileName: m.type === 'document' ? text(m.filename) : null,
      mimeType: media ? text(m.mimetype) : null,
      sizeBytes: media && m.size ? Number(m.size) : null,
      durationSeconds: m.duration ? Math.round(Number(m.duration)) : null,
      viewOnce: !!m.isViewOnce,
      quotedMessageId: text(m.quotedStanzaID),
      status: m.id.fromMe ? statusOf(m.ack) : null,
    };
  };
  const viewChat = c => ({
    chatId: wid(c.id),
    name: text(c.formattedTitle),
    isGroup: c.id.server === 'g.us',
    phone: phoneOf(c.id),
    unreadCount: Math.max(0, c.unreadCount ?? 0),
    markedUnread: (c.unreadCount ?? 0) < 0,
    lastActivity: c.t || null,
    archived: !!c.archive,
    muted: !!c.mute?.isMuted,
    canSend: !c.isReadOnly && c.canSend !== false,
  });
  // A chat the person locked in WhatsApp stays out of every answer.
  const open = c => !c.isLocked;
  const isPerson = c => c.id.server === 'c.us' || c.id.server === 'lid' || c.id.server === 'g.us';
  const chatOf = id => {
    const c = collections().Chat.get(id);
    if (!c || !open(c) || !isPerson(c)) throw new Refusal('not_found', 'No chat has the id ' + id + '. List the chats to get ids.');
    return c;
  };
  // System notices ("X joined", "messages are encrypted") and calls are not messages.
  const notices = new Set(['e2e_notification', 'notification', 'notification_template', 'gp2', 'call_log', 'protocol', 'message_history_notice',
    'ciphertext', 'album', 'newsletter_notification', 'broadcast_notification', 'debug', 'reaction']);
  const isMessage = m => !notices.has(m.type);
  const messageOf = async id => {
    const msgs = collections().Msg;
    const found = msgs.get(id) ?? (await msgs.getMessagesById([id]))?.messages?.[0];
    const chat = found && collections().Chat.get(found.id.remote);
    // The same answer for a message in a locked chat, which must not show that it exists.
    if (!chat || !open(chat) || !isPerson(chat)) throw new Refusal('not_found', 'No message has that id. Read or search messages to get ids.');
    return found;
  };

  const operations = {
    state() {
      const me = load('WAWebUserPrefsMeUser').getMaybeMePnUser();
      const shown = !!document.querySelector('#pane-side');
      const code = me ? null : document.querySelector('canvas[aria-label]');
      // On a phone-sized page the QR code runs off the right edge, where no camera can read it.
      if (code && code.getBoundingClientRect().right > window.innerWidth) document.documentElement.style.zoom = '0.8';
      const socket = load('WAWebSocketModel').Socket;
      return {
        signedIn: !!me && shown,
        phone: me && shown ? '+' + me.user : null,
        signedOut: !!code,
        ready: !!me && shown && socket.state === 'CONNECTED' && !!socket.hasSynced,
      };
    },
    chats({ query, unreadOnly, archived, offset, limit }) {
      const q = (query ?? '').trim().toLowerCase();
      const digits = q.replace(/[^0-9]/g, '');
      const matches = c => !q || (c.formattedTitle ?? '').toLowerCase().includes(q)
        || (digits.length >= 4 && /^[+0-9 ()-]+$/.test(q) && (phoneOf(c.id) ?? '').includes(digits));
      const all = collections().Chat.getModelsArray().filter(c => open(c) && isPerson(c) && !!c.archive === !!archived && matches(c)
        && (!unreadOnly || (c.unreadCount ?? 0) !== 0)).sort((x, y) => (y.t ?? 0) - (x.t ?? 0));
      return { chats: all.slice(offset, offset + limit).map(viewChat), total: all.length };
    },
    async messages({ chatId, beforeMessageId, limit }) {
      const chat = chatOf(chatId);
      const sorted = () => chat.msgs.getModelsArray().filter(isMessage).sort((x, y) => x.t - y.t);
      const upTo = () => {
        const all = sorted();
        if (!beforeMessageId) return all;
        const at = all.findIndex(m => wid(m.id) === beforeMessageId);
        return at < 0 ? null : all.slice(0, at);
      };
      const { loadEarlierMsgs } = load('WAWebChatLoadMessages');
      // One more than asked for tells whether there are earlier ones.
      for (let i = 0; i < 40 && (upTo()?.length ?? 0) <= limit; i++) {
        const got = await loadEarlierMsgs({ chat });
        if (!got?.length) break;
      }
      const found = upTo();
      if (!found) throw new Refusal('not_found', 'The chat has no message with the id given as beforeMessageId within reach.');
      return { chat: viewChat(chat), messages: found.slice(-limit).map(viewMessage), hasEarlier: found.length > limit };
    },
    async search({ query, chatId, page, limit }) {
      const chat = chatId ? chatOf(chatId) : null;
      const r = await collections().Msg.search(query, page, limit, chat?.id);
      if (!r || r.canceled) throw new Refusal('busy', 'WhatsApp stopped this search for a newer one. Try again.');
      const messages = r.messages.filter(m => isMessage(m) && (c => c && open(c) && isPerson(c))(collections().Chat.get(m.id.remote)));
      return { messages: messages.map(viewMessage), hasMore: !r.eof };
    },
    async media({ messageId, maxBytes }) {
      const m = await messageOf(messageId);
      if (!mediaTypes[m.type]) throw new Refusal('input', 'That message has no photo, video, voice message or file.');
      if (m.isViewOnce) throw new Refusal('input', 'A view-once message can only be opened on the phone.');
      if (Number(m.size) > maxBytes) throw new Refusal('too_large', 'The file is ' + m.size + ' bytes; at most ' + maxBytes + ' can be read.');
      if (!m.directPath || !m.mediaKey) throw new Refusal('gone', 'WhatsApp no longer has this file. Open it on the phone.');
      const quiet = { addAnnotations() { return this; }, addPoint() { return this; } };
      let data;
      try {
        data = await load('WAWebDownloadManager').downloadManager.downloadAndMaybeDecrypt({
          directPath: m.directPath, encFilehash: m.encFilehash, filehash: m.filehash, mediaKey: m.mediaKey,
          mediaKeyTimestamp: m.mediaKeyTimestamp, type: m.type, mimetype: m.mimetype, signal: new AbortController().signal, downloadQpl: quiet,
        });
      } catch (e) {
        if (/\b(403|404|410)\b/.test(String(e?.message))) throw new Refusal('gone', 'WhatsApp no longer has this file. Open it on the phone.');
        throw e;
      }
      const bytes = new Uint8Array(data instanceof Blob ? await data.arrayBuffer() : data);
      if (bytes.length > maxBytes) throw new Refusal('too_large', 'The file is larger than ' + maxBytes + ' bytes.');
      let binary = '';
      for (let i = 0; i < bytes.length; i += 0x8000) binary += String.fromCharCode.apply(null, bytes.subarray(i, i + 0x8000));
      return { message: viewMessage(m), base64: btoa(binary) };
    },
    chat({ chatId }) { return viewChat(chatOf(chatId)); },
    async send({ chatId, message }) {
      const chat = chatOf(chatId);
      if (!viewChat(chat).canSend) throw new Refusal('input', 'You cannot send messages in this chat. Nothing was sent.');
      const { sendTextMsgToChat } = load('WAWebSendTextMsgChatAction');
      const before = new Set(chat.msgs.getModelsArray().map(m => wid(m.id)));
      const mine = () => chat.msgs.getModelsArray().filter(m => m.id.fromMe && m.type === 'chat' && m.body === message && !before.has(wid(m.id))).at(-1);
      // From here on the message may be out, whatever fails.
      const unchecked = new Refusal('unchecked', 'WhatsApp did not confirm the message.');
      let failed = false;
      try {
        Promise.resolve(sendTextMsgToChat(chat, message, {})).catch(() => { failed = true; });
        for (let i = 0; i < 120; i++) {
          // ack 1: WhatsApp's server has it. Below 0: it failed.
          if (mine()?.ack >= 1) return viewMessage(mine());
          if (mine()?.ack < 0 || (failed && !mine())) break;
          await new Promise(r => setTimeout(r, 250));
        }
      } catch { }
      throw unchecked;
    },
  };

  try {
    if (!Object.hasOwn(operations, operation)) throw new Refusal('input', 'Unknown operation.');
    return { ok: await operations[operation](a ?? {}) };
  } catch (e) {
    return e instanceof Refusal ? { error: e.code, message: e.message } : { error: 'failed', message: String(e?.name ?? 'Error') };
  }
}
