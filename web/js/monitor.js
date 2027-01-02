import { h, fill, api, on } from './core.js';
import { button, icon, mark, meter, toggle } from './ui.js';
import { sampleCount, sampler } from './performance.js';

// Shared across page changes, cleared when this window closes.
let slow = false, minimized = false, latest = null, previous = null;
let handle = null;
const clock = new Intl.DateTimeFormat('en-US', { hour: 'numeric', minute: '2-digit', second: '2-digit' });
const time = at => clock.format(at);
on('app.minimized', value => { minimized = value; handle?.refresh(); });

export function refreshControl() {
  const control = toggle('Slow Refresh', slow, enabled => {
    slow = enabled;
    handle?.changeRate();
  });
  return h('div', { class: 'pc-rate', title: 'Use a 10-second interval on Overview and Optimizer until PC Care closes. A running check still samples every 3 seconds.' },
    control, h('span', null, 'Slow Refresh'), h('span', { class: 'small muted' }, '10 sec'));
}

export function watchActivity(page, normalMs, update, panel = null) {
  let message = '';
  const session = sampler({
    read: () => api('live.get'), update, normalMs, slow: () => slow,
    hidden: () => document.hidden || minimized || !page.isConnected,
    notify: event => {
      if (!panel) return;
      if (event.done != null) {
        if (!panel.querySelector('.pc-stop')) {
          const stop = button('Stop', () => session.stop(), { icon: 'stop' });
          stop.classList.add('pc-stop');
          fill(panel, header('Keep this page visible while you work. Readings are taken every 3 seconds.', stop),
            h('div', { class: 'pc-progress', role: 'status' }));
        }
        fill(panel.querySelector('.pc-progress'), meter(event.done * 100 / sampleCount, { label: 'Check Progress' }),
          h('span', { class: 'small num soft' }, event.done + ' of ' + sampleCount + ' readings'));
        return;
      }
      if (event.report) {
        previous = latest;
        latest = { at: Date.now(), metrics: event.report };
      }
      message = event.message;
      draw();
    }
  });
  handle = session;
  document.addEventListener('visibilitychange', session.refresh);
  if (panel) draw();
  return () => {
    document.removeEventListener('visibilitychange', session.refresh);
    session.close();
    if (handle === session) handle = null;
  };

  function header(text, ...actions) {
    return h('div', { class: 'pc-top' }, h('span', { class: 'pc-icon' }, icon('cpu')),
      h('div', { class: 'grow' }, h('h2', null, 'Performance Check'), h('p', { class: 'small soft' }, text)),
      h('div', { class: 'pc-actions' }, actions));
  }
  function draw() {
    const actions = [button(latest ? 'Check Again' : 'Start 30-Second Check', () => session.start(), { kind: 'main', icon: latest ? 'refresh' : 'play' })];
    if (latest) actions.unshift(button('Clear', () => { latest = previous = null; message = ''; draw(); }));
    const text = latest ? 'Average use at ' + time(latest.at) + (previous ? ' compared with ' + time(previous.at) + '. Changes are in percentage points.' : '. Repeat under the same workload to compare.')
      : 'See what stays busy while you work. No apps are closed and no Windows settings change.';
    const hot = latest?.metrics.filter(m => m.sustained) || [];
    const missing = latest?.metrics.some(m => m.average == null && !m.asleep);
    fill(panel, header(text, ...actions), message && h('p', { role: 'status', class: 'pc-info small' }, message),
      latest && h('div', { class: 'pc-summary' }, latest.metrics.map((m, i) => tile(m, previous?.metrics[i]))),
      latest && h('div', { class: 'pc-advice', role: 'status' },
        hot.length ? hot.map(m => h('div', null, mark('warning'), h('p', null,
          h('b', null, m.label + ' reached ' + m.limit + '% or more in ' + m.high + ' of ' + m.available + ' readings. '),
          m.leader && [h('bdi', null, m.leader), ' often led the list. '], m.tip))) :
          h('div', null, mark(missing ? 'info' : 'good'), h('p', null, 'No sustained high use in the available readings. If work feels slow, repeat the check during the slowdown.')),
        h('p', { class: 'small soft' }, 'High use can be normal during heavy work. Results stay in this window until you clear them or close PC Care.')));
  }
  function tile(m, old) {
    const delta = m.average == null || old?.average == null ? null : m.average - old.average;
    return h('div', { class: 'pc-stat', title: m.id === 'gpu' ? 'Busiest active graphics adapter at each reading' : null },
      h('div', { class: 'pc-label' }, icon(m.id === 'disk' ? 'drive' : m.id), m.label),
      h('div', { class: 'pc-reading num' }, h('b', null, m.average == null ? (m.asleep ? 'Asleep' : 'N/A') : m.average + '%'),
        delta != null && h('span', { class: 'small soft' }, (delta > 0 ? '+' : '') + delta + (Math.abs(delta) === 1 ? ' pt' : ' pts'))),
      m.average != null && meter(m.average, { status: m.sustained ? 'warning' : '', label: m.label + ' Average' }),
      h('p', { class: 'small muted' }, m.average == null ? (m.asleep ? 'GPU idle' : 'Too few readings') : 'Peak ' + m.peak + '%' + (m.available < sampleCount ? ' · ' + m.available + ' readings' : '')));
  }
}
