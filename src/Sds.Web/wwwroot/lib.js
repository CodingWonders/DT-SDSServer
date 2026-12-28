// Shared helpers of the SDS Console: API access, uploads, background job tracking and the
// small set of UI building blocks (elements, forms, tables, dialogs, toasts) every view uses.
//
// Security note: every piece of text coming from the server is inserted with textContent
// (through h()), never as HTML, so names of images, drivers or computers cannot inject markup.

import { t, tv, tn, language } from './i18n.js';

/** The signed in account (GET /api/auth/me), set by app.js. Readers do not see write actions. */
export const session = { user: null, get isAdmin() { return this.user?.role === 'Admin' || this.user?.isAdmin === true; } };

// ---------------------------------------------------------------------------------------
// Section 1: API access
// ---------------------------------------------------------------------------------------

/** Base address of the SDS REST API, provided by /config.js (no trailing slash). */
export const API = String(window.SDS_API || 'http://localhost:8350').replace(/\/+$/, '');

/** sessionStorage key: when the page last sent the browser to accept the API certificate. */
const TRUST_KEY = 'sds.trustAttempt';
/** Do not send the browser again within this time, so an API that is down cannot cause a loop. */
const TRUST_RETRY_MS = 60_000;

function readTrustAttempt() {
  try { return Number(sessionStorage.getItem(TRUST_KEY)) || 0; } catch { return 0; }
}

function writeTrustAttempt(value) {
  try {
    if (value) { sessionStorage.setItem(TRUST_KEY, String(value)); } else { sessionStorage.removeItem(TRUST_KEY); }
  } catch {
    // Storage blocked (private mode): the retry limit then only lasts for this page load.
  }
}

/**
 * Makes sure the browser accepts the API's certificate, before the sign-in page talks to it.
 *
 * With a self-signed certificate on the API (HTTPS), fetch() fails without any prompt until the
 * browser has accepted that certificate, and a page cannot open the prompt for a fetch. So when
 * the API cannot be reached over HTTPS, the browser is sent to the API's /api/trust address as
 * an ordinary page visit: it shows its certificate warning there, and once the user accepts,
 * the API sends the browser straight back to this page. Over HTTP, or when the API answers,
 * nothing happens. If the API still cannot be reached after one round trip within a minute
 * (server down, firewall), the page stays put and the sign-in screen reports the error.
 */
export async function ensureApiTrusted() {
  if (!API.startsWith('https:')) {
    return;
  }

  try {
    await fetch(`${API}/api/trust`, { credentials: 'omit' });
    writeTrustAttempt(0);
    return;
  } catch {
    // Untrusted certificate, or the API is unreachable: the browser does not say which.
  }

  const now = Date.now();
  if (now - readTrustAttempt() < TRUST_RETRY_MS) {
    return;
  }

  writeTrustAttempt(now);
  location.replace(`${API}/api/trust?return=${encodeURIComponent(location.href)}`);
  // Navigation is under way; keep the caller waiting instead of rendering the sign-in screen.
  await new Promise(() => {});
}

/** Error raised for a failed API call; message is ready to show to the user. */
export class ApiError extends Error {
  constructor(status, message, problem) {
    super(message);
    this.status = status;
    this.problem = problem;
  }
}

/**
 * Calls the API. Objects are sent as JSON, strings as text (contentType defaults to
 * text/plain). Returns parsed JSON, text for non JSON answers, or null for 204.
 * Credentials are always included so the browser sends the password session cookie or
 * performs Windows Negotiate sign in.
 */
export async function api(method, path, { body, contentType, text = false } = {}) {
  // The custom header proves the call comes from a page the API's CORS policy allows; the
  // server requires it for writes made with a password session cookie (CSRF guard).
  const headers = { 'X-SDS-Request': '1' };
  let payload;
  if (body !== undefined && body !== null) {
    if (typeof body === 'string' || body instanceof Blob) {
      payload = body;
      headers['Content-Type'] = contentType || 'text/plain';
    } else {
      payload = JSON.stringify(body);
      headers['Content-Type'] = 'application/json';
    }
  }

  let response;
  try {
    response = await fetch(API + path, { method, headers, body: payload, credentials: 'include' });
  } catch (e) {
    // fetch only throws for network or CORS failures; the browser hides which one.
    throw new ApiError(0, t('Cannot reach {0} ({1}). Check that the SDS server is running and that Sds:CorsOrigins lists {2}.', API, e.message, location.origin));
  }

  if (!response.ok) {
    throw await toApiError(response);
  }

  if (response.status === 204) {
    return null;
  }

  const type = response.headers.get('Content-Type') || '';
  return text || !type.includes('json') ? response.text() : response.json();
}

