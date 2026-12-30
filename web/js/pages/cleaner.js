// Cleaner: scan, tick, review the exact list, clean. Nothing is removed before the review sheet's button is pressed.
import { h, fill, $, api, on, size, num, count, pct, percent, ago, dateShort, when, seconds } from '../core.js';
import { button, iconButton, link, checkbox, icon, mark, meter, note, sheet, top, waiting, failed, toast, figure, hasTip, bars, problem } from '../ui.js';

const GROUPS = [
  { id: 'safe', title: 'Safe To Delete', text: 'Already ticked. These are copies and leftovers that apps make again when they need them.' },
  { id: 'review', title: 'Look Before You Delete', text: 'Not ticked. Open each one, look inside, and tick only what you no longer need.' },
  { id: 'windows', title: 'Windows Files', text: 'Windows asks for your permission before these can be checked.' }
];
// Kept while the owner visits other pages, so a scan or a cleaning goes on and is still there afterwards.
const S = { phase: 'idle', scan: null, found: [], progress: null, picks: new Map(), sizes: new Map(), open: new Set(), result: null, last: null, stop: null, error: null };
let view = null;

on('cleaner.progress', p => { S.progress = p; if (view) view.progress(); });
on('cleaner.category', c => { if (S.phase === 'scanning') { S.found.push(c); if (view) view.found(); } });
on('cleaner.cleaning', p => { S.progress = p; if (view) view.progress(); });

// ---- what is ticked ----
const whole = c => c.action === 'bin' || c.action === 'admin';                  // these go as one, there is nothing to pick inside
const pickOf = c => S.picks.get(c.id) || { all: false, ids: new Set(), except: new Set() };
const ticked = (c, id) => { const p = pickOf(c); return p.all ? !p.except.has(id) : p.ids.has(id); };
const sum = ids => [...ids].reduce((s, id) => s + (S.sizes.get(id) || 0), 0);
function chosen(c) { const p = pickOf(c); return p.all ? { bytes: c.bytes - sum(p.except), count: c.count - p.except.size } : { bytes: sum(p.ids), count: p.ids.size }; }
function tickAll(c, yes) { if (yes) S.picks.set(c.id, { all: true, ids: new Set(), except: new Set() }); else S.picks.delete(c.id); }
function tickOne(c, item, yes) {
  const p = pickOf(c); S.picks.set(c.id, p); S.sizes.set(item.id, item.bytes);
  if (p.all) yes ? p.except.delete(item.id) : p.except.add(item.id); else yes ? p.ids.add(item.id) : p.ids.delete(item.id);
  const n = chosen(c); if (n.count === 0) S.picks.delete(c.id); else if (n.count === c.count) tickAll(c, true);
}
function totals() {
  const t = { delete: 0, recycle: 0, bin: 0, admin: 0, count: 0 };
  for (const c of S.scan ? S.scan.categories : []) { const n = chosen(c); if (!n.count) continue; t[c.action] += n.bytes; t.count += n.count; }
  t.freed = t.delete + t.bin + t.admin; t.all = t.freed + t.recycle; return t;
}
function accept(scan) {
  const first = !S.scan || S.scan.scanId !== scan.scanId; S.scan = scan;
  if (first) { S.picks.clear(); S.sizes.clear(); S.open.clear(); for (const c of scan.categories) if (c.preselected && c.count > 0 && c.isChecked) tickAll(c, true); }
  else for (const id of [...S.picks.keys()]) if (!scan.categories.some(c => c.id === id && c.count > 0)) S.picks.delete(id);
}

