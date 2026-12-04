const assert = require('node:assert/strict');
const { randomUUID } = require('node:crypto');
const { chromium } = require('playwright');

const { ISSUE53_ORIGIN: origin, ISSUE53_EDGE: edge, ISSUE53_ADMIN_ID: adminId,
  ISSUE53_COMMUNITY: community, ISSUE53_OTHER: other, ISSUE53_CREATOR_PASSWORD: creatorPassword,
  ISSUE53_ADMIN_PASSWORD: adminPassword } = process.env;
const key = 'communityos.ui.locale';
let step = 'browser startup';

async function language(page, lang, title) {
  await page.waitForFunction(({ lang, title }) =>
    document.documentElement.lang === lang && document.title === title, { lang, title });
}

async function change(page, lang) {
  const picker = page.locator('select').first();
  await picker.selectOption(lang);
  await page.waitForFunction(lang => document.documentElement.lang === lang, lang);
}

async function narrow(page, description) {
  const { viewport, scroll } = await page.evaluate(() => ({
    viewport: innerWidth, scroll: document.documentElement.scrollWidth,
  }));
  assert.equal(viewport, 360, description + ' viewport');
  assert.ok(scroll <= viewport, description + ' scroll width: ' + scroll);
  return viewport + '/' + scroll;
}

async function tabToLocale(page, next, name, lang) {
  await next.focus();
  await page.keyboard.press('Shift+Tab');
  const picker = page.getByRole('combobox', { name, exact: true });
  assert.equal(await picker.inputValue(), lang);
  assert.ok(await picker.evaluate(el => el === document.activeElement), name + ' keyboard focus');
  return picker.elementHandle();
}

async function retainedLocale(page, handle, name, lang, title, description, requests, before) {
  await language(page, lang, title);
  const picker = page.getByRole('combobox', { name, exact: true });
  assert.equal(await picker.inputValue(), lang);
  assert.ok(await picker.evaluate((el, old) => el === old && el === document.activeElement, handle),
    description + ' same focused element');
  await handle.dispose();
  const size = await narrow(page, description);
  // Observe beyond the locale render after settling the page before the switch.
  await page.waitForTimeout(500);
  assert.equal(requests.length - before, 0, description + ' additional requests');
  return size;
}

async function submit(page, selector, path, status) {
  const response = page.waitForResponse(res => new URL(res.url()).pathname === path &&
    res.request().method() === 'POST');
  await page.locator(selector).click();
  const result = await response;
  assert.equal(result.status(), status, path);
  return result;
}

async function login(page, account, password, status = 200) {
  await page.locator('#account-login').fill('stand-' + account);
  await page.locator('#login input[type=password]').fill(password);
  await submit(page, '#login button', '/platform/login', status);
  assert.ok(await page.locator('#login input[type=password]').inputValue() === '', 'login secret cleared');
}

async function checkStorage(browser) {
  const context = await browser.newContext({ ignoreHTTPSErrors: true });
  const page = await context.newPage();
  try {
    await page.goto(origin + '/platform/');
    await page.evaluate(key => localStorage.setItem(key, '{"locale":"ru"}'), key);
    await page.reload();
    await language(page, 'uk', 'Створення спільноти');
  } finally {
    await context.close();
  }
  const blocked = await browser.newContext({ ignoreHTTPSErrors: true });
  try {
    await blocked.addInitScript(() => {
      Object.defineProperty(window, 'localStorage', { get() { throw new DOMException('Denied', 'SecurityError'); } });
    });
    const page = await blocked.newPage();
    for (const [path, title] of [['/platform/', 'Створення спільноти'], ['/community/', 'Реєстр громади']]) {
      await page.goto(origin + path);
      await language(page, 'uk', title);
      if (path === '/community/') {
        await page.getByRole('status').getByText('Увійдіть, щоб відкрити реєстр.').waitFor();
      }
      await change(page, 'ru');
      if (path === '/community/') {
        await page.getByRole('status').getByText('Войдите, чтобы открыть реестр.').waitFor();
      }
      await page.reload();
      await language(page, 'uk', title);
    }
  } finally {
    await blocked.close();
  }
}

