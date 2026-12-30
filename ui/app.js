'use strict';
const $ = (id) => document.getElementById(id);
const KEY = new URLSearchParams(location.hash.slice(1)).get('k') || '';
const LANES = 4;

async function api(op, body) {
  const r = await fetch('/api/' + op, { method: body === undefined ? 'GET' : 'POST', headers: { 'X-Key': KEY }, body: body === undefined || body instanceof Blob ? body : JSON.stringify(body) });
  if (!r.ok) throw new Error('HTTP ' + r.status);
  return r.json();
}

// ---------------------------------------------------------------- formatting

function size(n) {
  if (n < 1000) return n + ' B';
  const u = ['KB', 'MB', 'GB', 'TB'];
  let i = -1;
  do { n /= 1000; i++; } while (n >= 999.5 && i < 3);
  return n.toFixed(n < 10 ? 2 : n < 100 ? 1 : 0) + ' ' + u[i];
}
const link = (bps) => (bps >= 1e9 ? +(bps / 1e9).toFixed(1) + ' Gbps' : Math.round(bps / 1e6) + ' Mbps');
const files = (n) => n.toLocaleString() + (n === 1 ? ' file' : ' files');
function time(s) {
  if (!isFinite(s)) return '–';
  s = Math.ceil(s);
  if (s < 60) return s + ' s';
  if (s < 3600) return Math.floor(s / 60) + ' m ' + (s % 60) + ' s';
  return Math.floor(s / 3600) + ' h ' + Math.floor((s % 3600) / 60) + ' m';
}
function el(tag, cls, text) { const e = document.createElement(tag); if (cls) e.className = cls; if (text !== undefined) e.textContent = text; return e; }
const put = (node, text) => { if (node.textContent !== text) node.textContent = text; };

// -------------------------------------------------------------------- state

let S = null, offline = false;
let view = localStorage.getItem('view') || '';      // 'me' or the id of another PC
let tab = 'activity';                               // 'activity', 'people' or the id of a folder
let there = null;                                   // what the chosen PC answered: { peer, folders, need, error }
let shown = null;                                   // the open folder: { key, items, error }
const ticked = new Set();
let renaming = '', pairing = false, target = null;
const queue = [];
let running = null;
const peer = () => S && S.peers.find((p) => p.id === view);
const live = (t) => ['starting', 'sending', 'receiving', 'moving', 'finishing'].includes(t.state);
const over = (t) => ['done', 'failed', 'cancelled'].includes(t.state);
const folders = () => (!S ? [] : view === 'me' ? S.folders : there && there.peer === view && there.folders) || [];
const libraries = () => folders().filter((f) => f.kind === 'library');

async function poll() {
  try { S = await api('state'); offline = false; } catch (e) { offline = true; }
  if (S) {
    if (S.notice) say(S.notice);
    if (!view) { if (S.folders.length) go('me'); else if (S.peers.length === 1) go(S.peers[0].id); }
    if (peer() && (!there || there.peer !== view) && asking !== view) askFolders();
    const ended = S.transfers.filter(over).map((t) => t.tid).join();
    if (poll.ended !== undefined && poll.ended !== ended) { askFolders(); openFolder(); }
    poll.ended = ended;
    draw();
  }
  setTimeout(poll, S && S.transfers.some(live) ? 250 : 700);
}

// The other PC's folders change rarely, so they are asked for now and then.
async function watch() {
  for (;;) {
    if (!document.hidden && !offline) { await askFolders(); if (tab !== 'activity' && tab !== 'people') await openFolder(); }
    await wait(8000);
  }
}
addEventListener('focus', () => { askFolders(); openFolder(); });

let asking = '';
async function askFolders() {
  const id = view;
  if (!peer()) return;
  asking = id;
  const r = await api('folders', { peer: id }).catch(() => ({ error: 'No answer' }));
  if (asking === id) asking = '';
  if (id !== view) return;
  // Keep showing what we had through a short hiccup.
  if (r.ok) there = { peer: id, folders: r.folders };
  else if (r.need || !there || there.peer !== id || !there.folders) there = { peer: id, need: r.need, error: r.error };
  if (S) draw();
}