export default function (page, app) {
  page.classList.add('with-bar');
  const body = h('div'), bar = h('div', { class: 'bar', hidden: true }); page.parentElement.append(bar);
  const live = {};
  view = { progress() { if (live.progress) live.progress(); }, found() { if (live.found) live.found(); }, draw };
  fill(page, body); draw();

  if (!S.scan && S.phase === 'idle') api('cleaner.state').then(s => { if (S.phase !== 'idle' || S.scan) return; S.last = s.last; if (s.result) accept(s.result); if (view) view.draw(); }).catch(failed);

  // ---- actions ----
  async function scan() {
    const stop = new AbortController(); Object.assign(S, { phase: 'scanning', found: [], progress: null, result: null, error: null, stop }); if (view) view.draw();
    try { accept(await api('cleaner.scan', {}, { signal: stop.signal })); app.badge('cleaner', S.scan.safeBytes > 1e8 ? size(S.scan.safeBytes) : null); }
    catch (e) { if (!e.stopped) S.error = e; }
    S.phase = 'idle'; S.stop = null; app.space(); if (view) view.draw();
  }
  async function review() {
    const picks = [...S.picks].map(([categoryId, p]) => ({ categoryId, all: p.all, ids: [...p.ids], except: [...p.except] }));
    const plan = await api('cleaner.prepare', { scanId: S.scan.scanId, picks }); reviewSheet(plan, () => clean(plan));
  }
  async function clean(plan) {
    const stop = new AbortController(); Object.assign(S, { phase: 'cleaning', progress: null, result: null, error: null, stop }); if (view) view.draw();
    try { S.result = await api('cleaner.clean', { planId: plan.planId }, { signal: stop.signal }); for (const p of plan.parts) S.picks.delete(p.categoryId); }   // the ticks were for what is gone now
    catch (e) { S.error = e; }
    try { const s = await api('cleaner.state'); if (s.result) accept(s.result); app.badge('cleaner', S.scan && S.scan.safeBytes > 1e8 ? size(S.scan.safeBytes) : null); } catch (e) { console.error(e); }
    S.phase = 'idle'; S.stop = null; app.space(); if (view) view.draw();
  }
  async function checkWindows() { const r = await api('cleaner.checkWindows'); if (S.scan && r.scanId === S.scan.scanId) accept(r); if (view) view.draw(); }

  // ---- screens ----
  function draw() {
    live.progress = live.found = null; bar.hidden = true;
    if (S.phase === 'scanning') scanning(); else if (S.phase === 'cleaning') cleaning(); else if (S.scan) results(); else welcome();
  }

  function welcome() {
    fill(body, top('Cleaner', 'Finds files that apps and Windows left behind. A scan only looks. You see every file first, and nothing is deleted until you say so.'),
      S.error && h('div', { style: { marginBottom: '16px' } }, note('warning', S.error.message)),
      h('section', { class: 'card cl-start' }, h('div', { class: 'grow' }, h('h2', null, 'Scan This PC'), h('p', { class: 'soft' }, 'It takes about half a minute. You can keep working.'),
        S.last && h('p', { class: 'small muted' }, `Last scan ${ago(S.last.at).toLowerCase()}: ${size(S.last.safeBytes)} safe to delete, ${size(S.last.reviewBytes)} to look at.`)), button('Start Scan', () => { scan(); }, { kind: 'main', size: 'big', icon: 'search' })),
      h('div', { class: 'grid cols-3 cl-promises' }, [['eye', 'You See It First', 'Every file and folder is listed with its size and age. Open any folder to look inside.'], ['shield', 'Your Own Files Are Safe', 'Projects, documents, photos, videos, passwords and sign-ins are never on the list of safe files.'], ['undo', 'A Way Back', 'Anything that could matter goes to the Recycle Bin, where you can put it back.']].map(([i, t, p]) => h('div', null, icon(i), h('h3', null, t), h('p', { class: 'soft small' }, p)))));
  }

  function scanning() {
    const total = h('span', { class: 'figure' }), bar = h('div'), what = h('p', { class: 'soft' }), list = h('ul', { class: 'rows' });
    live.found = () => { const sorted = [...S.found].filter(c => c.count + c.blockedCount > 0).sort((a, b) => b.bytes - a.bytes); fill(total, size(sorted.reduce((s, c) => s + c.bytes, 0))); fill(list, sorted.map(c => h('li', null, h('span', { class: 'grow strong' }, c.title), h('span', { class: 'muted small' }, count(c.count, 'Item')), h('span', { class: 'num strong cl-size' }, size(c.bytes))))); list.parentElement.hidden = !sorted.length; };
    live.progress = () => { const p = S.progress; fill(bar, meter(p ? percent(p.done, p.total) : 0, { busy: !p, label: 'Scan Progress' })); what.textContent = p ? `${p.label ? 'Looking at ' + p.label + '. ' : ''}${num(p.files)} files checked in ${seconds(p.seconds || 1).toLowerCase()}.` : 'Starting.'; };
    fill(body, top('Scanning', 'A scan only looks. Nothing is changed or deleted.', button('Stop', () => { S.stop.abort(); }, { icon: 'stop' })),
      h('section', { class: 'card pad cl-progress' }, total, h('p', { class: 'soft' }, 'Found So Far'), bar, what), h('section', { class: 'card', style: { marginTop: '16px' } }, list));
    live.found(); live.progress();
  }

  function cleaning() {
    const done = h('span', { class: 'figure' }), bar = h('div'), what = h('p', { class: 'soft' });
    live.progress = () => { const p = S.progress; fill(done, size(p ? p.doneBytes : 0)); fill(bar, meter(p ? percent(p.doneBytes, p.totalBytes) : 0, { busy: !p, label: 'Cleaning Progress' })); what.textContent = p ? `${num(p.files)} files gone, ${num(p.doneItems)} of ${num(p.totalItems)} items checked.` : 'Checking the list one more time.'; };
    fill(body, top('Cleaning', 'Only the items you reviewed. Anything that is open or has changed since the scan is skipped.', button('Stop', () => { S.stop.abort(); }, { icon: 'stop' })), h('section', { class: 'card pad cl-progress' }, done, h('p', { class: 'soft' }, 'Cleaned So Far'), bar, what));
    live.progress();
  }

  function finished(r) {
    const undo = r.recycledCount > 0, freed = r.freedBytes > 0 || r.removedFiles > 0;
    return h('section', { class: 'card cl-done' }, mark(freed || undo ? 'good' : 'info'), h('div', { class: 'grow' }, h('h2', null, r.stopped ? `Stopped After ${size(r.freedBytes)}` : freed ? `${size(r.freedBytes)} Freed` : undo ? 'Moved To The Recycle Bin' : r.historyIds?.length ? 'Windows Cleanup Recorded' : 'Nothing Was Removed'),
      h('p', { class: 'soft' }, `Drive C: had ${size(r.freeBefore)} free and now has ${size(r.freeAfter)}. ${count(r.removedFiles, 'file')} ${r.removedFiles === 1 ? 'was' : 'were'} deleted in ${seconds(r.seconds).toLowerCase()}.`),
      undo && h('p', { class: 'soft' }, `${count(r.recycledCount, 'item')} (${size(r.recycledBytes)}) went to the Recycle Bin. The space comes back when you empty it.`),
      r.messages.map(m => h('p', { class: 'soft' }, m)),
      r.skippedCount > 0 && h('p', null, link(`See What Was Skipped (${num(r.skippedCount)})`, () => sheet({ title: 'Skipped', text: 'These stayed where they are. Most are simply in use.', body: h('ul', { class: 'cl-skipped' }, r.skipped.map(x => h('li', null, h('b', null, x.reason), h('span', { class: 'path selectable' }, x.path)))) })))),
      h('div', { class: 'cl-done-actions' }, undo && button('Open Recycle Bin', () => api('app.openTool', { tool: 'recycle-bin' })), button('See History', () => app.go('history'))), iconButton('close', 'Close', () => { S.result = null; draw(); }));
  }

  function results() {
    const s = S.scan, has = s.categories.some(c => c.count > 0 || c.blockedCount > 0);
    fill(body, top('Cleaner', `Scanned ${when(s.scannedAt).replace(/^(Today|Yesterday)/, m => m.toLowerCase())}. Tick what should go, then review the list.`, button('Scan Again', () => { scan(); }, { icon: 'refresh' })),
      S.error && h('div', { style: { marginBottom: '16px' } }, note('warning', S.error.message)), S.result && finished(S.result), space(),
      !has && h('div', { class: 'card', style: { marginTop: '16px' } }, h('div', { class: 'empty' }, icon('sparkle'), h('h2', null, 'Nothing Left To Clean'), h('p', null, 'Temporary files that apps still use are left alone.'))),
      GROUPS.map(g => group(g, s.categories.filter(c => c.group === g.id))), kept(s.kept));
    summary();
  }

  // The drive before and after, so ticking something shows at once what it gives back.
  function space() {
    const s = S.scan, used = h('i', { class: 'used' }), go = h('i', { class: 'go' }), free = h('i', { class: 'free' }), after = h('b', { class: 'num' }), goText = h('span');
    live.space = () => { const t = totals(), all = s.totalBytes; used.style.flexGrow = all - s.freeBytes - t.freed; go.style.flexGrow = t.freed; go.hidden = !t.freed; free.style.flexGrow = s.freeBytes; after.textContent = size(s.freeBytes + t.freed); goText.textContent = 'Ticked, ' + size(t.freed); };
    return h('section', { class: 'card pad cl-space' }, h('div', { class: 'cl-space-top' }, h('div', null, h('b', { class: 'num' }, size(s.freeBytes)), h('span', { class: 'soft' }, 'Free Now')), icon('right'), h('div', { class: 'after' }, after, h('span', { class: 'soft' }, 'Free After Cleaning'))),
      h('div', { class: 'cl-bar', role: 'img', 'aria-label': 'Drive C Before And After Cleaning' }, used, go, free), h('div', { class: 'cl-legend small soft' }, h('span', null, h('i', { class: 'used' }), 'In Use'), h('span', null, h('i', { class: 'go' }), goText), h('span', null, h('i', { class: 'free' }), 'Free')));
  }

  function group(g, cats) {
    if (!cats.length) return null;
    const pickable = cats.filter(c => c.count > 0 && c.isChecked), unchecked = g.id === 'windows' && cats.some(c => !c.isChecked);
    const all = link('', () => { const yes = !pickable.every(c => pickOf(c).all && !pickOf(c).except.size); pickable.forEach(c => tickAll(c, yes)); refresh(); });
    (live.groups = live.groups || new Map()).set(g.id, () => { all.textContent = pickable.every(c => pickOf(c).all && !pickOf(c).except.size) ? 'Untick All' : 'Tick All'; all.hidden = pickable.length < 2 || g.id !== 'safe'; });
    return h('section', { class: 'section' }, h('header', null, h('h2', null, g.title), h('span', { class: 'num strong' }, size(pickable.reduce((t, c) => t + c.bytes, 0))), h('p', { class: 'grow' }, g.text), all),
      h('div', { class: 'card' }, unchecked && h('div', { class: 'cl-windows' }, icon('shield'), h('div', { class: 'grow' }, h('b', null, 'Check Windows Files Too'), h('p', { class: 'soft small' }, 'Old Windows temporary files, finished updates and crash files. Windows shows its permission window once. This step only looks.')), button('Check Now', checkWindows)), cats.filter(c => c.isChecked && (c.count || c.blockedCount)).map(row)));
  }

  function row(c) {
    const boxed = checkbox('Tick ' + c.title, false, yes => { tickAll(c, yes); refresh(); }, { disabled: !c.count }), amount = h('b', { class: 'num' }), some = h('span', { class: 'small muted' }), items = h('div', { class: 'cl-items', hidden: true });
    const chevron = h('button', { type: 'button', class: 'icon-btn cl-open', 'aria-expanded': 'false', 'aria-label': 'Show What Is In ' + c.title }, icon('down'));
    const el = h('article', { class: 'cl-row', dataset: { id: c.id } }, h('div', { class: 'cl-head', onclick: toggle }, boxed, h('div', { class: 'grow' }, h('h3', null, c.title), h('p', { class: 'soft small' }, c.detail),
      c.blocked.length > 0 && h('p', { class: 'small cl-blocked' }, icon('lock'), `${size(c.blockedBytes)} more is in use now. ${inUse(c.blocked)}`)), h('div', { class: 'cl-amount' }, amount, some), chevron), items);
    const update = () => { const n = chosen(c); boxed.input.checked = n.count > 0 && n.count === c.count; boxed.input.indeterminate = n.count > 0 && n.count < c.count; el.classList.toggle('on', n.count > 0); amount.textContent = size(c.bytes); some.textContent = n.count > 0 && n.count < c.count ? `${num(n.count)} Of ${num(c.count)} Ticked` : count(c.count, 'Item'); for (const f of items.querySelectorAll('[data-item]')) if (f.box) f.box.input.checked = ticked(c, f.dataset.item); };
    (live.rows = live.rows || new Map()).set(c.id, update);
    function toggle(e) { if (e && e.target.closest('.check')) return; const open = items.hidden; items.hidden = !open; chevron.setAttribute('aria-expanded', String(open)); el.classList.toggle('open', open); open ? S.open.add(c.id) : S.open.delete(c.id); if (open && !items.firstChild) load(); }
    async function load() {
      const list = h('ul'), more = h('div', { class: 'cl-more' }); let shown = 0;
      fill(items, h('div', { class: 'cl-effect small' }, h('span', null, icon('check'), c.effect), c.note && h('span', null, icon('eye'), c.note), c.action === 'recycle' && h('span', null, icon('recycle'), 'Goes to the Recycle Bin, so you can put it back.')), list, more); fill(more, waiting('Loading the list'));
      const next = async () => {
        const r = await api('cleaner.items', { categoryId: c.id, offset: shown, limit: 100 }); shown += r.items.length;
        for (const i of r.items) S.sizes.set(i.id, i.bytes);
        list.append(...r.items.map(i => itemRow(c, i))); fill(more, shown < r.total && button(`Show More (${num(r.total - shown)} Left)`, next, { size: 'tiny' })); update();
      };
      try { await next(); } catch (e) { fill(more, problem(e, () => { fill(items); load(); })); }
    }
    if (S.open.has(c.id)) toggle();
    return el;
  }

  function itemRow(c, i) {
    const box = whole(c) ? null : checkbox('Tick ' + i.name, ticked(c, i.id), yes => { tickOne(c, i, yes); refresh(); }, { disabled: !!i.blocked });
    const el = h('li', { dataset: { item: i.id }, class: i.blocked ? 'blocked' : null }, box, h('div', { class: 'grow' }, h('div', { class: 'ellipsis', title: i.path }, i.name), h('div', { class: 'path small', title: i.path }, i.blocked || i.note || i.path)),
      h('span', { class: 'small muted nowrap', title: 'Last Changed' }, i.touchedAt ? dateShort(i.touchedAt) : ''), h('span', { class: 'num cl-size' }, size(i.bytes)),
      c.action !== 'admin' && c.action !== 'bin' && [i.isFolder ? iconButton('eye', 'Look Inside', () => peek(i)) : h('span', { class: 'icon-btn' }), iconButton('open', 'Show In File Explorer', () => api('cleaner.reveal', { id: i.id }).catch(failed))]);
    el.box = box; return el;
  }

  function peek(i) {
    const stop = new AbortController(), inside = h('div', null, waiting('Looking inside'));
    sheet({ title: i.name, text: h('span', { class: 'selectable' }, i.path), body: inside, onclose: () => stop.abort() });
    api('cleaner.peek', { id: i.id }, { signal: stop.signal }).then(r => fill(inside, h('p', { class: 'soft' }, `${count(r.files, 'file')}, ${size(r.bytes)}.`),
      r.types.length > 0 && [h('h3', { class: 'cl-peek' }, 'What Is Inside'), bars(r.types.map(t => ({ title: t.type, value: t.bytes, detail: count(t.files, 'File') })))],
      r.biggest.length > 0 && [h('h3', { class: 'cl-peek' }, 'Biggest Files'), h('ul', { class: 'cl-big' }, r.biggest.map(f => h('li', null, h('div', { class: 'grow' }, h('div', { class: 'ellipsis' }, f.name), h('div', { class: 'path small' }, f.folder)), h('span', { class: 'small muted' }, dateShort(f.modifiedAt)), h('span', { class: 'num cl-size' }, size(f.bytes)))))])).catch(e => { if (!e.stopped) fill(inside, problem(e)); });
  }

  function kept(list) { return list && list.length ? h('section', { class: 'section' }, h('header', null, h('h2', null, 'Left Alone On Purpose'), h('p', null, 'Big, but not leftovers.')), h('div', { class: 'card' }, h('ul', { class: 'rows' }, list.map(k => h('li', null, icon('shield', { class: 'cl-kept' }), h('div', { class: 'grow' }, h('b', null, k.title), h('p', { class: 'soft small' }, k.why)), h('span', { class: 'num strong' }, size(k.bytes))))))) : null; }

  function refresh() { if (live.space) live.space(); if (live.rows) live.rows.forEach(f => f()); if (live.groups) live.groups.forEach(f => f()); summary(); }
  function summary() {
    if (live.space) live.space(); if (live.rows) live.rows.forEach(f => f()); if (live.groups) live.groups.forEach(f => f());
    const t = totals(), what = [t.freed > 0 && size(t.freed) + ' to delete', t.recycle > 0 && size(t.recycle) + ' to the Recycle Bin'].filter(Boolean).join(', '); bar.hidden = S.phase !== 'idle' || !S.scan || t.count === 0;
    fill(bar, h('div', null, h('div', { class: 'grow' }, h('b', { class: 'num cl-total' }, size(t.all) + ' Ticked'), h('p', { class: 'small soft' }, (what && what + '. ') + 'You see the full list before anything happens.')), button('Untick All', () => { S.picks.clear(); refresh(); }, { kind: 'quiet' }), button('Review The List', review, { kind: 'main', size: 'big' })));
  }

  return () => { bar.remove(); view = null; };
}

