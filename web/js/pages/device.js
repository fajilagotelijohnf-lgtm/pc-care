// Device: what is inside this PC and how it is doing, in plain words.
import { h, fill, api, size, num, pct, date, when, duration } from '../core.js';
import { button, icon, mark, pill, top, card, waiting, problem, meter, toast, openSettings } from '../ui.js';

const facts = rows => h('dl', { class: 'facts' }, rows.filter(r => r && r[1] != null && r[1] !== '').flatMap(([k, v]) => [h('dt', null, k), h('dd', null, v)]));
const speed = mhz => mhz == null ? null : (mhz / 1000).toFixed(1) + ' GHz';
const block = (iconName, title, ...body) => h('section', { class: 'card dv-card' }, h('header', null, icon(iconName), h('h2', null, title)), h('div', { class: 'body' }, body));
const signal = p => p == null ? '' : p >= 75 ? 'Strong' : p >= 50 ? 'Good' : p >= 30 ? 'Weak' : 'Very Weak';
const state = (status, title, text) => h('li', null, mark(status), h('div', { class: 'grow' }, h('b', null, title), text && h('p', { class: 'soft small' }, text)));

export default function (page, app) {
  const body = h('div', null, waiting('Reading the parts of this PC'));
  fill(page, body); load();

  async function load(fresh) {
    try { const d = await api('device.get', { fresh: !!fresh }); if (page.isConnected) draw(d); } catch (e) { fill(body, top('Device'), problem(e, () => load(true))); }
  }

  function draw(d) {
    const m = d.memory, s = d.security, main = d.gpus.find(g => g.role === 'Dedicated') || d.gpus[0];
    fill(body, top(`${d.model.maker} ${d.model.name}`, `${d.os.name}, on for ${uptime(d.os.uptimeHours)}. ${d.os.uptimeHours > 24 * 7 ? 'A restart now and then clears small problems.' : ''}`, button('Copy Specs', () => copy(d), { icon: 'copy' }), button('Read Again', () => load(true), { icon: 'refresh' })),
      h('div', { class: 'grid cols-2 dv-grid' },
        block('cpu', 'Processor', h('p', { class: 'dv-name' }, d.cpu.name), facts([['Cores', `${d.cpu.cores} (Does ${d.cpu.threads} Things At Once)`], ['Speed', [speed(d.cpu.baseMhz), speed(d.cpu.maxMhz)].filter(Boolean).join(' To ')]])),
        block('memory', 'Memory', h('p', { class: 'dv-name' }, size(m.totalBytes)), h('div', { class: 'dv-slots' }, m.slots.map(x => h('div', { class: x.filled ? 'stick' : 'stick none' }, h('b', null, x.filled ? size(x.bytes) : 'Empty'), h('span', { class: 'small' }, x.filled ? [x.type, x.speedMhz && num(x.speedMhz) + ' MT/s'].filter(Boolean).join(', ') : x.slot), x.filled && h('span', { class: 'chips' }, [1, 2, 3, 4].map(() => h('i')))))), m.maxBytes && h('p', { class: 'small muted' }, `The board supports up to ${size(m.maxBytes)}.`)),
        block('gpu', 'Graphics', d.gpus.map(g => h('div', { class: 'dv-part' }, h('p', { class: 'dv-name' }, g.name), facts([['Use', g.role === 'Dedicated' ? 'Video Editing, Streaming And Games' : 'Everyday Work, Saves Battery'], g.vramBytes && ['Own Memory', size(g.vramBytes)], ['Driver', [g.driver, g.driverDate && date(g.driverDate)].filter(Boolean).join(', ')]])))),
        block('drive', d.drives.length > 1 ? 'Drives' : 'Drive', d.drives.map(x => drive(x, d))),
        block('screen', d.displays.length > 1 ? 'Screens' : 'Screen', d.displays.map(x => h('div', { class: 'dv-part' }, h('p', { class: 'dv-name' }, x.name), facts([['Size', `${x.width} By ${x.height}`], ['Refresh Rate', x.hz + ' Hz'], ['Scale', x.scalePercent && x.scalePercent + '%']])))),
        block('wifi', 'Network', h('ul', { class: 'dv-rows' }, d.network.map(n => state(n.connected ? 'good' : 'info', n.name, [n.description, n.connected ? [n.signalPercent != null && `${signal(n.signalPercent)} signal, ${n.signalPercent}%`, n.speedMbps && `${num(Math.round(n.speedMbps))} Mbps link`].filter(Boolean).join(', ') : 'Not connected'].filter(Boolean).join('. '))))),
        block('shield', 'Security', h('ul', { class: 'dv-rows' },
          state(s.antivirus === 'On' ? 'good' : s.antivirus === 'Off' ? 'critical' : 'info', `Antivirus ${s.antivirus}`, [s.antivirusName, s.antivirusUpToDate === false && 'Its virus list is old.'].filter(Boolean).join('. ')),
          state(s.firewall === 'On' ? 'good' : s.firewall === 'Off' ? 'critical' : 'info', `Firewall ${s.firewall}`), s.secureBoot != null && state(s.secureBoot ? 'good' : 'warning', s.secureBoot ? 'Secure Boot On' : 'Secure Boot Off', 'Stops harmful programs from starting before Windows.'),
          s.tpm && state('good', `Security Chip, TPM ${s.tpm}`), s.driveEncryption && state('info', `Drive Encryption: ${s.driveEncryption}`)), button('Open Windows Security', () => openSettings('ms-settings:windowsdefender'), { size: 'tiny' })),
        block('settings', 'Windows', facts([['Version', `${d.os.version}, Build ${d.os.build}`], ['Last Update', s.lastUpdateAt && date(s.lastUpdateAt)], ['Restart Needed', s.restartPending ? 'Yes, To Finish An Update' : 'No'], ['Installed', d.os.installedAt && date(d.os.installedAt)], ['Last Start', when(d.os.bootAt)], ['BIOS', [d.model.biosVersion, d.model.biosDate && date(d.model.biosDate)].filter(Boolean).join(', ')]]), button('Open Windows Update', () => openSettings('ms-settings:windowsupdate'), { size: 'tiny' }))));
  }

  function drive(x, d) {
    const v = x.holdsWindows && d.volumes[0], known = x.temperatureC != null || x.wearPercent != null;
    return h('div', { class: 'dv-part' }, h('div', { class: 'dv-line' }, h('p', { class: 'dv-name' }, x.name), pill(x.health === 'Healthy' ? 'good' : x.health === 'Unknown' ? 'info' : 'critical', x.health)),
      v && h('div', { class: 'dv-use' }, meter(100 - v.freeBytes / v.totalBytes * 100, { label: 'Used Space', status: v.freeBytes / v.totalBytes < .05 ? 'critical' : v.freeBytes / v.totalBytes < .1 ? 'serious' : null }), h('p', { class: 'small soft' }, `${size(v.freeBytes)} free of ${size(v.totalBytes)}`)),
      facts([['Type', x.kind], ['Temperature', x.temperatureC && x.temperatureC + '°C'], ['Life Used', x.wearPercent != null && pct(x.wearPercent)], ['Hours Of Use', x.powerOnHours && num(x.powerOnHours)], ['Written So Far', x.writtenBytes && size(x.writtenBytes)]]),
      !known && button('Read Drive Details', async () => { await api('device.driveDetails'); load(true); }, { size: 'tiny', icon: 'shield', title: 'Windows Asks For Permission' }));
  }
  const uptime = hrs => hrs < 48 ? duration(hrs * 60) : Math.round(hrs / 24) + ' days';

  function copy(d) {
    const text = [`${d.model.maker} ${d.model.name}`, d.os.name + ' ' + d.os.version, `Processor: ${d.cpu.name}`, `Memory: ${size(d.memory.totalBytes)} ${(d.memory.slots.find(x => x.filled) || {}).type || ''}`.trim(), ...d.gpus.map(g => 'Graphics: ' + g.name + (g.vramBytes ? ', ' + size(g.vramBytes) : '')), ...d.drives.map(x => `Drive: ${x.name}, ${size(x.bytes)} ${x.kind}`), ...d.displays.filter(x => x.builtIn !== false).map(x => `Screen: ${x.width} x ${x.height}, ${x.hz} Hz`)].join('\r\n');
    const area = h('textarea', { class: 'sr', value: text }); document.body.append(area); area.select(); const ok = document.execCommand('copy'); area.remove();
    toast(ok ? 'good' : 'warning', ok ? 'Specs copied. Paste them anywhere.' : 'Copying did not work.');
  }
}