async function openFolder() {
  const id = view, folder = tab;
  if (folder === 'activity' || folder === 'people' || !id) return;
  const r = await api('list', { peer: id, folder }).catch(() => ({ error: 'No answer' }));
  if (id !== view || folder !== tab) return;
  shown = { key: id + folder, items: r.items || (shown && shown.key === id + folder && shown.items) || null, error: r.items ? '' : r.error };
  if (shown.items) for (const n of [...ticked]) if (!shown.items.some((i) => i.name === n && !i.busy)) ticked.delete(n);
  draw();
}

function go(id) {
  if (view !== id) { view = id; tab = 'activity'; there = null; shown = null; renaming = ''; ticked.clear(); localStorage.setItem('view', id); }
  if (S) draw();
  askFolders();
}
function openTab(id) { tab = id; shown = null; ticked.clear(); draw(); openFolder(); }

function linkText(p) {
  const kinds = [p.myKind, p.kind].filter(Boolean), speeds = [p.mySpeed, p.speed].filter((x) => x > 0);
  if (!kinds.length || !speeds.length) return 'Connected';
  return (kinds.includes('Wi-Fi') ? 'Wi-Fi' : 'Ethernet') + ' ' + link(Math.min(...speeds));
}

// Rebuilds a part of the window only when what it shows has changed, so clicks and focus survive.
function fresh(node, data) {
  const sig = JSON.stringify(data);
  if (node.dataset.sig === sig) return false;
  node.dataset.sig = sig;
  return true;
}
function button(cls, text, click) { const b = el('button', cls, text); b.type = 'button'; b.onclick = click; return b; }

function draw() {
  const p = peer(), mine = view === 'me';

  if (fresh($('peers'), [S.peers, view])) {
    $('peers').replaceChildren(...(S.peers.length ? S.peers.map((p, i) => {
      const b = button('peer' + (p.id === view ? ' on' : ''), undefined, () => go(p.id));
      b.setAttribute('aria-pressed', p.id === view);
      b.append(el('i', '', String(i + 1).padStart(2, '0')), el('b', '', p.name), el('span', '', linkText(p)));
      if (p.paired) {
        b.title = 'You have checked the code of this PC. Right-click to forget it.';
        b.oncontextmenu = (e) => { e.preventDefault(); api('forget', { id: p.id }).then(askFolders); say('Canoe Shelf will ask for the code again before using ' + p.name); };
      }
      return b;
    }) : [(() => { const d = el('div', 'none'); d.append(el('b', '', 'Looking for PCs…'), 'Open Canoe Shelf on your other PC. It shows up here by itself.'); return d; })()]));
  }
  $('me').classList.toggle('on', mine); $('me').setAttribute('aria-pressed', mine);
  put($('meName'), S.me.name); put($('meIp'), S.me.ip || 'No network');
  put($('meInfo'), S.folders.length ? S.folders.length + (S.folders.length === 1 ? ' folder here' : ' folders here') : 'No folders here yet');

  // Numbers along the top
  const now = S.transfers.find(live);
  const flow = S.transfers.filter(live).reduce((a, t) => a + t.rate, 0);
  put($('sTo'), mine ? S.me.name : p ? p.name : '–'); put($('sLink'), mine ? 'This PC' : p ? linkText(p) : '–');
  put($('sSpeed'), flow ? size(flow) + '/s' : '–'); $('sSpeed').classList.toggle('live', flow > 0);
  put($('sLeft'), now && now.rate ? time((now.total - now.moved) / now.rate) : '–');

  // Heading
  const ready = !mine && p && there && there.peer === view && there.folders;
  let title, sub;
  if (offline) { title = 'Canoe Shelf has quit'; sub = 'Open it again to carry on'; }
  else if (now) { title = Math.floor(now.total ? now.moved / now.total * 100 : 0) + '% ' + (now.dir === 'out' ? 'sent' : now.dir === 'in' ? 'received' : 'moved'); sub = now.title + ' to ' + now.where + (now.dir === 'out' ? ' on ' + now.peer : ''); }
  else if (mine) { title = 'Folders on this PC'; sub = S.folders.length ? 'PCs you allow can add to the Plex folders, and move things there from the downloads folders' : 'Add your main Plex folder, then the one your downloads arrive in'; }
  else if (!view) { title = 'Where are your Plex folders?'; sub = 'On this PC: click its name at the bottom left. On another one: open Canoe Shelf there too.'; }
  else if (!p) { title = 'That PC is not here right now'; sub = 'It has to be on, with Canoe Shelf running'; }
  else if (ready) { title = libraries().length ? 'Drop movies onto a folder' : 'No Plex folders on ' + p.name; sub = libraries().length ? 'They go straight to ' + p.name : 'Add one there, under This PC'; }
  else if (there && there.need) { title = 'Connect to ' + p.name; sub = 'Both PCs show a code once, and someone there has to allow it'; }
  else { title = p.name; sub = there && there.error ? there.error : 'Asking for its folders…'; }
  put($('title'), title); put($('sub'), sub);
  art.target = now ? (now.total ? now.moved / now.total : 0) : null;
  art.back = !!now && now.dir === 'in';

  $('pair').hidden = !(p && there && there.need); $('pair').disabled = pairing; put($('pair'), pairing ? 'Waiting…' : 'Connect');
  $('addLibrary').hidden = $('addInbox').hidden = !mine;

  drawTiles(mine); drawTabs(mine); drawTools(); drawItems(mine); drawRows(); drawAsks();
}

