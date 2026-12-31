import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { App } from '../App';
import { createMockApi } from '../mock';

const OWNER_PW = 'Muscat-Ruwi-2026!';
const KEY = 'ABCD-EFGH-IJKL-MNOP-QRST-UVWX-YZ23-4567-ABCD-EFGH-IJKL-MNOP-QRST';
const backup = () => new File([new Uint8Array([75, 73, 84, 69, 66, 65, 75, 49])], 'kite-1a2b3c4d-logical-20261231-020000.kbak', { type: 'application/octet-stream' });

describe('moving KITE to a new PC by restoring a backup (0.13.1)', () => {
  it('restores a backup from the first screen: the business, the licence and what happens to the old PC', async () => {
    const user = userEvent.setup();
    const api = createMockApi({ configured: false });
    render(<App api={api} initialPath="/setup" lang="en" />);
    await user.click(await screen.findByRole('button', { name: /Restore from a backup/ }));
    expect(screen.getByRole('heading', { name: 'Restore a backup on this PC' })).toBeInTheDocument();
    const restore = screen.getByRole('button', { name: 'Restore' });
    expect(restore).toBeDisabled();
    await user.type(screen.getByLabelText(/Setup code/), 'ABCD2345');
    await user.upload(screen.getByLabelText(/Backup file/), backup());
    // A key that does not open the backup is refused, with the reason.
    await user.type(screen.getByLabelText(/Recovery key/), 'AAAA' + KEY.slice(4));
    await user.click(restore);
    expect(await screen.findByText(/This recovery key does not open this backup/)).toBeInTheDocument();
    await user.clear(screen.getByLabelText(/Recovery key/));
    await user.type(screen.getByLabelText(/Recovery key/), KEY);
    await user.click(screen.getByRole('button', { name: 'Restore' }));
    const done = await screen.findByTestId('restored');
    expect(screen.getByRole('heading', { name: 'KITE is now on this PC' })).toBeInTheDocument();
    expect(within(done).getByText('Al Noor Mobiles LLC')).toBeInTheDocument();
    expect(within(done).getByText(/SHOP-PC-OLD/)).toBeInTheDocument();
    expect(within(done).getByText(/^Licensed, until \d{4}-\d{2}-\d{2}$/)).toBeInTheDocument();
    expect(within(done).getByText(/The old PC stops at its next contact with Nextdab/)).toBeInTheDocument();
    expect(done.querySelector('[data-note="after_backup"]')?.textContent).toMatch(/after this backup was made is not here/);
    expect(done.querySelector('[data-note="point_tills"]')).not.toBeNull();
    expect(within(done).getByRole('link', { name: 'Sign in' }).getAttribute('href')).toBe('/login');
    expect((await api.setupStatus()).configured).toBe(true);
  });

  it('the old PC only says that KITE moved, in English and in Arabic', async () => {
    const moved = { at: '2026-12-31T08:15:00Z', reason: 'nextdab' as const };
    const { unmount } = render(<App api={createMockApi({ configured: true, moved })} initialPath="/login" lang="en" />);
    expect(await screen.findByRole('heading', { name: 'This KITE was moved to another PC' })).toBeInTheDocument();
    expect(screen.getByTestId('moved').textContent).toMatch(/restored on another PC, which Nextdab now knows/);
    expect(screen.queryByLabelText(/Password/)).toBeNull();
    unmount();
    render(<App api={createMockApi({ configured: true, moved: { ...moved, reason: 'head_office' } })} initialPath="/login" lang="ar" />);
    expect(await screen.findByRole('heading', { name: 'نُقل كايت هذا إلى جهاز آخر' })).toBeInTheDocument();
    expect(screen.getByTestId('moved').textContent).toMatch(/يعرفه المكتب الرئيسي الآن على أنه خادم هذا الفرع/);
  });

  it('a restored branch server shows that it must reach head office, finishes the move, and takes head office’s new address', async () => {
    const user = userEvent.setup();
    const api = createMockApi({ configured: true, restored: 'branch', moveUnfinished: true });
    await api.login('owner', OWNER_PW);
    render(<App api={api} initialPath="/app/servers" lang="en" />);
    expect(await screen.findByTestId('move-banner')).toHaveTextContent(/has not reached head office yet/);
    const panel = await screen.findByTestId('move-panel');
    expect(within(panel).getByText(/from a backup made .* on SHOP-PC-OLD/)).toBeInTheDocument();
    expect(within(panel).getByText(/Last try: Head office did not answer/)).toBeInTheDocument();
    await user.click(within(panel).getByRole('button', { name: 'Finish the move' }));
    expect(await within(panel).findByText('The move is finished: new certificate from head office, 3 events taken back.')).toBeInTheDocument();
    await waitFor(() => expect(screen.queryByTestId('move-banner')).toBeNull());
    const address = screen.getByRole('heading', { name: 'Head office address' }).closest('.card') as HTMLElement;
    const field = within(address).getByLabelText(/Head office address/);
    await user.clear(field);
    await user.type(field, 'https://other.example:5443');
    await user.click(within(address).getByRole('button', { name: 'Change the address' }));
    expect(await within(address).findByRole('alert')).toHaveTextContent(/not this business’s head office.*SRV-007/);
    await user.clear(field);
    await user.type(field, 'https://192.168.20.7:5443');
    await user.click(within(address).getByRole('button', { name: 'Change the address' }));
    expect(await within(address).findByText('Head office is now reached at https://192.168.20.7:5443.')).toBeInTheDocument();
  });

  it('a head office restored here says Nextdab confirmed the move and where its sync numbers go on', async () => {
    const api = createMockApi({ configured: true, restored: 'combined' });
    await api.login('owner', OWNER_PW);
    render(<App api={api} initialPath="/app/servers" lang="ar" />);
    const panel = await screen.findByTestId('move-panel');
    expect(within(panel).getByRole('heading', { name: 'نُقل إلى هذا الجهاز' })).toBeInTheDocument();
    expect(within(panel).getByText(/أكدت نكستداب النقل/)).toBeInTheDocument();
    expect(within(panel).getByText(/1000001200/)).toBeInTheDocument();
    expect(screen.queryByTestId('move-banner')).toBeNull();
  });
});
