// 0.13.1 in a real browser: KITE moves to a new PC by restoring a backup, with its licence, and the old PC stops.
// Two real KITE servers on their own PostgreSQL databases ("the old PC" and "the new PC") and the Nextdab stub (which answers the
// KITE MOBILE ERP check-in as Nextdab Admin 5.61 does):
//   1. the old PC is set up (licence from Nextdab, a product, a till, sales, two-step sign-in for the owner) and checks in
//   2. it makes a daily backup, which now holds the server's keys, and the owner reads the printed recovery key
//   3. the new PC's first screen: "Restore from a backup" with the setup code, the .kbak file and the recovery key
//   4. the owner signs in on the new PC with the same password and authenticator; everything is there, the licence too
//   5. the new PC checks in: Nextdab moves the installation to the new PC's key; the Servers page says so
//   6. the old PC checks in, is refused as moved and stops: its first screen says KITE moved (English and Arabic); nothing
//      signs in there any more
// Every figure is checked through the API of the server concerned, not only on screen. Screenshots go to SHOTS_DIR.
//
//   KITE_HOST_DIR   src/server/Kite.Host (the built server and its web app)       PGBIN   PostgreSQL bin folder (pg_dump, pg_restore)
//   OLD_PG / NEW_PG "Host=..;Port=..;Database=.."                                   STUB_URL / STUB_KEY_FILE   the Nextdab stub
//   WORK_DIR        data folders, backups and server logs                           SHOTS_DIR  screenshots
import { chromium } from 'playwright-core';
import { spawn } from 'node:child_process';
import { createHmac, randomBytes, randomUUID } from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';

const HOST_DIR = path.resolve(process.env.KITE_HOST_DIR ?? '../src/server/Kite.Host');
const WORK = path.resolve(process.env.WORK_DIR ?? '/tmp/e2e-move');
const STUB = process.env.STUB_URL ?? 'http://127.0.0.1:8799';
const STUB_KEY = fs.readFileSync(process.env.STUB_KEY_FILE ?? path.join(WORK, 'stub-key.txt'), 'utf8').trim();
const PGBIN = process.env.PGBIN ?? '/usr/lib/postgresql/17/bin';
const PG = { old: process.env.OLD_PG ?? 'Host=localhost;Port=5432;Database=kite_old', new: process.env.NEW_PG ?? 'Host=localhost;Port=5432;Database=kite_new' };
const URLS = { old: 'http://localhost:5080', new: 'http://localhost:5082' };
const shots = process.env.SHOTS_DIR ?? path.join(WORK, 'shots');
const OWNER_PW = 'Muscat-Ruwi-2026!';
fs.mkdirSync(shots, { recursive: true });

const step = (s) => console.log(`- ${s}`);
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
const check = (ok, what) => { if (!ok) throw new Error(what); console.log(`  ok: ${what}`); };

