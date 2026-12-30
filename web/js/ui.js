// Shared parts every page uses: buttons, checkboxes, status pills, sheets, dialogs, messages, meters and charts.
import { h, fill, api, size, sizeParts, num, pct } from './core.js';
import { icon, mark } from './icons.js';
export { icon, mark };

export const STATUS = { good: 'Good', warning: 'Worth A Look', serious: 'Needs Attention', critical: 'Act Now', info: 'Info' };

// button('Scan', fn, { kind: 'main', icon: 'search' }) ; a promise returned by fn keeps the button off until it is done.
export function button(label, onclick, o = {}) {
  const b = h('button', { type: 'button', class: ['btn', o.kind, o.size].filter(Boolean).join(' '), disabled: !!o.disabled, title: o.title, 'aria-label': o.label }, o.icon && icon(o.icon), label);
  let busy = false;   // not "disabled": that would throw the keyboard focus away
  b.addEventListener('click', async e => {
    e.stopPropagation(); if (busy) return; let r; try { r = onclick && onclick(e); } catch (x) { failed(x); return; }
    if (r && r.then) { busy = true; b.setAttribute('aria-disabled', 'true'); try { await r; } catch (x) { failed(x); } finally { busy = false; b.removeAttribute('aria-disabled'); } }
  });
  return b;
}
export const iconButton = (name, label, onclick) => h('button', { type: 'button', class: 'icon-btn', title: label, 'aria-label': label, onclick: e => { e.stopPropagation(); onclick(e); } }, icon(name));
export const link = (label, onclick) => h('button', { type: 'button', class: 'link', onclick: e => { e.stopPropagation(); onclick(e); } }, label);

export function checkbox(label, checked, onchange, o = {}) {
  const input = h('input', { type: 'checkbox', 'aria-label': label, checked: !!checked, indeterminate: !!o.partly, disabled: !!o.disabled, onclick: e => e.stopPropagation(), onchange: e => onchange && onchange(input.checked, e) });
  const el = h('span', { class: 'check' }, input, h('i', null, icon('check'))); el.input = input; return el;
}
// The change is shown at once and taken back when the app says it did not work.
export function toggle(label, checked, onchange, o = {}) {
  const input = h('input', { type: 'checkbox', role: 'switch', 'aria-label': label, checked: !!checked, disabled: !!o.disabled, onchange: async () => { const want = input.checked; input.disabled = true; try { await onchange(want); } catch (x) { input.checked = !want; failed(x); } finally { input.disabled = !!o.disabled; } } });
  const el = h('span', { class: 'switch' }, input, h('i')); el.input = input; return el;
}
export function tabs(items, chosen, onchange) {
  const el = h('div', { class: 'tabs', role: 'tablist' });
  const draw = id => fill(el, items.map(t => h('button', { type: 'button', role: 'tab', 'aria-selected': String(t.id === id), onclick: () => { draw(t.id); onchange(t.id); } }, t.title)));
  draw(chosen); return el;
}
export function searchField(placeholder, oninput) {
  let timer; const input = h('input', { type: 'text', placeholder, 'aria-label': placeholder, spellcheck: 'false', oninput: () => { clearTimeout(timer); timer = setTimeout(() => oninput(input.value.trim()), 160); } });
  return h('label', { class: 'field' }, icon('search'), input);
}
export const select = (label, options, chosen, onchange) => { const s = h('select', { class: 'select', 'aria-label': label, onchange: () => onchange(s.value) }, options.map(o => h('option', { value: o.id, selected: o.id === chosen }, o.title))); return s; };

export const pill = (status, label) => h('span', { class: 'pill ' + status }, mark(status), label || STATUS[status]);
export const note = (status, ...kids) => h('div', { class: 'note ' + status, role: status === 'critical' ? 'alert' : null }, status === 'copper' ? icon('shield') : mark(status), h('div', null, kids));
export const empty = (iconName, title, text, ...actions) => h('div', { class: 'empty' }, icon(iconName), h('h2', null, title), text && h('p', null, text), actions.length > 0 && h('div', { style: { display: 'flex', gap: '10px', marginTop: '8px' } }, actions));
export const waiting = text => h('div', { class: 'waiting', role: 'status' }, meter(0, { busy: true }), h('span', null, text));
export const figure = bytes => { const [n, u] = sizeParts(bytes); return h('span', { class: 'figure' }, n, h('small', null, u)); };

export function meter(value, o = {}) {
  return h('div', { class: ['meter', o.status, o.busy && 'busy'].filter(Boolean).join(' '), role: 'meter', 'aria-valuemin': 0, 'aria-valuemax': 100, 'aria-valuenow': o.busy ? null : Math.round(value), 'aria-label': o.label }, h('i', { style: { width: Math.max(0, Math.min(100, value)) + '%' } }));
}

