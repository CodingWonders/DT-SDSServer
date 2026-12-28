// Image group and install image views: everything under IMAGES (WDS "Install Images").

import {
  api, apiOptional, seg, query, upload, trackJob, jobResult, jobFileUrl, session,
  h, toast, attempt, fmtBytes, fmtDate, badge, table, button, form, field, lockFields,
  openDialog, showDialog, filterEditor, grid, runBatch, confirmRows, allSettings, unattendPicker, acceptDrop,
} from './lib.js';
import { t, tv, mark } from './i18n.js';

/** Install image filter types (WDS image filters on the client SMBIOS data). */
const IMAGE_FILTER_TYPES = ['Manufacturer', 'Model', 'ChassisType', 'BiosVendor', 'BiosVersion', 'Uuid'];

// ---------------------------------------------------------------------------------------
// Section 1: NTFS permission editor (group folders and image files, the WDS user filter)
// ---------------------------------------------------------------------------------------

/**
 * Opens the permission editor. Inherited entries are shown read only; explicit entries can
 * be added, changed or removed. Saving replaces the explicit entries (PUT .../acl). Readers
 * only see the entries.
 */
export async function aclDialog(title, path) {
  const acl = await api('GET', path);
  const inherit = field({ name: 'inherit', label: t('Inherit permissions from the parent folder'), type: 'checkbox', value: acl.inheritFromParent });
  const inherited = acl.entries.filter((e) => e.inherited);
  const explicit = acl.entries.filter((e) => !e.inherited);
  const rowsHost = h('div', {});

  const list = (entries, empty) => table([
    { label: t('Identity (DOMAIN\\name or S-1-...)'), value: (e) => e.identity },
    { label: t('Access'), value: (e) => tv('Access', e.access) },
    { label: t('Type'), value: (e) => tv('EntryType', e.allow ? 'Allow' : 'Deny') },
  ], entries, { empty });

  // One editable row per explicit entry.
  const addRow = (entry = { identity: '', access: 'Read', allow: true }) => {
    const identity = h('input', { type: 'text', value: entry.identity, placeholder: t('DOMAIN\\user or group') });
    const access = h('select', {}, ['Read', 'Modify', 'FullControl'].map((a) => h('option', { value: a }, tv('Access', a))));
    access.value = entry.access;
    const allow = h('select', {}, h('option', { value: 'true' }, tv('EntryType', 'Allow')), h('option', { value: 'false' }, tv('EntryType', 'Deny')));
    allow.value = String(entry.allow);
    const row = h('div', { class: 'filter-row' }, identity, access, allow, button(t('Remove'), () => row.remove(), ''));
    row.read = () => ({ identity: identity.value.trim(), access: access.value, allow: allow.value === 'true' });
    rowsHost.append(row);
  };

  inherit.input.disabled = !session.isAdmin;
  if (session.isAdmin) explicit.forEach(addRow); else rowsHost.append(list(explicit, t('None.')));

  const body = h('div', {},
    inherit.el,
    h('h2', {}, t('Inherited entries (read only)')),
    list(inherited, t('None.')),
    h('p', { class: 'hint' }, t('Explicit entries. For image files they are the WDS user filter: only accounts that can read the file see the image.')),
    rowsHost,
    session.isAdmin ? button(t('Add'), () => addRow(), '') : null);

  return openDialog({
    title, body, wide: true, okText: session.isAdmin ? t('Save') : null, cancelText: session.isAdmin ? t('Cancel') : t('Close'),
    onOk: async () => {
      const entries = [...rowsHost.children].map((r) => r.read()).filter((e) => e.identity);
      await api('PUT', path, { body: { inheritFromParent: inherit.get(), entries } });
      toast(t('Permissions saved.'), 'ok');
    },
  });
}

/**
 * Opens the image filter editor (WDS install image filters). A client sees the image only
 * when its SMBIOS data satisfies every filter; saving an empty list removes them.
 */