async function checkRecovery(page) {
  const output = page.locator('#result');
  const requestForm = page.locator('#recovery-request');
  await requestForm.locator('input').fill('stand-creator');
  let forward;
  const release = new Promise(resolve => { forward = resolve; });
  let intercepted;
  const pending = new Promise(resolve => { intercepted = resolve; });
  await page.route('**/platform/recovery-request', async route => {
    intercepted();
    await release;
    await route.continue();
  }, { times: 1 });
  const request = submit(page, '#recovery-request button', '/platform/recovery-request', 202);
  await pending;
  await change(page, 'uk');
  forward();
  assert.ok(await (await request).text() === '', 'neutral response body for known account');
  await output.getByText('Якщо доступний підтверджений канал, код буде надіслано.').waitFor();
  await change(page, 'ru');
  const neutral = 'Если доступен подтверждённый канал, код будет отправлен.';
  await output.getByText(neutral).waitFor();
  await requestForm.locator('input').fill('stand-unknown');
  const unknown = await submit(page, '#recovery-request button', '/platform/recovery-request', 202);
  assert.ok(await unknown.text() === '', 'neutral response body for unknown account');
  await output.getByText(neutral).waitFor();

  const form = page.locator('#recover');
  await form.locator('[name=login]').fill('stand-creator');
  const incorrectCode = '0'.repeat(64);
  await form.locator('[name=code]').fill(incorrectCode);
  await form.locator('[name=newPassword]').fill('short');
  await form.locator('button').click();
  await output.getByText('Новый пароль должен содержать не менее 15 символов.').waitFor();
  assert.equal(await page.evaluate(() => document.activeElement.name), 'newPassword');
  await change(page, 'uk');
  await output.getByText('Новий пароль має містити щонайменше 15 символів.').waitFor();
  assert.ok(await form.locator('[name=code]').inputValue() === incorrectCode, 'code retained during language switch');
  assert.ok(await form.locator('[name=newPassword]').inputValue() === 'short', 'password draft retained');
  await form.locator('[name=newPassword]').fill(randomUUID());
  await submit(page, '#recover button', '/platform/recover', 400);
  await output.getByText('Не вдалося змінити пароль. Перевірте код і новий пароль.').waitFor();
  assert.ok(await form.locator('[name=code]').inputValue() === '', 'code cleared after request');
  assert.ok(await form.locator('[name=newPassword]').inputValue() === '', 'new password cleared after request');
  await change(page, 'ru');
}

async function post(api, path, data) {
  const csrf = await api.get(origin + '/platform/csrf');
  assert.equal(csrf.status(), 200, 'CSRF token');
  const { token } = await csrf.json();
  return api.post(origin + path, { data, headers: { 'X-Platform-CSRF': token } });
}

