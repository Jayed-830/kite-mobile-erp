// In-memory Phase 13 reports and owner control panel for tests, `npm run dev:mock` and design review: the report catalogue with
// figures per branch that add up, head office's own branch live, one branch server as of a minute ago and one cut off for an hour,
// and the owner's alerts. The real server reads its read models and documents; this only has to look and add up like it.
import {
  ApiError, type BranchAsOfInfo, type OwnerAlert, type OwnerBranchKpi, type OwnerKpiKey, type ReportCell, type ReportColumn, type ReportGroup, type ReportInfo,
  type ReportParams, type ReportResult, type ReportsApi, type User, type Branch,
} from '@kite/api';

const problem = (status: number, code: string, title: string) => new ApiError({ status, code, title });
const delay = <T>(v: T): Promise<T> => new Promise((r) => setTimeout(() => r(v), 15));
const ago = (min: number) => new Date(Date.now() - min * 60000).toISOString();

export interface ReportsMockHooks {
  need: (perm?: string) => User;
  can: (perm: string) => boolean;
  branches: () => Branch[];
  branchId: string;
  moduleOn: (code: string) => boolean;
}

type Shape = 'branch' | 'category' | 'list';
interface Def { id: string; group: ReportGroup; en: string; ar: string; params: ReportParams; perm: string; module: string | null; shape: Shape; cols: ReportColumn[]; search?: boolean }

const col = (key: string, en: string, ar: string, kind: ReportColumn['kind'], total = kind === 'money' || kind === 'count' || kind === 'qty', arKey: string | null = null): ReportColumn =>
  ({ key, en, ar, kind, total, arKey });
const BRANCH = col('branch', 'Branch', 'الفرع', 'text', false, 'branchAr');
const NET = col('net', 'Sales (net)', 'المبيعات (صافي)', 'money');
const TAX = col('tax', 'VAT', 'الضريبة', 'money');
const COST = col('cost', 'Cost', 'التكلفة', 'money');
const PROFIT = col('profit', 'Gross profit', 'إجمالي الربح', 'money');
const MARGIN = col('margin', 'Margin', 'الهامش', 'percent', true);
const ITEM = col('item', 'Item', 'الصنف', 'text', false, 'itemAr');