function drawTiles(mine) {
  const list = mine ? S.folders : peer() ? libraries() : [];
  // Free space changes all the time; rounded, so that it does not rebuild the tiles while someone is typing in one.
  if (!fresh($('tiles'), [view, renaming, list.map((f) => [f.id, f.name, f.kind, f.path, f.missing, f.free > 0 ? size(f.free) : f.free, mine])])) return;
  const old = document.querySelector('.tile input'), typed = old && old.dataset.id === renaming ? old.value : null;
  $('tiles').replaceChildren(...list.map((f) => {
    const t = el('div', 'tile' + (mine ? '' : ' to')), acts = el('div', 'acts');
    t.dataset.id = f.id;
    if (mine && renaming === f.id) {
      const i = el('input'); i.value = typed === null ? f.name : typed; i.maxLength = 40; i.dataset.id = f.id; i.setAttribute('aria-label', 'Name');
      const end = (save) => { if (renaming !== f.id) return; renaming = ''; if (save && i.value.trim()) api('renamefolder', { id: f.id, name: i.value }); draw(); };
      i.onkeydown = (e) => { if (e.key === 'Enter') end(true); if (e.key === 'Escape') end(false); };
      i.onblur = () => { if (i.isConnected) end(true); };
      t.append(i); setTimeout(() => { i.focus(); if (typed === null) i.select(); });
    } else t.append(el('b', '', f.name));
    const about = el('span', f.missing ? 'err' : '', f.missing ? 'Cannot be found' : (mine ? (f.kind === 'inbox' ? 'Downloads' : 'Plex') + ' · ' : '') + (f.free >= 0 ? size(f.free) + ' free' : 'Network folder'));
    t.append(about);
    if (mine) {
      t.title = f.path;
      acts.append(button('sub', 'Open', () => api('open', { folder: f.id })), button('sub', 'Rename', () => { renaming = f.id; draw(); }),
        button('sub', 'Remove', () => { api('removefolder', { id: f.id }); if (tab === f.id) openTab('activity'); say(f.name + ' is off the list. Nothing in it was changed.'); }));
    } else acts.append(button('sub', 'Choose files', () => { target = f; $('inFiles').click(); }), button('sub', 'Choose folder', () => { target = f; $('inFolder').click(); }));
    t.append(acts);
    return t;
  }));
}

function drawTabs(mine) {
  const list = [['activity', 'Activity'], ...folders().slice().sort((a, b) => (a.kind === b.kind ? 0 : a.kind === 'inbox' ? -1 : 1)).map((f) => [f.id, f.name])];
  if (mine) list.push(['people', 'Allowed PCs']);
  if (!list.some((t) => t[0] === tab) && (mine || (there && there.folders))) tab = 'activity';
  const done = tab === 'activity' && S.transfers.some(over);
  if (!fresh($('tabs'), [list, tab, done])) return;
  $('tabs').replaceChildren(...list.map(([id, name]) => {
    const b = button('tab' + (id === tab ? ' on' : ''), name, () => openTab(id));
    b.setAttribute('role', 'tab'); b.setAttribute('aria-selected', id === tab);
    return b;
  }), el('span', 'grow'), ...(done ? [button('sub', 'Clear finished', () => api('clear', {}))] : []));
}