/** Like api(), but returns null instead of failing when the resource does not exist (404). */
export async function apiOptional(method, path, options) {
  try {
    return await api(method, path, options);
  } catch (e) {
    if (e instanceof ApiError && e.status === 404) {
      return null;
    }
    throw e;
  }
}

/** Builds an ApiError from an error response (ProblemDetails when available). */
async function toApiError(response) {
  let problem = null;
  try {
    problem = await response.json();
  } catch {
    // Not JSON: keep the status line only.
  }

  if (response.status === 401) {
    // Lets the console return to the sign-in screen when a session ends.
    window.dispatchEvent(new CustomEvent('sds:unauthorized'));
    return new ApiError(401, problem?.detail || t('Not signed in (401). Sign in again.'), problem);
  }
  if (response.status === 403) {
    return new ApiError(403, problem?.detail || t('Your account is not allowed to do this.'), problem);
  }

  let message = `${response.status} ${response.statusText}`;
  if (problem) {
    message = [problem.title, problem.detail].filter(Boolean).join(': ') || message;
    if (problem.errors) {
      // Model validation errors: { field: [messages] }.
      const lines = Object.entries(problem.errors).map(([k, v]) => `${k}: ${[].concat(v).join(' ')}`);
      message += '\n' + lines.join('\n');
    }
  }
  return new ApiError(response.status, message, problem);
}

/** Encodes one path segment. */
export const seg = (value) => encodeURIComponent(String(value));

/** Builds a query string from an object, skipping empty values. */
export function query(params) {
  const q = new URLSearchParams();
  for (const [k, v] of Object.entries(params)) {
    if (v !== null && v !== undefined && v !== '') {
      q.set(k, String(v));
    }
  }
  const s = q.toString();
  return s ? '?' + s : '';
}

/**
 * Uploads a file to POST /api/uploads as the raw body and returns { uploadId, fileName, size }.
 * XMLHttpRequest is used instead of fetch because it reports upload progress.
 * onProgress(percent, text) receives the percentage and a ready to show line such as
 * "Uploading 1.2 GB of 4.5 GB (27%), 38.0 MB/s, about 2 min left".
 */
export function upload(file, onProgress) {
  const started = Date.now();
  return new Promise((resolve, reject) => {
    const xhr = new XMLHttpRequest();
    xhr.open('POST', `${API}/api/uploads${query({ fileName: file.name })}`);
    xhr.withCredentials = true;
    xhr.setRequestHeader('Content-Type', 'application/octet-stream');
    xhr.setRequestHeader('X-SDS-Request', '1');
    xhr.upload.onprogress = (e) => {
      if (e.lengthComputable && onProgress) {
        const percent = Math.round((e.loaded / e.total) * 100);
        const seconds = (Date.now() - started) / 1000;
        const rate = seconds > 0 ? e.loaded / seconds : 0;
        let text = t('Uploading {0} of {1} ({2}%)', fmtBytes(e.loaded), fmtBytes(e.total), percent);
        if (seconds >= 2 && rate > 0) {
          text += `, ${fmtBytes(rate)}/s`;
          if (e.loaded < e.total) {
            text += `, ${t('about {0} left', fmtDuration((e.total - e.loaded) / rate))}`;
          }
        }
        if (e.loaded >= e.total) {
          text = t('Uploaded {0}, waiting for the server...', fmtBytes(e.total));
        }
        onProgress(percent, text);
      }
    };
    xhr.onload = () => {
      if (xhr.status >= 200 && xhr.status < 300) {
        resolve(JSON.parse(xhr.responseText));
      } else {
        reject(new ApiError(xhr.status, t('Upload failed: {0}', `${xhr.status} ${xhr.statusText} ${xhr.responseText}`)));
      }
    };
    xhr.onerror = () => reject(new ApiError(0, t('Upload failed: {0}', t('network or CORS error.'))));
    xhr.send(file);
  });
}

