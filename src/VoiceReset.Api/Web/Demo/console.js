'use strict';

// The demo console. It plays the voice agent's side of a call over the /dev routes: each button
// proposes one tool call, and the page shows what the backend answered. Server data reaches the
// page through textContent only.

const STORE_KEY = 'voicereset.demo.v1';
const POLL_MS = 1500;
const AUTO_CHECK_MS = 3000;

const STEPS = [
  ['CollectingIdentifier', 'Waiting for the account identifier'],
  ['CodeSent', 'Verification code sent'],
  ['Verified', 'Caller verified'],
  ['LinkSent', 'Reset link sent'],
  ['ResetConfirmed', 'Reset confirmed by receipt'],
];

const TONES = {
  ok: ['code_sent', 'verified', 'link_sent', 'reset_confirmed', 'ending'],
  wait: ['need_identifier', 'need_full_code', 'reset_pending', 'confirmation_pending'],
  refuse: ['not_available', 'wrong_code', 'code_expired', 'policy_rejected', 'unknown_tool', 'cancel_unconfirmed',
    'service_unavailable', 'status_unknown'],
};

const view = {
  call: null,       // { sessionId, startedAt }
  log: [],          // transcript entries
  reached: 0,       // furthest step this call got to
  session: null,
  inbox: [],
  tickets: [],
  accounts: [],
  lastAuto: null,
};

const $ = (id) => document.getElementById(id);

function el(tag, className, text) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text !== undefined && text !== null) node.textContent = text;
  return node;
}

async function api(method, path, body) {
  const response = await fetch(path, {
    method,
    cache: 'no-store',
    headers: body ? { 'Content-Type': 'application/json' } : undefined,
    body: body ? JSON.stringify(body) : undefined,
  });
  if (response.status === 204) return null;
  if (!response.ok) {
    const error = new Error(`${method} ${path} answered HTTP ${response.status}`);
    error.status = response.status;
    throw error;
  }
  return response.json();
}

function save() {
  sessionStorage.setItem(STORE_KEY, JSON.stringify({ call: view.call, log: view.log, reached: view.reached }));
}

function restore() {
  try {
    const saved = JSON.parse(sessionStorage.getItem(STORE_KEY) || 'null');
    if (saved && saved.call) {
      view.call = saved.call;
      view.log = saved.log || [];
      view.reached = saved.reached || 0;
    }
  } catch {
    sessionStorage.removeItem(STORE_KEY);
  }
}

function note(kind, data) {
  view.log.push({ kind, ...data });
  save();
}

function showError(error) {
  const banner = $('error');
  banner.textContent = error
    ? `The service did not answer as expected (${error.message}). Is it still running?`
    : '';
  banner.hidden = !error;
}

// ---- actions -------------------------------------------------------------------------------

async function startCall() {
  // One caller, one call: a call still in progress ends when a new one starts.
  if (view.call && view.session && view.session.callActive) {
    await queue;
    await api('POST', `/dev/calls/${view.call.sessionId}/hangup`);
  }

  const started = await api('POST', '/dev/calls');
  view.call = { sessionId: started.sessionId, startedAt: started.startedAt };
  view.log = [];
  view.reached = 0;
  view.session = null;
  view.inbox = [];
  view.lastAuto = null;
  note('system', { text: 'The service answered the call.' });
  note('agent', { text: started.greeting });
  $('account').value = '';
  $('code').value = '';
  await refresh();
  $('account').focus();
}

// Tool calls run one at a time, in the order they were pressed, as they do on a call.
let queue = Promise.resolve();

function propose(name, args, options) {
  queue = queue.then(() => runTool(name, args, options || {})).then(() => showError(null), showError);
  return queue;
}

async function runTool(name, args, { said, auto }) {
  const call = view.call;
  if (!call) return;

  const result = await api('POST', `/dev/calls/${call.sessionId}/tools/${name}`, args);

  if (auto) {
    // The periodic check speaks up only when there is something new to say.
    const signature = `${result.status}|${result.guidance}`;
    if (result.status === 'reset_pending' || signature === view.lastAuto) return;
    view.lastAuto = signature;
  }

  if (said) note('caller', { text: said });
  note('tool', { name, args: args || null, auto: !!auto });
  note('result', { status: result.status, guidance: result.guidance });

  if (name === 'end_call') {
    await api('POST', `/dev/calls/${call.sessionId}/hangup`);
    note('system', { text: 'The service hung up.' });
  }

  await refresh();
}

