// Runs two copies of the app on this PC and sends real files between them.
// node test/run.js [size of the big file in MB]
// CANOE_EXE=path tests another build.
'use strict';
const fs = require('fs'), path = require('path'), os = require('os'), net = require('net'), tls = require('tls');
const crypto = require('crypto'), assert = require('assert');
const { spawn, execFileSync } = require('child_process');

const EXE = path.resolve(process.env.CANOE_EXE || path.join(__dirname, '../dist/CanoeShelf.exe'));
const BIG = Math.ceil(Number(process.argv[2] || 64) / 16) * 16 * 1024 * 1024;
const root = fs.mkdtempSync(path.join(os.tmpdir(), 'canoe-shelf-test-'));
const wait = (ms) => new Promise((r) => setTimeout(r, ms));
const kids = [];

async function start(name, port, ui) {
  const p = spawn(EXE, ['--headless', '--no-discovery', '--bind', '127.0.0.1', '--port', port, '--ui-port', ui, '--key', 'k', '--data', path.join(root, name)]);
  kids.push(p);
  const app = { port, log: '' };
  p.stderr.on('data', (d) => { app.log += d; });
  await new Promise((ok, no) => {
    p.stdout.on('data', (d) => { app.log += d; const m = /READY (\S+)\/#/.exec(app.log); if (m) { app.url = m[1]; ok(); } });
    p.on('exit', () => no(new Error(name + ' quit: ' + app.log)));
    setTimeout(() => no(new Error('no start: ' + app.log)), 15000);
  });
  app.api = async (op, body) => {
    const r = await fetch(app.url + '/api/' + op, { method: body === undefined ? 'GET' : 'POST', headers: { 'X-Key': 'k' }, body: body === undefined || body instanceof Blob ? body : JSON.stringify(body) });
    assert.equal(r.status, 200);
    return r.json();
  };
  app.find = async (tid) => (await app.api('state')).transfers.find((t) => t.tid === tid);
  app.until = async (tid, test, ms = 60000) => {
    for (const end = Date.now() + ms; ;) {
      const t = await app.find(tid);
      if (t && test(t)) return t;
      if (Date.now() > end) throw new Error('timeout: ' + JSON.stringify(t) + '\n' + app.log.slice(-2000));
      await wait(50);
    }
  };
  return app;
}

function walk(dir, base = '') {
  const files = [], dirs = [];
  for (const e of fs.readdirSync(dir, { withFileTypes: true })) {
    const rel = base + e.name, full = path.join(dir, e.name);
    if (e.isDirectory()) { dirs.push(rel); const s = walk(full, rel + '/'); files.push(...s.files); dirs.push(...s.dirs); }
    else { const st = fs.statSync(full); files.push({ path: rel, full, size: st.size, mtime: Math.floor(st.mtimeMs) }); }
  }
  return { files, dirs };
}
async function hash(f) { const h = crypto.createHash('sha256'); for await (const c of fs.createReadStream(f, { highWaterMark: 1 << 20 })) h.update(c); return h.digest('hex'); }

// Does what the window does: reads the files and hands them over on four lanes.
async function send(from, peer, folder, tree) {
  const { tid } = await from.api('send', { peer, folder, where: 'x', dirs: tree.dirs, files: tree.files.map((f) => [f.path, f.size, f.mtime]) });
  const s = await from.until(tid, (t) => t.state !== 'starting');
  const finished = s.state !== 'sending' ? Promise.resolve() : Promise.all([0, 1, 2, 3].map(async (lane) => {
    const open = new Map();
    let c = await from.api('next?tid=' + tid);
    while (c.status === 'ok') {
      const parts = [];
      for (const [i, off, len] of c.segs) {
        const f = tree.files[i];
        if (!open.has(i)) { if (open.size > 50) { for (const h of open.values()) await h.close(); open.clear(); } open.set(i, await fs.promises.open(f.full)); }
        const b = Buffer.allocUnsafe(len);
        await open.get(i).read(b, 0, len, off);
        parts.push(b);
      }
      const body = new Blob(parts);
      let r;
      do { r = await from.api(`push?tid=${tid}&n=${c.n}&lane=${lane}`, body); if (r.status === 'retry') from.retries = (from.retries || 0) + 1; } while (r.status === 'retry');
      c = r;
    }
    for (const h of open.values()) await h.close();
  }));
  return { tid, finished };
}
const over = (t) => ['done', 'failed', 'cancelled'].includes(t.state);

async function same(srcTree, dstDir) {
  const got = walk(dstDir);
  assert.deepEqual(got.files.map((f) => f.path).sort(), srcTree.files.map((f) => f.path).sort());
  assert.deepEqual(got.dirs.sort(), [...srcTree.dirs].sort());
  const by = new Map(got.files.map((f) => [f.path, f]));
  for (const f of srcTree.files) {
    const g = by.get(f.path);
    assert.equal(g.size, f.size); assert.equal(g.mtime, f.mtime, 'date of ' + f.path);
    assert.equal(await hash(g.full), await hash(f.full), f.path);
  }
}

// Sits between the two apps so connections can be cut.
function proxy(port, to) {
  const socks = new Set(); let refuse = false;
  net.createServer((a) => {
    if (refuse) { a.destroy(); return; }
    const b = net.connect(to, '127.0.0.1');
    for (const s of [a, b]) { socks.add(s); s.on('error', () => {}); s.on('close', () => { socks.delete(s); a.destroy(); b.destroy(); }); }
    a.pipe(b); b.pipe(a);
  }).listen(port, '127.0.0.1').unref();
  return { cut(ms) { refuse = true; for (const s of socks) s.destroy(); setTimeout(() => { refuse = false; }, ms); return socks.size; } };
}

function stranger(port) {
  const key = path.join(root, 'x.key'), crt = path.join(root, 'x.crt');
  if (!fs.existsSync(key)) execFileSync('C:/Program Files/Git/usr/bin/openssl.exe', ['req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-keyout', key, '-out', crt, '-days', '2', '-subj', '/CN=x'], { stdio: 'ignore', env: { ...process.env, MSYS_NO_PATHCONV: '1' } });
  return new Promise((ok, no) => {
    const s = tls.connect({ host: '127.0.0.1', port, key: fs.readFileSync(key), cert: fs.readFileSync(crt), rejectUnauthorized: false }, () => {
      let buf = Buffer.alloc(0), closed = false; const waiting = [];
      const pump = () => { while (waiting.length) { if (buf.length >= 4 && buf.length >= 4 + buf.readInt32LE(0)) { const n = buf.readInt32LE(0); const m = JSON.parse(buf.subarray(4, 4 + n)); buf = buf.subarray(4 + n); waiting.shift()(m); } else if (closed) waiting.shift()(null); else return; } };
      s.on('data', (d) => { buf = Buffer.concat([buf, d]); pump(); }); s.on('close', () => { closed = true; pump(); });
      ok({ s, send(o) { const b = Buffer.from(JSON.stringify(o)), h = Buffer.alloc(4); h.writeInt32LE(b.length); s.write(Buffer.concat([h, b])); }, read: () => new Promise((r) => { waiting.push(r); pump(); }) });
    });
    s.on('error', no);
  });
}

// A second drive letter for a folder: the app sees another drive, so it has to copy.
const DRIVE = ['T:', 'U:', 'V:', 'W:', 'X:', 'Y:'].find((d) => !fs.existsSync(d + '\\'));
const names = (d) => fs.readdirSync(d).sort();
const film = (dir, name, bytes) => { fs.mkdirSync(path.dirname(path.join(dir, name)), { recursive: true }); fs.writeFileSync(path.join(dir, name), typeof bytes === 'number' ? crypto.randomBytes(bytes) : bytes); };

async function main() {
  const ok = (s) => console.log('ok   ' + s);
  const a = await start('a', 48201, 47901), b = await start('b', 48202, 47921);
  assert.equal((await fetch(a.url + '/api/state')).status, 403); ok('the page API refuses callers without the key');
  const dir = (n) => { const d = path.join(root, n); fs.mkdirSync(d); return d; };
  const movies = dir('Movies'), tv = dir('TV'), inbox = dir('Downloads'), secret = dir('Secret'), far = dir('far');
  film(secret, 'private.txt', 'private');
  const peerB = (await a.api('connect', { address: '127.0.0.1:48202' })).id;

  // Pairing.
  assert.equal((await a.api('folders', { peer: peerB })).need, 'pair');
  assert.match((await a.api('pair', { peer: peerB })).error, /Add a folder/); ok('a PC without folders cannot be connected to');
  for (const [p, kind] of [[movies, 'library'], [tv, 'library'], [inbox, 'inbox']]) assert.equal((await b.api('addfolder', { path: p, kind })).error, undefined);
  assert.match((await b.api('addfolder', { path: 'C:\\', kind: 'inbox' })).error, /whole system drive/);
  assert.match((await b.api('addfolder', { path: process.env.WINDIR + '\\System32', kind: 'inbox' })).error, /Windows itself/);
  assert.match((await b.api('addfolder', { path: movies.toUpperCase(), kind: 'inbox' })).error, /already/); ok('the system drive, Windows and repeated folders cannot be added');
  // Picking the main Plex folder.
  const plex = dir('Plex'); for (const n of ['Movies', 'TV Shows', 'Metadata']) fs.mkdirSync(path.join(plex, n)); fs.mkdirSync(path.join(plex, 'Movies', 'Film'));
  const added = async () => (await b.api('state')).folders.filter((f) => f.path.startsWith(plex)).map((f) => f.name);
  await b.api('addfolder', { path: path.join(plex, 'Movies'), kind: 'library' }); assert.deepEqual(await added(), ['Movies']);
  await b.api('addfolder', { path: plex, kind: 'library' }); assert.deepEqual(await added(), ['Movies', 'TV Shows']);
  assert.match((await b.api('addfolder', { path: plex, kind: 'library' })).error, /already/);
  for (const f of (await b.api('state')).folders.filter((f) => f.path.startsWith(plex))) await b.api('removefolder', { id: f.id });
  ok('picking the main Plex folder adds the libraries inside it, each once');
  const asking = async (x) => { for (let i = 0; i < 100; i++) { const p = (await x.api('state')).pairings[0]; if (p) return p; await wait(50); } throw new Error('no pairing\n' + x.log); };
  const pair = async (yesA, yesB, firstA) => {
    const end = a.api('pair', { peer: peerB }), pa = await asking(a), pb = await asking(b);
    assert.equal(pa.code, pb.code); assert.match(pa.code, /^\d{3} \d{3}$/);
    const sayA = () => a.api('pairanswer', { id: pa.id, yes: yesA }), sayB = () => b.api('pairanswer', { id: pb.id, yes: yesB });
    if (firstA) { await sayA(); await wait(400); assert.equal((await a.api('state')).peers[0].paired, false); if (yesA) await sayB(); } else { await sayB(); await wait(400); if (yesB) await sayA(); }
    const r = await end; for (let i = 0; i < 40 && ((await b.api('state')).pairings.length || (await a.api('state')).pairings.length); i++) await wait(100);
    assert.deepEqual([(await a.api('state')).pairings, (await b.api('state')).pairings], [[], []]);
    return { r, code: pa.code };
  };
  const p1 = await pair(true, false, false); assert.match(p1.r.error, /said no/); assert.equal((await b.api('state')).allowed.length, 0);
  await pair(false, true, true); assert.equal((await b.api('state')).allowed.length, 0); assert.equal((await a.api('folders', { peer: peerB })).need, 'pair'); ok('no from either side means no');
  const p2 = await pair(true, true, true); assert.equal(p2.r.error, undefined, p2.r.error); assert.notEqual(p1.code, p2.code);
  const shared = await a.api('folders', { peer: peerB });
  assert.deepEqual(shared.folders.map((f) => [f.name, f.kind]), [['Movies', 'library'], ['TV', 'library'], ['Downloads', 'inbox']]);
  assert(!JSON.stringify(shared).includes('canoe-shelf-test')); ok('both see the same code, and yes on both opens the folders, without their full paths');
  const [M, T, D] = shared.folders.map((f) => f.id);

  // Sending.
  const src = dir('src');
  film(src, 'Film ünï 日本 (2020)/film.mkv', 20 * 1024 * 1024 + 7); film(src, 'Film ünï 日本 (2020)/subs/en.srt', 'hello'); film(src, 'Film ünï 日本 (2020)/empty.nfo', '');
  fs.mkdirSync(path.join(src, 'Film ünï 日本 (2020)/empty folder'));
  for (let i = 0; i < 400; i++) film(src, 'Film ünï 日本 (2020)/many/' + i + '.bin', i * 7);
  fs.utimesSync(path.join(src, 'Film ünï 日本 (2020)/film.mkv'), 1.55e9, 1.55e9);
  const tree = walk(src);
  let r = await send(a, peerB, M, tree); await r.finished; let t = await a.until(r.tid, over); assert.equal(t.state, 'done', JSON.stringify(t));
  await same(tree, movies); ok('a folder with odd names, empty files and dates arrives intact in Movies');
  const ep = dir('ep'); film(ep, 'Show/Season 1/e2.mkv', 'two'); film(ep, 'Show/Season 1/e1.mkv', 'other one'); film(tv, 'Show/Season 1/e1.mkv', 'one');
  r = await send(a, peerB, T, walk(ep)); await r.finished; assert.equal((await a.until(r.tid, over)).state, 'done');
  assert.deepEqual(names(tv), ['Show']); assert.deepEqual(names(path.join(tv, 'Show/Season 1')), ['e1 (2).mkv', 'e1.mkv', 'e2.mkv']);
  assert.equal(fs.readFileSync(path.join(tv, 'Show/Season 1/e1.mkv'), 'utf8'), 'one'); ok('new episodes join the season that is there, and nothing is replaced');
  r = await send(a, peerB, D, walk(ep)); await r.finished; assert.equal((await a.until(r.tid, over)).state, 'failed'); ok('files can be sent to Plex folders only');

  const bigDir = dir('big'), big = path.join(bigDir, 'big.mkv'), fd = fs.openSync(big, 'w'), block = crypto.randomBytes(16 * 1024 * 1024);
  for (let n = 0; n < BIG; n += block.length) { block.writeDoubleLE(n, 0); fs.writeSync(fd, block); } fs.closeSync(fd);
  const px = proxy(48203, 48202);
  for (const [who, name] of [[a, 'sender'], [b, 'receiver']]) {
    r = await send(a, peerB, M, walk(bigDir)); await a.until(r.tid, (x) => x.moved > 5e6 || over(x)); await who.api('cancel', { tid: r.tid }); await r.finished;
    assert.equal((await a.until(r.tid, over)).state, 'cancelled'); assert.equal((await b.until(r.tid, over)).state, 'cancelled'); await wait(500);
    assert(!fs.existsSync(path.join(movies, 'big.mkv')) && !fs.existsSync(path.join(movies, '.canoe-incoming'))); ok('stopping from the ' + name + ' leaves nothing behind');
  }

  // Listing and moving on the other PC.
  film(inbox, 'Another Film (2021)/film.mkv', 3e6); film(inbox, 'loose.mkv', 1e6); film(inbox, 'half.mkv.part', 10); film(inbox, 'Pack/a.mkv.!qB', 10); film(inbox, 'open.mkv', 10);
  const nested = path.join(inbox, 'Plex inside'); fs.mkdirSync(nested); await b.api('addfolder', { path: nested, kind: 'library' });
  fs.symlinkSync(secret, path.join(inbox, 'link out'), 'junction');
  film(inbox, 'With link/x.mkv', 10); fs.symlinkSync(secret, path.join(inbox, 'With link/out'), 'junction');
  const writer = spawn('powershell', ['-NoProfile', '-Command', `$f=[IO.File]::Open('${path.join(inbox, 'open.mkv')}','Open','ReadWrite','ReadWrite'); 'open'; Start-Sleep 60`]); kids.push(writer);
  await new Promise((go) => writer.stdout.once('data', go));
  const list = async (x, folder, peer = peerB) => Object.fromEntries((await x.api('list', { peer, folder })).items.map((i) => [i.name, i]));
  let l = await list(a, D);
  assert.deepEqual(Object.keys(l).sort(), ['Another Film (2021)', 'Pack', 'With link', 'half.mkv.part', 'loose.mkv', 'open.mkv']);
  assert.deepEqual(['Another Film (2021)', 'Pack', 'half.mkv.part', 'loose.mkv', 'open.mkv'].map((n) => l[n].busy), [false, true, true, false, true]);
  assert.equal(l['Another Film (2021)'].size, 3e6); ok('the downloads list shows sizes, marks unfinished files, and leaves out links and folders on the list');
  const mv = (x, list, to, peer = peerB, from = D) => x.api('move', { peer, from, names: list, to, where: 'x' });
  for (const [n, why] of [['half.mkv.part', /still downloading/], ['Pack', /still downloading/], ['open.mkv', /still downloading/], ['With link', /link/], ['link out', /no longer there/], ['..\\Secret', /no longer there/], ['../Secret', /no longer there/], ['Plex inside', /no longer there/], ['.', /no longer there/], ['', /no longer there/]])
    assert.match((await mv(a, [n], M)).error, why, n);
  assert.match((await mv(a, ['loose.mkv'], D)).error, /no longer shared/); assert.match((await mv(a, ['x'], T, peerB, M)).error, /no longer shared/);
  assert(fs.existsSync(path.join(secret, 'private.txt'))); ok('unfinished files, links and names outside the folder are not moved');
  film(movies, 'loose.mkv', 'was here');
  const h = await hash(path.join(inbox, 'loose.mkv')); r = await mv(a, ['Another Film (2021)', 'loose.mkv'], M); assert.equal(r.error, undefined, r.error); t = await a.until(r.tid, over); assert.equal(t.state, 'done', JSON.stringify(t));
  assert.equal(fs.readFileSync(path.join(movies, 'loose.mkv'), 'utf8'), 'was here'); assert.equal(await hash(path.join(movies, 'loose (2).mkv')), h);
  assert.equal(fs.statSync(path.join(movies, 'Another Film (2021)/film.mkv')).size, 3e6); assert(!fs.existsSync(path.join(inbox, 'loose.mkv')) && !fs.existsSync(path.join(inbox, 'Another Film (2021)'))); ok('downloads on the other PC move to Movies, keeping what was there');

  // To another drive.
  execFileSync('subst', [DRIVE, far]); await b.api('addfolder', { path: DRIVE + '\\', kind: 'library' });
  const F = (await a.api('folders', { peer: peerB })).folders.find((f) => f.kind === 'library' && ![M, T].includes(f.id) && f.name !== 'Plex inside').id;
  film(inbox, 'Film/a.mkv', 9e6); film(inbox, 'Film/sub/b.srt', 'b'); fs.utimesSync(path.join(inbox, 'Film/a.mkv'), 1.5e9, 1.5e9); fs.chmodSync(path.join(inbox, 'Film/sub/b.srt'), 0o444);
  const before = walk(path.join(inbox, 'Film')), sums = await Promise.all(before.files.map((f) => hash(f.full)));
  r = await mv(a, ['Film'], F); t = await a.until(r.tid, over); assert.equal(t.state, 'done', JSON.stringify(t)); assert.equal(t.error, '');
  const after = walk(path.join(far, 'Film')); assert.deepEqual(after.files.map((f) => [f.path, f.size, f.mtime]), before.files.map((f) => [f.path, f.size, f.mtime])); assert.deepEqual(await Promise.all(after.files.map((f) => hash(f.full))), sums);
  assert(!fs.existsSync(path.join(inbox, 'Film'))); assert.deepEqual(names(far), ['Film']); ok('a move to another drive copies, checks, then removes the original');
  fs.copyFileSync(big, path.join(inbox, 'big.mkv')); r = await mv(a, ['big.mkv'], F); await a.api('cancel', { tid: r.tid }); t = await a.until(r.tid, over);
  if (t.state === 'cancelled') { await wait(500); assert.equal(fs.statSync(path.join(inbox, 'big.mkv')).size, BIG); assert.deepEqual(names(far), ['Film']); ok('stopping that move keeps the original and leaves no half copy'); }
  else throw new Error('the copy was too quick to stop, use a bigger size: node test/run.js 256');
  // On the PC itself.
  r = await mv(b, ['big.mkv'], T, 'me'); assert.equal(r.error, undefined, r.error); assert.equal((await b.until(r.tid, over)).state, 'done'); assert(fs.existsSync(path.join(tv, 'big.mkv'))); ok('the same works on the Plex PC itself');

  // Wi-Fi that drops out in the middle.
  const c = await start('c', 48204, 47941); assert.equal((await c.api('connect', { address: '127.0.0.1:48203' })).id, peerB);
  const end = c.api('pair', { peer: peerB }), pc = await asking(c), pb = await asking(b); await b.api('pairanswer', { id: pb.id, yes: true }); await c.api('pairanswer', { id: pc.id, yes: true }); assert.equal((await end).error, undefined);
  r = await send(c, peerB, M, walk(bigDir)); await c.until(r.tid, (x) => x.moved > BIG * 0.2 || over(x)); assert(px.cut(1500) > 0);
  await r.finished; t = await c.until(r.tid, over); assert.equal(t.state, 'done', JSON.stringify(t)); assert.equal(await hash(path.join(movies, 'big.mkv')), await hash(big)); ok(`a dropped connection: carried on (${c.retries || 0} chunks resent) and the file is intact`);

  // Strangers, and PCs that are no longer allowed.
  const tid = () => crypto.randomBytes(16).toString('hex');
  for (const m of [{ op: 'folders' }, { op: 'list', folder: D }, { op: 'move', from: D, names: ['Pack'], to: M }, { op: 'offer', tid: tid(), title: 'x', count: 1, bytes: 4, folder: M }, { op: 'data', tid: r.tid }, { op: 'done', tid: r.tid }, { op: 'cancel', tid: r.tid }, { op: 'job', job: 'x' }, { op: 'stopmove', job: 'x' }]) {
    const x = await stranger(48202); x.send({ v: 1, ...m }); const q = await x.read(); assert.equal(q.ok, false, m.op); assert.equal(q.need, 'pair', m.op); assert.equal(q.items || q.folders, undefined);
  }
  ok('a PC that was not allowed gets nothing at all');
  let x = await stranger(48202); x.send({ op: 'pair', v: 1, name: 'x', port: 0, commit: 'a'.repeat(64) }); assert.equal((await x.read()).ok, true); x.send({ nonce: 'b'.repeat(64) }); assert.equal(await x.read(), null); assert.deepEqual((await b.api('state')).pairings, []); ok('a PC that changes its number after seeing ours is dropped');
  x = await stranger(48202); x.send({ op: 'folders', v: 99 }); assert.match((await x.read()).error, /different versions/);
  // A PC that is allowed but sends bad paths: a allows itself this by using the app's own API.
  const count = walk(movies).files.length;
  for (const bad of ['../evil.txt', '..\\evil.txt', 'C:/evil.txt', '/evil.txt', 'a/../../evil.txt', 'x:stream', 'con.txt', 'a//b', 'dot.', '']) {
    const { tid: q } = await a.api('send', { peer: peerB, folder: M, where: 'x', dirs: [], files: [[bad, 4, 0]] }); assert.equal((await a.until(q, over)).state, 'failed', bad);
  }
  assert.equal(walk(movies).files.length, count); assert(!fs.existsSync(path.join(root, 'evil.txt'))); ok('paths that climb out and reserved names are refused, even from an allowed PC');
  r = await send(a, peerB, T, walk(bigDir)); await a.until(r.tid, (q) => q.moved > 5e6 || over(q)); const idA = (await b.api('state')).transfers.find((q) => q.tid === r.tid).peerId;
  await b.api('revoke', { id: idA }); await r.finished; assert.notEqual((await a.until(r.tid, over)).state, 'done'); assert.equal((await a.api('folders', { peer: peerB })).need, 'pair'); await wait(500); assert(!fs.existsSync(path.join(tv, '.canoe-incoming')) && !fs.existsSync(path.join(tv, 'big (2).mkv'))); ok('taking the permission back stops a transfer at once');

  // Starting over until the codes match.
  const vain = async () => { const q = await stranger(48202); q.send({ op: 'pair', v: 1, name: 'x', port: 0, commit: 'a'.repeat(64) }); const z = await q.read(); q.s.destroy(); return z; };
  await pair(true, false, false); for (let i = 0; i < 4; i++) assert.equal((await vain()).ok, true);
  await pair(true, false, false); for (let i = 0; i < 5; i++) assert.equal((await vain()).ok, true); ok('an answer from a person starts the count again');
  for (let i = 0; i < 5; i++) { const z = await vain(); assert.equal(z.ok, false); assert.equal(z.nonce, undefined); assert.match(z.error, /Too many tries/); }
  assert.match((await a.api('pair', { peer: peerB })).error, /Too many tries/); assert.deepEqual((await b.api('state')).pairings, []); ok('starting over until the codes match is cut off after five tries');
  assert.equal((await c.api('folders', { peer: peerB })).error, undefined); ok('and a PC that was connected before notices nothing');

  await b.api('removefolder', { id: M }); assert(fs.existsSync(path.join(movies, 'big.mkv'))); ok('taking a folder off the list leaves its files alone');
}

main().then(() => { console.log('all passed'); return 0; }, (e) => { console.error('FAILED', e); return 1; }).then(async (code) => {
  for (const k of kids) k.kill();
  await wait(500);
  try { execFileSync('subst', [DRIVE, '/D'], { stdio: 'ignore' }); } catch (e) { }
  try { fs.rmSync('\\\\?\\' + root, { recursive: true, force: true }); } catch (e) { console.log('left behind: ' + root); }
  process.exit(code);
});
