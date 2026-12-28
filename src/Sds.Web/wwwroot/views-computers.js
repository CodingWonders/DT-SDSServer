// Known computer (prestaged devices) and pending device views: client authorization.

import {
  api, apiOptional, query, session,
  h, toast, attempt, fmtDate, badge, button, form, field, lockFields,
  openDialog, confirmDialog, propertiesDialog, grid, runBatch, confirmRows, allSettings, unattendPicker,
} from './lib.js';
import { t, tn, tv, mark, valueOptions } from './i18n.js';

const ARCHITECTURES = ['x86', 'amd64', 'arm64'];

/** Form fields of a known computer (ComputerRequest). choices has the image groups and images of the server. */
function computerFields(c, choices) {
  const keep = (options, value, label) => (value && !options.some((o) => o.value === String(value)) ? [...options, { value: String(value), label }] : options);
  const groups = [{ value: '', label: t('(all groups)') }, ...choices.groups.map((g) => ({ value: g.name, label: g.name }))];
  const images = [{ value: '', label: t('(none)') }, ...choices.images.map((i) => ({ value: String(i.id), label: `${i.groupName} / ${i.name} (${i.architecture})` }))];
  return [
    { name: 'name', label: t('Computer name (up to 15 letters, digits or hyphens)'), value: c.name },
    { name: 'description', label: t('Description'), value: c.description },
    { name: 'macAddress', label: t('MAC address'), value: c.macAddress, placeholder: '00-11-22-33-44-55' },
    { name: 'smbiosGuid', label: t('SMBIOS GUID'), value: c.smbiosGuid, placeholder: '00000000-0000-0000-0000-000000000000' },
    { name: 'architecture', label: t('Architecture'), type: 'select', options: [{ value: '', label: t('(any)') }, ...ARCHITECTURES], value: c.architecture ?? '' },
    { name: 'joinDomain', label: t('Join the computer to a domain'), type: 'checkbox', value: c.joinDomain ?? true, wide: true },
    { name: 'domain', label: t('Domain'), value: c.domain, placeholder: t('for example contoso.com') },
    { name: 'organizationalUnit', label: t('Organizational unit (distinguished name)'), value: c.organizationalUnit, placeholder: t('for example OU=Computers,DC=contoso,DC=com') },
    { name: 'user', label: t('User or group that may deploy the computer'), value: c.user },
    { name: 'joinRights', label: t('Join rights'), type: 'select', options: valueOptions('JoinRights', ['JoinOnly', 'Full']), value: c.joinRights ?? 'JoinOnly' },
    { name: 'referralServer', label: t('Referral server'), value: c.referralServer },
    { name: 'bootProgram', label: t('Boot program'), value: c.bootProgram },
    { name: 'bootImagePath', label: t('Boot image path'), value: c.bootImagePath },
    { name: 'imageGroup', label: t('Only show images of this group'), type: 'select', options: keep(groups, c.imageGroup, c.imageGroup), value: c.imageGroup ?? '' },
    { name: 'installImageId', label: t('Preselected install image'), type: 'select', options: keep(images, c.installImageId, t('(an image that no longer exists)')), value: c.installImageId ?? '' },
  ];
}

// ---------------------------------------------------------------------------------------
// Section 1: known computers
// ---------------------------------------------------------------------------------------

