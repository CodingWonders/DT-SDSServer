// Server level views: overview, policy settings, server client unattend, multicast,
// background jobs and client logs.

import {
  api, apiOptional, query, jobResult, jobFileUrl, jobProgressText, session,
  h, toast, attempt, fmtBytes, fmtDate, badge, table, button, form, field, lockFields,
  openDialog, confirmDialog, showDialog, propertiesDialog, grid, runBatch, confirmRows, describeResult, unattendPicker,
} from './lib.js';
import { t, tv, mark, valueOptions, language } from './i18n.js';

const statusKind = (s) => (s === 'Succeeded' ? 'ok' : s === 'Failed' ? 'bad' : 'warn');
const isFinished = (j) => j.status === 'Succeeded' || j.status === 'Failed';

// ---------------------------------------------------------------------------------------
// Section 1: overview
// ---------------------------------------------------------------------------------------

/** What the consistency check did, by the names of the report. */
const REPORT = [
  ['groupsImported', mark('Image groups imported')], ['groupsRecreated', mark('Image groups recreated')],
  ['imagesImported', mark('Images imported')], ['imagesMissing', mark('Images missing')], ['imagesRestored', mark('Images restored')],
  ['driversImported', mark('Driver packages imported')], ['driversMissing', mark('Driver packages missing')],
  ['driverFoldersIgnored', mark('Driver folders ignored')], ['errors', mark('Errors')],
];

export const overviewView = {
  id: 'overview',
  title: mark('Overview'),
  group: mark('Server'),
  async render(root) {
    const [info, jobs] = await Promise.all([
      attempt(() => api('GET', '/api/server')),
      attempt(() => api('GET', `/api/jobs${query({ take: 20 })}`)),
    ]);
    root.append(h('h1', {}, t('Overview')));
    if (!info) {
      root.append(h('p', { class: 'lead' }, t('The server could not be reached. See the error message.')));
      return;
    }

    const c = info.counts || {};
    const tile = (num, lbl, view, kind) => h('a', { class: 'tile', href: `#${view}` }, h('div', { class: `num ${kind || ''}` }, num ?? 0), h('div', { class: 'lbl' }, t(lbl)));

    // What waits for someone, as links to the page that solves it.
    const recent = jobs ?? [];
    const cutoff = Date.now() - 24 * 60 * 60 * 1000;
    const failed = recent.filter((j) => j.status === 'Failed' && Date.parse(j.completedUtc || j.createdUtc) >= cutoff);
    const running = recent.filter((j) => !isFinished(j));
    const attention = [];
    const need = (text, view, kind) => attention.push(h('li', {}, h('a', { href: `#${view}`, class: kind }, text)));
    if (c.pendingDevices > 0) need(t('{0} device(s) waiting for approval', c.pendingDevices), 'pending', 'warn');
    if (failed.length) need(t('{0} job(s) failed in the last 24 hours (last: {1})', failed.length, failed[0].description), 'jobs', 'bad');
    if (running.length) need(t('{0} job(s) running', running.length), 'jobs', '');
    if (!c.imageGroups) need(t('No image group yet: create one, then add install images'), 'image-groups', '');

    const go = (hash) => () => { location.hash = hash; };
    root.append(
      h('p', { class: 'lead' }, t('Connected to {0}, SDS {1}.', info.server, info.version ?? '')),
      session.isAdmin ? h('div', { class: 'toolbar' },
        button(t('Add images'), go('images?add'), 'primary'), button(t('Add drivers'), go('drivers?add'), ''),
        button(t('Add computer'), go('computers?add'), ''), button(t('New transmission'), go('multicast?add'), ''),
        button(t('Run consistency check'), () => reconcile(), '')) : null,
      h('div', { class: 'tiles' },
        tile(c.imageGroups, mark('Image groups'), 'image-groups'),
        tile(c.images, mark('Install images'), 'images'),
        tile(c.driverPackages, mark('Driver packages'), 'drivers'),
        tile(c.driverGroups, mark('Driver groups'), 'driver-groups'),
        tile(c.computers, mark('Known computers'), 'computers'),
        tile(c.pendingDevices, mark('Pending devices'), 'pending', c.pendingDevices > 0 ? 'warn' : ''),
        tile(c.multicastTransmissions, mark('Multicast'), 'multicast')),
      h('h2', {}, t('Needs attention')),
      attention.length ? h('ul', { class: 'attention' }, attention) : h('p', { class: 'good' }, t('Nothing needs attention.')),
      h('h2', {}, t('Server')),
      h('div', { class: 'panel' },
        h('dl', { class: 'kv' },
          h('dt', {}, t('Root')), h('dd', { class: 'mono' }, info.root),
          h('dt', {}, t('Images share')), h('dd', { class: 'mono' }, info.shares?.images ?? ''),
          h('dt', {}, t('Drivers share')), h('dd', { class: 'mono' }, info.shares?.drivers ?? ''),
          h('dt', {}, 'PXECORE'), h('dd', { class: 'mono' }, t('{0}  (not shared)', info.folders?.pxeCore ?? '')),
          h('dt', {}, t('Data directory')), h('dd', { class: 'mono' }, info.dataDirectory),
          h('dt', {}, 'Active Directory'), h('dd', {}, info.activeDirectory ? t('Enabled') : t('Disabled (local database only)')))),
      h('h2', {}, t('Recent jobs')),
      table([
        { label: t('Created'), value: (j) => fmtDate(j.createdUtc) },
        { label: t('Type'), value: (j) => tv('JobType', j.type) },
        { label: t('Description'), value: (j) => [j.description ?? '', j.error ? h('div', { class: 'hint' }, j.error) : null] },
        { label: t('Status'), value: (j) => badge(tv('JobStatus', j.status) + (isFinished(j) ? '' : ` ${j.progress ?? 0}%`), statusKind(j.status)) },
      ], recent.slice(0, 6), { empty: t('No jobs yet.') }));

    const reconcile = async () => {
      if (!await confirmDialog(t('Run consistency check'), t('Compare the database with the IMAGES and DRIVERS folders and repair what differs (import what is found on disk, mark what is missing)?'), t('Yes'))) return;
      const r = await attempt(() => api('POST', '/api/server/reconcile'));
      if (!r) return;
      await showDialog(t('Consistency report'), REPORT.map(([k, label]) => `${t(label)}: ${r[k]?.length ? `\n    ${r[k].join('\n    ')}` : t('none')}`).join('\n'));
    };
  },
};

