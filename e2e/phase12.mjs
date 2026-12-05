// Phase 12 exit gate in a real browser against three real KITE servers - head office (role main), Sohar (B02) and Nizwa (B03)
// branch servers - each on its own PostgreSQL database, talking over the branch link with their own certificates, plus the
// Nextdab stub. The script starts the servers itself so it can stop head office in the middle:
//   1. both branch servers join; head office's catalog and settings reach them by synchronisation; the Sync page lists them
//   2. Sohar sends ten cables and a phone to Nizwa in the browser; it reaches Nizwa through head office
//   3. Nizwa receives nine cables and the phone and says nothing more is coming; it writes off the cable it broke; Sohar sees
//      the receipt and the write-off and the transfer closes at both ends; the books of both branches at head office are theirs
//   4. the same customer is registered at both branches; head office proposes the merge and the owner merges them
//   5. head office is stopped; Sohar keeps working and carries its events to head office in a .kitesync file
// Every state is checked through the API of the server concerned, not only on screen. Screenshots go to SHOTS_DIR.
//
//   KITE_HOST_DIR   src/server/Kite.Host (the built server and its web app)
//   MAIN_PG / B02_PG / B03_PG   "Host=..;Port=..;Database=.."
//   STUB_URL        the Nextdab stub (http://127.0.0.1:8799)       STUB_KEY_FILE   the stub's public key
//   WORK_DIR        data folders and server logs                    SHOTS_DIR       screenshots
import { chromium } from 'playwright-core';
import { spawn } from 'node:child_process';
import fs from 'node:fs';
import path from 'node:path';

const HOST_DIR = path.resolve(process.env.KITE_HOST_DIR ?? '../src/server/Kite.Host');
const WORK = path.resolve(process.env.WORK_DIR ?? '/tmp/e2e12');
const STUB = process.env.STUB_URL ?? 'http://127.0.0.1:8799';
const STUB_KEY = fs.readFileSync(process.env.STUB_KEY_FILE ?? path.join(WORK, 'stub-key.txt'), 'utf8').trim();
const PG = { main: process.env.MAIN_PG ?? 'Host=localhost;Port=5432;Database=kite_main', b02: process.env.B02_PG ?? 'Host=localhost;Port=5432;Database=kite_b02', b03: process.env.B03_PG ?? 'Host=localhost;Port=5432;Database=kite_b03' };
const URLS = { main: 'http://localhost:5080', b02: 'http://localhost:5081', b03: 'http://localhost:5082' };
const shots = process.env.SHOTS_DIR ?? path.join(WORK, 'shots');
const OWNER_PW = 'Muscat-Ruwi-2026!';
const PHONE = '354670112345733';
fs.mkdirSync(shots, { recursive: true });

const step = (s) => console.log(`- ${s}`);
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const check = (ok, what) => { if (!ok) throw new Error(what); console.log(`  ok: ${what}`); };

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
const token = async (base) => (await api(base, 'POST', '/api/v1/auth/login', { username: 'owner', password: OWNER_PW })).accessToken;
async function until(what, checkFn, ms = 90000) {
  const end = Date.now() + ms;
  for (;;) {
    try { if (await checkFn()) { console.log(`  ok: ${what}`); return; } } catch { /* not yet */ }
    if (Date.now() > end) throw new Error(`timed out waiting for: ${what}`);
    await sleep(1000);
  }
}
/** A branch's stock as a server holds it: item, quantity and value, in a fixed order. */
const stockOf = async (base, t, branchId) =>
  JSON.stringify((await api(base, 'GET', `/api/v1/inventory/balances?branchId=${branchId}`, undefined, t)).map((r) => `${r.sku}:${Number(r.qty)}:${Number(r.value).toFixed(3)}`).sort());