export const computersView = {
  id: 'computers',
  title: mark('Computers'),
  group: mark('Clients'),
  async render(root, { action } = {}) {
    const search = h('input', { type: 'text', placeholder: t('Name or MAC'), onkeydown: (e) => e.key === 'Enter' && load() });
    const list = grid({
      key: (c) => String(c.id),
      selected: [mark('Selected computer'), mark('{0} selected computers')],
      empty: t('No known computers.'),
      onOpen: (c) => attempt(() => edit(c)),
      columns: [
        { label: mark('Name'), value: (c) => [c.name, c.description ? h('div', { class: 'hint' }, c.description) : null] },
        { label: 'MAC', value: (c) => h('span', { class: 'mono' }, c.macAddress ?? '') },
        { label: mark('SMBIOS GUID'), value: (c) => h('span', { class: 'mono' }, c.smbiosGuid ?? '') },
        { label: mark('Arch'), value: (c) => c.architecture ?? '' },
        { label: mark('Domain / OU'), value: (c) => [c.joinDomain ? (c.domain ?? t('(default)')) : t('no join'), c.organizationalUnit ? h('div', { class: 'hint' }, c.organizationalUnit) : null] },
        { label: mark('Origin'), value: (c) => tv('ComputerOrigin', c.origin) },
        { label: 'AD', value: (c) => (c.directorySync === 'Failed' ? badge(t('Failed'), 'bad') : c.directorySync === 'InSync' ? badge(t('In sync'), 'ok') : badge(t('n/a'))) },
        { label: mark('Last seen'), value: (c) => fmtDate(c.lastSeenUtc) },
      ],
      actions: [
        { label: mark('Properties'), single: true, run: ([c]) => attempt(() => edit(c)) },
        { label: mark('AD sync'), write: true, run: (rows) => sync(rows) },
        { label: mark('Delete'), write: true, kind: 'danger', run: (rows) => remove(rows) },
      ],
    });
    root.append(
      h('h1', {}, t('Known computers')),
      h('p', { class: 'lead' }, t('Prestaged and approved devices. A known computer is authorized: the server answers it under the "known only" policy.')),
      h('div', { class: 'toolbar' },
        session.isAdmin ? button(t('Add computer'), () => attempt(() => edit(null)), 'primary') : null,
        h('label', { class: 'field' }, t('Search'), search),
        button(t('Search'), () => load(), '')),
      list.el);

    const load = async () => {
      const computers = await attempt(() => api('GET', `/api/computers${query({ search: search.value.trim() })}`));
      if (computers) list.show(computers);
    };

    // c is the computer to edit, or null to add one; preset fills the form of the next one.
    const edit = async (c, preset) => {
      const [groups, images] = await Promise.all([api('GET', '/api/image-groups'), api('GET', '/api/images')]);
      const f = form(computerFields(c ?? preset ?? {}, { groups, images }));
      const unattend = unattendPicker(t('Client unattend'), c?.hasClientUnattend, !session.isAdmin);
      const another = field({ name: 'another', label: t('Add another computer with the same settings'), type: 'checkbox', value: !!preset, wide: true });
      if (!session.isAdmin) lockFields(f);
      let next = null;

      await openDialog({
        title: c ? t('{0} Properties', c.name) : t('Add computer'), wide: true,
        okText: session.isAdmin ? (c ? t('Save') : t('Add')) : null, cancelText: session.isAdmin ? t('Cancel') : t('Close'),
        body: h('div', { class: 'form-grid' }, f.fields.map((x) => x.el), unattend.el,
          c ? [c.directoryError ? h('div', { class: 'wide signin-msg' }, `${t('Directory error:')} ${c.directoryError}`) : null, allSettings(c)]
            : [h('div', { class: 'wide hint' }, t('Empty fields use the settings of the server. "Join only" lets the user join the computer once; "Full" also lets the user join it again later, after a reinstall.')), another.el]),
        onOk: async () => {
          const v = f.values();
          if (!v.name) throw new Error(t('Enter a computer name.'));
          if (!v.macAddress && !v.smbiosGuid) throw new Error(t('Enter a MAC address or an SMBIOS GUID.'));
          v.installImageId = v.installImageId ? Number(v.installImageId) : null;
          const chosen = unattend.result();
          // Saving replaces the whole computer, so an unattend file that stays is sent again.
          v.clientUnattend = chosen !== undefined ? chosen
            : c?.hasClientUnattend ? await apiOptional('GET', `/api/computers/${c.id}/unattend`, { text: true }) : null;
          const saved = c ? await api('PUT', `/api/computers/${c.id}`, { body: v }) : await api('POST', '/api/computers', { body: v });
          if (saved?.directorySync === 'Failed') toast(t('Active Directory synchronization failed: {0}', saved.directoryError ?? ''), 'error', 12000);
          else toast(c ? t('Computer saved.') : t('Computer added.'), 'ok');
          if (!c && another.get()) next = { ...v, name: '', macAddress: '', smbiosGuid: '', description: '' };
          load();
        },
      });
      if (next) await edit(null, next);
    };

    const sync = async (rows) => {
      await runBatch(rows, (c) => c.name, async (c) => {
        const result = await api('POST', `/api/computers/${c.id}/sync`);
        if (result?.directorySync === 'Failed') throw new Error(result.directoryError || t('Failed'));
      }, [mark('Computer synchronized with Active Directory.'), mark('{0} computers synchronized with Active Directory.')]);
      load();
    };

    const remove = (rows) => {
      const fromAd = field({ name: 'ad', label: rows.length === 1 ? t('Also delete the Active Directory object') : t('Also delete the Active Directory objects'), type: 'checkbox' });
      openDialog({
        title: rows.length === 1 ? t('Delete {0}', rows[0].name) : t('Delete {0} computers', rows.length), okText: t('Delete'),
        body: h('div', {}, h('p', {}, rows.length === 1
          ? t('Deleting the computer removes its authorization.')
          : t('Deleting these computers removes their authorization: {0}.', rows.map((c) => c.name).join(', '))), fromAd.el),
        onOk: async () => {
          await runBatch(rows, (c) => c.name, (c) => api('DELETE', `/api/computers/${c.id}${query({ deleteFromDirectory: fromAd.get() || null })}`),
            [mark('Computer deleted.'), mark('{0} computers deleted.')]);
          load();
        },
      });
    };

    await load();
    if (action === 'add' && session.isAdmin) attempt(() => edit(null));
  },
};

