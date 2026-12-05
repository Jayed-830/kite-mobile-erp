import { useEffect, useState } from 'react';
import { Link, useNavigate, useParams, useSearchParams } from 'react-router-dom';
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query';
import { can, type PosItem, type TransferDetail, type TransferLine, type TransferRow, type TransferStage } from '@kite/api';
import { useI18n } from '@kite/i18n';
import { Alert, Badge, Button, Card, Checkbox, DataTable, Modal, PageHeader, SelectField, TextField } from '@kite/ui';
import { ErrorBox, formatDateTime, useApi, useAuth, workBranchId } from '../core';
import { fmt } from '../money';
import { BranchSelect, newId } from '../purchasing/bits';

const stageTone = (s: TransferStage) =>
  (s === 'closed' ? 'success' : s === 'short' ? 'danger' : s === 'received' ? 'primary' : 'warning') as 'success' | 'danger' | 'primary' | 'warning';

export function StageBadge({ stage }: { stage: TransferStage }) {
  const { t } = useI18n();
  return <Badge tone={stageTone(stage)}>{t(`trf.stage.${stage}`)}</Badge>;
}

/**
 * Transfers between branches (blueprint 16.4): what this branch sent and what is on its way to it. Stock leaves the sender into
 * goods in transit when it is sent; the receiver takes in what arrived; what never arrives is written off by the branch that bears it.
 */
export function TransfersPage() {
  const api = useApi();
  const { me } = useAuth();
  const { t, pick, lang } = useI18n();
  const nav = useNavigate();
  const [params, setParams] = useSearchParams();
  const direction = params.get('direction') === 'out' ? 'out' : 'in';
  const [branchId, setBranchId] = useState(me?.serverRole === 'branch' ? workBranchId(me) : '');
  const [sending, setSending] = useState(false);
  const [msg, setMsg] = useState<string | null>(null);
  const list = useQuery({ queryKey: ['transfers', direction, branchId], queryFn: () => api.transfers({ direction, branchId: branchId || undefined }) });
  return (
    <div className="stack">
      <PageHeader title={t('trf.title')}>{can(me, 'INV.TRANSFER') && <Button variant="primary" onClick={() => setSending(true)}>{t('trf.send')}</Button>}</PageHeader>
      <div className="tabs" role="tablist">
        {(['in', 'out'] as const).map((d) => <button key={d} role="tab" aria-selected={direction === d} className={`tab${direction === d ? ' active' : ''}`} onClick={() => setParams({ direction: d })}>{t(`trf.tabs.${d}`)}</button>)}
      </div>
      {msg && <Alert tone="success">{msg}</Alert>}
      {me?.serverRole !== 'branch' && <div className="row"><BranchSelect value={branchId} onChange={setBranchId} any={t('acct.allBranches')} /></div>}
      <ErrorBox error={list.error} />
      <Card>
        <DataTable<TransferRow> rows={list.data ?? []} rowKey={(r) => r.id} empty={t(direction === 'in' ? 'trf.noneIn' : 'trf.noneOut')}
          columns={[
            { key: 'n', header: t('acct.number'), render: (r) => <Link to={`/app/transfers/${r.id}`} className="ltr">{r.number}</Link> },
            { key: 'd', header: t('trf.sentAt'), render: (r) => formatDateTime(r.dispatchedAt, lang) },
            { key: 'f', header: t('trf.from'), render: (r) => <span><span className="ltr">{r.fromBranchCode}</span> {pick(r.fromBranchNameEn, r.fromBranchNameAr)}</span> },
            { key: 't', header: t('trf.to'), render: (r) => <span><span className="ltr">{r.toBranchCode}</span> {pick(r.toBranchNameEn, r.toBranchNameAr)}</span> },
            { key: 'l', header: t('trf.lines'), render: (r) => <span className="num">{r.lines}</span> },
            { key: 'v', header: t('trf.value'), render: (r) => <span className="num">{fmt(r.totalCost)}</span> },
            { key: 'o', header: t('trf.open'), render: (r) => <span className="num">{r.openQty > 0 ? r.openQty : '—'}</span> },
            { key: 's', header: t('app.status'), render: (r) => <StageBadge stage={r.stage} /> },
          ]} />
      </Card>
      {sending && <SendForm onClose={() => setSending(false)} onDone={(d) => { setSending(false); setMsg(t('trf.sent', { number: d.transfer.number })); nav(`/app/transfers/${d.transfer.id}`); }} />}
    </div>
  );
}

interface Draft { variantId: string; label: string; sku: string; qty: string; stock: number }

