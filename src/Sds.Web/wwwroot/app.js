// SDS Console entry point: signs the user in, then builds the navigation, routes between
// views with the URL hash and keeps the connection indicator up to date.
//
// Steps:
//   1. Register the views (one module per area of the server).
//   2. Sign in: the console starts on the sign-in screen and only opens for an account in the
//      Admin or Reader role. Two ways: user name and password (POST /api/auth/login, which
//      sets an HttpOnly session cookie; works in any browser), or Windows sign-in (the browser
//      sends Windows credentials, GET /api/auth/me). A password session that is still valid
//      is resumed on reload (GET /api/auth/session). The page never stores a password.
//      Before that, a browser that has not accepted the API's self-signed certificate yet is
//      sent to accept it and comes straight back (ensureApiTrusted in lib.js).
//   3. Build the sidebar from the registry, grouped by area.
//   4. Render the view named by location.hash, cleaning up the previous one (timers).
//   5. Show who is signed in and which server we talk to; sign out returns to step 2.
//   6. Lock the console after a while without input, until the same account signs in again.

import { API, ApiError, api, apiOptional, ensureApiTrusted, h, session, openDialog, toast } from './lib.js';
import { LANGUAGES, t, tv, chosenLanguage, initLanguage, setLanguage, readPreference, savePreference } from './i18n.js';
import { overviewView, settingsView, multicastView, jobsView, clientLogsView } from './views-server.js';
import { imageGroupsView, imagesView } from './views-images.js';
import { driversView, driverGroupsView } from './views-drivers.js';
import { computersView, pendingView } from './views-computers.js';
import { wdsView, migration } from './views-wds.js';

// Step 1: view registry, in menu order.
const views = [
  overviewView, settingsView, jobsView, multicastView, wdsView,
  imageGroupsView, imagesView,
  driversView, driverGroupsView,
  computersView, pendingView, clientLogsView,
];

const signin = document.getElementById('signin');
const layout = document.getElementById('layout');
const sidebar = document.getElementById('sidebar');
const content = document.getElementById('content');
const status = document.getElementById('apiStatus');
const account = document.getElementById('account');
const navToggle = document.getElementById('navToggle');

/** Account returned by /api/auth/me while signed in, null otherwise. */
let currentUser = null;
let cleanup = null;
/** The WDS migration is only offered to administrators while WDS runs next to the server. */
let offerWds = false;

// ---------------------------------------------------------------------------------------
// Step 2: sign in
// ---------------------------------------------------------------------------------------

/** Shows the sign-in screen, optionally with the outcome of the previous attempt. */
function showSignIn(message, kind = 'error') {
  currentUser = session.user = null;
  unlockScreen();
  layout.hidden = true;
  account.hidden = true;
  navToggle.hidden = true;
  status.className = 'api-status';
  status.textContent = API;
  status.title = '';
  document.title = `${t('Sign in')} | SDS Console`;

  // Password sign-in: works in any browser. The server checks the Windows account and issues
  // an HttpOnly session cookie; the password is not kept by the page.
  const userName = h('input', { type: 'text', name: 'username', autocomplete: 'username', placeholder: 'DOMAIN\\user', required: true });
  const password = h('input', { type: 'password', name: 'password', autocomplete: 'current-password', required: true });
  const submit = h('button', { class: 'primary', type: 'submit' }, t('Sign in'));
  const passwordForm = h('form', { class: 'signin-form', onsubmit: (e) => { e.preventDefault(); signInWithPassword(userName, password, submit); } },
    h('label', { class: 'field' }, t('User name:'), userName),
    h('label', { class: 'field' }, t('Password:'), password),
    submit);

  // Windows sign-in: the browser sends the Windows credentials it already has (Edge, Chrome,
  // or Firefox once the server is in its trusted lists).
  const windows = h('button', { type: 'button', class: 'signin-windows', onclick: () => signInWithWindows(windows) }, t('Sign in with my Windows account'));

  signin.replaceChildren(h('div', { class: 'signin-card' },
    h('h1', {}, t('Sign in')),
    h('p', { class: 'lead' }, t('Use a Windows account that is a member of Administrators, SDS Administrators or SDS Operators on the SDS server.')),
    message ? h('div', { class: `signin-msg ${kind}`, role: 'alert' }, message) : null,
    passwordForm,
    h('div', { class: 'signin-or' }, t('or')),
    windows,
    h('p', { class: 'hint' }, t('Server: {0}', API), h('br', {}), t('Enter a user name (DOMAIN\\user, user@domain or a local account of the server).')),
    h('label', { class: 'field' }, t('Language'), languageSelect(() => showSignIn(message, kind)))));
  signin.hidden = false;
  userName.focus();
}