// ---------------------------------------------------------------------------------------
// Section 2: pending devices
// ---------------------------------------------------------------------------------------

/** Approval options (ApproveRequest); empty fields use the server defaults. One name cannot serve several devices. */
const approveFields = (single, groups) => {
  const standard = { value: '', label: t('Server default') };
  return [
    ...(single ? [{ name: 'name', label: t('Computer name'), placeholder: t('named by the naming policy') }] : []),
    { name: 'user', label: t('User'), placeholder: t('for the computer name and the join rights') },
    { name: 'joinRights', label: t('Join rights'), type: 'select', options: [standard, ...valueOptions('JoinRights', ['JoinOnly', 'Full'])] },
    { name: 'joinDomain', label: t('Join domain'), type: 'select', options: [standard, { value: 'true', label: t('Yes') }, { value: 'false', label: t('No') }] },
    { name: 'domain', label: t('Domain') },
    { name: 'organizationalUnit', label: t('Organizational unit') },
    { name: 'referralServer', label: t('Referral server') },
    { name: 'bootProgram', label: t('Boot program') },
    { name: 'bootImagePath', label: t('Boot image path') },
    { name: 'imageGroup', label: t('Restrict to image group'), type: 'select', options: [{ value: '', label: t('(all groups)') }, ...groups.map((g) => ({ value: g.name, label: g.name }))] },
    { name: 'message', label: t('Message to the client'), wide: true },
  ];
};

/** Converts the approve form values to the request body. */
const approveBody = (v) => ({ ...v, joinDomain: v.joinDomain === null ? null : v.joinDomain === 'true' });

