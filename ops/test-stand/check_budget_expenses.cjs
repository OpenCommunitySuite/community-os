// I-5 acceptance using real browser forms and server responses on the synthetic stand.
const assert = require('node:assert/strict');
const { randomUUID } = require('node:crypto');
const { setTimeout: delay } = require('node:timers/promises');
const { chromium } = require('playwright');

const origin = process.env.STAND_ORIGIN;
const community = process.env.STAND_COMMUNITY;
const peer = process.env.STAND_PEER;
const endpoints = id => '/community/billing/' + id;
const base = endpoints(community);
const peerBase = endpoints(peer);
const budgetPath = base + '/budgets';
const expensePath = base + '/expenses';
const communitiesPath = '/community/register/communities';
const permissionNames = ['canRegisterBudget', 'canRecognizeExpense', 'canAllocateExpense'];
const title = 'Синтетичний кошторис I-5';
const basis = 'Синтетичний протокол';
const repair = 'Ремонт';
const maintenance = 'Обслуговування';
const pump = 'Синтетичний ремонт насоса';
const outside = 'Синтетична витрата поза періодом кошторису';

function button(scope, name) {
  return scope.getByRole('button', { name, exact: true });
}

async function openDetails(scope, name) {
  const summary = scope.locator('summary:text-is(' + JSON.stringify(name) + ')');
  await summary.click();
  return summary.locator('..');
}

async function read(page, path, status = 200) {
  const response = await page.request.get(origin + path);
  assert.equal(response.status(), status, `GET ${path}`);
  if (status === 200) return response.json();
}

async function post(page, path, body, status, outcome) {
  const { token } = await read(page, '/platform/csrf');
  const response = await page.request.post(origin + path, {
    data: body, headers: { 'Content-Type': 'application/json', 'X-Platform-CSRF': token },
  });
  assert.equal(response.status(), status, `POST ${path}`);
  if (outcome) assert.equal((await response.json()).outcome, outcome);
}

async function clickFor(page, target, path, method, outcome) {
  const [response] = await Promise.all([
    page.waitForResponse(response => new URL(response.url()).pathname === path && response.request().method() === method),
    target.click(),
  ]);
  assert.equal(response.status(), 200, `${method} ${path}`);
  const result = await response.json();
  if (outcome) assert.equal(result.outcome, outcome);
  return method === 'POST' ? response.request().postData() : result;
}

async function fill(scope, fields) {
  for (const [label, value] of Object.entries(fields))
    await scope.getByLabel(label, { exact: true }).fill(value);
}

function currency(page, amount) {
  return page.evaluate(amount => new Intl.NumberFormat('uk-UA', { style: 'currency', currency: 'UAH' }).format(amount),
    amount);
}

async function checkRemainder(page, scope, label, amount) {
  const expected = label + ' ' + await currency(page, amount);
  await scope.getByText(expected, { exact: true }).waitFor();
}

async function openSession(browser, role, target, writable, errors) {
  const context = await browser.newContext({ ignoreHTTPSErrors: true, serviceWorkers: 'block' });
  await context.addCookies([{ name: '__Host-communityos-platform', value: process.env[`STAND_${role}_COOKIE`],
    url: origin, secure: true, httpOnly: true }]);
  await context.route('**/*', async route => {
    const request = route.request();
    const url = new URL(request.url());
    const browserWrite = role === 'WRITER' && request.method() === 'POST' &&
      (url.pathname === budgetPath || url.pathname === expensePath ||
        /^\/[0-9a-f-]{36}\/distribution$/.test(url.pathname.slice(expensePath.length)) &&
        url.pathname.startsWith(expensePath));
    if (url.origin !== origin || (request.method() !== 'GET' && !browserWrite)) {
      errors.push('Unexpected browser request');
      await route.abort();
    } else await route.continue();
  });
  const page = await context.newPage();
  page.setDefaultTimeout(20000);
  page.on('pageerror', error => errors.push(error.message));
  const response = page.waitForResponse(response => new URL(response.url()).pathname === communitiesPath);
  await page.goto(origin + '/community/');
  const grants = await response;
  assert.equal(grants.status(), 200);
  const [grant, ...other] = await grants.json();
  assert.equal(other.length, 0);
  assert.equal(grant.id, target);
  assert.equal(grant.canReadBilling, true);
  for (const permission of permissionNames) assert.equal(grant[permission], writable, permission);
  await page.getByRole('combobox').first().selectOption(target);
  return page;
}