function drawTools() {
  const f = folders().find((x) => x.id === tab), on = !!f && f.kind === 'inbox';
  $('tools').hidden = !on;
  if (!on) return;
  const picked = shown && shown.items ? shown.items.filter((i) => ticked.has(i.name)) : [];
  const sum = picked.reduce((a, i) => a + Math.max(0, i.size), 0), libs = libraries();
  if (!fresh($('tools'), [tab, picked.length, sum, libs.map((l) => [l.id, l.name])])) return;
  $('tools').replaceChildren(el('span', 'cap', picked.length ? picked.length + ' ticked · ' + size(sum) : libs.length ? 'Tick what to move' : 'Add a Plex folder to move things to'), el('span', 'grow'),
    ...libs.map((l) => { const b = button('btn go', 'Move to ' + l.name, () => move(f, l)); b.disabled = !picked.length; return b; }));
}

async function move(from, to) {
  const names = [...ticked];
  if (!names.length) return;
  ticked.clear();
  const r = await api('move', { peer: view, from: from.id, names, to: to.id, where: to.name }).catch(() => ({ error: 'Canoe Shelf is not running' }));
  if (r.error) say(r.error); else say('Moving to ' + to.name);
  openFolder();
}

const day = (ms) => new Date(ms).toLocaleDateString(undefined, { day: 'numeric', month: 'short' });
function drawItems(mine) {
  const box = $('items'), f = folders().find((x) => x.id === tab);
  box.hidden = tab === 'activity'; $('rows').hidden = !box.hidden;
  if (box.hidden) return;
  if (tab === 'people') {
    if (!fresh(box, ['people', S.allowed])) return;
    box.replaceChildren(...(S.allowed.length ? S.allowed.map((a) => {
      const r = el('div', 'row'), t = el('div', 't');
      t.append(el('b', '', a.name), el('span', '', 'Can see the folders here, add files, and move downloads to Plex'));
      r.append(el('i', '', 'PC'), t, el('div'), button('btn', 'Remove', () => { api('revoke', { id: a.id }); say(a.name + ' can no longer use the folders here'); }));
      return r;
    }) : [el('div', 'empty', 'No PC is allowed to use these folders yet. Open Canoe Shelf on the other PC and connect from there.')]));
    return;
  }
  const mineNow = shown && shown.key === view + tab ? shown : null, items = mineNow && mineNow.items;
  if (!fresh(box, [view, tab, items, mineNow && mineNow.error])) { box.querySelectorAll('input').forEach((c) => { c.checked = ticked.has(c.dataset.name); }); return; }
  const top = box.scrollTop;
  if (!items) { box.replaceChildren(el('div', 'empty', mineNow && mineNow.error ? mineNow.error : 'Looking…')); return; }
  const inbox = f && f.kind === 'inbox';
  box.replaceChildren(...(items.length ? items.map((i) => {
    const r = el(inbox && !i.busy ? 'label' : 'div', 'item' + (inbox && !i.busy ? ' pick' : '') + (i.busy ? ' busy' : ''));
    if (inbox && !i.busy) {
      const c = el('input'); c.type = 'checkbox'; c.dataset.name = i.name; c.checked = ticked.has(i.name);
      c.onchange = () => { if (c.checked) ticked.add(i.name); else ticked.delete(i.name); drawTools(); };
      r.append(c);
    } else r.append(el('div'));
    const n = el('b', '', i.name); n.title = i.name;
    r.append(n, el('span', '', i.busy ? 'Still downloading or open' : i.folder && i.count ? files(i.count) : i.folder ? 'Folder' : ''), el('span', '', i.size >= 0 ? size(i.size) : day(i.date)));
    return r;
  }) : [el('div', 'empty', inbox ? 'Nothing here to move.' : 'Nothing here yet.')]));
  box.scrollTop = top;
}