// ---------------------------------------------------------------------------------------
// Section 2: settings
// ---------------------------------------------------------------------------------------

/** Settings form layout, grouped like the WDS server property tabs. values names the texts of a select. */
const SETTINGS = [
  [mark('Client response'), [
    { name: 'responsePolicy', label: mark('Response policy'), values: ['ResponsePolicy', ['RespondToNone', 'KnownOnly', 'All']] },
    { name: 'requireApprovalForUnknown', label: mark('Require approval for unknown clients'), type: 'checkbox' },
    { name: 'pendingPollIntervalSeconds', label: mark('Pending poll interval (s)'), type: 'number' },
    { name: 'pendingMaxRetries', label: mark('Pending max retries'), type: 'number' },
    { name: 'pendingRecordRetentionDays', label: mark('Keep decided records (days)'), type: 'number' },
    { name: 'pendingMessage', label: mark('Pending message'), wide: true },
  ]],
  [mark('Naming and domain'), [
    { name: 'namingPolicy', label: mark('Naming policy (%First %Last %Username %MAC %n# %0n#)') },
    { name: 'accountLocation', label: mark('Computer account location'), values: ['AccountLocation', ['ServerDomain', 'UserDomain', 'UserOrganizationalUnit', 'Specific']] },
    { name: 'domain', label: mark('Domain') },
    { name: 'organizationalUnit', label: mark('OU (for "Specific")') },
    { name: 'joinDomain', label: mark('Join clients to the domain'), type: 'checkbox' },
    { name: 'defaultJoinRights', label: mark('Default join rights'), values: ['JoinRights', ['JoinOnly', 'Full']] },
    { name: 'defaultJoinUser', label: mark('Default join user') },
    { name: 'defaultBootProgram', label: mark('Default boot program') },
  ]],
  [mark('Client logging'), [
    { name: 'clientLoggingEnabled', label: mark('Client logging enabled'), type: 'checkbox' },
    { name: 'clientLoggingLevel', label: mark('Level'), values: ['LogLevel', ['None', 'Errors', 'Warnings', 'Info']] },
    { name: 'clientLogRetentionDays', label: mark('Retention (days)'), type: 'number' },
  ]],
  [mark('Multicast'), [
    { name: 'multicastAddressStart', label: mark('First address') },
    { name: 'multicastAddressEnd', label: mark('Last address') },
    { name: 'multicastPortStart', label: mark('First UDP port'), type: 'number' },
    { name: 'multicastPortEnd', label: mark('Last UDP port'), type: 'number' },
    { name: 'multicastTransferMode', label: mark('Transfer mode'), values: ['TransferMode', ['SingleSession', 'TwoStreams', 'ThreeStreams']] },
    { name: 'multicastSlowClientThresholdKbps', label: mark('Slow client threshold (KBps, 0 off)'), type: 'number' },
    { name: 'multicastMaxRateKbps', label: mark('Fastest stream rate (KBps, 0 unlimited)'), type: 'number' },
    { name: 'multicastTimeToLive', label: mark('Time to live (1 = local subnet)'), type: 'number' },
    { name: 'multicastFallbackToUnicast', label: mark('Fall back to unicast'), type: 'checkbox' },
  ]],
  [mark('Web console'), [
    { name: 'webConsoleEnabled', label: mark('Web console enabled'), type: 'checkbox' },
  ]],
];

