// Driver package and driver group views: everything under DRIVERS.

import {
  api, seg, query, upload, trackJob, jobResult, session,
  h, toast, attempt, fmtBytes, fmtDate, badge, button, form, field, lockFields,
  openDialog, showDialog, filterEditor, filterSummary, grid, runBatch, confirmRows, allSettings, describeResult, acceptDrop,
} from './lib.js';
import { t, tv, mark } from './i18n.js';

const ARCHITECTURES = ['x86', 'amd64', 'arm64'];
const FILTER_TYPES = ['Manufacturer', 'Model', 'ChassisType', 'BiosVendor', 'BiosVersion', 'InstallImage', 'OsVersion', 'OsEdition', 'OsLanguage'];

/** Columns of a list of packages, shared by the packages page and the packages of a group. */
const packageColumns = [
  { label: mark('Name'), value: (p) => [p.displayName, h('div', { class: 'hint mono' }, p.folderName)] },
  { label: 'INF', value: (p) => p.infName },
  { label: mark('Class'), value: (p) => p.className ?? '' },
  { label: mark('Provider'), value: (p) => p.provider ?? '' },
  { label: mark('Version'), value: (p) => [p.version ?? '', p.driverDate ? h('div', { class: 'hint' }, p.driverDate) : null] },
  { label: mark('Arch'), value: (p) => p.architecture },
  { label: mark('HW ids'), value: (p) => p.hardwareIdCount },
  { label: mark('Size'), value: (p) => fmtBytes(p.sizeBytes) },
  { label: mark('Groups'), value: (p) => (p.groups || []).join(', ') },
  { label: mark('State'), value: (p) => [
    p.enabled ? badge(t('Enabled'), 'ok') : badge(t('Disabled'), 'warn'),
    p.signed ? [' ', badge(t('Signed'))] : [' ', badge(t('Unsigned'), 'warn')],
    p.bootCritical ? [' ', badge(t('Boot critical'))] : null] },
];

/** Properties of a package: name and state, its groups, hardware IDs and everything the API returns. */
async function packageDialog(p, groups, saved) {
  const full = await api('GET', `/api/drivers/${p.id}`);
  const f = form([
    { name: 'displayName', label: t('Name'), value: full.displayName, wide: true },
    { name: 'enabled', label: t('Enable this driver package'), type: 'checkbox', value: full.enabled },
  ]);
  if (!session.isAdmin) lockFields(f);
  const before = new Set(full.groups || []);
  const checks = h('div', { class: 'checklist' }, groups.length
    ? groups.map((g) => h('label', {}, h('input', { type: 'checkbox', value: g.name, checked: before.has(g.name), disabled: !session.isAdmin }), g.name))
    : h('span', { class: 'hint' }, t('No driver groups.')));
  await openDialog({
    title: t('{0} Properties', full.displayName), wide: true, okText: session.isAdmin ? t('Save') : null, cancelText: session.isAdmin ? t('Cancel') : t('Close'),
    body: h('div', { class: 'form-grid' }, f.fields.map((x) => x.el),
      h('div', { class: 'wide' }, h('div', { class: 'hint' }, t('This driver package is a member of these driver groups:')), checks),
      h('details', { class: 'wide' }, h('summary', {}, t('Hardware IDs this package installs drivers for ({0}):', full.hardwareIds?.length ?? 0)),
        h('pre', { class: 'out' }, (full.hardwareIds || []).map((x) => `${x.hardwareId}${x.description ? `  (${x.description})` : ''}`).join('\n'))),
      allSettings(full)),
    onOk: async () => {
      const v = f.values();
      if (!v.displayName) throw new Error(t('Enter a name for the driver package.'));
      await api('PATCH', `/api/drivers/${full.id}`, { body: v });
      for (const c of checks.querySelectorAll('input')) {
        if (c.checked !== before.has(c.value)) {
          await api('POST', `/api/driver-groups/${seg(c.value)}/packages${c.checked ? '' : '/remove'}`, { body: { packageIds: [full.id] } });
        }
      }
      toast(t('Driver package saved.'), 'ok');
      saved();
    },
  });
}

/** Enables or disables packages. */
const setEnabled = (rows, enabled) => runBatch(rows, (p) => p.displayName, (p) => api('PATCH', `/api/drivers/${p.id}`, { body: { enabled } }),
  enabled ? [mark('Package enabled.'), mark('{0} packages enabled.')] : [mark('Package disabled.'), mark('{0} packages disabled.')]);

