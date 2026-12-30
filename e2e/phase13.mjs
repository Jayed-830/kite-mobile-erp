// Phase 13 exit gate in a real browser against three real KITE servers - head office (role main), Sohar (B02) and Nizwa (B03)
// branch servers - each on its own PostgreSQL database, joined with certificates, plus the Nextdab stub:
//   1. the branches join and every server trades: cables at all three, a phone and a return at Sohar
//   2. head office's owner control panel: today's figures per branch and in total, the total the sum of the branches
//   3. the consolidated sales summary equals the sum of the three branch reports, each branch with its "data as of";
//      it downloads as Excel and PDF from the browser
//   4. Nizwa's server is stopped; Sohar sells on; head office has Sohar's new sale and keeps Nizwa at its earlier time;
//      Nizwa comes back and its time moves on
//   5. at Sohar, its own server's reports: its branch only, live
//   6. the reports in Arabic
// Every figure is checked through the API of the server concerned, not only on screen. Screenshots go to SHOTS_DIR.
//
//   KITE_HOST_DIR   src/server/Kite.Host (the built server and its web app)
//   MAIN_PG / B02_PG / B03_PG   "Host=..;Port=..;Database=.."
//   STUB_URL        the Nextdab stub (http://127.0.0.1:8799)       STUB_KEY_FILE   the stub's public key
//   WORK_DIR        data folders and server logs                    SHOTS_DIR       screenshots
import { chromium } from 'playwright-core';
import { spawn } from 'node:child_process';
import { randomBytes, randomUUID } from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';

const HOST_DIR = path.resolve(process.env.KITE_HOST_DIR ?? '../src/server/Kite.Host');
const WORK = path.resolve(process.env.WORK_DIR ?? '/tmp/e2e13');
const STUB = process.env.STUB_URL ?? 'http://127.0.0.1:8799';
const STUB_KEY = fs.readFileSync(process.env.STUB_KEY_FILE ?? path.join(WORK, 'stub-key.txt'), 'utf8').trim();
const PG = { main: process.env.MAIN_PG ?? 'Host=localhost;Port=5432;Database=kite_main', b02: process.env.B02_PG ?? 'Host=localhost;Port=5432;Database=kite_b02', b03: process.env.B03_PG ?? 'Host=localhost;Port=5432;Database=kite_b03' };
const URLS = { main: 'http://localhost:5080', b02: 'http://localhost:5081', b03: 'http://localhost:5082' };
const shots = process.env.SHOTS_DIR ?? path.join(WORK, 'shots');
const OWNER_PW = 'Muscat-Ruwi-2026!';
const PHONE = '354670112345741';
fs.mkdirSync(shots, { recursive: true });

const step = (s) => console.log(`- ${s}`);
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const check = (ok, what) => { if (!ok) throw new Error(what); console.log(`  ok: ${what}`); };
const baisa = (v) => Math.round(Number(v) * 1000);

// ---- the three servers ---------------------------------------------------------------------------------------------
const servers = {};
function start(name) {
  const main = name === 'main';
  const env = {
    ...process.env, ASPNETCORE_ENVIRONMENT: 'Development',   // only so the stub's test licence key is accepted
    ASPNETCORE_URLS: URLS[name],
    ConnectionStrings__App: `${PG[name]};Username=kite_app;Password=e2e-app`,
    ConnectionStrings__Migrator: `${PG[name]};Username=kite_migrator;Password=e2e-migrator`,
    Kite__DataDir: path.join(WORK, `${name}-data`), Kite__Licensing__DevPublicKey: STUB_KEY,
    Kite__Sync__PushIdleSeconds: '1', Kite__Sync__PullSeconds: '2',
    ...(main ? { Kite__Sync__Port: '5443', Kite__Sync__Hosts: 'localhost', Kite__Licensing__ControlUrl: STUB }
      : { Kite__Sync__Port: '0', Kite__Sync__HeartbeatSeconds: '3', Kite__Licensing__CheckinEnabled: 'false', Kite__WhatsApp__WebhookPort: '0' }),
  };
  const log = fs.openSync(path.join(WORK, `${name}.log`), 'a');
  const p = spawn('dotnet', ['bin/Release/net10.0/Kite.Host.dll'], { cwd: HOST_DIR, env, stdio: ['ignore', log, log] });
  servers[name] = p;
  return p;
}
async function ready(base, ms = 120000) {
  const end = Date.now() + ms;
  while (Date.now() < end) { try { if ((await fetch(base + '/health/ready')).ok) return; } catch { /* starting */ } await sleep(1000); }
  throw new Error(`${base} did not become ready`);
}
async function stop(name) {
  const p = servers[name];
  if (!p || p.exitCode !== null) return;
  const gone = new Promise((r) => p.once('exit', r));
  p.kill('SIGTERM');
  await Promise.race([gone, sleep(20000)]);
  if (p.exitCode === null) { p.kill('SIGKILL'); await gone; }
}

