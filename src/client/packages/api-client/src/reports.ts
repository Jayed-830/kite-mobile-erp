// Phase 13: reports and the owner control panel (blueprint 2.2 "rpt", 9.7, 17.7, 21.1; master prompt 19-20).

export type ReportGroup = 'sales' | 'stock' | 'repairs' | 'parties' | 'accounts' | 'owner';
export type ReportParams = 'period' | 'date' | 'search';
export type ReportKind = 'text' | 'money' | 'qty' | 'count' | 'percent' | 'date' | 'datetime';
export type ReportFormat = 'pdf' | 'xlsx' | 'csv';

export interface ReportInfo {
  id: string; group: ReportGroup; titleEn: string; titleAr: string; descriptionEn: string; descriptionAr: string;
  params: ReportParams; module: string | null; search: boolean;
}
export interface ReportCatalogue { reports: ReportInfo[]; canExport: boolean; owner: boolean }

/** A branch and how current this server's figures for it are: live when kept here, else up to when head office holds everything it recorded. */
export interface BranchAsOfInfo {
  branchId: string; code: string; nameEn: string; nameAr: string; isHeadOffice: boolean; live: boolean; asOf: string | null;
  serverName: string | null; lastContactAt: string | null; pendingAtBranch: number | null; waitingHere: number; failedHere: number;
}
export interface ReportColumn { key: string; en: string; ar: string; kind: ReportKind; total: boolean; arKey: string | null }
export type ReportCell = string | number | null;
export interface ReportResult {
  id: string; group: ReportGroup; titleEn: string; titleAr: string; params: ReportParams; search: boolean;
  from: string; to: string; branchId: string | null; q: string | null;
  columns: ReportColumn[]; rows: Record<string, ReportCell>[]; rowCount: number; shown: number; truncated: boolean;
  totals: Record<string, number>; asOf: BranchAsOfInfo[]; generatedAt: string;
}
export interface ReportQuery { from?: string; to?: string; branchId?: string; q?: string }

export interface OwnerBranchKpi {
  branchId: string; code: string; nameEn: string; nameAr: string;
  salesToday: number; invoicesToday: number; salesMonth: number; profitMonth: number; repairsInWork: number; repairsReady: number;
  stockValue: number; receivable: number; tradeInsMonth: number; asOf: BranchAsOfInfo;
}
export type OwnerKpiKey = Exclude<keyof OwnerBranchKpi, 'branchId' | 'code' | 'nameEn' | 'nameAr' | 'asOf'>;
export interface OwnerAlert {
  kind: 'sync' | 'conflicts' | 'backup' | 'ledger' | 'credit' | 'imei' | 'stock' | 'approvals' | 'licence';
  severity: 'critical' | 'warning' | 'info'; branchCode: string | null; count: number; messageEn: string; messageAr: string; link: string;
}
export interface OwnerOverview {
  today: string; monthStart: string; generatedAt: string; headOffice: boolean;
  branches: OwnerBranchKpi[]; total: Record<OwnerKpiKey, number>; alerts: OwnerAlert[];
}
export interface ReportCheck { checkedAt: string; differences: { model: string; branch: string | null; day: string; item: string; expected: number | null; actual: number | null }[] }

export interface ReportsApi {
  reports(): Promise<ReportCatalogue>;
  report(id: string, q?: ReportQuery): Promise<ReportResult>;
  reportFile(id: string, q: ReportQuery, format: ReportFormat, lang: 'en' | 'ar'): Promise<{ blob: Blob; name: string }>;
  reportsAsOf(): Promise<BranchAsOfInfo[]>;
  reportsCheck(): Promise<ReportCheck>;
  reportsRebuild(): Promise<{ queued: number; refreshed: number }>;
  ownerOverview(): Promise<OwnerOverview>;
}

type Get = <T>(p: string) => Promise<T>;
type Post = <T>(p: string, b?: unknown) => Promise<T>;
type Send = (method: string, path: string, body?: Blob) => Promise<Response>;

const qs = (q: Record<string, string | undefined>) => {
  const p = Object.entries(q).filter(([, v]) => v).map(([k, v]) => `${k}=${encodeURIComponent(v!)}`).join('&');
  return p ? `?${p}` : '';
};
const params = (q: ReportQuery = {}) => ({ from: q.from, to: q.to, date: q.to, branchId: q.branchId, q: q.q });

export function reportMethods({ get, post, send }: { get: Get; post: Post; send: Send }): ReportsApi {
  return {
    reports: () => get('/api/v1/reports'),
    report: (id, q) => get(`/api/v1/reports/${encodeURIComponent(id)}${qs(params(q))}`),
    async reportFile(id, q, format, lang) {
      const r = await send('GET', `/api/v1/reports/${encodeURIComponent(id)}${qs({ ...params(q), format, lang })}`);
      const cd = r.headers.get('Content-Disposition') ?? '';
      const name = /filename\*?=(?:UTF-8'')?"?([^";]+)"?/i.exec(cd)?.[1] ?? `${id}.${format}`;
      return { blob: await r.blob(), name: decodeURIComponent(name) };
    },
    reportsAsOf: () => get('/api/v1/reports/as-of'),
    reportsCheck: () => get('/api/v1/reports/check'),
    reportsRebuild: () => post('/api/v1/reports/rebuild'),
    ownerOverview: () => get('/api/v1/owner/overview'),
  };
}
