// Storage: what fills the drive, a way to walk through the folders, big files, and files that are there twice.
import { h, fill, api, on, size, num, count, pct, percent, dateShort, when, seconds } from '../core.js';
import { button, iconButton, link, checkbox, icon, mark, note, meter, tabs, top, card, waiting, problem, bars, sheet, select, toast, failed, pill } from '../ui.js';

const TABS = [{ id: 'space', title: 'What Uses Space' }, { id: 'folders', title: 'Folders' }, { id: 'large', title: 'Large Files' }, { id: 'copies', title: 'Duplicates' }];
const AREA = { windows: 'settings', programs: 'apps', personal: 'folder', appdata: 'box', temp: 'clock', ai: 'sparkle', hibernation: 'power', other: 'dots' };
const TYPE = { Videos: 'film', Pictures: 'image', Music: 'music', Documents: 'file', Archives: 'box', Installers: 'download', 'Code And Projects': 'code', 'Apps And Libraries': 'apps', Other: 'dots' };
// Kept while the owner visits other pages.
const S = { scan: null, phase: 'idle', progress: null, stop: null, error: null, tab: 'space', area: null, path: '', ticks: new Map(), copies: null, copiesProgress: null, filter: { area: 'personal', type: 'all' } };
let view = null;
on('explorer.progress', p => { S.progress = p; if (view && view.progress) view.progress(); });
on('explorer.duplicatesProgress', p => { S.copiesProgress = p; if (view && view.copiesProgress) view.copiesProgress(); });

