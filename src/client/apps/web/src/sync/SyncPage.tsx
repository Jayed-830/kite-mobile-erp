import { useRef, useState } from 'react';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import {
  can, type BranchSyncStatus, type ConflictAction, type HeadOfficeSyncStatus, type SyncBatchLog, type SyncBranchRow, type SyncConflict, type SyncEventRow,
} from '@kite/api';
import { useI18n } from '@kite/i18n';
import { Alert, Badge, Button, Card, DataTable, Modal, PageHeader, SelectField, TextField } from '@kite/ui';
import { ErrorBox, formatDateTime, useApi, useAuth } from '../core';
import { download } from '../purchasing/bits';

const ago = (iso: string | null | undefined) => (iso ? Math.max(0, Math.round((Date.now() - new Date(iso).getTime()) / 60000)) : null);
const kb = (bytes: number) => (bytes < 1024 ? `${bytes} B` : bytes < 1024 * 1024 ? `${(bytes / 1024).toFixed(1)} KB` : `${(bytes / 1024 / 1024).toFixed(1)} MB`);

/**
 * Synchronisation (blueprint 7, 8, 21): at head office, every branch server's state (what it has sent, what waits for it, problems);
 * at a branch server, its link with head office. Both: conflicts to settle, events that could not be applied, and the .kitesync
 * files that carry the same batches when the network is down.
 */
export function SyncPage() {
  const api = useApi();
  const { me } = useAuth();
  const { t } = useI18n();
  const status = useQuery({ queryKey: ['syncStatus'], queryFn: () => api.syncStatus(), refetchInterval: 15000 });
  const [msg, setMsg] = useState<string | null>(null);
  const s = status.data;
  return (
    <div className="stack">
      <PageHeader title={t('sync.title')}>
        {s && <span className="muted">{t('sync.protocol', { protocol: s.protocol, schema: s.eventSchema })}</span>}
      </PageHeader>
      {msg && <Alert tone="success">{msg}</Alert>}
      <ErrorBox error={status.error} />
      {s?.role === 'branch' && <BranchLink s={s} onMsg={setMsg} />}
      {s && s.role !== 'branch' && <HeadOffice s={s} onMsg={setMsg} />}
      {s && <Conflicts canManage={can(me, 'SYNC.MANAGE')} onMsg={setMsg} />}
      {s && s.failed > 0 && <FailedEvents />}
      {s && <Recent rows={s.recent} />}
    </div>
  );
}

function Fig({ label, value, tone }: { label: string; value: React.ReactNode; tone?: 'neg' }) {
  return <div className="fig stat"><span className="muted">{label}</span><strong className={`num${tone ? ` ${tone}` : ''}`}>{value}</strong></div>;
}