function expenseInput(purpose, incurredOn, amount) {
  return { purpose, incurredOn, amount, evidence: basis, requestId: randomUUID() };
}

async function recognize(page, section, expense) {
  await fill(section, {
    'Призначення витрати': expense.purpose, 'Дата витрати': expense.incurredOn,
    'Сума витрати': String(expense.amount), 'Підстава витрати': expense.evidence,
  });
  const request = await clickFor(page, button(section, 'Визнати витрату'), expensePath, 'POST', 'Recognized');
  await section.getByText('Витрату визнано.', { exact: true }).waitFor();
  const { requestId, ...submitted } = JSON.parse(request);
  const { requestId: _, ...expected } = expense;
  assert.deepEqual(submitted, expected);
  return { id: requestId, request };
}

async function checkBudget(page, section, fact, unallocated) {
  const reports = await clickFor(page, button(section, 'Завантажити кошториси'), budgetPath, 'GET');
  assert.equal(reports.length, 1);
  const [report] = reports;
  assert.deepEqual([report.title, report.evidence, report.startsOn, report.endsOn],
    [title, basis, '2026-01-01', '2026-01-31']);
  const plan = { [repair]: [1500, 1000, 500], [maintenance]: [300, fact - 1000, 1300 - fact] };
  assert.equal(report.items.length, 2);
  await checkRemainder(page, section, 'Нерозподілені витрати спільноти за період:', unallocated);
  for (const item of report.items) {
    const values = [item.amount, item.actual, item.variance];
    assert.deepEqual(values, plan[item.designation]);
    const row = section.getByRole('rowheader', { name: item.designation, exact: true }).locator('..');
    await row.getByRole('cell').nth(2).waitFor();
    assert.deepEqual(await row.getByRole('cell').allTextContents(),
      await Promise.all(values.map(value => currency(page, value))));
  }
  assert.deepEqual([report.plannedTotal, report.actualTotal, report.variance, report.periodUnallocated],
    [1800, fact, 1800 - fact, unallocated]);
  return reports;
}

function amounts(revision) {
  return Object.fromEntries(revision.parts.map(part => [part.budgetItemId, part.amount]));
}

