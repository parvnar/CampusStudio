const $ = id => document.getElementById(id);
let keyCount = 0, recent = [], clearCount = 0, setupStage = 0, firstKeys = [], enteredKeys = [];
let opened = false, selectedId = null, snapshot = null, modalKind = null;
let sessionMode = null;
let lastActivity = 0, lastActivitySent = 0, busy = false;

async function api(path, body, method = 'POST') {
  const options = { method, credentials: 'same-origin' };
  if (body !== undefined) {
    options.headers = { 'Content-Type': 'application/json' };
    options.body = JSON.stringify(body);
  }
  const response = await fetch('/api/' + path, options);
  if (!response.ok) throw new Error((await response.text()).slice(0, 160) || `Request failed (${response.status})`);
  const type = response.headers.get('content-type') || '';
  return type.includes('json') ? response.json() : null;
}

function toast(message) {
  $('toast').textContent = message;
  $('toast').style.display = 'block';
  setTimeout(() => $('toast').style.display = 'none', 3500);
}

async function showPreview() {
  $('chat').hidden = true;
  $('preview').hidden = false;
  $('setup').hidden = true;
  opened = false;
  selectedId = null;
  $('chat').classList.remove('thread-open');
  try {
    const rows = await api('preview', undefined, 'GET');
    previewRows = rows;
    renderPreview(rows);
    keyCount = (await api('key', undefined, 'GET')).count;
    const session = await api('session', undefined, 'GET');
    sessionMode = session.mode;
    if (session.unlocked) await openChat();
  } catch { renderPreview([]); }
}

function renderPreview(rows) {
  const tbody = $('objects');
  tbody.replaceChildren();
  const filter = $('filter').value.toLowerCase();
  const visible = rows.filter(row => row.name.toLowerCase().includes(filter));
  if (!visible.length) {
    const tr = document.createElement('tr');
    const td = document.createElement('td');
    td.colSpan = 3;
    td.textContent = 'No matching objects';
    tr.append(td); tbody.append(tr); return;
  }
  for (const row of visible) {
    const tr = document.createElement('tr');
    for (const value of [row.name, row.type, row.size]) {
      const td = document.createElement('td');
      td.textContent = value;
      tr.append(td);
    }
    tbody.append(tr);
  }
}

let previewRows = [];
$('filter').addEventListener('input', async () => {
  if (!previewRows.length) {
    try { previewRows = await api('preview', undefined, 'GET'); } catch { return; }
  }
  renderPreview(previewRows);
});

function normalizeKey(event) {
  if (event.ctrlKey || event.altKey || event.metaKey || event.key.length !== 1) return null;
  return event.key.toUpperCase();
}

window.addEventListener('keydown', async event => {
  if (opened && event.altKey && event.key.toLowerCase() === 'z') {
    event.preventDefault();
    await lockChat();
    return;
  }
  if (opened) { noteActivity(); return; }
  const key = normalizeKey(event);
  if (!key) return;
  if (setupStage) {
    event.preventDefault();
    if (enteredKeys.length < 12) enteredKeys.push(key);
    $('setup-progress').textContent = `${enteredKeys.length} / 12`;
    return;
  }
  if (keyCount === 0) {
    clearCount = key === 'C' ? clearCount + 1 : 0;
    if (clearCount === 5) {
      clearCount = 0;
      $('filter').value = '';
      renderPreview(previewRows);
      setupStage = 1;
      firstKeys = [];
      enteredKeys = [];
      $('setup-text').textContent = 'Press 5 to 12 keys, then Save.';
      $('setup-progress').textContent = '0 / 12';
      $('setup').hidden = false;
      event.preventDefault();
    }
    return;
  }
  recent.push(key);
  if (recent.length > keyCount) recent.shift();
  if (recent.length !== keyCount || busy) return;
  busy = true;
  try {
    await api('key/verify', { keys: recent });
    recent = [];
    await openChat();
  } catch { /* An incorrect sequence leaves the ordinary preview visible. */ }
  finally { busy = false; }
});

