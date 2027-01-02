// Optimizer: what could be set better, what starts with Windows, what is busy, and two upkeep jobs.
import { watchActivity, refreshControl } from '../monitor.js';
import { h, fill, api, on, size, num, count, pct } from '../core.js';
import { button, link, toggle, icon, mark, note, pill, top, card, waiting, problem, bars, toast, failed, confirm, openSettings } from '../ui.js';

const GROUP_ICON = { display: 'screen', power: 'battery', look: 'image', background: 'clock', storage: 'drive', graphics: 'gpu', security: 'shield' };
const JOBS = [{ id: 'create-restore-point', icon: 'history', title: 'Create A Restore Point', text: 'Windows saves its settings and system files, so it can go back to today. Good to do before big changes. Your own files are not part of it.' }, { id: 'trim-drive', icon: 'drive', title: 'Optimize The Drive', text: 'Tells the SSD which space is free again. Windows does this by itself about once a week, so this is only for after a big cleaning.' }];

export default function (page, app) {
  const check = h('div'), head = h('div'), change = h('div'), startup = h('div'), busy = h('div', { class: 'grid cols-2' }), jobs = h('div', { class: 'grid cols-2' }), good = h('div');
  const performanceCard = h('section', { class: 'card pc-check', 'aria-label': 'Performance Check' }, check,
    h('div', { class: 'pc-footer' }, refreshControl(), h('p', { class: 'small soft' }, 'Updates readings less often on Overview and Optimizer between checks.')));
  fill(page, top('Optimizer', 'Check performance and review settings before making changes. Reversible changes have an Undo here and in History.'), performanceCard, head, change,
    h('section', { class: 'section' }, h('header', null, h('h2', null, 'Apps That Start With Windows'), h('p', null, 'Fewer of these means a calmer start and more free memory.')), startup),
    h('section', { class: 'section' }, h('header', null, h('h2', null, 'Using The Most Right Now'), h('p', null, 'Only for you to see. PC Care never closes your apps.')), busy),
    h('section', { class: 'section' }, h('header', null, h('h2', null, 'Upkeep'), h('p', null, 'Windows asks for your permission first.')), jobs), good);
  fill(change, waiting('Checking the settings')); fill(startup, h('div', { class: 'card' }, waiting('Reading the list')));
  let data = null; loadSettings(); loadStartup(); fill(jobs, JOBS.map(job));

  const undoLater = (id, again) => id && { label: 'Undo', run: async () => { try { toast('info', (await api('history.undo', { id })).note || 'Changed back.'); } catch (e) { failed(e); } again(); } };

  // ---- settings ----
  async function loadSettings() { try { data = await api('optimizer.get'); if (page.isConnected) drawSettings(); } catch (e) { fill(change, problem(e, loadSettings)); } }
  function drawSettings() {
    const s = data.summary, by = x => data.items.filter(i => i.status === x), todo = by('recommended'), choice = by('optional');
    fill(head, h('div', { class: 'op-counts' }, [['good', s.good, 'Already Good'], ['warning', s.recommended, 'Worth Changing'], ['info', s.optional, 'Your Choice']].map(([st, n, t]) => h('div', { class: 'card' }, mark(st), h('b', { class: 'num' }, num(n)), h('span', null, t)))));
    fill(change, todo.length > 0 ? h('section', { class: 'section' }, h('header', null, h('h2', null, 'Worth Changing')), h('div', { class: 'card' }, todo.map(setting))) : null,
      choice.length > 0 ? h('section', { class: 'section' }, h('header', null, h('h2', null, 'Your Choice'), h('p', null, 'Fine either way. Change them only if you like.')), h('div', { class: 'card' }, choice.map(setting))) : null);
    const told = by('info');
    fill(good, shelf('Already Good', 'Checked just now. Leave these as they are.', by('good')), told.length > 0 && shelf('Good To Know', 'Not good or bad, only for you to know.', told));
  }
  function shelf(title, text, all) {
    return h('section', { class: 'section' }, h('header', null, h('h2', null, title), h('p', null, text)), h('div', { class: 'card' }, data.groups.map(g => { const items = all.filter(i => i.group === g.id); if (!items.length) return null; const list = h('ul', { class: 'op-good', hidden: true }, items.map(i => h('li', null, mark(i.status), h('div', { class: 'grow' }, h('b', null, i.title), h('p', { class: 'soft small' }, i.detail), i.list && h('p', { class: 'small muted' }, i.list.map(x => `${x.name}: ${x.value}`).join(', '))), h('span', { class: 'op-value' }, i.current), i.openSettings ? h('button', { type: 'button', class: 'icon-btn', title: 'Open In Windows Settings', 'aria-label': 'Open ' + i.title + ' in Windows Settings', onclick: () => openSettings(i.openSettings) }, icon('open')) : h('span', { class: 'icon-btn' }))));
      const head = h('button', { type: 'button', class: 'op-group', 'aria-expanded': 'false', onclick: () => { list.hidden = !list.hidden; head.setAttribute('aria-expanded', String(!list.hidden)); } }, icon(GROUP_ICON[g.id] || 'settings'), h('b', { class: 'grow' }, g.title), h('span', { class: 'small muted' }, count(items.length, 'Setting')), icon('down')); return h('div', null, head, list); })));
  }
  function setting(i) {
    return h('article', { class: 'op-row' }, icon(GROUP_ICON[i.group] || 'settings'), h('div', { class: 'grow' }, h('h3', null, i.title), h('p', { class: 'op-change' }, h('span', null, i.current), i.recommended && [icon('right'), h('b', null, i.recommended)]), h('p', { class: 'soft small' }, i.detail), i.canFix && i.reversible === false && h('p', { class: 'small muted' }, 'This one has no undo.')),
      i.openSettings && link('Open In Settings', () => openSettings(i.openSettings)),
      i.canFix && button(i.fixLabel || 'Change It', async () => {
        const r = await api('optimizer.fix', { id: i.id }); const at = data.items.findIndex(x => x.id === i.id); if (r.item && at >= 0) data.items[at] = r.item;
        toast('good', r.message || 'Changed.', undoLater(r.historyId, loadSettings)); loadSettings();
      }, { kind: i.status === 'recommended' ? 'main' : null, icon: i.needsAdmin ? 'shield' : null, title: i.needsAdmin ? 'Windows Asks For Permission' : null }));
  }

  // ---- startup ----
  async function loadStartup() { try { const r = await api('startup.list'); if (page.isConnected) drawStartup(r); } catch (e) { fill(startup, problem(e, loadStartup)); } }
  function drawStartup(r) {
    const words = { keep: ['good', 'Keep'], optional: ['info', 'Your Choice'], off: ['warning', 'Can Stay Off'] };
    const items = [...r.items].sort((a, b) => (b.enabled - a.enabled) || a.name.localeCompare(b.name)), first = items.filter(i => i.enabled), off = items.filter(i => !i.enabled);
    const row = i => { const can = i.canChange !== false && !i.needsAdmin; return h('li', null, h('div', { class: 'grow' }, h('b', null, i.name), h('p', { class: 'soft small' }, i.missing ? 'The program is no longer there, so this entry does nothing.' : i.note)), i.enabled && h('span', { class: 'op-advice small' }, mark(words[i.suggestion] ? words[i.suggestion][0] : 'info'), words[i.suggestion] ? words[i.suggestion][1] : 'Your Choice'),
      can ? toggle(i.name + ' starts with Windows', i.enabled, async yes => { const x = await api('startup.set', { id: i.id, enabled: yes }); toast('good', `${i.name} ${yes ? 'starts with Windows again' : 'no longer starts with Windows'}. This counts from the next start.`, undoLater(x.historyId, loadStartup)); loadStartup(); }) : h('span', { class: 'op-fixed small muted' }, i.enabled ? 'On' : 'Off', link('Change In Task Manager', () => api('app.openTool', { tool: 'startup' }).catch(failed)))); };
    const more = h('ul', { class: 'rows', hidden: true }, off.map(row)), show = off.length > 0 && h('div', { class: 'op-more' }, link(`Show ${num(off.length)} That Are Off`, e => { more.hidden = !more.hidden; e.target.textContent = more.hidden ? `Show ${num(off.length)} That Are Off` : 'Hide The Ones That Are Off'; }));
    fill(startup, h('div', { class: 'card' }, h('ul', { class: 'rows' }, first.length ? first.map(row) : h('li', { class: 'muted' }, 'No app starts with Windows.')), show, more));
  }

  // ---- busy ----
  const memory = h('div'), processor = h('div'); fill(busy, card('Memory', memory), card('Processor', processor)); fill(memory, waiting('Measuring')); fill(processor, waiting('Measuring'));
  const end = watchActivity(page, 3000, s => { fill(memory, bars(s.topMemory.slice(0, 6).map(x => ({ title: x.name, value: x.bytes })))); fill(processor, bars(s.topCpu.slice(0, 6).map(x => ({ title: x.name, value: x.percent, text: x.percent.toFixed(1) + '%' })))); }, check);

  // ---- upkeep ----
  function job(j) {
    const state = h('p', { class: 'small soft', role: 'status' });
    return h('section', { class: 'card pad op-job' }, icon(j.icon), h('div', { class: 'grow' }, h('h3', null, j.title), h('p', { class: 'soft small' }, j.text), state), button('Start', async () => {
      const stop = on('admin.progress', p => { if (p.id === j.id) state.textContent = (p.message || 'Working') + (p.percent != null ? ', ' + pct(p.percent) : ''); }); state.textContent = 'Waiting for permission.';
      try { const r = (await api('admin.run', { tasks: [j.id] })).results[0]; fill(state, mark(r.ok ? 'good' : 'warning'), ' ', r.message); loadSettings(); } catch (e) { state.textContent = ''; throw e; } finally { stop(); }
    }, { icon: 'shield' }));
  }
  return end;
}
