import { createMemo, createSignal } from 'solid-js';
import { en, type Messages } from './en.ts';
import { pl } from './pl.ts';

export type Locale = 'en' | 'pl';
export type { Messages };

const STORAGE_KEY = 'game.lang';
const dictionaries: Record<Locale, Messages> = { en, pl };

function normalizeLocale(raw: string | null | undefined): Locale | null {
  if (!raw) return null;
  const lower = raw.trim().toLowerCase();
  if (lower === 'pl' || lower.startsWith('pl-')) return 'pl';
  if (lower === 'en' || lower.startsWith('en-')) return 'en';
  return null;
}

function detectInitialLocale(): Locale {
  if (typeof window !== 'undefined') {
    try {
      const queryLang = new URLSearchParams(window.location.search).get('lang');
      const fromQuery = normalizeLocale(queryLang);
      if (fromQuery) return fromQuery;
    } catch {
      // Ignore invalid URL search params.
    }

    try {
      const fromStorage = normalizeLocale(window.localStorage.getItem(STORAGE_KEY));
      if (fromStorage) return fromStorage;
    } catch {
      // Ignore localStorage access errors.
    }
  }

  if (typeof navigator !== 'undefined') {
    const fromNav = normalizeLocale(navigator.language);
    if (fromNav) return fromNav;
  }

  return 'en';
}

const initialLocale = detectInitialLocale();
if (typeof document !== 'undefined') {
  document.documentElement.lang = initialLocale;
}

const [locale, setLocaleSignal] = createSignal<Locale>(initialLocale);

export function setLocale(next: Locale): void {
  setLocaleSignal(next);
  if (typeof document !== 'undefined') {
    document.documentElement.lang = next;
  }
  if (typeof window !== 'undefined') {
    try {
      window.localStorage.setItem(STORAGE_KEY, next);
    } catch {
      // Ignore localStorage write errors.
    }
  }
}

export { locale };

export const messages = createMemo<Messages>(() => dictionaries[locale()]);

export function formatMessage(
  template: string,
  params: Record<string, string | number>,
): string {
  return template.replace(/\{(\w+)\}/g, (_match, key: string) =>
    key in params ? String(params[key]) : `{${key}}`,
  );
}

declare global {
  interface Window {
    __i18n?: {
      locale: () => Locale;
      setLocale: (next: Locale) => void;
    };
  }
}

if (import.meta.env.DEV && typeof window !== 'undefined') {
  window.__i18n = {
    locale,
    setLocale,
  };
}