function BranchLink({ s, onMsg }: { s: BranchSyncStatus; onMsg: (m: string) => void }) {
  const api = useApi();
  const qc = useQueryClient();
  const { me } = useAuth();
  const { t, lang } = useI18n();
  const [confirm, setConfirm] = useState(false);
  const refresh = () => void qc.invalidateQueries({ queryKey: ['syncStatus'] });
  const now = useMutation({
    mutationFn: () => api.syncNow(),
    onSuccess: (r) => { onMsg(t('sync.synced', { up: r.run?.pushed ?? 0, down: r.run?.pulled ?? 0, applied: r.applied.applied })); refresh(); },
  });
  const rebase = useMutation({
    mutationFn: () => api.rebaseline(),
    onSuccess: (r) => { setConfirm(false); onMsg(t('sync.rebased', { tables: r.tables, seq: r.seq })); refresh(); },
  });
  const l = s.link;
  const waitMin = ago(s.up.oldestPendingAt);
  const online = !l.error && l.pushOkAt != null && (ago(l.pushOkAt) ?? 99) < 5;
  return (
    <>
      <Card>
        <div className="row">
          <h2 className="grow">{t('sync.link.title')}</h2>
          <Badge tone={l.revoked ? 'danger' : online ? 'success' : 'warning'}>{l.revoked ? t('sync.link.revoked') : online ? t('sync.link.online') : t('sync.link.offline')}</Badge>
        </div>
        {l.behind && <Alert tone="error">{t('sync.link.behind')}</Alert>}
        {s.down.gateSeq != null && <Alert tone="warning">{t('sync.link.gate', { seq: s.down.gateSeq, schema: s.down.gateSchema ?? '?', mine: s.eventSchema })}</Alert>}
        {l.error && <Alert tone="warning">{t('sync.link.error', { error: l.error, failures: l.failures })}{l.nextAttemptAt ? ` ${t('sync.link.next', { at: formatDateTime(l.nextAttemptAt, lang) })}` : ''}</Alert>}
        <dl className="kv">
          <dt>{t('sync.link.headOffice')}</dt><dd className="ltr">{l.mainUrl ?? '—'}</dd>
          <dt>{t('sync.link.lastUp')}</dt><dd>{formatDateTime(l.pushOkAt, lang) || '—'}</dd>
          <dt>{t('sync.link.lastDown')}</dt><dd>{formatDateTime(l.pullOkAt, lang) || '—'}</dd>
          <dt>{t('sync.link.heartbeat')}</dt><dd>{formatDateTime(l.heartbeatOkAt, lang) || '—'}</dd>
        </dl>
        <div className="row figures-row">
          <Fig label={t('sync.up.pending')} value={s.up.pending} tone={s.up.pending > 0 && (waitMin ?? 0) > 15 ? 'neg' : undefined} />
          <Fig label={t('sync.up.oldest')} value={waitMin == null ? '—' : t('sync.minutes', { n: waitMin })} />
          <Fig label={t('sync.up.acked')} value={`${s.up.ackedSeq} / ${s.up.latestSeq}`} />
          <Fig label={t('sync.down.applied')} value={s.down.appliedSeq} />
          <Fig label={t('sync.down.waiting')} value={s.down.waiting} />
          <Fig label={t('sync.failed')} value={s.failed} tone={s.failed > 0 ? 'neg' : undefined} />
        </div>
        {can(me, 'SYNC.MANAGE') && (
          <div className="row">
            <Button variant="primary" busy={now.isPending} onClick={() => now.mutate()}>{t('sync.now')}</Button>
            <Button onClick={() => setConfirm(true)}>{t('sync.rebaseline')}</Button>
          </div>
        )}
        <ErrorBox error={now.error} />
      </Card>
      {can(me, 'SYNC.MANAGE') && <FileTransport target={null} onMsg={onMsg} />}
      {confirm && (
        <Modal open title={t('sync.rebaseline')} onClose={() => setConfirm(false)}
          footer={<><Button onClick={() => setConfirm(false)}>{t('app.cancel')}</Button><Button variant="danger" busy={rebase.isPending} onClick={() => rebase.mutate()}>{t('sync.rebaselineGo')}</Button></>}>
          <p>{t('sync.rebaselineHelp')}</p>
          <ErrorBox error={rebase.error} />
        </Modal>
      )}
    </>
  );
}