// ---------------------------------------------------------------------------------------
// Section 2: background jobs
// ---------------------------------------------------------------------------------------

/** Download address of the file produced by a staged export job. */
export const jobFileUrl = (jobId) => `${API}/api/jobs/${seg(jobId)}/file`;

/** Parses the JSON result of a job, or returns null. */
export function jobResult(job) {
  try {
    return job.resultJson ? JSON.parse(job.resultJson) : null;
  } catch {
    return null;
  }
}

const trackedJobs = new Set();

/**
 * Estimates the seconds left for a running job from the rate since it started, measured at
 * the time its progress was last saved. Null until there is enough data to be meaningful.
 */
export function jobEta(job) {
  const p = job.progress ?? 0;
  if (job.status !== 'Running' || !job.startedUtc || p < 2 || p >= 100) return null;
  const start = Date.parse(job.startedUtc);
  const at = Date.parse(job.progressUtc || '') || Date.now();
  const elapsed = (at - start) / 1000;
  if (!(elapsed >= 10)) return null;
  const left = (elapsed * (100 - p)) / p - (Date.now() - at) / 1000;
  return Math.max(left, 0);
}

/** One line describing a job's progress: "42%, 3 min elapsed, about 4 min left". */
export function jobProgressText(job) {
  if (job.status === 'Queued') return t('Waiting for a free worker');
  if (job.status !== 'Running') {
    const end = Date.parse(job.completedUtc || '');
    const start = Date.parse(job.startedUtc || '');
    return end && start ? `${tv('JobStatus', job.status)} (${fmtDuration((end - start) / 1000)})` : tv('JobStatus', job.status);
  }
  const parts = [`${job.progress ?? 0}%`];
  if (job.startedUtc) parts.push(t('{0} elapsed', fmtDuration((Date.now() - Date.parse(job.startedUtc)) / 1000)));
  const eta = jobEta(job);
  if (eta !== null) parts.push(eta < 5 ? t('almost done') : t('about {0} left', fmtDuration(eta)));
  return parts.join(', ');
}

/**
 * Shows a job in the tray and polls it until it finishes. onDone(job) runs once, for both
 * success and failure, so views can refresh their tables.
 */
export function trackJob(job, { onDone } = {}) {
  if (!job || !job.id || trackedJobs.has(job.id)) {
    return;
  }
  trackedJobs.add(job.id);

  const bar = h('div', { style: 'width:0%' });
  const state = h('span', {}, tv('JobStatus', job.status));
  const stage = h('div', { class: 'stage' });
  const detail = h('div', { class: 'hint' });
  const card = h('div', { class: 'job-card' },
    h('div', { class: 't' }, h('span', { title: job.description || job.type }, job.description || job.type), state),
    stage,
    h('div', { class: 'progress', role: 'progressbar', 'aria-valuemin': 0, 'aria-valuemax': 100 }, bar),
    detail);
  document.getElementById('jobTray').append(card);

  const poll = async () => {
    let current;
    try {
      current = await api('GET', `/api/jobs/${seg(job.id)}`);
    } catch (e) {
      state.textContent = t('no answer');
      setTimeout(poll, 3000);
      return;
    }

    bar.style.width = `${current.progress ?? 0}%`;
    bar.parentElement.setAttribute('aria-valuenow', current.progress ?? 0);
    state.textContent = current.status === 'Running' ? `${current.progress ?? 0}%` : tv('JobStatus', current.status);
    stage.textContent = current.stage || '';
    detail.textContent = jobProgressText(current);

    if (current.status === 'Succeeded' || current.status === 'Failed') {
      trackedJobs.delete(job.id);
      if (current.status === 'Succeeded') {
        toast(`${current.description || tv('JobType', current.type)}: ${tv('JobStatus', current.status)}`, 'ok');
        setTimeout(() => card.remove(), 4000);
      } else {
        toast(t('{0} failed: {1}', current.description || tv('JobType', current.type), current.error || ''), 'error', 15000);
        detail.textContent = current.stage ? `${t('Stopped at:')} ${current.stage}` : '';
        card.append(h('div', { class: 'hint' }, current.error || ''), h('button', { class: 'small', onclick: () => card.remove() }, t('Close')));
      }
      onDone?.(current);
      return;
    }

    setTimeout(poll, 1000);
  };

  poll();
}

