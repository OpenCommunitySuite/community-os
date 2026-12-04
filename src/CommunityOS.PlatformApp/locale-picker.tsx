import { useLayoutEffect, useState } from 'react';
import { parseLocale, readLocale, writeLocale, type Locale } from './locale';

export function useLocale() {
  const [locale, setLocale] = useState(readLocale);
  function chooseLocale(value: string) {
    const next = parseLocale(value);
    setLocale(next);
    writeLocale(next);
  }
  return { locale, chooseLocale };
}

export function useDocumentLocale(lang: Locale, title: string) {
  useLayoutEffect(() => {
    document.documentElement.lang = lang;
    document.title = title;
  }, [lang, title]);
}

export function LocalePicker({ label, locale, onChange }: {
  label: string;
  locale: Locale;
  onChange: (value: string) => void;
}) {
  return <label>{label}{' '}
    <select value={locale} onChange={event => onChange(event.target.value)}>
      <option value="uk" lang="uk">Українська</option>
      <option value="ru" lang="ru">Русский</option>
    </select>
  </label>;
}