function SendForm({ onClose, onDone }: { onClose: () => void; onDone: (d: TransferDetail) => void }) {
  const api = useApi();
  const qc = useQueryClient();
  const { me } = useAuth();
  const { t, pick } = useI18n();
  const [fromId, setFromId] = useState(workBranchId(me));
  const [toId, setToId] = useState('');
  const [lines, setLines] = useState<Draft[]>([]);
  const [scans, setScans] = useState<string[]>([]);
  const [scan, setScan] = useState('');
  const [note, setNote] = useState('');
  const [id] = useState(newId());
  const dests = useQuery({ queryKey: ['transferDestinations'], queryFn: () => api.transferDestinations() });
  const qtyOk = lines.every((l) => Number(l.qty) > 0);
  const save = useMutation({
    mutationFn: () => api.dispatchTransfer({ id, fromBranchId: fromId, toBranchId: toId, note: note || null, lines: lines.map((l) => ({ variantId: l.variantId, qty: Number(l.qty) })), scans }),
    onSuccess: (d) => { void qc.invalidateQueries({ queryKey: ['transfers'] }); onDone(d); },
  });
  const addScan = () => { const v = scan.trim(); if (v && !scans.includes(v)) setScans([...scans, v]); setScan(''); };
  return (
    <Modal open title={t('trf.send')} onClose={onClose}
      footer={<><Button onClick={onClose}>{t('app.cancel')}</Button><Button variant="primary" disabled={!toId || toId === fromId || (lines.length === 0 && scans.length === 0) || !qtyOk} busy={save.isPending} onClick={() => save.mutate()}>{t('trf.sendGo')}</Button></>}>
      <div className="stack">
        <div className="grid-2">
          {me?.serverRole !== 'branch' && <BranchSelect label={t('trf.from')} value={fromId} onChange={setFromId} />}
          <SelectField label={t('trf.to')} value={toId} onChange={(e) => setToId(e.target.value)}>
            <option value="">{t('trf.chooseBranch')}</option>
            {(dests.data ?? []).filter((b) => b.id !== fromId).map((b) => <option key={b.id} value={b.id}>{b.code} · {pick(b.nameEn, b.nameAr)}</option>)}
          </SelectField>
        </div>
        <ItemSearch branchId={fromId} onPick={(i) => !lines.some((l) => l.variantId === i.variantId) && setLines([...lines, { variantId: i.variantId, label: pick(i.descriptionEn, i.descriptionAr), sku: i.sku, qty: '1', stock: i.stock }])} />
        {lines.length > 0 && (
          <table className="table">
            <thead><tr><th>{t('trf.item')}</th><th>{t('trf.inStock')}</th><th>{t('trf.qty')}</th><th /></tr></thead>
            <tbody>{lines.map((l, i) => (
              <tr key={l.variantId}>
                <td>{l.label} <span className="ltr muted">{l.sku}</span></td>
                <td className="num">{l.stock}</td>
                <td><TextField label="" aria-label={t('trf.qty')} value={l.qty} inputMode="decimal" dir="ltr" onChange={(e) => setLines(lines.map((x, k) => (k === i ? { ...x, qty: e.target.value } : x)))} /></td>
                <td><Button size="sm" variant="ghost" onClick={() => setLines(lines.filter((_, k) => k !== i))}>×</Button></td>
              </tr>))}
            </tbody>
          </table>
        )}
        <div className="row">
          <TextField label={t('trf.scan')} value={scan} onChange={(e) => setScan(e.target.value)} onKeyDown={(e) => { if (e.key === 'Enter') { e.preventDefault(); addScan(); } }} dir="ltr" />
          <Button onClick={addScan} disabled={!scan.trim()}>{t('trf.addScan')}</Button>
        </div>
        {scans.length > 0 && <div className="chips">{scans.map((s) => <span key={s} className="chip ltr">{s}<button type="button" className="chip-x" aria-label={t('app.close')} onClick={() => setScans(scans.filter((x) => x !== s))}>×</button></span>)}</div>}
        <TextField label={t('trf.note')} value={note} onChange={(e) => setNote(e.target.value)} />
        <p className="muted">{t('trf.sendHelp')}</p>
        <ErrorBox error={save.error} />
      </div>
    </Modal>
  );
}

