// File Organizer: suggests a better place for loose files, shows every move first, and can put everything back.
import { h, fill, api, on, size, num, count, percent, dateShort } from '../core.js';
import { button, link, checkbox, icon, mark, note, meter, sheet, top, waiting, problem, toast, failed, confirm } from '../ui.js';

const KINDS = [['film', 'mp4 mov mkv avi mts webm wmv m4v'], ['image', 'jpg jpeg png gif webp heic bmp svg psd ai cr2 arw dng tif tiff'], ['music', 'mp3 wav m4a aac flac ogg wma'], ['box', 'zip rar 7z tar gz'], ['download', 'exe msi msix apk'], ['code', 'html js ts py json css php sql']];
const iconFor = i => { if (i.isFolder) return 'folder'; const x = (i.name.split('.').pop() || '').toLowerCase(), k = KINDS.find(([, list]) => list.split(' ').includes(x)); return k ? k[0] : 'file'; };
// Kept while the owner visits other pages.
const S = { scan: null, ticks: new Set(), phase: 'idle', progress: null, result: null, stop: null, looking: null };
const folderOf = path => path.slice(0, path.lastIndexOf('\\')), nameOf = path => path.slice(path.lastIndexOf('\\') + 1);
const sure = items => items.some(i => i.preselected) ? 1 : 0;   // places with a sure suggestion come first
let view = null;
on('organizer.progress', p => { S.progress = p; if (view && view.progress) view.progress(); });

import { openSaved, savedBusy } from './saved-plan.js';