// Page heading with its buttons on the right.
export const top = (title, text, ...actions) => h('div', { class: 'top' }, h('div', null, h('h1', null, title), text && h('p', null, text)), actions.length > 0 && h('div', { class: 'actions' }, actions));
export const card = (title, body, ...actions) => h('section', { class: 'card' }, h('header', null, h('h2', null, title), actions), h('div', { class: 'body' }, body));

// ---- messages ----
// With { stay: true } a message stays until the owner closes it or the caller removes it.
export function toast(status, text, action, { stay, onclose } = {}) {
  const el = h('div', { class: 'toast', role: 'status' }, mark(status), h('div', { class: 'grow' }, h('div', null, text), action && link(action.label, () => { el.remove(); action.run(); })), iconButton('close', 'Close', () => { el.remove(); if (onclose) onclose(); }));
  document.getElementById('toasts').append(el); if (!stay) setTimeout(() => el.remove(), action ? 12000 : status === 'good' ? 5000 : 9000); return el;
}
export function failed(e) { if (e && e.stopped) return; if (!(e && e.kind)) console.error(e); toast(e && e.kind === 'user' ? 'warning' : 'serious', e && e.kind ? e.message : 'Something in this window did not work. Open the page again.'); }
export const problem = (e, retry) => h('div', { class: 'card pad' }, note(e.kind === 'user' ? 'warning' : 'serious', h('p', null, e.kind ? e.message : 'This page could not be shown.'), retry && h('div', { style: { marginTop: '8px' } }, link('Try Again', retry))));

// ---- sheets and dialogs ----
// Keeps the keyboard inside, closes with Escape or a click beside it, and gives the focus back afterwards. A click in the first
// moment is not meant for it: it is the second half of the double click that opened it. veil.locked: it cannot be closed for now.
function layer(panel, onclose) {
  const before = document.activeElement, opened = performance.now(), early = () => performance.now() - opened < 600;
  const veil = h('div', { class: 'veil', onpointerdown: e => { if (e.target === veil && !veil.locked && !early()) close(); } }, panel);
  veil.addEventListener('click', e => { if (early()) { e.stopPropagation(); e.preventDefault(); } }, true);
  const keys = e => {
    if (veil !== [...document.querySelectorAll('.veil')].pop()) return;   // only the one on top
    if (e.key === 'Escape' && !veil.locked) { e.preventDefault(); close(); }
    if (e.key === 'Tab') { const f = [...panel.querySelectorAll('button, input, select, [tabindex="0"]')].filter(x => !x.disabled && x.offsetParent); if (!f.length) return e.preventDefault(); const at = f.indexOf(document.activeElement), out = !panel.contains(document.activeElement), to = e.shiftKey ? (at <= 0 ? f.length - 1 : -1) : at === f.length - 1 || out ? 0 : -1; if (to >= 0) { e.preventDefault(); f[to].focus(); } }
  };
  function close(result) { if (!veil.isConnected) return; document.removeEventListener('keydown', keys, true); veil.remove(); if (before && before.isConnected) before.focus({ preventScroll: true }); if (onclose) onclose(result); }
  document.addEventListener('keydown', keys, true); document.body.append(veil); panel.focus({ preventScroll: true });
  return { close, veil, panel };
}
// sheet({ title, text, body, footer: close => [buttons] }) ; body may be an element or close => element.
export function sheet({ title, text, body, footer, onclose }) {
  let l; const close = r => { if (!l.veil.locked) l.close(r); };
  const panel = h('section', { class: 'sheet', role: 'dialog', 'aria-modal': 'true', 'aria-label': title, tabindex: '-1' }, h('header', null, h('div', null, h('h2', null, title), text && h('p', null, text)), iconButton('close', 'Close', () => close())), h('div', { class: 'body' }, typeof body === 'function' ? body(close) : body), footer && h('footer', null, footer(close)));
  l = layer(panel, onclose); return l;
}
// Resolves true only when the owner presses the named button.
export function confirm({ title, text, action, kind = 'main', details, cancel = 'Cancel' }) {
  return new Promise(done => {
    let answer = false, l;
    const panel = h('section', { class: 'dialog', role: 'alertdialog', 'aria-modal': 'true', 'aria-label': title, tabindex: '-1' }, h('header', null, h('div', null, h('h2', null, title))), h('div', { class: 'body' }, text && h('p', null, text), details), h('footer', null, button(cancel, () => l.close()), button(action, () => { answer = true; l.close(); }, { kind })));
    l = layer(panel, () => done(answer));
  });
}
export const openSettings = page => api('app.openSettings', { page }).catch(failed);