function describe(t) {
  const who = t.dir === 'out' ? `To ${t.where} on ${t.peer}` : t.dir === 'in' ? `To ${t.where} from ${t.peer}` : `To ${t.where}${t.peer ? (t.peerId === view ? ' on ' : ' · ') + t.peer : ''}`;
  if (t.state === 'done') return who + (t.count ? ' · ' + files(t.count) : '') + ` · ${time(t.ms / 1000)}` + (t.error ? ' · ' + t.error : '');
  const s = { starting: 'Starting', finishing: 'Saving', cancelled: 'Stopped', failed: 'Failed' }[t.state];
  return who + (s ? ' · ' + s + (t.error ? ': ' + t.error : '') : t.count ? ' · ' + files(t.count) : '');
}
const rowsById = new Map();
function drawRows() {
  const box = $('rows'), seen = new Set();
  const list = queue.map((q) => ({ tid: q.key, dir: 'out', peer: q.peerName, where: q.folder.name, title: q.title, count: q.files.length, total: q.total, moved: 0, state: 'queued', error: '' })).reverse().concat(S.transfers);
  list.forEach((t, i) => {
    seen.add(t.tid);
    let r = rowsById.get(t.tid);
    if (!r) {
      r = el('div', 'row'); r.num = el('i'); r.t = el('div', 't'); r.name = el('b'); r.info = el('span'); r.t.append(r.name, r.info);
      r.v = el('div', 'v'); r.v1 = el('div'); r.v2 = el('span'); r.v.append(r.v1, r.v2); r.b = el('button', 'btn'); r.b.type = 'button'; r.p = el('div', 'p');
      r.append(r.num, r.t, r.v, r.b, r.p); rowsById.set(t.tid, r);
    }
    if (box.children[i] !== r) box.insertBefore(r, box.children[i] || null);
    r.className = 'row' + (live(t) ? ' live' : '') + (t.state === 'failed' ? ' bad' : '');
    put(r.num, { out: 'OUT', in: 'IN', move: 'MOVE' }[t.dir]); put(r.name, t.title);
    put(r.info, t.state === 'queued' ? `To ${t.where} on ${t.peer} · next in line` : describe(t)); r.info.title = r.info.textContent;
    put(r.v1, live(t) && t.total ? size(t.moved) + ' / ' + size(t.total) : t.total ? size(t.total) : '');
    put(r.v2, t.rate ? size(t.rate) + '/s' : t.state === 'done' && t.dir !== 'move' && t.ms > 0 && t.total ? size(t.total / t.ms * 1000) + '/s' : '');
    r.p.style.transform = `scaleX(${live(t) && t.total ? t.moved / t.total : 0})`;
    const act = t.state === 'queued' ? ['Remove', () => { const k = queue.findIndex((q) => q.key === t.tid); if (k >= 0) queue.splice(k, 1); draw(); }]
      : ['sending', 'receiving', 'moving'].includes(t.state) ? ['Stop', () => api('cancel', { tid: t.tid })]
      : t.state === 'done' && (t.dir === 'in' || t.peerId === 'me') ? ['Show', () => api('open', { tid: t.tid })] : null;
    r.b.hidden = !act;
    if (act) { put(r.b, act[0]); r.b.onclick = act[1]; r.b.setAttribute('aria-label', act[0] + ' ' + t.title); }
  });
  for (const [k, r] of rowsById) if (!seen.has(k)) { r.remove(); rowsById.delete(k); }
  const e = box.querySelector('.empty');
  if (!list.length && !e) box.append(el('div', 'empty', 'Nothing sent or moved yet.'));
  else if (list.length && e) e.remove();
}

// ------------------------------------------------------------------- toasts

const asks = new Map();
function drawAsks() {
  const now = new Set();
  for (const p of S.pairings) {
    now.add(p.id);
    if (asks.has(p.id)) continue;
    const box = el('div', 'toast'), txt = el('div', 'txt'), code = el('div', 'code'), acts = el('div', 'acts');
    code.append(el('span', 'cap', 'Same code there?'), el('b', '', p.code));
    txt.append(el('b', '', p.incoming ? p.peer + ' wants to use the folders on this PC' : 'Look at the screen of ' + p.peer),
      el('p', '', p.incoming ? 'It could add files and move downloads to Plex, until you remove it. Allow it only if it shows this code.' : 'Go on only if it shows this code. Someone there also has to click Allow.'));
    const answer = (yes) => () => { api('pairanswer', { id: p.id, yes }); box.remove(); };
    acts.append(button('btn go', p.incoming ? 'Same, allow' : 'Same', answer(true)), button('btn', p.incoming ? 'Refuse' : 'Stop', answer(false)));
    box.append(txt, code, acts); $('toasts').append(box); asks.set(p.id, box);
  }
  for (const [k, b] of asks) if (!now.has(k)) { b.remove(); asks.delete(k); }
}
let noteTimer = 0, note = null;
function say(text) {
  if (note) note.remove();
  note = el('div', 'toast'); note.append(el('b', '', text)); $('toasts').append(note);
  clearTimeout(noteTimer); noteTimer = setTimeout(() => { note.remove(); note = null; }, 5000);
}

