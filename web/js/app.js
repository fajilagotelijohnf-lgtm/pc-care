// The frame around the pages: the sidebar, moving between pages, free space, and the question before closing.
import { h, fill, $, api, on, emit, size, percent } from './core.js';
import { icon, logo } from './icons.js';
import { confirm, problem, failed, toast } from './ui.js';

const PAGES = [
  { id: 'overview', title: 'Overview' }, { id: 'cleaner', title: 'Cleaner' }, { id: 'storage', title: 'Storage' }, { id: 'organizer', title: 'File Organizer' },
  { id: 'optimizer', title: 'Optimizer' }, { id: 'battery', title: 'Battery' }, { id: 'device', title: 'Device' }, { id: 'apps', title: 'Apps' }, { id: 'history', title: 'History' }
];
const side = $('.side'), main = $('#main');
let leave = null, turn = 0;

// Every page is a module with open(page, app). It may return a function that runs when the owner leaves the page.
export const app = {
  current: null,
  async go(id, options = {}) {
    const mine = ++turn;
    if (leave) try { leave(); } catch (e) { console.error(e); }
    leave = null; app.current = id;
    for (const b of side.querySelectorAll('.nav button')) b.dataset.page === id ? b.setAttribute('aria-current', 'page') : b.removeAttribute('aria-current');
    const page = h('div', { class: 'page', id: 'page-' + id }); fill(main, page); main.scrollTop = 0; remind();
    try {
      const module = await import(`./pages/${id}.js`); if (mine !== turn) return;
      const end = await module.default(page, app, options);
      if (mine === turn) leave = end || null; else if (end) end();
    } catch (e) { console.error(e); if (mine === turn) fill(page, problem(e, () => app.go(id, options))); }
  },
  // The number beside a page's name, for example how much the cleaner can free.
  badge(id, text) { const b = side.querySelector(`[data-page="${id}"]`); if (!b) return; let c = b.querySelector('.count'); if (!text) { if (c) c.remove(); return; } if (!c) b.append(c = h('span', { class: 'count' })); c.textContent = text; },
  // Free space can change after cleaning, moving or deleting.
  async space() {
    try {
      const s = await api('app.space'), free = percent(s.freeBytes, s.totalBytes), foot = $('.side-foot');
      fill(foot, h('b', null, size(s.freeBytes) + ' Free'), h('div', { class: 'track', role: 'meter', 'aria-label': 'Used space on this PC', 'aria-valuemin': 0, 'aria-valuemax': 100, 'aria-valuenow': Math.round(100 - free) }, h('i', { class: free < 5 ? 'critical' : free < 10 ? 'serious' : free < 15 ? 'warning' : null, style: { width: 100 - free + '%' } })), 'Of ' + size(s.totalBytes) + ' On This PC');
      emit('space', s); return s;
    } catch (e) { console.error(e); }
  }
};

// Circuit traces at the foot of the sidebar.
const traces = h('svg', { class: 'traces', viewBox: '0 0 228 330', preserveAspectRatio: 'xMidYMax slice', fill: 'none', stroke: 'currentColor', 'stroke-width': 1.5, 'aria-hidden': 'true' },
  ['M28 330V210l26-26v-70', 'M44 330V222l34-34V90l18-18V20', 'M60 330V234l42-42v-60l22-22V64', 'M140 330v-88l30-30v-96', 'M156 330v-80l34-34V120l-16-16V60', 'M172 330v-72l38-38v-60', 'M118 330v-60l18-18v-90'].map(d => h('path', { d })),
  [[54, 110], [96, 16], [124, 60], [170, 112], [174, 56], [210, 156], [136, 158]].map(([cx, cy]) => h('circle', { cx, cy, r: 4 })));

fill(side, traces, h('div', { class: 'brand' }, logo(32), 'PC Care'),
  h('div', { class: 'nav' }, PAGES.map(p => h('button', { type: 'button', dataset: { page: p.id }, onclick: () => app.go(p.id) }, h('span', { class: 'pad' }, icon(p.id)), p.title))),
  h('div', { class: 'side-foot' }));

// A calibration needs the owner at the charger, so the reminder shows on every page. The Battery page says it itself.
let calibration = null, reminder = null, putAway = null;
function remind() {
  const s = calibration, wanted = s && s.active && (s.needs === 'plug' || s.needs === 'unplug') && s.title !== putAway && app.current !== 'battery' ? s.title : null;
  if (reminder && reminder.title === wanted && reminder.el.isConnected) return;
  if (reminder) reminder.el.remove(); reminder = null; if (!wanted) return;
  reminder = { title: wanted, el: toast(s.needs === 'plug' ? 'serious' : 'info', [h('b', null, s.title), h('div', { class: 'small soft' }, s.message)], { label: 'Open Battery', run: () => app.go('battery') }, { stay: true, onclose: () => { putAway = wanted; reminder = null; } }) };
}
on('battery.calibration', s => { calibration = s; if (!s.active || s.needs !== 'plug' && s.needs !== 'unplug') putAway = null; remind(); });

on('app.closeAsked', async ({ busy }) => {
  const calibrating = busy.length === 1 && busy[0] === 'battery.calibration';
  const yes = await confirm({
    title: calibrating ? 'A Battery Calibration Is Running' : 'PC Care Is Still Working',
    text: calibrating ? 'You can close the window. The calibration continues where it stopped when you open PC Care again, but the PC may go to sleep before that.' : 'Closing now stops after the item it is working on. Nothing is left half done.',
    action: 'Close Anyway', cancel: 'Keep Open'
  });
  api('app.close', { anyway: yes }).catch(failed);
});
addEventListener('error', e => console.error(e.error || e.message));
addEventListener('unhandledrejection', e => { console.error(e.reason); });

app.space();
api('battery.get').then(b => {
  const button = side.querySelector('[data-page="battery"]');
  if (button && b.present === false) button.hidden = true;
}).catch(() => {});
api('battery.calibration.state').then(s => { calibration = s; remind(); }).catch(e => console.error(e));   // also makes this window the one that hears about it
app.go(new URLSearchParams(location.search).get('page') || 'overview');