async function imageFiltersDialog(image) {
  const filters = await api('GET', `/api/images/${image.id}/filters`);
  const hint = t('Filters decide which client computers see this image, from the hardware data the client reports. A client sees the image only when it meets every filter. With no filters, every client sees it.');
  if (!session.isAdmin) {
    const rows = filters.map((f) => h('div', {}, `${tv('FilterType', f.type)} ${f.policy === 'Exclude' ? '<>' : '='} ${f.values.join(', ')}`));
    return showDialog(`${t('Filters')}: ${image.name}`, h('div', {}, h('p', { class: 'lead' }, hint), rows.length ? rows : t('none')));
  }
  const editor = filterEditor(filters, IMAGE_FILTER_TYPES, hint);
  return openDialog({
    title: `${t('Filters')}: ${image.name}`, wide: true, okText: t('Save'),
    body: h('div', { class: 'form-grid' }, editor.el),
    onOk: async () => {
      await api('PUT', `/api/images/${image.id}/filters`, { body: editor.read() });
      toast(t('Image saved.'), 'ok');
    },
  });
}

// ---------------------------------------------------------------------------------------
// Section 2: image source picker (server path or browser upload) shared by add and replace
// ---------------------------------------------------------------------------------------

/**
 * Builds the source part of a form. resolve() uploads the file when one was chosen (once)
 * and returns { sourcePath, uploadId } to send to the API. dropped is a file to start with.
 */
function sourcePicker(dropped) {
  const path = field({ name: 'sourcePath', label: t('Source WIM or ESD path on the server'), placeholder: 'D:\\sources\\install.wim', wide: true });
  const file = field({ name: 'file', label: t('or a WIM, ESD or SWM file on this computer (uploaded)'), type: 'file', accept: '.wim,.esd,.swm', wide: true });
  const status = h('div', { class: 'hint wide' }, dropped?.name);
  let uploaded = null;
  let uploadedFile = null;
  file.input.addEventListener('change', () => { dropped = null; status.textContent = ''; });

  const resolve = async () => {
    const chosen = file.get() ?? dropped;
    if (chosen) {
      if (uploadedFile !== chosen) {
        uploaded = await upload(chosen, (_, text) => { status.textContent = text; });
        uploadedFile = chosen;
        status.textContent = `${chosen.name} (${fmtBytes(uploaded.size)})`;
      }
      return { sourcePath: null, uploadId: uploaded.uploadId };
    }
    const p = path.get();
    if (!p) throw new Error(t('Enter a server path or choose a file.'));
    return { sourcePath: p, uploadId: null };
  };

  return { el: [path.el, file.el, status], resolve };
}

/** A choice between an existing group and a new one, created by resolve(). */
export function groupPicker(label, names, selected, create) {
  const NEW = '\n';
  const group = field({ name: 'group', label, type: 'select', options: [...names.map((n) => ({ value: n, label: n })), { value: NEW, label: `(${t('New group')})` }], value: selected || names[0] || NEW });
  const f = form([{ name: 'name', label: t('Name') }, { name: 'description', label: t('Description (optional)') }]);
  const update = () => { f.el.hidden = group.input.value !== NEW; };
  group.input.addEventListener('change', update);
  update();
  let created = null;
  return {
    el: h('div', { class: 'wide' }, group.el, f.el),
    resolve: async () => {
      if (group.input.value !== NEW) return group.input.value;
      const v = f.values();
      if (!v.name) throw new Error(t('Enter a name for the group.'));
      if (created !== v.name) {
        await create(v);
        created = v.name;
      }
      return v.name;
    },
  };
}

// ---------------------------------------------------------------------------------------
// Section 3: image groups view
// ---------------------------------------------------------------------------------------

