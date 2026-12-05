# Phase 12 report: multi-branch synchronisation

KITE MOBILE ERP · Nextdab · version 0.12.0 · December 2026

## Summary

Phase 12 joins head office and the branch servers into one business that keeps working when the link between them is down.

1. **Everything a branch does reaches head office, once.** Every replicated table (about 130) is captured by the database itself: each transaction becomes one event in the server's gap-free sequence. A branch server sends its own sales, stock, receipts, repairs, customers and journals up in signed batches; head office stores each event once, in order, whatever the network does (repeats, gaps, batches out of order).
2. **Head office's data reaches the branches.** Products, prices, users, roles, settings, accounts and the rest of head office's data go down to every branch server, filtered to what that branch needs. A branch server refuses to edit head-office data (SYN-005): the change is made at head office and arrives by sync.
3. **Offline is normal.** With the link cut, every branch keeps trading; its events wait and go up when the link is back. When the network cannot be used at all, the same signed batches travel in a `.kitesync` file on a USB stick, encrypted for the receiving server and checked exactly as online.
4. **Conflicts are settled, not lost.** Users and customers merge field by field (a password changed at Sohar and a name changed at head office both survive). The same customer registered at two branches becomes a merge proposal for a manager. An event head office cannot apply is set aside as a failed event, the rest of the stream goes on, and a retry fills in what is missing. A server on an older version reads events one version older; a newer shape stops at a version gate until it is updated.
5. **Security.** A branch server signs its batches with its certificate key; head office refuses events claiming another branch (SYN-002) and alerts the owner. Password hashes go only to the branch servers where a user works.
6. **Transfers between branches.** A branch sends stock and phones to another branch at cost; the transfer reaches the receiver through head office; the receiver takes in what arrived; what never arrives is written off by the branch that bears the loss; the transfer closes at both ends with each branch's books balanced and interbranch eliminating.
7. **Screens.** Synchronisation (head office: every branch server's state, conflicts, failed events, files; branch server: its link with head office, sync now, a fresh copy from head office, files) and Transfers (coming in, sent, send, receive, write off), in English and Arabic.

The exit gate passed on GitHub Actions. CI run `47473052236` on commit `e91e66a` has all twenty-eight jobs green, including the new Phase 12 exit gate and the Phase 12 browser walk-through (`e2e/phase12.mjs`, 21 checks against three real servers, their PostgreSQL databases and Chrome).

## Exit gate (blueprint section 25, row 12)

"Multi-branch synchronisation | Full sync engine, conflicts, transfers, file transport | All sync and conflict scenarios in 23.2 pass."

| 23.2 scenario | Where it is tested | Result |
|---|---|---|
| Multi-branch: 3 branches trading, transfers; consolidated = sum of branches | `Phase12ExitGateTests`, `e2e/phase12.mjs` | three branch servers and head office trade and transfer in a ring; consolidated sales and every account equal the sum of the branches |
| Offline sales: link cut, many sales per branch, then restored | `Phase12ExitGateTests` | 40 sales per branch while cut; after reconnecting every event is at head office once, none duplicated or lost |
| Main server outage | `e2e/phase12.mjs`, `Phase12Tests` | head office stopped: Sohar keeps working and its events reach head office by file; head office restored from an older backup gets the branch's events again |
| Branch internet outage | `Phase12ExitGateTests`, `Phase12Tests` | branches cut off keep trading; the agent backs off and catches up |
| Synchronisation: duplicate batches, gaps, out of order, N−1 version, file transport | `Phase12Tests` | repeats and overlaps stored once; a gap answered with the sequence expected; a late half accepted after the first; a shape one older converted; a newer shape stopped at the gate; files checked like online |
| Duplicate transactions: replayed batch | `Phase12Tests` | the network delivering the next batch twice stores it once |
| IMEI duplication: same IMEI at two offline branches | `Phase12ExitGateTests` | both phones on hold, one conflict open at head office |
| Security: branch A's certificate claiming branch B | `Phase12Tests` | refused (403, SYN-002) and a security conflict for the owner; a changed payload fails its signature (SYN-003) |
| Accounting reconciliation | `Phase12ExitGateTests` | every server's ledger check clean; head office's copy of each branch's books equals the branch's; interbranch eliminates across the business |

**In the database** (`db/tests/20_phase12_sync_transfers.sql`): one event per transaction with its rows in order, nothing from migrations or a rolled-back transaction; rows go only to the branches they are for (a branch setting to its branch, a transfer to its two branches, a user to the branches where they work); local columns and sign-in counters alone are not sent; a branch server sends its operations and never head office's data or what it received; applying is exact for insert-only, versioned, replaced and last-writer-wins tables, keeps local columns, deletes only where allowed and skips unknown tables; the inbox and conflicts are guarded; transfer rows obey their rules; old acknowledged events are archived only after a verified backup; and every table has a sync rule or is listed as kept where it is.

**The exit-gate test** (`Phase12ExitGateTests`, CI job `phase12-exit-gate`, with `KITE_P12_SALES=40`): head office and three branch servers (Sohar, Nizwa, Sur), each on its own database with its own certificate. Each branch opens stock and phones; the link is cut everywhere; each branch makes 40 sales and sends ten cables and a phone to the next branch in the ring; the same IMEI is received at Sohar and Nizwa; head office sells and adds a product. The link is restored; each receiver takes nine cables and the phone and writes off the tenth cable.

| Branch | Sales while offline | Sales total | Events sent | Stored at head office |
|---|---:|---:|---:|---:|
| B02 Sohar | 40 | 317.000 | 96 | 96 |
| B03 Nizwa | 40 | 317.000 | 96 | 96 |
| B04 Sur | 40 | 317.000 | 93 | 93 |

Head office also made 13 sales: consolidated sales 1,016.000 = the sum of the four branches' own figures. All three transfers closed at both ends and at head office, nothing left in goods in transit, interbranch 0.000; every account of head office's consolidated trial balance equals the sum of the servers' own; one IMEI conflict, both phones on hold; the device and stock checks and the ledger check clean on all four servers; no failed event. On CI, catching up after reconnecting took 2.5 s (34.5 s in all, most of it starting four servers).

**The other scenarios** (`Phase12Tests`, 6 tests): a branch server joins with head office's data and sends its sales up; a transfer through head office received short and written off by each side; repeats, gaps, late batches, a forged origin, a changed payload, an older shape converted and a newer one gated; `.kitesync` files both ways (wrong server, changed file and repeat refused or ignored); users merged field by field, sign-in details only where a user works, duplicate customers merged, a failed event retried, and a re-baseline repairing a branch; head office restored from an older backup getting the branch's events again, and a branch restored from an older backup stopped before reusing numbers, alerted at both ends.

**The browser walk-through** (`e2e/phase12.mjs`, CI job `e2e-phase12`): head office and two branch servers, each its own process and database, joined over real TLS with one-time tokens; 21 checks:

1. Sohar and Nizwa join and see head office's security code; the catalog reaches them by sync; a branch server refuses to create a product (SYN-005); Sohar's opening stock reaches head office; the Synchronisation page shows both servers connected.
2. Sohar sends ten cables and an iPhone to Nizwa (192.000 at cost); it reaches Nizwa through head office.
3. Nizwa receives nine cables and the phone and writes off the cable it cut; Sohar sees the receipt and the write-off and the transfer closes at both ends; head office holds both branches' stock as they do; Nizwa holds the nine cables at Sohar's cost.
4. The same customer is registered at Sohar and Nizwa; head office proposes the merge, the owner merges them, and the merge reaches the branch.
5. Head office is stopped; Sohar keeps working, shows "Not connected", and makes an encrypted `.kitesync` file; head office comes back and loads it (once; the second time "Everything in this file was already here"); the stock Sohar found while head office was down is at head office; Synchronisation in Arabic.

## What was built

**Database** (`V0021__sync_engine_transfers.sql`):

- `sync.table_rule` for every replicated table (direction, target, apply mode, local columns, key), capture triggers on all of them, and the per-transaction seal into the outbox;
- the hybrid logical clock and per-field stamps; `sync.apply_changes` and `sync.remove_missing`; the inbox, cursors per peer, conflicts, batch log and outbox archiving;
- targets: every branch, one branch, a setting's branch, a customer's branch, a phone's transfer branches, a transfer's two branches, a user's branches;
- transfers: `inv.transfer`, lines, receipts and their lines, write-offs and closes, with their guards, row security for sender and receiver, `inv.receive_unit` and the adoption of a phone's history;
- `sync.local_branches()` and the device check limited to it; the business-wide interbranch check;
- number series TR and TRR; the permissions `INV.TRANSFER`, `INV.TRANSFER.WRITE_OFF`, `SYNC.VIEW`, `SYNC.MANAGE`, `SYNC.CONFLICTS`;
- `00_bootstrap.sql` lets the migrator's functions set replica mode (`GRANT SET ON PARAMETER session_replication_role`), and the backup role too, so the weekly restore check can recreate them in its scratch database.

**Server:**

- the sync port: `/sync/v1/batches`, `/changes`, `/acks`, `/snapshot`; the branch agent (push, pull, back-off, version gate, "restored from a backup" detection) and the applier; `.kitesync` export and import;
- registration with a consistent snapshot; join from it; re-baseline;
- `/api/v1/sync` (status, conflicts and their settlement, failed events, sync now, re-baseline, files) and `/api/v1/transfers` (list, detail, destinations, send, receive, write off);
- the head-office data guard on branch servers;
- posting rules `transfer.dispatch`, `transfer.receipt`, `transfer.close`, `transfer.write_off`;
- protocol rules (`SyncRules`) and batch signatures and sealed files (`SyncCrypto`) in their own classes, tested against an independent Python implementation.

**Web app:** Synchronisation and Transfers (list, detail, send, receive, write off), in English and Arabic; the in-memory demo has two branch servers, conflicts and transfers.

**Nextdab Admin is unchanged.** Phase 12 adds nothing to what a server sends at check-in, no licence kind, switchable part, command or message, and does not touch the check-in address: synchronisation is between the customer's own servers, under the business's own certificate authority.

## Tests

| Suite | Result |
|---|---|
| Database (PostgreSQL 16 and 17) | 21 of 21 files |
| Server unit tests | 162 passed (11 for Phase 12: protocol vectors, retry delays, batch cuts, sequence judgement, event shapes, rows per branch, signatures, sealed files) |
| Server integration tests | 87 passed (7 for Phase 12: the six scenario tests and the exit gate) |
| Web (Vitest) | 104 passed in 19 files; 6 for Phase 12 (head office and branch-server Synchronisation, files, transfers received and sent, Arabic) |
| Sync protocol vectors | 245 cases from an independent Python implementation; CI regenerates them and fails on any difference |
| Browser walk-throughs | Phase 12: 21 checks passed; Phase 6 (head office stopped and restarted, IMEI conflicts) passed again on the new build |

## Problems found and fixed during Phase 12 testing

1. **A branch server restored from an older backup would have lost sales.** Its new events reused numbers head office already held, and head office took them as repeats. Head office now compares the event under each number it already has: a different event is refused, both servers open a conflict for the owner, and the branch stops sending (SYN-008).
2. **Every branch server received every user's password hash** (the Phase 6 snapshot did the same). Users now go only to the branches where they have a role (ADR 100).
3. **Joining failed in real deployments** (found by the browser walk-through, not by the in-process tests): head office's TLS certificate was read after its connection had closed. It is copied first.
4. **The device check flagged phones on their way to a branch**, whose copies carry only the history that came with them. The checks cover only the branches each server keeps (ADR 99).
5. **Sending a transfer was refused by the database:** the application may not lock stock rows. The stock movements are written first and the transfer valued from them.
6. **The weekly restore check failed on CI** (the Phase 3 walk-through): the backup role could not recreate the replica-mode functions in its scratch database. It is granted that one setting too. The check also counted the outbox from event 1, which would fail once old acknowledged events are archived; it now checks there is no gap from the oldest event kept.
7. **Test servers starting at once on a fresh database cluster** raced to create the same roles (seen on CI only). The test bootstrap takes a lock.
8. Smaller fixes: rows with text arrays could not be read during registration; two parameters named `id` and `Id` collided in receipts; a guard read a column some tables do not have; the Phase 6 walk-through created the catalog on the branch server, which is now refused (it takes it from head office).

## Decisions and departures from the blueprint

- **ADR 92:** changes are captured by database triggers into one event per transaction.
- **ADR 93:** received changes are applied by one database function, by table rule; field-by-field last-writer-wins for users and customers.
- **ADR 94:** signed batches, sequence judgement, acknowledgements, and the same batches in encrypted files.
- **ADR 95:** event shapes are numbered; one older is converted, newer stops at a gate.
- **ADR 96:** a new branch server starts from a consistent snapshot; a branch can take a fresh copy.
- **ADR 97:** transfers: sender's goods in transit, receiver's payable, written off by whoever bears the loss.
- **ADR 98:** a branch server does not edit head-office data.
- **ADR 99:** checks cover what each server keeps.
- **ADR 100:** sign-in details go only to the branches a user works at.

Departures:

- **No push hint.** Branch servers pull head office's changes every 15 seconds (configurable) instead of being told over a WebSocket.
- **A branch server restored from an older backup is detected, not rebuilt.** It stops sending and both servers alert the owner; rebuilding it from the events head office holds is a support step for now.
- **Some data keeps its own channel.** The IMEI register (Phase 6), customer credit (Phase 10) and suppliers (Phase 11) still travel by the heartbeat channels built for them; the audit chain stays on the server that wrote it, where it is verified. Civil IDs and repair passcodes stay at the branch.
- **No provisional receipt.** A receiver waits for a transfer to arrive by sync (or file) before receiving it.
- **Upgrading.** Run the updated `00_bootstrap.sql` as the database superuser before starting 0.12.0 (it adds the two parameter grants the migration needs). Branch servers that joined before 0.12.0 should re-join (or take a fresh copy) to receive head office's full catalog by sync.
