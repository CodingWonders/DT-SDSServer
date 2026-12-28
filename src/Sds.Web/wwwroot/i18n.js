// Languages of the SDS Console. The English text itself is the key: t('Save') looks 'Save' up in
// lang/<code>.json and shows the English text when a file does not have it, so a missing
// translation is never an error. The languages and most texts are those of SDS Manager, the
// desktop client; use the same English wording there and here to share the translations.

/** Languages with a file in lang/, by the name each gives itself. */
export const LANGUAGES = [
  ['de-DE', 'Deutsch'], ['en-US', 'English'], ['es-ES', 'Español'], ['fr-FR', 'Français'], ['hu-HU', 'Magyar'],
  ['it-IT', 'Italiano'], ['pt-PT', 'Português'], ['tr-TR', 'Türkçe'], ['zh-CN', '简体中文'],
];

const LANGUAGE_KEY = 'sds.language';

let code = 'en-US';
let base = {};
let texts = {};

/** Code of the language in use, for dates and numbers. */
export const language = () => code;

/** Reads a preference of this browser; storage can be blocked. */
export function readPreference(key) {
  try { return localStorage.getItem(key) || ''; } catch { return ''; }
}

/** Saves a preference of this browser; empty forgets it. */
export function savePreference(key, value) {
  try {
    if (value) { localStorage.setItem(key, value); } else { localStorage.removeItem(key); }
  } catch {
    // Storage blocked: the choice lasts until the page is closed.
  }
}

/** The language the user chose, '' when the console follows the browser. */
export const chosenLanguage = () => readPreference(LANGUAGE_KEY);

/** The first language of the browser the console has, by exact code and then by language. */
function browserLanguage() {
  for (const wanted of navigator.languages || [navigator.language || '']) {
    const exact = LANGUAGES.find(([c]) => c.toLowerCase() === wanted.toLowerCase());
    if (exact) return exact[0];
    const same = LANGUAGES.find(([c]) => c.slice(0, 2) === wanted.slice(0, 2).toLowerCase());
    if (same) return same[0];
  }
  return 'en-US';
}

async function load(name) {
  try {
    const response = await fetch(`lang/${name}.json`);
    return response.ok ? await response.json() : {};
  } catch {
    return {};
  }
}

/** Loads the chosen language, or the one of the browser. Call it before anything is shown. */
export async function initLanguage() {
  const chosen = chosenLanguage();
  const wanted = LANGUAGES.some(([c]) => c === chosen) ? chosen : browserLanguage();
  const [english, other] = await Promise.all([load('en-US'), wanted === 'en-US' ? {} : load(wanted)]);
  base = english;
  texts = other;
  code = wanted;
  document.documentElement.lang = code;
}

/** Changes the language; '' follows the browser again. The caller draws the page again. */
export async function setLanguage(name) {
  savePreference(LANGUAGE_KEY, name);
  await initLanguage();
}

/** The text in the current language, with {0}, {1}... replaced by the arguments. */
export function t(text, ...args) {
  const found = texts[text] ?? text;
  return args.length ? found.replace(/\{(\d+)\}/g, (all, i) => (i in args ? String(args[i] ?? '') : all)) : found;
}

/** Text that depends on a count. {0} is the count in both. */
export const tn = (n, one, many, ...args) => t(n === 1 ? one : many, n, ...args);

/** Marks an English text that is translated later with t(), so it is found when languages are updated. */
export const mark = (text) => text;

/** Shown text of a value of the API, such as tv('JobStatus', 'Running'). Unknown values are shown as they are. */
export function tv(kind, value) {
  const key = `@${kind}.${value}`;
  return texts[key] ?? base[key] ?? String(value ?? '');
}

/** Options for a select: the API value with its shown text. */
export const valueOptions = (kind, values) => values.map((v) => ({ value: v, label: tv(kind, v) }));