export const imageGroupsView = {
  id: 'image-groups',
  title: mark('Image groups'),
  group: mark('Install Images'),
  async render(root) {
    const list = grid({
      key: (g) => g.name,
      selected: [mark('Selected group'), mark('{0} selected groups')],
      empty: t('No image groups. Create one, then add images to it.'),
      onOpen: (g) => showImages(g),
      columns: [
        { label: mark('Name'), value: (g) => g.name },
        { label: mark('Description'), value: (g) => g.description ?? '' },
        { label: mark('Images'), value: (g) => g.imageCount },
        { label: 'Res.RWM', value: (g) => fmtBytes(g.resourceFileBytes) },
        { label: mark('UNC path'), value: (g) => h('span', { class: 'mono' }, g.uncPath) },
        { label: mark('Modified'), value: (g) => fmtDate(g.modifiedUtc) },
      ],
      actions: [
        { label: mark('Show images'), single: true, run: ([g]) => showImages(g) },
        { label: mark('Edit'), single: true, write: true, run: ([g]) => editGroup(g) },
        { label: mark('Permissions'), single: true, run: ([g]) => attempt(() => aclDialog(t('Permissions of {0}', g.name), `/api/image-groups/${seg(g.name)}/acl`)) },
        { label: mark('Compact'), write: true, run: (rows) => compact(rows) },
        { label: mark('Delete'), write: true, kind: 'danger', run: (rows) => deleteGroups(rows) },
      ],
    });
    root.append(
      h('h1', {}, t('Image groups')),
      h('p', { class: 'lead' }, t('Images of one group share their files, so similar images take little extra space. Permissions can be set for a whole group.')),
      h('div', { class: 'toolbar' }, session.isAdmin ? button(t('New group'), () => createGroup(), 'primary') : null, button(t('Refresh'), () => load(), '')),
      list.el);

    const showImages = (g) => { location.hash = `images/${encodeURIComponent(g.name)}`; };

    const load = async () => {
      const groups = await attempt(() => api('GET', '/api/image-groups'));
      if (groups) list.show(groups);
    };

    const createGroup = () => {
      const f = form([{ name: 'name', label: t('Name') }, { name: 'description', label: t('Description') }]);
      openDialog({
        title: t('New image group'), body: f.el, okText: t('Create'),
        onOk: async () => {
          await api('POST', '/api/image-groups', { body: f.values() });
          toast(t('Group created.'), 'ok');
          load();
        },
      });
    };

    const editGroup = (g) => {
      const f = form([
        { name: 'name', label: t('Name (renames the folder)'), value: g.name },
        { name: 'description', label: t('Description'), value: g.description },
      ]);
      openDialog({
        title: t('Edit {0}', g.name), body: f.el, okText: t('Save'),
        onOk: async () => {
          const v = f.values();
          await api('PATCH', `/api/image-groups/${seg(g.name)}`, { body: { name: v.name === g.name ? null : v.name, description: v.description ?? '' } });
          toast(t('Group saved.'), 'ok');
          load();
        },
      });
    };

    const compact = async (rows) => {
      if (!await confirmRows(rows.length === 1 ? t('Compact group') : t('Compact groups'), rows, (g) => g.name,
        [mark('Compact the group {0}?'), mark('Compact these {0} groups?')],
        t('This rebuilds Res.RWM to reclaim the space of deleted images. Clients cannot install images of a group while it is compacted.'), t('Compact'))) return;
      await runBatch(rows, (g) => g.name, async (g) => {
        trackJob(await api('POST', `/api/image-groups/${seg(g.name)}/compact`), {
          onDone: (j) => {
            const r = jobResult(j);
            if (j.status === 'Succeeded' && r) toast(`${g.name}: ${t('Group compacted: {1} reclaimed.', 1, fmtBytes(r.bytesReclaimed))}`, 'ok');
            load();
          },
        });
      });
    };

    const deleteGroups = (rows) => {
      const images = rows.reduce((n, g) => n + (g.imageCount || 0), 0);
      const force = field({ name: 'force', label: rows.length === 1 ? t('Also delete the {0} image(s) it contains', images) : t('Also delete the {0} image(s) they contain', images), type: 'checkbox', value: false });
      openDialog({
        title: rows.length === 1 ? t('Delete image group') : t('Delete {0} image groups', rows.length),
        body: h('div', {}, h('p', {}, rows.length === 1
          ? t('Delete the image group {0} and its folder?', rows[0].name)
          : t('Delete these image groups and their folders: {0}?', rows.map((g) => g.name).join(', '))), images ? force.el : null),
        okText: t('Delete'),
        onOk: async () => {
          await runBatch(rows, (g) => g.name, (g) => api('DELETE', `/api/image-groups/${seg(g.name)}${query({ force: force.get() || null })}`),
            [mark('Group deleted.'), mark('{0} groups deleted.')]);
          load();
        },
      });
    };

    await load();
  },
};