// ---------------------------------------------------------------------------------------
// Section 3: DOM building blocks
// ---------------------------------------------------------------------------------------

/**
 * Creates an element. attrs: class, style, any attribute, and on<event> handlers (functions).
 * Children: strings and numbers become text nodes; arrays are flattened; null is skipped.
 */
export function h(tag, attrs = {}, ...children) {
  const el = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs || {})) {
    if (v === null || v === undefined || v === false) {
      continue;
    }
    if (k.startsWith('on') && typeof v === 'function') {
      el.addEventListener(k.slice(2), v);
    } else if (k === 'value') {
      el.value = v;
    } else if (k === 'checked') {
      el.checked = !!v;
    } else {
      el.setAttribute(k, v === true ? '' : String(v));
    }
  }
  append(el, children);
  return el;
}

function append(el, children) {
  for (const child of children) {
    if (child === null || child === undefined || child === false) {
      continue;
    }
    if (Array.isArray(child)) {
      append(el, child);
    } else if (child instanceof Node) {
      el.append(child);
    } else {
      el.append(document.createTextNode(String(child)));
    }
  }
}

/** Shows a notification. kind: info, ok or error. */
export function toast(message, kind = 'info', timeout = 6000) {
  const el = h('div', { class: `toast ${kind}`, onclick: () => el.remove() }, message);
  document.getElementById('toasts').append(el);
  setTimeout(() => el.remove(), timeout);
}

/** Runs an async action and turns failures into an error toast. Returns the result or undefined. */
export async function attempt(action) {
  try {
    return await action();
  } catch (e) {
    toast(e.message || String(e), 'error', 12000);
    return undefined;
  }
}

/** Formats a byte count. */
export function fmtBytes(n) {
  if (n === null || n === undefined) return '';
  const units = ['B', 'KB', 'MB', 'GB', 'TB'];
  let i = 0;
  let v = Number(n);
  while (v >= 1024 && i < units.length - 1) {
    v /= 1024;
    i++;
  }
  const digits = i === 0 ? 0 : 1;
  return `${v.toLocaleString(language(), { minimumFractionDigits: digits, maximumFractionDigits: digits })} ${tv('Unit', units[i])}`;
}

/** Formats a number of seconds as "45 s", "3 min" or "1 h 20 min". */
export function fmtDuration(seconds) {
  const s = Math.max(0, Math.round(Number(seconds) || 0));
  if (s < 60) return `${s} s`;
  const m = Math.round(s / 60);
  if (m < 60) return `${m} min`;
  return `${Math.floor(m / 60)} h ${m % 60} min`;
}

/** Formats an ISO date in local time. */
export function fmtDate(s) {
  if (!s) return '';
  const d = new Date(s);
  return isNaN(d) ? String(s) : d.toLocaleString(language());
}

/** Small colored label. kind: ok, bad, warn or empty. */
export const badge = (text, kind = '') => h('span', { class: `badge ${kind}` }, text);

/** Pretty JSON block. */
export const jsonBlock = (value) => h('pre', { class: 'out' }, typeof value === 'string' ? value : JSON.stringify(value, null, 2));

/**
 * Renders a table. columns: [{ label, value: row => string | Node }]. actions: row => [buttons].
 */
export function table(columns, rows, { actions, empty = t('None.') } = {}) {
  if (!rows || rows.length === 0) {
    return h('div', { class: 'table-wrap' }, h('div', { class: 'empty' }, empty));
  }

  const head = h('tr', {}, columns.map((c) => h('th', {}, c.label)), actions ? h('th', {}) : null);
  const body = rows.map((row) => h('tr', {},
    columns.map((c) => h('td', { class: c.class, 'data-label': c.label }, c.value(row))),
    actions ? h('td', { class: 'actions' }, actions(row)) : null));

  return h('div', { class: 'table-wrap' }, h('table', {}, h('thead', {}, head), h('tbody', {}, body)));
}

/** Button helper. */
export const button = (label, onclick, cls = 'small') => h('button', { class: cls, type: 'button', onclick }, label);

