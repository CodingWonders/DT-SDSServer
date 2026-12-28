// Carries the WDS server of the SDS server machine over to SDS, in dependency order: settings, client
// unattend, image groups and install images, the boot image, driver groups, driver packages, prestaged
// devices and multicast transmissions. The same steps as WdsMigrator of SDS Manager: the SDS server
// reads WDS and copies its files; everything goes through the API. WDS is only read, unless it is
// stopped at the end. One item that fails is logged and the migration goes on with the next.

import { ApiError, api, seg, query, jobResult, fmtBytes } from './lib.js';
import { t, tv } from './i18n.js';

const IMAGE_FILTERS = ['Manufacturer', 'Model', 'ChassisType', 'BiosVendor', 'BiosVersion', 'Uuid'];
const DRIVER_FILTERS = ['Manufacturer', 'Model', 'ChassisType', 'BiosVendor', 'BiosVersion', 'InstallImage', 'OsVersion', 'OsEdition', 'OsLanguage'];

const same = (a, b) => String(a ?? '').toLowerCase() === String(b ?? '').toLowerCase();
const hex = (v) => String(v ?? '').replace(/[^0-9a-f]/gi, '').toLowerCase();
const text = (v) => String(v ?? '').trim();

/** SDS architecture of a WDS one; null when SDS has no such clients. */
const architecture = (wds) => ({ x86: 'x86', x64: 'amd64', amd64: 'amd64', arm64: 'arm64' })[String(wds ?? '').toLowerCase()] ?? null;

class Stopped extends Error {}

/**
 * Runs the migration.
 * inventory: GET /api/server/wds/inventory. choice: { settings, clientUnattend, imageGroups, images,
 * bootImage, driverGroups, driverPackages, clients, transmissions, stopWds }, with the chosen objects of
 * the inventory. report: { stage(text), percent(0..100), log(level, text) }, level is info, ok, note or
 * error. isStopped() is asked between steps.
 * Returns { migrated, skipped, failed, stopped }.
 */