function HeadOffice({ s, onMsg }: { s: HeadOfficeSyncStatus; onMsg: (m: string) => void }) {
  const { me } = useAuth();
  const { t, pick, lang } = useI18n();
  const [fileFor, setFileFor] = useState<SyncBranchRow | null>(null);
  const conflicts = s.conflicts.reduce((n, c) => n + c.count, 0);
  return (
    <>
      <div className="row figures-row">
        <Fig label={t('sync.ho.servers')} value={s.branches.filter((b) => b.status === 'active').length} />
        <Fig label={t('sync.ho.online')} value={s.branches.filter((b) => b.online).length} />
        <Fig label={t('sync.ho.latest')} value={s.outbox.latestSeq} />
        <Fig label={t('sync.failed')} value={s.failed} tone={s.failed > 0 ? 'neg' : undefined} />
        <Fig label={t('sync.conflicts.open')} value={conflicts} tone={conflicts > 0 ? 'neg' : undefined} />
      </div>
      <Card>
        <h2>{t('sync.ho.branches')}</h2>
        <DataTable<SyncBranchRow> rows={s.branches} rowKey={(b) => b.serverId} empty={t('sync.ho.none')}
          columns={[
            { key: 'b', header: t('sync.ho.branch'), render: (b) => <span><span className="ltr">{b.branchCode}</span> {pick(b.branchNameEn, b.branchNameAr)}<br /><small className="muted">{b.serverName}{b.appVersion ? ` · ${b.appVersion}` : ''}</small></span> },
            { key: 'o', header: t('app.status'), render: (b) => b.status !== 'active' ? <Badge tone="danger">{t('sync.ho.revoked')}</Badge> : <Badge tone={b.online ? 'success' : 'warning'}>{b.online ? t('sync.link.online') : t('sync.ho.lastSeen', { at: formatDateTime(b.lastSeenAt, lang) || '—' })}</Badge> },
            { key: 'u', header: t('sync.ho.up'), render: (b) => <span className="num">{b.upStoredSeq}{b.pendingAtBranch ? <span className="muted"> {t('sync.ho.pendingThere', { n: b.pendingAtBranch })}</span> : null}</span> },
            { key: 'w', header: t('sync.ho.oldest'), render: (b) => { const m = ago(b.oldestPendingAt); return b.pendingAtBranch && m != null ? <span className={m > 60 ? 'neg' : ''}>{t('sync.minutes', { n: m })}</span> : '—'; } },
            { key: 'd', header: t('sync.ho.down'), render: (b) => <span className="num">{b.downWaiting > 0 ? t('sync.ho.waiting', { n: b.downWaiting }) : t('sync.ho.upToDate')}</span> },
            { key: 'p', header: t('sync.ho.problems'), render: (b) => <span>{b.failed > 0 && <Badge tone="danger">{t('sync.ho.failedN', { n: b.failed })}</Badge>} {b.openConflicts > 0 && <Badge tone="warning">{t('sync.ho.conflictsN', { n: b.openConflicts })}</Badge>} {b.gateSeq != null && <Badge tone="warning">{t('sync.ho.gate')}</Badge>}{b.toApply > 0 ? <small className="muted"> {t('sync.ho.toApply', { n: b.toApply })}</small> : null}</span> },
            { key: 'h', header: t('sync.ho.lastHour'), render: (b) => <span className="num muted">{b.eventsLastHour} · {kb(b.bytesLastHour)}</span> },
            { key: 'f', header: '', render: (b) => can(me, 'SYNC.MANAGE') && b.status === 'active' ? <Button size="sm" onClick={() => setFileFor(b)}>{t('sync.file.button')}</Button> : null },
          ]} />
      </Card>
      {can(me, 'SYNC.MANAGE') && <FileTransport target={null} onMsg={onMsg} importOnly />}
      {fileFor && (
        <Modal open title={t('sync.file.forBranch', { code: fileFor.branchCode })} onClose={() => setFileFor(null)} footer={<Button onClick={() => setFileFor(null)}>{t('app.close')}</Button>}>
          <FileTransport target={fileFor} onMsg={(m) => { setFileFor(null); onMsg(m); }} exportOnly />
        </Modal>
      )}
    </>
  );
}

/** A .kitesync file: made here for the other side, or brought from it. */
function FileTransport({ target, onMsg, importOnly, exportOnly }: { target: SyncBranchRow | null; onMsg: (m: string) => void; importOnly?: boolean; exportOnly?: boolean }) {
  const api = useApi();
  const qc = useQueryClient();
  const { t } = useI18n();
  const input = useRef<HTMLInputElement>(null);
  const [file, setFile] = useState<File | null>(null);
  const make = useMutation({
    mutationFn: async () => { const f = await api.exportSyncFile(target?.serverId ?? null); await download(Promise.resolve(f.blob), f.name); return f.name; },
    onSuccess: (name) => onMsg(t('sync.file.made', { name })),
  });
  const load = useMutation({
    mutationFn: () => api.importSyncFile(file!),
    onSuccess: (r) => {
      setFile(null);
      if (input.current) input.current.value = '';
      onMsg(r.result === 'duplicate' ? t('sync.file.duplicate') : r.result === 'gap' ? (r.message ?? t('sync.file.gap')) : r.result === 'behind' ? t('sync.conflicts.text.sequence') : t('sync.file.loaded', { n: r.events, from: r.from }));
      void qc.invalidateQueries({ queryKey: ['syncStatus'] });
      void qc.invalidateQueries({ queryKey: ['syncConflicts'] });
    },
  });
  const body = (
    <div className="stack">
      <p className="muted">{t(target ? 'sync.file.helpHo' : exportOnly || !importOnly ? 'sync.file.helpBranch' : 'sync.file.helpImport')}</p>
      {!importOnly && <div className="row"><Button variant="primary" busy={make.isPending} onClick={() => make.mutate()}>{t(target ? 'sync.file.makeFor' : 'sync.file.make', { code: target?.branchCode ?? '' })}</Button></div>}
      {!exportOnly && (
        <div className="row">
          <input ref={input} type="file" accept=".kitesync" aria-label={t('sync.file.choose')} onChange={(e) => setFile(e.target.files?.[0] ?? null)} />
          <Button disabled={!file} busy={load.isPending} onClick={() => load.mutate()}>{t('sync.file.load')}</Button>
        </div>
      )}
      <ErrorBox error={make.error ?? load.error} />
    </div>
  );
  return exportOnly ? body : <Card><h2>{t('sync.file.title')}</h2>{body}</Card>;
}

