const assert = require('node:assert/strict');
const test = require('node:test');
const { catalogFor, localeKey, parseLocale, readLocale, writeLocale } = require('../../src/CommunityOS.PlatformApp/locale.ts');
const { platformCopy } = require('../../src/CommunityOS.PlatformApp/platform-copy.ts');
const { registerCopy } = require('../../src/CommunityOS.PlatformApp/register-copy.ts');

test('both catalogs supply every required Russian label and help step', () => {
  for (const catalog of [platformCopy, registerCopy]) {
    assert.deepEqual(Object.keys(catalog.ru).sort(), Object.keys(catalog.uk).sort());
    assert.equal(catalogFor(catalog, 'ru').lang, 'ru');
    assert.equal(catalogFor(catalog, 'uk').copy, catalog.uk);
  }
});

test('missing labels or help steps fall back to a correctly marked Ukrainian area', () => {
  const uk = { title: 'Назва', steps: ['Дія'] };
  assert.deepEqual(catalogFor({ uk, ru: { steps: ['Шаг'] } }, 'ru'), { copy: uk, lang: 'uk' });
  assert.deepEqual(catalogFor({ uk, ru: { title: 'Название', steps: [] } }, 'ru'), { copy: uk, lang: 'uk' });
});

test('only exact locale codes are accepted', () => {
  for (const value of [undefined, null, '', 'RU', 'ru-RU', '"ru"', 'uk', '{}', 1]) {
    assert.equal(parseLocale(value), 'uk');
  }
  assert.equal(parseLocale('ru'), 'ru');
});

test('only the language is stored, and inaccessible storage is safe', t => {
  const entries = new Map();
  const original = globalThis.window;
  t.after(() => { globalThis.window = original; });
  globalThis.window = {
    localStorage: { getItem: key => entries.get(key), setItem: (key, value) => entries.set(key, value) },
  };
  assert.equal(readLocale(), 'uk');
  writeLocale('ru');
  assert.deepEqual([...entries], [[localeKey, 'ru']]);
  assert.equal(readLocale(), 'ru');
  entries.set(localeKey, 'broken');
  assert.equal(readLocale(), 'uk');
  globalThis.window = { get localStorage() { throw new Error('denied'); } };
  assert.equal(readLocale(), 'uk');
  assert.doesNotThrow(() => writeLocale('ru'));
  globalThis.window = { localStorage: { setItem() { throw new Error('quota'); } } };
  assert.doesNotThrow(() => writeLocale('ru'));
});