// What to do about caches that are in use: ["Close Google Chrome First", "In Use Right Now"].
function inUse(blocked) { const close = blocked.filter(b => / First$/.test(b)).map(b => b.replace(/ First$/, '')); return close.length ? close.join('. ') + ', then scan again.' : 'Scan again later.'; }

// The last look. Every item is here, grouped by what happens to it.
function reviewSheet(plan, go) {
  const kinds = [['delete', 'Deleted For Good', 'This cannot be undone.', 'trash'], ['admin', 'Windows Files Deleted', 'This cannot be undone. Windows may ask for permission.', 'shield'], ['bin', 'Recycle Bin Emptied', 'Everything in it now is gone for good.', 'trash'], ['recycle', 'Moved To The Recycle Bin', 'You can put these back. The space is freed when you empty the bin.', 'recycle']];
  const freed = plan.deleteBytes + plan.binBytes + plan.windowsBytes, recycled = plan.recycleBytes, gone = plan.parts.some(p => p.action !== 'recycle'), moved = plan.parts.some(p => p.action === 'recycle');
  const part = p => {
    const list = h('ul', { class: 'cl-plan-items', hidden: true }), arrow = icon('down'); let shown = 0;
    const next = async () => { const r = await api('cleaner.planItems', { planId: plan.planId, categoryId: p.categoryId, offset: shown, limit: 200 }); shown += r.items.length; const last = list.querySelector('.cl-more'); if (last) last.remove(); list.append(...r.items.map(i => h('li', null, h('span', { class: 'path selectable grow', title: i.path }, i.path), h('span', { class: 'num small' }, size(i.bytes))))); if (shown < r.total) list.append(h('li', { class: 'cl-more' }, button(`Show More (${num(r.total - shown)} Left)`, next, { size: 'tiny' }))); };
    const open = h('button', { type: 'button', class: 'cl-plan-part', 'aria-expanded': 'false', onclick: () => { list.hidden = !list.hidden; open.setAttribute('aria-expanded', String(!list.hidden)); if (!list.hidden && !shown) next().catch(failed); } }, h('span', { class: 'grow' }, h('b', null, p.title), h('span', { class: 'small soft' }, p.effect)), h('span', { class: 'right' }, h('b', { class: 'num' }, size(p.bytes)), h('span', { class: 'small muted' }, count(p.count, 'Item'))), arrow);
    return h('div', null, open, list);
  };
  const label = gone && moved ? `Delete ${size(freed)} And Recycle ${size(recycled)}` : gone ? `Delete ${size(freed)} For Good` : `Move ${size(recycled)} To The Recycle Bin`;
  sheet({
    title: 'Review Before Cleaning', text: 'This is everything that will go. Open a group to see each item. Go back to change your ticks.',
    body: h('div', { class: 'cl-plan' }, h('p', { class: 'cl-after' }, h('b', { class: 'num' }, size(plan.freeBytes)), ' free now, ', h('b', { class: 'num' }, size(plan.freeBytes + freed)), ' after.'), plan.warnings.map(w => note('warning', w)),
      kinds.map(([id, title, text, i]) => { const parts = plan.parts.filter(p => p.action === id); return parts.length ? h('section', null, h('header', null, icon(i), h('div', null, h('h3', null, title), h('p', { class: 'small soft' }, text))), parts.map(part)) : null; })),
    footer: close => [button('Go Back', () => close()), button(label, () => { close(); go(); }, { kind: gone ? 'danger' : 'main' })]
  });
}