export const settingsView = {
  id: 'settings',
  title: mark('Settings'),
  group: mark('Server'),
  async render(root) {
    const current = await attempt(() => api('GET', '/api/server/settings'));
    root.append(h('h1', {}, t('Server settings')));
    if (!current) return;

    // A server without a setting does not send it.
    const forms = SETTINGS.filter(([, specs]) => specs.some((s) => s.name in current)).map(([title, specs]) => {
      const f = form(specs.map((s) => ({ ...s, label: t(s.label), value: current[s.name], ...(s.values ? { type: 'select', options: valueOptions(...s.values) } : {}) })));
      if (!session.isAdmin) lockFields(f);
      root.append(h('div', { class: 'panel' }, h('h2', { class: 'first' }, t(title)), f.el));
      return f;
    });

    if (session.isAdmin) {
      root.append(h('div', { class: 'toolbar' }, button(t('Save settings'), async () => {
        // Start from the loaded object so fields this page does not show are kept.
        const merged = { ...current };
        for (const f of forms) Object.assign(merged, f.values());
        const turnsOff = current.webConsoleEnabled === true && merged.webConsoleEnabled === false;
        if (turnsOff && !await confirmDialog(t('Turn off the web console'), t('This page stops working for everyone, including you. The web console can only be turned on again in SDS Manager. Turn it off?'), t('Yes'))) return;
        const saved = await attempt(() => api('PUT', '/api/server/settings', { body: merged }));
        if (saved && turnsOff) {
          // The host of the console notices within a second and then serves its notice.
          setTimeout(() => location.reload(), 1500);
          return;
        }
        if (saved) {
          Object.assign(current, saved);
          toast(t('Settings saved.'), 'ok');
        }
      }, 'primary')));
    }

    // Server wide WDS client unattend, one per architecture: a file is chosen or removed, never shown.
    const arch = field({ name: 'arch', label: t('Architecture'), type: 'select', options: ['x86', 'amd64', 'arm64'], value: 'amd64' });
    const host = h('div', { class: 'form-grid' });
    const showUnattend = async () => {
      const path = `/api/server/client-unattend/${arch.get()}`;
      const stored = !!(await attempt(() => apiOptional('GET', path, { text: true })));
      const picker = unattendPicker(t('Unattend file:'), stored, !session.isAdmin);
      host.replaceChildren(h('div', { class: 'wide hint' }, stored ? t('The server has a client unattend for this architecture.') : t('No client unattend for this architecture.')), picker.el,
        ...(session.isAdmin ? [h('div', { class: 'wide' }, button(t('Apply'), () => attempt(async () => {
          const xml = picker.result();
          if (xml === undefined) return;
          if (xml) await api('PUT', path, { body: xml, contentType: 'application/xml' }); else await apiOptional('DELETE', path);
          toast(t('Settings saved.'), 'ok');
          await showUnattend();
        }), ''))] : []));
    };
    arch.input.addEventListener('change', showUnattend);
    root.append(h('div', { class: 'panel' },
      h('h2', { class: 'first' }, t('Client unattend')),
      h('p', { class: 'hint' }, t('Default WDS client unattend sent to clients of an architecture that have no device specific one.')),
      h('div', { class: 'toolbar' }, arch.el), host));
    await showUnattend();
  },
};

// ---------------------------------------------------------------------------------------
// Section 3: multicast
// ---------------------------------------------------------------------------------------

const rate = (kbps) => (kbps ? t('{0} KBps', Number(kbps).toLocaleString(language())) : t('unlimited'));

