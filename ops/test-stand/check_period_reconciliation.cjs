// Run the fixture through live billing endpoints, then check the accountant's reports as a reader.
const assert = require('node:assert/strict');
const { randomUUID } = require('node:crypto');
const { readFile } = require('node:fs/promises');
const { chromium } = require('playwright');

const origin = process.env.STAND_ORIGIN;
const community = process.env.STAND_COMMUNITY;
const partialPayer = process.env.STAND_PARTIAL_PAYER;
const fullPayer = process.env.STAND_FULL_PAYER;
const billing = `/community/billing/${community}`;
const desk = billing + '/payments/';
const communities = '/community/register/communities';
const partial = 'WATER-001';
const full = 'WATER-002';
const from = '2026-01-01';
const until = '2026-01-03';
const dueOn = '2026-01-15';
const period = { from, until, calculatedOn: '2026-01-04', dueOn };
const kindNames = { electricity: 'Електроенергія', 'member-fee': 'Членський внесок', water: 'Вода' };
const amounts = row => [row.charged, row.settled, row.outstanding, row.excess];
const details = [
  [partial, 'electricity', 480, 120.25, 359.75, 0],
  [partial, 'member-fee', 25, 0, 25, 0],
  [partial, 'water', 50, 30, 20, 0],
  [full, 'electricity', 160, 160, 0, 0],
  [full, 'member-fee', 25, 25, 0, 0],
  [full, 'water', 35, 35, 0, 0],
];
const totals = [['electricity', 640, 280.25, 359.75, 0], ['member-fee', 50, 25, 25, 0], ['water', 85, 65, 20, 0]];
const periodTotal = [775, 370.25, 404.75, 0];
const payerNames = { [partial]: 'Synthetic water payer', [full]: 'Synthetic second payer' };

async function request(context, path, body) {
  const headers = body ? { 'X-Platform-CSRF': (await request(context, '/platform/csrf')).token } : {};
  const method = body ? 'POST' : 'GET';
  let result;
  try {
    result = await context.request.fetch(origin + path, { method, headers, data: body });
  } catch {
    throw new Error(`${method} ${path} failed before an HTTP response`);
  }
  assert.equal(result.status(), 200, `${method} ${path}`);
  return result.json();
}

async function prepare(context) {
  const preview = await request(context, billing + '/preview?' + new URLSearchParams({ ...period, includeWater: 'true' }));
  assert.equal(preview.plan.ready, true);
  assert.deepEqual(preview.plan.period, period);
  assert.equal(preview.plan.includeWater, true);
  assert.deepEqual(preview.plan.lines.map(row => [row.accountNumber, row.electricity.amountUah, row.fee.amountUah,
    row.water.amountUah]).sort(), [[partial, 480, 25, 50], [full, 160, 25, 35]]);
  const posted = await request(context, billing + '/post?asOf=ignored', { period, digest: preview.digest, includeWater: true });
  assert.equal(posted.outcome, 'Posted');
  assert.deepEqual(posted.result.snapshot, preview.plan);
  const reconciliation = `${billing}/periods/${posted.result.id}/reconciliation`;
  const original = await request(context, reconciliation);
  assert.deepEqual(original.details.map(row => [row.account, row.kind, ...amounts(row)]),
    details.map(([account, kind, charged]) => [account, kind, charged, 0, charged, 0]));

  async function record(payerId, receivedOn, amount, cash = false) {
    const input = { requestId: randomUUID(), payerId, receivedOn, amount, reason: 'Synthetic I-5 receipt' };
    assert.deepEqual(await request(context, desk + (cash ? 'accept-cash' : 'record'), input),
      { outcome: cash ? 'Accepted' : 'Recorded', id: input.requestId });
    return input.requestId;
  }

  const partialPayment = await record(partialPayer, '2026-02-01', 162.75);
  const freePayment = await record(partialPayer, from, 47.50);
  const fullPayment = await record(fullPayer, until, 220, true);
  assert.deepEqual(await request(context, reconciliation), original, 'recognized but unapplied receipts leave obligations intact');
  const advance = { requestId: randomUUID(), sourceId: partialPayment, obligationId: null,
    amount: 12.50, reason: 'Synthetic unapplied advance' };
  const reserve = await request(context, desk + 'advance/preview', advance);
  assert.equal(reserve.outcome, 'Ready');
  assert.equal(reserve.available, 162.75);
  assert.deepEqual(await request(context, desk + 'advance/confirm', { input: advance, digest: reserve.digest }),
    { outcome: 'Reserved', id: advance.requestId });
  const application = { requestId: randomUUID(), sourceId: advance.requestId, amount: 12.50, reason: advance.reason,
    obligationId: original.details.find(row => row.account === partial && row.kind === 'member-fee').obligationId };
  assert.equal((await request(context, desk + 'advance/preview', application)).outcome, 'NotFound',
    'an advance reserved after posting cannot be applied to this period');
  assert.deepEqual(await request(context, reconciliation), original, 'an unapplied advance leaves obligations intact');

  for (const [account, paymentId, remainder] of [[partial, partialPayment, 150.25], [full, fullPayment, 220]]) {
    const eligible = details.filter(row => row[0] === account && row[3] > 0);
    const lines = eligible.map(([, kind, , amount]) => ({ amount,
      obligationId: original.details.find(row => row.account === account && row.kind === kind).obligationId }));
    const input = { requestId: randomUUID(), paymentId, lines, reason: 'Synthetic I-5 allocation' };
    const allocation = await request(context, desk + 'preview', input);
    assert.deepEqual([allocation.outcome, allocation.before, allocation.after], ['Ready', remainder, 0]);
    assert.deepEqual(allocation.lines.map(row => [row.obligationId, row.account, row.amount, row.before, row.after]).sort(),
      eligible.map(([, , charged, settled, debt], index) => [lines[index].obligationId, account, settled, charged, debt]).sort());
    assert.deepEqual(await request(context, desk + 'allocate', { input, digest: allocation.digest }),
      { outcome: 'Allocated', id: input.requestId });
  }
  const final = await request(context, desk);
  const payment = id => final.payments.find(row => row.id === id);
  assert.equal(final.payments.length, 3);
  assert.deepEqual([payment(partialPayment).available, payment(fullPayment).available, payment(freePayment).available], [0, 0, 47.50]);
  assert.deepEqual(payment(partialPayment).advances.map(row => [row.amount, row.available, row.applications.length]), [[12.50, 12.50, 0]]);
  console.log('PASS: one wet period, two allocated receipts, a free receipt and an unapplied advance');
}

