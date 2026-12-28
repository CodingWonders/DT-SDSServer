// Migration from the Windows Deployment Services server that runs next to the SDS server: choose what
// to migrate, the boot image and what happens to WDS, review, run. The menu only offers it to
// administrators, and while WDS runs (see app.js).

import { api, apiOptional, h, attempt, fmtBytes, button, field, confirmDialog } from './lib.js';
import { t, tv, mark } from './i18n.js';
import { migrate } from './wds-migrator.js';

/** True while a migration runs: app.js does not lock the console and does not leave the page then. */
export const migration = { running: false };

/** Level of a log line. OK is the same word in every language; as a button it is not. */
const prefix = (level) => (level === 'ok' ? 'OK' : level === 'note' ? t('NOTE') : level === 'error' ? t('ERROR') : '');

const describeFilters = (filters) => (filters?.length
  ? `, ${t('filters: {0}', filters.map((f) => `${tv('FilterType', f.type)} ${f.policy === 'Exclude' ? '<>' : f.policy === 'Include' ? '=' : f.policy} ${(f.values || []).join(', ')}`).join('; '))}` : '');

export const wdsView = {
  id: 'wds',
  title: mark('Migrate data from WDS server'),
  group: mark('Server'),
  async render(root) {
    const host = h('div', {});
    root.append(h('h1', {}, t('Migrate data from WDS server')), host);
    const show = (...content) => { host.replaceChildren(...content.flat().filter(Boolean)); window.scrollTo(0, 0); };
    const lead = (text) => h('p', { class: 'lead pre' }, text);

    let inventory = null;
    let existing = [];

    const start = async () => {
      const status = await attempt(() => apiOptional('GET', '/api/server/wds'));
      const server = new URL(window.SDS_API || location.href).hostname;
      if (status === undefined) return;
      const problem = !status ? t('The SDS server on {0} is too old to migrate from WDS. Update it, then start the wizard again.', server)
        : !status.installed ? t('{0} has no Windows Deployment Services role. SDS must run on the WDS server.', server)
          : !status.running ? t('The WDS service (WDSServer) is not running on {0}.', server) : null;
      const read = button(t('Next >'), async () => {
        read.disabled = true;
        message.textContent = t('Reading the WDS server. This can take a minute...');
        try {
          [inventory, existing] = await Promise.all([api('GET', '/api/server/wds/inventory'), api('GET', '/api/image-groups')]);
          choose();
        } catch (e) {
          message.textContent = t('The WDS server could not be read: {0}', e.message);
          read.disabled = false;
        }
      }, 'primary');
      const message = h('p', { class: problem ? 'bad' : 'hint' }, problem);
      read.disabled = !!problem;
      show(lead(t('This is what the wizard brings from the Windows Deployment Services server next to SDS: server settings, client unattend files, image groups with their install images, a boot image, driver groups and packages, prestaged devices and multicast transmissions.')),
        message, h('div', { class: 'toolbar' }, read));
    };

    // Step 1: what the WDS server holds, in groups of check boxes.
    const boxes = [];
    const choose = () => {
      boxes.length = 0;
      const item = (kind, value, name, detail, checked = true, disabled = false, indent = false) => {
        const input = h('input', { type: 'checkbox', checked, disabled });
        boxes.push({ kind, value, input });
        return h('label', { class: indent ? 'indent' : '' }, input, h('span', {}, name, detail ? h('span', { class: 'hint' }, `  ${detail}`) : null));
      };
      const section = (title, items) => h('div', { class: 'panel' }, h('h2', { class: 'first' }, title), h('div', { class: 'checklist tall' }, items.length ? items : h('span', { class: 'hint' }, t('(none in WDS)'))));
      const s = inventory.settings;
      const unattend = Object.keys(inventory.clientUnattend || {});

      const images = inventory.imageGroups.flatMap((g) => {
        const exists = existing.some((x) => x.name.toLowerCase() === g.name.toLowerCase());
        const group = item('imageGroups', g, t('Group: {0}', g.name), exists ? t('Already exists in SDS: skipped') : t('{0} image(s), {1} to copy', g.images.length, fmtBytes(g.bytes)), !exists, exists);
        const groupBox = boxes.at(-1).input;
        const rows = g.images.map((i) => {
          const row = item('images', i, i.name, `${i.fileName}, ${i.architecture}${i.enabled ? '' : t(', disabled')}${i.hasUnattend ? t(', unattend') : ''}${describeFilters(i.filters)}`, !exists, exists, true);
          return { row, box: boxes.at(-1).input };
        });
        // No image without its group; a group that is cleared clears its images.
        groupBox.addEventListener('change', () => rows.forEach((r) => { r.box.checked = groupBox.checked; }));
        rows.forEach((r) => r.box.addEventListener('change', () => { if (r.box.checked) groupBox.checked = true; }));
        return [group, ...rows.map((r) => r.row)];
      });

      show(lead(t('This is what the WDS server holds. Clear what you do not want to bring to SDS.')),
        section(t('Server'), [
          item('settings', true, t('Server settings'), t('Answer {0}, naming {1}, logging {2}, multicast {3} - {4}', !s.answerClients ? t('no clients') : s.answerOnlyKnownClients ? t('known clients') : t('all clients'),
            s.namingPolicy || t('default'), s.clientLoggingEnabled ? t('on') : t('off'), s.multicastStart ?? '', s.multicastEnd ?? '')),
          ...(unattend.length ? [item('clientUnattend', true, t('Client unattend files'), unattend.join(', '))] : [])]),
        section(t('Image groups and install images'), images),
        section(t('Driver groups and driver packages'), [
          ...inventory.driverGroups.map((g) => item('driverGroups', g, t('Group: {0}', g.name), t('{0}, {1} package(s){2}{3}', tv('DriverApplicability', g.applicability || 'Matched'), g.packageIds?.length ?? 0, g.enabled ? '' : t(', disabled'), describeFilters(g.filters)))),
          ...inventory.driverPackages.map((p) => item('driverPackages', p, p.name, [`${p.provider ?? ''} ${p.version ?? ''}`.trim(), p.className, p.architecture, ...(p.groups || [])].filter(Boolean).join(', ')))]),
        section(t('Prestaged devices'), inventory.clients.map((c) => item('clients', c, c.name || '?', `${c.deviceId}${c.group ? t(', group {0}', c.group) : ''}`))),
        section(t('Multicast transmissions'), inventory.transmissions.map((x) => item('transmissions', x, x.name, `${x.imageGroup}\\${x.fileName}, ${tv('MulticastType', x.type)}`))),
        h('p', { class: 'hint pre' }, [...(inventory.warnings || []), t('Pending device records are not migrated: SDS has no way to import them. Devices waiting for approval ask SDS again at their next PXE boot.')].join('\n')),
        h('div', { class: 'toolbar' }, button(t('< Back'), start, ''), button(t('Next >'), options, 'primary')));
    };

    // Step 2: the boot image, and WDS afterwards.
    const boots = () => [...inventory.bootImages].sort((a, b) => (b.enabled - a.enabled) || (a.priority - b.priority) || a.name.localeCompare(b.name));
    const boot = field({ name: 'boot', label: t('Boot image that SDS serves to PXE clients:'), type: 'select', options: [], wide: true });
    const stopWds = field({ name: 'stop', label: t('Stop and disable the WDS service when the migration is done'), type: 'checkbox', wide: true });
    const options = () => {
      const list = boots();
      if (!boot.input.options.length) {
        boot.input.append(h('option', { value: '' }, t('(keep the current SDS boot image)')),
          ...list.map((b, i) => h('option', { value: String(i) }, `${b.name}  (${b.architecture}, ${b.fileName}, ${fmtBytes(b.size)}${b.enabled ? '' : t(', disabled')})`)));
        // SDS boots x64 clients with its boot image; offer the first x64 one WDS lists.
        const preferred = list.findIndex((b) => b.enabled && b.architecture === 'x64');
        boot.input.value = preferred < 0 ? '' : String(preferred);
      }
      show(h('div', { class: 'panel' }, h('div', { class: 'form-grid' }, boot.el,
        h('p', { class: 'hint wide' }, list.length ? t('SDS serves one boot image; WDS has {0}. The current SDS boot image is kept as boot.wim.bak. The other WDS boot images are not migrated.', list.length) : t('WDS has no boot images.')),
        stopWds.el,
        h('p', { class: 'hint wide' }, t('WDS and SDS both answer PXE requests, so clients may boot from either while both run. Leave WDS running if you want to check SDS first. WDS images, drivers and settings are never deleted.')))),
      h('div', { class: 'toolbar' }, button(t('< Back'), back, ''), button(t('Next >'), confirm, 'primary')));
    };
    // The page with the choices is built again, with the same boxes checked.
    const back = () => {
      const before = boxes.map((b) => b.input.checked);
      choose();
      boxes.forEach((b, i) => { b.input.checked = before[i]; });
    };

    const picked = (kind) => boxes.filter((b) => b.kind === kind && b.input.checked).map((b) => b.value);
    const collect = () => ({
      settings: picked('settings').length > 0, clientUnattend: picked('clientUnattend').length > 0,
      imageGroups: picked('imageGroups'), images: picked('images'), bootImage: boot.input.value === '' ? null : boots()[Number(boot.input.value)],
      driverGroups: picked('driverGroups'), driverPackages: picked('driverPackages'), clients: picked('clients'), transmissions: picked('transmissions'),
      stopWds: stopWds.get(),
    });

    // Step 3: review.
    const confirm = () => {
      const c = collect();
      const line = (text) => h('li', {}, text.replace(/^•\s*/, ''));
      show(lead(t('Review the changes the wizard is about to make.')),
        h('div', { class: 'panel' }, h('ul', {},
          line(c.settings ? t('•  Replace the SDS server settings with the WDS ones.') : t('•  Keep the SDS server settings.')),
          c.clientUnattend ? line(t('•  Set the client unattend files: {0}.', Object.keys(inventory.clientUnattend).join(', '))) : null,
          c.imageGroups.length ? [line(t('•  Copy {0} image group(s) with {1} install image(s), about {2}, to the SDS images folder:', c.imageGroups.length, c.images.length, fmtBytes(c.imageGroups.reduce((n, g) => n + g.bytes, 0)))),
            h('ul', {}, c.imageGroups.map((g) => h('li', {}, `${g.name}: ${g.images.filter((i) => c.images.includes(i)).map((i) => i.name).join(', ')}`)))] : null,
          line(c.bootImage ? t('•  Make "{0}" the SDS boot image.', c.bootImage.name) : t('•  Keep the SDS boot image.')),
          c.driverGroups.length ? line(t('•  Create {0} driver group(s) with their filters: {1}.', c.driverGroups.length, c.driverGroups.map((g) => g.name).join(', '))) : null,
          c.driverPackages.length ? line(t('•  Import {0} driver package(s) into their groups.', c.driverPackages.length)) : null,
          c.clients.length ? line(t('•  Add {0} prestaged device(s) as known computers.', c.clients.length)) : null,
          c.transmissions.length ? line(t('•  Create {0} multicast transmission(s).', c.transmissions.length)) : null,
          c.stopWds ? line(t('•  Stop the WDS service and set it to Disabled.')) : null)),
        h('div', { class: 'toolbar' }, button(t('< Back'), options, ''), button(t('Migrate'), () => run(c), 'primary')));
    };

    // Step 4: run, with a log that can be saved.
    const run = async (choice) => {
      let stopping = false;
      const stage = h('p', { class: 'lead' });
      const bar = h('div', { style: 'width:0%' });
      const log = h('pre', { class: 'out log', 'aria-live': 'polite' });
      const outcome = h('p', {});
      const stop = button(t('Stop'), async () => {
        if (!await confirmDialog(t('Stop migration'), t('Stop the migration after the current step? What was migrated so far stays in SDS.'), t('Stop'))) return;
        stopping = true;
        stop.disabled = true;
        stage.textContent = t('Stopping after the current step...');
      }, '');
      const save = button(t('Save log...'), () => {
        const a = h('a', { href: URL.createObjectURL(new Blob([`${outcome.textContent}\r\n\r\n${log.textContent.replace(/\n/g, '\r\n')}`], { type: 'text/plain' })), download: `WDS ${new Date().toISOString().slice(0, 16).replace(/[:T]/g, ' ')}.txt` });
        a.click();
        URL.revokeObjectURL(a.href);
      }, '');
      save.hidden = true;
      const write = (level, message) => {
        const atEnd = log.scrollTop + log.clientHeight >= log.scrollHeight - 8;
        log.append(h('span', { class: `log-${level}` }, `${new Date().toLocaleTimeString()}  ${prefix(level).padEnd(9)}${message}\n`));
        if (atEnd) log.scrollTop = log.scrollHeight;
      };
      show(stage, h('div', { class: 'progress wide-bar', role: 'progressbar' }, bar), outcome, h('div', { class: 'toolbar' }, stop, save), log);

      migration.running = true;
      try {
        const sum = await migrate(inventory, choice, {
          stage: (text) => { stage.textContent = text; },
          percent: (p) => { bar.style.width = `${p}%`; },
          log: write,
        }, () => stopping);
        stage.textContent = sum.stopped ? t('Migration stopped') : t('Migration finished');
        outcome.className = sum.failed ? 'bad' : sum.skipped || sum.stopped ? 'warn' : 'good';
        outcome.textContent = t('{0} item(s) migrated, {1} skipped, {2} failed. Save the log to keep the details.', sum.migrated, sum.skipped, sum.failed);
      } catch (e) {
        write('error', t('The migration stopped: {0}', e.message));
        stage.textContent = t('Migration failed');
        outcome.className = 'bad';
        outcome.textContent = t('The migration stopped on an error; see the log.');
      } finally {
        migration.running = false;
        stop.hidden = true;
        save.hidden = false;
      }
    };

    await start();
  },
};