/** Checks a user name and password with the server and opens the console if authorized. */
async function signInWithPassword(userName, password, submit) {
  submit.disabled = true;
  submit.textContent = t('Signing in...');
  try {
    const me = await api('POST', '/api/auth/login', { body: { userName: userName.value.trim(), password: password.value } });
    password.value = '';
    openConsole(me);
  } catch (e) {
    const name = userName.value;
    showSignIn(e.message || String(e));
    // Keep the user name so only the password has to be typed again.
    const again = signin.querySelector('input[name="username"]');
    again.value = name;
    signin.querySelector('input[name="password"]').focus();
  }
}

/** Asks the server who the browser is signed in to Windows as and opens the console if authorized. */
async function signInWithWindows(button) {
  button.disabled = true;
  button.textContent = t('Signing in...');

  let me;
  try {
    me = await api('GET', '/api/auth/me');
  } catch (e) {
    if (e instanceof ApiError && e.status === 401) {
      showSignIn(t('The server did not accept your Windows account. Try signing in with a user name and password.'));
    } else {
      showSignIn(e.message || String(e));
    }
    return;
  }

  if (!me || !me.isReader) {
    showSignIn(t('{0} is not authorized to manage SDS. It must be a member of Administrators, SDS Administrators or SDS Operators on the server.', me?.name || '?'));
    return;
  }

  openConsole(me);
}

/** Leaves the console and returns to the sign-in screen. */
async function signOut() {
  const method = currentUser?.method;
  leaveConsole();
  if (method === 'Password') {
    try {
      await api('POST', '/api/auth/logout');
    } catch {
      // The session cookie expires on its own; the sign-in screen is shown either way.
    }
    showSignIn(t('Signed out.'), 'info');
  } else {
    // Windows credentials belong to the browser session; the page cannot discard them.
    showSignIn(t('Signed out. Close the browser to end the Windows session as well.'), 'info');
  }
}

/** Stops the current view and clears the console. */
function leaveConsole() {
  if (typeof cleanup === 'function') {
    cleanup();
  }
  cleanup = null;
  currentUser = session.user = null;
  content.replaceChildren();
}

// A 401 while signed in means the session ended (expired, or the server restarted with new keys).
window.addEventListener('sds:unauthorized', () => {
  if (currentUser && !locked) {
    leaveConsole();
    showSignIn(t('Your session has ended. Sign in again.'), 'info');
  }
});

/**
 * Resumes a password session that is still valid (for example after a page reload). First,
 * when the API uses a certificate this browser has not accepted yet, the browser is sent to
 * accept it and comes back here (ensureApiTrusted).
 */
async function resumeSession() {
  await ensureApiTrusted();
  try {
    const session = await api('GET', '/api/auth/session');
    if (session?.signedIn && session.isReader) {
      openConsole(session);
      return;
    }
  } catch {
    // Server unreachable: the sign-in screen reports it on the first attempt.
  }
  showSignIn();
}

// ---------------------------------------------------------------------------------------
// Step 3: sidebar, with a heading whenever the group changes (built again when the language changes)
// ---------------------------------------------------------------------------------------
function buildSidebar() {
  sidebar.replaceChildren();
  let lastGroup = null;
  for (const view of views.filter((v) => v !== wdsView || offerWds)) {
    if (view.group !== lastGroup) {
      sidebar.append(h('div', { class: 'nav-group' }, t(view.group)));
      lastGroup = view.group;
    }
    sidebar.append(h('a', { href: `#${view.id}`, 'data-view': view.id }, t(view.title)));
  }
}

navToggle.addEventListener('click', () => sidebar.classList.toggle('open'));