$('pair').onclick = async () => {
  const p = peer();
  if (!p || pairing) return;
  pairing = true; draw();
  const r = await api('pair', { peer: p.id }).catch(() => ({ error: 'Canoe Shelf is not running' }));
  pairing = false;
  if (r.error) say(r.error);
  askFolders();
};

// ------------------------------------------------------------------ sending

let made = 0;
function add(folder, list, dirs) {
  const p = peer();
  if (!p || !folder) { say(view === 'me' ? 'Files can be dropped here only for another PC. On this one, use the downloads tab.' : 'Drop them onto one of the folders'); return; }
  // Two dropped items can share a name; keep both.
  const used = new Set();
  for (const f of list) {
    let path = f.path;
    for (let i = 2; used.has(path.toLowerCase()); i++) path = f.path.replace(/(\.[^./]*)?$/, ` (${i})$1`);
    used.add(path.toLowerCase()); f.path = path;
  }
  if (!list.length && !dirs.length) return;
  const tops = [...new Set(list.map((f) => f.path).concat(dirs).map((x) => x.split('/')[0]))];
  queue.push({ key: 'q' + made++, peer: p.id, peerName: p.name, folder, files: list, dirs, total: list.reduce((a, f) => a + f.file.size, 0), title: tops.length === 1 ? tops[0] : tops[0] + ' + ' + (tops.length - 1) + ' more' });
  if (tab !== 'activity') openTab('activity'); else draw();
  pump();
}

const wait = (ms) => new Promise((r) => setTimeout(r, ms));
async function pump() {
  if (running || !queue.length) return;
  const job = running = queue.shift();
  try {
    const r = await api('send', { peer: job.peer, folder: job.folder.id, where: job.folder.name, dirs: job.dirs, files: job.files.map((f) => [f.path, f.file.size, f.file.lastModified || 0]) });
    if (r.error) { say(r.error); return; }
    job.tid = r.tid;
    const state = async () => { const t = (await api('state')).transfers.find((x) => x.tid === job.tid); return t ? t.state : 'gone'; };
    let s;
    while ((s = await state()) === 'starting') await wait(150);
    if (s === 'sending') await Promise.all(Array.from({ length: LANES }, (_, lane) => sendLane(job, lane)));
    while (['sending', 'finishing'].includes(await state())) await wait(250);
  } catch (e) { say('Could not send ' + job.title); }
  finally { running = null; pump(); }
}

async function sendLane(job, lane) {
  let c = await api('next?tid=' + job.tid);
  let failures = 0;
  while (c.status === 'ok') {
    const body = new Blob(c.segs.map(([i, off, len]) => job.files[i].file.slice(off, off + len)));
    let r;
    try { r = await api(`push?tid=${job.tid}&n=${c.n}&lane=${lane}`, body); }
    catch (e) {
      // The browser could not read the file: it was changed, moved or is locked.
      if (++failures < 4) { await wait(400); continue; }
      const f = job.files[c.segs[0][0]];
      await api('fail', { tid: job.tid, error: 'Could not read ' + f.path + '. It may have changed or be open in another program.' });
      return;
    }
    if (r.status === 'retry') continue;
    failures = 0;
    c = r;
  }
}

async function walk(entry, base, list, dirs) {
  const path = base + entry.name;
  if (entry.isFile) { list.push({ path, file: await new Promise((ok, no) => entry.file(ok, no)) }); return; }
  dirs.push(path);
  const reader = entry.createReader();
  for (;;) {
    const part = await new Promise((ok, no) => reader.readEntries(ok, no));
    if (!part.length) return;
    for (const e of part) await walk(e, path + '/', list, dirs);
  }
}

