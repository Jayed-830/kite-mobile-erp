import { useState } from 'react';
import { Link } from 'react-router-dom';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { can, type MovedAway, type RestoreResult } from '@kite/api';
import { useI18n } from '@kite/i18n';
import { Alert, Button, Card, TextField } from '@kite/ui';
import { ErrorBox, formatDateTime, useApi, useAuth } from '../core';
import { AuthFrame } from './Login';

/**
 * 0.13.1: the first screen of a new PC can restore a backup of the old one. Everything comes here (the data, the users, the settings,
 * the keys and certificates, the server's identity and the licence), and the old PC stops by itself once this one has taken over.
 */
export function RestoreBackup({ onBack }: { onBack: () => void }) {
  const api = useApi();
  const { t } = useI18n();
  const [setupCode, setSetupCode] = useState('');
  const [recoveryKey, setRecoveryKey] = useState('');
  const [file, setFile] = useState<File | null>(null);
  const restore = useMutation({ mutationFn: () => api.restoreBackup(file!, setupCode.trim().toUpperCase(), recoveryKey.trim()) });
  const r = restore.data;
  if (r) return <Restored result={r} />;
  const keyOk = recoveryKey.replace(/[^A-Za-z0-9]/g, '').length === 52;
  return (
    <AuthFrame title={t('move.title')} wide>
      <div className="wide-card stack" style={{ width: '100%' }}>
        <p className="muted" style={{ margin: 0 }}>{t('move.intro')}</p>
        <Alert tone="info">{t('move.fresh')}</Alert>
        <div className="grid-2">
          <TextField label={t('setup.code')} help={t('setup.codeHelp')} value={setupCode} onChange={(e) => setSetupCode(e.target.value)} maxLength={8} dir="ltr" required autoFocus />
          <div className="field">
            <label htmlFor="restore-file">{t('move.file')}<span aria-hidden="true"> *</span></label>
            <input id="restore-file" type="file" accept=".kbak" className="input" aria-describedby="restore-file-d" onChange={(e) => setFile(e.target.files?.[0] ?? null)} />
            <span id="restore-file-d" className="help">{t('move.fileHelp')}</span>
          </div>
        </div>
        <TextField label={t('move.recoveryKey')} help={t('move.recoveryKeyHelp')} value={recoveryKey} onChange={(e) => setRecoveryKey(e.target.value)} dir="ltr"
          autoComplete="off" spellCheck={false} required />
        {restore.isPending && <Alert tone="info">{t('move.working')}</Alert>}
        <ErrorBox error={restore.error} />
        <div className="row">
          <Button onClick={onBack} disabled={restore.isPending}>{t('app.back')}</Button>
          <span className="spacer" />
          <Button variant="primary" busy={restore.isPending} disabled={setupCode.trim().length !== 8 || !file || !keyOk} onClick={() => restore.mutate()}>{t('move.start')}</Button>
        </div>
      </div>
    </AuthFrame>
  );
}

function Restored({ result: r }: { result: RestoreResult }) {
  const { t, lang } = useI18n();
  const row = (label: string, value: React.ReactNode) => <div><dt className="muted">{label}</dt><dd style={{ margin: 0 }}>{value}</dd></div>;
  return (
    <AuthFrame title={t('move.doneTitle')} wide>
      <div className="wide-card stack" style={{ width: '100%' }} data-testid="restored">
        <dl className="grid-2" style={{ margin: 0 }}>
          {row(t('move.business'), r.businessName ?? '—')}
          {row(t('move.server'), <>{t(`servers.roles.${r.role}`)}{r.branchCode ? <> · <span className="ltr">{r.branchCode}</span></> : null}{r.serverName ? ` · ${r.serverName}` : ''}</>)}
          {row(t('move.madeAt'), formatDateTime(r.backupMadeAt, lang))}
          {row(t('move.fromPc'), <span className="ltr">{r.fromMachine} (KITE {r.fromVersion})</span>)}
          {row(t('move.licence'), r.licensedUntil ? t('move.licenceUntil', { state: t(`licence.states.${r.licenceState}`), date: r.licensedUntil }) : t(`licence.states.${r.licenceState}`))}
          {row(t('move.keys'), r.keysRestored)}
        </dl>
        <Alert tone="success">{r.oldPc === 'nextdab' ? t('move.oldPcNextdab') : t('move.oldPcHeadOffice')}</Alert>
        {r.eventsRecovered ? <Alert tone="info">{t('move.recovered', { count: r.eventsRecovered })}</Alert> : null}
        <ul className="stack" style={{ margin: 0, paddingInlineStart: 20 }}>
          {r.notes.map((n) => <li key={n} data-note={n}>{t(`move.notes.${n}`)}</li>)}
        </ul>
        <div className="row"><span className="spacer" /><Link className="btn btn-primary" to="/login">{t('move.signIn')}</Link></div>
      </div>
    </AuthFrame>
  );
}

