# Moving KITE to a new PC by restoring a backup (0.13.1)

KITE MOBILE ERP · Nextdab · version 0.13.1 · January 2027

The owner's request: *"after restore from backup everything should moved in new pc, also the license"* and *"after successful restore from
backup in new pc make inactive old pc"*.

## What the owner does

1. Install KITE on the new PC as usual (database, roles, the server). It shows its **setup code**.
2. On the new PC's first screen choose **Restore from a backup**: the setup code, a daily backup file (`.kbak`, from the old PC's
   `backups\logical` folder or the off-machine copy) and the printed **recovery key**. If the old PC still works, make a new backup on it
   first (Backups > Run a backup now): work done after the backup is not in it.
3. KITE restores and says what it brought: the business, this server, when the backup was made and on which PC, the licence and its end
   date, and what happens to the old PC. Everyone signs in again with their own password (and authenticator, if they use one).
4. Tills and other PCs that used the old PC's address are pointed at the new PC (or the new PC is given the old PC's address).

Nothing has to be done at Nextdab: no new licence is needed.

## What moves

Everything in the server: the data, the users with their passwords, PINs and two-step secrets, the roles, the settings and modules, the
terminals, the server's keys (secrets, backup, business certificate authority, sync TLS, branch certificate), its identity (server id,
installation ID) and the licence. The printed recovery key stays the installation's key. The internet address for WhatsApp moves too (the
tunnel runs on the new PC; the old PC gives it up when it stops).

A backup made by KITE 0.13.0 or earlier holds the database only, without the server's keys, so it cannot move a server: the restore screen
says so (update the old PC and make a new backup; if the old PC is lost, Nextdab support restores by hand, runbook 19.5). A base backup (the
`base` folder) is for a support restore to a point in time and is refused the same way.

## How the old PC stops

| Server | Who stops the old PC | When |
| --- | --- | --- |
| Single shop or head office | **Nextdab.** The new PC sends a new device key of its own with its first check-in; Nextdab Admin 5.61 moves the installation (same installation ID, same licence) to that key and refuses the old key as *moved*. | At the old PC's next check-in (every few hours while it is online). |
| Branch server | **Head office.** The new PC asks head office for a new certificate with the old one; head office issues it for the same branch server and revokes the old one as *moved*. | At the old PC's next contact with head office (heartbeat every 30 seconds). |

The old PC then switches itself off: nobody can sign in, its tills cannot sell, it makes no backups and no check-ins, and its first screen
says *"This KITE was moved to another PC"* (English and Arabic). A head office that moved also refuses branch servers that still use its old
address, which then say *"Head office was moved to another PC. Enter its new address"*.

If two PCs restore the same backup, the first one to reach Nextdab (or head office) keeps the server; the other stops at once.

## Branch servers and head office

- **A branch server restored on a new PC** reaches head office first: new certificate, then its own events that head office holds and the
  backup did not (sales made on the old PC after the backup and sent to head office). They are applied, kept under their numbers, and the
  document numbers go on after them. Until this has worked the branch server does not write (people can sign in and look); the Servers page
  says why and **Finish the move** tries again.
- **Head office restored on a new PC** numbers its sync events far above anything the old PC gave out, so no branch server misses a change.
  Branch servers reach head office by its address: give the new PC the old PC's address, or on each branch server change it under
  **Servers > Head office address** (accepted only if the address answers with this business's own certificate authority). Branch
  servers' own sales come back to head office by themselves. Changes made at head office after the backup are not in it.

## What was built

**Server.** Backup format 2 (`BackupBundle`: manifest, keys, database part, all under the backup key, written straight into the
encryption) read by the weekly check and `backup-decrypt`; `RestoreService` and `POST /api/v1/setup/restore` (the file as the body, the
setup code and recovery key as headers); `RelocationService` (Nextdab device key change, the old PC stopping, a branch server's new
certificate and its own events, head office's new address); `RelocationGate` (nothing runs during a restore, a moved-away PC answers only
with where it went, an unfinished branch server does not write); head office's `POST /sync/v1/rekey` and `GET /sync/v1/own`; error codes
SRV-010 to SRV-012 and BAK-004 to BAK-007. Background work runs only while the server is working (`ServerContext.IsWorking`).

**Database (V0023).** `ops.relocation` (the move record, kept on each server), `sync.outbox_jump` and `sync.jump_numbering` (a restored
head office's numbering, recorded), `sync.outbox_holes` (the weekly check's hole count), `sync.adopt_own_event` (a branch server's own
events back under their numbers, only its own, in order), `core.number_series_catch_up`, certificates revocable as `moved`.

**Web.** The first screen's third choice *Restore from a backup* and its result; the moved page on the old PC; the *Moved to this PC*
panel, *Finish the move* and *Head office address* on the Servers page; a banner while a branch server's move is unfinished. English and
Arabic.

**Nextdab Admin 5.61** (built on 5.60, which another chat made the same day for MOBILE STORE ERP): `/v1/kme/checkin` takes `new_key` once
and answers `key_changed`, refuses the old key with `moved`; the customer's page shows the move; *Clear device key* also forgets the moves;
NEXTDAB_PROTOCOL part 25. Nothing changed for the other products.

## Found on the way

- **A head office with branch servers could not be restored with `pg_restore`, and its weekly restore check would have failed.** Sync
  applies rows from other servers without this server's foreign-key checks (a branch server's sale names a till only that branch server
  has), so recreating the foreign keys after the data stopped at the first one. Foreign keys are now added after the data as NOT VALID and
  then checked one by one (ADR 105).