const button = (scope, name) => scope.getByRole('button', { name, exact: true });
const label = (scope, name) => scope.getByLabel(name);
const reportTable = (scope, name) => scope.getByRole('table', { name, exact: true });
async function openDetails(scope, text) {
  const summary = scope.locator('summary:text-is(' + JSON.stringify(text) + ')');
  await summary.click();
  return summary.locator('..');
}

async function clickRead(page, target, path) {
  const [response] = await Promise.all([
    page.waitForResponse(response => new URL(response.url()).pathname === path && response.request().method() === 'GET'),
    target.click(),
  ]);
  assert.equal(response.status(), 200, path);
  return response.json();
}

async function rows(table, section = 'tbody') {
  await table.waitFor();
  return table.locator(`${section} tr`).evaluateAll(items => items.map(row => Array.from(row.cells, cell => cell.textContent)));
}

async function csv(page, target, filename, expected) {
  const [download] = await Promise.all([page.waitForEvent('download'), target.click()]);
  assert.equal(download.suggestedFilename(), filename);
  const contents = await readFile(await download.path(), 'utf8');
  assert.ok(contents.startsWith('\uFEFF') && contents.endsWith('\r\n'));
  const [header, ...records] = contents.slice(1, -2).split('\r\n');
  assert.equal(header.split(';').length, expected[0].length);
  // Fixture fields contain no separators, multiline text or embedded quotes.
  assert.deepEqual(records.map(record => record.split(';').map(field => field.replace(/^"(.*)"$/, '$1'))).sort(), expected.sort());
}

const csvAmount = amount => amount.toFixed(2).replace('.', ',');
const csvAmounts = values => values.map(csvAmount);

async function selectCommunity(page, navigate) {
  const response = page.waitForResponse(response => new URL(response.url()).pathname === communities);
  await navigate();
  const [grant] = await (await response).json();
  assert.equal(grant.id, community);
  assert.equal(grant.canReadBilling, true);
  for (const permission of ['canPostBilling', 'canRecordPayment', 'canAllocatePayment', 'canAcceptCash', 'canManageAdvance'])
    assert.equal(grant[permission], false, permission);
  await page.getByRole('combobox').first().selectOption(community);
}