export default async function (page, app, options = {}) {
  const saved = await api('organizer.saved');
  if (!page.isConnected) return;
  if (savedBusy() || (saved.available && !options.loose && S.phase !== 'moving')) {
    S.scan = null;
    return openSaved(page, app, saved);
  }
  page.classList.add('with-bar');
  const body = h('div'), bar = h('div', { class: 'bar', hidden: true }); page.parentElement.append(bar); fill(page, body);
  view = { draw, moving, wait: text => { bar.hidden = true; fill(body, top('File Organizer'), waiting(text)); }, broken: e => { bar.hidden = true; fill(body, top('File Organizer'), problem(e, scan)); } };   // what ends later shows on the page that is open then
  if (S.phase === 'moving') moving(); else if (S.scan) draw(); else { view.wait('Looking at your loose files'); scan(); }

  // One look at a time: coming back to this page joins the one that is still going on.
  function scan() { return S.looking = S.looking || look().finally(() => { S.looking = null; }); }
  async function look() {
    try { S.scan = await api('organizer.scan'); S.ticks = new Set(S.scan.suggestions.filter(s => s.preselected).map(s => s.id)); if (view && S.phase === 'idle') view.draw(); } catch (e) { if (view && S.phase === 'idle') view.broken(e); }
  }

  function draw() {
    const s = S.scan, groups = new Map(); for (const x of s.suggestions) { if (!groups.has(x.toLabel)) groups.set(x.toLabel, []); groups.get(x.toLabel).push(x); }
    view.progress = null;
    fill(body, top('File Organizer', 'Suggests a place for loose files and folders in Desktop, Downloads and Documents, learning from the folders you already have. They are only moved, never deleted, and what is inside them stays the same.', saved.available && button('Saved Plan', () => app.go('organizer')), button('Look Again', () => scan(), { icon: 'refresh' })), S.result && finished(S.result),
      !s.suggestions.length ? h('section', { class: 'card' }, h('div', { class: 'empty' }, icon('organizer'), h('h2', null, 'Everything Is In Its Place'), h('p', null, 'There are no loose files that need moving.')))
        : [h('div', { class: 'og-sum' }, h('p', { class: 'soft grow' }, `${count(s.suggestions.length, 'suggestion')} for ${count(s.looseCount, 'loose file')}${s.looseFolders > 0 ? ' and ' + count(s.looseFolders, 'loose folder') : ''}. The sure ones are ticked. Look at the others and tick what you agree with.`), link('Untick All', () => { S.ticks.clear(); draw(); })), h('div', { class: 'og-groups' }, [...groups].sort((a, b) => sure(b[1]) - sure(a[1]) || b[1].length - a[1].length).map(([label, items]) => group(label, items)))],
      s.leftAlone.length > 0 && alone(s.leftAlone));
    summary();
  }
  function group(label, items) {
    const parts = label.split(/\s*[›>\\/]\s*/), able = items, all = checkbox('Tick all for ' + label, false, yes => { able.forEach(i => yes ? S.ticks.add(i.id) : S.ticks.delete(i.id)); update(); });
    const rows = items.map(i => { const box = checkbox('Move ' + i.name, S.ticks.has(i.id), yes => { yes ? S.ticks.add(i.id) : S.ticks.delete(i.id); update(); }); const el = h('li', null, box, icon(iconFor(i)), h('div', { class: 'grow' }, h('div', { class: 'ellipsis', title: i.path }, i.name), h('p', { class: 'small muted' }, i.reason), i.risk === 'check' && i.riskNote && h('p', { class: 'small og-risk' }, mark('warning'), i.riskNote)), h('span', { class: 'small muted nowrap' }, dateShort(i.modifiedAt)), h('span', { class: 'num cl-size' }, size(i.bytes))); el.sync = () => { box.input.checked = S.ticks.has(i.id); }; return el; });
    const update = () => { const n = able.filter(i => S.ticks.has(i.id)).length; all.input.checked = n === able.length; all.input.indeterminate = n > 0 && n < able.length; rows.forEach(r => r.sync()); summary(); };
    const el = h('section', { class: 'card' }, h('header', { class: 'og-head' }, all, h('h2', { class: 'og-path' }, parts.map((p, n) => [n > 0 && icon('right'), n === parts.length - 1 ? h('b', null, p) : p])), h('span', { class: 'small muted' }, count(items.length, 'Item'))), h('ul', { class: 'og-files' }, rows)); update(); return el;
  }
  function alone(list) {
    const by = new Map(); for (const x of list) { if (!by.has(x.reason)) by.set(x.reason, []); by.get(x.reason).push(x); }
    return h('section', { class: 'section' }, h('header', null, h('h2', null, 'Left Where They Are'), h('p', null, 'PC Care does not move these. The reason is next to them.')), h('div', { class: 'card' }, h('ul', { class: 'rows' }, [...by].map(([why, items]) => h('li', null, icon('shield', { class: 'cl-kept' }), h('div', { class: 'grow' }, h('b', null, why), h('p', { class: 'small soft ellipsis', title: items.map(i => i.name).join('\n') }, items.map(i => i.name).join(', '))), h('span', { class: 'num strong' }, num(items.length)))))));
  }
  function chosen() { return S.scan ? S.scan.suggestions.filter(x => S.ticks.has(x.id)) : []; }
  function summary() {
    const c = chosen(); bar.hidden = !c.length || S.phase !== 'idle';
    fill(bar, h('div', null, h('div', { class: 'grow' }, h('b', { class: 'num cl-total' }, `${count(c.length, 'Item')} Ticked`), h('p', { class: 'small soft' }, `${size(c.reduce((s, x) => s + x.bytes, 0))}. You see every move before it happens, and you can undo it.`)), button('Save Plan', save), button('Review The Moves', review, { kind: 'main', size: 'big' })));
  }
  async function save() {
    const ids = chosen().map(i => i.id);
    const replace = !!saved.available;
    if (replace && !await confirm({ title: 'Replace Saved Plan?', text: 'The new list replaces your saved selection on this PC. Earlier moves can still be undone in History. Saving does not move anything.', action: 'Replace Plan' })) return;
    if (!page.isConnected) return;
    await api('organizer.savePlan', { ids, replace });
    toast('good', 'Plan saved on this PC. No items were moved.');
    if (page.isConnected) await app.go('organizer');
  }
  function review() {
    const c = chosen();
    sheet({
      title: 'Review The Moves', text: 'Files keep their date and contents. Where a name is already taken, the file gets a number behind its name. Undo puts everything back.',
      body: h('ul', { class: 'og-review' }, c.map(x => h('li', null, h('b', { class: 'ellipsis', title: x.name }, x.name), h('span', { class: 'path small', title: x.path }, 'From ' + folderOf(x.path)), h('span', { class: 'path small og-to', title: x.to }, 'To ' + folderOf(x.to) + (nameOf(x.to) === x.name ? '' : ', named ' + nameOf(x.to)))))),
      footer: close => [button('Go Back', () => close()), button(`Move ${count(c.length, 'Item')}`, () => { close(); move(c.map(x => x.id)); }, { kind: 'main' })]
    });
  }
  async function move(ids) {
    S.phase = 'moving'; S.progress = null; S.result = null; S.stop = new AbortController(); if (view) view.moving();
    try { S.result = await api('organizer.apply', { ids }, { signal: S.stop.signal }); } catch (e) { failed(e); }
    S.phase = 'idle'; S.scan = null; app.space(); if (view) view.wait('Looking at your files again');
    if (S.looking) await S.looking; await scan();   // a look from before the moves does not count
  }
  function moving() {
    const line = h('div'), what = h('p', { class: 'soft ellipsis' }); bar.hidden = true;
    view.progress = () => { const p = S.progress; fill(line, meter(p ? percent(p.done, p.total) : 0, { busy: !p, label: 'Moving Files' })); what.textContent = p ? `${num(p.done)} of ${num(p.total)}: ${p.name}` : 'Starting.'; };
    fill(body, top('Moving Files', 'Each move is written down first, so it can be undone even if the PC turns off.', button('Stop', () => { S.stop.abort(); }, { icon: 'stop' })), h('section', { class: 'card pad cl-progress' }, line, what)); view.progress();
  }
  function finished(r) {
    return h('section', { class: 'card cl-done' }, mark(r.moved ? 'good' : 'info'), h('div', { class: 'grow' }, h('h2', null, r.moved ? `${count(r.moved, 'Item')} Moved` : 'Nothing Was Moved'),
      r.renamed && r.renamed.length > 0 && h('p', { class: 'soft' }, `${count(r.renamed.length, 'item')} got a number behind the name, because the name was taken. `, link('See Which', () => sheet({ title: 'New Names', body: h('ul', { class: 'cl-skipped' }, r.renamed.map(x => h('li', null, h('b', null, x.name), h('span', { class: 'path selectable' }, 'Before: ' + x.path)))) }))),
      r.skipped.length > 0 && h('p', { class: 'soft' }, `${count(r.skipped.length, 'item')} stayed. `, link('See Why', () => sheet({ title: 'Not Moved', body: h('ul', { class: 'cl-skipped' }, r.skipped.map(x => h('li', null, h('b', null, x.reason), h('span', { class: 'path selectable' }, x.path)))) })))),
      r.historyId && button('Undo', async () => { if (!await confirm({ title: 'Put Everything Back?', text: 'Every file goes back to where it was.', action: 'Put Back' })) return; toast('good', (await api('history.undo', { id: r.historyId })).note || 'Put back.'); S.result = null; await scan(); }, { icon: 'undo' }));
  }
  return () => { bar.remove(); view = null; };
}