// ---- the two PCs ---------------------------------------------------------------------------------------------------
const servers = {};
function start(name) {
  const env = {
    ...process.env, ASPNETCORE_ENVIRONMENT: 'Development',   // only so the stub's test licence key is accepted
    ASPNETCORE_URLS: URLS[name],
    ConnectionStrings__App: `${PG[name]};Username=kite_app;Password=e2e-app`,
    ConnectionStrings__Migrator: `${PG[name]};Username=kite_migrator;Password=e2e-migrator`,
    ConnectionStrings__Backup: `${PG[name]};Username=kite_backup;Password=e2e-backup`,
    Kite__DataDir: path.join(WORK, `${name}-data`), Kite__Licensing__DevPublicKey: STUB_KEY, Kite__Licensing__ControlUrl: STUB,
    Kite__Backup__PgBin: PGBIN, Kite__Backup__Folder: path.join(WORK, `${name}-backups`),
    Kite__Sync__Port: '0', Kite__WhatsApp__WebhookPort: '0',
  };
  const log = fs.openSync(path.join(WORK, `${name}.log`), 'a');
  servers[name] = spawn('dotnet', ['bin/Release/net10.0/Kite.Host.dll'], { cwd: HOST_DIR, env, stdio: ['ignore', log, log] });
}
async function ready(base, ms = 120000) {
  const end = Date.now() + ms;
  while (Date.now() < end) { try { if ((await fetch(base + '/health/ready')).ok) return; } catch { /* starting */ } await sleep(1000); }
  throw new Error(`${base} did not become ready`);
}
async function raw(base, method, p, body, token) {
  return fetch(base + p, { method, headers: { 'Content-Type': 'application/json', ...(token ? { Authorization: `Bearer ${token}` } : {}) }, body: body === undefined ? undefined : JSON.stringify(body) });
}
async function api(base, method, p, body, token) {
  const r = await raw(base, method, p, body, token);
  const text = await r.text();
  if (!r.ok) throw new Error(`${method} ${base}${p}: ${r.status} ${text}`);
  return text ? JSON.parse(text) : null;
}
async function until(what, checkFn, ms = 90000) {
  const end = Date.now() + ms;
  for (;;) {
    try { if (await checkFn()) { console.log(`  ok: ${what}`); return; } } catch { /* not yet */ }
    if (Date.now() > end) throw new Error(`timed out waiting for: ${what}`);
    await sleep(1000);
  }
}
// RFC 6238 (SHA-1, 30 s, 6 digits): the owner's authenticator.
const b32 = (s) => { const a = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567'; let bits = ''; for (const c of s.replace(/=+$/, '')) bits += a.indexOf(c).toString(2).padStart(5, '0'); return Buffer.from(bits.match(/.{8}/g).map((b) => parseInt(b, 2))); };
const totp = (secret, step) => { const c = Buffer.alloc(8); c.writeBigUInt64BE(BigInt(step)); const h = createHmac('sha1', b32(secret)).update(c).digest(); const o = h[19] & 15; return String(((h.readUInt32BE(o) & 0x7fffffff) % 1e6)).padStart(6, '0'); };
const nowStep = () => Math.floor(Date.now() / 30000);

// ---- the browser ---------------------------------------------------------------------------------------------------
const browser = await chromium.launch({ executablePath: process.env.CHROME_PATH ?? '/usr/bin/google-chrome', args: ['--no-sandbox'] });
const ctx = () => browser.newContext({ viewport: { width: 1366, height: 900 } });
const page = await (await ctx()).newPage();
const pageErrors = [];
page.on('pageerror', (e) => pageErrors.push(e.message));
let n = 0;
const shot = async (p, name, opts = {}) => { n += 1; const f = path.join(shots, `${String(n).padStart(2, '0')}-${name}.jpg`); await p.waitForTimeout(400); await p.screenshot({ path: f, type: 'jpeg', quality: 74, fullPage: opts.full ?? false }); console.log(`  screenshot ${f}`); };

try {
  fs.mkdirSync(WORK, { recursive: true });
  step('1. the old PC: set up with a licence from Nextdab, a product, a till and three sales; two-step sign-in for the owner');
  start('old'); start('new');
  await Promise.all([ready(URLS.old), ready(URLS.new)]);
  const code = (name) => fs.readFileSync(path.join(WORK, `${name}-data`, 'setup-code.txt'), 'utf8').trim();
  const setup = await api(URLS.old, 'POST', '/api/v1/setup', {
    setupCode: code('old'), serverRole: 'combined',
    business: { legalNameEn: 'Al Noor Mobiles LLC', legalNameAr: 'شركة النور للهواتف', tradeNameEn: 'Al Noor Mobiles', tradeNameAr: 'النور للهواتف', vatNumber: 'OM1100223344', fiscalYearStartMonth: 1, pricesIncludeTax: true },
    headOffice: { code: 'B01', nameEn: 'Muscat - Ruwi', nameAr: 'مسقط - روي' },
    owner: { username: 'owner', displayNameEn: 'Salim Al Harthy', displayNameAr: 'سالم الحارثي', password: OWNER_PW, preferredLanguage: 'en' },
  });
  let t = (await api(URLS.old, 'POST', '/api/v1/auth/login', { username: 'owner', password: OWNER_PW })).accessToken;
  const mid = setup.installationId;
  const { file: licFile } = await (await fetch(STUB + '/stub/licence', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ mid, customer: 'Al Noor Mobiles LLC', kind: 'subscription', validUntil: new Date(Date.now() + 365 * 864e5).toISOString().slice(0, 10), branches: 3, terminals: 10, graceDays: 30 }) })).json();
  await api(URLS.old, 'POST', '/api/v1/licence/import', { fileText: licFile }, t);
  const vat = (await api(URLS.old, 'GET', '/api/v1/tax/codes', undefined, t)).find((c) => c.code === 'VAT-STD').id;
  await api(URLS.old, 'POST', '/api/v1/catalog/products', { nameEn: 'USB-C cable 1m', nameAr: 'كابل USB-C متر', productType: 'accessory', tracking: 'none', taxCodeId: vat, defaultWarrantyDays: 30, variants: [{ sku: 'CBL-C1', barcodes: ['6291000000201'], price: 3.5 }] }, t);
  const cable = (await api(URLS.old, 'GET', `/api/v1/pos/items?q=CBL-C1&branchId=${setup.branchId}`, undefined, t))[0];
  await api(URLS.old, 'POST', '/api/v1/inventory/adjustments', { branchId: setup.branchId, kind: 'opening', note: 'opening stock', lines: [{ variantId: cable.variantId, qty: 40, unitCost: 1.2, reasonCode: 'opening' }] }, t);
  const deviceKey = randomBytes(32).toString('base64url');
  const term = (await api(URLS.old, 'POST', '/api/v1/terminals', { branchId: setup.branchId, code: 'T1', name: 'Till T1', kind: 'browser', deviceKey }, t)).id;
  await api(URLS.old, 'POST', `/api/v1/terminals/${term}/approve`, { emergencyEnabled: false }, t);
  const pos = (await api(URLS.old, 'POST', '/api/v1/auth/login', { username: 'owner', password: OWNER_PW, terminalId: term, deviceKey })).accessToken;
  await api(URLS.old, 'POST', '/api/v1/pos/shifts', { openingFloat: 20 }, pos);
  for (let i = 0; i < 3; i++) await api(URLS.old, 'POST', `/api/v1/sales/${randomUUID()}/complete`, { lines: [{ variantId: cable.variantId, qty: 1 }], payments: [{ method: 'cash', amount: 3.5, tendered: null }] }, pos);
  const secret = (await api(URLS.old, 'POST', '/api/v1/auth/2fa/setup', undefined, t)).secret;
  await api(URLS.old, 'POST', '/api/v1/auth/2fa/enable', { code: totp(secret, nowStep()) }, t);
  await api(URLS.old, 'POST', '/api/v1/licence/checkin', undefined, t);
  await until('the old PC checked in with Nextdab', async () => (await (await fetch(STUB + '/stub/state')).json()).keys[mid]);
  const oldLicence = await api(URLS.old, 'GET', '/api/v1/licence', undefined, t);
  const oldSales = (await api(URLS.old, 'GET', `/api/v1/reports/sales-summary`, undefined, t)).totals;

  step('2. the old PC makes a daily backup (it holds the server\'s keys); the owner reads the printed recovery key');
  const before = new Set((await api(URLS.old, 'GET', '/api/v1/backups', undefined, t)).runs.map((r) => r.id));
  await api(URLS.old, 'POST', '/api/v1/backups/run', { kind: 'logical' }, t);
  let backups, run;
  await until('the daily backup asked for now succeeded', async () => {
    backups = await api(URLS.old, 'GET', '/api/v1/backups', undefined, t);
    run = backups.runs.find((r) => r.kind === 'logical' && r.status === 'succeeded' && !before.has(r.id) && r.trigger === 'manual');
    return run;
  }, 300000);
  const kbak = path.join(backups.folder, run.fileName);
  check(fs.existsSync(kbak), `the backup file is ${path.basename(kbak)} (${fs.statSync(kbak).size} bytes)`);
  const recoveryKey = (await api(URLS.old, 'POST', '/api/v1/backups/recovery-key', { password: OWNER_PW }, t)).recoveryKey;

  step('3. the new PC\'s first screen: Restore from a backup');
  await page.goto(URLS.new + '/setup');
  await page.getByRole('button', { name: /Restore from a backup/ }).click();
  await page.getByRole('heading', { name: 'Restore a backup on this PC' }).waitFor();
  await page.getByLabel(/Setup code/).fill(code('new'));
  await page.setInputFiles('#restore-file', kbak);
  await page.getByLabel(/Recovery key/).fill(recoveryKey);
  await shot(page, 'restore-from-a-backup');
  await page.getByRole('button', { name: 'Restore', exact: true }).click();
  await page.getByRole('heading', { name: 'KITE is now on this PC' }).waitFor({ timeout: 300000 });
  const done = page.getByTestId('restored');
  await done.getByText('Al Noor Mobiles LLC').waitFor();
  await done.getByText(/The old PC stops at its next contact with Nextdab/).waitFor();
  await shot(page, 'restored', { full: true });

  step('4. the owner signs in on the new PC with the same password and authenticator: everything is there, the licence too');
  await page.getByRole('link', { name: 'Sign in' }).click();
  await page.locator('input[autocomplete="username"]').fill('owner');
  await page.locator('input[autocomplete="current-password"]').fill(OWNER_PW);
  await page.locator('form button[type="submit"]').click();
  await page.locator('input[autocomplete="one-time-code"]').waitFor({ timeout: 30000 });
  const used = nowStep() + 1;   // one step of clock drift is allowed; each step's code works once (replay protection)
  await page.locator('input[autocomplete="one-time-code"]').fill(totp(secret, used));
  await page.locator('form button[type="submit"]').click();
  await page.getByRole('heading', { name: /^Welcome, / }).waitFor({ timeout: 30000 });
  const login = await api(URLS.new, 'POST', '/api/v1/auth/login', { username: 'owner', password: OWNER_PW });
  check(login.mfaRequired === true, 'two-step sign-in moved with the owner');
  while (nowStep() < used) await sleep(1000);   // the next unused step comes within the allowed drift
  await api(URLS.new, 'POST', '/api/v1/auth/mfa', { code: totp(secret, used + 1) }, login.accessToken);
  const nt = login.accessToken;
  const newLicence = await api(URLS.new, 'GET', '/api/v1/licence', undefined, nt);
  check(newLicence.installationId === mid && newLicence.terms.id === oldLicence.terms.id && newLicence.state === 'active', `the same installation ID ${mid} and licence ${newLicence.terms.id}, active`);
  const newSales = (await api(URLS.new, 'GET', `/api/v1/reports/sales-summary`, undefined, nt)).totals;
  check(newSales.net === oldSales.net && newSales.invoices === 3, `the three sales are here (${newSales.invoices} invoices, net ${newSales.net})`);
  check((await api(URLS.new, 'POST', '/api/v1/audit/verify', undefined, nt)).ok, 'the audit chain is intact');

  step('5. the new PC checks in: Nextdab moves the installation to it; the Servers page says so');
  await api(URLS.new, 'POST', '/api/v1/licence/checkin', undefined, nt);
  await until('Nextdab confirmed the move', async () => (await api(URLS.new, 'GET', '/api/v1/relocation', undefined, nt)).nextdab?.confirmedAt);
  check((await (await fetch(STUB + '/stub/state')).json()).moves[mid].length === 1, 'Nextdab keeps the old PC\'s key as moved');
  await page.goto(URLS.new + '/app/servers');
  await page.getByTestId('move-panel').getByText(/Nextdab confirmed the move/).waitFor({ timeout: 30000 });
  await shot(page, 'moved-to-this-pc', { full: true });

  step('6. the old PC checks in, is refused as moved and stops');
  await api(URLS.old, 'POST', '/api/v1/licence/checkin', undefined, t);
  await until('the old PC switched itself off', async () => (await api(URLS.old, 'GET', '/api/v1/setup/status')).moved?.reason === 'nextdab');
  const refused = await raw(URLS.old, 'POST', '/api/v1/auth/login', { username: 'owner', password: OWNER_PW });
  check(refused.status === 410 && (await refused.json()).code === 'SRV-010', 'nobody signs in on the old PC any more (410 SRV-010)');
  const till = await raw(URLS.old, 'POST', `/api/v1/sales/${randomUUID()}/complete`, { lines: [{ variantId: cable.variantId, qty: 1 }], payments: [{ method: 'cash', amount: 3.5 }] }, pos);
  check(till.status === 410, 'its till cannot sell (410)');
  const old = await (await ctx()).newPage();
  old.on('pageerror', (e) => pageErrors.push(e.message));
  await old.goto(URLS.old + '/login');
  await old.getByRole('heading', { name: 'This KITE was moved to another PC' }).waitFor({ timeout: 30000 });
  await shot(old, 'old-pc-moved');
  await old.getByRole('button', { name: 'العربية' }).click();
  await old.getByRole('heading', { name: 'نُقل كايت هذا إلى جهاز آخر' }).waitFor();
  await shot(old, 'old-pc-moved-arabic');

  step('7. the new PC sells and backs up; its backup holds the keys, under the same recovery key');
  await api(URLS.new, 'POST', '/api/v1/backups/run', { kind: 'logical' }, nt);
  await until('the new PC\'s first backup succeeded', async () => (await api(URLS.new, 'GET', '/api/v1/backups', undefined, nt)).runs.filter((r) => r.kind === 'logical' && r.status === 'succeeded').length >= 1);
  check((await api(URLS.new, 'POST', '/api/v1/backups/recovery-key', { password: OWNER_PW }, nt)).recoveryKey === recoveryKey, 'the printed recovery key is still the one for this installation');

  check(pageErrors.length === 0, `no script errors in the browser${pageErrors.length ? ': ' + pageErrors.join(' | ') : ''}`);
  console.log('\nThe move to a new PC passed.');
} finally {
  await browser.close();
  for (const p of Object.values(servers)) { try { p.kill('SIGTERM'); } catch { /* gone */ } }
}