// With one Plex folder there is nothing to choose, so anywhere in the window will do.
function under(e) {
  const t = e.target instanceof Element && e.target.closest('.tile.to'), libs = view === 'me' ? [] : libraries();
  return t ? libs.find((f) => f.id === t.dataset.id) : libs.length === 1 ? libs[0] : null;
}
function light(folder) { document.querySelectorAll('.tile').forEach((t) => t.classList.toggle('over', !!folder && t.dataset.id === folder.id)); }
addEventListener('dragover', (e) => { e.preventDefault(); const f = under(e); e.dataTransfer.dropEffect = f ? 'copy' : 'none'; document.body.classList.add('dragging'); light(f); });
addEventListener('dragleave', (e) => { if (!e.relatedTarget) { document.body.classList.remove('dragging'); light(null); } });
addEventListener('drop', async (e) => {
  e.preventDefault(); const folder = under(e); document.body.classList.remove('dragging'); light(null);
  // Both have to be read before the first await: the drop's contents are gone after that.
  const items = [...e.dataTransfer.items].filter((i) => i.kind === 'file').map((i) => ({ entry: i.webkitGetAsEntry(), file: i.getAsFile() }));
  const list = [], dirs = [];
  try { for (const x of items) if (x.entry) await walk(x.entry, '', list, dirs); else if (x.file) list.push({ path: x.file.name, file: x.file }); }
  catch (err) { say('Could not read everything in there, so nothing was sent'); return; }
  add(folder, list, dirs);
});
for (const id of ['inFiles', 'inFolder']) $(id).onchange = (e) => { add(target, [...e.target.files].map((f) => ({ path: f.webkitRelativePath || f.name, file: f })), []); e.target.value = ''; };
addEventListener('beforeunload', (e) => { if (running || queue.length) e.preventDefault(); });

// ------------------------------------------------------------ small controls

$('me').onclick = () => go('me');
$('addLibrary').onclick = () => api('addfolder', { kind: 'library' });
$('addInbox').onclick = () => api('addfolder', { kind: 'inbox' });
const showAdd = (on) => { $('addForm').hidden = !on; $('addBtn').hidden = on; put($('addErr'), ''); if (on) $('addr').focus(); };
$('addBtn').onclick = () => showAdd(true);
$('addCancel').onclick = () => showAdd(false);
$('addForm').onsubmit = async (e) => {
  e.preventDefault(); put($('addErr'), 'Connecting…');
  const r = await api('connect', { address: $('addr').value }).catch(() => ({ error: 'Canoe Shelf is not running' }));
  if (r.error) { put($('addErr'), r.error); return; }
  showAdd(false); go(r.id);
};

// ------------------------------------- the dot canoe, which carries progress

