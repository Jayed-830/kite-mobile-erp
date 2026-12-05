// Phase 12: synchronisation between head office and branch servers (blueprint 7, 8) and stock transfers between branches (16.4).

export type ConflictKind = 'failed_event' | 'customer_duplicate' | 'version_gate' | 'security' | 'sequence';
export type ConflictAction = 'retry' | 'dismiss' | 'merge' | 'keep' | 'acknowledge';

export interface SyncBatchLog {
  at: string; direction: 'up_sent' | 'up_received' | 'down_sent' | 'down_received' | 'file_export' | 'file_import' | 'snapshot'; result: 'ok' | 'duplicate' | 'gap' | 'refused' | 'failed'; count: number; bytes: number;
  fromSeq: number | null; toSeq: number | null; ms: number | null; error: string | null; peerName: string | null; branchCode: string | null;
}
interface SyncStatusCommon {
  serverId: string; protocol: string; eventSchema: number; failed: number;
  conflicts: { kind: ConflictKind; count: number }[];
  recent: SyncBatchLog[];
}
export interface SyncBranchRow {
  serverId: string; serverName: string; status: string; appVersion: string | null; lastSeenAt: string | null; online: boolean;
  branchId: string; branchCode: string; branchNameEn: string; branchNameAr: string;
  upStoredSeq: number; upAppliedSeq: number; upContactAt: string | null; pendingAtBranch: number | null; oldestPendingAt: string | null; schemaVersion: number | null;
  gateSeq: number | null; gateSchema: number | null; downAckedSeq: number; downContactAt: string | null; downWaiting: number;
  failed: number; toApply: number; openConflicts: number; eventsLastHour: number; bytesLastHour: number;
}
export interface HeadOfficeSyncStatus extends SyncStatusCommon {
  role: 'combined' | 'main';
  outbox: { latestSeq: number; pending: number };
  branches: SyncBranchRow[];
}
export interface BranchSyncStatus extends SyncStatusCommon {
  role: 'branch';
  link: {
    mainUrl: string | null; heartbeatOkAt: string | null; heartbeatError: string | null; pushOkAt: string | null; pullOkAt: string | null;
    error: string | null; failures: number; nextAttemptAt: string | null; behind: boolean; revoked: boolean;
  };
  up: { latestSeq: number; ackedSeq: number; pending: number; oldestPendingAt: string | null };
  down: { storedSeq: number; appliedSeq: number; waiting: number; gateSeq: number | null; gateSchema: number | null };
}
export type SyncStatus = HeadOfficeSyncStatus | BranchSyncStatus;

export interface SyncConflict {
  id: string; kind: ConflictKind; status: 'open' | 'resolved' | 'dismissed';
  branchId: string | null; branchCode: string | null; branchNameEn: string | null; branchNameAr: string | null;
  eventId: string | null; originServerId: string | null; originServerName: string | null; subjectType: string | null; subjectId: string | null; otherId: string | null;
  details: Record<string, unknown>; assigneeRole: string; openedAt: string; resolvedAt: string | null; resolution: string | null; resolutionNote: string | null;
  resolvedByEn: string | null; resolvedByAr: string | null; originSeq: number | null; eventStatus: string | null; eventError: string | null;
}
export interface SyncEventRow {
  eventId: string; originServerId: string; originServerName: string | null; branchCode: string | null; originSeq: number; eventType: string;
  status: 'received' | 'applied' | 'failed' | 'skipped'; attempts: number; error: string | null; receivedAt: string; appliedAt: string | null; via: 'online' | 'file' | 'replay';
  rows: number; tables: string | null;
}
export interface SyncFileResult { kind: 'up' | 'down'; from: string; events: number; ackedSeq: number; result: 'ok' | 'duplicate' | 'gap' | 'behind'; message: string | null }