// ---- charts ----
let tipEl;
export function tip(e, strong, ...lines) {
  if (!tipEl) document.body.append(tipEl = h('div', { class: 'tip', role: 'tooltip' }));
  tipEl.hidden = false; fill(tipEl, h('b', null, strong), lines.map(l => l && h('div', null, l)));
  const at = e.clientX != null && e.type !== 'focus' ? { x: e.clientX, y: e.clientY } : (r => ({ x: r.left + r.width / 2, y: r.top }))(e.target.getBoundingClientRect()), b = tipEl.getBoundingClientRect();
  tipEl.style.left = Math.max(8, Math.min(innerWidth - b.width - 8, at.x + 14)) + 'px'; tipEl.style.top = Math.max(8, at.y - b.height - 12) + 'px';
}
export function untip() { if (tipEl) tipEl.hidden = true; }
export const hasTip = (el, strong, ...lines) => { const show = e => tip(e, typeof strong === 'function' ? strong() : strong, ...lines.map(l => typeof l === 'function' ? l() : l)); el.addEventListener('pointermove', show); el.addEventListener('focus', show); el.addEventListener('pointerleave', untip); el.addEventListener('blur', untip); return el; };

// Ranked bars, one hue: [{ title, value, text, detail, icon, onclick }]. The bar sits under the name, the number beside it.
export function bars(items, o = {}) {
  const max = Math.max(...items.map(i => i.value), 1);
  return h('ul', { class: 'bars' }, items.map(i => {
    const inside = [i.icon && icon(i.icon), h('span', { class: 'grow' }, h('span', { class: 'bar-top' }, h('span', { class: 'ellipsis' }, i.title), h('span', { class: 'num strong nowrap' }, i.text || size(i.value))), h('span', { class: 'bar-line' }, h('i', { style: { width: Math.max(.6, i.value / max * 100) + '%' } })), i.detail && h('span', { class: 'small muted' }, i.detail)), i.onclick && icon('right', { class: 'go' })];
    return h('li', null, i.onclick ? h('button', { type: 'button', onclick: i.onclick }, inside) : h('div', null, inside));
  }));
}

// A small line of recent values, 0 to 100 unless max is given. spark.push(v) adds one and redraws.
export function spark(points = 60, max = 100) {
  const values = [], area = h('path', { fill: 'var(--teal)', opacity: '.12' }), stroke = h('path', { fill: 'none', stroke: 'var(--teal)', 'stroke-width': 2, 'stroke-linejoin': 'round', 'vector-effect': 'non-scaling-stroke' });
  const el = h('svg', { class: 'spark', viewBox: '0 0 100 32', preserveAspectRatio: 'none', 'aria-hidden': 'true' }, area, stroke);
  el.push = v => {
    values.push(v == null ? null : v); if (values.length > points) values.shift();
    const top = max || Math.max(1, ...values.filter(x => x != null)) * 1.15, step = 100 / (points - 1), from = points - values.length;
    let d = '', first = null, last = null; values.forEach((x, i) => { if (x == null) return; const px = ((from + i) * step).toFixed(2), py = (31 - Math.min(1, x / top) * 29).toFixed(2); d += (d ? 'L' : 'M') + px + ' ' + py; if (first == null) first = px; last = px; });
    stroke.setAttribute('d', d); area.setAttribute('d', d ? d + 'L' + last + ' 32L' + first + ' 32Z' : '');
  };
  return el;
}