// ---------------------------------------------------------------------------------------
// Section 4: forms
// ---------------------------------------------------------------------------------------

/**
 * Builds one form field. spec: { name, label, type, value, options, placeholder, hint, wide }.
 * Types: text, number, checkbox, select, textarea, datetime, file.
 * get() returns null for empty text, numbers as Number, checkboxes as boolean.
 */
export function field(spec) {
  const type = spec.type || 'text';
  let input;

  if (type === 'select') {
    input = h('select', {},
      (spec.options || []).map((o) => {
        const opt = typeof o === 'object' ? o : { value: o, label: o === '' ? t('(none)') : o };
        return h('option', { value: opt.value }, opt.label);
      }));
    // Without a preset value keep the browser default (first option); assigning a value
    // that matches no option would leave nothing selected.
    if (spec.value !== undefined && spec.value !== null) {
      input.value = String(spec.value);
    }
  } else if (type === 'textarea') {
    input = h('textarea', { placeholder: spec.placeholder, rows: spec.rows || 6 });
    input.value = spec.value ?? '';
  } else if (type === 'checkbox') {
    input = h('input', { type: 'checkbox', checked: !!spec.value });
  } else if (type === 'file') {
    input = h('input', { type: 'file', accept: spec.accept });
  } else if (type === 'datetime') {
    input = h('input', { type: 'datetime-local' });
    if (spec.value) {
      // datetime-local expects local "YYYY-MM-DDTHH:MM".
      const d = new Date(spec.value);
      input.value = new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().slice(0, 16);
    }
  } else {
    input = h('input', { type: type === 'number' ? 'number' : 'text', placeholder: spec.placeholder });
    input.value = spec.value ?? '';
  }

  const el = type === 'checkbox'
    ? h('label', { class: `check ${spec.wide ? 'wide' : ''}` }, input, spec.label)
    : h('label', { class: `field ${spec.wide ? 'wide' : ''}` }, spec.label, input, spec.hint ? h('span', { class: 'hint' }, spec.hint) : null);

  const get = () => {
    switch (type) {
      case 'checkbox': return input.checked;
      case 'number': return input.value === '' ? null : Number(input.value);
      case 'file': return input.files?.[0] ?? null;
      case 'datetime': return input.value ? new Date(input.value).toISOString() : null;
      case 'textarea': return input.value.trim() === '' ? null : input.value;
      default: return input.value.trim() === '' ? null : input.value.trim();
    }
  };

  return { el, input, get, spec };
}

/** Builds a grid of fields; values() returns { name: value }. */
export function form(specs) {
  const fields = specs.map(field);
  const el = h('div', { class: 'form-grid' }, fields.map((f) => f.el));
  const values = () => Object.fromEntries(fields.map((f) => [f.spec.name, f.get()]));
  const get = (name) => fields.find((f) => f.spec.name === name);
  return { el, fields, values, get };
}

// ---------------------------------------------------------------------------------------
// Section 5: dialog
// ---------------------------------------------------------------------------------------

/**
 * Opens the shared dialog. onOk may be async; returning false keeps the dialog open, and a
 * thrown error is shown as a toast while the dialog stays open so the user can fix input.
 * Resolves with the onOk result, or undefined when cancelled.
 */
export function openDialog({ title, body, okText = t('OK'), cancelText = t('Cancel'), onOk, wide = false }) {
  const dlg = document.getElementById('dialog');
  dlg.replaceChildren();
  dlg.style.width = wide ? 'min(1000px, calc(100vw - 32px))' : '';

  return new Promise((resolve) => {
    const ok = h('button', { class: 'primary', type: 'button' }, okText);
    const cancel = h('button', { type: 'button' }, cancelText);

    const close = (value) => {
      dlg.close();
      resolve(value);
    };

    ok.addEventListener('click', async () => {
      ok.disabled = cancel.disabled = true;
      try {
        const result = onOk ? await onOk() : true;
        if (result !== false) {
          close(result);
        }
      } catch (e) {
        toast(e.message || String(e), 'error', 12000);
      } finally {
        ok.disabled = cancel.disabled = false;
      }
    });
    cancel.addEventListener('click', () => close(undefined));
    // The close event comes later: another dialog may be open in the same element by then.
    dlg.onclose = () => { if (!dlg.open) resolve(undefined); };

    dlg.append(
      h('div', { class: 'dlg-head' }, title),
      h('div', { class: 'dlg-body' }, body),
      h('div', { class: 'dlg-foot' }, cancelText ? cancel : null, okText ? ok : null));
    dlg.showModal();
  });
}