const DEFS: Def[] = [
  { id: 'sales-summary', group: 'sales', en: 'Sales summary', ar: 'ملخص المبيعات', params: 'period', perm: 'POS.REPORTS.VIEW', module: 'sales', shape: 'branch',
    cols: [BRANCH, col('invoices', 'Invoices', 'الفواتير', 'count'), col('creditNotes', 'Credit notes', 'إشعارات دائن', 'count'), NET, TAX, col('gross', 'Sales with VAT', 'المبيعات مع الضريبة', 'money'), COST, PROFIT, MARGIN] },
  { id: 'sales-by-category', group: 'sales', en: 'Sales by category', ar: 'المبيعات حسب الفئة', params: 'period', perm: 'POS.REPORTS.VIEW', module: 'sales', shape: 'category',
    cols: [BRANCH, col('category', 'Category', 'الفئة', 'text', false, 'categoryAr'), col('qty', 'Quantity', 'الكمية', 'qty'), NET, TAX, COST, PROFIT, MARGIN] },
  { id: 'sales-by-day', group: 'sales', en: 'Sales by day', ar: 'المبيعات حسب اليوم', params: 'period', perm: 'POS.REPORTS.VIEW', module: 'sales', shape: 'branch',
    cols: [col('day', 'Day', 'اليوم', 'date', false), BRANCH, col('invoices', 'Invoices', 'الفواتير', 'count'), NET, TAX, PROFIT, MARGIN] },
  { id: 'new-phones', group: 'sales', en: 'New phones sold', ar: 'الهواتف الجديدة المباعة', params: 'period', perm: 'POS.REPORTS.VIEW', module: 'sales', shape: 'list',
    cols: [col('date', 'Date', 'التاريخ', 'date', false), BRANCH, col('number', 'Document', 'المستند', 'text', false), col('item', 'Phone', 'الهاتف', 'text', false, 'itemAr'), col('imei', 'IMEI / serial', 'IMEI / الرقم التسلسلي', 'text', false), col('qty', 'Quantity', 'الكمية', 'qty'), NET, TAX, COST, PROFIT] },
  { id: 'used-phones', group: 'sales', en: 'Used and refurbished phones sold', ar: 'الهواتف المستعملة والمجددة المباعة', params: 'period', perm: 'POS.REPORTS.VIEW', module: 'sales', shape: 'list',
    cols: [col('date', 'Date', 'التاريخ', 'date', false), BRANCH, col('number', 'Document', 'المستند', 'text', false), col('item', 'Phone', 'الهاتف', 'text', false, 'itemAr'), col('imei', 'IMEI / serial', 'IMEI / الرقم التسلسلي', 'text', false), col('qty', 'Quantity', 'الكمية', 'qty'), NET, TAX, COST, PROFIT] },
  { id: 'accessories', group: 'sales', en: 'Accessories sold', ar: 'الإكسسوارات المباعة', params: 'period', perm: 'POS.REPORTS.VIEW', module: 'sales', shape: 'list', cols: [BRANCH, ITEM, col('qty', 'Sold', 'المباع', 'qty'), NET, COST, PROFIT] },
  { id: 'spare-parts', group: 'sales', en: 'Spare parts', ar: 'قطع الغيار', params: 'period', perm: 'POS.REPORTS.VIEW', module: 'sales', shape: 'list', cols: [BRANCH, ITEM, col('qty', 'Sold', 'المباع', 'qty'), NET, COST, PROFIT, col('usedQty', 'Used in repairs', 'المستخدم في الصيانة', 'qty')] },
  { id: 'trade-ins', group: 'sales', en: 'Trade-ins', ar: 'الاستبدال', params: 'period', perm: 'TRADEIN.VIEW', module: 'tradein', shape: 'list', cols: [col('date', 'Date', 'التاريخ', 'date', false), BRANCH, col('number', 'Number', 'الرقم', 'text', false), col('item', 'Device', 'الجهاز', 'text', false, 'itemAr'), col('taken', 'Taken in at', 'قيمة الاستلام', 'money')] },
  { id: 'inventory', group: 'stock', en: 'Stock on hand', ar: 'المخزون المتوفر', params: 'date', perm: 'INV.VIEW', module: 'inv', shape: 'list', search: true, cols: [BRANCH, ITEM, col('qty', 'Quantity', 'الكمية', 'qty'), col('value', 'Value', 'القيمة', 'money')] },
  { id: 'stock-valuation', group: 'stock', en: 'Stock valuation', ar: 'تقييم المخزون', params: 'date', perm: 'INV.VIEW', module: 'inv', shape: 'branch', cols: [BRANCH, col('value', 'Stock value', 'قيمة المخزون', 'money'), col('ledger', 'Ledger balance', 'رصيد الدفاتر', 'money'), col('difference', 'Difference', 'الفرق', 'money')] },
  { id: 'imei', group: 'stock', en: 'IMEI and serial numbers', ar: 'أرقام IMEI والأرقام التسلسلية', params: 'search', perm: 'DEVICE.VIEW', module: 'device', shape: 'list', search: true, cols: [col('imei', 'IMEI / serial', 'IMEI / الرقم التسلسلي', 'text', false), col('item', 'Phone', 'الهاتف', 'text', false, 'itemAr'), BRANCH, col('units', 'Units', 'الوحدات', 'count'), col('cost', 'Cost', 'التكلفة', 'money')] },
  { id: 'repairs', group: 'repairs', en: 'Repairs', ar: 'الصيانة', params: 'period', perm: 'REPAIR.VIEW', module: 'repair', shape: 'branch', cols: [BRANCH, col('received', 'Received', 'المستلمة', 'count'), col('delivered', 'Delivered', 'المسلمة', 'count'), col('open', 'Open now', 'مفتوحة الآن', 'count'), NET, PROFIT] },
  { id: 'technician-performance', group: 'repairs', en: 'Technician performance', ar: 'أداء الفنيين', params: 'period', perm: 'REPAIR.VIEW', module: 'repair', shape: 'list', cols: [col('technician', 'Technician', 'الفني', 'text', false, 'technicianAr'), BRANCH, col('delivered', 'Jobs delivered', 'الأعمال المسلمة', 'count'), col('minutes', 'Labour minutes', 'دقائق العمل', 'count'), NET, col('commission', 'Commission', 'العمولة', 'money')] },
  { id: 'technician-commissions', group: 'repairs', en: 'Technician commissions', ar: 'عمولات الفنيين', params: 'period', perm: 'COMM.VIEW', module: 'comm', shape: 'list', cols: [col('technician', 'Technician', 'الفني', 'text', false, 'technicianAr'), BRANCH, col('earned', 'Earned', 'المستحقة', 'money'), col('paid', 'Paid', 'المدفوعة', 'money')] },
  { id: 'customer-credit', group: 'parties', en: 'Customer credit', ar: 'ائتمان العملاء', params: 'date', perm: 'CREDIT.VIEW', module: 'credit', shape: 'list', cols: [col('customer', 'Customer', 'العميل', 'text', false, 'customerAr'), col('balance', 'Balance', 'الرصيد', 'money'), col('overdue', 'Overdue', 'المتأخر', 'money')] },
  { id: 'supplier-balances', group: 'parties', en: 'Supplier balances', ar: 'أرصدة الموردين', params: 'date', perm: 'SUPPLIER.VIEW', module: 'purch', shape: 'list', cols: [col('supplier', 'Supplier', 'المورد', 'text', false, 'supplierAr'), col('balance', 'Balance', 'الرصيد', 'money'), col('overdue', 'Overdue', 'المتأخر', 'money')] },
  { id: 'purchases', group: 'parties', en: 'Purchases', ar: 'المشتريات', params: 'period', perm: 'PURCH.VIEW', module: 'purch', shape: 'branch', cols: [BRANCH, col('invoices', 'Invoices', 'الفواتير', 'count'), NET, TAX] },
  { id: 'expenses', group: 'accounts', en: 'Expenses', ar: 'المصروفات', params: 'period', perm: 'EXP.VIEW', module: 'exp', shape: 'branch', cols: [BRANCH, col('count', 'Expenses', 'المصروفات', 'count'), NET, TAX] },
  { id: 'vat', group: 'accounts', en: 'VAT', ar: 'ضريبة القيمة المضافة', params: 'period', perm: 'ACCT.VIEW', module: null, shape: 'branch', cols: [BRANCH, col('outputVat', 'VAT on sales', 'ضريبة المبيعات', 'money'), col('inputVat', 'VAT on purchases and expenses', 'ضريبة المشتريات والمصروفات', 'money'), col('netVat', 'VAT due', 'الضريبة المستحقة', 'money')] },
  { id: 'gross-profit', group: 'accounts', en: 'Gross profit', ar: 'إجمالي الربح', params: 'period', perm: 'ACCT.VIEW', module: null, shape: 'branch', cols: [BRANCH, col('revenue', 'Revenue', 'الإيرادات', 'money'), COST, PROFIT] },
  { id: 'net-profit', group: 'accounts', en: 'Net profit', ar: 'صافي الربح', params: 'period', perm: 'ACCT.VIEW', module: null, shape: 'branch', cols: [BRANCH, col('revenue', 'Revenue', 'الإيرادات', 'money'), COST, col('expenses', 'Expenses', 'المصروفات', 'money'), col('profit', 'Net profit', 'صافي الربح', 'money')] },
  { id: 'cash-flow', group: 'accounts', en: 'Cash and bank', ar: 'النقدية والبنك', params: 'period', perm: 'ACCT.VIEW', module: null, shape: 'branch', cols: [BRANCH, col('opening', 'Opening', 'الافتتاحي', 'money'), col('moneyIn', 'Money in', 'الوارد', 'money'), col('moneyOut', 'Money out', 'الصادر', 'money'), col('closing', 'Closing', 'الختامي', 'money')] },
  { id: 'branch-comparison', group: 'owner', en: 'Branch comparison', ar: 'مقارنة الفروع', params: 'period', perm: 'POS.REPORTS.VIEW', module: null, shape: 'branch', cols: [BRANCH, NET, PROFIT, MARGIN, col('expenses', 'Expenses', 'المصروفات', 'money'), col('repairs', 'Repairs delivered', 'الصيانة المسلمة', 'count'), col('stock', 'Stock value', 'قيمة المخزون', 'money')] },
  { id: 'consolidated-accounting', group: 'owner', en: 'Consolidated trial balance', ar: 'ميزان المراجعة الموحد', params: 'period', perm: 'ACCT.VIEW', module: null, shape: 'branch', cols: [BRANCH, col('debit', 'Debit', 'مدين', 'money'), col('credit', 'Credit', 'دائن', 'money')] },
];