// ---- the browser ---------------------------------------------------------------------------------------------------
const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH ?? '/usr/bin/google-chrome', args: ['--no-sandbox'] });
const ctx = () => browser.newContext({ viewport: { width: 1366, height: 900 }, acceptDownloads: true });
const office = await (await ctx()).newPage();
const sohar = await (await ctx()).newPage();
const nizwa = await (await ctx()).newPage();
const pageErrors = [];
for (const p of [office, sohar, nizwa]) p.on('pageerror', (e) => pageErrors.push(e.message));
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
  await api(URLS.main, 'POST', '/api/v1/setup', {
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

  step('1. Sohar (B02) and Nizwa (B03) join head office with one-time tokens');
  const branch = {};
  for (const [name, c, en, ar, pc] of [['b02', 'B02', 'Sohar', 'صحار', 'SOHAR-PC'], ['b03', 'B03', 'Nizwa', 'نزوى', 'NIZWA-PC']]) {
    const b = await api(URLS.main, 'POST', '/api/v1/branches', { code: c, nameEn: en, nameAr: ar }, ho);
    const reg = await api(URLS.main, 'POST', `/api/v1/branches/${b.id}/registration-tokens`, undefined, ho);
    const inspect = await api(URLS[name], 'POST', '/api/v1/setup/join/inspect', { mainUrl: 'https://localhost:5443', setupCode: code(name) });
    check(inspect.fingerprintCode === reg.fingerprintCode, `${c} sees head office's security code`);
    await api(URLS[name], 'POST', '/api/v1/setup/join', { mainUrl: 'https://localhost:5443', setupCode: code(name), token: reg.token, confirmedFingerprint: inspect.fingerprint, serverName: pc });
    branch[name] = { id: b.id, code: c, t: await token(URLS[name]) };
  }
  const { b02, b03 } = branch;
  const item = async (base, t, q, b) => (await api(base, 'GET', `/api/v1/pos/items?q=${q}&branchId=${b}`, undefined, t))[0];
  for (const [name, b] of [['b02', b02], ['b03', b03]]) await until(`head office's catalog reached ${b.code}`, async () => (await item(URLS[name], b.t, 'CBL-C1', b.id))?.sku === 'CBL-C1');
  const refused = await fetch(URLS.b02 + '/api/v1/catalog/products', { method: 'POST', headers: { 'Content-Type': 'application/json', Authorization: `Bearer ${b02.t}` }, body: JSON.stringify({ nameEn: 'x' }) });
  check(refused.status === 409 && (await refused.text()).includes('SYN-005'), 'a branch server refuses to edit head-office data (SYN-005)');
  const cable = await item(URLS.b02, b02.t, 'CBL-C1', b02.id);
  const iphone = await item(URLS.b02, b02.t, 'IP13', b02.id);
  await api(URLS.b02, 'POST', '/api/v1/inventory/adjustments', { branchId: b02.id, kind: 'opening', note: 'opening stock', lines: [{ variantId: cable.variantId, qty: 40, unitCost: 1.2, reasonCode: 'opening' }] }, b02.t);
  await api(URLS.b02, 'POST', '/api/v1/inventory/adjustments', { branchId: b02.id, kind: 'opening', note: 'phones', lines: [{ variantId: iphone.variantId, qty: 1, reasonCode: 'opening', units: [{ imei1: PHONE, unitCost: 180, condition: 'brand_new', status: 'in_stock' }] }] }, b02.t);
  await until('Sohar\'s opening stock reached head office', async () => (await api(URLS.main, 'GET', `/api/v1/inventory/balances?branchId=${b02.id}`, undefined, ho)).some((r) => r.variantId === cable.variantId && Number(r.qty) === 40));
  await signIn(office, URLS.main);
  await nav(office, 'Synchronisation');
  await office.getByText('SOHAR-PC').waitFor();
  await office.getByText('NIZWA-PC').waitFor();
  await until('both branch servers show as connected', async () => {
    await office.reload();
    await office.getByText('NIZWA-PC', { exact: false }).waitFor();
    return (await office.locator('.badge', { hasText: /^Connected$/ }).count()) === 2;
  }, 60000);
  await shot(office, 'head-office-sync-branch-servers', { full: true });

  step('2. Sohar sends ten cables and the iPhone to Nizwa');
  await signIn(sohar, URLS.b02);
  await nav(sohar, 'Transfers');
  await sohar.getByRole('button', { name: 'Send stock' }).click();
  const send = sohar.getByRole('dialog', { name: 'Send stock' });
  await send.getByLabel('To').selectOption({ label: 'B03 · Nizwa' });
  await send.getByLabel('Find an item').fill('CBL');
  await send.locator('.picker-item', { hasText: 'USB-C cable 1m' }).click();
  await send.getByLabel('Quantity').fill('10');
  await send.getByLabel(/Scan a phone/).fill(PHONE);
  await send.getByLabel(/Scan a phone/).press('Enter');
  await shot(sohar, 'sohar-send-stock');
  await send.getByRole('button', { name: 'Send', exact: true }).click();
  await sohar.getByRole('heading', { name: /^Transfer TR-B02-/ }).waitFor({ timeout: 20000 });
  await sohar.getByText('On the way').first().waitFor();
  await shot(sohar, 'sohar-transfer-on-the-way', { full: true });
  const sent = (await api(URLS.b02, 'GET', '/api/v1/transfers?direction=out', undefined, b02.t))[0];
  check(Number(sent.totalCost) === 192, `the transfer is valued at cost: 10 × 1.200 + 180.000 = ${sent.totalCost}`);
  await until('the transfer reached Nizwa through head office', async () => (await api(URLS.b03, 'GET', '/api/v1/transfers?direction=in', undefined, b03.t)).some((r) => r.id === sent.id));

  step('3. Nizwa receives nine cables and the phone, says nothing more is coming, and writes off the cable it broke');
  await signIn(nizwa, URLS.b03);
  await nav(nizwa, 'Transfers');
  await nizwa.getByRole('link', { name: sent.number }).click();
  await nizwa.getByRole('button', { name: 'Receive' }).click();
  const rcv = nizwa.getByRole('dialog', { name: 'Receive' });
  await rcv.getByLabel('Arrived', { exact: true }).fill('9');
  await rcv.getByLabel('Scan each phone that arrived').fill(PHONE);
  await rcv.getByLabel('Scan each phone that arrived').press('Enter');
  await shot(nizwa, 'nizwa-receive');
  await rcv.getByRole('button', { name: 'Receive' }).click();
  await nizwa.getByText('Short', { exact: true }).first().waitFor({ timeout: 20000 });
  await nizwa.getByRole('button', { name: 'Damaged here (receiver)' }).click();
  const wo = nizwa.getByRole('dialog', { name: 'Damaged here (receiver)' });
  await wo.getByLabel('Reason').fill('Cable cut while unpacking');
  await wo.getByRole('button', { name: 'Write off' }).click();
  await nizwa.getByText('Written off.').waitFor();
  await shot(nizwa, 'nizwa-received-and-written-off', { full: true });
  const phoneAtNizwa = await api(URLS.b03, 'GET', `/api/v1/devices/lookup/${PHONE}`, undefined, b03.t);
  check((await api(URLS.b03, 'GET', `/api/v1/devices/${phoneAtNizwa.id}`, undefined, b03.t)).unit.status === 'in_stock', 'the iPhone is in stock at Nizwa');
  await until('Sohar sees the receipt and the transfer closes there', async () => (await api(URLS.b02, 'GET', `/api/v1/transfers/${sent.id}`, undefined, b02.t)).transfer.status === 'closed');
  await until('it is closed at Nizwa too', async () => (await api(URLS.b03, 'GET', `/api/v1/transfers/${sent.id}`, undefined, b03.t)).transfer.status === 'closed');
  await sohar.reload();
  await sohar.getByText('Closed', { exact: true }).first().waitFor();
  await shot(sohar, 'sohar-transfer-closed', { full: true });
  await until('head office holds both branches\' stock as they have it', async () => {
    for (const [name, b] of [['b02', b02], ['b03', b03]]) if ((await stockOf(URLS[name], b.t, b.id)) !== (await stockOf(URLS.main, ho, b.id))) return false;
    return true;
  });
  check((await stockOf(URLS.b03, b03.t, b03.id)).includes('CBL-C1:9:10.800'), 'Nizwa holds the nine cables at Sohar\'s cost');
  await nav(office, 'Transfers');
  await office.getByRole('tab', { name: 'Sent' }).click();
  await office.getByRole('link', { name: sent.number }).waitFor();
  await shot(office, 'head-office-transfers');

  step('4. the same customer is registered at both branches; head office merges them');
  await api(URLS.b02, 'POST', '/api/v1/customers', { nameEn: 'Hamed Al Busaidi', phone: '+96892223344' }, b02.t);
  await api(URLS.b03, 'POST', '/api/v1/customers', { nameEn: 'Hamed Albusaidi', phone: '+96892223344' }, b03.t);
  await until('head office proposes the merge', async () => (await api(URLS.main, 'GET', '/api/v1/sync/conflicts?status=open&kind=customer_duplicate', undefined, ho)).length === 1);
  await nav(office, 'Synchronisation');
  await office.getByRole('button', { name: 'Merge' }).click();
  const merge = office.getByRole('dialog', { name: 'Merge' });
  await merge.getByLabel('Note (optional)').fill('Same customer, two spellings');
  await shot(office, 'head-office-merge-customers');
  await merge.getByRole('button', { name: 'Yes' }).click();
  await office.getByText('The customers were merged.').waitFor();
  // The customer that reached head office second is the one merged; its branch stops listing it.
  await until('the merge reaches the branch that registered the second one', async () =>
    (await api(URLS.b02, 'GET', '/api/v1/customers?q=Hamed', undefined, b02.t)).length + (await api(URLS.b03, 'GET', '/api/v1/customers?q=Hamed', undefined, b03.t)).length === 1);

  step('5. head office is stopped; Sohar keeps working and takes its events to head office in a .kitesync file');
  await stop('main');
  await api(URLS.b02, 'POST', '/api/v1/inventory/adjustments', { branchId: b02.id, kind: 'opening', note: 'found in the back store', lines: [{ variantId: cable.variantId, qty: 5, unitCost: 1.2, reasonCode: 'opening' }] }, b02.t);
  await nav(sohar, 'Synchronisation');
  await until('Sohar notices head office is gone', async () => {
    await sohar.reload();
    await sohar.getByRole('heading', { name: 'Link with head office' }).waitFor();
    return (await sohar.locator('.badge', { hasText: /^Not connected$/ }).count()) === 1 && (await sohar.getByText(/Last attempt failed/).count()) === 1;
  }, 60000);
  await shot(sohar, 'sohar-sync-head-office-down', { full: true });
  const [download] = await Promise.all([sohar.waitForEvent('download'), sohar.getByRole('button', { name: 'Make a file for head office' }).click()]);
  const kitesync = path.join(WORK, download.suggestedFilename());
  await download.saveAs(kitesync);
  check(download.suggestedFilename().endsWith('.kitesync') && fs.statSync(kitesync).size > 100, `Sohar made ${download.suggestedFilename()}`);
  check(!fs.readFileSync(kitesync, 'utf8').includes('back store'), 'the file is encrypted: its contents cannot be read on the way');
  await stop('b02');   // the link stays down for Sohar: the file is the only way its events reach head office
  start('main');
  await ready(URLS.main);
  const ho2 = await token(URLS.main);
  // The owner's session at head office survives the restart (sessions are kept in the database).
  await office.goto(URLS.main + '/app/sync');
  await office.getByRole('heading', { name: 'Synchronisation' }).waitFor({ timeout: 30000 });
  await office.getByLabel('Choose a .kitesync file').setInputFiles(kitesync);
  await office.getByRole('button', { name: 'Load the file' }).click();
  await office.getByText(/events loaded from B02\./).waitFor({ timeout: 30000 });
  await shot(office, 'head-office-loads-kitesync');
  await until('Sohar\'s stock found while head office was down is at head office', async () => (await api(URLS.main, 'GET', `/api/v1/inventory/balances?branchId=${b02.id}`, undefined, ho2)).some((r) => r.variantId === cable.variantId && Number(r.qty) === 35));
  await office.getByLabel('Choose a .kitesync file').setInputFiles(kitesync);
  await office.getByRole('button', { name: 'Load the file' }).click();
  await office.getByText('Everything in this file was already here.').waitFor();
  check((await api(URLS.main, 'GET', '/api/v1/sync/events?status=failed', undefined, ho2)).length === 0, 'no event failed at head office');
  await office.getByRole('button', { name: 'العربية' }).click();
  await office.getByRole('heading', { name: 'المزامنة', exact: true }).waitFor();
  await shot(office, 'head-office-sync-ar', { full: true });
  if (pageErrors.length) throw new Error(`browser errors: ${pageErrors.join(' | ')}`);
  console.log('E2E PHASE 12: ALL STEPS PASSED');
} catch (e) {
  for (const [p, name] of [[office, 'office'], [sohar, 'sohar'], [nizwa, 'nizwa']]) await shot(p, `FAILED-${name}`).catch(() => undefined);
  console.error(`E2E PHASE 12 FAILED: ${e instanceof Error ? e.message : e}`);
  process.exitCode = 1;
} finally {
  await browser.close().catch(() => undefined);
  await stop('b03'); await stop('b02'); await stop('main');
}