/** The old PC: KITE was moved to another one. It only says so. */
export function MovedPage({ moved }: { moved: MovedAway }) {
  const { t, lang } = useI18n();
  return (
    <AuthFrame title={t('move.movedTitle')}>
      <div className="stack" data-testid="moved">
        <Alert tone="error">{t(moved.reason === 'head_office' ? 'move.movedHeadOffice' : 'move.movedNextdab', { date: formatDateTime(moved.at, lang) })}</Alert>
        <p style={{ margin: 0 }}>{t('move.movedWhat')}</p>
      </div>
    </AuthFrame>
  );
}

/** Servers page: how this server came to this PC, and on a branch server finishing the move and head office's address. */
export function MovePanel({ role }: { role: string }) {
  const api = useApi();
  const qc = useQueryClient();
  const { me } = useAuth();
  const { t, lang } = useI18n();
  const data = useQuery({ queryKey: ['relocation'], queryFn: () => api.relocation(), refetchInterval: 30_000 });
  const finish = useMutation({ mutationFn: () => api.finishMove(), onSuccess: async () => { await qc.invalidateQueries({ queryKey: ['relocation'] }); await qc.invalidateQueries({ queryKey: ['relocation-status'] }); } });
  const [url, setUrl] = useState('https://');
  const address = useMutation({ mutationFn: () => api.changeHeadOfficeAddress(url.trim()), onSuccess: () => qc.invalidateQueries({ queryKey: ['servers'] }) });
  const manage = can(me, 'SERVERS.MANAGE');
  const r = data.data;
  if (!r) return null;
  const restored = !!r.restoredAt;
  if (!restored && role !== 'branch') return null;
  return (
    <div className="grid-2">
      {restored && (
        <Card>
          <div className="stack" data-testid="move-panel">
            <h2>{t('move.panelTitle')}</h2>
            <p style={{ margin: 0 }}>{t('move.panelIntro', { machine: r.machine, madeAt: formatDateTime(r.backupMadeAt, lang), from: r.fromMachine ?? '?' })}</p>
            {r.nextdab && <Alert tone={r.nextdab.waiting ? 'warning' : 'success'}>{r.nextdab.waiting ? t('move.nextdabWaiting') : t('move.nextdabDone', { date: formatDateTime(r.nextdab.confirmedAt, lang) })}</Alert>}
            {r.numberingJump && <p className="muted" style={{ margin: 0 }}>{t('move.jump', { next: r.numberingJump.next })}</p>}
            {r.branch && (r.branch.unfinished
              ? <>
                  <Alert tone="warning">{t('move.branchUnfinished')}{r.branch.error ? <> {t('move.branchError', { error: r.branch.error })}</> : null}</Alert>
                  {manage && <div><Button variant="primary" busy={finish.isPending} onClick={() => finish.mutate()}>{t('move.finish')}</Button></div>}
                </>
              : <Alert tone="success">{t('move.branchDone', { date: formatDateTime(r.branch.rekeyedAt, lang) })}</Alert>)}
            {finish.data?.finished && <Alert tone="success">{t('move.finished', { count: finish.data.recoveredEvents ?? 0 })}</Alert>}
            <ErrorBox error={finish.error} />
          </div>
        </Card>
      )}
      {role === 'branch' && manage && (
        <Card>
          <div className="stack">
            <h2>{t('move.addressTitle')}</h2>
            <p className="muted" style={{ margin: 0 }}>{t('move.addressHelp')}</p>
            <TextField label={t('setup.mainUrl')} value={url} onChange={(e) => { setUrl(e.target.value); address.reset(); }} dir="ltr" />
            <div><Button busy={address.isPending} disabled={!/^https:\/\/.+/.test(url.trim())} onClick={() => address.mutate()}>{t('move.addressSave')}</Button></div>
            {address.data && <Alert tone="success">{t('move.addressSaved', { url: address.data.mainUrl })}</Alert>}
            <ErrorBox error={address.error} />
          </div>
        </Card>
      )}
    </div>
  );
}

/** Every page of a restored branch server that has not reached head office yet: it does not trade until it has. */
export function MoveBanner() {
  const api = useApi();
  const { me } = useAuth();
  const { t } = useI18n();
  const s = useQuery({ queryKey: ['relocation-status'], queryFn: () => api.relocationStatus(), refetchInterval: 60_000, enabled: !!me });
  if (!s.data?.unfinished) return null;
  return (
    <div style={{ marginBlockEnd: 16 }} data-testid="move-banner">
      <Alert tone="warning">{t('move.banner')} {can(me, 'SETTINGS.VIEW') && <Link to="/app/servers">{t('move.bannerLink')}</Link>}</Alert>
    </div>
  );
}