// ---------------------------------------------------------------------------------------
// Section 4: install images view
// ---------------------------------------------------------------------------------------

export const imagesView = {
  id: 'images',
  title: mark('Install images'),
  group: mark('Install Images'),
  async render(root, { argument, action } = {}) {
    const groupFilter = h('select', { onchange: () => load() });
    const one = [mark('Selected image'), mark('{0} selected images')];
    const list = grid({
      key: (i) => String(i.id),
      selected: one,
      empty: t('No images. Use "Add images", or drop a WIM or ESD file here.'),
      onOpen: (i) => attempt(() => editImage(i)),
      columns: [
        { label: mark('Name'), value: (i) => [i.name, i.description ? h('div', { class: 'hint' }, i.description) : null] },
        { label: mark('Group'), value: (i) => i.groupName },
        { label: mark('File'), value: (i) => h('span', { class: 'mono' }, i.fileName) },
        { label: mark('Arch'), value: (i) => i.architecture },
        { label: mark('Version'), value: (i) => [i.version ?? '', i.editionId ? h('div', { class: 'hint' }, i.editionId) : null] },
        { label: mark('Languages'), value: (i) => (i.languages || []).join(', ') },
        { label: mark('Size'), value: (i) => fmtBytes(i.totalBytes) },
        { label: mark('Priority'), value: (i) => i.priority },
        { label: mark('State'), value: (i) => [
          i.enabled ? badge(t('Enabled'), 'ok') : badge(t('Disabled'), 'warn'), ' ',
          badge(tv('ImageStatus', i.status), i.status === 'Ready' ? '' : 'bad'),
          i.hasUnattend ? [' ', badge(t('Unattend'))] : null,
          i.filters?.length ? [' ', badge(`${t('Filters')}: ${i.filters.length}`)] : null] },
      ],
      actions: [
        { label: mark('Properties'), single: true, run: ([i]) => attempt(() => editImage(i)) },
        { label: mark('Enable'), write: true, when: (i) => !i.enabled, run: (rows) => setEnabled(rows, true) },
        { label: mark('Disable'), write: true, when: (i) => i.enabled, run: (rows) => setEnabled(rows, false) },
        { label: mark('Filters'), single: true, run: ([i]) => attempt(() => imageFiltersDialog(i)).then(load) },
        { label: mark('Permissions'), single: true, run: ([i]) => attempt(() => aclDialog(t('Permissions of {0}', i.fileName), `/api/images/${i.id}/acl`)) },
        { label: mark('Export'), single: true, write: true, run: ([i]) => exportImage(i) },
        { label: mark('Copy'), write: true, run: (rows) => copyImages(rows, false) },
        { label: mark('Move'), write: true, run: (rows) => copyImages(rows, true) },
        { label: mark('Replace'), single: true, write: true, run: ([i]) => replaceImage(i) },
        { label: mark('Delete'), write: true, kind: 'danger', run: (rows) => deleteImages(rows) },
      ],
    });
    root.append(
      h('h1', {}, t('Install images')),
      h('div', { class: 'toolbar' },
        h('label', { class: 'field' }, t('Image group'), groupFilter),
        session.isAdmin ? button(t('Add images'), () => addImages(), 'primary') : null,
        button(t('Refresh'), () => load(), '')),
      list.el);
    if (session.isAdmin) acceptDrop(root, ['.wim', '.esd', '.swm'], (file) => addImages(file));

    let groups = [];

    const loadGroups = async (selected) => {
      groups = (await attempt(() => api('GET', '/api/image-groups'))) ?? [];
      const current = selected ?? groupFilter.value;
      groupFilter.replaceChildren(h('option', { value: '' }, t('(all groups)')), ...groups.map((g) => h('option', { value: g.name }, g.name)));
      groupFilter.value = groups.some((g) => g.name === current) ? current : '';
      if (selected && groupFilter.value !== selected) toast(t('The image group {0} no longer exists. It may have been renamed or deleted.', selected), 'error');
    };

    const load = async () => {
      const images = await attempt(() => api('GET', `/api/images${query({ group: groupFilter.value })}`));
      if (images) list.show(images);
    };
    const reload = async () => { await loadGroups(); await load(); };

    // Add images: choose group and source, read the file, pick images, then queue the job.
    const addImages = (dropped) => {
      const group = groupPicker(t('Image group'), groups.map((g) => g.name), groupFilter.value, (v) => api('POST', '/api/image-groups', { body: v }));
      const source = sourcePicker(dropped);
      const indexHost = h('div', { class: 'checklist wide' }, h('span', { class: 'hint' }, t('Press "Read the file" to list its images. With none selected, every image is added.')));
      const opts = form([
        { name: 'name', label: t('Image name (only for a single image)') },
        { name: 'description', label: t('Description (only for a single image)') },
        { name: 'fileName', label: t('File name in the group (optional)'), placeholder: t('defaults to the source name') },
        { name: 'priority', label: t('Priority (optional)'), type: 'number' },
        { name: 'enabled', label: t('Offer the images to computers right away'), type: 'checkbox', value: true },
      ]);
      const unattend = unattendPicker(t('Image unattend file (optional)'), false);

      const inspect = async () => {
        const src = await source.resolve();
        const found = await api('POST', `/api/images/inspect${query({ uploadId: src.uploadId })}`, { body: { sourcePath: src.sourcePath } });
        indexHost.replaceChildren(...found.map((img) => h('label', {},
          h('input', { type: 'checkbox', value: img.index }),
          `${img.index}: ${img.name || t('Image {0}', img.index)} (${[img.architecture, img.editionId, img.version, fmtBytes(img.totalBytes)].filter(Boolean).join(', ')})`)));
      };

      openDialog({
        title: t('Add images'), okText: t('Add'), wide: true,
        body: h('div', { class: 'form-grid' }, group.el, source.el,
          h('div', { class: 'wide' }, button(t('Read the file'), () => attempt(inspect), '')), indexHost, opts.fields.map((f) => f.el), unattend.el),
        onOk: async () => {
          const src = await source.resolve();
          const target = await group.resolve();
          const indexes = [...indexHost.querySelectorAll('input:checked')].map((c) => Number(c.value));
          const body = { ...opts.values(), unattendXml: unattend.result() ?? null, sourcePath: src.sourcePath, indexes: indexes.length ? indexes : null };
          const job = await api('POST', `/api/image-groups/${seg(target)}/images${query({ uploadId: src.uploadId })}`, { body });
          trackJob(job, { onDone: reload });
          reload();
        },
      });
    };

    const editImage = async (i) => {
      const f = form([
        { name: 'name', label: t('Name'), value: i.name },
        { name: 'priority', label: t('Priority'), type: 'number', value: i.priority },
        { name: 'description', label: t('Description'), value: i.description, wide: true },
        { name: 'enabled', label: t('Enabled'), type: 'checkbox', value: i.enabled },
      ]);
      const unattend = unattendPicker(t('Unattend file:'), i.hasUnattend, !session.isAdmin);
      if (!session.isAdmin) lockFields(f);
      await openDialog({
        title: t('{0} Properties', i.name), wide: true, okText: session.isAdmin ? t('Save') : null, cancelText: session.isAdmin ? t('Cancel') : t('Close'),
        body: h('div', { class: 'form-grid' }, f.fields.map((x) => x.el), unattend.el, allSettings(i)),
        onOk: async () => {
          const v = f.values();
          if (!v.name) throw new Error(t('Enter a name for the image.'));
          await api('PATCH', `/api/images/${i.id}`, { body: { ...v, description: v.description ?? '' } });
          const xml = unattend.result();
          if (xml) await api('PUT', `/api/images/${i.id}/unattend`, { body: xml, contentType: 'application/xml' });
          if (xml === null) await apiOptional('DELETE', `/api/images/${i.id}/unattend`);
          toast(t('Image saved.'), 'ok');
          load();
        },
      });
    };

    const setEnabled = async (rows, enabled) => {
      await runBatch(rows, (i) => i.name, (i) => api('PATCH', `/api/images/${i.id}`, { body: { enabled } }),
        enabled ? [mark('Image enabled.'), mark('{0} images enabled.')] : [mark('Image disabled.'), mark('{0} images disabled.')]);
      load();
    };

    // Export: to a server path, or to the staging area and then download from the job.
    const exportImage = (i) => {
      const f = form([
        { name: 'destinationPath', label: t('Save it on the server'), placeholder: t('empty: download it to this computer'), wide: true },
        { name: 'append', label: t('Add it to the file if it already exists'), type: 'checkbox', wide: true },
        { name: 'name', label: t('Exported image name'), value: i.name },
        { name: 'description', label: t('Exported description'), value: i.description },
      ]);
      openDialog({
        title: t('Export {0}', i.name), body: f.el, okText: t('Export'),
        onOk: async () => {
          const job = await api('POST', `/api/images/${i.id}/export`, { body: f.values() });
          trackJob(job, {
            onDone: (j) => {
              const r = jobResult(j);
              if (j.status !== 'Succeeded' || !r) return;
              if (r.staged) {
                showDialog(t('Export image'), h('div', {},
                  h('p', {}, `${r.name} (${fmtBytes(r.bytes)})`),
                  h('a', { class: 'btn', href: jobFileUrl(j.id), download: '' }, t('Download'))));
              } else {
                toast(t('Exported to {0}.', r.path), 'ok', 10000);
              }
            },
          });
        },
      });
    };

    const copyImages = (rows, move) => {
      const single = rows.length === 1 ? rows[0] : null;
      const targets = groups.map((g) => g.name).filter((n) => rows.some((i) => i.groupName !== n));
      if (targets.length === 0) {
        toast(t('Another image group is needed.'), 'error');
        return;
      }
      const f = form([
        { name: 'targetGroup', label: t('Target group'), type: 'select', options: targets },
        ...(single ? [
          { name: 'fileName', label: t('File name'), placeholder: t('defaults to the current name') },
          { name: 'name', label: t('Image name'), value: single.name },
          { name: 'description', label: t('Description'), value: single.description },
        ] : []),
      ]);
      openDialog({
        title: single ? t(move ? mark('Move {0}') : mark('Copy {0}'), single.name) : t(move ? mark('Move {0} images') : mark('Copy {0} images'), rows.length),
        body: f.el, okText: move ? t('Move') : t('Copy'),
        onOk: async () => {
          const v = f.values();
          await runBatch(rows.filter((i) => i.groupName !== v.targetGroup), (i) => i.name, async (i) => {
            trackJob(await api('POST', `/api/images/${i.id}/${move ? 'move' : 'copy'}`, { body: v }), { onDone: reload });
          });
        },
      });
    };

    const replaceImage = (i) => {
      const source = sourcePicker();
      const index = field({ name: 'index', label: t('Index of the image in that file'), type: 'number', value: 1 });
      openDialog({
        title: t('Replace {0}', i.name), okText: t('Replace'),
        body: h('div', { class: 'form-grid' }, h('p', { class: 'lead wide' }, t('The image keeps its name, priority and settings.')), source.el, index.el),
        onOk: async () => {
          const src = await source.resolve();
          const job = await api('POST', `/api/images/${i.id}/replace${query({ uploadId: src.uploadId })}`, { body: { sourcePath: src.sourcePath, index: index.get() ?? 1 } });
          trackJob(job, { onDone: () => load() });
        },
      });
    };

    const deleteImages = async (rows) => {
      const names = [...new Set(rows.map((i) => i.groupName))].join(', ');
      if (await confirmRows(rows.length === 1 ? t('Delete image') : t('Delete images'), rows, (i) => i.name,
        [mark('Delete the image {0}?'), mark('Delete these {0} images?')], t('The data stays in Res.RWM until the group {0} is compacted.', names))) {
        await runBatch(rows, (i) => i.name, (i) => api('DELETE', `/api/images/${i.id}`), [mark('Image deleted.'), mark('{0} images deleted.')]);
        reload();
      }
    };

    await loadGroups(argument || undefined);
    await load();
    if (action === 'add' && session.isAdmin) addImages();

  },
};