/** Yes/no confirmation. */
export async function confirmDialog(title, message, okText = t('Delete')) {
  return (await openDialog({ title, body: h('p', { class: 'pre' }, message), okText, onOk: () => true })) === true;
}

/** Read only dialog showing a value as JSON or text. */
export function showDialog(title, value) {
  return openDialog({ title, body: value instanceof Node ? value : jsonBlock(value), okText: t('Close'), cancelText: null, wide: true });
}

/** A field shown disabled keeps its value but cannot be edited (Reader role). */
export function lockFields(f) {
  for (const x of f.fields) x.input.disabled = true;
}

// ---------------------------------------------------------------------------------------
// Section 6: lists with a selection
// ---------------------------------------------------------------------------------------

/**
 * A list whose rows can be selected (check boxes, or a click on the row) with one bar of actions
 * for the selection, as in SDS Manager. The selection is kept across show() by key.
 *
 * columns:  [{ label, value: row => string | Node, class }]
 * actions:  [{ label: string or rows => string, run: rows => any, single, write, when: row => bool }]
 *           single needs exactly one row, write is hidden from Readers, and when limits the action to
 *           the rows it applies to.
 * onOpen:   row => any, for a double click.
 * selected: [text for one, text for several with {0}]
 */
export function grid({ key, columns, actions = [], empty, onOpen, selected }) {
  const chosen = new Set();
  let rows = [];
  let shown = null;
  const caption = h('span', { class: 'hint' });
  const usable = actions.filter((a) => !a.write || session.isAdmin);
  const buttons = usable.map((a) => button('', () => a.run(applicable(a)), a.kind || ''));
  const bar = h('div', { class: 'toolbar selection' }, caption, buttons);
  const host = h('div', {});

  const picked = () => rows.filter((r) => chosen.has(key(r)));
  const applicable = (a) => picked().filter((r) => !a.when || a.when(r));

  const update = () => {
    const now = picked();
    caption.textContent = now.length > 1 ? t(selected[1], now.length) : t(selected[0]);
    usable.forEach((a, i) => {
      const fits = applicable(a);
      buttons[i].disabled = fits.length === 0 || (a.single && now.length !== 1);
      buttons[i].textContent = typeof a.label === 'function' ? a.label(fits.length ? fits : now) : t(a.label);
    });
    for (const tr of host.querySelectorAll('tr[data-key]')) {
      const on = chosen.has(tr.dataset.key);
      tr.classList.toggle('chosen', on);
      tr.querySelector('input').checked = on;
    }
    const all = host.querySelector('thead input');
    if (all) {
      all.checked = rows.length > 0 && now.length === rows.length;
      all.indeterminate = now.length > 0 && now.length < rows.length;
    }
  };

  /** Shows the rows. The same data again changes nothing, so refreshing does not disturb the user. */
  const show = (list) => {
    const text = JSON.stringify(list);
    if (text === shown) return;
    shown = text;
    rows = list;
    const keys = new Set(rows.map(key));
    for (const k of [...chosen]) if (!keys.has(k)) chosen.delete(k);
    bar.hidden = usable.length === 0 || rows.length === 0;
    if (rows.length === 0) {
      host.replaceChildren(h('div', { class: 'table-wrap' }, h('div', { class: 'empty' }, empty)));
      return;
    }
    const all = h('input', { type: 'checkbox', 'aria-label': t('Select all'), onchange: () => {
      rows.forEach((r) => (all.checked ? chosen.add(key(r)) : chosen.delete(key(r))));
      update();
    } });
    const toggle = (row, on, alone) => {
      if (alone) chosen.clear();
      if (on) chosen.add(key(row)); else chosen.delete(key(row));
      update();
    };
    host.replaceChildren(h('div', { class: 'table-wrap' }, h('table', {},
      h('thead', {}, h('tr', {}, h('th', { class: 'pick' }, all), columns.map((c) => h('th', {}, t(c.label))))),
      h('tbody', {}, rows.map((row) => {
        const name = key(row);
        const box = h('input', { type: 'checkbox', 'aria-label': name, onchange: () => toggle(row, box.checked, false) });
        return h('tr', {
          'data-key': name,
          onclick: (e) => {
            if (e.target.closest('a, button, input, label')) return;
            const several = e.ctrlKey || e.metaKey || e.shiftKey;
            toggle(row, several ? !chosen.has(name) : true, !several);
          },
          ondblclick: (e) => { if (onOpen && !e.target.closest('a, button, input, label')) onOpen(row); },
        }, h('td', { class: 'pick' }, box), columns.map((c) => h('td', { class: c.class, 'data-label': t(c.label) }, c.value(row))));
      })))));
    update();
  };

  return { el: h('div', {}, bar, host), show, picked };
}

