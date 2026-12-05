// In-memory Phase 12 synchronisation and transfers for tests, `npm run dev:mock` and design review: head office's view of two
// branch servers (one connected, one cut off with work waiting), conflicts to settle, a failed event, .kitesync files, and
// transfers between branches that move the same stock the till sells. The real servers and database are the source of truth.
import {
  ApiError, type Branch, type ConflictAction, type PosItem, type SyncApi, type SyncBatchLog, type SyncBranchRow, type SyncConflict, type SyncEventRow,
  type TransferDetail, type TransferRow, type User,
} from '@kite/api';
import { toBaisa, toNumber } from '@kite/pos';

const problem = (status: number, code: string, title: string) => new ApiError({ status, code, title });
const uid = () => crypto.randomUUID();
const delay = <T>(v: T): Promise<T> => new Promise((r) => setTimeout(() => r(v), 15));
const ago = (min: number) => new Date(Date.now() - min * 60000).toISOString();

export interface SyncMockHooks {
  need: (perm?: string) => User;
  can: (perm: string) => boolean;
  next: (kind: string, prefix: string) => string;
  branches: () => Branch[];
  branchId: string;
  variants: () => string[];
  item: (variantId: string) => PosItem;
  move: (variantId: string, qty: bigint, unitCost?: bigint) => bigint;
  stockOf: (variantId: string) => bigint;
}

interface Line { id: string; lineNo: number; variantId: string; qty: number; unitCost: number; received: number; writtenOff: number }
interface Transfer {
  id: string; number: string; from: string; to: string; status: 'dispatched' | 'closed'; dispatchedAt: string; closedAt: string | null; note: string | null; lines: Line[];
  receipts: TransferDetail['receipts']; writeOffs: TransferDetail['writeOffs']; closes: TransferDetail['closes']; journal: string;
}