const art = { target: null, back: false, x: 0.5, lit: 0 };
(() => {
  const cv = $('art'), g = cv.getContext('2d'), STEP = 7, still = matchMedia('(prefers-reduced-motion: reduce)').matches;
  let w = 0, h = 0, last = 0;
  new ResizeObserver(() => {
    const d = devicePixelRatio || 1; w = cv.clientWidth; h = cv.clientHeight;
    cv.width = w * d; cv.height = h * d; g.setTransform(d, 0, 0, d, 0, 0); last = 0;
  }).observe(cv);
  // Half the hull, seen from the side: top and bottom row for each column out from the middle.
  const HULL = [[0, 4], [0, 4], [0, 4], [0, 4], [0, 4], [0, 4], [0, 4], [0, 3], [0, 3], [0, 3], [-1, 3], [-1, 2], [-1, 2], [-2, 1], [-2, 0], [-3, -1]];
  // TVs drifting by: # is the case, o a knob, . the screen.
  const TVS = [
    { old: true, dots: ['  #       #  ', '   #     #   ', '    #   #    ', '#############', '#.........#o#', '#.........###', '#.........#o#', '#.........###', '#.........###', '#############', '  ##     ##  '] },
    { old: false, dots: ['###################', '#.................#', '#.................#', '#.................#', '#.................#', '#.................#', '#.................#', '###################', '        ###        ', '      #######      '] },
    { old: true, dots: ['    #   #    ', '     # #     ', ' ########### ', '#...........#', '#...........#', '#...........#', '#...........#', '#...........#', '#############', '#o#o#ooooooo#', ' ########### '] },
    { old: false, dots: ['#######################', '#.....................#', '#.....................#', '#.....................#', '#.....................#', '#.....................#', '#.....................#', '#.....................#', '#######################', '    ##           ##    '] },
  ];
  const GAP = 38;   // dots from one TV to the next
  const noise = (a, b, c) => { const x = Math.sin(a * 12.9898 + b * 78.233 + c * 37.719) * 43758.5453; return x - Math.floor(x); };
  function frame(now) {
    requestAnimationFrame(frame);
    if (document.hidden || !w || now - last < (still ? 500 : 33)) return;
    last = now;
    const t = still ? 0 : now / 1000, cols = Math.floor(w / STEP), rows = Math.floor(h / STEP), sea = Math.round(rows * 0.82);
    const busy = art.target !== null, goal = busy ? 0.1 + 0.8 * (art.back ? 1 - art.target : art.target) : 0.72;
    art.x += (goal - art.x) * (still ? 1 : 0.06);
    art.lit += ((busy ? 1 : 0) - art.lit) * 0.08;
    const cx = Math.round(art.x * cols), wave = (i, l) => Math.sin(i * 0.16 - t * 1.1 + l * 0.8) * 1.2 + Math.sin(i * 0.07 + t * 0.6 + l * 1.9) * 0.9;
    const bob = Math.round(wave(cx, 0) * 0.7), top = sea - 1 + bob;
    // Enough TVs to fill the river and a gap more, so one leaves on the right while the next comes in on the left.
    const count = Math.ceil((cols + 26) / GAP), loop = count * GAP, tvs = [];
    for (let n = 0; n < count; n++) {
      const tv = TVS[n % TVS.length], wide = tv.dots[0].length, x = Math.floor((n * GAP + 6 + t * 0.9) % loop) - 26;
      tvs.push({ tv, n, x, wide, y: sea + 1 - tv.dots.length + Math.round(wave(x + wide / 2, 0) * 0.6) });
    }
    // How bright the TV dot at this place is, or 0. Screens light up lime while files move.
    const tvAt = (i, j) => {
      for (const { tv, n, x, wide, y } of tvs) {
        if (i < x || i >= x + wide || j < y || j >= y + tv.dots.length) continue;
        const d = tv.dots[j - y][i - x];
        if (d === ' ') return null;
        const sunk = j > sea + 1 ? 0.45 : 1;
        if (d === '#') return { a: (tv.old ? 0.6 : 0.72) * sunk };
        if (d === 'o') return { a: 0.85 * sunk };
        const glow = tv.old ? 0.04 + 0.5 * noise(i - x, j - y, Math.floor(t * 7) + n) ** 2   // static
          : 0.05 + 0.3 * (0.5 + 0.5 * Math.sin((i - x) * 0.35 + (j - y) * 0.5 - t * 1.6 + n));   // a slow picture
        return { a: glow * sunk * (1 + 0.8 * art.lit), lime: art.lit > 0.02 };
      }
      return null;
    };
    // One empty dot around the canoe, so it stands out from a TV behind it.
    const near = (o, y) => [o - 1, o, o + 1].some((k) => { const c = HULL[Math.abs(k)]; return c && y >= c[0] - 1 && y <= c[1] + 1; });
    g.clearRect(0, 0, w, h);
    for (let j = Math.max(0, sea - 14); j < rows; j++) for (let i = 0; i < cols; i++) {
      const o = Math.abs(i - cx), c = HULL[o];
      let a = 0, lime = false, tv = null;
      if (c && j - top >= c[0] && j - top <= c[1]) { a = j - top === c[0] ? 1 : 0.8; }
      else if (!near(o, j - top) && (tv = tvAt(i, j))) { a = tv.a; lime = !!tv.lime; }
      else if (j >= sea - 2) {
        const depth = (j - sea) / Math.max(1, rows - sea), line = ((j - sea + wave(i, (j - sea) * 0.35)) % 3 + 3) % 3;
        a = 0.07 + 0.3 * Math.max(0, 1 - Math.abs(line - 1.5) / 0.9) * (1 - depth * 0.45);
        if (j < sea + wave(i, 0)) a = 0;
        // The part already travelled lights up.
        const passed = art.back ? i > cx : i < cx;
        if (a && passed && art.lit > 0.02) { lime = true; a = a * (1 + 1.1 * art.lit); }
      }
      if (!a) continue;
      g.globalAlpha = Math.min(1, a);
      g.fillStyle = lime ? '#c6f432' : '#ececec';
      const r = tv ? 2.8 : c && a >= 0.8 ? 3.4 : 2.2;
      g.fillRect(i * STEP + (STEP - r) / 2, j * STEP + (STEP - r) / 2, r, r);
    }
  }
  requestAnimationFrame(frame);
})();

poll();
watch();