/**
 * Does the same to every row. One that fails does not stop the others: the failures are shown
 * together. done is [text for one, text for several] for the ones that worked.
 */
export async function runBatch(rows, name, work, done, ...args) {
  const failures = [];
  for (const row of rows) {
    try {
      await work(row);
    } catch (e) {
      failures.push(`${name(row)}: ${e.message || e}`);
    }
  }
  const worked = rows.length - failures.length;
  if (worked > 0 && done) toast(tn(worked, done[0], done[1], ...args), 'ok');
  if (failures.length) toast([t('{0} of {1} failed.', failures.length, rows.length), ...failures].join('\n'), 'error', 15000);
  return failures.length === 0;
}

/** Asks about the selected rows: ask is [text for one with its name, text for several with the count]. */
export function confirmRows(title, rows, name, ask, note, okText) {
  const names = rows.map(name);
  const lines = [names.length === 1 ? t(ask[0], names[0]) : t(ask[1], names.length)];
  if (names.length > 1) {
    lines.push(names.slice(0, 10).join('\n') + (names.length > 10 ? `\n${t('and {0} more', names.length - 10)}` : ''));
  }
  if (note) lines.push(note);
  return confirmDialog(title, lines.join('\n\n'), okText);
}

// ---------------------------------------------------------------------------------------
// Section 7: properties, unattend files and dropped files
// ---------------------------------------------------------------------------------------

/** Copies text; without the clipboard API (plain HTTP) through a hidden box. */
async function copyText(text) {
  try {
    await navigator.clipboard.writeText(text);
  } catch {
    const box = h('textarea', { class: 'offscreen' });
    box.value = text;
    (document.querySelector('dialog[open]') || document.body).append(box);
    box.select();
    document.execCommand('copy');
    box.remove();
  }
  toast(t('JSON copied.'), 'ok');
}

const shownValue = (v) => {
  if (v === null || v === undefined) return '';
  if (Array.isArray(v)) return v.map((x) => (typeof x === 'object' ? JSON.stringify(x) : x)).join(', ');
  return typeof v === 'object' ? JSON.stringify(v) : String(v);
};

/** Every property of an object as the API returns it, with a button that copies it as JSON. */
export function allSettings(value, open = false) {
  return h('details', { class: 'wide all-settings', open },
    h('summary', {}, t('All settings')),
    h('table', {}, h('tbody', {}, Object.entries(value).map(([k, v]) => h('tr', {}, h('th', {}, k), h('td', {}, shownValue(v)))))),
    button(t('Copy JSON'), () => copyText(JSON.stringify(value, null, 2))));
}

/** Read only properties of an object. extra goes above the list. */
export const propertiesDialog = (title, value, extra) =>
  openDialog({ title, body: h('div', {}, extra, allSettings(value, true)), okText: t('Close'), cancelText: null, wide: true });

/**
 * Lets the user choose an unattend file, never edit or see its content.
 * result() is undefined when nothing changed, null to remove the file, or the XML.
 */