export async function migrate(inventory, choice, report, isStopped) {
  const sum = { migrated: 0, skipped: 0, failed: 0, stopped: false };
  const done = (m) => { sum.migrated++; report.log('ok', m); };
  const skipped = (m) => { sum.skipped++; report.log('note', m); };
  const failed = (what, e) => { sum.failed++; report.log('error', `${what}: ${e.message || e}`); };
  const check = () => { if (isStopped()) throw new Stopped(); };
  let stage = 0;
  let stages = [];
  const stagePercent = (p) => report.percent(Math.floor((stage * 100 + Math.max(0, Math.min(100, p))) / stages.length));

  /** Jobs cannot be stopped halfway, so they are always followed to the end. */
  const waitForJob = async (job, progress) => {
    while (job && job.status !== 'Succeeded' && job.status !== 'Failed') {
      await new Promise((r) => setTimeout(r, 1000));
      job = await api('GET', `/api/jobs/${seg(job.id)}`);
      progress?.(job.progress ?? 0);
    }
    return job;
  };
  /** Follows a job; endedText says that it did not succeed when the server gives no reason. */
  const succeed = async (job, endedText, progress) => {
    const end = await waitForJob(job, progress);
    if (end.status !== 'Succeeded') throw new Error(end.error || t(endedText, tv('JobStatus', end.status)));
    return end;
  };

  const settings = async () => {
    const s = inventory.settings;
    try {
      const v = await api('GET', '/api/server/settings');
      const set = (name, value) => { if (text(value)) v[name] = value; };
      v.responsePolicy = !s.answerClients ? 'RespondToNone' : s.answerOnlyKnownClients ? 'KnownOnly' : 'All';
      v.requireApprovalForUnknown = s.requireApproval;
      v.pendingPollIntervalSeconds = s.pollIntervalSeconds;
      v.pendingMaxRetries = s.pollMaxRetry;
      set('pendingMessage', s.pendingMessage);
      v.pendingRecordRetentionDays = s.approvedRetentionDays;
      set('namingPolicy', s.namingPolicy);

      const ou = text(s.newMachineOU);
      const kind = text(s.ouType).toLowerCase();
      if (kind === 'userdomain') v.accountLocation = 'UserDomain';
      else if (kind === 'userou') v.accountLocation = 'UserOrganizationalUnit';
      else if (kind !== 'serverdomain' && ou) {
        // Custom, or a type that could not be read: an OU that is set can only be the custom one.
        v.accountLocation = 'Specific';
        v.organizationalUnit = ou;
      } else {
        v.accountLocation = 'ServerDomain';
        if (kind === 'custom') report.log('note', t('WDS uses a custom computer account OU but none is set; SDS creates accounts in the server domain.'));
      }
      v.joinDomain = s.joinDomain;
      v.defaultJoinRights = s.defaultJoinRights;
      set('defaultJoinUser', s.defaultJoinUser);

      v.clientLoggingEnabled = s.clientLoggingEnabled;
      v.clientLoggingLevel = ['None', 'Errors', 'Warnings', 'Info'][Math.max(0, Math.min(3, s.clientLogLevel ?? 3))];
      set('defaultBootProgram', s.defaultBootProgram);

      if (text(s.multicastStart) && text(s.multicastEnd)) {
        v.multicastAddressStart = s.multicastStart;
        v.multicastAddressEnd = s.multicastEnd;
      }
      if (s.udpStartPort > 0 && s.udpEndPort >= s.udpStartPort) {
        v.multicastPortStart = s.udpStartPort;
        v.multicastPortEnd = s.udpEndPort;
      }
      const policy = text(s.slowClientPolicy).toLowerCase();
      v.multicastTransferMode = !policy.includes('multistream') ? 'SingleSession' : s.multistreamCount >= 3 ? 'ThreeStreams' : 'TwoStreams';
      v.multicastSlowClientThresholdKbps = policy.includes('autodisconnect') ? s.autoDisconnectKbps : 0;
      v.multicastFallbackToUnicast = s.slowClientFallback;
      if (s.multicastTtl > 0) v.multicastTimeToLive = Math.min(255, s.multicastTtl);

      await api('PUT', '/api/server/settings', { body: v });
      done(t('Server settings migrated: answer policy, pending devices, naming and domain join, client logging, multicast.'));
      report.log('info', t('WDS settings without an SDS counterpart are not carried over: PXE prompt policy, response delay, banned GUIDs, BCD refresh, TFTP and interface bind settings.'));
    } catch (e) {
      failed(t('Server settings'), e);
    }
  };

  const clientUnattend = async () => {
    // SDS has one client unattend per architecture; the UEFI variants of WDS share it.
    const taken = {};
    const isUefi = (k) => /uefi$/i.test(k);
    const keys = Object.keys(inventory.clientUnattend || {}).sort((a, b) => isUefi(a) - isUefi(b));
    for (const key of keys) {
      const arch = architecture(key.replace(/uefi/i, ''));
      if (!arch) skipped(t('Client unattend for {0}: SDS has no {0} clients.', key));
      else if (taken[arch]) skipped(t('Client unattend for {0}: SDS already gets the {1} file for {2}.', key, taken[arch], arch));
      else {
        taken[arch] = key;
        check();
        try {
          await api('PUT', `/api/server/client-unattend/${arch}`, { body: inventory.clientUnattend[key], contentType: 'application/xml' });
          done(t('Client unattend for {0} set from the {1} file.', arch, key));
        } catch (e) {
          failed(t('Client unattend for {0}', key), e);
        }
      }
    }
  };

  /** The WDS filters as SDS ones; types SDS does not know are logged and left out. */
  const imageFilters = (image, label) => (image.filters || []).flatMap((f) => {
    const type = IMAGE_FILTERS.find((x) => same(x, f.type));
    if (!type) report.log('note', t('{0}: SDS has no {1} image filter; that filter is left out.', label, f.type));
    else if (!f.values?.length) report.log('note', t('{0}: the {1} image filter has no values; it is left out.', label, f.type));
    else return [{ type, policy: f.policy, values: f.values }];
    return [];
  });

  /** Gives the registered images their WDS name, description, state, priority and permissions. */
  const finishGroup = async (group, chosen) => {
    try {
      if (group.acl) await api('PUT', `/api/image-groups/${seg(group.name)}/acl`, { body: group.acl });
    } catch (e) {
      failed(t('Permissions of image group "{0}"', group.name), e);
    }
    const registered = await api('GET', `/api/images${query({ group: group.name })}`);
    for (const image of chosen) {
      const label = `${group.name}\\${image.fileName}`;
      const sds = registered.find((r) => same(r.fileName, image.fileName));
      if (!sds) {
        failed(label, new Error(t('SDS did not register the copied image; see the messages above.')));
        continue;
      }
      try {
        const body = { name: image.name, description: image.description ?? '', enabled: image.enabled };
        if (!image.priorityDefaulted) body.priority = Math.min(2147483647, image.priority);
        await api('PATCH', `/api/images/${sds.id}`, { body });
        if (image.acl) await api('PUT', `/api/images/${sds.id}/acl`, { body: image.acl });
        const filters = imageFilters(image, label);
        if (filters.length) await api('PUT', `/api/images/${sds.id}/filters`, { body: filters });
        const extras = [image.hasUnattend ? t('its unattend file') : null, filters.length ? t('{0} image filter(s)', filters.length) : null].filter(Boolean);
        done(t('Install image "{0}" ({1}){2}.', image.name, label, extras.length ? ` ${t('with {0}', extras.length === 2 ? t('{0} and {1}', ...extras) : extras[0])}` : ''));
      } catch (e) {
        failed(label, e);
      }
    }
    if (chosen.length && chosen.length < group.images.length) {
      // Res.RWM still holds the files of the images left out; compaction drops them.
      try {
        const job = await waitForJob(await api('POST', `/api/image-groups/${seg(group.name)}/compact`));
        report.log(job.status === 'Succeeded' ? 'info' : 'note', t('Res.RWM of "{0}" compacted: {1}.', group.name, tv('JobStatus', job.status)));
      } catch (e) {
        report.log('note', t('Res.RWM of "{0}" could not be compacted: {1}', group.name, e.message));
      }
    }
    if (!chosen.length) done(t('Image group "{0}" (empty).', group.name));
  };

  const images = async () => {
    const existing = await api('GET', '/api/image-groups');
    const total = choice.imageGroups.reduce((n, g) => n + (g.bytes || 0), 0);
    let before = 0;
    for (const group of choice.imageGroups) {
      check();
      const label = t('Image group "{0}"', group.name);
      const chosen = group.images.filter((i) => choice.images.includes(i));
      if (existing.some((g) => same(g.name, group.name))) {
        skipped(t('Image group "{0}" already exists in SDS; its images were not migrated. Rename or delete the SDS group and run the wizard again.', group.name));
      } else {
        let copied = false;
        try {
          report.log('info', t('The server is copying image group "{0}" ({1}).', group.name, fmtBytes(group.bytes)));
          const job = await succeed(await api('POST', `/api/server/wds/image-groups/${seg(group.name)}/copy`, { body: { images: chosen.map((i) => i.fileName) } }),
            'The copy job ended with status {0}.', (p) => stagePercent(total ? ((before + (group.bytes * p) / 100) * 100) / total : p));
          for (const w of jobResult(job)?.warnings ?? []) report.log('note', w);
          copied = true;
        } catch (e) {
          // 409: the folder exists, or WDS stopped meanwhile. The server says which.
          if (e instanceof ApiError && e.status === 409) skipped(`${label}: ${e.message}`); else failed(label, e);
        }
        if (copied) await finishGroup(group, chosen);
      }
      before += group.bytes || 0;
      stagePercent(total ? (before * 100) / total : 100);
    }
  };

  const bootImage = async () => {
    const boot = choice.bootImage;
    try {
      report.log('info', t('The server is copying boot image {0} ({1}).', boot.fileName, boot.architecture));
      await succeed(await api('POST', '/api/server/wds/boot-image', { body: { architecture: boot.architecture, fileName: boot.fileName } }), 'The copy job ended with status {0}.', stagePercent);
      done(t('Boot image "{0}" is now the SDS boot image (the previous one is kept as boot.wim.bak).', boot.name));
    } catch (e) {
      failed(t('Boot image'), e);
    }
  };

  /** WDS names install images by id; SDS takes names, so the ids become the names they stand for. */
  const driverFilter = (group, f) => {
    const note = (m) => { report.log('note', m); return null; };
    const type = DRIVER_FILTERS.find((x) => same(x, f.type));
    if (!type) return note(t('Driver group "{0}": SDS has no {1} filter; that filter is left out.', group, f.type));
    if (f.policy !== 'Include' && f.policy !== 'Exclude') return note(t('Driver group "{0}": the {1} filter uses the WDS operator {2}, which SDS does not have (only include and exclude); that filter is left out.', group, f.type, f.policy));
    let values = f.values || [];
    if (type === 'InstallImage') {
      const all = inventory.imageGroups.flatMap((g) => g.images);
      values = [...new Set(values.flatMap((id) => {
        const image = all.find((i) => same(i.id, id));
        if (!image) note(t('Driver group "{0}": the install image filter names image {1}, which is not on the WDS server; that value is left out.', group, id));
        return image ? [image.name] : [];
      }))];
    }
    if (!values.length) return note(t('Driver group "{0}": the {1} filter has no values left; it is left out.', group, f.type));
    return { type, policy: f.policy, values };
  };

  const driverGroups = async () => {
    const existing = (await api('GET', '/api/driver-groups')).map((g) => g.name);
    for (const group of choice.driverGroups) {
      check();
      if (existing.some((n) => same(n, group.name))) {
        skipped(t('Driver group "{0}" already exists in SDS; its packages are added to it.', group.name));
        continue;
      }
      try {
        const filters = (group.filters || []).map((f) => driverFilter(group.name, f)).filter(Boolean);
        await api('POST', '/api/driver-groups', { body: { name: group.name, enabled: group.enabled, applicability: same(group.applicability, 'All') ? 'All' : 'Matching', filters } });
        existing.push(group.name);
        done(t('Driver group "{0}" ({1} filter(s)).', group.name, filters.length));
      } catch (e) {
        failed(t('Driver group "{0}"', group.name), e);
      }
    }
  };

  const driverPackages = async () => {
    const sdsGroups = (await api('GET', '/api/driver-groups')).map((g) => g.name);
    const existing = await api('GET', '/api/drivers');
    for (const [index, p] of choice.driverPackages.entries()) {
      check();
      stagePercent((index * 100) / choice.driverPackages.length);
      const arch = architecture(p.architecture);
      const groups = (p.groups || []).filter((g) => sdsGroups.some((n) => same(n, g)));
      try {
        const known = existing.find((d) => same(d.infName, String(p.infPath ?? '').split('\\').pop()) && same(d.version, p.version) && same(d.architecture, arch));
        if (known) {
          for (const g of groups) await api('POST', `/api/driver-groups/${seg(g)}/packages`, { body: { packageIds: [known.id] } });
          skipped(t('Driver package "{0}" is already in SDS{1}.', p.name, groups.length ? t('; added to {0}', groups.join(', ')) : ''));
          continue;
        }
        await succeed(await api('POST', '/api/drivers/import', { body: { sourcePath: p.infPath, architectures: arch ? [arch] : null, driverGroups: groups, enabled: p.enabled } }), 'The import job ended with status {0}.');
        done(t('Driver package "{0}"{1}.', p.name, groups.length ? ` ${t('in {0}', groups.join(', '))}` : ''));
      } catch (e) {
        failed(t('Driver package "{0}"', p.name), e);
      }
    }
  };

  const clients = async () => {
    const existing = await api('GET', '/api/computers');
    for (const c of choice.clients) {
      check();
      const label = t('Device "{0}" ({1})', c.name, c.deviceId);
      const id = String(c.deviceId ?? '').replace(/[{}:\-\s]/g, '');
      const isHex = /^[0-9a-f]+$/i.test(id);
      const mac = id.length === 12 ? id : null;
      const guid = id.length === 32 && isHex ? id.toLowerCase().replace(/^(.{8})(.{4})(.{4})(.{4})(.{12})$/, '$1-$2-$3-$4-$5') : null;
      if (!text(c.name) || (!mac && !guid)) {
        skipped(t('{0}: no name or no MAC address / GUID that SDS accepts.', label));
        continue;
      }
      if (existing.some((x) => same(x.name, c.name) || (mac && hex(x.macAddress) === hex(mac)) || (guid && hex(x.smbiosGuid) === hex(guid)))) {
        skipped(t('{0} is already a known computer in SDS.', label));
        continue;
      }
      try {
        if (c.unattendXml == null && text(c.unattendFile)) report.log('note', t('{0}: its client unattend file could not be read: {1}', label, c.unattendFile));
        await api('POST', '/api/computers', { body: {
          name: c.name, macAddress: mac, smbiosGuid: guid, description: 'Migrated from WDS', joinDomain: c.joinDomain, domain: c.domain,
          organizationalUnit: c.organizationalUnit, user: c.user, joinRights: c.joinRights, referralServer: c.referralServer,
          bootProgram: c.bootProgram, bootImagePath: c.bootImagePath, imageGroup: c.group, clientUnattend: c.unattendXml } });
        done(`${label}.`);
      } catch (e) {
        failed(label, e);
      }
    }
  };

  const transmissions = async () => {
    const sdsImages = await api('GET', '/api/images');
    for (const x of choice.transmissions) {
      check();
      const label = t('Transmission "{0}"', x.name);
      const image = sdsImages.find((i) => same(i.groupName, x.imageGroup) && same(i.fileName, x.fileName));
      if (!image) {
        skipped(t('{0}: its image {1}\\{2} is not in SDS.', label, x.imageGroup, x.fileName));
        continue;
      }
      try {
        await api('POST', '/api/multicast', { body: { name: x.name, installImageId: image.id, type: x.type, startClientThreshold: x.clientThreshold ?? null, startTimeUtc: x.startTime ? new Date(x.startTime).toISOString() : null } });
        done(`${label}.`);
      } catch (e) {
        failed(label, e);
      }
    }
  };

  const stopWds = async () => {
    try {
      const r = await api('POST', '/api/server/wds/stop');
      done(t('The WDS service is stopped and disabled. WDS data was left in place.'));
      // SharpPXE could not bind UDP 67, 69 and 4011 while WDS held them.
      if (r?.pxeServerRestarted) done(t('The SharpPXE service was restarted so it can use the ports WDS released.'));
      if (r?.warning) failed(t('Restarting the SharpPXE service (restart it by hand)'), new Error(r.warning));
    } catch (e) {
      failed(t('Stopping the WDS service'), e);
    }
  };

  stages = [
    [choice.settings, t('Server settings'), settings],
    [choice.clientUnattend, t('Client unattend files'), clientUnattend],
    [choice.imageGroups.length, t('Image groups and install images'), images],
    [choice.bootImage, t('Boot image'), bootImage],
    [choice.driverGroups.length, t('Driver groups'), driverGroups],
    [choice.driverPackages.length, t('Driver packages'), driverPackages],
    [choice.clients.length, t('Prestaged devices'), clients],
    [choice.transmissions.length, t('Multicast transmissions'), transmissions],
    [choice.stopWds, t('WDS service'), stopWds],
  ].filter(([wanted]) => wanted);

  try {
    for (stage = 0; stage < stages.length; stage++) {
      check();
      const [, name, work] = stages[stage];
      report.stage(name);
      report.log('info', name);
      stagePercent(0);
      await work();
    }
    report.stage(t('Done'));
    report.percent(100);
  } catch (e) {
    if (!(e instanceof Stopped)) throw e;
    sum.stopped = true;
    report.log('note', t('Migration stopped. What was migrated before stays in SDS; running the wizard again skips it.'));
  }
  return sum;
}
