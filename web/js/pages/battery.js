// Battery: how much it still holds, how that changed, and a guided calibration.
import { h, fill, api, on, every, num, pct, date, duration, time, when } from '../core.js';
import { button, icon, mark, note, pill, top, card, waiting, problem, lineChart, withTable, confirm, link, openSettings, toast } from '../ui.js';

const wh = mwh => mwh == null ? 'Unknown' : (mwh / 1000).toFixed(1) + ' Wh';
const steps = down => [['Charge To 100%', 'Plugged In'], ['Rest One Hour', 'Plugged In'], [`Use It Down To ${down}%`, 'Charger Out'], ['Charge To 100%', 'Plugged In'], ['Compare', 'Done For You']];

const roughly = m => m >= 30 ? Math.round(m / 5) * 5 : m;   // an estimate is not exact to the minute

export default function (page, app) {
  const hero = h('section', { class: 'card pad' }, waiting('Reading the battery')), chart = h('div'), calibrator = h('div'), tips = h('div');
  fill(page, top('Battery', 'How much charge the battery can still hold, and a calibration that makes its percentage honest again.'),
    hero, h('div', { class: 'section' }, calibrator), h('div', { class: 'grid bt-two section' }, chart, tips));

  const stops = [on('battery.calibration', drawCalibration), every(5000, async () => { const b = await api('battery.get'); if (page.isConnected) drawBattery(b); })];
  api('battery.get').then(drawBattery).catch(e => fill(hero, problem(e, () => app.go('battery'))));
  api('battery.calibration.state').then(drawCalibration).catch(e => fill(calibrator, problem(e)));
  api('battery.history').then(drawHistory).catch(e => fill(chart, card('Capacity Over Time', problem(e))));

  function drawBattery(b) {
    if (!page.isConnected) return;
    calibrator.hidden = chart.hidden = tips.hidden = !b.present;
    if (!b.present) return fill(hero, h('div', { class: 'empty' }, icon('battery'), h('h2', null, 'No Battery Found'), h('p', null, 'Windows does not see a battery in this PC.')));
    const health = b.healthPercent == null ? null : Math.min(100, b.healthPercent), full = health == null ? 100 : health, charged = full * (b.percent || 0) / 100;
    const weak = b.pluggedIn && b.rateMw < -500;   // the charger is in, but gives less than the PC uses
    const state = weak ? 'Plugged In, But Using The Battery' : b.charging ? 'Charging' : b.pluggedIn ? (b.percent >= 99 ? 'Full, Plugged In' : 'Plugged In, Not Charging') : 'On Battery';
    fill(hero, h('div', { class: 'bt-head' }, h('div', { class: 'grow' }, h('h2', null, b.headline), h('p', { class: 'soft' }, b.detail)), pill(b.status)),
      h('div', { class: 'bt-cell', role: 'img', 'aria-label': health == null ? `Charged ${b.percent}%` : `Holds ${Math.round(health)}% of what it held when new, charged ${b.percent}% now` }, h('i', { class: 'charged', style: { width: charged + '%' } }), h('i', { class: 'room', style: { width: full - charged + '%' } }), health != null && h('i', { class: 'lost', style: { width: 100 - full + '%' } })),
      h('div', { class: 'bt-legend small' }, h('span', null, h('i', { class: 'charged' }), `Charged Now, ${pct(b.percent)}`), h('span', null, h('i', { class: 'room' }), 'Room To Charge'), health != null && h('span', null, h('i', { class: 'lost' }), `${b.reading && !b.reading.steady ? 'Not Available Now' : 'Lost To Age'}, ${pct(100 - health)}`)),
      h('dl', { class: 'bt-facts' }, [['Right Now', state], ['Holds When Full', `${wh(b.fullChargeMwh)} Of ${wh(b.designMwh)}`], [b.pluggedIn && !weak ? 'Power Going In' : 'Power In Use', b.rateMw ? (Math.abs(b.rateMw) / 1000).toFixed(1) + ' W' : b.pluggedIn ? 'None Right Now' : 'Unknown'], [b.pluggedIn ? 'A Full Charge Lasts' : 'Time Left', b.pluggedIn ? b.estimateFullMinutes ? 'About ' + duration(roughly(b.estimateFullMinutes)) : 'Not Known Yet' : b.minutesLeft ? 'About ' + duration(roughly(b.minutesLeft)) : 'Not Known Yet'], b.cycleCount && ['Full Charges So Far', num(b.cycleCount)]].filter(Boolean).map(([k, v]) => h('div', null, h('dt', null, k), h('dd', null, v)))));
    fill(tips, card('Good To Know', h('ul', { class: 'bt-tips' }, b.tips.map(t => h('li', null, h('h3', null, t.title), h('p', { class: 'soft small' }, t.detail)))), button('Power Settings', () => openSettings('ms-settings:powersleep'), { size: 'tiny' })));
    if (blocked !== (b.calibrateBlockedReason || null) || extra !== (b.calibrateNote || null)) { blocked = b.calibrateBlockedReason || null; extra = b.calibrateNote || null; if (last) drawCalibration(last); }
  }
  let blocked = null, extra = null, last = null;

  function drawHistory(r) {
    const p = r.points; if (!page.isConnected) return;
    if (p.length < 2) return fill(chart, card('Capacity Over Time', h('p', { class: 'soft' }, 'Windows has not recorded enough yet. Look again in a few weeks.')));
    const points = p.map(x => ({ at: x.at, value: x.fullChargeMwh })), design = p[p.length - 1].designMwh, first = p[0], now = p[p.length - 1];
    fill(chart, card('Capacity Over Time', h('div', null, h('p', { class: 'soft', style: { marginBottom: '10px' } }, now.fullChargeMwh < first.fullChargeMwh ? `A full charge went from ${wh(first.fullChargeMwh)} to ${wh(now.fullChargeMwh)} since ${date(first.at)}.` : `A full charge is ${wh(now.fullChargeMwh)}.`),
      withTable(lineChart({ points, format: wh, axis: v => Math.round(v / 1000) + ' Wh', height: 250, reference: { value: design, name: 'When New' }, label: 'Full Charge Capacity Over Time' }), ['Date', 'Full Charge'], [...p].reverse().map(x => [date(x.at), wh(x.fullChargeMwh)])))));
  }

  // ---- calibration ----
  function drawCalibration(s) {
    if (!page.isConnected) return; if (last && last.active && !s.active) blocked = null;   // the one that was running has ended just now
    last = s; const at = s.active ? s.stepIndex : s.step === 'done' ? 5 : -1, down = s.drainTo || 10;
    const act = async (method, text) => { drawCalibration(await api(method)); if (text) toast('info', text); };
    fill(calibrator, h('section', { class: 'card' }, h('header', null, h('h2', null, 'Battery Calibrator'), s.active && pill('info', 'Running')), h('div', { class: 'body' },
      h('ol', { class: 'bt-steps' }, steps(down).map(([t, d], i) => h('li', { class: i < at ? 'done' : i === at ? 'now' : null, 'aria-current': i === at ? 'step' : null }, h('span', { class: 'node' }, i < at ? icon('check') : i + 1), h('b', null, t), h('span', { class: 'small muted' }, d)))),
      h('div', { class: 'bt-now' }, h('div', { class: 'grow' }, h('h3', null, s.title), h('p', { class: 'soft' }, s.message), s.active && h('p', { class: 'small muted' }, [s.percent != null && `${s.percent}% now`, s.step === 'rest' && s.restUntil && `rest ends at ${time(s.restUntil)}`, s.etaMinutes != null && `about ${duration(s.etaMinutes)} left in this step`, s.startedAt && `started ${when(s.startedAt).replace(/^(Today|Yesterday)/, m => m.toLowerCase())}`].filter(Boolean).join(', ') + '.')),
        s.needs === 'plug' && h('span', { class: 'bt-need' }, icon('plug'), 'Plug In The Charger'), s.needs === 'unplug' && h('span', { class: 'bt-need' }, icon('battery'), 'Take The Charger Out'),
        s.active ? button('Stop Calibration', async () => { if (await confirm({ title: 'Stop The Calibration?', text: 'Nothing breaks if you stop. The percentage just stays as it was, and you can start again another day.', action: 'Stop Calibration', cancel: 'Keep Going' })) await act('battery.calibration.stop'); })
          : button(s.step === 'done' ? 'Calibrate Again' : 'Start Calibration', async () => { if (await confirm({ title: 'Start The Calibration?', text: 'You can keep working while it runs, but it needs you twice: once to take the charger out and once to put it back in. Choose a day without an event, because the battery goes down to ' + down + '% on the way.', details: h('ul', { class: 'bt-list' }, ['It keeps the PC awake only while a step needs it.', 'It changes no Windows setting.', 'It cannot bring back lost capacity.'].map(t => h('li', null, icon('check'), t))), action: 'Start Calibration' })) await act('battery.calibration.start'); }, { kind: 'main', disabled: !!blocked })),
      blocked && !s.active && note('warning', blocked), !blocked && extra && !s.active && note('info', extra),
      s.after && s.before && note('good', h('b', null, 'What Changed'), h('p', null, `Before, the battery said it holds ${wh(s.before.fullChargeMwh)} (${pct(s.before.healthPercent)} of new). When it finished, it said ${wh(s.after.fullChargeMwh)} (${pct(s.after.healthPercent)} of new).`)),
      s.warnings.map(w => note(s.active ? 'warning' : 'info', w)))));
  }
  return () => stops.forEach(f => f());
}