$('setup-save').onclick = async () => {
  if (enteredKeys.length < 5) { $('setup-text').textContent = 'Choose at least 5 keys.'; return; }
  if (setupStage === 1) {
    firstKeys = [...enteredKeys];
    enteredKeys = [];
    setupStage = 2;
    $('setup-text').textContent = 'Repeat the same keys, then Save.';
    $('setup-progress').textContent = '0 / 12';
    return;
  }
  try {
    await api('key/setup', { first: firstKeys, repeat: enteredKeys });
    setupStage = 0;
    keyCount = firstKeys.length;
    firstKeys = [];
    enteredKeys = [];
    $('setup').hidden = true;
    await openChat();
  } catch { $('setup-text').textContent = 'Keys did not match. Press Cancel and try again.'; }
};
$('setup-cancel').onclick = () => { setupStage = 0; enteredKeys = []; firstKeys = []; $('setup').hidden = true; };

async function openChat() {
  opened = true;
  lastActivity = Date.now();
  lastActivitySent = lastActivity;
  $('preview').hidden = true;
  $('chat').hidden = false;
  await refresh();
}

async function lockChat() {
  if (!opened) return;
  $('action-layer').hidden = true;
  $('modal').hidden = true;
  try { await api('lock'); } catch { /* Local session may already be expired. */ }
  snapshot = null;
  if (sessionMode === 'desktop') {
    window.location.assign('/native-close');
    return;
  }
  await showPreview();
}

function noteActivity() {
  if (!opened) return;
  const now = Date.now();
  lastActivity = now;
  if (now - lastActivitySent > 3000) {
    lastActivitySent = now;
    api('activity').catch(() => lockChat());
  }
}
window.addEventListener('pointermove', noteActivity);
window.addEventListener('pointerdown', noteActivity);
window.addEventListener('wheel', noteActivity, { passive: true });
$('hide').onclick = lockChat;
setInterval(() => { if (opened && Date.now() - lastActivity >= 30000) lockChat(); }, 1000);
setInterval(() => { if (opened) refresh().catch(() => lockChat()); }, 3000);

function privateId(a, b) { return 'private:' + [a, b].sort().join(':'); }
function lastMessage(id) {
  return snapshot.messages.filter(m => m.chatId === id).sort((a,b) => b.sentAt.localeCompare(a.sentAt))[0];
}
function conversations() {
  if (!snapshot) return [];
  const peers = snapshot.peers.map(p => ({ id: privateId(snapshot.fingerprint, p.fingerprint),
    name: p.name, icon: p.name.trim().slice(0, 1).toUpperCase(), kind: 'person', peer: p }));
  const groups = snapshot.groups.map(g => ({ id: g.id, name: g.name, icon: '👥', kind: 'group' }));
  const broadcasts = snapshot.broadcasts.map(b => ({ id: b.id, name: b.name, icon: '📣', kind: 'broadcast' }));
  return [...peers, ...groups, ...broadcasts].sort((a,b) =>
    (lastMessage(b.id)?.sentAt || '').localeCompare(lastMessage(a.id)?.sentAt || ''));
}

async function refresh() {
  if (!opened) return;
  snapshot = await api('state', undefined, 'GET');
  renderConversations();
  renderThread();
  renderOffers();
  if (selectedId) api('seen', { chatId: selectedId }).catch(() => {});
}

function renderConversations() {
  const box = $('conversations');
  box.replaceChildren();
  for (const item of conversations()) {
    const button = document.createElement('button');
    button.className = 'conversation' + (item.id === selectedId ? ' selected' : '');
    const avatar = document.createElement('span'); avatar.className = 'avatar'; avatar.textContent = item.icon;
    const text = document.createElement('span'); text.className = 'text';
    const name = document.createElement('span'); name.className = 'name'; name.textContent = item.name;
    const snippet = document.createElement('span'); snippet.className = 'snippet';
    snippet.textContent = lastMessage(item.id)?.text || (item.kind === 'broadcast' ? 'Broadcast list' : 'Start a conversation');
    text.append(name, snippet); button.append(avatar, text);
    button.onclick = () => { selectedId = item.id; $('chat').classList.add('thread-open'); renderConversations(); renderThread(); noteActivity(); };
    box.append(button);
  }
}

