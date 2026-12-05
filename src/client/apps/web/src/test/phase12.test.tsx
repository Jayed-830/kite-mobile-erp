import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import type { KiteApi } from '@kite/api';
import { App } from '../App';
import { createMockApi } from '../mock';

const OWNER_PW = 'Muscat-Ruwi-2026!';
beforeEach(() => { URL.createObjectURL = () => 'blob:x'; URL.revokeObjectURL = () => undefined; });

async function owner() { const api = createMockApi({ configured: true }); await api.login('owner', OWNER_PW); return api; }
const stockOf = async (api: KiteApi, q: string) => (await api.posItems(q))[0]!.stock;

describe('synchronisation (Phase 12)', () => {
  it('shows every branch server at head office, retries a failed event, merges a duplicate customer and needs a note to acknowledge', async () => {
    const user = userEvent.setup();
    const api = await owner();
    render(<App api={api} initialPath="/app/sync" lang="en" />);
    expect(await screen.findByRole('heading', { name: 'Synchronisation' })).toBeInTheDocument();
    expect(await screen.findByText('SOHAR-PC', { exact: false })).toBeInTheDocument();
    expect(screen.getByText('(37 waiting there)')).toBeInTheDocument();
    expect(screen.getByText('6 waiting')).toBeInTheDocument();
    expect(screen.getByRole('heading', { name: 'Events that could not be applied' })).toBeInTheDocument();

    const conflicts = screen.getByRole('heading', { name: 'Conflicts' }).closest('.card') as HTMLElement;
    expect(await within(conflicts).findByText(/Salim Alharthi \(C-B03-000014\) and Salim Al Harthy \(C-B02-000031\)/)).toBeInTheDocument();
    await user.click(within(conflicts).getByRole('button', { name: 'Try again' }));
    let dlg = await screen.findByRole('dialog', { name: 'Try again' });
    await user.click(within(dlg).getByRole('button', { name: 'Yes' }));
    expect(await screen.findByText('The event will be applied again.')).toBeInTheDocument();
    await waitFor(() => expect(screen.queryByRole('heading', { name: 'Events that could not be applied' })).not.toBeInTheDocument());

    await user.click(within(conflicts).getByRole('button', { name: 'Merge' }));
    dlg = await screen.findByRole('dialog', { name: 'Merge' });
    await user.type(within(dlg).getByLabelText('Note (optional)'), 'Same civil ID');
    await user.click(within(dlg).getByRole('button', { name: 'Yes' }));
    expect(await screen.findByText('The customers were merged.')).toBeInTheDocument();

    await user.click(within(conflicts).getByRole('button', { name: 'Acknowledge' }));
    dlg = await screen.findByRole('dialog', { name: 'Acknowledge' });
    expect(within(dlg).getByRole('button', { name: 'Yes' })).toBeDisabled();
    await user.type(within(dlg).getByLabelText('Note (required: it stays on record)'), 'Certificate of Sohar re-issued');
    await user.click(within(dlg).getByRole('button', { name: 'Yes' }));
    expect(await screen.findByText('Acknowledged.')).toBeInTheDocument();
    await waitFor(() => expect(within(conflicts).getByText('Nothing to settle.')).toBeInTheDocument());
    await user.selectOptions(within(conflicts).getByLabelText('Status'), 'resolved');
    expect(await within(conflicts).findByText(/Certificate of Sohar re-issued/)).toBeInTheDocument();
  });

  it('loads a branch’s .kitesync file once and makes one for a branch', async () => {
    const user = userEvent.setup();
    const api = await owner();
    render(<App api={api} initialPath="/app/sync" lang="en" />);
    await screen.findByText('(37 waiting there)');
    const file = new File([JSON.stringify({ format: 'kitesync', version: 1, kind: 'to-head-office', from: 'B03', events: 37 })], 'kite-B03-to-head-office.kitesync');
    await user.upload(screen.getByLabelText('Choose a .kitesync file'), file);
    await user.click(screen.getByRole('button', { name: 'Load the file' }));
    expect(await screen.findByText('37 events loaded from B03.')).toBeInTheDocument();
    await waitFor(() => expect(screen.queryByText('(37 waiting there)')).not.toBeInTheDocument());
    await user.upload(screen.getByLabelText('Choose a .kitesync file'), file);
    await user.click(screen.getByRole('button', { name: 'Load the file' }));
    expect(await screen.findByText('Everything in this file was already here.')).toBeInTheDocument();

    const nizwa = screen.getByText('NIZWA-PC', { exact: false }).closest('tr') as HTMLElement;
    await user.click(within(nizwa).getByRole('button', { name: 'File' }));
    const dlg = await screen.findByRole('dialog', { name: 'File for B03' });
    await user.click(within(dlg).getByRole('button', { name: 'Make a file for B03' }));
    expect(await screen.findByText(/kite-B03-from-head-office-\d+\.kitesync is ready/)).toBeInTheDocument();
  });

  it('at a branch server shows the link with head office, what waits to go up, a newer-version stop, and takes a fresh copy on request', async () => {
    const user = userEvent.setup();
    const api = await owner();
    const calls: string[] = [];
    api.syncStatus = async () => ({
      role: 'branch', serverId: 's2', protocol: '1.0', eventSchema: 1, failed: 0, conflicts: [{ kind: 'version_gate', count: 1 }], recent: [],
      link: { mainUrl: 'https://ho.alnoor.om:8443', heartbeatOkAt: null, heartbeatError: 'unreachable', pushOkAt: new Date(Date.now() - 3600e3).toISOString(), pullOkAt: null,
        error: 'Head office did not answer.', failures: 4, nextAttemptAt: new Date(Date.now() + 60e3).toISOString(), behind: false, revoked: false },
      up: { latestSeq: 420, ackedSeq: 408, pending: 12, oldestPendingAt: new Date(Date.now() - 50 * 60e3).toISOString() },
      down: { storedSeq: 900, appliedSeq: 880, waiting: 20, gateSeq: 881, gateSchema: 2 },
    });
    api.syncNow = async () => { calls.push('now'); return { run: { pushed: 12, pulled: 3, acked: 420, downstreamAt: 903 }, applied: { applied: 3, failed: 0, gated: true } }; };
    api.rebaseline = async () => { calls.push('rebase'); return { seq: 903, tables: 43 }; };
    render(<App api={api} initialPath="/app/sync" lang="en" />);
    expect(await screen.findByRole('heading', { name: 'Link with head office' })).toBeInTheDocument();
    expect(screen.getByText('Not connected')).toBeInTheDocument();
    expect(screen.getByText(/Head office sent changes in a newer shape \(event 881, shape 2; this server understands 1\)/)).toBeInTheDocument();
    expect(screen.getByText(/Last attempt failed: Head office did not answer. \(4 in a row\)/)).toBeInTheDocument();
    expect(screen.getByText('408 / 420')).toBeInTheDocument();
    expect(screen.getByText('50 min')).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Synchronise now' }));
    expect(await screen.findByText('Synchronised: 12 sent, 3 received, 3 applied.')).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Take a fresh copy from head office' }));
    const dlg = await screen.findByRole('dialog', { name: 'Take a fresh copy from head office' });
    expect(within(dlg).getByText(/sales, stock, receipts and customers are not touched/)).toBeInTheDocument();
    await user.click(within(dlg).getByRole('button', { name: 'Replace head office data' }));
    expect(await screen.findByText(/took a fresh copy of head office’s data: 43 tables, as of head office event 903/)).toBeInTheDocument();
    expect(calls).toEqual(['now', 'rebase']);
    expect(screen.getByRole('button', { name: 'Make a file for head office' })).toBeInTheDocument();
  });

  it('is in Arabic, right to left', async () => {
    const api = await owner();
    render(<App api={api} initialPath="/app/sync" lang="ar" />);
    expect(await screen.findByRole('heading', { name: 'المزامنة' })).toBeInTheDocument();
    expect(await screen.findByRole('heading', { name: 'التعارضات' })).toBeInTheDocument();
    expect(document.documentElement.dir).toBe('rtl');
  });
});