export function unattendPicker(label, stored, locked = false) {
  let result;
  const state = h('span', { class: 'file-name' });
  const input = h('input', { type: 'file', accept: '.xml', hidden: true });
  const remove = button(t('Remove'), () => { result = stored ? null : undefined; show(''); }, '');
  const show = (name) => {
    state.textContent = name || t('(none)');
    remove.disabled = !name;
  };
  const take = (file) => attempt(async () => {
    const xml = (await file.text()).replace(/^\uFEFF/, '').trim();
    const problem = new DOMParser().parseFromString(xml, 'application/xml').querySelector('parsererror');
    if (problem) throw new Error(t('{0} is not a valid XML file: {1}', file.name, problem.textContent.trim().split('\n')[0]));
    result = xml;
    show(file.name);
  });
  input.addEventListener('change', () => { if (input.files[0]) take(input.files[0]); input.value = ''; });
  const el = h('div', { class: 'wide field' }, label, h('div', { class: 'file-row' }, state, locked ? null : [button(t('Select File...'), () => input.click(), ''), remove], input));
  if (!locked) acceptDrop(el, ['.xml'], take);
  show(stored ? t('(stored on the server)') : '');
  return { el, result: () => result };
}

/** Lets one file with one of the extensions be dropped on an element. */
export function acceptDrop(el, extensions, dropped) {
  el.addEventListener('dragover', (e) => {
    if (![...e.dataTransfer.types].includes('Files')) return;
    e.preventDefault();
    el.classList.add('dropping');
  });
  el.addEventListener('dragleave', (e) => { if (!el.contains(e.relatedTarget)) el.classList.remove('dropping'); });
  el.addEventListener('drop', (e) => {
    el.classList.remove('dropping');
    const file = e.dataTransfer.files[0];
    if (!file) return;
    e.preventDefault();
    e.stopPropagation();
    if (extensions.some((x) => file.name.toLowerCase().endsWith(x))) dropped(file);
    else toast(`${file.name}: ${extensions.join(', ')}`, 'error');
  });
}

/** The result of a job in lines of text, nested values indented. */
export function describeResult(value, level = 0) {
  const pad = '    '.repeat(level);
  const words = (k) => k.replace(/([a-z])([A-Z])/g, '$1 $2').replace(/^./, (c) => c.toUpperCase());
  if (Array.isArray(value)) {
    return value.length ? value.map((v) => (v && typeof v === 'object'
      ? pad + (v.displayName || v.name || v.folderName || v.inf || v.fileName || JSON.stringify(v)) + (v.reason ? `: ${v.reason}` : '')
      : pad + v)).join('\n') : pad + t('none');
  }
  return Object.entries(value).map(([k, v]) => {
    if (v && typeof v === 'object') return `${pad}${words(k)}:\n${describeResult(v, level + 1)}`;
    return `${pad}${words(k)}: ${/bytes/i.test(k) && typeof v === 'number' ? fmtBytes(v) : shownValue(v)}`;
  }).join('\n');
}

/**
 * Filter editor rows (driver group and install image filters): type, include/exclude and
 * comma separated values. read() returns the list to send to the API.
 */
export function filterEditor(filters, types, hint) {
  const host = h('div', {});
  const addRow = (f = { type: types[0], policy: 'Include', values: [] }) => {
    const type = h('select', {}, types.map((x) => h('option', { value: x }, tv('FilterType', x))));
    type.value = f.type;
    const policy = h('select', {}, h('option', { value: 'Include' }, tv('FilterOperator', 'Include')), h('option', { value: 'Exclude' }, tv('FilterOperator', 'Exclude')));
    policy.value = f.policy;
    const values = h('input', { type: 'text', value: (f.values || []).join(', '), placeholder: t('values, comma separated') });
    const row = h('div', { class: 'filter-row' }, type, policy, values, button(t('Remove'), () => row.remove(), ''));
    row.read = () => ({ type: type.value, policy: policy.value, values: values.value.split(',').map((v) => v.trim()).filter(Boolean) });
    host.append(row);
  };
  (filters || []).forEach(addRow);
  return {
    el: h('div', { class: 'wide' }, h('div', { class: 'hint' }, hint), host, button(t('Add Filter'), () => addRow(), '')),
    read: () => [...host.children].map((r) => r.read()),
  };
}

/** One line per filter, for tables. */
export const filterSummary = (filters) =>
  (filters?.length ? filters.map((f) => h('div', {}, `${tv('FilterType', f.type)} ${f.policy === 'Exclude' ? '<>' : '='} ${f.values.join(', ')}`)) : t('none'));