const CATS: [string, string, string][] = [['new_device', 'New phones', 'هواتف جديدة'], ['used_device', 'Used phones', 'هواتف مستعملة'], ['accessory', 'Accessories', 'إكسسوارات'], ['spare_part', 'Spare parts', 'قطع غيار'], ['service', 'Services and repairs', 'خدمات وصيانة']];

/** A figure that is the same every time for the same report, branch and column (three decimals). */
function figure(seed: string, max: number) {
  let h = 2166136261;
  for (const c of seed) h = Math.imul(h ^ c.charCodeAt(0), 16777619) >>> 0;
  return Math.round((h % (max * 1000)) ) / 1000;
}

export function createMockReports(h: ReportsMockHooks) {
  const asOfOf = (b: Branch): BranchAsOfInfo => {
    const remote = b.id !== h.branchId;
    const minutes = b.code === 'B03' ? 52 : 1;
    return {
      branchId: b.id, code: b.code, nameEn: b.nameEn, nameAr: b.nameAr, isHeadOffice: b.isHeadOffice, live: !remote, asOf: remote ? ago(minutes) : new Date().toISOString(),
      serverName: remote ? `${b.nameEn.toUpperCase()}-PC` : null, lastContactAt: remote ? ago(minutes) : null, pendingAtBranch: remote && b.code === 'B03' ? 37 : remote ? 0 : null,
      waitingHere: 0, failedHere: b.code === 'B03' ? 1 : 0,
    };
  };
  const covered = (branchId?: string) => {
    const me = h.need('RPT.VIEW');
    const all = me.roles.some((r) => r.branchId === null);
    const mine = h.branches().filter((b) => b.status === 'active' && (all || me.roles.some((r) => r.branchId === b.id)));
    const out = branchId ? mine.filter((b) => b.id === branchId) : mine;
    if (branchId && out.length === 0) throw problem(404, 'GEN-404', 'That branch’s figures are not on this server, or you do not work at that branch.');
    return out;
  };
  const def = (id: string) => {
    const d = DEFS.find((x) => x.id === id);
    if (!d) throw problem(404, 'GEN-404', 'There is no report with that name.');
    if (!h.can(d.perm)) throw problem(403, 'AUTH-403', `You do not have permission ${d.perm}, which this report needs.`);
    if (d.module && !h.moduleOn(d.module)) throw problem(403, 'MOD-403', 'That module is switched off.');
    return d;
  };
  const rowsOf = (d: Def, b: Branch, from: string, q?: string): Record<string, ReportCell>[] => {
    const base = (k: string) => ({ branch: `${b.code} ${b.nameEn}`, branchAr: `${b.code} ${b.nameAr}`, branchId: b.id, key: k });
    const fill = (r: Record<string, ReportCell>, seed: string) => {
      for (const c of d.cols) {
        if (c.key in r) continue;
        if (c.kind === 'money') r[c.key] = figure(`${seed}:${c.key}`, c.key === 'cost' ? 600 : 1500);
        else if (c.kind === 'count') r[c.key] = Math.round(figure(`${seed}:${c.key}`, 40));
        else if (c.kind === 'qty') r[c.key] = Math.round(figure(`${seed}:${c.key}`, 30));
        else if (c.kind === 'date') r[c.key] = from;
        else if (c.kind === 'text') r[c.key] = `${c.en} ${seed.slice(-2)}`;
      }
      if (typeof r.net === 'number' && typeof r.cost === 'number' && d.cols.some((c) => c.key === 'profit')) r.profit = Math.round((r.net - r.cost) * 1000) / 1000;
      if (d.cols.some((c) => c.key === 'margin')) r.margin = typeof r.net === 'number' && r.net !== 0 && typeof r.profit === 'number' ? Math.round((r.profit / r.net) * 10000) / 10000 : null;
      return r;
    };
    if (d.shape === 'category') return CATS.map(([code, en, ar]) => fill({ ...base(code), category: en, categoryAr: ar, categoryCode: code }, `${d.id}:${b.code}:${code}`));
    if (d.shape === 'list') {
      const list = [1, 2, 3].map((i) => fill({ ...base(String(i)), item: `Galaxy A5${i}`, itemAr: `جالكسي A5${i}`, imei: `35693803${b.code.slice(1)}${String(i).padStart(6, '0')}`, number: `INV-${b.code}-${i}` }, `${d.id}:${b.code}:${i}`));
      return q ? list.filter((r) => Object.values(r).some((v) => typeof v === 'string' && v.toLowerCase().includes(q.toLowerCase()))) : list;
    }
    return [fill(base(b.code), `${d.id}:${b.code}`)];
  };
  const totalsOf = (d: Def, rows: Record<string, ReportCell>[]) => {
    const t: Record<string, number> = {};
    for (const c of d.cols.filter((x) => x.total && x.kind !== 'percent')) t[c.key] = Math.round(rows.reduce((s, r) => s + (typeof r[c.key] === 'number' ? (r[c.key] as number) : 0), 0) * 1000) / 1000;
    if (d.cols.some((c) => c.key === 'margin') && t.net) t.margin = Math.round(((t.profit ?? 0) / t.net) * 10000) / 10000;
    return t;
  };
  const kpi = (b: Branch): OwnerBranchKpi => ({
    branchId: b.id, code: b.code, nameEn: b.nameEn, nameAr: b.nameAr,
    salesToday: figure(`t:${b.code}`, 900), invoicesToday: Math.round(figure(`i:${b.code}`, 40)), salesMonth: figure(`m:${b.code}`, 25000), profitMonth: figure(`p:${b.code}`, 6000),
    repairsInWork: Math.round(figure(`r:${b.code}`, 12)), repairsReady: Math.round(figure(`y:${b.code}`, 6)), stockValue: figure(`s:${b.code}`, 90000), receivable: figure(`c:${b.code}`, 4000),
    tradeInsMonth: Math.round(figure(`x:${b.code}`, 9)), asOf: asOfOf(b),
  });

  const api: ReportsApi = {
    async reports() {
      h.need('RPT.VIEW');
      const reports: ReportInfo[] = DEFS.filter((d) => h.can(d.perm) && (!d.module || h.moduleOn(d.module))).map((d) => ({
        id: d.id, group: d.group, titleEn: d.en, titleAr: d.ar, descriptionEn: `${d.en} by branch.`, descriptionAr: `${d.ar} حسب الفرع.`, params: d.params, module: d.module, search: !!d.search,
      }));
      return delay({ reports, canExport: h.can('RPT.EXPORT'), owner: h.can('OWNER.DASHBOARD') });
    },
    async report(id, q = {}) {
      const d = def(id);
      const branches = covered(q.branchId);
      const today = new Date().toISOString().slice(0, 10);
      const from = q.from ?? `${today.slice(0, 8)}01`;
      const to = q.to ?? today;
      if (d.params === 'period' && to < from) throw problem(400, 'VAL-001', 'The end date is on or after the start date.');
      const rows = branches.flatMap((b) => rowsOf(d, b, d.params === 'period' ? from : to, q.q));
      const result: ReportResult = {
        id: d.id, group: d.group, titleEn: d.en, titleAr: d.ar, params: d.params, search: !!d.search, from: d.params === 'period' ? from : to, to, branchId: q.branchId ?? null, q: q.q ?? null,
        columns: d.cols, rows, rowCount: rows.length, shown: rows.length, truncated: false, totals: totalsOf(d, rows), asOf: branches.map(asOfOf), generatedAt: new Date().toISOString(),
      };
      return delay(result);
    },
    async reportFile(id, q, format, lang) {
      def(id);
      h.need('RPT.EXPORT');
      covered(q.branchId);
      const type = format === 'pdf' ? 'application/pdf' : format === 'xlsx' ? 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet' : 'text/csv';
      return delay({ blob: new Blob([`${id} ${lang}`], { type }), name: `${id}-${q.branchId ? 'branch' : 'all'}-${(q.from ?? '').replace(/-/g, '')}.${format}` });
    },
    async reportsAsOf() { return delay(covered().map(asOfOf)); },
    async reportsCheck() { h.need('OWNER.DASHBOARD'); return delay({ checkedAt: new Date().toISOString(), differences: [] }); },
    async reportsRebuild() { h.need('OWNER.DASHBOARD'); return delay({ queued: 412, refreshed: 412 }); },
    async ownerOverview() {
      h.need('OWNER.DASHBOARD');
      const branches = covered().map(kpi);
      const keys: OwnerKpiKey[] = ['salesToday', 'invoicesToday', 'salesMonth', 'profitMonth', 'repairsInWork', 'repairsReady', 'stockValue', 'receivable', 'tradeInsMonth'];
      const total = Object.fromEntries(keys.map((k) => [k, Math.round(branches.reduce((s, b) => s + b[k], 0) * 1000) / 1000])) as Record<OwnerKpiKey, number>;
      const b3 = branches.find((b) => b.code === 'B03');
      const alerts: OwnerAlert[] = [
        ...(b3 ? [
          { kind: 'sync', severity: 'critical', branchCode: 'B03', count: 1, messageEn: 'B03: no contact from the branch server for 52 minutes.', messageAr: 'B03: لا اتصال من خادم الفرع منذ 52 دقيقة.', link: '/sync' },
          { kind: 'sync', severity: 'info', branchCode: 'B03', count: 37, messageEn: 'B03: 37 changes are waiting at the branch to be sent.', messageAr: 'B03: 37 تغييرًا بانتظار الإرسال من الفرع.', link: '/sync' },
        ] as OwnerAlert[] : []),
        { kind: 'approvals', severity: 'info', branchCode: null, count: 2, messageEn: '2 requests are waiting for approval.', messageAr: 'طلبان بانتظار الموافقة.', link: '/approvals' },
      ];
      const today = new Date().toISOString().slice(0, 10);
      return delay({ today, monthStart: `${today.slice(0, 8)}01`, generatedAt: new Date().toISOString(), headOffice: true, branches, total, alerts });
    },
  };
  return { api };
}