async function api(base, method, p, body, token) {
  const r = await fetch(base + p, { method, headers: { 'Content-Type': 'application/json', ...(token ? { Authorization: `Bearer ${token}` } : {}) }, body: body === undefined ? undefined : JSON.stringify(body) });
  const text = await r.text();
  if (!r.ok) throw new Error(`${method} ${base}${p}: ${r.status} ${text}`);
  return text ? JSON.parse(text) : null;
}
const token = async (base, extra = {}) => (await api(base, 'POST', '/api/v1/auth/login', { username: 'owner', password: OWNER_PW, ...extra })).accessToken;
async function until(what, checkFn, ms = 90000) {
  const end = Date.now() + ms;
  for (;;) {
    try { if (await checkFn()) { console.log(`  ok: ${what}`); return; } } catch { /* not yet */ }
    if (Date.now() > end) throw new Error(`timed out waiting for: ${what}`);
    await sleep(1000);
  }
}
/** A till at a server: the terminal approved, the owner signed in on it, a shift open. */
async function till(base, t, branchId, code) {
  const deviceKey = randomBytes(32).toString('base64url');
  const term = (await api(base, 'POST', '/api/v1/terminals', { branchId, code, name: `Till ${code}`, kind: 'browser', deviceKey }, t)).id;
  await api(base, 'POST', `/api/v1/terminals/${term}/approve`, { emergencyEnabled: false }, t);
  const pos = await token(base, { terminalId: term, deviceKey });
  await api(base, 'POST', '/api/v1/pos/shifts', { openingFloat: 20 }, pos);
  return pos;
}
const sell = (base, pos, lines, amount, id = randomUUID()) =>
  api(base, 'POST', `/api/v1/sales/${id}/complete`, { lines, payments: [{ method: 'cash', amount, tendered: null }] }, pos).then(() => id);
const report = (base, t, id, q = {}) => api(base, 'GET', `/api/v1/reports/${id}?${new URLSearchParams(Object.entries(q).filter(([, v]) => v))}`, undefined, t);
const asOfOf = (r, code) => r.asOf.find((a) => a.code === code);

// ---- the browser ---------------------------------------------------------------------------------------------------
const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH ?? '/usr/bin/google-chrome', args: ['--no-sandbox'] });
const ctx = () => browser.newContext({ viewport: { width: 1366, height: 900 }, acceptDownloads: true });
const office = await (await ctx()).newPage();
const sohar = await (await ctx()).newPage();
const pageErrors = [];
for (const p of [office, sohar]) p.on('pageerror', (e) => pageErrors.push(e.message));
let n = 0;
const shot = async (p, name, opts = {}) => { n += 1; const f = path.join(shots, `${String(n).padStart(2, '0')}-${name}.jpg`); await p.waitForTimeout(400); await p.screenshot({ path: f, type: 'jpeg', quality: 74, fullPage: opts.full ?? false }); console.log(`  screenshot ${f}`); };
const signIn = async (p, base) => {
  await p.goto(base + '/login');
  await p.locator('input[autocomplete="username"]').fill('owner');
  await p.locator('input[autocomplete="current-password"]').fill(OWNER_PW);
  await p.locator('form button[type="submit"]').click();
  await p.getByRole('heading', { name: /^(Welcome, |مرحبًا، )/ }).waitFor({ timeout: 30000 });
};
const nav = (p, name) => p.getByRole('link', { name, exact: true }).click();