function renderThread() {
  const item = conversations().find(c => c.id === selectedId);
  $('thread-title').textContent = item ? `${item.icon} ${item.name}` : 'Select a conversation';
  $('compose').hidden = !item;
  $('thread-menu').hidden = !item;
  const box = $('messages');
  const wasBottom = box.scrollHeight - box.scrollTop - box.clientHeight < 80;
  box.replaceChildren();
  if (!item) return;
  for (const msg of snapshot.messages.filter(m => m.chatId === selectedId).sort((a,b) => a.sentAt.localeCompare(b.sentAt))) {
    const bubble = document.createElement('div');
    bubble.className = 'bubble' + (msg.senderFingerprint === snapshot.fingerprint ? ' mine' : '');
    const content = document.createElement('span'); content.textContent = msg.text;
    bubble.append(content);
    if (msg.kind === 'file' && msg.localPath && msg.senderFingerprint !== snapshot.fingerprint) {
      const link = document.createElement('a'); link.href = '/api/download/' + msg.id;
      link.textContent = 'Open received file'; bubble.append(link);
    }
    const time = document.createElement('small');
    time.textContent = new Date(msg.sentAt).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
    bubble.append(time); box.append(bubble);
  }
  if (wasBottom) box.scrollTop = box.scrollHeight;
}

function renderOffers() {
  const box = $('offers'); box.replaceChildren();
  for (const offer of snapshot.offers) {
    const row = document.createElement('div'); row.className = 'offer';
    const text = document.createElement('span'); text.textContent = `${offer.name} offers ${offer.fileName} `;
    const accept = document.createElement('button'); accept.textContent = 'Accept';
    const decline = document.createElement('button'); decline.textContent = 'Decline';
    accept.onclick = () => resolveOffer('accept', offer);
    decline.onclick = () => resolveOffer('decline', offer);
    row.append(text, accept, decline); box.append(row);
  }
}
async function resolveOffer(action, offer) {
  try { await api('offer/' + action, { fingerprint: offer.fingerprint, fileId: offer.fileId }); await refresh(); }
  catch (error) { toast(error.message); }
}

$('back').onclick = () => { selectedId = null; $('chat').classList.remove('thread-open'); renderConversations(); renderThread(); };
$('compose').onsubmit = async event => {
  event.preventDefault();
  if (!selectedId || !$('message').value.trim()) return;
  try { await api('text', { chatId: selectedId, text: $('message').value }); $('message').value = ''; await refresh(); }
  catch (error) { toast(error.message); }
};
$('file').onchange = async () => {
  if (!selectedId || !$('file').files.length) return;
  const form = new FormData(); form.append('chatId', selectedId); form.append('file', $('file').files[0]);
  try {
    const response = await fetch('/api/file', { method: 'POST', body: form, credentials: 'same-origin' });
    if (!response.ok) throw new Error('File could not be sent');
    $('file').value = ''; await refresh();
  } catch (error) { toast(error.message); }
};

function actionCard(title) {
  const card = $('action-card');
  card.replaceChildren();
  const heading = document.createElement('h3'); heading.textContent = title;
  card.append(heading);
  $('action-layer').hidden = false;
  return card;
}
function closeAction() { $('action-layer').hidden = true; }
function actionButton(card, title, handler) {
  const button = document.createElement('button');
  button.type = 'button'; button.className = 'action-option'; button.textContent = title;
  button.onclick = handler; card.append(button);
}
function cancelButton(card) { actionButton(card, 'Cancel', closeAction); }
function showActions(title, choices) {
  const card = actionCard(title);
  for (const [label, handler] of choices) actionButton(card, label, () => { closeAction(); handler(); });
  cancelButton(card);
}
function showForm(title, fields, submit) {
  const card = actionCard(title);
  const form = document.createElement('form');
  const inputs = {};
  for (const field of fields) {
    const label = document.createElement('label'); label.textContent = field.label;
    const input = document.createElement(field.multiline ? 'textarea' : 'input');
    if (!field.multiline) input.type = 'text';
    input.required = true; input.maxLength = field.maxLength || 500;
    input.value = field.value || '';
    label.append(input); form.append(label); inputs[field.key] = input;
  }
  const error = document.createElement('p'); error.className = 'hint'; form.append(error);
  const actions = document.createElement('div'); actions.className = 'modal-actions';
  const cancel = document.createElement('button'); cancel.type = 'button'; cancel.textContent = 'Cancel'; cancel.onclick = closeAction;
  const save = document.createElement('button'); save.type = 'submit'; save.textContent = 'Save';
  actions.append(cancel, save); form.append(actions); card.append(form);
  form.onsubmit = async event => {
    event.preventDefault(); save.disabled = true; error.textContent = '';
    try {
      await submit(Object.fromEntries(Object.entries(inputs).map(([key, input]) => [key, input.value.trim()])));
      closeAction(); await refresh();
    } catch (failure) { error.textContent = failure.message; }
    finally { save.disabled = false; }
  };
  Object.values(inputs)[0]?.focus();
}
function confirmAction(title, message, run) {
  const card = actionCard(title);
  const description = document.createElement('p'); description.textContent = message; card.append(description);
  actionButton(card, 'Confirm', async () => {
    try { await run(); closeAction(); await refresh(); }
    catch (error) { description.textContent = error.message; }
  });
  cancelButton(card);
}
function showInvite() {
  const card = actionCard('My invite');
  const hint = document.createElement('p'); hint.className = 'hint';
  hint.textContent = 'Give this entire code to your friend. Ask for their code too.';
  const code = document.createElement('textarea'); code.readOnly = true; code.value = snapshot.invite;
  card.append(hint, code);
  actionButton(card, 'Select code', () => { code.focus(); code.select(); });
  cancelButton(card);
}
$('more').onclick = () => showActions('Options', [
  ['My invite', showInvite],
  ['Add friend', () => showForm('Add friend', [
    { key: 'name', label: 'Friend name', maxLength: 80 },
    { key: 'invite', label: 'Friend invite (HOST|FINGERPRINT)', multiline: true, maxLength: 500 }
  ], values => api('peer', values))],
  ['New group', () => openTargets('group')],
  ['New broadcast', () => openTargets('broadcast')]
]);

