import { h, fill, api, on, size, num, count, percent } from '../core.js';
import { button, icon, note, top, waiting, meter, problem, toast, failed, confirm, sheet } from '../ui.js';

let job = null, view = null;
export const savedBusy = () => !!job;
on('organizer.progress', p => {
  if (job) { job.progress = p; if (view) view.progress(); }
});

export function openSaved(page, app, status) {
  const bar = h('div', { class: 'bar', hidden: true });
  const body = h('div', { class: 'sp-plan' });
  const review = new AbortController();
  page.classList.add('with-bar');
  page.parentElement.append(bar);
  fill(page, body);
  const here = view = { progress, running };
  const history = () => app.go('history');
  const again = () => app.go('organizer');
  const title = () => top('File Organizer', 'Review the original and new locations for the items you saved on this PC.', button('Other Suggestions', () => app.go('organizer', { loose: true })));
  let line, current;
  if (job) running();
  else if (status.historyId) {
    fill(body, title(), h('section', { class: 'card pad' },
      h('div', { class: 'sp-heading' }, h('h2', null, count(status.count, 'Item') + ' To Put Back'), button('History', history), button('Undo', undo, { kind: 'main', icon: 'undo' })),
      h('p', { class: 'soft' }, 'Undo returns the moved items to their original folders. You can also do this later from History.')));
  } else check();

  async function check() {
    fill(body, top('File Organizer'), waiting('Checking your saved plan'));
    try {
      const p = await api('organizer.reviewSaved', {}, { signal: review.signal });
      if (here !== view) return;
      const n = p.items.length, folders = p.items.filter(i => i.isFolder).length;
      const label = 'Move ' + count(n, 'Item');
      const why = p.issues ? count(p.issues, 'item') + (p.issues === 1 ? ' needs' : ' need') + ' attention. Check the first entries below before trying again.' : null;
      fill(body, title(), status.restored && note('good', 'The last move was undone.'),
        h('div', { class: 'sp-heading' }, h('h2', null, 'Saved Plan'), h('span', { class: 'soft' }, count(n - folders, 'File') + ' · ' + count(folders, 'Folder') + (p.issues ? '' : ' · ' + size(p.bytes))), button('Check Again', again, { icon: 'refresh' })),
        (p.blocked || p.powerNote) && note('warning', p.blocked || p.powerNote), why && note('warning', why), list(p.items));
      bar.hidden = false;
      fill(bar, h('div', null, h('div', { class: 'grow' }, h('b', null, count(n, 'Item') + ' In This Plan'),
        h('p', { class: 'small soft' }, 'Only the saved items will move. Undo is available in History.')),
        button(label, async () => {
          if (!p.reviewId || job || here !== view) return;
          if (await confirm({ title: 'Move All ' + count(n, 'Item') + '?', text: (p.powerNote ? p.powerNote + ' ' : '') + 'This moves the entire saved list, including items hidden by search. The contents of each folder move with it. Nothing will be overwritten or deleted. You can undo this in History.', action: 'Move All' })) {
            if (here === view) await run(false, p.reviewId);
          }
        }, { kind: 'main', size: 'big', disabled: !p.reviewId || !!p.blocked || !!p.issues })));
    } catch (e) { if (here === view) fill(body, title(), problem(e, again)); }
  }
  async function undo() {
    if (await confirm({ title: 'Put The Items Back?', text: 'Items return to their original folders. New files in a moved folder go back with it. Anything moved or renamed separately stays where it is.', action: 'Put Back' })) {
      if (here === view) await run(true, status.historyId);
    }
  }
  async function run(back, id) {
    if (job) return;
    job = { back, stop: new AbortController() };
    running();
    try {
      const r = back ? await api('history.undo', { id }) : await api('organizer.applySaved', { reviewId: id }, { signal: job.stop.signal });
      if (back) toast('info', r.note || 'Undo finished.');
      else {
        toast(r.moved ? 'good' : 'info', count(r.moved, 'item') + ' moved.', r.historyId && { label: 'History', run: history });
        if (r.skipped.length) sheet({ title: 'Items Left In Place', body: h('ul', { class: 'cl-skipped' }, r.skipped.map(x => h('li', null, h('b', null, x.reason), h('span', { class: 'path selectable' }, x.path)))) });
      }
    } catch (e) { failed(e); }
    finally { job = null; app.space(); if (app.current === 'organizer') again(); }
  }
  function running() {
    bar.hidden = true;
    line = h('div'); current = h('p', { class: 'soft ellipsis' });
    const stop = button('Stop', () => { stop.disabled = true; job.stop.abort(); }, { icon: 'stop', disabled: job.stop.signal.aborted });
    fill(body, job.back ? top('Putting Items Back') : top('Moving Saved Items', 'Each move is recorded first. If you stop, you can undo the items already moved.', stop),
      h('section', { class: 'card pad cl-progress' }, line, current));
    progress();
  }
  function progress() {
    const p = job.progress;
    fill(line, meter(p ? percent(p.done, p.total) : 0, { busy: !p, label: job.back ? 'Undo' : 'Moving Files' }));
    current.textContent = p ? num(p.done) + ' of ' + num(p.total) + '  ' + p.name : job.back ? 'Checking original folders' : 'Checking the files again';
  }
  return () => { review.abort(); bar.remove(); if (here === view) view = null; };
}

function list(items) {
  const sorted = [...items].sort((a,b) => Number(!!b.reason) - Number(!!a.reason));
  const rows = h('ul', { class: 'sp-rows' }), summary = h('span', { class: 'small soft', 'aria-live': 'polite' }), more = h('div', { class: 'sp-more' });
  const input = h('input', { type: 'search', placeholder: 'Search Names Or Folders', 'aria-label': 'Search Names Or Folders', oninput: search });
  function search() {
    const q = input.value.trim().toLowerCase();
    const filtered = sorted.filter(x => !q || x.path.toLowerCase().includes(q) || x.to.toLowerCase().includes(q));
    let offset = 0;
    fill(rows); append();
    function append() {
      const part = filtered.slice(offset, offset + 50);
      for (const x of part) rows.append(h('li', null, icon(x.isFolder ? 'folder' : 'file'), h('div', null,
        h('b', null, h('bdi', null, x.path.split('\\').pop())),
        x.reason && h('p', { class: 'og-risk' }, x.reason),
        h('p', { class: 'small soft' }, 'From ', h('bdi', null, x.path)),
        h('p', { class: 'small og-to' }, 'To ', h('bdi', null, x.to)))));
      offset += part.length;
      summary.textContent = filtered.length ? num(offset) + ' of ' + count(filtered.length, 'Item') : 'No Matches';
      more.hidden = offset === filtered.length;
      fill(more, button('Show More', append));
    }
  }
  search();
  return h('section', { class: 'card' }, h('div', { class: 'sp-tools' }, h('label', { class: 'field' }, icon('search'), input), summary), rows, more);
}