// ---------------------------------------------------------------------------------------
// Step 4: routing (only while signed in)
// ---------------------------------------------------------------------------------------
async function route() {
  if (!currentUser) {
    return;
  }

  // #view, #view/argument (an image group) or #view?action (add).
  const [, id, argument, action] = /^#?([^/?]*)(?:\/([^?]*))?(?:\?(.*))?$/.exec(location.hash) || [];
  const view = views.find((v) => v.id === id && (v !== wdsView || offerWds)) ?? views[0];

  if (typeof cleanup === 'function') {
    cleanup();
  }
  cleanup = null;

  for (const a of sidebar.querySelectorAll('a')) {
    a.classList.toggle('active', a.dataset.view === view.id);
  }
  sidebar.classList.remove('open');
  document.title = `${t(view.title)} | SDS Console`;

  // A fresh container per render, so a slow view that finishes after the user navigated away
  // writes into a detached node instead of the page.
  const container = h('div', {});
  content.replaceChildren(container);
  try {
    const stop = await view.render(container, { argument: argument ? decodeURIComponent(argument) : undefined, action });
    // The user may have left while the view was loading.
    if (container.isConnected) cleanup = stop; else if (typeof stop === 'function') stop();
  } catch (e) {
    container.append(h('div', { class: 'toast error' }, e.message || String(e)));
  }
}

window.addEventListener('hashchange', (e) => {
  if (migration.running) {
    // The migration runs in this page: leaving it would stop it halfway.
    history.replaceState(null, '', new URL(e.oldURL).hash || '#wds');
    toast(t('The migration is running. Stop it before you leave this page.'), 'error');
    return;
  }
  route();
});
window.addEventListener('beforeunload', (e) => { if (migration.running) e.preventDefault(); });

// ---------------------------------------------------------------------------------------
// Step 5: signed in console and connection indicator
// ---------------------------------------------------------------------------------------
function openConsole(me) {
  currentUser = session.user = me;
  offerWds = false;
  signin.hidden = true;
  signin.replaceChildren();
  layout.hidden = false;
  navToggle.hidden = false;
  touch();
  drawConsole();
  checkConnection();
  checkWds();
}

/** Draws what depends on the account and the language, then the current view. */
function drawConsole() {
  buildSidebar();
  account.hidden = false;
  const colors = h('select', { onchange: () => { savePreference(COLOR_KEY, colors.value); applyColorMode(); } },
    h('option', { value: '' }, t('Use system setting')), h('option', { value: 'light' }, t('Light')), h('option', { value: 'dark' }, t('Dark')));
  colors.value = readPreference(COLOR_KEY);
  account.replaceChildren(h('details', { class: 'menu' },
    h('summary', {}, currentUser.name),
    h('div', { class: 'menu-body' },
      h('div', {}, h('strong', {}, currentUser.name), h('div', { class: 'hint' }, tv('Role', currentUser.role))),
      h('label', { class: 'field' }, t('Language'), languageSelect(drawConsole)),
      h('label', { class: 'field' }, t('Color mode'), colors),
      h('a', { href: `${API}/openapi/v1.json`, target: '_blank', rel: 'noopener' }, t('OpenAPI document')),
      h('button', { type: 'button', onclick: about }, t('About')),
      h('button', { type: 'button', onclick: signOut }, t('Sign out')))));
  route();
}

/** Closes the account menu when something else is clicked. */
document.addEventListener('click', (e) => {
  const menu = account.querySelector('details[open]');
  if (menu && !menu.contains(e.target)) menu.open = false;
});

/** Language list; the first entry follows the browser. draw() shows the page again. */
function languageSelect(draw) {
  const select = h('select', { onchange: async () => { await setLanguage(select.value); draw(); } },
    h('option', { value: '' }, t('Use system setting')), LANGUAGES.map(([code, name]) => h('option', { value: code }, name)));
  select.value = chosenLanguage();
  return select;
}

const COLOR_KEY = 'sds.colorMode';

/** Light, dark, or the one of the system (see the tokens in app.css). */
function applyColorMode() {
  const mode = readPreference(COLOR_KEY);
  if (mode) document.documentElement.dataset.theme = mode; else delete document.documentElement.dataset.theme;
}

async function about() {
  const info = await api('GET', '/api/server').catch(() => null);
  const link = (href, text) => h('li', {}, h('a', { href, target: '_blank', rel: 'noopener' }, text));
  openDialog({
    title: t('About this program'), okText: t('Close'), cancelText: null,
    body: h('div', {}, h('h2', { class: 'first' }, 'DISMTools System Deployment Services'), h('p', {}, t('Version {0}', info?.version ?? '?')),
      h('ul', {}, link('https://github.com/CodingWonders/DISMTools', t('Source code on GitHub')), link('https://codingwonders.github.io', t('CodingWonders website')))),
  });
}

