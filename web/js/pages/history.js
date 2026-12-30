// History: everything PC Care changed, newest first, with a way back where there is one.
import { h, fill, api, size, num, count, date, time } from '../core.js';
import { button, icon, mark, top, waiting, problem, confirm, toast } from '../ui.js';

const KIND = { clean: 'cleaner', recycle: 'recycle', organize: 'organizer', optimize: 'optimizer', startup: 'power', battery: 'battery', admin: 'shield', uninstall: 'apps' };

export default function (page, app) {
  const body = h('div', null, waiting('Reading the history')); fill(page, top('History', 'Everything PC Care changed on this PC, newest first. Undo puts it back the way it was.'), body); load();
  async function load() {
    let r; try { r = await api('history.list', { limit: 300 }); } catch (e) { return fill(body, problem(e, load)); }
    if (!page.isConnected) return;
    if (!r.entries.length) return fill(body, h('section', { class: 'card' }, h('div', { class: 'empty' }, icon('history'), h('h2', null, 'Nothing Has Been Changed Yet'), h('p', null, 'Cleanings, moved files and changed settings will be listed here, with an Undo button where that is possible.'))));
    const days = new Map(); for (const e of r.entries) { const d = date(e.at); if (!days.has(d)) days.set(d, []); days.get(d).push(e); }
    fill(body, [...days].map(([d, list]) => h('section', { class: 'hs-day' }, h('h2', null, d), h('div', { class: 'card' }, h('ul', { class: 'rows' }, list.map(row))))));
  }
  const row = e => h('li', { class: e.undoneAt ? 'undone' : null }, icon(KIND[e.kind] || 'settings'), h('div', { class: 'grow' }, h('b', null, e.title), e.detail && h('p', { class: 'soft small' }, e.detail), e.undoneAt && h('p', { class: 'small muted' }, `Undone at ${time(e.undoneAt)}.${e.undoNote ? ' ' + e.undoNote : ''}`)), h('span', { class: 'small muted nowrap' }, [e.count > 0 && count(e.count, 'Item'), e.bytes > 0 && size(e.bytes)].filter(Boolean).join(', ')), h('span', { class: 'small muted nowrap hs-time' }, time(e.at)),
    h('span', { class: 'hs-undo' }, e.canUndo && !e.undoneAt ? button('Undo', async () => { if (!await confirm({ title: 'Undo This?', text: `${e.title}. ${e.kind === 'organize' ? 'Every file goes back to where it was, also when you changed it since. What you moved, renamed or deleted yourself stays as it is. New files inside a moved folder go back with the folder.' : e.kind === 'recycle' ? 'The files come back from the Recycle Bin to where they were.' : 'The setting goes back to what it was.'}`, action: 'Undo' })) return; const r = await api('history.undo', { id: e.id }); toast('good', r.note || 'Put back.'); app.space(); await load(); }, { size: 'tiny', icon: 'undo' }) : null));
}