describe('transfers between branches (Phase 12)', () => {
  it('receives what arrived of a transfer from Sohar, and the receiver writes off what it broke', async () => {
    const user = userEvent.setup();
    const api = await owner();
    const before = await stockOf(api, 'USB-C');
    render(<App api={api} initialPath="/app/transfers" lang="en" />);
    expect(await screen.findByRole('heading', { name: 'Transfers' })).toBeInTheDocument();
    await user.click(await screen.findByRole('link', { name: 'TR-B02-2026-000012' }));
    expect(await screen.findByRole('heading', { name: 'Transfer TR-B02-2026-000012' })).toBeInTheDocument();
    expect(screen.getByText('On the way')).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Receive' }));
    const dlg = await screen.findByRole('dialog', { name: 'Receive' });
    const first = within(dlg).getAllByLabelText('Arrived')[0]!;
    await user.clear(first); await user.type(first, '5');
    expect(within(dlg).getByRole('checkbox', { name: 'Nothing more is coming' })).toBeChecked();
    await user.click(within(dlg).getByRole('button', { name: 'Receive' }));
    expect(await screen.findByText('Received. The sending branch sees it at the next synchronisation.')).toBeInTheDocument();
    expect(await screen.findByText('Short')).toBeInTheDocument();
    expect(await stockOf(api, 'USB-C')).toBe(before + 5);

    await user.click(screen.getByRole('button', { name: 'Damaged here (receiver)' }));
    const wo = await screen.findByRole('dialog', { name: 'Damaged here (receiver)' });
    expect(within(wo).getByRole('button', { name: 'Write off' })).toBeDisabled();
    await user.type(within(wo).getByLabelText('Reason'), 'Dropped while unpacking');
    await user.click(within(wo).getByRole('button', { name: 'Write off' }));
    expect(await screen.findByText('Written off.')).toBeInTheDocument();
    expect(await screen.findByText('Closed', { selector: '.badge' })).toBeInTheDocument();
    expect(screen.getByText('Dropped while unpacking')).toBeInTheDocument();
  });

  it('sends stock to Nizwa: it leaves this branch at once and is on the way', async () => {
    const user = userEvent.setup();
    const api = await owner();
    const before = await stockOf(api, 'Screen guard');
    render(<App api={api} initialPath="/app/transfers?direction=out" lang="en" />);
    expect(await screen.findByText('TR-B01-2026-000007')).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Send stock' }));
    const dlg = await screen.findByRole('dialog', { name: 'Send stock' });
    const toSel = within(dlg).getByLabelText('To') as HTMLSelectElement;
    const nizwa = (await within(toSel).findByRole('option', { name: /B03 · Nizwa/ })) as HTMLOptionElement;
    expect(within(toSel).queryByRole('option', { name: /B01/ })).not.toBeInTheDocument();
    expect(within(dlg).getByRole('button', { name: 'Send' })).toBeDisabled();
    await user.selectOptions(toSel, nizwa.value);
    await user.type(within(dlg).getByLabelText('Find an item'), 'Screen guard');
    await user.click(await within(dlg).findByRole('button', { name: /Screen guard/ }));
    const qty = within(dlg).getByLabelText('Quantity');
    await user.clear(qty); await user.type(qty, '3');
    await user.click(within(dlg).getByRole('button', { name: 'Send' }));
    expect(await screen.findByRole('heading', { name: /Transfer TR-B01-/ })).toBeInTheDocument();
    expect(screen.getByText('On the way')).toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Receive' })).not.toBeInTheDocument();
    expect(await stockOf(api, 'Screen guard')).toBe(before - 3);
  });
});