async function callerHangsUp() {
  const call = view.call;
  if (!call) return;
  await queue;
  await api('POST', `/dev/calls/${call.sessionId}/hangup`);
  note('system', { text: 'The caller hung up.' });
  await refresh();
}

// ---- polling -------------------------------------------------------------------------------

async function refresh() {
  const [accounts, tickets] = await Promise.all([api('GET', '/dev/accounts'), api('GET', '/dev/tickets')]);
  view.accounts = accounts;
  view.tickets = tickets;

  if (view.call) {
    try {
      view.session = await api('GET', `/dev/calls/${view.call.sessionId}`);
    } catch (error) {
      if (error.status !== 404) throw error;
      // The session store was cleared underneath this page.
      view.call = null;
      view.session = null;
      note('system', { text: 'The service no longer has this session. Start a new call.' });
    }
  }

  const session = view.session;
  if (session) {
    const step = STEPS.findIndex(([state]) => state === session.state);
    if (step > view.reached) {
      view.reached = step;
      save();
    }

    view.inbox = session.accountIdentifier
      ? await api('GET', `/dev/inbox/${encodeURIComponent(session.accountIdentifier)}`)
      : [];
  }

  render();
}

function poll() {
  if (document.hidden) return;
  refresh().then(() => showError(null), showError);
}

function autoCheck() {
  const session = view.session;
  if (document.hidden || !session || !$('auto').checked) return;
  if (session.state === 'LinkSent' && session.callActive) {
    propose('check_reset_status', null, { auto: true });
  }
}

// ---- rendering -----------------------------------------------------------------------------

const rendered = new Map();

// Rebuilds a region only when what it shows has changed, so a click is never lost to a repaint.
function paint(id, data, build) {
  const signature = JSON.stringify(data);
  if (rendered.get(id) === signature) return false;
  rendered.set(id, signature);
  $(id).replaceChildren(...build());
  return true;
}

function words(pascal) {
  const spaced = pascal.replace(/([a-z])([A-Z])/g, '$1 $2').toLowerCase();
  return spaced.charAt(0).toUpperCase() + spaced.slice(1);
}

function tone(status) {
  for (const [name, statuses] of Object.entries(TONES)) {
    if (statuses.includes(status)) return name;
  }
  return 'closed';
}

function isClosed(session) {
  return !!session && !STEPS.slice(0, 4).some(([state]) => state === session.state);
}

function hintFor(session) {
  if (!view.call || !session) return 'Start a call to begin.';
  if (isClosed(session)) {
    const how = session.state === 'ResetConfirmed' ? 'finished' : `closed as "${words(session.state).toLowerCase()}"`;
    return session.callActive
      ? `This recovery is ${how}. Every tool now repeats that outcome; the agent says goodbye and ends the call.`
      : `This recovery is ${how}. Start a new call to go again.`;
  }
  if (!session.callActive) {
    return session.state === 'LinkSent'
      ? 'The call has ended, but a link is out. The backend keeps watching the reset until it completes or the link expires, then records the ticket.'
      : 'The call has ended. Start a new call to go again.';
  }
  switch (session.state) {
    case 'CollectingIdentifier':
      return 'The caller says their account identifier. Try AB1234, CD5678 (locked), or one that does not exist.';
    case 'CodeSent':
      return 'If the account exists, a code is in the inbox. The caller reads it out.';
    case 'Verified':
      return 'The caller is verified. The agent sends the reset link next.';
    default:
      return 'The caller opens the link from the inbox and types a new password there. The agent waits and speaks only from what the reset system reports.';
  }
}

function nextControl(session) {
  if (!session || !session.callActive) return null;
  if (isClosed(session)) return '[data-tool="end_call"]';
  switch (session.state) {
    case 'CollectingIdentifier': return '#account-form button';
    case 'CodeSent': return '#code-form button';
    case 'Verified': return '[data-tool="request_reset_link"]';
    default: return null;
  }
}

function renderControls() {
  const session = view.session;
  const onCall = !!(view.call && session && session.callActive);

  const pill = $('call-pill');
  pill.textContent = onCall ? 'On the call' : (view.call && session ? 'Call ended' : 'No call');
  pill.classList.toggle('live', onCall);

  $('start-call').textContent = view.call ? 'Start a new call' : 'Start a call';
  $('start-call').classList.toggle('primary', !onCall);
  $('hang-up').disabled = !onCall;
  for (const control of document.querySelectorAll('[data-tool], #account, #code, #reason')) {
    control.disabled = !onCall;
  }

  $('hint').textContent = hintFor(session);
  const next = nextControl(session);
  for (const button of document.querySelectorAll('button.next')) button.classList.remove('next');
  if (next) document.querySelector(next).classList.add('next');
}