- **The outbox was never archived.** The weekly check wrote which backup it restored only into its notes, and archiving waits for a
  checked backup. It is now recorded properly (ADR 109).
- **A customer's WhatsApp tap or a delivery status could be lost** when it was written at the same moment as another WhatsApp event:
  the relay could read the later-numbered one first and never read the earlier one. This is what made the Phase 8 exit gate fail now
  and then (it failed again on this release's first CI run). Event numbers are now given in commit order (V0024, ADR 110), with a test
  that fails without it.
- **Archiving could have restarted the numbering at 1** on a quiet server whose every event was old enough. The newest event is now always
  kept (ADR 109).

## Tests

| Where | What |
| --- | --- |
| `tests/Kite.IntegrationTests/MoveToNewPcTests.cs` (real servers, real `pg_dump` / `pg_restore`; CI job `move-to-new-pc`) | A single shop restored on a new PC has the same sales, users and password hashes, journals, terminals, licence, Nextdab key, audit rows and modules; the same installation ID, server id, recovery key, business CA; a value sealed with the old PC's secrets key opens; the owner signs in with the same password and authenticator; the new PC's check-in moves the installation at Nextdab and the old PC's is refused, so it stops (sign-in, till, backups refused; sessions revoked); the new PC sells and its backup holds the keys. A branch server restored from an older backup gets a new certificate and its three newer sales back, the same outbox numbers and document numbers, stock equal; its next sale's number follows the old PC's; head office takes it without a conflict; the old PC stops at its heartbeat; a third PC restoring the same backup stops at once. A branch server that cannot reach head office does not write until *Finish the move*. Head office restored with a branch server numbers on above the old PC; the branch server takes the new address (a different business's head office is refused), gets head office's new changes and sends its sales; the old head office stops and tells a branch server still sent there; the new head office's weekly check passes. Refusals: wrong setup code, wrong or malformed recovery key, a changed or cut file, a 0.13.0 backup, a base backup, a newer KITE's backup, an already set up server; a restore that fails half-way leaves a new, empty KITE that sets up normally. Run locally against a throwaway copy of Nextdab Admin 5.61 too (`KITE_TEST_NEXTDAB_URL`). |
| `tests/Kite.IntegrationTests/MoveUnitTests.cs` | The format 2 round trip (manifest, keys, a 3 MiB dump); format 1 dumps and base tars still read; another key, a changed byte, a cut file refused; the key store's export, import, undo and refusal of key names outside the data folder; what a restore refuses; the dump entries left out and the foreign keys parsed; document numbers collected; the secret protector reloaded; a repeated certificate request recognised. |
| `tests/Kite.IntegrationTests/GatewayEventOrderTests.cs` | A WhatsApp event written while another is still uncommitted waits for it; a reader after N sees the earlier one first and never a later one alone; a rolled-back number leaves a gap and numbers never go back. |
| `db/tests/22_move_to_new_pc.sql` | The numbering jump and its record, no other hole; own events adopted only in order and only this server's; number series move on and never back; archiving keeps the newest event and the numbering goes on; the move record's rules and grants. |
| `src/client/apps/web/src/test/move.test.tsx` | The restore screen (a wrong key refused with its reason, then the result with the business, licence and notes); the moved page in English and Arabic; a restored branch server's banner, *Finish the move* and the head office address; a restored head office's panel in Arabic. |
| `e2e/move.mjs` (CI job `e2e-move`) | In a browser: a shop's real backup restored from the new PC's first screen; the owner signs in there with the same password and authenticator; the same installation ID, licence and sales; Nextdab moves the installation; the old PC is refused, stops and says so in English and Arabic; the new PC's backup keeps the same recovery key. |
| Nextdab Admin 5.61 (Linux, Node 22, a throwaway copy) | 16 move checks (bind, move, lost answer, old PC refused, second restore refused, unknown key, short key ignored, moving again, a never-seen installation, an older KITE unchanged) and every product's check-in route and the pages. |
