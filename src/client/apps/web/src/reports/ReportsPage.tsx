import { useMemo, useState } from 'react';
import { useMutation, useQuery } from '@tanstack/react-query';
import { Link, useSearchParams } from 'react-router-dom';
import type { BranchAsOfInfo, ReportCell, ReportColumn, ReportFormat, ReportGroup, ReportInfo, ReportResult } from '@kite/api';
import { useI18n } from '@kite/i18n';
import { Alert, Button, Card, PageHeader, Spinner, TextField } from '@kite/ui';
import { businessToday, ErrorBox, formatDateTime, useApi } from '../core';
import { fmt, qty } from '../money';
import { BranchSelect } from '../purchasing/bits';

const GROUPS: ReportGroup[] = ['owner', 'sales', 'stock', 'repairs', 'parties', 'accounts'];

/** A ratio the server rounded to four decimals (0.1915) as a percentage with one decimal (19.2%), rounded half away from zero in whole numbers. */
function percent(v: number): string {
  const tt = Math.round(Number(v.toFixed(4)) * 10000);
  const a = Math.abs(tt);
  const tenths = Math.floor((a + 5) / 10);
  return `${tt < 0 ? '-' : ''}${Math.floor(tenths / 10)}.${tenths % 10}%`;
}

/** A report cell as the column says (OMR with three decimals, margins as a percentage). */
export function cellText(c: ReportColumn, v: ReportCell): string {
  if (v === null || v === undefined || v === '') return '';
  if (typeof v === 'string') return v;
  switch (c.kind) {
    case 'money': return fmt(v);
    case 'percent': return percent(v);
    case 'qty': return qty(v);
    case 'count': return String(v);
    default: return String(v);
  }
}

/** Each branch's line of "data as of": live when kept on this server, else up to when its server's records are here. */
export function AsOfStrip({ rows }: { rows: BranchAsOfInfo[] }) {
  const { t, lang, pick } = useI18n();
  return (
    <div className="asof" aria-label={t('rpt.asOf.title')} title={t('rpt.asOf.help')}>
      <strong>{t('rpt.asOf.title')}</strong>
      {rows.map((r) => {
        const late = !r.live && r.asOf !== null && Date.now() - Date.parse(r.asOf) > 15 * 60_000;
        const cls = r.live ? 'live' : r.asOf === null ? 'none' : late ? 'late' : '';
        return (
          <span key={r.branchId} className={`chip ${cls}`} data-branch={r.code}>
            <span className="ltr">{r.code}</span> {pick(r.nameEn, r.nameAr)} · {r.live ? t('rpt.asOf.live') : r.asOf ? t('rpt.asOf.at', { at: formatDateTime(r.asOf, lang) }) : t('rpt.asOf.nothingYet')}
            {r.failedHere > 0 && <span className="neg"> · {t('rpt.asOf.failed', { n: r.failedHere })}</span>}
            {(r.pendingAtBranch ?? 0) > 0 && <span className="muted"> · {t('rpt.asOf.waiting', { n: r.pendingAtBranch! })}</span>}
          </span>
        );
      })}
    </div>
  );
}

/** Reports (master prompt 20): the catalogue, and any report by period or date, one branch or all, with totals, exports and printing. */
export function ReportsPage() {
  const api = useApi();
  const { t, pick } = useI18n();
  const [params, setParams] = useSearchParams();
  const catalogue = useQuery({ queryKey: ['reports'], queryFn: () => api.reports() });
  const id = params.get('r');
  const info = catalogue.data?.reports.find((r) => r.id === id);
  return (
    <div className="stack">
      <PageHeader title={info ? pick(info.titleEn, info.titleAr) : t('rpt.title')}>
        {info && <Button onClick={() => setParams({})}>{t('app.back')}</Button>}
      </PageHeader>
      <ErrorBox error={catalogue.error} />
      {catalogue.isLoading && <Spinner label={t('app.loading')} />}
      {catalogue.data && !info && <Catalogue reports={catalogue.data.reports} />}
      {catalogue.data && info && <ReportView key={info.id} info={info} canExport={catalogue.data.canExport} />}
    </div>
  );
}

function Catalogue({ reports }: { reports: ReportInfo[] }) {
  const { t, pick } = useI18n();
  return (
    <div className="report-groups">
      {GROUPS.filter((g) => reports.some((r) => r.group === g)).map((g) => (
        <Card key={g}>
          <h2>{t(`rpt.groups.${g}`)}</h2>
          {reports.filter((r) => r.group === g).map((r) => (
            <Link key={r.id} className="report-link" to={`/app/reports?r=${r.id}`}>
              {pick(r.titleEn, r.titleAr)}<span>{pick(r.descriptionEn, r.descriptionAr)}</span>
            </Link>
          ))}
        </Card>
      ))}
    </div>
  );
}