try {
  fs.mkdirSync(WORK, { recursive: true });
  step('the three servers start; head office is set up with a licence (3 branches), the device module and two items');
  start('main'); start('b02'); start('b03');
  await Promise.all([ready(URLS.main), ready(URLS.b02), ready(URLS.b03)]);
  const code = (name) => fs.readFileSync(path.join(WORK, `${name}-data`, 'setup-code.txt'), 'utf8').trim();
  const setup = await api(URLS.main, 'POST', '/api/v1/setup', {
    setupCode: code('main'), serverRole: 'main',
    business: { legalNameEn: 'Al Noor Mobiles LLC', legalNameAr: 'شركة النور للهواتف', tradeNameEn: 'Al Noor Mobiles', tradeNameAr: 'النور للهواتف', vatNumber: 'OM1100223344', fiscalYearStartMonth: 1, pricesIncludeTax: true },
    headOffice: { code: 'B01', nameEn: 'Muscat - Ruwi', nameAr: 'مسقط - روي' },
    owner: { username: 'owner', displayNameEn: 'Salim Al Harthy', displayNameAr: 'سالم الحارثي', password: OWNER_PW, preferredLanguage: 'en' },
  });
  const ho = await token(URLS.main);
  const mid = (await api(URLS.main, 'GET', '/api/v1/licence', undefined, ho)).installationId;
  const { file } = await (await fetch(STUB + '/stub/licence', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ mid, customer: 'Al Noor Mobiles LLC', kind: 'subscription', validUntil: new Date(Date.now() + 365 * 864e5).toISOString().slice(0, 10), branches: 3, terminals: 10, graceDays: 30 }) })).json();
  await api(URLS.main, 'POST', '/api/v1/licence/import', { fileText: file }, ho);
  await api(URLS.main, 'PUT', '/api/v1/settings/modules', { changes: { device: true } }, ho);
  const vat = (await api(URLS.main, 'GET', '/api/v1/tax/codes', undefined, ho)).find((c) => c.code === 'VAT-STD').id;
  await api(URLS.main, 'POST', '/api/v1/catalog/products', { nameEn: 'USB-C cable 1m', nameAr: 'كابل USB-C متر', productType: 'accessory', tracking: 'none', taxCodeId: vat, defaultWarrantyDays: 30, variants: [{ sku: 'CBL-C1', barcodes: ['6291000000201'], price: 3.5 }] }, ho);
  await api(URLS.main, 'POST', '/api/v1/catalog/products', { nameEn: 'iPhone 13 128GB', nameAr: 'آيفون 13 سعة 128 جيجا', productType: 'device', tracking: 'imei', taxCodeId: vat, defaultWarrantyDays: 365, variants: [{ sku: 'IP13-128', barcodes: ['6291000000103'], price: 220, minPrice: 200 }] }, ho);

  step('1. Sohar (B02) and Nizwa (B03) join head office; every server trades');
  const branch = { main: { id: setup.branchId, code: 'B01', t: ho } };
  for (const [name, c, en, ar, pc] of [['b02', 'B02', 'Sohar', 'صحار', 'SOHAR-PC'], ['b03', 'B03', 'Nizwa', 'نزوى', 'NIZWA-PC']]) {
    const b = await api(URLS.main, 'POST', '/api/v1/branches', { code: c, nameEn: en, nameAr: ar }, ho);
    const reg = await api(URLS.main, 'POST', `/api/v1/branches/${b.id}/registration-tokens`, undefined, ho);
    const inspect = await api(URLS[name], 'POST', '/api/v1/setup/join/inspect', { mainUrl: 'https://localhost:5443', setupCode: code(name) });
    await api(URLS[name], 'POST', '/api/v1/setup/join', { mainUrl: 'https://localhost:5443', setupCode: code(name), token: reg.token, confirmedFingerprint: inspect.fingerprint, serverName: pc });
    branch[name] = { id: b.id, code: c, t: await token(URLS[name]) };
  }
  const item = async (name, q) => (await api(URLS[name], 'GET', `/api/v1/pos/items?q=${q}&branchId=${branch[name].id}`, undefined, branch[name].t))[0];
  for (const name of ['b02', 'b03']) await until(`head office's catalog reached ${branch[name].code}`, async () => (await item(name, 'CBL-C1'))?.sku === 'CBL-C1');
  const pos = {};
  for (const [name, qty] of [['main', 30], ['b02', 40], ['b03', 25]]) {
    const b = branch[name];
    const cable = await item(name, 'CBL-C1');
    await api(URLS[name], 'POST', '/api/v1/inventory/adjustments', { branchId: b.id, kind: 'opening', note: 'opening stock', lines: [{ variantId: cable.variantId, qty, unitCost: 1.2, reasonCode: 'opening' }] }, b.t);
    pos[name] = await till(URLS[name], b.t, b.id, `T${b.code}`);
    b.cable = cable.variantId;
  }
  const iphone = await item('b02', 'IP13');
  await api(URLS.b02, 'POST', '/api/v1/inventory/adjustments', { branchId: branch.b02.id, kind: 'opening', note: 'phones', lines: [{ variantId: iphone.variantId, qty: 1, reasonCode: 'opening', units: [{ imei1: PHONE, unitCost: 180, condition: 'brand_new', status: 'in_stock' }] }] }, branch.b02.t);
  const unit = (await api(URLS.b02, 'GET', `/api/v1/devices/lookup/${PHONE}`, undefined, branch.b02.t)).id;
  for (let i = 0; i < 3; i++) await sell(URLS.main, pos.main, [{ variantId: branch.main.cable, qty: 1 }], 3.5);
  const first = await sell(URLS.b02, pos.b02, [{ variantId: branch.b02.cable, qty: 2 }], 7);
  for (let i = 0; i < 3; i++) await sell(URLS.b02, pos.b02, [{ variantId: branch.b02.cable, qty: 2 }], 7);
  await sell(URLS.b02, pos.b02, [{ variantId: iphone.variantId, qty: 1, deviceUnitId: unit }], 220);
  const sale = await api(URLS.b02, 'GET', `/api/v1/sales/${first}`, undefined, branch.b02.t);
  await api(URLS.b02, 'POST', `/api/v1/sales/${first}/return`, { id: randomUUID(), reason: 'not needed', lines: [{ lineId: sale.lines[0].id, qty: 1, restock: true }], refunds: [{ method: 'cash', amount: 3.5, tendered: null }] }, pos.b02);
  for (let i = 0; i < 2; i++) await sell(URLS.b03, pos.b03, [{ variantId: branch.b03.cable, qty: 3 }], 10.5);
  const own = {};
  for (const name of ['b02', 'b03']) own[name] = await report(URLS[name], branch[name].t, 'sales-summary', { branchId: branch[name].id });
  for (const name of ['b02', 'b03'])
    await until(`head office's report for ${branch[name].code} equals ${branch[name].code}'s own`, async () =>
      baisa((await report(URLS.main, ho, 'sales-summary', { branchId: branch[name].id })).totals.net) === baisa(own[name].totals.net));
  check(own.b02.totals.invoices === 5 && own.b02.totals.creditNotes === 1, `Sohar has ${own.b02.totals.invoices} invoices and ${own.b02.totals.creditNotes} credit note`);

  step('2. the owner control panel at head office adds up its branches');
  await signIn(office, URLS.main);
  await office.getByRole('heading', { name: 'Owner control panel' }).waitFor({ timeout: 30000 });
  const overview = await api(URLS.main, 'GET', '/api/v1/owner/overview', undefined, ho);
  check(overview.branches.length === 3, 'the panel shows the three branches');
  check(baisa(overview.total.salesToday) === overview.branches.reduce((s, b) => s + baisa(b.salesToday), 0), `today's sales ${overview.total.salesToday} are the sum of the branches`);
  check(overview.total.invoicesToday === 10, `ten invoices today across the branches (${overview.total.invoicesToday})`);
  await office.locator('[data-kpi="salesToday"] .kpi-value').filter({ hasText: Number(overview.total.salesToday).toFixed(3) }).waitFor();
  await shot(office, 'owner-control-panel', { full: true });

  step('3. the consolidated sales summary equals the sum of the branches, each with its "data as of"; Excel and PDF');
  const all = await report(URLS.main, ho, 'sales-summary');
  let sum = 0;
  for (const name of ['main', 'b02', 'b03']) sum += baisa((await report(URLS.main, ho, 'sales-summary', { branchId: branch[name].id })).totals.net);
  check(baisa(all.totals.net) === sum, `consolidated ${all.totals.net} = the sum of the branch reports`);
  check(asOfOf(all, 'B01').live && !asOfOf(all, 'B02').live && asOfOf(all, 'B02').asOf, 'head office\'s branch is live; Sohar carries the time head office holds its records up to');
  await nav(office, 'Reports');
  await office.getByRole('link', { name: /^Sales summary/ }).click();
  await office.getByRole('heading', { name: 'Sales summary' }).waitFor();
  await office.locator('[data-total="net"]').filter({ hasText: Number(all.totals.net).toFixed(3) }).waitFor();
  await office.locator('.asof .chip.live', { hasText: 'B01' }).waitFor();
  await shot(office, 'consolidated-sales-summary', { full: true });
  for (const [label, ext, magic] of [['Excel', '.xlsx', 'PK'], ['PDF', '.pdf', '%PDF']]) {
    const [download] = await Promise.all([office.waitForEvent('download'), office.getByRole('button', { name: label, exact: true }).click()]);
    const saved = path.join(WORK, download.suggestedFilename());
    await download.saveAs(saved);
    check(download.suggestedFilename().endsWith(ext) && fs.readFileSync(saved).subarray(0, magic.length).toString('latin1') === magic, `${label} downloaded: ${download.suggestedFilename()}`);
  }
  const audited = await api(URLS.main, 'GET', '/api/v1/audit?limit=20', undefined, ho);
  check(audited.filter((a) => a.action === 'report.exported').length >= 2, 'both exports are in the audit log');
  await office.getByRole('button', { name: /^B02 Sohar/ }).click();
  await until('drilling into a branch shows that branch only', async () =>
    (await office.locator('.asof .chip').count()) === 1 && (await office.locator('.asof .chip', { hasText: 'B02' }).count()) === 1, 20000);
  await shot(office, 'drill-down-sohar');

  step('4. Nizwa\'s server stops; Sohar sells on; head office keeps Nizwa at its earlier time until it is back');
  await stop('b03');
  await sleep(2000);
  const nizwaBefore = asOfOf(await report(URLS.main, ho, 'sales-summary'), 'B03').asOf;
  await sell(URLS.b02, pos.b02, [{ variantId: branch.b02.cable, qty: 4 }], 14);
  const soharOwn = await report(URLS.b02, branch.b02.t, 'sales-summary', { branchId: branch.b02.id });
  await until('head office has Sohar\'s new sale', async () => baisa((await report(URLS.main, ho, 'sales-summary', { branchId: branch.b02.id })).totals.net) === baisa(soharOwn.totals.net));
  await sleep(4000);
  const during = await report(URLS.main, ho, 'sales-summary');
  check(asOfOf(during, 'B03').asOf === nizwaBefore, `Nizwa stays as of ${nizwaBefore} while its server is off`);
  check(Date.parse(asOfOf(during, 'B02').asOf) > Date.parse(nizwaBefore), 'Sohar\'s time has moved on past Nizwa\'s');
  await office.goto(URLS.main + '/app/reports?r=sales-by-category');
  await office.getByRole('heading', { name: 'Sales by category' }).waitFor();
  await office.locator('.asof .chip', { hasText: 'B03' }).waitFor();
  await shot(office, 'nizwa-off-earlier-time', { full: true });
  start('b03');
  await ready(URLS.b03);
  await until('Nizwa is back and its time moves on', async () => Date.parse(asOfOf(await report(URLS.main, ho, 'sales-summary'), 'B03').asOf) > Date.parse(nizwaBefore), 60000);

  step('5. at Sohar, its own server\'s reports: its branch only, live');
  await signIn(sohar, URLS.b02);
  await nav(sohar, 'Reports');
  await sohar.getByRole('link', { name: /^Sales summary/ }).click();
  await sohar.locator('.asof .chip.live', { hasText: 'B02' }).waitFor();
  check((await sohar.locator('.asof .chip').count()) === 1, 'Sohar\'s server reports Sohar only, live');
  await sohar.locator('[data-total="net"]').filter({ hasText: Number(soharOwn.totals.net).toFixed(3) }).waitFor();
  await shot(sohar, 'sohar-own-report', { full: true });

  step('6. the reports in Arabic');
  await office.goto(URLS.main + '/app/reports?r=sales-by-category');
  await office.getByRole('button', { name: 'العربية' }).click();
  await office.getByRole('heading', { name: 'المبيعات حسب الفئة' }).waitFor();
  await office.getByRole('columnheader', { name: 'الفئة' }).waitFor();
  await shot(office, 'reports-ar', { full: true });
  await office.goto(URLS.main + '/app');
  await office.getByRole('heading', { name: 'لوحة تحكم المالك' }).waitFor();
  await shot(office, 'owner-control-panel-ar', { full: true });
  const check13 = await api(URLS.main, 'GET', '/api/v1/reports/check', undefined, ho);
  check(check13.differences.length === 0, 'head office\'s report figures match its documents');
  if (pageErrors.length) throw new Error(`browser errors: ${pageErrors.join(' | ')}`);
  console.log('E2E PHASE 13: ALL STEPS PASSED');
} catch (e) {
  for (const [p, name] of [[office, 'office'], [sohar, 'sohar']]) await shot(p, `FAILED-${name}`).catch(() => undefined);
  console.error(`E2E PHASE 13 FAILED: ${e instanceof Error ? e.message : e}`);
  process.exitCode = 1;
} finally {
  await browser.close().catch(() => undefined);
  await stop('b03'); await stop('b02'); await stop('main');
}