function renderTranscript() {
  const list = $('transcript');
  const changed = paint('transcript', view.log, () => view.log.map((entry) => {
    const line = el('li', `line ${entry.kind}`);
    switch (entry.kind) {
      case 'agent':
        line.append(el('span', 'who', 'The agent says'), entry.text);
        break;
      case 'caller':
        line.append(el('span', 'who', 'The caller says'), entry.text);
        break;
      case 'tool': {
        const args = entry.args ? ' ' + JSON.stringify(entry.args) : '';
        line.append(el('code', null, `${entry.auto ? 'service checks' : 'agent proposes'}  ${entry.name}${args}`));
        break;
      }
      case 'result':
        line.append(el('span', 'who', 'The backend answers, and tells the agent'),
          el('span', `chip ${tone(entry.status)}`, entry.status), ' ', entry.guidance);
        break;
      default:
        line.textContent = entry.text;
    }
    return line;
  }));
  if (changed) list.scrollTop = list.scrollHeight;
}

function renderInbox() {
  const session = view.session;
  const account = session && session.accountIdentifier;
  $('inbox-account').textContent = account || 'no account';

  const since = view.call ? Date.parse(view.call.startedAt) - 1000 : 0;
  const messages = view.inbox.filter((message) => Date.parse(message.at) >= since).reverse();

  $('inbox').dataset.empty = !account
    ? 'Nothing to show until the caller has given an account identifier.'
    : (session.decoy
      ? 'No messages. The issuer does not know this account, so nothing was sent, though the call was answered exactly as for a real one.'
      : 'No messages yet on this call.');

  paint('inbox', messages, () => messages.map((message) => {
    const mail = el('li', 'mail');
    mail.append(el('time', null, new Date(message.at).toLocaleTimeString()), el('div', 'subject', message.subject));

    const code = /code is (\d{4,8})/.exec(message.body);
    let link = null;
    try {
      const url = new URL(message.body);
      if (url.protocol === 'http:' || url.protocol === 'https:') link = url;
    } catch {
      // Not a link: shown as text.
    }

    mail.append(el('p', link ? 'body link' : 'body', message.body));
    if (link) {
      const open = el('a', 'button primary', 'Open the reset form in a new tab');
      open.href = link.href;
      open.target = '_blank';
      open.rel = 'noopener noreferrer';
      mail.append(open);
    } else if (code) {
      const use = el('button', null, 'Read this code to the agent');
      use.type = 'button';
      use.dataset.code = code[1];
      mail.append(use);
    }
    return mail;
  }));
}

function countdown(iso) {
  const seconds = Math.round((Date.parse(iso) - Date.now()) / 1000);
  if (seconds <= 0) return 'expired';
  return `${Math.floor(seconds / 60)}:${String(seconds % 60).padStart(2, '0')}`;
}

function renderState() {
  const session = view.session;
  $('state-pill').textContent = session ? session.state : 'no session';

  const current = session ? STEPS.findIndex(([state]) => state === session.state) : -1;
  const closedEarly = isClosed(session) && current < 0;
  paint('steps', [current, view.reached, session && session.state], () => {
    const items = STEPS.map(([, label], index) => {
      const item = el('li', null, label);
      if (session && (index < current || (closedEarly && index <= view.reached) || session.state === 'ResetConfirmed')) {
        item.className = 'done';
      } else if (index === current) {
        item.className = 'current';
      }
      return item;
    });
    if (closedEarly) items.push(el('li', 'end', `Closed: ${words(session.state).toLowerCase()}`));
    return items;
  });

  const facts = [];
  if (session) {
    facts.push(['Session', view.call.sessionId.slice(0, 8) + '…']);
    facts.push(['Bound account', session.accountIdentifier || 'none yet']);
    if (session.accountIdentifier) {
      facts.push(['Known to the issuer', session.decoy
        ? 'No. This is a decoy session: the caller hears the same answers and fails verification in the ordinary way. Never told to the caller or the model.'
        : 'Yes']);
    }
    facts.push(['Call', session.callActive ? 'Active' : 'Ended']);
    facts.push(['Codes issued', `${session.challengesIssued} of ${session.maxChallenges} allowed per call`]);
    if (session.state === 'CodeSent' && session.codeExpiresAt) facts.push(['Code expires in', countdown(session.codeExpiresAt)]);
    if (session.state === 'LinkSent' && session.linkExpiresAt) facts.push(['Link expires in', countdown(session.linkExpiresAt)]);
    if (session.outcome) facts.push(['Outcome', session.outcome]);
    if (session.closeReason) facts.push(['Reason', session.closeReason]);
    if (session.receiptId) {
      facts.push(['Receipt', session.receiptId]);
      facts.push(['Account unlocked', session.unlocked ? 'Yes, by this reset' : 'Was not locked']);
    }
  } else {
    facts.push(['Session', 'none: no call has been started']);
  }
  paint('facts', facts, () => facts.flatMap(([name, value]) => [el('dt', null, name), el('dd', null, value)]));

  const ticket = view.call ? view.tickets.find((candidate) => candidate.sessionId === view.call.sessionId) : null;
  const waiting = !session
    ? 'None.'
    : (isClosed(session) && session.ticketSettled
      ? 'None: nothing was started on this call, so there is nothing to record.'
      : 'None yet. One ticket is recorded when the recovery closes.');
  paint('ticket', [ticket, waiting], () => {
    if (!ticket) return [el('p', 'note', waiting)];
    const card = el('div', 'ticket');
    card.append(el('span', 'ref', ticket.reference),
      el('span', `chip ${ticket.outcome === 'Resolved' ? 'ok' : 'closed'}`, ticket.outcome),
      el('p', null, `Reason: ${ticket.reason}`));
    if (ticket.receiptId) card.append(el('p', null, `Receipt: ${ticket.receiptId}`));
    return [card];
  });

  paint('accounts', view.accounts, () => view.accounts.map((account) => {
    const item = el('li');
    item.append(el('span', null, account.identifier),
      el('span', `chip ${account.locked ? 'refuse' : 'ok'}`, account.locked ? 'locked' : 'not locked'));
    return item;
  }));
}