// One line over time with a crosshair, a dashed reference line, and the same numbers as a table.
// lineChart({ points: [{ at, value }], format, height, reference: { value, name }, min, max, label })
export function lineChart({ points, format = num, axis = format, height = 220, reference, min = 0, max, label, dateFormat }) {
  const wrap = h('div', { class: 'chart' }); if (points.length < 2) return empty('history', 'Not Enough History Yet', 'The line appears after a few more days of use.');
  const draw = () => {
    const W = wrap.clientWidth || 640, H = height, pad = { l: 58, r: 16, t: 14, b: 26 }, x0 = points[0].at, x1 = points[points.length - 1].at;
    const hi = nice(Math.max(max || 0, reference ? reference.value : 0, ...points.map(p => p.value)) - min) + min, X = t => pad.l + (t - x0) / (x1 - x0 || 1) * (W - pad.l - pad.r), Y = v => H - pad.b - (v - min) / (hi - min) * (H - pad.t - pad.b);
    const ticks = [0, 1, 2, 3, 4].map(i => min + (hi - min) * i / 4), fmtX = dateFormat || (t => new Intl.DateTimeFormat('en-US', x1 - x0 > 300 * 864e5 ? { month: 'short', year: 'numeric' } : { month: 'short', day: 'numeric' }).format(t));
    const path = points.map((p, i) => (i ? 'L' : 'M') + X(p.at).toFixed(1) + ' ' + Y(p.value).toFixed(1)).join(''), last = points[points.length - 1];
    const cross = h('line', { stroke: 'var(--ink-3)', 'stroke-width': 1, y1: pad.t, y2: H - pad.b, visibility: 'hidden' }), dot = h('circle', { r: 5, fill: 'var(--teal)', stroke: 'var(--surface)', 'stroke-width': 2, visibility: 'hidden' });
    const move = e => { const box = svg.getBoundingClientRect(), t = x0 + ((e.clientX - box.left) / box.width * W - pad.l) / (W - pad.l - pad.r) * (x1 - x0); const p = points.reduce((a, b) => Math.abs(b.at - t) < Math.abs(a.at - t) ? b : a); show(p, e); };
    const show = (p, e) => { for (const [k, v] of [['x1', X(p.at)], ['x2', X(p.at)]]) cross.setAttribute(k, v); dot.setAttribute('cx', X(p.at)); dot.setAttribute('cy', Y(p.value)); cross.setAttribute('visibility', 'visible'); dot.setAttribute('visibility', 'visible'); tip(e, format(p.value), new Intl.DateTimeFormat('en-US', { dateStyle: 'medium' }).format(p.at), reference && reference.name + ': ' + format(reference.value)); };
    const hide = () => { cross.setAttribute('visibility', 'hidden'); dot.setAttribute('visibility', 'hidden'); untip(); };
    let at = points.length - 1;
    const svg = h('svg', { viewBox: `0 0 ${W} ${H}`, height: H, role: 'img', 'aria-label': label, tabindex: '0', onpointermove: move, onpointerleave: hide, onblur: hide, onfocus: e => show(points[at], e), onkeydown: e => { if (e.key === 'ArrowLeft') at = Math.max(0, at - 1); else if (e.key === 'ArrowRight') at = Math.min(points.length - 1, at + 1); else return; e.preventDefault(); show(points[at], { target: svg, type: 'focus' }); } },
      ticks.map((v, i) => [h('line', { class: i ? 'grid-line' : 'base', x1: pad.l, x2: W - pad.r, y1: Y(v), y2: Y(v) }), h('text', { x: pad.l - 9, y: Y(v) + 4, 'text-anchor': 'end' }, axis(v))]),
      [0, .33, .67, 1].map((f, i) => h('text', { x: X(x0 + (x1 - x0) * f), y: H - 7, 'text-anchor': i === 0 ? 'start' : i === 3 ? 'end' : 'middle' }, fmtX(x0 + (x1 - x0) * f))),
      reference && [h('line', { x1: pad.l, x2: W - pad.r, y1: Y(reference.value), y2: Y(reference.value), stroke: 'var(--ink-2)', 'stroke-width': 1.5, 'stroke-dasharray': '6 4' }), h('text', { x: W - pad.r, y: Y(reference.value) - 7, 'text-anchor': 'end', style: { fill: 'var(--ink-2)' } }, reference.name + ' ' + format(reference.value))],
      h('path', { d: path + `L${X(x1)} ${Y(min)}L${X(x0)} ${Y(min)}Z`, fill: 'var(--teal)', opacity: '.1' }), h('path', { d: path, fill: 'none', stroke: 'var(--teal)', 'stroke-width': 2, 'stroke-linejoin': 'round', 'stroke-linecap': 'round' }),
      cross, h('circle', { cx: X(last.at), cy: Y(last.value), r: 4.5, fill: 'var(--teal)', stroke: 'var(--surface)', 'stroke-width': 2 }), dot);
    fill(wrap, svg);
  };
  let width = 0; new ResizeObserver(() => requestAnimationFrame(() => { if (wrap.clientWidth && wrap.clientWidth !== width) { width = wrap.clientWidth; draw(); } })).observe(wrap);
  return wrap;
}
function nice(v) { const p = 10 ** Math.floor(Math.log10(v || 1)), n = v / p; return (n <= 1 ? 1 : n <= 2 ? 2 : n <= 4 ? 4 : n <= 6 ? 6 : n <= 8 ? 8 : 10) * p; }

// Every chart can also be read as a table.
export function withTable(chart, headings, rows) {
  const table = h('div', { hidden: true, style: { maxHeight: '260px', overflow: 'auto' } }, h('table', null, h('thead', null, h('tr', null, headings.map((t, i) => h('th', { class: i ? 'right' : null }, t)))), h('tbody', null, rows.map(r => h('tr', null, r.map((c, i) => h('td', { class: i ? 'right num' : null }, c)))))));
  const swap = link('Show As Table', () => { table.hidden = !table.hidden; chart.hidden = !chart.hidden; swap.textContent = table.hidden ? 'Show As Table' : 'Show As Chart'; });
  return h('div', null, chart, table, h('div', { class: 'small', style: { marginTop: '10px' } }, swap));
}
export { size, num, pct };