// ---------------------------------------------------------------------------------------
// Section 1: driver packages
// ---------------------------------------------------------------------------------------

export const driversView = {
  id: 'drivers',
  title: mark('Driver packages'),
  group: mark('Drivers'),
  async render(root, { action } = {}) {
    const any = { value: '', label: t('Any') };
    const filters = form([
      { name: 'architecture', label: t('Architecture'), type: 'select', options: [any, ...ARCHITECTURES] },
      { name: 'class', label: t('Class'), placeholder: t('Net, SCSIAdapter...') },
      { name: 'group', label: t('Driver group'), type: 'select', options: [any] },
      { name: 'search', label: t('Search'), placeholder: t('Name, provider or hardware id') },
      { name: 'enabled', label: t('State'), type: 'select', options: [any, { value: 'true', label: t('Enabled') }, { value: 'false', label: t('Disabled') }] },
    ]);
    const list = grid({
      key: (p) => String(p.id),
      selected: [mark('Selected package'), mark('{0} selected packages')],
      empty: t('No driver packages match.'),
      onOpen: (p) => attempt(() => packageDialog(p, groups, load)),
      columns: packageColumns,
      actions: [
        { label: mark('Properties'), single: true, run: ([p]) => attempt(() => packageDialog(p, groups, load)) },
        { label: mark('Enable'), write: true, when: (p) => !p.enabled, run: (rows) => setEnabled(rows, true).then(load) },
        { label: mark('Disable'), write: true, when: (p) => p.enabled, run: (rows) => setEnabled(rows, false).then(load) },
        { label: mark('Add to group'), write: true, run: (rows) => addToGroup(rows) },
        { label: mark('Delete'), write: true, kind: 'danger', run: (rows) => remove(rows) },
      ],
    });
    root.append(
      h('h1', {}, t('Driver packages')),
      h('div', { class: 'panel' }, filters.el),
      h('div', { class: 'toolbar' }, session.isAdmin ? button(t('Add drivers'), () => importDrivers(), 'primary') : null, button(t('Apply filters'), () => load(), '')),
      list.el);
    if (session.isAdmin) acceptDrop(root, ['.zip'], (file) => importDrivers(file));

    let groups = [];

    const load = async () => {
      groups = (await attempt(() => api('GET', '/api/driver-groups'))) ?? [];
      const select = filters.get('group').input;
      const current = select.value;
      select.replaceChildren(h('option', { value: '' }, t('Any')), ...groups.map((g) => h('option', { value: g.name }, g.name)));
      select.value = groups.some((g) => g.name === current) ? current : '';
      const packages = await attempt(() => api('GET', `/api/drivers${query(filters.values())}`));
      if (packages) list.show(packages);
    };

    // Import from a server folder, INF or ZIP, or from an uploaded ZIP.
    const importDrivers = (dropped) => {
      const f = form([
        { name: 'sourcePath', label: t('Path of a folder (with its subfolders), an INF file or a ZIP file, as the server sees it'), placeholder: 'D:\\drivers\\nic', wide: true },
        { name: 'file', label: t('or a ZIP file on this computer (uploaded)'), type: 'file', accept: '.zip', wide: true },
        { name: 'enabled', label: t('Enable the drivers'), type: 'checkbox', value: true, wide: true },
      ]);
      f.get('file').input.addEventListener('change', () => { dropped = null; status.textContent = ''; });
      const archChecks = h('div', { class: 'checklist row' }, ARCHITECTURES.map((a) => h('label', {}, h('input', { type: 'checkbox', value: a, checked: true }), a)));
      const groupChecks = h('div', { class: 'checklist' }, groups.map((g) => h('label', {}, h('input', { type: 'checkbox', value: g.name }), g.enabled ? g.name : t('{0} (disabled)', g.name))));
      const newGroup = field({ name: 'newGroup', label: t('Create a group for them. Each computer gets the drivers that match its hardware:'), placeholder: t('Name'), wide: true });
      const status = h('div', { class: 'hint wide' }, dropped?.name);
      let uploaded = null;
      const picked = (el) => [...el.querySelectorAll('input:checked')].map((c) => c.value);

      openDialog({
        title: t('Add drivers'), okText: t('Add'), wide: true,
        body: h('div', { class: 'form-grid' }, f.fields.map((x) => x.el), status,
          h('div', { class: 'wide' }, h('div', { class: 'hint' }, t('Only these architectures:')), archChecks),
          h('div', { class: 'wide' }, h('div', { class: 'hint' }, t('Add the drivers to these driver groups:')), groupChecks), newGroup.el),
        onOk: async () => {
          const v = f.values();
          const file = v.file ?? dropped;
          if (!file && !v.sourcePath) throw new Error(t('Enter a server path or choose a file.'));
          const architectures = picked(archChecks);
          if (architectures.length === 0) throw new Error(t('Select at least one architecture.'));
          if (file && uploaded?.file !== file) {
            uploaded = { file, ...(await upload(file, (_, text) => { status.textContent = text; })) };
          }
          const driverGroups = picked(groupChecks);
          const created = newGroup.get();
          if (created) {
            if (!groups.some((g) => g.name.toLowerCase() === created.toLowerCase())) {
              await api('POST', '/api/driver-groups', { body: { name: created, enabled: true, applicability: 'Matching', filters: [] } });
              groups = await api('GET', '/api/driver-groups');
            }
            if (!driverGroups.includes(created)) driverGroups.push(created);
          }
          const body = {
            sourcePath: file ? null : v.sourcePath,
            architectures: architectures.length === ARCHITECTURES.length ? null : architectures,
            driverGroups,
            enabled: v.enabled,
          };
          const job = await api('POST', `/api/drivers/import${query({ uploadId: file ? uploaded.uploadId : null })}`, { body });
          trackJob(job, {
            onDone: (j) => {
              const r = jobResult(j);
              if (r) showDialog(t('Add drivers'), describeResult(r));
              load();
            },
          });
          load();
        },
      });
    };

    const addToGroup = (rows) => {
      if (groups.length === 0) {
        toast(t('Create a driver group first.'), 'error');
        return;
      }
      const g = field({ name: 'group', label: t('Driver group'), type: 'select', options: groups.map((x) => x.name) });
      openDialog({
        title: rows.length === 1 ? t('Add {0} to a group', rows[0].displayName) : t('Add {0} packages to a group', rows.length),
        body: h('div', { class: 'form-grid' }, g.el), okText: t('Add'),
        onOk: async () => {
          await api('POST', `/api/driver-groups/${seg(g.get())}/packages`, { body: { packageIds: rows.map((p) => p.id) } });
          toast(t('Packages added to the group.'), 'ok');
          load();
        },
      });
    };

    const remove = async (rows) => {
      if (await confirmRows(rows.length === 1 ? t('Delete driver package') : t('Delete driver packages'), rows, (p) => p.displayName,
        [mark('Delete the package {0}?'), mark('Delete these {0} packages?')], rows.length === 1 ? t('Its folder is deleted too.') : t('Their folders are deleted too.'))) {
        await runBatch(rows, (p) => p.displayName, (p) => api('DELETE', `/api/drivers/${p.id}`), [mark('Package deleted.'), mark('{0} packages deleted.')]);
        load();
      }
    };

    await load();
    if (action === 'add' && session.isAdmin) importDrivers();
  },
};