async function main(browser) {
  const context = await browser.newContext({ ignoreHTTPSErrors: true, viewport: { width: 360, height: 800 } });
  const page = await context.newPage();
  if (process.argv.includes('--revoked')) {
    step = 'register revocation';
    await page.goto(origin + '/platform/');
    await login(page, 'administrator', adminPassword);
    assert.equal((await context.request.get(origin + '/community/register/' + community)).status(), 403);
    await page.goto(origin + '/community/');
    await page.getByRole('status').getByText('У вас немає доступу до реєстрів громад.').waitFor();
    return;
  }

  step = 'locale, keyboard and platform form state';
  await page.goto(origin + '/platform/');
  await language(page, 'uk', 'Створення спільноти');
  assert.equal(await page.evaluate(() => localStorage.getItem('communityos.ui.locale')), null);
  const picker = page.getByRole('combobox', { name: 'Мова', exact: true });
  await page.keyboard.press('Tab');
  assert.equal(await picker.evaluate(el => el === document.activeElement), true, 'initial keyboard focus');
  await page.locator('#displayName').fill('Synthetic L1 creation');
  const requestId = await page.locator('#requestId').inputValue();
  const platformUkSize = await narrow(page, 'Platform uk');
  await page.waitForLoadState('networkidle');
  const nextPlatformControl = page.locator('#account-login');
  const requests = [];
  const collect = request => requests.push(request.method());
  page.on('request', collect);
  const beforePlatformRu = requests.length;
  const platformUkPicker = await tabToLocale(page, nextPlatformControl, 'Мова', 'uk');
  await picker.focus();
  await picker.press('ArrowDown');
  await language(page, 'ru', 'Создание сообщества');
  assert.equal(await page.getByRole('combobox', { name: 'Язык', exact: true })
    .evaluate(el => el === document.activeElement), true, 'keyboard focus retained');
  assert.equal(await page.locator('#requestId').inputValue(), requestId);
  assert.equal(await page.locator('#displayName').inputValue(), 'Synthetic L1 creation');
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true, 'narrow Platform');
  const platformRuSize = await retainedLocale(page, platformUkPicker, 'Язык', 'ru', 'Создание сообщества',
    'Platform uk -> ru', requests, beforePlatformRu);
  console.log('PASS: Platform uk -> ru; widths uk=' + platformUkSize + ', ru=' + platformRuSize +
    '; same focus, draft, requestId; extra requests=0');
  const beforePlatformUk = requests.length;
  const platformRuPicker = await tabToLocale(page, nextPlatformControl, 'Язык', 'ru');
  await page.keyboard.press('ArrowUp');
  const platformBackSize = await retainedLocale(page, platformRuPicker, 'Мова', 'uk', 'Створення спільноти',
    'Platform ru -> uk', requests, beforePlatformUk);
  assert.equal(await page.locator('#requestId').inputValue(), requestId);
  assert.equal(await page.locator('#displayName').inputValue(), 'Synthetic L1 creation');
  console.log('PASS: Platform ru -> uk; widths ru=' + platformRuSize + ', uk=' + platformBackSize +
    '; same focus, draft, requestId; extra requests=0');
  assert.deepEqual(requests, [], 'changing language sends no requests');
  page.off('request', collect);
  await change(page, 'ru');
  assert.deepEqual(await page.evaluate(() => Object.entries(localStorage)), [[key, 'ru']]);
  await page.reload();
  await language(page, 'ru', 'Создание сообщества');

  step = 'real recovery and login responses';
  await checkRecovery(page);
  await login(page, 'administrator', randomUUID(), 401);
  await page.locator('#result').getByText(/Не удалось войти/).waitFor();
  await login(page, 'administrator', adminPassword);
  await page.locator('#result').getByText(/Вы вошли/).waitFor();

  step = 'register localization, state and isolation';
  await page.goto(origin + '/community/');
  await language(page, 'ru', 'Реестр сообщества');
  const selector = page.getByRole('combobox', { name: 'Сообщество', exact: true });
  await selector.selectOption(community);
  const owner = page.getByRole('cell', { name: '<b>Synthetic L1</b>', exact: true });
  await owner.waitFor();
  assert.equal(await owner.locator('b').count(), 0, 'user data rendered as text');
  await page.getByText('Справка о регистрации', { exact: true }).click();
  await page.getByText('Как добавить и найти участок', { exact: true }).waitFor();
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true, 'narrow register');
  const history = page.waitForResponse(response => /\/corrections\/?$/.test(new URL(response.url()).pathname));
  await page.getByRole('button', { name: 'История участка L1-01' }).click();
  assert.equal((await history).status(), 200);
  await page.locator('section div[lang=uk]').first().waitFor();
  await page.locator('input[name=plotNumber]').fill('Draft L1');
  await page.getByRole('searchbox').fill('L1');
  assert.equal(await (await history).finished(), null, 'register history response finished');
  await page.waitForLoadState('networkidle');
  const registerRuSize = await narrow(page, 'register ru with open draft');
  const registerRequests = [];
  const collectRegister = request => registerRequests.push(request.method());
  page.on('request', collectRegister);
  let previousSize = registerRuSize;
  for (const [from, fromName, fromLink, arrow, to, toName, title, communityName] of [
    ['ru', 'Язык реестра', 'Вход в учётную запись', 'ArrowUp',
      'uk', 'Мова реєстру', 'Реєстр громади', 'Громада'],
    ['uk', 'Мова реєстру', 'Вхід до облікового запису', 'ArrowDown',
      'ru', 'Язык реестра', 'Реестр сообщества', 'Сообщество'],
  ]) {
    const description = 'register ' + from + ' -> ' + to;
    const before = registerRequests.length;
    const registerPicker = await tabToLocale(page, page.getByRole('link', { name: fromLink, exact: true }),
      fromName, from);
    await page.keyboard.press(arrow);
    const size = await retainedLocale(page, registerPicker, toName, to, title, description, registerRequests, before);
    assert.equal(await page.locator('input[name=plotNumber]').inputValue(), 'Draft L1');
    assert.equal(await page.getByRole('searchbox').inputValue(), 'L1');
    assert.equal(await page.getByRole('combobox', { name: communityName, exact: true }).inputValue(), community);
    await owner.waitFor();
    console.log('PASS: ' + description + '; widths ' + from + '=' + previousSize + ', ' + to + '=' + size +
      '; same focus, draft, community, search; extra requests=0');
    previousSize = size;
  }
  await change(page, 'uk');
  await language(page, 'uk', 'Реєстр громади');
  await page.getByText('Як додати й знайти ділянку', { exact: true }).waitFor();
  await page.getByRole('button', { name: 'Історія ділянки L1-01' }).waitFor();
  assert.equal(await page.locator('input[name=plotNumber]').inputValue(), 'Draft L1');
  assert.equal(await page.getByRole('searchbox').inputValue(), 'L1');
  assert.equal(await page.getByRole('combobox', { name: 'Громада', exact: true }).inputValue(), community);
  await owner.waitFor();
  assert.deepEqual(registerRequests, [], 'changing register language sends no requests');
  page.off('request', collectRegister);
  assert.equal((await context.request.get(origin + '/community/register/' + other)).status(), 403);
  const entry = { plotNumber: 'L1-denied', accountNumber: 'L1-denied', ownerUnknown: true };
  assert.equal((await context.request.post(origin + '/community/register/' + community, { data: entry })).status(), 403);
  await page.getByRole('link', { name: 'Вхід до облікового запису' }).click();
  await language(page, 'uk', 'Створення спільноти');
  await page.locator('#login input[type=password]').fill(randomUUID());
  await submit(page, '#logout', '/platform/logout', 204);
  assert.ok(await page.locator('#login input[type=password]').inputValue() === '', 'draft cleared at logout');
  await page.reload();
  await language(page, 'uk', 'Створення спільноти');
  assert.equal(await page.evaluate(key => localStorage.getItem(key), key), 'uk');
  assert.equal((await context.request.get(origin + '/community/register/communities')).status(), 401);

  step = 'creation, assignment, no permission and revocation';
  const admin = await browser.newContext({ ignoreHTTPSErrors: true });
  const adminPage = await admin.newPage();
  await adminPage.goto(origin + '/platform/');
  await login(adminPage, 'administrator', adminPassword);
  const createInput = { requestId: randomUUID(), administratorAccountId: adminId, displayName: 'Synthetic L1' };
  assert.equal((await post(admin.request, '/platform/communities', createInput)).status(), 403);
  await login(page, 'creator', creatorPassword);
  assert.equal((await context.request.post(origin + '/platform/communities', { data: createInput })).status(), 403);
  await page.locator('#displayName').fill(createInput.displayName);
  await page.locator('#administratorAccountId').fill(adminId);
  await page.locator('#requestId').fill(createInput.requestId);
  const created = await submit(page, '#create button[type=submit], #create button:not([type])', '/platform/communities', 200);
  const body = await created.json();
  assert.deepEqual(created.request().postDataJSON(), createInput, 'creation request contract');
  await page.waitForFunction(id => document.querySelector('#community').value === id, body.reservation.communityId);
  assert.equal(await page.locator('#operation').inputValue(), body.reservation.operationId);
  assert.match(await page.locator('#result').innerText(), /"assignment":/);
  await change(page, 'ru');
  assert.match(await page.locator('#result').innerText(), /"assignment":/);
  const assignment = '/platform/communities/' + body.reservation.communityId + '/assignment';
  assert.equal((await admin.request.get(origin + assignment)).status(), 200);
  const revocation = '/platform/communities/' + body.reservation.communityId + '/operations/' +
    body.reservation.operationId + '/revoke';
  await submit(page, '#revoke', revocation, 204);
  assert.equal((await admin.request.get(origin + assignment)).status(), 403);

  step = 'unavailable and damaged storage';
  await checkStorage(browser);
}

(async () => {
  const browser = await chromium.launch({ executablePath: edge });
  try {
    await main(browser);
    console.log(process.argv.includes('--revoked') ? 'PASS: register denies after revocation' :
      'PASS: locale, recovery, creation, assignment, registry, CSRF, isolation and text rendering');
  } finally {
    await browser.close();
  }
})().catch(error => {
  const message = [creatorPassword, adminPassword].filter(Boolean)
    .reduce((text, secret) => text.replaceAll(secret, '[redacted]'), String(error.message));
  console.error('FAIL: ' + step + '\n' + message.split('\n').slice(0, 4).join('\n'));
  process.exitCode = 1;
});
