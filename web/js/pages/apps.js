// Apps: what is installed, how big it is, and when it was last opened. Uninstalling always happens in the app's own uninstaller.
import { h, fill, api, size, num, count, ago, dateShort } from '../core.js';
import { button, icon, pill, top, waiting, problem, searchField, select, tabs, confirm, toast, note } from '../ui.js';

const HALF = 182 * 864e5;
let known = null; const V = { find: '', sort: 'size', show: 'all' };

export default function (page, app) {
  const list = h('div'), head = h('div'); fill(page, head, list); let timer, live = true; V.find = '';
  if (known) draw(); else fill(list, waiting('Reading the installed apps')); load();

  async function load(fresh) {
    try { known = await api('apps.list', { fresh: !!fresh }); if (!page.isConnected) return; draw(); clearTimeout(timer); if (known.measuring && live) timer = setTimeout(load, 3000); } catch (e) { if (!known) fill(list, problem(e, () => load(true))); }
  }
  function draw() {
    if (!head.firstChild) fill(head, top('Apps', 'What is installed, how much space it takes, and when you last opened it.', button('Refresh', () => load(true), { icon: 'refresh' })),
      h('div', { class: 'ap-filter' }, tabs([{ id: 'all', title: 'All' }, { id: 'old', title: 'Not Opened In 6 Months' }, { id: 'store', title: 'Store Apps' }], V.show, id => { V.show = id; paint(); }), h('span', { class: 'grow' }), searchField('Find An App', t => { V.find = t; paint(); }), select('Sort By', [{ id: 'size', title: 'Biggest First' }, { id: 'name', title: 'Name' }, { id: 'used', title: 'Longest Unused' }, { id: 'new', title: 'Newest' }], V.sort, v => { V.sort = v; paint(); })));
    paint();
  }
  function paint() {
    const text = V.find.toLowerCase(), old = a => a.lastUsedAt != null && Date.now() - a.lastUsedAt > HALF, order = { size: (a, b) => (b.sizeBytes || 0) - (a.sizeBytes || 0), name: (a, b) => a.name.localeCompare(b.name), used: (a, b) => (a.lastUsedAt || Infinity) - (b.lastUsedAt || Infinity), new: (a, b) => (b.installedAt || 0) - (a.installedAt || 0) };
    const apps = known.apps.filter(a => (V.show === 'all' || (V.show === 'old' ? old(a) : a.kind === 'Store')) && (!text || (a.name + ' ' + (a.publisher || '')).toLowerCase().includes(text))).sort(order[V.sort]);
    fill(list, h('p', { class: 'small muted ap-sum' }, `${count(apps.length, 'app')}, ${size(apps.reduce((s, a) => s + (a.sizeBytes || 0), 0))} together.${V.show === 'old' ? ' Windows does not record every way of opening an app, so think twice before removing one.' : ''}`),
      apps.length ? h('section', { class: 'card ap-table' }, h('table', null, h('thead', null, h('tr', null, h('th', null, 'App'), h('th', { class: 'right' }, 'Size'), h('th', null, 'Last Opened'), h('th', null, 'Installed'), h('th', null, h('span', { class: 'sr' }, 'Action')))), h('tbody', null, apps.map(row)))) : h('section', { class: 'card' }, h('div', { class: 'empty' }, icon('apps'), h('h2', null, 'No Apps Here'), h('p', null, text ? 'No app in this list has that name.' : V.show === 'old' ? 'Windows has no app on record that was last opened more than six months ago.' : 'There is nothing in this list.'))));
  }
  function row(a) { return h('tr', null, h('td', null, h('div', { class: 'ap-name' }, h('b', null, a.name), a.running && pill('good', 'Open Now')), h('div', { class: 'small muted' }, [a.publisher, a.version, a.note].filter(Boolean).join(', '))),
    h('td', { class: 'right num strong nowrap' }, a.sizeBytes == null ? 'Unknown' : size(a.sizeBytes)), h('td', { class: 'nowrap' }, a.lastUsedAt == null ? h('span', { class: 'muted' }, 'Not Recorded') : ago(a.lastUsedAt)), h('td', { class: 'nowrap' }, a.installedAt == null ? h('span', { class: 'muted' }, 'Unknown') : dateShort(a.installedAt)),
    h('td', { class: 'right' }, a.canUninstall && button('Uninstall', async () => {
      if (!await confirm({ title: `Uninstall ${a.name}?`, text: a.uninstallIn === 'windows' ? 'PC Care opens the Windows page for installed apps. You remove the app there. Nothing is removed before that.' : 'PC Care opens this app\'s own uninstaller, and you decide there. Nothing is removed before that.', details: a.running && h('div', { style: { marginTop: '12px' } }, note('warning', 'This app is open now. Save your work and close it first.')), action: a.uninstallIn === 'windows' ? 'Open Installed Apps' : 'Open Uninstaller' })) return;
      toast('info', (await api('apps.uninstall', { id: a.id })).message);
    }, { size: 'tiny' }))); }
  return () => { live = false; clearTimeout(timer); };
}