/** Items in stock at the sending branch (phones go by their IMEI scans instead). */
function ItemSearch({ branchId, onPick }: { branchId: string; onPick: (i: PosItem) => void }) {
  const api = useApi();
  const { t, pick } = useI18n();
  const [q, setQ] = useState('');
  const [found, setFound] = useState<PosItem[]>([]);
  useEffect(() => {
    if (q.trim().length < 2) { setFound([]); return; }
    const h = setTimeout(() => { api.posItems(q, branchId, 20).then((xs) => setFound(xs.filter((x) => x.tracking === 'none' && x.productType !== 'service'))).catch(() => setFound([])); }, 200);
    return () => clearTimeout(h);
  }, [q, api, branchId]);
  return (
    <div className="stack">
      <TextField label={t('trf.findItem')} value={q} onChange={(e) => setQ(e.target.value)} dir="auto" />
      {found.length > 0 && <div className="picker-list">{found.map((i) => <button key={i.variantId} type="button" className="picker-item" onClick={() => { onPick(i); setQ(''); }}>{pick(i.descriptionEn, i.descriptionAr)} <span className="ltr muted">{i.sku}</span> <span className="num">{t('trf.stockN', { n: i.stock })}</span></button>)}</div>}
    </div>
  );
}

/** One transfer: its lines, receipts, write-offs and the journals behind them; receiving and writing off from here. */
export function TransferPage() {
  const { id = '' } = useParams();
  const api = useApi();
  const { me } = useAuth();
  const { t, pick, lang } = useI18n();
  const [receiving, setReceiving] = useState(false);
  const [writingOff, setWritingOff] = useState<{ line: TransferLine; side: 'sender' | 'receiver' } | null>(null);
  const [msg, setMsg] = useState<string | null>(null);
  const q = useQuery({ queryKey: ['transfer', id], queryFn: () => api.transfer(id) });
  const d = q.data;
  if (!d) return <ErrorBox error={q.error} />;
  const tr = d.transfer;
  const final = tr.final;
  const canReceive = d.canReceive && tr.status !== 'closed' && !final && tr.openQty > 0 && can(me, 'INV.TRANSFER');
  const canWriteOff = can(me, 'INV.TRANSFER.WRITE_OFF') && final && tr.status !== 'closed';
  return (
    <div className="stack">
      <PageHeader title={t('trf.one', { number: tr.number })}>
        <Link to={`/app/transfers?direction=${d.canSend ? 'out' : 'in'}`}><Button>{t('app.back')}</Button></Link>
        {canReceive && <Button variant="primary" onClick={() => setReceiving(true)}>{t('trf.receive')}</Button>}
      </PageHeader>
      {msg && <Alert tone="success">{msg}</Alert>}
      {tr.stage === 'short' && <Alert tone="warning">{t('trf.shortHelp')}</Alert>}
      {tr.stage === 'in_transit' && !d.canReceive && !d.canSend && <Alert tone="info">{t('trf.elsewhere')}</Alert>}
      <Card>
        <dl className="kv">
          <dt>{t('app.status')}</dt><dd><StageBadge stage={tr.stage} /></dd>
          <dt>{t('trf.from')}</dt><dd><span className="ltr">{tr.fromBranchCode}</span> {pick(tr.fromBranchNameEn, tr.fromBranchNameAr)}</dd>
          <dt>{t('trf.to')}</dt><dd><span className="ltr">{tr.toBranchCode}</span> {pick(tr.toBranchNameEn, tr.toBranchNameAr)}</dd>
          <dt>{t('trf.sentAt')}</dt><dd>{formatDateTime(tr.dispatchedAt, lang)}{d.journalNumber ? <span className="muted ltr"> · {d.journalNumber}</span> : null}</dd>
          <dt>{t('trf.value')}</dt><dd className="num">{fmt(tr.totalCost)}</dd>
          {tr.closedAt && <><dt>{t('trf.closedAt')}</dt><dd>{formatDateTime(tr.closedAt, lang)}</dd></>}
          {tr.note && <><dt>{t('trf.note')}</dt><dd>{tr.note}</dd></>}
        </dl>
      </Card>
      <Card>
        <h2>{t('trf.lines')}</h2>
        <DataTable<TransferLine> rows={d.lines} rowKey={(l) => l.id} empty="—"
          columns={[
            { key: 'i', header: t('trf.item'), render: (l) => <span>{pick(l.nameEn, l.nameAr)} <span className="ltr muted">{l.sku}</span>{l.identifiers ? <><br /><small className="ltr">{l.identifiers}</small></> : null}</span> },
            { key: 'q', header: t('trf.qty'), render: (l) => <span className="num">{l.qty}</span> },
            { key: 'c', header: t('trf.unitCost'), render: (l) => <span className="num">{fmt(l.unitCost)}</span> },
            { key: 'r', header: t('trf.received'), render: (l) => <span className="num">{l.received}</span> },
            { key: 'w', header: t('trf.writtenOff'), render: (l) => <span className="num">{l.writtenOff || '—'}</span> },
            { key: 'o', header: t('trf.open'), render: (l) => <strong className={`num${l.open > 0 && final ? ' neg' : ''}`}>{l.open || '—'}</strong> },
            {
              key: 'a', header: '', render: (l) => canWriteOff && l.open > 0 ? (
                <span className="row">
                  {d.canSend && <Button size="sm" onClick={() => setWritingOff({ line: l, side: 'sender' })}>{t('trf.writeOffSender')}</Button>}
                  {d.canReceive && !l.deviceUnitId && <Button size="sm" onClick={() => setWritingOff({ line: l, side: 'receiver' })}>{t('trf.writeOffReceiver')}</Button>}
                </span>
              ) : null,
            },
          ]} />
      </Card>
      {d.receipts.length > 0 && (
        <Card>
          <h2>{t('trf.receipts')}</h2>
          <DataTable rows={d.receipts} rowKey={(r) => r.id} empty="—"
            columns={[
              { key: 'n', header: t('acct.number'), render: (r) => <span className="ltr">{r.number}</span> },
              { key: 'd', header: t('trf.receivedAt'), render: (r) => formatDateTime(r.receivedAt, lang) },
              { key: 'b', header: t('trf.by'), render: (r) => pick(r.byEn ?? '', r.byAr ?? r.byEn ?? '') },
              { key: 'v', header: t('trf.value'), render: (r) => <span className="num">{fmt(r.value)}</span> },
              { key: 'f', header: '', render: (r) => r.final ? <Badge>{t('trf.final')}</Badge> : null },
              { key: 'j', header: t('trf.journal'), render: (r) => <span className="ltr muted">{r.journalNumber ?? ''}</span> },
            ]} />
        </Card>
      )}
      {d.writeOffs.length > 0 && (
        <Card>
          <h2>{t('trf.writeOffs')}</h2>
          <DataTable rows={d.writeOffs} rowKey={(w) => w.id} empty="—"
            columns={[
              { key: 'd', header: t('trf.writtenAt'), render: (w) => formatDateTime(w.writtenAt, lang) },
              { key: 's', header: t('trf.side'), render: (w) => t(`trf.sides.${w.side}`) },
              { key: 'q', header: t('trf.qty'), render: (w) => <span className="num">{w.qty}</span> },
              { key: 'v', header: t('trf.value'), render: (w) => <span className="num">{fmt(w.value)}</span> },
              { key: 'r', header: t('trf.reason'), render: (w) => w.reason },
              { key: 'j', header: t('trf.journal'), render: (w) => <span className="ltr muted">{w.journalNumber ?? ''}</span> },
            ]} />
        </Card>
      )}
      {receiving && <ReceiveForm d={d} onClose={() => setReceiving(false)} onDone={(n) => { setReceiving(false); setMsg(n); }} />}
      {writingOff && <WriteOffForm d={d} line={writingOff.line} side={writingOff.side} onClose={() => setWritingOff(null)} onDone={(n) => { setWritingOff(null); setMsg(n); }} />}
    </div>
  );
}