export default function (page, app, options) {
  page.classList.add('with-bar');
  const body = h('div'), bar = h('div', { class: 'bar', hidden: true }); page.parentElement.append(bar); fill(page, body);
  view = { draw }; if (options.tab) S.tab = options.tab;   // a scan that ends draws on the page that is open then, not on the one that started it
  draw();
  // After a reload the engine may still know the last scan, or still be reading.
  if (!S.scan && S.phase === 'idle') look();
  async function look() {
    let s; try { s = await api('explorer.state'); } catch (e) { return failed(e); }
    if (!s || S.scan || !view) return;
    if (s.result) { S.scan = s.result; S.phase = 'idle'; return draw(); }
    if (s.scanning && !S.stop) { S.phase = 'scanning'; draw(); setTimeout(look, 2000); } else if (S.phase === 'scanning' && !S.stop) { S.phase = 'idle'; draw(); }
  }

  async function scan() {
    S.stop = new AbortController(); S.phase = 'scanning'; S.progress = null; S.error = null; if (view) view.draw();
    try { S.scan = await api('explorer.scan', {}, { signal: S.stop.signal }); S.ticks.clear(); S.copies = null; } catch (e) { if (!e.stopped) S.error = e; }
    S.phase = 'idle'; S.stop = null; if (view) view.draw();
  }

  function draw() {
    view.progress = view.copiesProgress = null; bar.hidden = true;
    if (S.phase === 'scanning') return scanning();
    if (!S.scan) return welcome();
    const s = S.scan, inside = h('div', { class: 'st-tab' }), show = id => { S.tab = id; bar.hidden = true; ({ space, folders, large, copies })[id](inside); };
    fill(body, top('Storage', `${size(s.usedBytes)} of ${size(s.totalBytes)} is in use, in ${num(s.files)} files. Read ${when(s.scannedAt).replace(/^(Today|Yesterday)/, m => m.toLowerCase())}.`, button('Scan Again', () => { scan(); }, { icon: 'refresh', disabled: S.phase === 'copies' })), S.error && note('warning', S.error.message), tabs(TABS, S.tab, show), inside);
    show(S.tab);
  }
  function welcome() { fill(body, top('Storage', 'See what fills this PC, find big files, and find files that are there twice.'), S.error && h('div', { style: { marginBottom: '16px' } }, note('warning', S.error.message)),
    h('section', { class: 'card cl-start' }, h('div', { class: 'grow' }, h('h2', null, 'Scan The Whole Drive'), h('p', { class: 'soft' }, 'It reads the names and sizes of all files, about two million of them. That takes one to two minutes, and it changes nothing.')), button('Start Scan', () => { scan(); }, { kind: 'main', size: 'big', icon: 'search' }))); }
  function scanning() {
    const total = h('span', { class: 'figure' }), line = h('div'), what = h('p', { class: 'soft' });
    view.progress = () => { const p = S.progress; fill(total, size(p ? p.bytes : 0)); fill(line, meter(p && p.usedBytes ? percent(p.bytes, p.usedBytes) : 0, { busy: !p, label: 'Scan Progress' })); what.textContent = p ? `${num(p.files)} files in ${num(p.folders)} folders.` : 'Starting.'; };
    fill(body, top('Scanning The Drive', 'You can keep working, or open another page. The scan goes on.', S.stop && button('Stop', () => { S.stop.abort(); }, { icon: 'stop' })), h('section', { class: 'card pad cl-progress' }, total, h('p', { class: 'soft' }, 'Read So Far'), line, what)); view.progress();
  }

  // ---- what uses space ----
  function space(el) {
    const s = S.scan, chosen = s.areas.find(a => a.id === S.area) || [...s.areas].sort((a, b) => b.bytes - a.bytes)[0], detail = h('div');
    const areas = [...s.areas].sort((a, b) => b.bytes - a.bytes);
    const show = a => {
      S.area = a.id; for (const b of list.querySelectorAll('button')) b.setAttribute('aria-pressed', String(b.dataset.id === a.id));
      fill(detail, h('div', { class: 'st-detail' }, h('div', { class: 'st-detail-top' }, icon(AREA[a.id] || 'folder'), h('h2', null, a.title), h('b', { class: 'num' }, size(a.bytes))), h('p', { class: 'soft' }, a.detail),
        a.places && a.places.length ? bars(a.places.map(p => ({ title: p.name, value: p.bytes, onclick: () => open(p.path) }))) : null,
        h('div', { class: 'st-actions' }, a.id === 'temp' && button('Open Cleaner', () => app.go('cleaner'), { kind: 'main' }), a.id === 'programs' && button('Open Apps', () => app.go('apps')), a.id === 'personal' && button('Find Large Files', () => { S.filter = { area: 'personal', type: 'all' }; S.tab = 'large'; draw(); }), a.path && button('Open In Folders', () => open(a.path)))));
    };
    const list = bars(areas.map(a => ({ title: a.title, value: a.bytes, icon: AREA[a.id], onclick: () => show(a) }))); [...list.querySelectorAll('button')].forEach((b, i) => { b.dataset.id = areas[i].id; });
    fill(el, h('div', { class: 'grid cols-2' }, card('By Place', list), h('section', { class: 'card pad' }, detail)),
      h('div', { style: { marginTop: '16px' } }, card('By Kind Of File', h('div', { class: 'st-kinds' }, bars([...s.types].sort((a, b) => b.bytes - a.bytes).map(t => ({ title: t.title, value: t.bytes, icon: TYPE[t.title], detail: count(t.files, 'File') })))))),
      s.unseenBytes > 1e9 && h('p', { class: 'small muted', style: { marginTop: '12px' } }, `${size(s.unseenBytes)} more is used by Windows itself in places that no app may read, such as restore points.`));
    show(chosen);
  }
  function open(path) { S.path = path; S.tab = 'folders'; draw(); }

  // ---- folders ----
  function folders(el) {
    const go = async path => {
      S.path = path; let f; try { f = await api('explorer.folder', { path }); } catch (e) { S.path = ''; if (S.tab === 'folders' && el.isConnected) fill(el, problem(e, () => { fill(el, waiting('Opening the folder')); go(''); })); return; }
      if (S.tab !== 'folders' || !el.isConnected) return;
      const parts = f.path.replace(/\\$/, '').split('\\'), crumbs = parts.map((p, i) => ({ name: p, path: i === 0 ? p + '\\' : parts.slice(0, i + 1).join('\\') }));
      fill(el, h('section', { class: 'card' }, h('div', { class: 'st-crumbs' }, f.parent && iconButton('left', 'One Folder Up', () => go(f.parent)), h('nav', { class: 'grow', 'aria-label': 'Folder' }, crumbs.map((c, i) => [i > 0 && icon('right'), i === crumbs.length - 1 ? h('b', null, c.name) : link(c.name, () => go(c.path))])), h('b', { class: 'num' }, size(f.bytes)), iconButton('open', 'Show In File Explorer', () => api('explorer.reveal', { path: f.path }).catch(failed))),
        h('ul', { class: 'st-folders' }, f.children.length === 0 && h('li', { class: 'muted' }, 'This folder is empty.'), f.children.map(c => { const open = c.kind === 'folder'; const inner = [icon(open ? 'folder' : c.kind === 'denied' ? 'lock' : c.kind === 'link' ? 'open' : 'file'), h('span', { class: 'grow' }, h('span', { class: 'ellipsis' }, c.kind === 'files' && !c.single ? c.name || 'Files In This Folder' : c.name), h('span', { class: 'small muted' }, c.kind === 'denied' ? 'Windows does not let apps look in here' : c.kind === 'link' ? 'A link to another folder' : c.kind === 'cloud' ? 'Stored online' : count(c.files, 'File'))), h('span', { class: 'st-share' }, h('i', { style: { width: Math.max(c.bytes > 0 ? .8 : 0, percent(c.bytes, f.bytes)) + '%' } })), h('span', { class: 'num strong cl-size' }, c.kind === 'denied' ? '' : size(c.bytes)), open ? icon('right', { class: 'go' }) : h('span', { class: 'go' })]; return h('li', null, open ? h('button', { type: 'button', onclick: () => go(c.path) }, inner) : h('div', null, inner)); }),
          f.moreCount > 0 && h('li', null, h('div', { class: 'muted small' }, `${num(f.moreCount)} smaller items, ${size(f.moreBytes)} together.`)))));
    };
    fill(el, waiting('Opening the folder')); go(S.path || '');
  }

  // ---- ticking files for the Recycle Bin ----
  function summary(source, again) {
    const t = [...S.ticks.values()].filter(x => x.source === source), bytes = t.reduce((s, x) => s + x.bytes, 0); bar.hidden = !t.length;
    fill(bar, h('div', null, h('div', { class: 'grow' }, h('b', { class: 'num cl-total' }, `${count(t.length, 'File')} Ticked, ${size(bytes)}`), h('p', { class: 'small soft' }, 'They go to the Recycle Bin. The space is freed when you empty it.')), button('Untick All', () => { for (const x of t) S.ticks.delete(x.id); again(); }, { kind: 'quiet' }), button('Review The List', () => review(source, t, bytes, again), { kind: 'main', size: 'big' })));
  }
  function review(source, list, bytes, again) {
    const state = h('p', { class: 'small soft grow', role: 'status' }); let back;
    const l = sheet({
      title: 'Move These To The Recycle Bin', text: 'Nothing is deleted for good. You can put them back from History or from the Recycle Bin, as long as the bin is not emptied.',
      body: h('ul', { class: 'cl-plan-items st-review' }, list.map(x => h('li', null, h('span', { class: 'path selectable grow', title: x.path }, x.path), h('span', { class: 'num small' }, size(x.bytes))))),
      footer: close => [state, back = button('Go Back', () => close()), button(`Move ${count(list.length, 'File')}, ${size(bytes)}`, async () => {
        // The list stays open and cannot be closed until all of it is done.
        const end = on('explorer.recycleProgress', p => { state.textContent = p.stage + (p.done > 0 ? `, ${num(p.done)} Of ${num(p.total)}` : ''); }); l.veil.locked = back.disabled = true; state.textContent = 'Checking and moving. Big files can take a few minutes.'; let r;
        try { r = await api('explorer.recycle', { ids: list.map(x => x.id), source }); } finally { end(); l.veil.locked = back.disabled = false; state.textContent = ''; }
        close(); for (const x of list) S.ticks.delete(x.id);
        toast(r.removedCount ? 'good' : 'warning', r.removedCount ? `${count(r.removedCount, 'file')} (${size(r.removedBytes)}) moved to the Recycle Bin.${r.skipped.length ? ` ${num(r.skipped.length)} stayed: ${r.skipped[0].reason}.` : ''}` : `Nothing was moved. ${r.skipped.length ? r.skipped[0].reason + '.' : ''}`, r.historyId && { label: 'Undo', run: async () => { try { toast('info', (await api('history.undo', { id: r.historyId })).note || 'Put back.'); } catch (e) { failed(e); } app.space(); again(true); } });
        app.space(); again(true);
      }, { kind: 'main' })]
    });
  }
  function where(f) { return h('div', { class: 'path small', title: f.path }, f.folder); }

  // ---- large files ----
  async function large(el) {
    fill(el, waiting('Finding large files')); let r; try { r = await api('explorer.largeFiles', { area: S.filter.area, minBytes: 104857600, limit: 300 }); } catch (e) { return fill(el, problem(e, () => large(el))); }
    if (S.tab !== 'large' || !el.isConnected) return;
    const list = h('ul', { class: 'st-files' }), types = [...new Set(r.files.map(f => f.type))].sort();
    const paint = () => { const files = r.files.filter(f => S.filter.type === 'all' || f.type === S.filter.type); fill(list, files.length ? files.map(f => h('li', { class: f.blocked ? 'blocked' : null }, checkbox('Tick ' + f.name, S.ticks.has(f.id), yes => { yes ? S.ticks.set(f.id, { ...f, source: 'large' }) : S.ticks.delete(f.id); summary('large', again); }, { disabled: !!f.blocked }), icon(TYPE[f.type] || 'file'), h('div', { class: 'grow' }, h('div', { class: 'ellipsis', title: f.name }, f.name), where(f)), f.blocked && h('span', { class: 'st-lock small' }, icon('lock'), f.blocked), h('span', { class: 'small muted nowrap' }, dateShort(f.modifiedAt)), h('span', { class: 'num strong cl-size' }, size(f.bytes)), iconButton('open', 'Show In File Explorer', () => api('explorer.reveal', { id: f.id }).catch(failed)))) : h('li', { class: 'muted' }, 'No files over 100 MB here.')); summary('large', again); };
    const again = fresh => fresh ? large(el) : paint();
    fill(el, h('div', { class: 'st-filter' }, select('Where', [{ id: 'personal', title: 'Your Files' }, { id: 'all', title: 'Whole Drive' }], S.filter.area, v => { S.filter = { area: v, type: 'all' }; large(el); }), select('Kind', [{ id: 'all', title: 'All Kinds' }, ...types.map(t => ({ id: t, title: t }))], S.filter.type, v => { S.filter.type = v; paint(); }), h('span', { class: 'soft small' }, `${count(r.total, 'file')} over 100 MB, ${size(r.totalBytes)} together. Files that a project still uses are locked.`)), h('section', { class: 'card' }, list)); paint();
  }

  // ---- duplicates ----
  function copies(el) {
    const again = fresh => { if (!fresh) return copies(el); api('explorer.duplicates', { cached: true }).then(r => { S.copies = r; if (S.tab === 'copies' && el.isConnected) copies(el); }).catch(failed); };
    if (S.phase === 'copies') {
      const line = h('div'), what = h('p', { class: 'soft' }); view.copiesProgress = () => { const p = S.copiesProgress; fill(line, meter(p && p.total ? percent(p.done, p.total) : 0, { busy: !p || !p.total, label: 'Progress' })); what.textContent = p ? `${p.stage}. ${size(p.bytes)} compared.` : 'Starting.'; };
      fill(el, h('section', { class: 'card pad cl-progress' }, h('h2', null, 'Comparing Your Files'), line, what, button('Stop', () => { S.stop.abort(); }))); return view.copiesProgress();
    }
    const find = async () => { S.stop = new AbortController(); S.phase = 'copies'; S.copiesProgress = null; if (view) view.draw(); try { S.copies = await api('explorer.duplicates', {}, { signal: S.stop.signal }); for (const [id, t] of S.ticks) if (t.source === 'duplicates') S.ticks.delete(id); } catch (e) { failed(e); } S.phase = 'idle'; if (view) view.draw(); };
    const r = S.copies; if (!r) return fill(el, h('section', { class: 'card cl-start' }, h('div', { class: 'grow' }, h('h2', null, 'Find Files That Are There Twice'), h('p', { class: 'soft' }, 'Compares the contents of your own files, not only their names. Projects and program folders are left out.')), button('Find Duplicates', () => { find(); }, { kind: 'main', size: 'big', icon: 'copy' })));
    if (!r.groups.length) return fill(el, h('section', { class: 'card' }, h('div', { class: 'empty' }, icon('copy'), h('h2', null, 'No Duplicates'), h('p', null, 'None of your files over 1 MB is there twice.'))));
    const list = h('div', { class: 'st-groups' }), more = h('div', { class: 'st-more' }); let shown = 0;
    const free = g => g.files.filter(f => !S.ticks.has(f.id)).length;
    const group = g => h('section', { class: 'card st-group' }, h('header', null, icon(TYPE[g.type] || 'file'), h('div', { class: 'grow' }, h('h3', { class: 'ellipsis', title: g.name }, g.name), h('span', { class: 'small muted' }, `${num(g.count)} Copies, ${size(g.bytesEach)} Each`)), h('b', { class: 'num' }, size(g.wastedBytes) + ' Extra')),
      h('ul', { class: 'st-files' }, g.files.map(f => { const box = checkbox('Tick the copy in ' + f.folder, S.ticks.has(f.id), yes => { if (yes && free(g) < 2) { box.input.checked = false; return toast('warning', 'At least one copy stays. Untick another copy first.'); } yes ? S.ticks.set(f.id, { ...f, bytes: g.bytesEach, source: 'duplicates' }) : S.ticks.delete(f.id); summary('duplicates', again); }, { disabled: !!f.blocked }); return h('li', { class: f.blocked ? 'blocked' : null }, box, h('div', { class: 'grow' }, h('div', { class: 'path', title: f.path }, f.path)), f.keep && h('span', { class: 'st-keep small' }, icon('check'), 'Best Copy To Keep'), f.blocked && h('span', { class: 'st-lock small' }, icon('lock'), f.blocked), h('span', { class: 'small muted nowrap' }, dateShort(f.modifiedAt)), iconButton('open', 'Show In File Explorer', () => api('explorer.reveal', { id: f.id }).catch(failed))); })));
    const next = () => { list.append(...r.groups.slice(shown, shown += 30).map(group)); fill(more, shown < r.groups.length && button(`Show More (${num(r.groups.length - shown)} Left)`, next)); };
    const extra = r.groups.flatMap(g => g.files.some(f => f.keep) ? g.files.filter(f => !f.keep && !f.blocked).map(f => ({ ...f, bytes: g.bytesEach, source: 'duplicates' })) : []);
    fill(el, h('section', { class: 'card pad st-copies' }, h('div', { class: 'grow' }, h('h2', null, `${size(r.wastedBytes)} In Extra Copies`), h('p', { class: 'soft' }, r.removableBytes < r.wastedBytes ? `${size(r.removableBytes)} of it can go. The rest is locked. The reason is shown next to each file.` : 'Tick the copies you do not need.')), extra.length > 0 && button('Tick The Extra Copies', () => { for (const f of extra) S.ticks.set(f.id, f); copies(el); }), button('Search Again', () => { find(); }, { icon: 'refresh' })), list, more);
    next(); summary('duplicates', again);
  }
  return () => { bar.remove(); view = null; };
}