export const pendingView = {
  id: 'pending',
  title: mark('Pending devices'),
  group: mark('Clients'),
  async render(root) {
    const status = h('select', { onchange: () => load() },
      h('option', { value: '' }, t('All')), ['Pending', 'Approved', 'Rejected'].map((s) => h('option', { value: s }, tv('PendingStatus', s))));
    status.value = 'Pending';
    const pending = (d) => d.status === 'Pending';
    const name = (d) => t('Request {0}', d.requestId);
    const list = grid({
      key: (d) => String(d.requestId),
      selected: [mark('Selected device'), mark('{0} selected devices')],
      empty: t('No device records.'),
      onOpen: (d) => propertiesDialog(t('Request {0} Properties', d.requestId), d),
      columns: [
        { label: mark('Request'), value: (d) => d.requestId },
        { label: 'MAC', value: (d) => h('span', { class: 'mono' }, d.macAddress ?? '') },
        { label: mark('SMBIOS GUID'), value: (d) => h('span', { class: 'mono' }, d.smbiosGuid ?? '') },
        { label: mark('Arch'), value: (d) => d.architecture ?? '' },
        { label: 'IP', value: (d) => d.ipAddress ?? '' },
        { label: mark('Reported name'), value: (d) => d.reportedName ?? '' },
        { label: mark('Status'), value: (d) => badge(tv('PendingStatus', d.status), d.status === 'Approved' ? 'ok' : d.status === 'Rejected' ? 'bad' : 'warn') },
        { label: mark('First seen'), value: (d) => fmtDate(d.firstSeenUtc) },
        { label: mark('Last seen'), value: (d) => fmtDate(d.lastSeenUtc) },
        { label: mark('Decided'), value: (d) => (d.decidedUtc ? [fmtDate(d.decidedUtc), h('div', { class: 'hint' }, [d.decidedBy, d.message].filter(Boolean).join(': '))] : '') },
      ],
      actions: [
        { label: mark('Approve'), write: true, when: pending, run: (rows) => attempt(() => approve(rows)) },
        { label: mark('Reject'), write: true, when: pending, run: (rows) => reject(rows) },
        { label: mark('Properties'), single: true, run: ([d]) => propertiesDialog(t('Request {0} Properties', d.requestId), d) },
        { label: mark('Delete record'), write: true, kind: 'danger', run: (rows) => remove(rows) },
      ],
    });
    root.append(
      h('h1', {}, t('Pending devices')),
      h('p', { class: 'lead' }, t('Unknown clients waiting for approval (response policy "All" with approval required).')),
      h('div', { class: 'toolbar' },
        h('label', { class: 'field' }, t('Status'), status),
        button(t('Refresh'), () => load(), ''),
        h('span', { class: 'spacer' }),
        session.isAdmin ? [button(t('Approve all'), () => attempt(() => approve(null)), 'primary'), button(t('Delete records'), () => deleteAll(), 'danger')] : null),
      list.el);

    const load = async () => {
      const devices = await attempt(() => api('GET', `/api/pending-devices${query({ status: status.value })}`));
      if (devices) list.show(devices);
    };

    // Approve the chosen devices, or every pending device when rows is null.
    const approve = async (rows) => {
      const single = rows?.length === 1;
      const f = form(approveFields(single, await api('GET', '/api/image-groups')));
      await openDialog({
        title: !rows ? t('Approve every pending device') : single ? t('Approve request {0}', rows[0].requestId) : t('Approve {0} requests', rows.length),
        okText: t('Approve'), wide: true, body: f.el,
        onOk: async () => {
          const body = approveBody(f.values());
          if (rows) {
            await runBatch(rows, name, (d) => api('POST', `/api/pending-devices/${d.requestId}/approve`, { body }), [mark('Request approved.'), mark('{0} requests approved.')]);
          } else {
            const result = await api('POST', '/api/pending-devices/approve-all', { body });
            toast(t('Approved {0} device(s).', result.length), 'ok');
          }
          load();
        },
      });
    };

    const reject = (rows) => {
      const message = field({ name: 'message', label: rows.length === 1 ? t('Message to the client') : t('Message to the clients'), wide: true });
      openDialog({
        title: rows.length === 1 ? t('Reject request {0}', rows[0].requestId) : t('Reject {0} requests', rows.length), okText: t('Reject'), body: h('div', { class: 'form-grid' }, message.el),
        onOk: async () => {
          await runBatch(rows, name, (d) => api('POST', `/api/pending-devices/${d.requestId}/reject`, { body: { message: message.get() } }), [mark('Request rejected.'), mark('{0} requests rejected.')]);
          load();
        },
      });
    };

    const remove = async (rows) => {
      if (await confirmRows(rows.length === 1 ? t('Delete record') : t('Delete records'), rows, (d) => String(d.requestId),
        [mark('Delete the record of request {0}?'), mark('Delete these {0} records?')])) {
        await runBatch(rows, name, (d) => api('DELETE', `/api/pending-devices/${d.requestId}`), [mark('Record deleted.'), mark('{0} records deleted.')]);
        load();
      }
    };

    const deleteAll = async () => {
      const ask = { '': mark('Delete every record?'), Pending: mark('Delete every pending record?'), Approved: mark('Delete every approved record?'), Rejected: mark('Delete every rejected record?') };
      if (await confirmDialog(t('Delete device records'), t(ask[status.value]))) {
        const r = await attempt(() => api('DELETE', `/api/pending-devices${query({ status: status.value })}`));
        if (r) toast(t('Deleted {0} record(s).', r.deleted), 'ok');
        load();
      }
    };

    await load();
  },
};