function render() {
  renderControls();
  renderTranscript();
  renderInbox();
  renderState();
}

// ---- start-up ------------------------------------------------------------------------------

async function loadReference() {
  const [health, tools] = await Promise.all([api('GET', '/healthz'), api('GET', '/dev/tools')]);

  const build = [
    ['commit', String(health.commit).slice(0, 12)],
    ['telephony', health.telephony ? 'configured' : 'not configured'],
    ['enterprise services', health.standInServices ? 'in-process stand-ins' : 'external'],
  ];
  $('build').replaceChildren(...build.flatMap(([name, value]) => [el('dt', null, name), el('dd', null, value)]));

  $('surface').replaceChildren(...tools.flatMap((tool) => [el('dt', null, tool.name), el('dd', null, tool.description)]));

  const escalate = tools.find((tool) => tool.name === 'escalate');
  const reasons = (escalate && escalate.parameters.properties.reason.enum) || [];
  $('reason').replaceChildren(...reasons.map((reason) => {
    const option = el('option', null, reason.replace(/_/g, ' '));
    option.value = reason;
    return option;
  }));
}

function wire() {
  const guard = (action) => () => action().then(() => showError(null), showError);

  $('start-call').addEventListener('click', guard(startCall));
  $('hang-up').addEventListener('click', guard(callerHangsUp));

  $('account-form').addEventListener('submit', (event) => {
    event.preventDefault();
    const said = $('account').value.trim();
    propose('start_recovery', { account_identifier: said }, { said: said || '(says nothing clear)' });
  });

  $('code-form').addEventListener('submit', (event) => {
    event.preventDefault();
    const said = $('code').value.trim();
    propose('submit_verification_code', { code: said }, { said: said || '(says nothing clear)' });
    $('code').value = '';
  });

  $('escalate-form').addEventListener('submit', (event) => {
    event.preventDefault();
    propose('escalate', { reason: $('reason').value });
  });

  for (const button of document.querySelectorAll('button[data-tool]:not([data-tool=""])')) {
    button.addEventListener('click', () => propose(button.dataset.tool, null));
  }

  $('inbox').addEventListener('click', (event) => {
    const button = event.target.closest('button[data-code]');
    if (!button || $('code').disabled) return;
    $('code').value = button.dataset.code;
    $('code-form').querySelector('button').focus();
  });
}

async function main() {
  $('transcript').dataset.empty = 'Nothing yet.';
  restore();
  wire();
  render();
  try {
    await loadReference();
    const accounts = await api('GET', '/dev/accounts');
    $('account-list').replaceChildren(...accounts.map((account) => {
      const option = el('option');
      option.value = account.identifier;
      return option;
    }));
    await refresh();
  } catch (error) {
    showError(error);
  }
  setInterval(poll, POLL_MS);
  setInterval(autoCheck, AUTO_CHECK_MS);
  setInterval(() => { if (view.session) renderState(); }, 1000);
}

main();
