'use strict';

// The caller's inbox for a real phone call: the stand-in mailbox of one synthetic account, and the
// tickets recorded so far. It only reads. Server data reaches the page through textContent only.
// The mailbox may be served without the demo key; the tickets never are, so they are optional here.

const STORE_KEY = 'voicereset.inbox.account';
const POLL_MS = 2000;

const $ = (id) => document.getElementById(id);
const rendered = new Map();

function el(tag, className, text) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text !== undefined && text !== null) node.textContent = text;
  return node;
}

async function read(path, optional) {
  const response = await fetch(path, { cache: 'no-store' });
  if (response.status === 401) {
    if (optional) return null;
    // The access cookie is gone: back to the unlock page.
    location.assign('/demo/unlock');
    throw new Error('the demo key is needed again');
  }
  if (!response.ok) throw new Error(`${path} answered HTTP ${response.status}`);
  return response.json();
}

function paint(id, data, build) {
  const signature = JSON.stringify(data);
  if (rendered.get(id) === signature) return;
  rendered.set(id, signature);
  $(id).replaceChildren(...build());
}

function showError(error) {
  const banner = $('error');
  banner.textContent = error ? `The service did not answer as expected (${error.message}).` : '';
  banner.hidden = !error;
}

function renderInbox(account, messages) {
  $('inbox-account').textContent = account || 'no account';
  $('inbox').dataset.empty = 'No messages yet. One arrives a moment after the agent says a code was sent.';

  const newestFirst = [...messages].reverse();
  paint('inbox', [account, newestFirst], () => newestFirst.map((message) => {
    const mail = el('li', 'mail');
    mail.append(el('time', null, new Date(message.at).toLocaleTimeString()), el('div', 'subject', message.subject));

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
    }
    return mail;
  }));
}

function renderTickets(tickets) {
  $('tickets').dataset.empty = tickets ? 'None yet.' : 'Shown only in a browser that holds the demo key.';
  const newestFirst = [...(tickets || [])].reverse();
  paint('tickets', newestFirst, () => newestFirst.map((ticket) => {
    const card = el('li', 'ticket');
    card.append(el('span', 'ref', ticket.reference),
      el('span', `chip ${ticket.outcome === 'Resolved' ? 'ok' : 'closed'}`, ticket.outcome),
      el('p', null, `Reason: ${ticket.reason}`));
    if (ticket.receiptId) card.append(el('p', null, `Receipt: ${ticket.receiptId}`));
    return card;
  }));
}

function renderAccounts(accounts) {
  paint('accounts', accounts, () => accounts.map((account) => {
    const item = el('li');
    item.append(el('span', null, account.identifier),
      el('span', `chip ${account.locked ? 'refuse' : 'ok'}`, account.locked ? 'locked' : 'not locked'));
    return item;
  }));
}

async function refresh() {
  const account = $('account').value;
  const [accounts, tickets, messages] = await Promise.all([
    read('/demo/inbox/accounts'),
    read('/dev/tickets', true),
    account ? read(`/demo/inbox/${encodeURIComponent(account)}/messages`) : [],
  ]);
  renderAccounts(accounts);
  renderTickets(tickets);
  renderInbox(account, messages);
}

function poll() {
  if (document.hidden) return;
  refresh().then(() => showError(null), showError);
}

async function main() {
  try {
    const [health, accounts] = await Promise.all([read('/healthz'), read('/demo/inbox/accounts')]);
    const build = [
      ['commit', String(health.commit).slice(0, 12)],
      ['telephony', health.telephony ? 'configured' : 'not configured'],
    ];
    $('build').replaceChildren(...build.flatMap(([name, value]) => [el('dt', null, name), el('dd', null, value)]));

    $('account').replaceChildren(...accounts.map((account) => {
      const option = el('option', null, account.identifier);
      option.value = account.identifier;
      return option;
    }));
    const remembered = sessionStorage.getItem(STORE_KEY);
    if (remembered && accounts.some((account) => account.identifier === remembered)) $('account').value = remembered;

    $('account').addEventListener('change', () => {
      sessionStorage.setItem(STORE_KEY, $('account').value);
      poll();
    });
    await refresh();
  } catch (error) {
    showError(error);
  }
  setInterval(poll, POLL_MS);
}

main();
