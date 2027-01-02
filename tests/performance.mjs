import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
const source = readFileSync(new URL('../web/js/performance.js', import.meta.url));
const { sampler, summarize } = await import('data:text/javascript;base64,' + source.toString('base64'));
const report = make => Object.fromEntries(summarize(Array.from({ length: 10 }, (_, i) => make(i))).map(m => [m.id, m]));

test('a spike alone is not sustained use', () => {
  const r = report(i => ({ cpuPercent: i === 1 ? 100 : 10 }));
  assert.equal(r.cpu.average, 19);
  assert.equal(r.cpu.peak, 100);
  assert.equal(r.cpu.sustained, false);
});
test('six high readings, repeated leader, no guesses from tied lists', () => {
  const r = report(i => ({ cpuPercent: i < 6 ? 85 : 30, memoryPercent: 92,
    topCpu: [{ name: i < 4 ? 'A' : 'B' }], topMemory: [{ name: i < 5 ? 'C' : 'D' }] }));
  assert.equal(r.cpu.sustained, true);
  assert.equal(r.cpu.leader, 'A');
  assert.equal(r.memory.leader, null);
});
test('missing, invalid and sparse readings are not zeros', () => {
  const r = report(i => ({ diskPercent: i < 7 ? 100 : null, cpuPercent: NaN, memoryPercent: 0, memoryTotalBytes: 0, gpuPercent: 103 }));
  for (const metric of Object.values(r)) {
    assert.equal(metric.average, null);
    assert.equal(metric.sustained, false);
  }
  assert.equal(report(i => ({ cpuPercent: i < 8 ? 20 : -1 })).cpu.average, 20);
});
test('hybrid graphics, sleeping adapters and unavailable readings', () => {
  const gpu = gpus => report(() => ({ gpus, gpuAsleep: true })).gpu;
  assert.equal(gpu([{ asleep: true }, { percent: 32 }]).average, 32);
  assert.equal(gpu([{ percent: 60 }, { percent: 80 }]).average, 80);
  assert.equal(gpu([{ asleep: true }]).asleep, true);
  assert.equal(gpu([{ percent: null }]).average, null);
});

function rig() {
  let clock = 0, tasks = new Map(), id = 0;
  const r = { events: [], updates: 0, reads: 0, slow: false, hidden: false, read: () => ({ cpuPercent: 20 }) };
  r.session = sampler({ read: () => { r.reads++; return r.read(); }, update: () => r.updates++,
    notify: e => r.events.push(e), normalMs: 2000, slow: () => r.slow, hidden: () => r.hidden,
    now: () => clock, schedule: (fn, delay) => { tasks.set(++id, { fn, at: clock + delay }); return id; },
    cancel: key => tasks.delete(key) });
  r.step = async (late = 0) => {
    assert.equal(tasks.size, 1);
    const [key, { fn, at }] = [...tasks][0]; tasks.delete(key); clock = at + late; await fn();
  };
  r.pending = () => tasks.size;
  r.clock = () => clock;
  return r;
}
test('10 readings in 30 seconds with a discarded warmup and single timer', async () => {
  const r = rig();
  r.slow = true; r.session.start(); r.session.start();
  r.read = () => ({ cpuPercent: r.reads === 1 ? 100 : 20 });
  for (let i = 0; i < 11; i++) await r.step();
  assert.equal(r.clock(), 30000);
  assert.equal(r.events.at(-1).report[0].average, 20);
  assert.equal(r.updates, 11);
  await r.step(); assert.equal(r.clock(), 40000);
});
test('slow refresh and hidden mode avoid unnecessary reads', async () => {
  const r = rig(); await r.step(); await r.step(); assert.equal(r.clock(), 2000);
  r.slow = true; r.session.changeRate(); await r.step(); assert.equal(r.clock(), 12000);
  r.session.start(); await r.step(); r.hidden = true; r.session.refresh();
  assert.equal(r.pending(), 0); assert.match(r.events.at(-1).message, /hidden/);
  r.hidden = false; r.session.refresh(); await r.step(); assert.equal(r.pending(), 1);
  r.session.close(); assert.equal(r.pending(), 0);
});
test('stops, failed readings and long gaps discard partial results', async () => {
  const r = rig();
  r.session.start(); await r.step(); r.session.stop();
  assert.match(r.events.at(-1).message, /stopped/);
  r.session.start(); await r.step(); await r.step(6000);
  assert.match(r.events.at(-1).message, /interrupted/);
  r.read = () => { throw Error(); };
  r.session.start(); await r.step(); assert.match(r.events.at(-1).message, /Could not read/);
  assert.ok(r.events.every(e => !e.report));
});
test('no overlap, no updates on a closed page', async () => {
  const r = rig(); let finish;
  r.read = () => new Promise(resolve => { finish = resolve; });
  const inFlight = r.step();
  r.session.start(); r.session.refresh(); assert.equal(r.pending(), 0); r.session.close();
  finish({ cpuPercent: 10 }); await inFlight;
  assert.equal(r.updates, 0); assert.equal(r.pending(), 0);
});
