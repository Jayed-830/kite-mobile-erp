import { useQuery } from '@tanstack/react-query';
import { Link } from 'react-router-dom';
import type { OwnerAlert, OwnerKpiKey } from '@kite/api';
import { useI18n } from '@kite/i18n';
import { Badge, Card, Spinner } from '@kite/ui';
import { ErrorBox, useApi } from '../core';
import { fmt } from '../money';
import { AsOfStrip } from './ReportsPage';

const MONEY: OwnerKpiKey[] = ['salesToday', 'salesMonth', 'profitMonth', 'stockValue', 'receivable'];
const TILES: OwnerKpiKey[] = ['salesToday', 'invoicesToday', 'salesMonth', 'profitMonth', 'repairsInWork', 'repairsReady', 'stockValue', 'receivable', 'tradeInsMonth'];
const TONE: Record<OwnerAlert['severity'], 'danger' | 'warning' | 'default'> = { critical: 'danger', warning: 'warning', info: 'default' };
const show = (k: OwnerKpiKey, v: number) => (MONEY.includes(k) ? fmt(v) : String(v));

/**
 * The owner control panel (master prompt 19; blueprint 21.1): today's and this month's figures for the business, what needs attention
 * (sync, backups, conflicts, credit, licence), the branches side by side with how current each one's figures are, and a way into the reports.
 */
export function OwnerPanel() {
  const api = useApi();
  const { t, pick } = useI18n();
  const o = useQuery({ queryKey: ['owner-overview'], queryFn: () => api.ownerOverview(), refetchInterval: 60_000 });
  if (o.isLoading) return <Spinner label={t('app.loading')} />;
  if (!o.data) return <ErrorBox error={o.error} />;
  const d = o.data;
  const drill = (branchId: string) => `/app/reports?r=sales-by-category&branch=${branchId}&from=${d.monthStart}&to=${d.today}`;
  return (
    <section className="stack" aria-label={t('owner.title')}>
      <div className="row wrap">
        <h2 className="grow">{t('owner.title')}</h2>
        <span className="muted">{t('owner.today', { date: d.today })} · {t('owner.month', { date: d.monthStart })}</span>
        <Link className="btn" to="/app/reports">{t('owner.reports')}</Link>
      </div>
      <div className="kpis">
        {TILES.map((k) => (
          <div key={k} className="kpi" data-kpi={k}>
            <span className="kpi-label">{t(`owner.kpi.${k}`)}</span>
            <span className="kpi-value">{show(k, d.total[k])}</span>
          </div>
        ))}
      </div>
      <Card>
        <h3>{t('owner.alerts')}</h3>
        {d.alerts.length === 0 ? <p className="muted">{t('owner.noAlerts')}</p> : (
          <ul className="alerts-list">
            {d.alerts.map((a, i) => (
              <li key={i} data-alert={a.kind}>
                <Badge tone={TONE[a.severity]}>{t(`owner.severity.${a.severity}`)}</Badge>
                <span className="grow">{pick(a.messageEn, a.messageAr)}</span>
                <Link to={`/app${a.link}`}>{t('owner.open')}</Link>
              </li>
            ))}
          </ul>
        )}
      </Card>
      <Card>
        <h3>{t('owner.branches')}</h3>
        <AsOfStrip rows={d.branches.map((b) => b.asOf)} />
        <div className="table-wrap">
          <table className="table report">
            <thead>
              <tr><th scope="col">{t('rpt.branch')}</th>{TILES.map((k) => <th key={k} scope="col" className="num">{t(`owner.kpi.${k}`)}</th>)}</tr>
            </thead>
            <tbody>
              {d.branches.map((b) => (
                <tr key={b.branchId}>
                  <td><Link to={drill(b.branchId)} title={t('owner.drill', { branch: b.code })}><span className="ltr">{b.code}</span> {pick(b.nameEn, b.nameAr)}</Link></td>
                  {TILES.map((k) => <td key={k} className="num">{show(k, b[k])}</td>)}
                </tr>
              ))}
            </tbody>
            <tfoot>
              <tr><th scope="row">{t('owner.allBranches')}</th>{TILES.map((k) => <td key={k} className="num strong">{show(k, d.total[k])}</td>)}</tr>
            </tfoot>
          </table>
        </div>
      </Card>
    </section>
  );
}