function ReportView({ info, canExport }: { info: ReportInfo; canExport: boolean }) {
  const api = useApi();
  const { t, lang } = useI18n();
  const [params, setParams] = useSearchParams();
  const today = businessToday();
  const from = params.get('from') ?? `${today.slice(0, 8)}01`;
  const to = params.get('to') ?? today;
  const branchId = params.get('branch') ?? '';
  const [search, setSearch] = useState(params.get('q') ?? '');
  const q = params.get('q') ?? '';
  const set = (k: string, v: string) => {
    const next = new URLSearchParams(params);
    if (v) next.set(k, v); else next.delete(k);
    setParams(next);
  };
  const query = { from: info.params === 'period' ? from : undefined, to, branchId: branchId || undefined, q: q || undefined };
  const report = useQuery({ queryKey: ['report', info.id, query], queryFn: () => api.report(info.id, query) });
  const [saved, setSaved] = useState<string | null>(null);
  const file = useMutation({
    mutationFn: async ({ format, print }: { format: ReportFormat; print?: boolean }) => {
      const f = await api.reportFile(info.id, query, format, lang);
      const url = URL.createObjectURL(f.blob);
      if (print) window.open(url, '_blank');
      else {
        const a = document.createElement('a');
        a.href = url;
        a.download = f.name;
        document.body.appendChild(a);
        a.click();
        a.remove();
      }
      setTimeout(() => URL.revokeObjectURL(url), 60_000);
      return f.name;
    },
    onSuccess: (name, v) => setSaved(v.print ? null : name),
  });
  return (
    <>
      <div className="row wrap no-print">
        {info.params === 'period' && <TextField label={t('rpt.from')} type="date" value={from} onChange={(e) => set('from', e.target.value)} dir="ltr" />}
        {info.params !== 'search' && <TextField label={info.params === 'period' ? t('rpt.to') : t('rpt.asAt')} type="date" value={to} onChange={(e) => set('to', e.target.value)} dir="ltr" />}
        <BranchSelect label={t('rpt.branch')} value={branchId} onChange={(v) => set('branch', v)} any={t('rpt.allBranches')} />
        {info.search && (
          <form className="row" onSubmit={(e) => { e.preventDefault(); set('q', search.trim()); }}>
            <TextField label={t('rpt.search')} help={t('rpt.searchHelp')} value={search} onChange={(e) => setSearch(e.target.value)} />
            <Button type="submit">{t('rpt.run')}</Button>
          </form>
        )}
        <span className="spacer" />
        {canExport ? (
          <div className="row" role="group" aria-label="export">
            <Button size="sm" busy={file.isPending && file.variables?.format === 'pdf' && !file.variables.print} onClick={() => file.mutate({ format: 'pdf' })}>{t('rpt.export.pdf')}</Button>
            <Button size="sm" busy={file.isPending && file.variables?.format === 'xlsx'} onClick={() => file.mutate({ format: 'xlsx' })}>{t('rpt.export.xlsx')}</Button>
            <Button size="sm" busy={file.isPending && file.variables?.format === 'csv'} onClick={() => file.mutate({ format: 'csv' })}>{t('rpt.export.csv')}</Button>
            <Button size="sm" onClick={() => file.mutate({ format: 'pdf', print: true })}>{t('rpt.export.print')}</Button>
          </div>
        ) : <span className="muted">{t('rpt.export.none')}</span>}
      </div>
      <ErrorBox error={report.error ?? file.error} />
      {saved && <Alert tone="success">{t('rpt.export.saved', { name: saved })}</Alert>}
      {report.isLoading && <Spinner label={t('app.loading')} />}
      {report.data && <ReportTable r={report.data} onBranch={branchId ? undefined : (b) => set('branch', b)} />}
    </>
  );
}

function ReportTable({ r, onBranch }: { r: ReportResult; onBranch?: (branchId: string) => void }) {
  const { t, lang } = useI18n();
  const right = (c: ReportColumn) => c.kind === 'money' || c.kind === 'qty' || c.kind === 'count' || c.kind === 'percent';
  const hasTotals = r.columns.some((c) => c.total) && r.rows.length > 0;
  const keyOf = (c: ReportColumn) => (lang === 'ar' && c.arKey ? c.arKey : c.key);
  const header = useMemo(() => r.columns.map((c) => (lang === 'ar' ? c.ar : c.en)), [r.columns, lang]);
  return (
    <Card>
      <div className="stack">
        <AsOfStrip rows={r.asOf} />
        {r.truncated && <Alert tone="warning">{t('rpt.truncated', { count: r.rowCount })}</Alert>}
        {!r.truncated && r.rowCount > r.shown && <Alert tone="info">{t('rpt.shown', { shown: r.shown, count: r.rowCount })}</Alert>}
        {r.rows.length === 0 ? <p className="muted">{t('rpt.empty')}</p> : (
          <div className="table-wrap">
            <table className="table report" data-report={r.id}>
              <thead><tr>{r.columns.map((c, i) => <th key={c.key} scope="col" className={right(c) ? 'num' : undefined}>{header[i]}</th>)}</tr></thead>
              <tbody>
                {r.rows.map((row, i) => (
                  <tr key={i}>
                    {r.columns.map((c) => {
                      const text = cellText(c, row[keyOf(c)] ?? null);
                      const branch = c.key === 'branch' && onBranch && typeof row.branchId === 'string' ? row.branchId : null;
                      const v = row[c.key];
                      return (
                        <td key={c.key} className={right(c) ? `num${typeof v === 'number' && v < 0 ? ' neg' : ''}` : undefined}>
                          {branch ? <button type="button" className="link-button" onClick={() => onBranch!(branch)}>{text}</button> : text}
                        </td>
                      );
                    })}
                  </tr>
                ))}
              </tbody>
              {hasTotals && (
                <tfoot>
                  <tr>
                    {r.columns.map((c, i) => (
                      i === 0 && !c.total ? <th key={c.key} scope="row">{t('rpt.total')}</th>
                        : <td key={c.key} className={right(c) ? 'num strong' : undefined} data-total={c.key}>{c.total && r.totals[c.key] !== undefined ? cellText(c, r.totals[c.key]!) : ''}</td>
                    ))}
                  </tr>
                </tfoot>
              )}
            </table>
          </div>
        )}
      </div>
    </Card>
  );
}