async function reports(page) {
  const billingArea = page.getByRole('region', { name: 'Розрахунковий період', exact: true });
  const payments = page.getByRole('region', { name: 'Платежі та розподіл', exact: true });
  const money = values => page.evaluate(amounts => amounts.map(amount =>
    new Intl.NumberFormat('uk-UA', { style: 'currency', currency: 'UAH' }).format(amount)), values);
  await selectCommunity(page, () => page.goto(origin + '/community/'));
  const today = await request(page.context(), desk + 'today');
  assert.match(today, /^\d{4}-\d{2}-\d{2}$/);
  assert.ok(today > dueOn, 'the fixture due date must precede the Kiev server date');

  async function openPeriod() {
    const history = await openDetails(billingArea, 'Проведені періоди');
    const listed = await clickRead(page, button(history, 'Завантажити проведені періоди'), billing + '/periods');
    assert.deepEqual(listed.map(row => [row.from, row.until, row.dueOn]), [[from, until, dueOn]]);
    const opened = await clickRead(page, button(history, `Відкрити період ${from} — ${until}`), billing + '/history');
    assert.equal(opened.id, listed[0].id);
    assert.deepEqual(opened.snapshot.period, period);
    return listed[0].id;
  }

  const id = await openPeriod();
  const reconciliationPath = `${billing}/periods/${id}/reconciliation`;
  const reconciliation = await openDetails(billingArea, 'Звірка розрахункового періоду');
  const loadReconciliation = target => clickRead(page, button(target, 'Завантажити поточну звірку'), reconciliationPath);
  const report = await loadReconciliation(reconciliation);
  assert.deepEqual(report.details.map(row => [row.account, row.kind, ...amounts(row)]), details);
  assert.deepEqual(report.details.map(row => row.currentAccount), details.map(row => row[0]));
  assert.equal(new Set(report.details.map(row => row.obligationId)).size, 6);
  assert.deepEqual(report.totals.map(row => [row.kind, ...amounts(row)]), totals);
  const summary = reportTable(reconciliation, 'Поточні залишки зобов’язань періоду');
  const breakdown = reportTable(reconciliation, 'Зобов’язання за особовими рахунками');
  const expectedTotals = await Promise.all(totals.map(async ([kind, ...values]) => [kindNames[kind], ...await money(values)]));
  const totalRow = [['Усього', ...await money(periodTotal)]];
  assert.deepEqual(await rows(summary), expectedTotals);
  assert.deepEqual(await rows(summary, 'tfoot'), totalRow);
  const expectedDetails = await Promise.all(details.map(async ([account, kind, ...values]) =>
    [account, kindNames[kind], ...await money(values)]));
  assert.deepEqual(await rows(breakdown), expectedDetails);
  const reconciliationCsv = account => csv(page, button(reconciliation, 'Завантажити звірку CSV'),
    `reconciliation-${from}-${until}.csv`, [
      ...totals.map(([kind, ...values]) => ['Підсумок за видом', from, until, '', kindNames[kind], ...csvAmounts(values)]),
      ['Підсумок за періодом', from, until, '', 'Усього', ...csvAmounts(periodTotal)],
      ...details.filter(row => !account || row[0] === account).map(([number, kind, ...values]) =>
        ['Зобов’язання', from, until, number, kindNames[kind], ...csvAmounts(values)]),
    ]);
  await reconciliationCsv('');
  const accountFilter = label(reconciliation, 'Особовий рахунок для звірки');
  await accountFilter.selectOption(partial);
  assert.deepEqual(await loadReconciliation(reconciliation), report);
  assert.deepEqual(await rows(breakdown), expectedDetails.filter(row => row[0] === partial));
  assert.equal(await accountFilter.inputValue(), partial);
  assert.deepEqual(await rows(summary), expectedTotals);
  assert.deepEqual(await rows(summary, 'tfoot'), totalRow);
  await reconciliationCsv(partial);

  const statement = reportTable(payments, 'Непогашені зобов’язання за рахунком');
  const statementRows = await Promise.all(details.filter(row => row[4] > 0).map(async ([account, kind, , , debt]) =>
    [payerNames[account], kindNames[kind], dueOn, ...await money([debt])]));
  const statementTotals = async value => [['До сплати', ...await money([value])], ['З них прострочено', ...await money([value])]];
  const openStatement = account => breakdown.getByRole('button', { name: `Відкрити виписку за рахунком ${account}`, exact: true }).first().click();
  await openStatement(partial);
  await payments.getByRole('heading', { name: `Виписка за особовим рахунком ${partial}`, exact: true }).waitFor();
  assert.deepEqual((await rows(statement)).sort(), statementRows.sort());
  assert.deepEqual(await rows(statement, 'tfoot'), await statementTotals(404.75));

  const register = await openDetails(payments, 'Реєстр заборгованості');
  const debts = reportTable(register, 'Реєстр непогашених зобов’язань');
  const expectedDebts = statementRows.map(row => [partial, ...row, 'Прострочено']);
  assert.deepEqual((await rows(debts)).sort(), expectedDebts.sort());
  const debtTotal = async total => {
    assert.deepEqual(await register.locator('dl dd').allTextContents(), await money([total, total]));
  };
  const debtCsv = (entries, total) => csv(page, button(register, 'Завантажити заборгованість CSV'), `debts-${today}.csv`, [
    ...entries.map(([account, kind, , , debt]) => [today, account, kindNames[kind], dueOn, 'Прострочено', ...csvAmounts([debt, debt])]),
    [today, '', 'Усього', '', '', ...csvAmounts([total, total])],
  ]);
  await debtTotal(404.75);
  await debtCsv(details.filter(row => row[4] > 0), 404.75);
  await label(register, 'Пошук за номером рахунку').fill('001');
  await label(register, 'Лише прострочені').check();
  await label(register, 'Вид нарахування').selectOption('water');
  const dueFrom = label(register, 'Строк оплати з');
  const dueThrough = label(register, 'Строк оплати до включно');
  await dueFrom.fill(dueOn);
  await dueThrough.fill(dueOn);
  assert.deepEqual(await rows(debts), expectedDebts.filter(row => row[2] === kindNames.water));
  await debtTotal(20);
  await debtCsv(details.filter(row => row[0] === partial && row[1] === 'water'), 20);
  await openStatement(partial);
  assert.deepEqual((await rows(statement)).sort(), statementRows);
  assert.deepEqual(await rows(statement, 'tfoot'), await statementTotals(404.75));
  await dueThrough.fill('2026-01-14');
  await register.getByRole('alert').filter({ hasText: /Початкова дата/ }).waitFor();
  await dueFrom.fill('');
  await register.getByText('За вибраними умовами заборгованості немає.', { exact: true }).waitFor();
  await debtTotal(0);
  await debtCsv([], 0);

  await accountFilter.selectOption(full);
  await openStatement(full);
  await payments.getByRole('heading', { name: `Виписка за особовим рахунком ${full}`, exact: true }).waitFor();
  assert.deepEqual(await rows(statement), []);
  assert.deepEqual(await rows(statement, 'tfoot'), await statementTotals(0));
  await page.emulateMedia({ media: 'print' });
  try {
    await page.locator('#root').waitFor({ state: 'hidden' });
    const print = page.locator('#account-statement-print');
    await print.getByRole('heading', { name: `Виписка за особовим рахунком ${full}`, exact: true }).waitFor();
    assert.deepEqual(await rows(reportTable(print, 'Непогашені зобов’язання за рахунком'), 'tfoot'), await statementTotals(0));
  } finally {
    await page.emulateMedia({ media: 'screen' });
  }
  await button(payments, 'Відкрити заборгованість у реєстрі').click();
  assert.equal(await label(register, 'Пошук за номером рахунку').inputValue(), full);
  assert.equal(await label(register, 'Лише прострочені').isChecked(), false);
  assert.equal(await label(register, 'Вид нарахування').inputValue(), '');
  assert.deepEqual([await dueFrom.inputValue(), await dueThrough.inputValue()], ['', '']);
  await register.getByText('За вибраними умовами заборгованості немає.', { exact: true }).waitFor();
  await debtCsv([], 0);
  assert.equal(await accountFilter.inputValue(), full);
  assert.deepEqual(await rows(summary, 'tfoot'), totalRow);
  console.log('PASS: period totals, account filter, filtered CSV, partial and zero statements, print and debt register');

  const accruals = await openDetails(billingArea, 'Зведення нарахувань');
  const summaryAccruals = reportTable(accruals, 'Нарахування проведеного періоду');
  const relevant = details.filter(row => row[1] !== 'water');
  assert.deepEqual((await rows(summaryAccruals)).sort(), (await Promise.all(relevant.map(async ([account, kind, charged]) =>
    [account, kindNames[kind], ...await money([charged, charged, 0])]))).sort());
  assert.deepEqual(await rows(summaryAccruals, 'tfoot'), [['Усього', ...await money([690, 690, 0])]]);
  await csv(page, button(accruals, 'Завантажити зведення CSV'), `accruals-${from}-${until}.csv`, [
    ...relevant.map(([account, kind, charged]) => [from, until, account, kindNames[kind], ...csvAmounts([charged, charged, 0])]),
    [from, until, '', 'Усього', ...csvAmounts([690, 690, 0])],
  ]);

  const receipts = await openDetails(payments, 'Звіт про надходження');
  const receiptTotals = reportTable(receipts, 'Підсумки надходжень');
  const receiptRows = reportTable(receipts, 'Платежі за вибраний період');
  const bank = 'Банк', cash = 'Каса', manual = 'Ручна реєстрація';
  const sourceRows = [[bank, 0, 0, 0], [cash, 1, 220, 0], [manual, 1, 47.50, 47.50]];
  const facts = [[from, partial, manual, 47.50, 47.50], [until, full, cash, 220, 0]];
  async function checkReceipts(groups, selected, count, received, available, suffix, dates = [from, until]) {
    assert.deepEqual(await rows(receiptTotals), await Promise.all(groups.map(async ([source, count, ...values]) =>
      [source, String(count), ...await money(values)])));
    assert.deepEqual(await rows(receiptTotals, 'tfoot'), [['Усього', String(count), ...await money([received, available])]]);
    if (count) {
      assert.deepEqual((await rows(receiptRows)).sort(), (await Promise.all(selected.map(async ([date, account, source, ...values]) =>
        [date, payerNames[account], source, 'Synthetic I-5 receipt', ...await money(values), 'Відкрити']))).sort());
    } else {
      await receipts.getByText('За вибраними умовами надходжень немає.', { exact: true }).waitFor();
    }
    await csv(page, button(receipts, 'Завантажити надходження CSV'),
      `payments-${dates.map(date => date || 'all').join('-')}${suffix}.csv`, [
      ...groups.map(([source, count, ...values]) => ['Підсумок за джерелом', ...dates, '', source, String(count), ...csvAmounts(values)]),
      ['Загальний підсумок', ...dates, '', 'Усього', String(count), ...csvAmounts([received, available])],
      ...selected.map(([date, , source, ...values]) => ['Платіж', ...dates, date, source, '1', ...csvAmounts(values)]),
    ]);
  }
  await checkReceipts([sourceRows[0], sourceRows[1], [manual, 2, 210.25, 47.50]],
    [...facts, ['2026-02-01', partial, manual, 162.75, 0]], 3, 430.25, 47.50, '', ['', '']);
  await label(receipts, 'Дата отримання з').fill(from);
  await label(receipts, 'Дата отримання до').fill(until);
  await checkReceipts(sourceRows, facts, 2, 267.50, 47.50, '');
  await label(receipts, 'Платник для звіту').selectOption(partialPayer);
  await label(receipts, 'Джерело надходжень').selectOption('manual');
  await checkReceipts([sourceRows[2]], [facts[0]], 1, 47.50, 47.50, '-selected-manual');
  await label(receipts, 'Джерело надходжень').selectOption('cash');
  await checkReceipts([[cash, 0, 0, 0]], [], 0, 0, 0, '-selected-cash');
  console.log('PASS: accruals exclude water; receipts use inclusive receipt dates and count each receipt once');

  await selectCommunity(page, () => page.reload());
  assert.equal(await openPeriod(), id);
  const reloaded = await openDetails(billingArea, 'Звірка розрахункового періоду');
  assert.deepEqual(await loadReconciliation(reloaded), report);
  assert.deepEqual(await rows(reportTable(reloaded, 'Зобов’язання за особовими рахунками')), expectedDetails);
  await clickRead(page, button(payments, 'Завантажити платежі та зобов’язання'), desk);
  const reloadedRegister = await openDetails(payments, 'Реєстр заборгованості');
  assert.deepEqual((await rows(reportTable(reloadedRegister, 'Реєстр непогашених зобов’язань'))).sort(), expectedDebts.sort());
  console.log('PASS: full page reload reproduced period details and debts');
}

async function main() {
  const mode = process.argv[2];
  assert.ok(mode === 'prepare' || mode === 'reports');
  assert.match(origin, /^https:\/\/127\.0\.0\.1:\d+$/);
  const browser = await chromium.launch({ channel: 'msedge' });
  try {
    const context = await browser.newContext({ ignoreHTTPSErrors: true, serviceWorkers: 'block' });
    await context.addCookies([{ name: '__Host-communityos-platform', value: process.env.STAND_COOKIE,
      url: origin, secure: true, httpOnly: true }]);
    if (mode === 'prepare') {
      await prepare(context);
    } else {
      const errors = [];
      await context.route('**/*', async route => {
        const request = route.request();
        if (new URL(request.url()).origin !== origin || request.method() !== 'GET') {
          errors.push(`Unexpected ${request.method()} from report browser`);
          await route.abort();
          return;
        }
        await route.continue();
      });
      const page = await context.newPage();
      page.setDefaultTimeout(20000);
      page.on('pageerror', error => errors.push(error.message));
      await reports(page);
      assert.deepEqual(errors, []);
    }
  } finally {
    await browser.close();
  }
}

main().catch(error => { console.error(error); process.exitCode = 1; });
