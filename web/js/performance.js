// Read-only analysis. Limits are review hints, not a hardware diagnosis.
export const sampleCount = 10;
export const metrics = [
  { id: 'cpu', label: 'Processor', limit: 85, top: 'topCpu',
    tip: 'Let an active export or build finish before starting another heavy task.' },
  { id: 'memory', label: 'Memory', limit: 85, top: 'topMemory',
    tip: 'Save your work and close only tabs or documents you no longer need.' },
  { id: 'gpu', label: 'Graphics', limit: 90,
    tip: 'For video editing, try a lower preview quality while keeping your export settings.' },
  { id: 'disk', label: 'Drive', limit: 90,
    tip: 'Wait for large transfers to finish before starting a recording or another copy.' }
];

// On hybrid systems the dedicated GPU can sleep while integrated graphics is busy.
// Use the busiest adapter in each interval. Never add their percentages together.
function asleep(s) {
  return s.gpus?.length ? s.gpus.every(g => g.asleep === true) : s.gpuAsleep === true;
}
function reading(sample, id) {
  if (id === 'gpu') {
    if (asleep(sample)) return null;
    if (sample.gpus?.length) {
      const values = sample.gpus.filter(g => !g.asleep && Number.isFinite(g.percent) && g.percent >= 0 && g.percent <= 100);
      return values.length ? Math.max(...values.map(g => g.percent)) : null;
    }
  }
  if (id === 'memory' && sample.memoryTotalBytes === 0) return null;
  const n = sample[id + 'Percent'];
  return Number.isFinite(n) && n >= 0 && n <= 100 ? n : null;
}

export function summarize(samples) {
  return metrics.map(metric => {
    const { id, limit, top } = metric;
    const values = [], leaders = new Map();
    let high = 0;
    for (const s of samples) {
      const value = reading(s, id);
      if (value == null) continue;
      values.push(value);
      if (value < limit) continue;
      high++;
      const name = top && s[top]?.[0]?.name;
      if (typeof name === 'string' && name) leaders.set(name, (leaders.get(name) || 0) + 1);
    }
    const enough = values.length >= 8;
    const sustained = enough && high >= 6;
    const leader = [...leaders].find(([, hits]) => hits > high / 2);
    return { ...metric, high, sustained, available: values.length,
      asleep: id === 'gpu' && samples.length > 0 && samples.every(asleep),
      average: enough ? Math.round(values.reduce((a, b) => a + b, 0) / values.length) : null,
      peak: values.length ? Math.round(Math.max(...values)) : null,
      leader: sustained && leader ? leader[0] : null };
  });
}

// One sampler for the existing live cards and the optional check. Discard the
// first reading so no measurements predate the user's click. Never overlap calls.
export function sampler({ read, update, notify, normalMs, slow, hidden,
  now = () => performance.now(), schedule = setTimeout, cancel = clearTimeout }) {
  let active = true, busy = false, timer, run = null, immediate = false;
  function finish(message, report) {
    run = null;
    notify({ message, report });
  }
  function arm(delay) {
    cancel(timer);
    if (active && !hidden()) timer = schedule(tick, delay);
  }
  async function tick() {
    if (!active || hidden() || busy) return;
    busy = true;
    const current = run;
    const started = now();
    try {
      const s = await read();
      if (!active || hidden()) return;
      if (!s) throw new Error('Missing sample');
      update(s);
      if (current && current === run) {
        const t = now();
        if (current.last != null && t - current.last > 6500) {
          finish('The readings were interrupted. Start a fresh check.');
        } else {
          if (current.last != null) current.samples.push(s);
          current.last = t;
          if (current.samples.length === sampleCount) {
            const report = summarize(current.samples);
            if (report.every(m => m.average == null)) finish('Not enough readings. Try again later.');
            else finish('', report);
          } else notify({ done: current.samples.length });
        }
      }
    } catch {
      if (active && current && current === run) finish('Could not read activity. Try the check again.');
    } finally {
      busy = false;
      if (active) {
        const wait = run ? 3000 : slow() ? 10000 : normalMs;
        arm(immediate ? 0 : Math.max(750, wait - (now() - started)));
        immediate = false;
      }
    }
  }
  function refresh() {
    if (!active) return;
    cancel(timer);
    if (hidden()) {
      immediate = false;
      if (run) finish('Check stopped while the window was hidden. Start again when ready.');
    } else if (busy) immediate = true;
    else arm(0);
  }
  refresh();
  return {
    start() {
      if (!active || run || hidden()) return;
      run = { last: null, samples: [] };
      notify({ done: 0 });
      refresh();
    },
    stop() { if (run) { finish('Check stopped. Partial results were discarded.'); arm(slow() ? 10000 : normalMs); } },
    refresh,
    changeRate() { if (!run && !busy) arm(slow() ? 10000 : normalMs); },
    close() { active = false; run = null; cancel(timer); }
  };
}