async function checkWds() {
  if (!session.isAdmin) return;
  const status = await apiOptional('GET', '/api/server/wds').catch(() => null);
  if (!status?.running || !currentUser) return;
  offerWds = true;
  buildSidebar();
  for (const a of sidebar.querySelectorAll('a')) a.classList.toggle('active', location.hash.slice(1).split(/[/?]/)[0] === a.dataset.view);
  if (location.hash === '#wds') route();
}

async function checkConnection() {
  try {
    const info = await api('GET', '/api/server');
    status.className = 'api-status ok';
    status.textContent = `${info.server} (${API})`;
    status.title = '';
  } catch (e) {
    status.className = 'api-status bad';
    status.textContent = `${API}: ${e.status === 401 || e.status === 403 ? e.message.split('.')[0] : t('no answer')}`;
    status.title = e.message;
  }
}

// ---------------------------------------------------------------------------------------
// Step 6: idle lock
// ---------------------------------------------------------------------------------------

/** Minutes without input before the console locks, as in SDS Manager. The preference changes it; 0 turns it off. */
const LOCK_KEY = 'sds.idleLockMinutes';
const lockPanel = document.getElementById('lock');
let lastInput = Date.now();
let locked = null;

const touch = () => { lastInput = Date.now(); };
for (const name of ['pointermove', 'pointerdown', 'keydown', 'wheel']) window.addEventListener(name, touch, { passive: true });

setInterval(() => {
  const chosen = readPreference(LOCK_KEY);
  const minutes = chosen === '' ? 10 : Number(chosen);
  if (!currentUser || locked || !(minutes > 0) || Date.now() - lastInput < minutes * 60_000) return;
  // An open dialog (an upload, a form) or a migration is not sitting idle.
  if (migration.running || document.querySelector('dialog[open]')) touch(); else lock();
}, 5000);

/**
 * Hides the console until the same account signs in again. A password session is really ended on
 * the server, so the page cannot be used behind the lock screen.
 */
function lock() {
  locked = currentUser;
  if (typeof cleanup === 'function') cleanup();
  cleanup = null;
  content.replaceChildren();
  const byPassword = locked.method === 'Password';
  if (byPassword) api('POST', '/api/auth/logout').catch(() => {});

  const password = h('input', { type: 'password', name: 'password', autocomplete: 'current-password' });
  const message = h('div', { class: 'signin-msg', role: 'alert', hidden: true });
  const submit = h('button', { class: 'primary', type: 'submit' }, t('Unlock'));
  const unlock = async () => {
    message.hidden = true;
    submit.disabled = true;
    submit.textContent = t('Unlocking...');
    try {
      const me = byPassword
        ? await api('POST', '/api/auth/login', { body: { userName: locked.name, password: password.value } })
        : await api('GET', '/api/auth/me');
      if (me?.name?.toLowerCase() !== locked.name.toLowerCase()) throw new Error(t('{0} cannot unlock this connection: it is signed in as {1}. To use another account, sign out.', me?.name ?? '?', locked.name));
      unlockScreen();
      openConsole(me);
    } catch (e) {
      message.textContent = e instanceof ApiError && e.status === 401 && byPassword ? t('Wrong password, or the account cannot sign in (disabled, locked out or expired).') : e.message;
      message.hidden = false;
      password.value = '';
      submit.disabled = false;
      submit.textContent = t('Unlock');
      if (byPassword) password.focus();
    }
  };
  lockPanel.replaceChildren(h('form', { class: 'signin-card signin-form', onsubmit: (e) => { e.preventDefault(); unlock(); } },
    h('h1', {}, t('This connection is locked')),
    h('p', { class: 'lead' }, t('Your current session has been locked due to inactivity. To continue using the SDS server, please provide your credentials again.')),
    h('strong', {}, locked.name), message,
    byPassword ? h('label', { class: 'field' }, t('Password:'), password) : null,
    submit, h('button', { type: 'button', onclick: signOut }, t('Sign out'))));
  layout.hidden = true;
  account.hidden = true;
  navToggle.hidden = true;
  lockPanel.hidden = false;
  if (byPassword) password.focus(); else submit.focus();
}

function unlockScreen() {
  locked = null;
  lockPanel.hidden = true;
  lockPanel.replaceChildren();
}

applyColorMode();
await initLanguage();
navToggle.setAttribute('aria-label', t('Show menu'));
resumeSession();