// Where an active transmission sends, or why it does not.
const sessionText = (x) => {
  if (x.lastError) return badge(x.lastError, 'bad');
  if (x.session) return x.session.streams.map((s) => h('div', { class: 'mono' }, `${s.address}:${s.port} (${rate(s.rateKBps)})`));
  return x.state === 'Active' ? t('Preparing...') : '';
};

const criteria = (x) => [x.startClientThreshold ? t('{0} clients', x.startClientThreshold) : '', x.startTimeUtc ? h('div', {}, fmtDate(x.startTimeUtc)) : null];

export const multicastView = {
  id: 'multicast',
  title: mark('Multicast'),
  group: mark('Server'),
  async render(root, { action } = {}) {
    const canStart = (x) => x.state !== 'Active' || !!x.lastError;
    const list = grid({
      key: (x) => String(x.id),
      selected: [mark('Selected transmission'), mark('{0} selected transmissions')],
      empty: t('No transmissions.'),
      onOpen: (x) => clients(x),
      columns: [
        { label: mark('Name'), value: (x) => x.name },
        { label: mark('Image'), value: (x) => x.imageName || t('(unknown image)') },
        { label: mark('Type'), value: (x) => tv('MulticastType', x.type) },
        { label: mark('State'), value: (x) => badge(tv('MulticastState', x.state), x.state === 'Active' ? 'ok' : x.state === 'Stopped' ? 'bad' : 'warn') },
        { label: mark('Start criteria'), value: criteria },
        { label: mark('Clients'), value: (x) => x.connectedClients },
        { label: mark('Session'), value: sessionText },
        { label: mark('Activated'), value: (x) => fmtDate(x.activatedUtc) },
      ],
      actions: [
        { label: mark('Clients'), single: true, run: ([x]) => clients(x) },
        { label: (rows) => (rows.length && rows.every((x) => x.lastError) ? t('Retry') : t('Start')), write: true, when: canStart, run: (rows) => change(rows, 'start', [mark('Transmission started.'), mark('{0} transmissions started.')]) },
        { label: mark('Stop'), write: true, when: (x) => x.state === 'Active', run: (rows) => change(rows, 'stop', [mark('Transmission stopped.'), mark('{0} transmissions stopped.')]) },
        { label: mark('Delete'), write: true, kind: 'danger', run: (rows) => remove(rows) },
      ],
    });
    root.append(
      h('h1', {}, t('Multicast transmissions')),
      h('p', { class: 'lead' }, t('Transmissions, their clients and the UDP multicast sessions the server sends them on.')),
      h('div', { class: 'toolbar' }, session.isAdmin ? button(t('New transmission'), () => create(), 'primary') : null, button(t('Refresh'), () => load(), '')),
      list.el);

    const load = async (quiet) => {
      const get = () => api('GET', '/api/multicast');
      const rows = quiet ? await get().catch(() => null) : await attempt(get);
      if (rows) list.show(rows);
    };

    const change = async (rows, verb, done) => {
      await runBatch(rows, (x) => x.name, (x) => api('POST', `/api/multicast/${x.id}/${verb}`), done);
      load();
    };

    const remove = async (rows) => {
      if (await confirmRows(rows.length === 1 ? t('Delete transmission') : t('Delete transmissions'), rows, (x) => x.name,
        [mark('Delete the transmission {0}?'), mark('Delete these {0} transmissions?')])) {
        await runBatch(rows, (x) => x.name, (x) => api('DELETE', `/api/multicast/${x.id}`), [mark('Transmission deleted.'), mark('{0} transmissions deleted.')]);
        load();
      }
    };

    const create = async () => {
      const images = (await attempt(() => api('GET', '/api/images'))) ?? [];
      if (images.length === 0) {
        toast(t('A transmission needs an install image; add one first.'), 'error');
        return;
      }
      const f = form([
        { name: 'installImageId', label: t('Install image'), type: 'select', options: images.map((i) => ({ value: String(i.id), label: `${i.groupName} / ${i.name} (${i.architecture})` })) },
        { name: 'name', label: t('Name'), value: images[0].name },
        { name: 'type', label: t('Start'), type: 'select', options: [{ value: 'AutoCast', label: t('When the first client asks for the image (AutoCast)') }, { value: 'ScheduledCast', label: t('By number of clients or at a time (ScheduledCast)') }], wide: true },
        { name: 'startClientThreshold', label: t('When this many clients wait'), type: 'number' },
        { name: 'startTimeUtc', label: t('At this time'), type: 'datetime' },
      ]);
      // The name follows the image until the user types one; the criteria only count for ScheduledCast.
      let typed = false;
      f.get('name').input.addEventListener('input', () => { typed = true; });
      f.get('installImageId').input.addEventListener('change', (e) => { if (!typed) f.get('name').input.value = images.find((i) => String(i.id) === e.target.value).name; });
      const update = () => { for (const n of ['startClientThreshold', 'startTimeUtc']) f.get(n).input.disabled = f.get('type').get() !== 'ScheduledCast'; };
      f.get('type').input.addEventListener('change', update);
      update();
      openDialog({
        title: t('New multicast transmission'), okText: t('Create'), body: f.el,
        onOk: async () => {
          const v = f.values();
          if (v.type !== 'ScheduledCast') v.startClientThreshold = v.startTimeUtc = null;
          await api('POST', '/api/multicast', { body: { ...v, installImageId: Number(v.installImageId) } });
          toast(t('Transmission created.'), 'ok');
          load();
        },
      });
    };

    const clients = async (x) => {
      const get = () => api('GET', `/api/multicast/${x.id}`);
      const full = await attempt(get);
      if (!full) return;
      const s = full.session;
      const info = s ? h('p', { class: 'hint' }, t('Session {0} | {1} in {2} blocks of {3} bytes | SHA-256 {4} | Streams {5} | Unicast fallback {6}', s.sessionId, fmtBytes(s.fileLength),
        Number(s.totalBlocks).toLocaleString(language()), s.blockSize, s.sha256, s.streams.map((y) => `${y.index}: ${y.address}:${y.port} (${rate(y.rateKBps)})`).join('; '), s.fallbackToUnicast ? t('on') : t('off'))) : null;
      const members = grid({
        key: (c) => String(c.id),
        selected: [mark('Selected client'), mark('{0} selected clients')],
        empty: t('None.'),
        columns: [
          { label: 'MAC', value: (c) => c.macAddress ?? '' },
          { label: 'IP', value: (c) => c.ipAddress ?? '' },
          { label: mark('Computer'), value: (c) => c.computerName ?? '' },
          { label: mark('Progress'), value: (c) => `${c.percentComplete}%` },
          { label: mark('Stream'), value: (c) => c.stream },
          { label: mark('Joined'), value: (c) => fmtDate(c.joinedUtc) },
          { label: mark('Left'), value: (c) => fmtDate(c.leftUtc) },
          { label: mark('Disconnect reason'), value: (c) => c.disconnectReason ?? '' },
        ],
        actions: [{ label: mark('Disconnect'), write: true, when: (c) => !c.leftUtc, run: async (rows) => {
          await runBatch(rows, (c) => c.computerName || c.macAddress || String(c.id), (c) => api('DELETE', `/api/multicast/${x.id}/clients/${c.id}`), [mark('Client disconnected.'), mark('{0} clients disconnected.')]);
          const now = await attempt(get);
          if (now) members.show(now.clients);
          load();
        } }],
      });
      members.show(full.clients || []);
      const follow = setInterval(() => get().then((now) => members.show(now.clients || [])).catch(() => {}), 5000);
      await showDialog(t('Clients of {0}', x.name), h('div', {}, info, members.el));
      clearInterval(follow);
    };

    await load();
    if (action === 'add' && session.isAdmin) create();
    const timer = setInterval(() => load(true), 5000);
    return () => clearInterval(timer);
  },
};

