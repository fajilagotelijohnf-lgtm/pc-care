import { watchActivity, refreshControl } from '../monitor.js';
import { h, fill, api, size, pct, ago, when } from '../core.js';
import { button, icon, mark, problem, spark, waiting, failed } from '../ui.js';
let known = null;         // the last answer, shown at once while a new one is measured

export default function (page, app) {
  const head = h('div', { class: 'ov-head' }), stage = h('section', { class: 'ov-stage', 'aria-label': 'Health Of Each Part' }), strip = h('section', { class: 'card ov-strip', 'aria-live': 'polite', hidden: true }), now = h('div', { class: 'ov-live' });
  let factors = [], chosen = null, last = null, later, waited = false;


  fill(page, head, stage, strip, h('section', { class: 'section' }, h('header', null, h('h2', { class: 'pc-grow' }, 'Right Now'), refreshControl()), now));


  // ---- the parts ----
  function pick(id) {
    const f = factors.find(x => x.id === id); if (!f) return;
    chosen = id;
    for (const b of stage.querySelectorAll('.ov-label')) b.setAttribute('aria-pressed', String(b.dataset.id === id));
    const free = id === 'storage' && last && last.safeBytes > 5e8;
    fill(strip, mark(f.status), h('div', { class: 'grow' }, h('h2', null, f.headline), h('p', null, f.detail), free && h('p', { class: 'strong' }, `The last scan, ${ago(last.at).toLowerCase()}, found ${size(last.safeBytes)} that is safe to delete.`)),
      f.action && button(free ? `Review ${size(last.safeBytes)}` : f.action.label, () => app.go(f.action.page), { kind: f.status === 'good' ? null : 'main', size: 'big' }));
    strip.hidden = false;
  }
  function labels() {
    fill(stage, factors.map(f => h('button', { type: 'button', class: 'ov-label', dataset: { id: f.id }, 'aria-pressed': 'false', onclick: () => pick(f.id) },
      h('span', null, mark(f.status), f.title), h('b', null, f.headline))));
  }

  // ---- the score ----
  function show(r) {
    factors = r.factors; labels();
    
    fill(head, h('div', { class: 'ov-score', style: { '--score': r.score + '%' }, role: 'img', 'aria-label': `Health score ${r.score} of 100` }, h('b', null, r.score), h('span', null, 'Of 100')),
      h('div', { class: 'grow' }, h('h1', null, r.grade === 'Needs Care' ? 'This PC Needs Care' : `PC Health · ${r.grade}`), h('p', null, r.summary)),
      h('div', { class: 'ov-check' }, button('Check Again', () => load(true), { icon: 'refresh' }), h('span', { class: 'small muted' }, 'Checked ' + when(r.checkedAt))));
    pick(factors.some(f => f.id === chosen) ? chosen : r.first || (factors[0] && factors[0].id));
  }
  async function load(fresh) {
    if (!known) fill(head, waiting('Checking this PC'));
    try {
      known = await api('health.get', { fresh: !!fresh }); if (!page.isConnected) return; show(known);
      if (!known.factors.some(f => f.id === 'heat') && !waited) { waited = true; later = setTimeout(() => load(), 10500); }   // the temperature can take a moment to be found after the app opens
    }
    catch (e) { if (!page.isConnected) return; if (known) failed(e); else { fill(head, problem(e, () => load(true))); } }
  }

  // ---- right now ----
  const tiles = {};
  const tile = (id, iconName, title, unit) => { const value = h('b', { class: 'num' }), text = h('span', { class: 'small muted ellipsis' }), line = spark(60, unit === '%' ? 100 : null); tiles[id] = { value, text, line }; return h('div', { class: 'card ov-tile' }, h('div', { class: 'ov-tile-top' }, icon(iconName), title), h('div', { class: 'ov-tile-value' }, value), line, text); };
  fill(now, tile('cpu', 'cpu', 'Processor', '%'), tile('memory', 'memory', 'Memory', '%'), tile('gpu', 'gpu', 'Graphics', '%'), tile('disk', 'drive', 'Drive', '%'), tile('net', 'wifi', 'Internet'));
  const put = (id, value, text, point) => { const t = tiles[id]; t.value.textContent = value; t.text.textContent = text; t.text.title = text; t.line.push(point); };
  const rate = b => b == null ? 'Unknown' : size(b) + '/s';
  const endLive = watchActivity(page, 2000, s => {

    const top = s.topCpu && s.topCpu[0], big = s.topMemory && s.topMemory[0];
    put('cpu', pct(s.cpuPercent), [s.cpuTempC != null && Math.round(s.cpuTempC) + '°C', s.cpuMhz && (s.cpuMhz / 1000).toFixed(1) + ' GHz', top && 'Busiest: ' + top.name].filter(Boolean).join(' · '), s.cpuPercent);
    put('memory', pct(s.memoryPercent), size(s.memoryUsedBytes) + ' of ' + size(s.memoryTotalBytes) + (big ? ' · Most: ' + big.name : ''), s.memoryPercent);
    put('gpu', s.gpuAsleep ? 'Asleep' : pct(s.gpuPercent), s.gpuAsleep ? 'Wakes up for video and games' : [s.gpuTempC != null && Math.round(s.gpuTempC) + '°C', s.gpuMemoryUsedBytes != null && size(s.gpuMemoryUsedBytes) + ' in use'].filter(Boolean).join(' · '), s.gpuPercent);
    put('disk', pct(s.diskPercent), 'Read ' + rate(s.diskReadBps) + ' · Write ' + rate(s.diskWriteBps), s.diskPercent);
    put('net', rate(s.netDownBps), 'Upload ' + rate(s.netUpBps), s.netDownBps);
  });

  // ---- start ----
  if (known) show(known);
  load();
  api('cleaner.state').then(s => { last = s.result ? { at: s.result.scannedAt, safeBytes: s.result.safeBytes } : s.last; if (chosen === 'storage') pick('storage'); }).catch(() => {});
  return () => { endLive(); clearTimeout(later); };
}
