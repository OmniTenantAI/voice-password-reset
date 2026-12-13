'use strict';

// The caller's inbox for a real phone call: the stand-in mailbox of one synthetic account, and the
// tickets recorded so far. It only reads. Server data reaches the page through textContent only.
// The mailbox may be served without the demo key; the tickets never are, so they are optional here.

const STORE_KEY = 'voicereset.inbox.account';
const POLL_MS = 2000;

const FORM_CLOSES_AFTER_MS = 4000;
const TAB_CLOSES_AFTER_S = 15;

const $ = (id) => document.getElementById(id);
const rendered = new Map();

// The end of a call, as this page sees it: the recovery it watched in progress has ended.
// It then closes the reset form it opened and, after a countdown the caller can stop, itself.
// A browser lets a page close only a tab that a script opened or that has no history, so
// closing the tab is an attempt. Where it is refused the page shuts instead: its contents are
// hidden, it stops reading the mailbox, and one button opens it again.
let resetTab = null;
let watchedCall = 0;
let countdown = null;
let keepOpen = false;
let shut = false;

function shutPage() {
  shut = true;
  document.querySelector('main').hidden = true;
  showDone('This call is finished and the inbox is closed. You can close this tab.', false);
  $('done-reopen').hidden = false;
}

function showDone(text, canKeep) {
  $('done-text').textContent = text || '';
  $('done-keep').hidden = !canKeep;
  $('done').hidden = !text;
}

function stopCountdown() {
  if (countdown) clearInterval(countdown);
  countdown = null;
}

function callDone() {
  const form = resetTab;
  resetTab = null;
  if (form) setTimeout(() => { if (!form.closed) form.close(); }, FORM_CLOSES_AFTER_MS);
  if (keepOpen) {
    showDone('This call is finished. You can close this tab.', false);
    return;
  }

  let left = TAB_CLOSES_AFTER_S;
  const tick = () => {
    if (left > 0) {
      showDone(`This call is finished. This tab closes in ${left} second${left === 1 ? '' : 's'}.`, true);
      left -= 1;
      return;
    }
    stopCountdown();
    window.close();
    // Still running: the browser refused.
    setTimeout(shutPage, 500);
  };
  stopCountdown();
  tick();
  countdown = setInterval(tick, 1000);
}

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

// A phone keypad: each letter is the key it is printed on.
const KEYPAD = { 2: 'ABC', 3: 'DEF', 4: 'GHI', 5: 'JKL', 6: 'MNO', 7: 'PQRS', 8: 'TUV', 9: 'WXYZ' };

function keyed(identifier) {
  return [...identifier.toUpperCase()].map((character) => {
    if (character >= '0' && character <= '9') return character;
    const key = Object.keys(KEYPAD).find((digit) => KEYPAD[digit].includes(character));
    return key || '';
  }).join('');
}

function mailCard(message, usable) {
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
  if (link && usable) {
    const open = el('a', 'button primary', 'Open the reset form in a new tab');
    open.href = link.href;
    open.target = '_blank';
    open.rel = 'noopener noreferrer';
    // Opened by script where the browser allows, so this page can close it when the call is done.
    // Where it is blocked, the link opens the form as an ordinary new tab.
    open.addEventListener('click', (event) => {
      const tab = window.open(link.href, '_blank');
      if (tab) {
        resetTab = tab;
        event.preventDefault();
      }
    });
    mail.append(open);
  }
  return mail;
}

function ticketCard(ticket) {
  const card = el('li', 'ticket');
  if (ticket.at) card.append(el('time', null, new Date(ticket.at).toLocaleTimeString()));
  card.append(el('span', 'ref', ticket.reference),
    el('span', `chip ${ticket.outcome === 'Resolved' ? 'ok' : 'closed'}`, ticket.outcome),
    el('p', null, `Reason: ${ticket.reason}`));
  if (ticket.receiptId) card.append(el('p', null, `Receipt: ${ticket.receiptId}`));
  return card;
}

// What no longer belongs to the call in progress is folded away, so each call starts on a clean page.
function paintEarlier(id, items, label, build) {
  $(`${id}-box`).hidden = items.length === 0;
  $(`${id}-count`).textContent = `${label} (${items.length})`;
  paint(id, items, () => items.map(build));
}

// The server says which messages still work. The newest recovery's first message marks where
// the latest call began: tickets recorded before it belong to earlier calls.
function renderInbox(account, messages) {
  $('inbox-account').textContent = account || 'no account';
  $('keyed').textContent = account ? keyed(account) : '';
  $('inbox').dataset.empty = 'No messages waiting. One arrives a moment after the agent says a code was sent.';

  const newestFirst = [...messages].reverse();
  const live = newestFirst.filter((message) => message.live);
  paint('inbox', [account, live], () => live.map((message) => mailCard(message, true)));
  paintEarlier('inbox-earlier', newestFirst.filter((message) => !message.live), 'Earlier messages',
    (message) => mailCard(message, false));

  const latestCall = Math.max(0, ...messages.map((message) => message.call));
  const latest = messages.filter((message) => message.call === latestCall);
  if (latest.some((message) => message.live)) {
    watchedCall = latestCall;
    stopCountdown();
    showDone(null);
  } else if (watchedCall === latestCall && latest.length && latest.every((message) => message.ended)) {
    watchedCall = 0;
    callDone();
  }

  const began = latest.map((message) => Date.parse(message.at));
  return began.length ? Math.min(...began) : null;
}

function renderTickets(tickets, latestCallBegan) {
  $('tickets').dataset.empty = tickets ? 'None for this call yet.' : 'Shown only in a browser that holds the demo key.';
  const newestFirst = [...(tickets || [])].reverse();
  const earlier = (ticket) => latestCallBegan !== null && ticket.at && Date.parse(ticket.at) < latestCallBegan;
  const current = newestFirst.filter((ticket) => !earlier(ticket));
  paint('tickets', current, () => current.map(ticketCard));
  paintEarlier('tickets-earlier', newestFirst.filter(earlier), 'Earlier tickets', ticketCard);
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
  renderTickets(tickets, renderInbox(account, messages));
}

// A hidden page rests, except while it is watching a call: the caller is then in the reset form's
// tab, and this page is the one that sees the call end.
function poll() {
  if (shut || (document.hidden && !watchedCall)) return;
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
      watchedCall = 0;
      stopCountdown();
      showDone(null);
      poll();
    });
    $('done-reopen').addEventListener('click', () => window.location.reload());
    $('done-keep').addEventListener('click', () => {
      keepOpen = true;
      stopCountdown();
      showDone('This call is finished. You can close this tab.', false);
    });
    await refresh();
  } catch (error) {
    showError(error);
  }
  setInterval(poll, POLL_MS);
}

main();