// ---------------------------------------------------------------------------------------
// Section 2: driver groups
// ---------------------------------------------------------------------------------------

export const driverGroupsView = {
  id: 'driver-groups',
  title: mark('Driver groups'),
  group: mark('Drivers'),
  async render(root) {
    const list = grid({
      key: (g) => g.name,
      selected: [mark('Selected group'), mark('{0} selected groups')],
      empty: t('No driver groups.'),
      onOpen: (g) => packages(g),
      columns: [
        { label: mark('Name'), value: (g) => [g.name, g.description ? h('div', { class: 'hint' }, g.description) : null] },
        { label: mark('State'), value: (g) => (g.enabled ? badge(t('Enabled'), 'ok') : badge(t('Disabled'), 'warn')) },
        { label: mark('Applicability'), value: (g) => tv('DriverApplicability', g.applicability) },
        { label: mark('Filters'), value: (g) => filterSummary(g.filters) },
        { label: mark('Packages'), value: (g) => g.packageCount },
        { label: mark('Created'), value: (g) => fmtDate(g.createdUtc) },
      ],
      actions: [
        { label: mark('Show packages'), single: true, run: ([g]) => packages(g) },
        { label: mark('Edit'), single: true, write: true, run: ([g]) => edit(g) },
        { label: mark('Delete'), write: true, kind: 'danger', run: (rows) => remove(rows) },
      ],
    });
    root.append(
      h('h1', {}, t('Driver groups')),
      h('p', { class: 'lead' }, t('Groups decide which packages a client receives, with WDS style filters and applicability.')),
      h('div', { class: 'toolbar' }, session.isAdmin ? button(t('New group'), () => edit(null), 'primary') : null, button(t('Refresh'), () => load(), '')),
      list.el);

    const load = async () => {
      const groups = await attempt(() => api('GET', '/api/driver-groups'));
      if (groups) list.show(groups);
    };

    const edit = (g) => {
      const f = form([
        { name: 'name', label: t('Name'), value: g?.name },
        { name: 'description', label: t('Description'), value: g?.description },
        { name: 'applicability', label: t('Applies to'), type: 'select', options: [{ value: 'Matching', label: t('Clients that match the filters') }, { value: 'All', label: t('All clients') }], value: g?.applicability ?? 'Matching' },
        { name: 'enabled', label: t('Enabled'), type: 'checkbox', value: g?.enabled ?? true },
      ]);
      const filters = filterEditor(g?.filters, FILTER_TYPES, t('The client must match every filter. Separate values with commas.'));
      openDialog({
        title: g ? t('Edit {0}', g.name) : t('New driver group'), okText: t('Save'), wide: true,
        body: h('div', { class: 'form-grid' }, f.fields.map((x) => x.el), filters.el),
        onOk: async () => {
          const body = { ...f.values(), filters: filters.read() };
          if (g) {
            await api('PUT', `/api/driver-groups/${seg(g.name)}`, { body });
          } else {
            await api('POST', '/api/driver-groups', { body });
          }
          toast(t('Driver group saved.'), 'ok');
          load();
        },
      });
    };

    // Membership: current packages can be removed, other packages can be added.
    const packages = async (g) => {
      const [members, all] = await Promise.all([
        attempt(() => api('GET', `/api/driver-groups/${seg(g.name)}/packages`)),
        attempt(() => api('GET', '/api/drivers')),
      ]);
      if (!members || !all) return;
      const memberIds = new Set(members.map((p) => p.id));
      const others = all.filter((p) => !memberIds.has(p.id));
      const label = (p) => `${p.displayName} (${p.architecture}, ${p.infName})`;
      const checks = (rows, empty) => h('div', { class: 'checklist' }, rows.length
        ? rows.map((p) => h('label', {}, session.isAdmin ? h('input', { type: 'checkbox', value: p.id }) : null, label(p)))
        : h('span', { class: 'hint' }, empty));
      const current = checks(members, t('No packages in this group. Use "Add packages" to add some.'));
      const candidates = checks(others, t('Every driver package is already in this group.'));

      openDialog({
        title: `${t('Driver group')}: ${g.name}`, wide: true, okText: session.isAdmin ? t('Apply') : null, cancelText: session.isAdmin ? t('Cancel') : t('Close'),
        body: h('div', {}, h('h2', {}, session.isAdmin ? t('Remove from group') : t('Packages')), current,
          session.isAdmin ? [h('h2', {}, t('Add packages')), candidates] : null),
        onOk: async () => {
          const ids = (el) => [...el.querySelectorAll('input:checked')].map((c) => c.value);
          const toRemove = ids(current);
          const toAdd = ids(candidates);
          if (toRemove.length) await api('POST', `/api/driver-groups/${seg(g.name)}/packages/remove`, { body: { packageIds: toRemove } });
          if (toAdd.length) await api('POST', `/api/driver-groups/${seg(g.name)}/packages`, { body: { packageIds: toAdd } });
          toast(t('Driver group saved.'), 'ok');
          load();
        },
      });
    };

    const remove = async (rows) => {
      if (await confirmRows(rows.length === 1 ? t('Delete driver group') : t('Delete driver groups'), rows, (g) => g.name,
        [mark('Delete the group {0}?'), mark('Delete these {0} groups?')], rows.length === 1 ? t('Its packages are kept.') : t('Their packages are kept.'))) {
        await runBatch(rows, (g) => g.name, (g) => api('DELETE', `/api/driver-groups/${seg(g.name)}`), [mark('Group deleted.'), mark('{0} groups deleted.')]);
        load();
      }
    };

    await load();
  },
};