export function createMockSync(h: SyncMockHooks) {
  const br = (id: string) => h.branches().find((b) => b.id === id)!;
  const byCode = (code: string) => h.branches().find((b) => b.code === code);
  const b2 = () => byCode('B02')!;
  const b3 = () => byCode('B03') ?? byCode('B02')!;
  let gseq = 4182;
  const servers: (SyncBranchRow & { pending: number })[] = [];
  const conflicts: SyncConflict[] = [];
  const events: SyncEventRow[] = [];
  const recent: SyncBatchLog[] = [];
  const transfers: Transfer[] = [];
  let journal = 900;

  const seed = () => {
    const s2 = b2(); const s3 = b3();
    servers.push(
      { serverId: uid(), serverName: 'SOHAR-PC', status: 'active', appVersion: '0.12.0', lastSeenAt: ago(0.3), online: true, branchId: s2.id, branchCode: s2.code, branchNameEn: s2.nameEn, branchNameAr: s2.nameAr,
        upStoredSeq: 1840, upAppliedSeq: 1840, upContactAt: ago(0.3), pendingAtBranch: 0, oldestPendingAt: null, schemaVersion: 1, gateSeq: null, gateSchema: null, downAckedSeq: gseq, downContactAt: ago(0.3),
        downWaiting: 0, failed: 0, toApply: 0, openConflicts: 1, eventsLastHour: 214, bytesLastHour: 389_120, pending: 0 },
      { serverId: uid(), serverName: 'NIZWA-PC', status: 'active', appVersion: '0.12.0', lastSeenAt: ago(52), online: false, branchId: s3.id, branchCode: s3.code, branchNameEn: s3.nameEn, branchNameAr: s3.nameAr,
        upStoredSeq: 977, upAppliedSeq: 976, upContactAt: ago(52), pendingAtBranch: 37, oldestPendingAt: ago(50), schemaVersion: 1, gateSeq: null, gateSchema: null, downAckedSeq: gseq - 6, downContactAt: ago(52),
        downWaiting: 6, failed: 1, toApply: 0, openConflicts: 2, eventsLastHour: 0, bytesLastHour: 0, pending: 37 },
    );
    const n3 = servers[1]!;
    const failedId = uid();
    events.push({ eventId: failedId, originServerId: n3.serverId, originServerName: n3.serverName, branchCode: n3.branchCode, originSeq: 977, eventType: 'sync.changes', status: 'failed', attempts: 1,
      error: 'new row for relation "sale" violates check constraint "sale_gross_total_check"', receivedAt: ago(53), appliedAt: null, via: 'online', rows: 7, tables: 'sales.sale, sales.sale_line, inv.stock_movement' });
    conflicts.push(
      { id: uid(), kind: 'failed_event', status: 'open', branchId: s3.id, branchCode: s3.code, branchNameEn: s3.nameEn, branchNameAr: s3.nameAr, eventId: failedId, originServerId: n3.serverId, originServerName: n3.serverName,
        subjectType: null, subjectId: null, otherId: null, details: { error: events[0]!.error }, assigneeRole: 'owner', openedAt: ago(53), resolvedAt: null, resolution: null, resolutionNote: null,
        resolvedByEn: null, resolvedByAr: null, originSeq: 977, eventStatus: 'failed', eventError: events[0]!.error },
      { id: uid(), kind: 'customer_duplicate', status: 'open', branchId: s3.id, branchCode: s3.code, branchNameEn: s3.nameEn, branchNameAr: s3.nameAr, eventId: null, originServerId: null, originServerName: null,
        subjectType: 'customer', subjectId: uid(), otherId: uid(), details: { customer: { number: 'C-B03-000014', name: 'Salim Alharthi' }, other: { number: 'C-B02-000031', name: 'Salim Al Harthy' }, phone: '+96891234567' },
        assigneeRole: 'branch_manager', openedAt: ago(140), resolvedAt: null, resolution: null, resolutionNote: null, resolvedByEn: null, resolvedByAr: null, originSeq: null, eventStatus: null, eventError: null },
      { id: uid(), kind: 'security', status: 'open', branchId: s2.id, branchCode: s2.code, branchNameEn: s2.nameEn, branchNameAr: s2.nameAr, eventId: null, originServerId: servers[0]!.serverId, originServerName: 'SOHAR-PC',
        subjectType: null, subjectId: null, otherId: null, details: { claimedBranch: s3.code, batch: 'b7d1…' }, assigneeRole: 'owner', openedAt: ago(300), resolvedAt: null, resolution: null, resolutionNote: null,
        resolvedByEn: null, resolvedByAr: null, originSeq: null, eventStatus: null, eventError: null },
    );
    for (let i = 0; i < 6; i++)
      recent.push({ at: ago(i * 0.25 + 0.2), direction: i % 2 ? 'down_sent' : 'up_received', result: 'ok', count: 12 + i * 3, bytes: 18_000 + i * 4000, fromSeq: 1820 + i * 3, toSeq: 1822 + i * 3, ms: 40 + i * 7, error: null, peerName: 'SOHAR-PC', branchCode: s2.code });
    recent.push({ at: ago(52), direction: 'up_received', result: 'duplicate', count: 20, bytes: 31_000, fromSeq: 958, toSeq: 977, ms: 22, error: null, peerName: 'NIZWA-PC', branchCode: s3.code });

    // An incoming transfer from Sohar still on the way, and one this branch sent to Nizwa that arrived short.
    const plain = h.variants().map((v) => h.item(v)).filter((i) => i.tracking === 'none' && i.productType !== 'service' && i.productType !== 'device');
    const a = plain[0]; const c = plain[1] ?? plain[0];
    if (a && c) {
      transfers.push({ id: uid(), number: 'TR-B02-2026-000012', from: s2.id, to: h.branchId, status: 'dispatched', dispatchedAt: ago(95), closedAt: null, note: 'Weekend top-up', journal: 'JV-B02-2026-000611',
        lines: [{ id: uid(), lineNo: 1, variantId: a.variantId, qty: 6, unitCost: 2, received: 0, writtenOff: 0 }, { id: uid(), lineNo: 2, variantId: c.variantId, qty: 4, unitCost: 1.25, received: 0, writtenOff: 0 }],
        receipts: [], writeOffs: [], closes: [] });
      const sentId = uid();
      transfers.push({ id: sentId, number: 'TR-B01-2026-000007', from: h.branchId, to: s3.id, status: 'dispatched', dispatchedAt: ago(60 * 26), closedAt: null, note: null, journal: 'JV-B01-2026-000802',
        lines: [{ id: uid(), lineNo: 1, variantId: c.variantId, qty: 5, unitCost: 1.25, received: 4, writtenOff: 0 }],
        receipts: [{ id: uid(), number: 'TRR-B03-2026-000003', value: 5, final: true, receivedAt: ago(60 * 20), note: 'One box missing', byEn: 'Nizwa manager', byAr: 'مدير نزوى', journalNumber: 'JV-B03-2026-000240' }],
        writeOffs: [], closes: [{ id: uid(), value: 5, closedAt: ago(60 * 19), receiptId: null, writeOffId: null, journalNumber: 'JV-B01-2026-000809' }] });
    }
  };

  const local = (branchId: string) => branchId === h.branchId || !servers.some((s) => s.branchId === branchId && s.status === 'active');
  const open = (l: Line) => l.qty - l.received - l.writtenOff;
  const final = (t: Transfer) => t.receipts.some((r) => r.final);
  const stage = (t: Transfer): TransferRow['stage'] =>
    t.status === 'closed' ? 'closed' : final(t) && t.lines.some((l) => open(l) > 0) ? 'short' : !t.lines.some((l) => open(l) > 0) ? 'received' : t.receipts.length ? 'partly_received' : 'in_transit';
  const row = (t: Transfer): TransferRow => {
    const f = br(t.from); const to = br(t.to);
    return {
      id: t.id, number: t.number, status: t.status, stage: stage(t), fromBranchId: f.id, fromBranchCode: f.code, fromBranchNameEn: f.nameEn, fromBranchNameAr: f.nameAr,
      toBranchId: to.id, toBranchCode: to.code, toBranchNameEn: to.nameEn, toBranchNameAr: to.nameAr, totalCost: toNumber(t.lines.reduce((s, l) => s + toBaisa(l.qty * l.unitCost), 0n)),
      dispatchedAt: t.dispatchedAt, closedAt: t.closedAt, note: t.note, lines: t.lines.length, openQty: t.lines.reduce((s, l) => s + open(l), 0),
      receivedValue: t.receipts.reduce((s, r) => s + r.value, 0), final: final(t),
    };
  };
  const detail = (t: Transfer): TransferDetail => ({
    transfer: row(t), journalNumber: t.journal,
    lines: t.lines.map((l) => { const i = h.item(l.variantId); return { id: l.id, lineNo: l.lineNo, variantId: l.variantId, sku: i.sku, nameEn: i.descriptionEn, nameAr: i.descriptionAr, deviceUnitId: null, identifiers: null, qty: l.qty, unitCost: l.unitCost, value: toNumber(toBaisa(l.qty * l.unitCost)), open: open(l), received: l.received, writtenOff: l.writtenOff }; }),
    receipts: t.receipts, writeOffs: t.writeOffs, closes: t.closes, canReceive: local(t.to), canSend: local(t.from),
  });
  const find = (id: string) => transfers.find((t) => t.id === id) ?? (() => { throw problem(404, 'GEN-404', 'Transfer not found. If it was just sent, wait for the next sync with head office.'); })();
  const settle = (t: Transfer) => {
    if (t.lines.every((l) => open(l) === 0)) { t.status = 'closed'; t.closedAt = new Date().toISOString(); }
  };

  const api: SyncApi = {
    async syncStatus() {
      h.need('SYNC.VIEW');
      const kinds = new Map<string, number>();
      for (const c of conflicts.filter((x) => x.status === 'open')) kinds.set(c.kind, (kinds.get(c.kind) ?? 0) + 1);
      return delay({
        role: 'combined', serverId: 'ho', protocol: '1.0', eventSchema: 1, failed: events.filter((e) => e.status === 'failed').length,
        conflicts: [...kinds].map(([kind, count]) => ({ kind: kind as SyncConflict['kind'], count })), recent: structuredClone(recent),
        outbox: { latestSeq: gseq, pending: 0 },
        branches: servers.map(({ pending: _p, ...s }) => ({ ...s, failed: events.filter((e) => e.originServerId === s.serverId && e.status === 'failed').length,
          openConflicts: conflicts.filter((c) => c.status === 'open' && (c.branchId === s.branchId || c.originServerId === s.serverId)).length })),
      });
    },
    async syncConflicts(q = {}) {
      h.need('SYNC.VIEW');
      return delay(structuredClone(conflicts.filter((c) => (!q.status || c.status === q.status) && (!q.kind || c.kind === q.kind))).sort((a, b) => Number(b.status === 'open') - Number(a.status === 'open')));
    },
    async resolveConflict(id, action: ConflictAction, note) {
      const u = h.need();
      const c = conflicts.find((x) => x.id === id);
      if (!c) throw problem(404, 'GEN-404', 'Conflict not found.');
      if (c.status !== 'open') throw problem(409, 'SYN-007', 'This conflict is already settled.');
      const ok: Record<string, ConflictAction[]> = { failed_event: ['retry', 'dismiss'], customer_duplicate: ['merge', 'keep'], version_gate: ['acknowledge'], security: ['acknowledge'], sequence: ['acknowledge'] };
      if (!ok[c.kind]!.includes(action)) throw problem(400, 'VAL-001', `'${action}' is not a way to settle a ${c.kind.replace('_', ' ')}.`);
      if (!h.can(action === 'retry' ? 'SYNC.MANAGE' : 'SYNC.CONFLICTS')) throw problem(403, 'AUTH-403', 'You do not have permission for this.');
      if ((action === 'dismiss' || action === 'acknowledge') && !note?.trim()) throw problem(400, 'VAL-001', 'Note what was done about it.');
      const resolution = { retry: 'retried', dismiss: 'set_aside', merge: 'merged', keep: 'kept_both', acknowledge: 'acknowledged' }[action];
      const ev = events.find((e) => e.eventId === c.eventId);
      if (ev && action === 'retry') { ev.status = 'applied'; ev.appliedAt = new Date().toISOString(); ev.attempts++; }
      if (ev && action === 'dismiss') ev.status = 'skipped';
      Object.assign(c, { status: action === 'dismiss' ? 'dismissed' : 'resolved', resolvedAt: new Date().toISOString(), resolution, resolutionNote: note ?? null, resolvedByEn: u.displayNameEn, resolvedByAr: u.displayNameAr, eventStatus: ev?.status ?? c.eventStatus });
      return delay({ resolution });
    },
    async syncEvents(status) { h.need('SYNC.VIEW'); return delay(structuredClone(events.filter((e) => e.status === (status ?? 'failed')))); },
    async syncNow() { h.need('SYNC.MANAGE'); return delay({ run: null, applied: { applied: 0, failed: 0, gated: false } }); },
    async rebaseline() { throw problem(409, 'GEN-HO', 'A re-baseline is for branch servers: head office is the source of its own data.'); },
    async exportSyncFile(serverId) {
      h.need('SYNC.MANAGE');
      const s = servers.find((x) => x.serverId === serverId);
      if (!s) throw problem(400, 'SYN-006', 'Choose the branch server the file is for.');
      recent.unshift({ at: new Date().toISOString(), direction: 'file_export', result: 'ok', count: s.downWaiting, bytes: 4096, fromSeq: s.downAckedSeq + 1, toSeq: gseq, ms: 12, error: null, peerName: s.serverName, branchCode: s.branchCode });
      return delay({ blob: new Blob([JSON.stringify({ format: 'kitesync', version: 1, kind: 'to-branch', to: s.serverId })], { type: 'application/octet-stream' }), name: `kite-${s.branchCode}-from-head-office-${gseq}.kitesync` });
    },
    async importSyncFile(file) {
      h.need('SYNC.MANAGE');
      let doc: { format?: string; kind?: string; from?: string; events?: number } = {};
      const text = typeof file.text === 'function' ? await file.text()
        : await new Promise<string>((resolve) => { const r = new FileReader(); r.onload = () => resolve(String(r.result)); r.onerror = () => resolve(''); r.readAsText(file); });
      try { doc = JSON.parse(text); } catch { /* not JSON */ }
      if (doc.format !== 'kitesync' || doc.kind !== 'to-head-office') throw problem(400, 'SYN-006', 'That file is not a sync file for this server.');
      const s = servers.find((x) => x.branchCode === doc.from) ?? servers[1]!;
      if (s.pending === 0) return delay({ kind: 'up' as const, from: s.branchCode, events: doc.events ?? 0, ackedSeq: s.upStoredSeq, result: 'duplicate' as const, message: null });
      const n = s.pending;
      s.upStoredSeq += n; s.upAppliedSeq = s.upStoredSeq; s.pending = 0; s.pendingAtBranch = 0; s.oldestPendingAt = null;
      recent.unshift({ at: new Date().toISOString(), direction: 'file_import', result: 'ok', count: n, bytes: file.size, fromSeq: s.upStoredSeq - n + 1, toSeq: s.upStoredSeq, ms: 30, error: null, peerName: s.serverName, branchCode: s.branchCode });
      return delay({ kind: 'up' as const, from: s.branchCode, events: n, ackedSeq: s.upStoredSeq, result: 'ok' as const, message: null });
    },
    async transfers(q = {}) {
      h.need('INV.VIEW');
      return delay(transfers.filter((t) => (!q.direction || (q.direction === 'out' ? !q.branchId || t.from === q.branchId : !q.branchId || t.to === q.branchId))
        && (q.direction !== 'in' || q.branchId || t.to === h.branchId || !local(t.to)) && (q.direction !== 'out' || q.branchId || t.from === h.branchId || !local(t.from)))
        .map(row).sort((a, b) => b.dispatchedAt.localeCompare(a.dispatchedAt)));
    },
    async transfer(id) { h.need('INV.VIEW'); return delay(detail(find(id))); },
    async transferDestinations() { h.need('INV.TRANSFER'); return delay(h.branches().filter((b) => b.status === 'active').map((b) => ({ id: b.id, code: b.code, nameEn: b.nameEn, nameAr: b.nameAr, isHeadOffice: b.isHeadOffice }))); },
    async dispatchTransfer(input) {
      h.need('INV.TRANSFER');
      const existing = transfers.find((t) => t.id === input.id);
      if (existing) return delay(detail(existing));
      const from = input.fromBranchId ?? h.branchId;
      if (!input.toBranchId || input.toBranchId === from) throw problem(400, 'TRF-003', 'Choose another branch: stock goes from one branch to a different one.');
      if (input.scans?.length) throw problem(409, 'TRF-004', 'That phone is not in stock at this branch.');
      const lines: Line[] = input.lines.map((l, i) => {
        const have = h.stockOf(l.variantId);
        const q = toBaisa(l.qty);
        if (l.qty <= 0 || have < q) throw problem(409, 'TRF-002', `Only ${toNumber(have)} of ${h.item(l.variantId).sku} in stock.`);
        const value = -h.move(l.variantId, -q);
        return { id: uid(), lineNo: i + 1, variantId: l.variantId, qty: l.qty, unitCost: toNumber((value * 1000n) / q), received: 0, writtenOff: 0 };
      });
      const t: Transfer = { id: input.id, number: h.next('transfer', 'TR'), from, to: input.toBranchId, status: 'dispatched', dispatchedAt: new Date().toISOString(), closedAt: null, note: input.note ?? null,
        lines, receipts: [], writeOffs: [], closes: [], journal: `JV-B01-2026-${String(++journal).padStart(6, '0')}` };
      transfers.push(t);
      gseq++;
      return delay(detail(t));
    },
    async receiveTransfer(id, r) {
      const u = h.need('INV.TRANSFER');
      const t = find(id);
      if (!local(t.to)) throw problem(409, 'TRF-003', 'This transfer is received at its branch.');
      if (t.status === 'closed' || final(t)) throw problem(409, 'TRF-001', 'This transfer is already received.');
      if (t.receipts.some((x) => x.id === r.id)) return delay(detail(t));
      let value = 0n;
      for (const x of r.lines) {
        const l = t.lines.find((y) => y.id === x.lineId);
        if (!l) throw problem(400, 'TRF-001', 'That line is not on this transfer.');
        if (x.qty <= 0 || x.qty > open(l)) throw problem(409, 'TRF-002', 'More than is still on the way.');
        l.received += x.qty;
        value += h.move(l.variantId, toBaisa(x.qty), toBaisa(l.unitCost));
      }
      t.receipts.push({ id: r.id, number: h.next('transfer_receipt', 'TRR'), value: toNumber(value), final: r.final, receivedAt: new Date().toISOString(), note: r.note ?? null, byEn: u.displayNameEn, byAr: u.displayNameAr, journalNumber: `JV-B01-2026-${String(++journal).padStart(6, '0')}` });
      settle(t);
      return delay(detail(t));
    },
    async writeOffTransfer(id, w) {
      h.need('INV.TRANSFER.WRITE_OFF');
      const t = find(id);
      if (!final(t)) throw problem(409, 'TRF-001', 'Goods are written off after the receiving branch has said nothing more is coming.');
      const l = t.lines.find((y) => y.id === w.lineId);
      if (!l) throw problem(400, 'TRF-001', 'That line is not on this transfer.');
      if (w.qty <= 0 || w.qty > open(l)) throw problem(409, 'TRF-002', 'More than is short on this line.');
      if (!local(w.side === 'sender' ? t.from : t.to)) throw problem(409, 'TRF-003', 'This side of the transfer is written off at its own branch.');
      l.writtenOff += w.qty;
      t.writeOffs.push({ id: w.id, lineId: l.id, side: w.side, qty: w.qty, value: toNumber(toBaisa(w.qty * l.unitCost)), reason: w.reason, writtenAt: new Date().toISOString(), journalNumber: `JV-B01-2026-${String(++journal).padStart(6, '0')}` });
      settle(t);
      return delay(detail(t));
    },
  };
  return { api, seed };
}