const kindTone = (k: SyncConflict['kind']) => (k === 'security' || k === 'sequence' ? 'danger' : k === 'customer_duplicate' ? 'primary' : 'warning');

function Conflicts({ canManage, onMsg }: { canManage: boolean; onMsg: (m: string) => void }) {
  const api = useApi();
  const qc = useQueryClient();
  const { me } = useAuth();
  const { t, lang } = useI18n();
  const [status, setStatus] = useState('open');
  const [acting, setActing] = useState<{ c: SyncConflict; action: ConflictAction } | null>(null);
  const [note, setNote] = useState('');
  const list = useQuery({ queryKey: ['syncConflicts', status], queryFn: () => api.syncConflicts({ status: status || undefined }) });
  const resolve = useMutation({
    mutationFn: () => api.resolveConflict(acting!.c.id, acting!.action, note || null),
    onSuccess: (r) => {
      setActing(null);
      setNote('');
      onMsg(t(`sync.conflicts.done.${r.resolution}`));
      void qc.invalidateQueries({ queryKey: ['syncConflicts'] });
      void qc.invalidateQueries({ queryKey: ['syncStatus'] });
    },
  });
  const actions = (c: SyncConflict): ConflictAction[] => {
    if (c.status !== 'open' || !can(me, 'SYNC.CONFLICTS')) return [];
    switch (c.kind) {
      case 'failed_event': return canManage ? ['retry', 'dismiss'] : ['dismiss'];
      case 'customer_duplicate': return me?.serverRole === 'branch' ? [] : ['merge', 'keep'];
      default: return ['acknowledge'];
    }
  };
  const needsNote = (a: ConflictAction) => a === 'dismiss' || a === 'acknowledge';
  return (
    <Card>
      <div className="row">
        <h2 className="grow">{t('sync.conflicts.title')}</h2>
        <SelectField label={t('app.status')} value={status} onChange={(e) => setStatus(e.target.value)}>
          <option value="open">{t('sync.conflicts.statuses.open')}</option>
          <option value="resolved">{t('sync.conflicts.statuses.resolved')}</option>
          <option value="dismissed">{t('sync.conflicts.statuses.dismissed')}</option>
          <option value="">{t('purch.all')}</option>
        </SelectField>
      </div>
      <ErrorBox error={list.error} />
      <DataTable<SyncConflict> rows={list.data ?? []} rowKey={(c) => c.id} empty={t('sync.conflicts.none')}
        columns={[
          { key: 'k', header: t('sync.conflicts.kind'), render: (c) => <Badge tone={kindTone(c.kind)}>{t(`sync.conflicts.kinds.${c.kind}`)}</Badge> },
          { key: 'b', header: t('sync.ho.branch'), render: (c) => <span className="ltr">{c.branchCode ?? c.originServerName ?? '—'}</span> },
          { key: 'w', header: t('sync.conflicts.what'), render: (c) => <ConflictText c={c} /> },
          { key: 'o', header: t('sync.conflicts.opened'), render: (c) => formatDateTime(c.openedAt, lang) },
          {
            key: 'a', header: t('app.actions'), render: (c) => c.status === 'open'
              ? <span className="row">{actions(c).map((a) => <Button key={a} size="sm" variant={a === 'retry' || a === 'merge' ? 'primary' : 'default'} onClick={() => setActing({ c, action: a })}>{t(`sync.conflicts.actions.${a}`)}</Button>)}</span>
              : <small className="muted">{t(`sync.conflicts.done.${c.resolution ?? 'acknowledged'}`)}{c.resolutionNote ? ` · ${c.resolutionNote}` : ''}</small>,
          },
        ]} />
      {acting && (
        <Modal open title={t(`sync.conflicts.actions.${acting.action}`)} onClose={() => setActing(null)}
          footer={<><Button onClick={() => setActing(null)}>{t('app.cancel')}</Button><Button variant="primary" disabled={needsNote(acting.action) && !note.trim()} busy={resolve.isPending} onClick={() => resolve.mutate()}>{t('app.yes')}</Button></>}>
          <div className="stack">
            <p>{t(`sync.conflicts.confirm.${acting.action}`)}</p>
            <ConflictText c={acting.c} />
            <TextField label={needsNote(acting.action) ? t('sync.conflicts.noteRequired') : t('sync.conflicts.note')} value={note} onChange={(e) => setNote(e.target.value)} />
            <ErrorBox error={resolve.error} />
          </div>
        </Modal>
      )}
    </Card>
  );
}