async function run() {
  assert.match(origin, /^https:\/\/127\.0\.0\.1:\d+$/);
  for (const id of [community, peer]) assert.match(id, /^[0-9a-f-]{36}$/);
  assert.notEqual(community, peer);
  const browser = await chromium.launch({ channel: 'msedge' });
  const errors = [];
  try {
    const health = await browser.newContext({ ignoreHTTPSErrors: true });
    let ready = false;
    for (let attempt = 0; attempt < 15 && !ready; attempt++) {
      ready = await health.request.get(origin + '/health/ready', { timeout: 2000 })
        .then(response => response.ok(), () => false);
      if (!ready) await delay(1000);
    }
    await health.close();
    assert.equal(ready, true, 'Synthetic Web readiness');

    const page = await openSession(browser, 'WRITER', community, true, errors);
    const budgets = await openDetails(page, 'Кошториси');
    const expenses = await openDetails(page, 'Витрати');
    await fill(budgets, {
      'Назва кошторису': title, 'Підстава кошторису': basis,
      'Початок кошторису': '2026-01-01', 'Кінець кошторису': '2026-01-31',
      'Стаття 1': repair, 'Сума статті 1': '1500',
    });
    await button(budgets, 'Додати статтю').click();
    await fill(budgets, { 'Стаття 2': maintenance, 'Сума статті 2': '300' });
    const budgetRequest = await clickFor(page, button(budgets, 'Зареєструвати кошторис'), budgetPath, 'POST', 'Registered');
    await budgets.getByText('Кошторис зареєстровано.', { exact: true }).waitFor();

    const recognized = await recognize(page, expenses, expenseInput(pump, '2026-01-15', 1200));
    const original = await read(page, expensePath);
    assert.equal(original.length, 1);
    const [{ id, purpose, incurredOn, amount, evidence }] = original;
    assert.deepEqual([id, purpose, incurredOn, amount, evidence], [recognized.id, pump, '2026-01-15', 1200, basis]);
    await post(page, expensePath, recognized.request, 200, 'Replayed');
    assert.deepEqual(await read(page, expensePath), original);
    console.log('PASS: exact expense replay returned Replayed and left one unchanged expense');

    const path = expensePath + '/' + id + '/distribution';
    const distribution = await openDetails(expenses.getByRole('row', { name: new RegExp(pump) }), 'Розподіл витрати');
    const refresh = button(distribution, 'Оновити розподіл');
    const confirm = button(distribution, 'Підтвердити розподіл');
    const initial = await clickFor(page, refresh, path, 'GET');
    assert.equal(initial.amount, 1200);
    assert.deepEqual(initial.history, []);
    assert.equal(initial.items.length, 2);
    const byName = name => initial.items.find(item => item.designation === name).id;
    const repairId = byName(repair);
    const maintenanceId = byName(maintenance);

    await fill(distribution, { [title + ' · ' + repair]: '1000' });
    await clickFor(page, confirm, path, 'POST', 'Allocated');
    await distribution.getByText('Розподіл збережено.', { exact: true }).waitFor();
    const partial = await read(page, path);
    assert.equal(partial.history.length, 1);
    assert.deepEqual(amounts(partial.history[0]), { [repairId]: 1000 });
    assert.equal(partial.amount - partial.history[0].parts[0].amount, 200);
    await checkRemainder(page, distribution, 'Нерозподілено:', 200);
    await checkBudget(page, budgets, 1000, 200);
    console.log('PASS: partial distribution 1000 UAH and persisted remainder 200 UAH in UI and server report');

    await fill(distribution, { [title + ' · ' + maintenance]: '200' });
    await clickFor(page, confirm, path, 'POST', 'Allocated');
    await distribution.getByText('Розподіл збережено.', { exact: true }).waitFor();
    const full = await read(page, path);
    assert.equal(full.history.length, 2);
    assert.deepEqual(full.history[1], partial.history[0]);
    assert.deepEqual(amounts(full.history[0]), { [repairId]: 1000, [maintenanceId]: 200 });
    await checkRemainder(page, distribution, 'Нерозподілено:', 0);

    const unbudgeted = await recognize(page, expenses, expenseInput(outside, '2026-02-01', 75));
    const outsidePath = expensePath + '/' + unbudgeted.id + '/distribution';
    const outsideRow = expenses.getByRole('row', { name: new RegExp(outside) });
    await outsideRow.getByRole('cell', { name: await currency(page, 75), exact: true }).waitFor();
    const outsideDistribution = await openDetails(outsideRow, 'Розподіл витрати');
    const outsideRead = await clickFor(page, button(outsideDistribution, 'Оновити розподіл'), outsidePath, 'GET');
    assert.deepEqual([outsideRead.amount, outsideRead.items, outsideRead.history], [75, [], []]);
    await checkRemainder(page, outsideDistribution, 'Нерозподілено:', 75);
    const beforeBudgets = await checkBudget(page, budgets, 1200, 0);
    const beforeExpenses = await read(page, expensePath);
    assert.equal(beforeExpenses.length, 2);
    assert.deepEqual(beforeExpenses.find(item => item.id === unbudgeted.id)?.incurredOn, '2026-02-01');
    await page.screenshot({ path: process.env.STAND_SCREENSHOT, fullPage: true });
    console.log('PASS: repair plan/actual/variance 1500/1000/500 UAH, maintenance actual 200 UAH, out-of-budget expense 75 UAH');

    await fill(distribution, { [title + ' · ' + maintenance]: '201' });
    assert.equal(await confirm.isDisabled(), true, 'UI must block over-allocation');
    await post(page, path, { requestId: randomUUID(), previousId: full.history[0].id,
      parts: [{ budgetItemId: repairId, amount: 1000 }, { budgetItemId: maintenanceId, amount: 201 }] },
    400, 'InvalidParts');
    assert.deepEqual(await clickFor(page, refresh, path, 'GET'), full);
    await checkRemainder(page, distribution, 'Нерозподілено:', 0);
    assert.deepEqual(await read(page, budgetPath), beforeBudgets);
    assert.deepEqual(await read(page, expensePath), beforeExpenses);
    assert.deepEqual(await read(page, outsidePath), outsideRead);
    console.log('PASS: UI blocked 1201 UAH, server returned 400 InvalidParts, all reads stayed unchanged');

    const reader = await openSession(browser, 'READER', community, false, errors);
    const readerBudgets = await openDetails(reader, 'Кошториси');
    const readerExpenses = await openDetails(reader, 'Витрати');
    assert.deepEqual(await clickFor(reader, button(readerBudgets, 'Завантажити кошториси'), budgetPath, 'GET'), beforeBudgets);
    assert.deepEqual(await clickFor(reader, button(readerExpenses, 'Завантажити витрати'), expensePath, 'GET'), beforeExpenses);
    const readerDistribution = await openDetails(readerExpenses.getByRole('row', { name: new RegExp(pump) }), 'Розподіл витрати');
    assert.deepEqual(await clickFor(reader, button(readerDistribution, 'Оновити розподіл'), path, 'GET'), full);
    for (const label of ['Зареєструвати кошторис', 'Визнати витрату', 'Підтвердити розподіл'])
      assert.equal(await button(reader, label).count(), 0);
    const writes = [[budgetPath, JSON.parse(budgetRequest)], [expensePath, JSON.parse(recognized.request)],
      [path, { previousId: full.history[0].id, parts: full.history[0].parts }]];
    for (const [endpoint, payload] of writes) {
      await post(reader, endpoint, { ...payload, requestId: randomUUID() }, 403);
    }
    assert.deepEqual(await read(reader, budgetPath), beforeBudgets);
    assert.deepEqual(await read(reader, expensePath), beforeExpenses);
    assert.deepEqual(await read(reader, path), full);
    console.log('PASS: actual reader can read all three endpoints, has no write forms and receives three HTTP 403 responses');

    const other = await openSession(browser, 'PEER', peer, true, errors);
    const peerExpense = expenseInput('Synthetic peer expense', '2026-01-15', 52);
    await post(other, peerBase + '/expenses', peerExpense, 200, 'Recognized');
    const [peerRecord] = await read(other, peerBase + '/expenses');
    assert.equal(peerRecord.id, peerExpense.requestId);
    for (const tab of [page, reader]) {
      await read(tab, peerBase + '/budgets', 403);
      await read(tab, peerBase + '/expenses', 403);
      await read(tab, peerBase + '/expenses/' + peerRecord.id + '/distribution', 403);
      await read(tab, expensePath + '/' + peerRecord.id + '/distribution', 404);
    }
    await read(other, expensePath, 403);
    assert.deepEqual(errors, []);
    console.log('PASS: other community data denied (403) and its expense ID absent under the local scope (404)');
  } finally {
    await browser.close();
  }
}

run().catch(error => {
  console.error(error);
  process.exitCode = 1;
});
