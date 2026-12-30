// Talks to the app, builds page elements, and writes numbers and times the same way everywhere.

const bridge = window.chrome && window.chrome.webview;
const waiting = new Map(), listeners = new Map();
let nextId = Date.now();   // never a number again that the page used before it was loaded again

export class AppError extends Error {
  constructor(e) { super(e.message); this.kind = e.kind; }   // kind: "user" (say it as it is), "stopped", "fault"
  get stopped() { return this.kind === 'stopped'; }
}

// api('cleaner.scan', {}, { signal }) -> promise of the answer. Aborting the signal stops the work in the app.
export function api(method, params = {}, { signal } = {}) {
  return new Promise((resolve, reject) => {
    if (signal && signal.aborted) return reject(new AppError({ kind: 'stopped', message: 'Stopped.' }));
    const id = nextId++;
    waiting.set(id, { resolve, reject });
    if (signal) signal.addEventListener('abort', () => bridge.postMessage({ cancel: id }), { once: true });
    bridge.postMessage({ id, method, params });
  });
}

// on('cleaner.progress', data => ...) -> a function that stops listening.
export function on(event, fn) {
  if (!listeners.has(event)) listeners.set(event, new Set());
  listeners.get(event).add(fn);
  return () => listeners.get(event).delete(fn);
}
export function emit(event, data) { for (const fn of [...(listeners.get(event) || [])]) fn(data); }

bridge.addEventListener('message', e => {
  const m = e.data;
  if (m.event) return emit(m.event, m.data);
  const w = waiting.get(m.id); if (!w) return;
  waiting.delete(m.id);
  if (m.ok) w.resolve(m.result); else w.reject(new AppError(m.error || {}));
});

// ---- elements ----
// h('div', { class: 'card', onclick: fn }, 'text', child, [more]) ; text always goes in as text, never as HTML.
export function h(tag, props, ...kids) {
  const el = tag === 'svg' || SVG.has(tag) ? document.createElementNS('http://www.w3.org/2000/svg', tag) : document.createElement(tag);
  for (const [k, v] of Object.entries(props || {})) {
    if (v == null || v === false) continue;
    if (k.startsWith('on')) el.addEventListener(k.slice(2), v);
    else if (k === 'style' && typeof v === 'object') for (const [p, x] of Object.entries(v)) p.startsWith('--') ? el.style.setProperty(p, x) : (el.style[p] = x);
    else if (k === 'dataset') Object.assign(el.dataset, v);
    else if (k === 'checked' || k === 'value' || k === 'indeterminate' || k === 'disabled' && tag !== 'svg') el[k] = v;
    else el.setAttribute(k, v === true ? '' : v);
  }
  add(el, kids);
  return el;
}
const SVG = new Set(['g', 'path', 'circle', 'rect', 'line', 'polyline', 'polygon', 'text', 'defs', 'pattern', 'clipPath', 'ellipse', 'tspan', 'use']);
export function add(el, kids) { for (const k of [kids].flat(9)) if (k != null && k !== false && k !== '') el.append(k.nodeType ? k : document.createTextNode(k)); return el; }
export function fill(el, ...kids) { el.replaceChildren(); return add(el, kids); }
export const $ = (selector, root = document) => root.querySelector(selector);

// ---- numbers and times ----
const plain = new Intl.NumberFormat('en-US');
export const num = n => n == null ? 'Unknown' : plain.format(n);
export function sizeParts(bytes) {
  if (bytes == null) return ['Unknown', ''];
  if (bytes < 1024) return [String(Math.round(bytes)), 'B'];
  const units = ['KB', 'MB', 'GB', 'TB']; let v = bytes / 1024, i = 0;
  while (v >= 1023.5 && i < 3) { v /= 1024; i++; }
  return [v >= 100 || i === 0 ? v.toFixed(0) : v.toFixed(1), units[i]];
}
export const size = bytes => sizeParts(bytes).join(' ').trim();
export const percent = (part, whole) => whole ? Math.max(0, Math.min(100, part / whole * 100)) : 0;
export const pct = n => n == null ? 'Unknown' : (n > 0 && n < 1 ? 'Under 1%' : Math.round(n) + '%');
export const count = (n, one, many) => num(n) + ' ' + (n === 1 ? one : many || one + 's');

const day = new Intl.DateTimeFormat('en-US', { month: 'long', day: 'numeric', year: 'numeric' }), shortDay = new Intl.DateTimeFormat('en-US', { month: 'short', day: 'numeric' }), clock = new Intl.DateTimeFormat('en-US', { hour: 'numeric', minute: '2-digit' });
export const date = ms => ms == null ? 'Unknown' : day.format(ms);
export const dateShort = ms => ms == null ? '' : new Date(ms).getFullYear() === new Date().getFullYear() ? shortDay.format(ms) : shortDay.format(ms) + ', ' + new Date(ms).getFullYear();
export const time = ms => ms == null ? '' : clock.format(ms);
export function when(ms) {
  if (ms == null) return 'Unknown';
  const midnight = new Date(); midnight.setHours(0, 0, 0, 0);
  if (ms >= +midnight) return 'Today, ' + time(ms);
  if (ms >= +midnight - 864e5) return 'Yesterday, ' + time(ms);
  return date(ms) + ', ' + time(ms);
}
export function ago(ms) {
  if (ms == null) return 'Unknown';
  const m = Math.max(0, Date.now() - ms) / 6e4;
  if (m < 1.5) return 'Just Now';
  if (m < 60) return Math.round(m) + ' Minutes Ago';
  if (m < 1440) { const x = Math.round(m / 60); return x + (x === 1 ? ' Hour Ago' : ' Hours Ago'); }
  const d = Math.round(m / 1440); if (d < 45) return d + (d === 1 ? ' Day Ago' : ' Days Ago');
  if (d < 700) { const x = Math.round(d / 30.4); return x + ' Months Ago'; }
  return Math.round(d / 365) + ' Years Ago';
}
export function duration(minutes) {
  if (minutes == null) return 'Unknown';
  const m = Math.max(0, Math.round(minutes)), hrs = Math.floor(m / 60), min = m % 60;
  return hrs ? hrs + ' hr' + (min ? ' ' + min + ' min' : '') : min + ' min';
}
export const seconds = s => s == null ? '' : s < 90 ? Math.max(1, Math.round(s)) + ' Seconds' : Math.round(s / 60) + ' Minutes';

// Runs fn every ms while the window can be seen; returns a function that ends it.
export function every(ms, fn) {
  let live = true, timer;
  const tick = async () => { if (!live) return; if (!document.hidden) try { await fn(); } catch { } if (live) timer = setTimeout(tick, ms); };
  tick(); return () => { live = false; clearTimeout(timer); };
}