// ---------------------------------------------------------------------------------------
// Section 4: jobs
// ---------------------------------------------------------------------------------------

export const jobsView = {
  id: 'jobs',
  title: mark('Jobs'),
  group: mark('Server'),
  async render(root) {
    const downloadable = (j) => j.status === 'Succeeded' && j.type === 'ExportImage' && !!jobResult(j)?.staged;
    const details = (j) => {
      const r = jobResult(j);
      const text = r ? describeResult(r) : j.status === 'Failed' ? j.error || tv('JobStatus', j.status) : isFinished(j) ? t('The job reported no result.') : t('The result appears when the job ends.');
      return propertiesDialog(t('{0} Properties', tv('JobType', j.type)), { ...j, ...(r ? { result: r, resultJson: undefined } : {}) },
        [h('p', {}, `${j.description ?? ''} (${tv('JobStatus', j.status)})`), h('p', { class: 'hint' }, jobProgressText(j)), h('h2', {}, t('Result')), h('pre', { class: 'out' }, text)]);
    };
    const list = grid({
      key: (j) => j.id,
      selected: [mark('Selected job'), mark('{0} selected jobs')],
      empty: t('No jobs yet.'),
      onOpen: details,
      columns: [
        { label: mark('Created'), value: (j) => fmtDate(j.createdUtc) },
        { label: mark('Type'), value: (j) => tv('JobType', j.type) },
        { label: mark('Description'), value: (j) => [j.description ?? '', j.stage ? h('div', { class: 'hint' }, j.status === 'Failed' ? `${t('Stopped at:')} ${j.stage}` : j.stage) : null, j.error ? h('div', { class: 'hint' }, j.error) : null] },
        { label: mark('Status'), value: (j) => badge(tv('JobStatus', j.status), statusKind(j.status)) },
        { label: mark('Progress'), value: (j) => [h('div', { class: 'progress' }, h('div', { style: `width:${j.progress ?? 0}%` })), h('div', { class: 'hint' }, jobProgressText(j))] },
        { label: mark('By'), value: (j) => j.requestedBy ?? '' },
      ],
      actions: [
        { label: mark('Properties'), single: true, run: ([j]) => details(j) },
        { label: mark('Download'), single: true, when: downloadable, run: ([j]) => { location.href = jobFileUrl(j.id); } },
      ],
    });
    const auto = h('input', { type: 'checkbox', checked: true });
    root.append(
      h('h1', {}, t('Jobs')),
      h('p', { class: 'lead' }, t('Add, export, copy, move, replace, compact and driver import run as jobs.')),
      h('div', { class: 'toolbar' }, button(t('Refresh'), () => load(), ''), h('label', { class: 'check' }, auto, t('Refresh every 2 seconds'))),
      list.el);

    const load = async (quiet) => {
      const get = () => api('GET', `/api/jobs${query({ take: 100 })}`);
      const jobs = quiet ? await get().catch(() => null) : await attempt(get);
      if (jobs) list.show(jobs);
    };

    await load();
    const timer = setInterval(() => auto.checked && load(true), 2000);
    return () => clearInterval(timer);
  },
};