function ConflictText({ c }: { c: SyncConflict }) {
  const { t } = useI18n();
  const d = c.details as Record<string, unknown>;
  switch (c.kind) {
    case 'failed_event':
      return <span>{t('sync.conflicts.text.failed', { seq: c.originSeq ?? '?' })}<br /><small className="muted ltr">{c.eventError ?? String(d.error ?? '')}</small></span>;
    case 'customer_duplicate': {
      const a = d.customer as { number?: string; name?: string } | undefined;
      const b = d.other as { number?: string; name?: string } | undefined;
      return <span>{t('sync.conflicts.text.customer', { a: `${a?.name ?? ''} (${a?.number ?? ''})`, b: `${b?.name ?? ''} (${b?.number ?? ''})`, phone: String(d.phone ?? '') })}</span>;
    }
    case 'version_gate':
      return <span>{t('sync.conflicts.text.gate', { schema: String(d.eventSchema ?? '?'), mine: String(d.ourSchema ?? '?') })}</span>;
    case 'security':
      return <span>{t('sync.conflicts.text.security')}<br /><small className="muted ltr">{JSON.stringify(d)}</small></span>;
    default:
      return <span>{t('sync.conflicts.text.sequence')}</span>;
  }
}

function FailedEvents() {
  const api = useApi();
  const { t, lang } = useI18n();
  const list = useQuery({ queryKey: ['syncEvents', 'failed'], queryFn: () => api.syncEvents('failed') });
  return (
    <Card>
      <h2>{t('sync.events.title')}</h2>
      <p className="muted">{t('sync.events.help')}</p>
      <DataTable<SyncEventRow> rows={list.data ?? []} rowKey={(e) => e.eventId} empty={t('sync.events.none')}
        columns={[
          { key: 'f', header: t('sync.events.from'), render: (e) => <span className="ltr">{e.branchCode ?? e.originServerName}</span> },
          { key: 's', header: t('sync.events.seq'), render: (e) => <span className="num">{e.originSeq}</span> },
          { key: 't', header: t('sync.events.tables'), render: (e) => <small className="ltr">{e.tables} ({e.rows})</small> },
          { key: 'e', header: t('sync.events.error'), render: (e) => <small className="ltr">{e.error}</small> },
          { key: 'r', header: t('sync.events.received'), render: (e) => formatDateTime(e.receivedAt, lang) },
        ]} />
    </Card>
  );
}

function Recent({ rows }: { rows: SyncBatchLog[] }) {
  const { t, lang } = useI18n();
  return (
    <Card>
      <h2>{t('sync.recent.title')}</h2>
      <DataTable<SyncBatchLog> rows={rows} rowKey={(r) => `${r.at}-${r.direction}-${r.fromSeq}`} empty={t('sync.recent.none')}
        columns={[
          { key: 'a', header: t('sync.recent.at'), render: (r) => formatDateTime(r.at, lang) },
          { key: 'd', header: t('sync.recent.direction'), render: (r) => t(`sync.recent.directions.${r.direction}`) },
          { key: 'p', header: t('sync.ho.branch'), render: (r) => <span className="ltr">{r.branchCode ?? r.peerName ?? ''}</span> },
          { key: 'r', header: t('sync.recent.result'), render: (r) => <Badge tone={r.result === 'ok' ? 'success' : r.result === 'duplicate' ? 'default' : 'warning'}>{t(`sync.recent.results.${r.result}`)}</Badge> },
          { key: 'n', header: t('sync.recent.events'), render: (r) => <span className="num">{r.count}{r.fromSeq != null ? <small className="muted"> ({r.fromSeq}–{r.toSeq})</small> : null}</span> },
          { key: 'b', header: t('sync.recent.size'), render: (r) => <span className="num muted">{kb(r.bytes)}{r.ms != null ? ` · ${r.ms} ms` : ''}</span> },
        ]} />
    </Card>
  );
}
