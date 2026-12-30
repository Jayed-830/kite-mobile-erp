import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { App } from '../App';
import { createMockApi } from '../mock';
import { cellText } from '../reports/ReportsPage';

const OWNER_PW = 'Muscat-Ruwi-2026!';
beforeEach(() => { window.open = () => null; URL.createObjectURL = () => 'blob:x'; URL.revokeObjectURL = () => undefined; });

async function owner() { const api = createMockApi({ configured: true }); await api.login('owner', OWNER_PW); return api; }
const num = (s: string | null | undefined) => Math.round(Number((s ?? '').replace(/,/g, '').replace('%', '')) * 1000);

describe('reports and the owner control panel (Phase 13)', () => {
  it('shows the owner the business today and this month, what needs attention, and the branches side by side with their "data as of"', async () => {
    const api = await owner();
    render(<App api={api} initialPath="/app" lang="en" />);
    expect(await screen.findByRole('heading', { name: 'Owner control panel' })).toBeInTheDocument();
    const o = await api.ownerOverview();
    const tile = (k: string) => document.querySelector(`[data-kpi="${k}"] .kpi-value`)?.textContent;
    await waitFor(() => expect(num(tile('salesMonth'))).toBe(Math.round(o.total.salesMonth * 1000)));
    // The total is the sum of the branches.
    expect(num(tile('salesToday'))).toBe(o.branches.reduce((s, b) => s + Math.round(b.salesToday * 1000), 0));
    expect(Number(tile('invoicesToday'))).toBe(o.branches.reduce((s, b) => s + b.invoicesToday, 0));
    // A branch server cut off for an hour is urgent; each branch says how current it is.
    const alerts = screen.getByRole('heading', { name: 'Needs your attention' }).closest('.card') as HTMLElement;
    expect(within(alerts).getByText('B03: no contact from the branch server for 52 minutes.')).toBeInTheDocument();
    expect(within(alerts).getAllByText('Urgent')).toHaveLength(1);
    const strip = screen.getByLabelText('Data as of');
    expect(within(strip).getByText(/Muscat - Ruwi · live/)).toBeInTheDocument();
    expect(strip.querySelector('[data-branch="B03"]')?.className).toContain('late');
    // Drill down from a branch into its sales by category.
    const comparison = screen.getByRole('heading', { name: 'Branch comparison' }).closest('.card') as HTMLElement;
    expect(within(comparison).getByRole('link', { name: /Sohar/ }).getAttribute('href')).toMatch(/\/app\/reports\?r=sales-by-category&branch=/);
  });

  it('runs a report for all branches and one, with totals that are the sum of the rows, exports it and offers printing', async () => {
    const user = userEvent.setup();
    const api = await owner();
    render(<App api={api} initialPath="/app/reports" lang="en" />);
    expect(await screen.findByRole('heading', { name: 'Across the branches' })).toBeInTheDocument();
    expect(screen.getByRole('heading', { name: 'Reports' })).toBeInTheDocument();
    await user.click(screen.getByRole('link', { name: /^Sales summary/ }));
    expect(await screen.findByRole('heading', { name: 'Sales summary' })).toBeInTheDocument();
    const table = await screen.findByRole('table');
    const rows = within(table).getAllByRole('row').slice(1, -1);
    expect(rows).toHaveLength(3);
    // The totals line adds up the branches.
    const totalNet = table.querySelector('[data-total="net"]')!.textContent;
    const r = await api.report('sales-summary', {});
    expect(num(totalNet)).toBe(r.rows.reduce((s, x) => s + Math.round((x.net as number) * 1000), 0));
    expect(within(screen.getByLabelText('Data as of')).getByText(/Nizwa · as of/)).toBeInTheDocument();
    // One branch: from the branch name.
    await user.click(within(table).getByRole('button', { name: /Sohar/ }));
    await waitFor(() => expect(within(screen.getByRole('table')).getAllByRole('row')).toHaveLength(3));
    expect(within(screen.getByLabelText('Data as of')).queryByText(/Nizwa/)).not.toBeInTheDocument();
    // Exports.
    await user.click(screen.getByRole('button', { name: 'Excel' }));
    expect(await screen.findByText(/sales-summary-branch-\d{8}\.xlsx downloaded\./)).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'CSV' }));
    expect(await screen.findByText(/\.csv downloaded\./)).toBeInTheDocument();
    let opened = '';
    window.open = (u?: string | URL) => { opened = String(u); return null; };
    await user.click(screen.getByRole('button', { name: 'Print' }));
    await waitFor(() => expect(opened).toBe('blob:x'));
  });

  it('shows a branch manager only the reports of their work, for their branch, and the search reports a search box', async () => {
    const user = userEvent.setup();
    const api = createMockApi({ configured: true });
    await api.login('manager', 'Manager-Pass-2026');
    render(<App api={api} initialPath="/app/reports" lang="en" />);
    await screen.findByRole('link', { name: /^IMEI and serial numbers/ });
    expect(screen.queryByRole('link', { name: /Net profit/ })).not.toBeInTheDocument();
    expect(screen.queryByRole('heading', { name: 'Owner control panel' })).not.toBeInTheDocument();
    await user.click(screen.getByRole('link', { name: /^IMEI and serial numbers/ }));
    const table = await screen.findByRole('table');
    expect(within(screen.getByLabelText('Data as of')).getAllByText(/B0\d/)).toHaveLength(1);
    expect(within(table).getAllByRole('row').length).toBeGreaterThan(2);
    await user.type(screen.getByLabelText('Search'), '000002');
    await user.click(screen.getByRole('button', { name: 'Show' }));
    await waitFor(() => expect(within(screen.getByRole('table')).getAllByRole('row')).toHaveLength(3));
    await expect(api.report('net-profit')).rejects.toMatchObject({ code: 'AUTH-403' });
  });

  it('reads right to left in Arabic with the Arabic headings and branch names', async () => {
    const api = await owner();
    render(<App api={api} initialPath="/app/reports?r=sales-by-category" lang="ar" />);
    expect(await screen.findByRole('heading', { name: 'المبيعات حسب الفئة' })).toBeInTheDocument();
    const table = await screen.findByRole('table');
    expect(within(table).getByRole('columnheader', { name: 'الفئة' })).toBeInTheDocument();
    expect(within(table).getAllByText('هواتف جديدة').length).toBe(3);
    expect(within(table).getByRole('rowheader', { name: 'الإجمالي' })).toBeInTheDocument();
    expect(document.documentElement.dir).toBe('rtl');
  });

  it('words report cells as their columns say', () => {
    const c = (kind: 'money' | 'percent' | 'qty' | 'count' | 'text') => ({ key: 'x', en: 'X', ar: 'س', kind, total: false, arKey: null });
    expect(cellText(c('money'), 1234.5)).toBe('1,234.500');
    expect(cellText(c('money'), -0.25)).toBe('-0.250');
    expect(cellText(c('percent'), 0.1915)).toBe('19.2%');
    expect(cellText(c('percent'), -0.0451)).toBe('-4.5%');
    expect(cellText(c('percent'), 1)).toBe('100.0%');
    expect(cellText(c('qty'), 2)).toBe('2');
    expect(cellText(c('count'), 7)).toBe('7');
    expect(cellText(c('text'), null)).toBe('');
  });
});