function openTargets(kind) {
  modalKind = kind;
  $('modal-title').textContent = kind === 'group' ? 'New group' : 'New broadcast';
  $('modal-name').value = '';
  const box = $('target-list'); box.replaceChildren();
  const targets = kind === 'group'
    ? snapshot.peers.map(p => ({ id: p.fingerprint, name: p.name }))
    : [...snapshot.groups.map(g => ({ id: g.id, name: '👥 ' + g.name })),
       ...snapshot.peers.map(p => ({ id: privateId(snapshot.fingerprint, p.fingerprint), name: p.name }))];
  for (const target of targets) {
    const label = document.createElement('label');
    const check = document.createElement('input'); check.type = 'checkbox'; check.value = target.id;
    label.append(check, ' ' + target.name); box.append(label);
  }
  $('modal').hidden = false;
}
$('modal-cancel').onclick = () => $('modal').hidden = true;
$('modal-form').onsubmit = async event => {
  event.preventDefault();
  const targets = [...$('target-list').querySelectorAll('input:checked')].map(input => input.value);
  if (!targets.length) { toast('Select at least one destination'); return; }
  try {
    const result = await api(modalKind, { name: $('modal-name').value, targets });
    $('modal').hidden = true; selectedId = result.id; $('chat').classList.add('thread-open'); await refresh();
  } catch (error) { toast(error.message); }
};

$('thread-menu').onclick = async () => {
  const item = conversations().find(c => c.id === selectedId);
  if (!item) return;
  const choices = [];
  if (item.kind === 'person') {
    choices.push(['Connect', async () => { try { await api('peer/connect', { fingerprint: item.peer.fingerprint }); await refresh(); } catch (error) { toast(error.message); } }]);
    choices.push(['Rename', () => showForm('Rename friend', [{ key: 'name', label: 'Name', value: item.name, maxLength: 80 }],
      values => api('peer/rename', { fingerprint: item.peer.fingerprint, name: values.name }))]);
    choices.push(['Delete chat', () => confirmAction('Delete chat', 'Delete local messages in this chat?',
      () => api('chat/delete', { chatId: item.id }))]);
    choices.push(['Remove friend', () => confirmAction('Remove friend', 'Remove this friend on this laptop?',
      () => api('peer/remove', { fingerprint: item.peer.fingerprint }))]);
  } else if (item.kind === 'group') {
    choices.push(['Delete chat', () => confirmAction('Delete chat', 'Delete local messages in this chat?',
      () => api('chat/delete', { chatId: item.id }))]);
    choices.push(['Delete group', () => confirmAction('Delete group', 'Delete this group on this laptop? Friends keep their copies.',
      () => api('group/delete', { chatId: item.id }))]);
  } else {
    choices.push(['Delete broadcast', () => confirmAction('Delete broadcast', 'Delete this broadcast list?',
      () => api('broadcast/delete', { chatId: item.id }))]);
  }
  showActions(item.name, choices);
};

showPreview();