export type TransferStage = 'in_transit' | 'partly_received' | 'received' | 'short' | 'closed';
export interface TransferRow {
  id: string; number: string; status: 'dispatched' | 'closed'; stage: TransferStage;
  fromBranchId: string; fromBranchCode: string; fromBranchNameEn: string; fromBranchNameAr: string;
  toBranchId: string; toBranchCode: string; toBranchNameEn: string; toBranchNameAr: string;
  totalCost: number; dispatchedAt: string; closedAt: string | null; note: string | null; lines: number; openQty: number; receivedValue: number; final: boolean;
}
export interface TransferLine {
  id: string; lineNo: number; variantId: string; sku: string; nameEn: string; nameAr: string; deviceUnitId: string | null; identifiers: string | null;
  qty: number; unitCost: number; value: number; open: number; received: number; writtenOff: number;
}
export interface TransferDetail {
  transfer: TransferRow; journalNumber: string | null; lines: TransferLine[];
  receipts: { id: string; number: string; value: number; final: boolean; receivedAt: string; note: string | null; byEn: string | null; byAr: string | null; journalNumber: string | null }[];
  writeOffs: { id: string; lineId: string; side: 'sender' | 'receiver'; qty: number; value: number; reason: string; writtenAt: string; journalNumber: string | null }[];
  closes: { id: string; value: number; closedAt: string; receiptId: string | null; writeOffId: string | null; journalNumber: string | null }[];
  canReceive: boolean; canSend: boolean;
}
export interface TransferInput { id: string; toBranchId: string; fromBranchId?: string | null; note?: string | null; lines: { variantId: string; qty: number }[]; scans?: string[] }
export interface TransferReceiveInput { id: string; warehouseId?: string | null; lines: { lineId: string; qty: number }[]; scans?: string[]; final: boolean; note?: string | null }
export interface TransferWriteOffInput { id: string; lineId: string; qty: number; side: 'sender' | 'receiver'; reason: string }
export interface TransferDestination { id: string; code: string; nameEn: string; nameAr: string; isHeadOffice: boolean }

export interface SyncApi {
  syncStatus(): Promise<SyncStatus>;
  syncConflicts(q?: { status?: string; kind?: string }): Promise<SyncConflict[]>;
  resolveConflict(id: string, action: ConflictAction, note?: string | null): Promise<{ resolution: string }>;
  syncEvents(status?: string): Promise<SyncEventRow[]>;
  syncNow(): Promise<{ run: { pushed: number; pulled: number; acked: number; downstreamAt: number } | null; applied: { applied: number; failed: number; gated: boolean } }>;
  rebaseline(): Promise<{ seq: number; tables: number }>;
  exportSyncFile(serverId?: string | null): Promise<{ blob: Blob; name: string }>;
  importSyncFile(file: Blob): Promise<SyncFileResult>;
  transfers(q?: { direction?: 'in' | 'out'; status?: string; branchId?: string }): Promise<TransferRow[]>;
  transfer(id: string): Promise<TransferDetail>;
  transferDestinations(): Promise<TransferDestination[]>;
  dispatchTransfer(t: TransferInput): Promise<TransferDetail>;
  receiveTransfer(id: string, r: TransferReceiveInput): Promise<TransferDetail>;
  writeOffTransfer(id: string, w: TransferWriteOffInput): Promise<TransferDetail>;
}

type Get = <T>(p: string) => Promise<T>;
type Post = <T>(p: string, b?: unknown) => Promise<T>;
export type Send = (method: string, path: string, body?: Blob) => Promise<Response>;

const qs = (q: Record<string, string | undefined>) => {
  const p = Object.entries(q).filter(([, v]) => v).map(([k, v]) => `${k}=${encodeURIComponent(v!)}`).join('&');
  return p ? `?${p}` : '';
};

export function syncMethods({ get, post, send }: { get: Get; post: Post; send: Send }): SyncApi {
  return {
    syncStatus: () => get('/api/v1/sync/status'),
    syncConflicts: (q = {}) => get(`/api/v1/sync/conflicts${qs({ status: q.status, kind: q.kind })}`),
    resolveConflict: (id, action, note) => post(`/api/v1/sync/conflicts/${id}/resolve`, { action, note: note ?? null }),
    syncEvents: (status) => get(`/api/v1/sync/events${qs({ status })}`),
    syncNow: () => post('/api/v1/sync/now'),
    rebaseline: () => post('/api/v1/sync/rebaseline'),
    async exportSyncFile(serverId) {
      const r = await send('POST', `/api/v1/sync/file/export${qs({ serverId: serverId ?? undefined })}`);
      const cd = r.headers.get('Content-Disposition') ?? '';
      const name = /filename\*?=(?:UTF-8'')?"?([^";]+)"?/i.exec(cd)?.[1] ?? 'kite.kitesync';
      return { blob: await r.blob(), name: decodeURIComponent(name) };
    },
    async importSyncFile(file) {
      const r = await send('POST', '/api/v1/sync/file/import', file);
      return (await r.json()) as SyncFileResult;
    },
    transfers: (q = {}) => get(`/api/v1/transfers${qs({ direction: q.direction, status: q.status, branchId: q.branchId })}`),
    transfer: (id) => get(`/api/v1/transfers/${id}`),
    transferDestinations: () => get('/api/v1/transfers/destinations'),
    dispatchTransfer: (t) => post('/api/v1/transfers', t),
    receiveTransfer: (id, r) => post(`/api/v1/transfers/${id}/receive`, r),
    writeOffTransfer: (id, w) => post(`/api/v1/transfers/${id}/write-off`, w),
  };
}