function ReceiveForm({ d, onClose, onDone }: { d: TransferDetail; onClose: () => void; onDone: (m: string) => void }) {
  const api = useApi();
  const qc = useQueryClient();
  const { t, pick } = useI18n();
  const [id] = useState(newId());
  const plain = d.lines.filter((l) => !l.deviceUnitId && l.open > 0);
  const phones = d.lines.filter((l) => l.deviceUnitId && l.open > 0);
  const [qty, setQty] = useState<Record<string, string>>(Object.fromEntries(plain.map((l) => [l.id, String(l.open)])));
  const [picked, setPicked] = useState<Record<string, boolean>>({});
  const [scan, setScan] = useState('');
  const [final, setFinal] = useState(true);
  const [note, setNote] = useState('');
  const scans = phones.filter((l) => picked[l.id]).map((l) => (l.identifiers ?? '').split(' / ')[0] ?? '').filter((x) => x !== '');
  const save = useMutation({
    mutationFn: () => api.receiveTransfer(d.transfer.id, {
      id, final, note: note || null, scans,
      lines: plain.map((l) => ({ lineId: l.id, qty: Number(qty[l.id] ?? 0) })).filter((x) => x.qty > 0),
    }),
    onSuccess: () => { void qc.invalidateQueries({ queryKey: ['transfer', d.transfer.id] }); void qc.invalidateQueries({ queryKey: ['transfers'] }); onDone(t('trf.receivedMsg')); },
  });
  const matchScan = () => {
    const v = scan.trim();
    const l = phones.find((p) => (p.identifiers ?? '').split(' / ').includes(v));
    if (l) setPicked({ ...picked, [l.id]: true });
    setScan('');
  };
  const bad = plain.some((l) => { const n = Number(qty[l.id] ?? 0); return Number.isNaN(n) || n < 0 || n > l.open; });
  return (
    <Modal open title={t('trf.receive')} onClose={onClose}
      footer={<><Button onClick={onClose}>{t('app.cancel')}</Button><Button variant="primary" disabled={bad} busy={save.isPending} onClick={() => save.mutate()}>{t('trf.receiveGo')}</Button></>}>
      <div className="stack">
        {plain.length > 0 && (
          <table className="table">
            <thead><tr><th>{t('trf.item')}</th><th>{t('trf.open')}</th><th>{t('trf.arrived')}</th></tr></thead>
            <tbody>{plain.map((l) => (
              <tr key={l.id}><td>{pick(l.nameEn, l.nameAr)} <span className="ltr muted">{l.sku}</span></td><td className="num">{l.open}</td>
                <td><TextField label="" aria-label={t('trf.arrived')} value={qty[l.id] ?? ''} inputMode="decimal" dir="ltr" onChange={(e) => setQty({ ...qty, [l.id]: e.target.value })} /></td></tr>))}
            </tbody>
          </table>
        )}
        {phones.length > 0 && (
          <>
            <div className="row">
              <TextField label={t('trf.scanArrived')} value={scan} onChange={(e) => setScan(e.target.value)} onKeyDown={(e) => { if (e.key === 'Enter') { e.preventDefault(); matchScan(); } }} dir="ltr" />
              <Button onClick={matchScan} disabled={!scan.trim()}>{t('trf.addScan')}</Button>
            </div>
            <div className="stack">{phones.map((l) => <Checkbox key={l.id} label={<span>{pick(l.nameEn, l.nameAr)} <span className="ltr">{l.identifiers}</span></span>} checked={!!picked[l.id]} onChange={(e) => setPicked({ ...picked, [l.id]: e.target.checked })} />)}</div>
          </>
        )}
        <Checkbox label={t('trf.finalLabel')} checked={final} onChange={(e) => setFinal(e.target.checked)} />
        <p className="muted">{t(final ? 'trf.finalHelp' : 'trf.partHelp')}</p>
        <TextField label={t('trf.note')} value={note} onChange={(e) => setNote(e.target.value)} />
        <ErrorBox error={save.error} />
      </div>
    </Modal>
  );
}

