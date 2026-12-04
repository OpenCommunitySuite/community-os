export type Locale = 'uk' | 'ru';

export const localeKey = 'communityos.ui.locale';
export const defaultLocale: Locale = 'uk';

export function parseLocale(value: unknown): Locale {
  return value === 'ru' ? 'ru' : defaultLocale;
}

export function readLocale(): Locale {
  try {
    return parseLocale(window.localStorage.getItem(localeKey));
  } catch {
    return defaultLocale;
  }
}

export function writeLocale(locale: Locale): void {
  try {
    window.localStorage.setItem(localeKey, locale);
  } catch {
    // The current page still has the selected language in React state.
  }
}

type Messages = Record<string, string | string[]>;
export type Catalog<T extends Messages> = Record<Locale, T>;

export function catalogFor<T extends Messages>(catalog: Catalog<T>, preferred: Locale) {
  // Labels, options and accessible names share the language of their area.
  const lang = preferred === 'ru' && Object.keys(catalog.uk).every(key => {
    const original = catalog.uk[key];
    const translation = catalog.ru[key];
    return typeof original === 'string'
      ? typeof translation === 'string' && translation.trim().length > 0
      : Array.isArray(translation) && translation.length === original.length &&
        original.every((_, index) => typeof translation[index] === 'string' && translation[index].trim().length > 0);
  }) ? 'ru' : defaultLocale;
  return { lang, copy: catalog[lang] };
}