// ---------------------------------------------------------------------------------------
// Section 5: client logs
// ---------------------------------------------------------------------------------------

export const clientLogsView = {
  id: 'client-logs',
  title: mark('Client logs'),
  group: mark('Clients'),
  async render(root) {
    const f = form([
      { name: 'from', label: t('From'), type: 'datetime' },
      { name: 'to', label: t('To'), type: 'datetime' },
      { name: 'mac', label: t('MAC address') },
      { name: 'computer', label: t('Computer') },
      { name: 'level', label: t('Level'), type: 'select', options: [{ value: '', label: t('Any') }, ...valueOptions('LogLevel', ['Errors', 'Warnings', 'Info'])] },
      { name: 'take', label: t('Max entries'), type: 'number', value: 200 },
    ]);
    const details = (e) => propertiesDialog(t('Log entry {0}', e.id), e, h('p', { class: 'pre' }, e.message));
    const list = grid({
      key: (e) => String(e.id),
      selected: [mark('Selected entry'), mark('{0} selected entries')],
      empty: t('No entries.'),
      onOpen: details,
      columns: [
        { label: mark('Time'), value: (e) => fmtDate(e.timestampUtc) },
        { label: mark('Level'), value: (e) => badge(tv('LogLevel', e.level), e.level === 'Errors' ? 'bad' : e.level === 'Warnings' ? 'warn' : '') },
        { label: 'MAC', value: (e) => h('span', { class: 'mono' }, e.macAddress ?? '') },
        { label: 'IP', value: (e) => e.ipAddress ?? '' },
        { label: mark('Computer'), value: (e) => e.computerName ?? '' },
        { label: mark('Phase'), value: (e) => e.phase ?? '' },
        { label: mark('Image'), value: (e) => e.imageName ?? '' },
        { label: mark('Message'), value: (e) => e.message },
      ],
      actions: [{ label: mark('Details'), single: true, run: ([e]) => details(e) }],
    });
    root.append(
      h('h1', {}, t('Client logs')),
      h('p', { class: 'lead' }, t('Entries sent by deployment clients (WDS client logging), newest first.')),
      h('div', { class: 'panel' }, f.el),
      h('div', { class: 'toolbar' }, button(t('Query'), () => load(), 'primary')),
      list.el);

    const load = async () => {
      const entries = await attempt(() => api('GET', `/api/client-logs${query(f.values())}`));
      if (entries) list.show(entries);
    };

    await load();
  },
};