function WriteOffForm({ d, line, side, onClose, onDone }: { d: TransferDetail; line: TransferLine; side: 'sender' | 'receiver'; onClose: () => void; onDone: (m: string) => void }) {
  const api = useApi();
  const qc = useQueryClient();
  const { t, pick } = useI18n();
  const [id] = useState(newId());
  const [qty, setQty] = useState(String(line.open));
  const [reason, setReason] = useState('');
  const n = Number(qty);
  const save = useMutation({
    mutationFn: () => api.writeOffTransfer(d.transfer.id, { id, lineId: line.id, qty: n, side, reason }),
    onSuccess: () => { void qc.invalidateQueries({ queryKey: ['transfer', d.transfer.id] }); void qc.invalidateQueries({ queryKey: ['transfers'] }); onDone(t('trf.writtenOffMsg')); },
  });
  return (
    <Modal open title={t(side === 'sender' ? 'trf.writeOffSender' : 'trf.writeOffReceiver')} onClose={onClose}
      footer={<><Button onClick={onClose}>{t('app.cancel')}</Button><Button variant="danger" disabled={!(n > 0 && n <= line.open) || !reason.trim()} busy={save.isPending} onClick={() => save.mutate()}>{t('trf.writeOffGo')}</Button></>}>
      <div className="stack">
        <p>{pick(line.nameEn, line.nameAr)} <span className="ltr muted">{line.sku}</span> {line.identifiers ? <span className="ltr">{line.identifiers}</span> : null}</p>
        <p className="muted">{t(side === 'sender' ? 'trf.senderHelp' : 'trf.receiverHelp')}</p>
        {!line.deviceUnitId && <TextField label={t('trf.qty')} value={qty} onChange={(e) => setQty(e.target.value)} inputMode="decimal" dir="ltr" />}
        <TextField label={t('trf.reason')} value={reason} onChange={(e) => setReason(e.target.value)} />
        <ErrorBox error={save.error} />
      </div>
    </Modal>
  );
}
