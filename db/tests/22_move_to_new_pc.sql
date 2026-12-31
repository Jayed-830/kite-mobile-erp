-- 0.13.1 (V0023): moving KITE to a new PC by restoring a backup. A restored head office's event numbers jump far above the
-- old PC's (recorded, so the backup check still finds no other hole); a restored branch server takes back its own events from
-- head office only in order and only its own, acknowledged under their numbers; document numbers go on after the numbers those
-- events used; archiving never takes the newest event; a certificate can be revoked as moved; the move record is the
-- application's to write but never to delete.
\set ON_ERROR_STOP 1
SET client_min_messages = warning;
SET kite.all_branches = 'on';
SELECT kt.as_server('', '', '');

-- ---------------------------------------------------------------- the numbering jump
SET ROLE kite_app;
SELECT kt.assert(sync.outbox_holes() = 0, 'no hole in the numbers before a jump');
CREATE TEMP TABLE before_jump AS SELECT coalesce(max(origin_seq), 0) AS m FROM sync.outbox;
SELECT kt.assert(sync.jump_numbering(1000, 'restored from a backup (test)') = (SELECT m FROM before_jump) + 1000, 'the jump goes on 1000 numbers on');
SELECT kt.expect_error($$SELECT sync.jump_numbering(1, 'no')$$, 'KT004');
INSERT INTO sync.outbox (event_id, event_type, schema_version, aggregate_type, aggregate_id, aggregate_version, business_id, origin_server_id, occurred_at, payload)
VALUES ('5a000000-0000-0000-0000-000000000001', 'core.after_jump', 1, 'x', 'b0000000-0000-0000-0000-000000000001', 1,
        'b0000000-0000-0000-0000-000000000001', 'c0000000-0000-0000-0000-000000000001', now(), '{"after":"jump"}');
SELECT kt.assert((SELECT origin_seq FROM sync.outbox WHERE event_id = '5a000000-0000-0000-0000-000000000001') = (SELECT m FROM before_jump) + 1000,
                 'the next event takes the first number after the jump');
INSERT INTO sync.outbox (event_id, event_type, schema_version, aggregate_type, aggregate_id, aggregate_version, business_id, origin_server_id, occurred_at, payload)
VALUES ('5a000000-0000-0000-0000-000000000002', 'core.after_jump', 1, 'x', 'b0000000-0000-0000-0000-000000000001', 1,
        'b0000000-0000-0000-0000-000000000001', 'c0000000-0000-0000-0000-000000000001', now(), '{"after":"jump 2"}');
SELECT kt.assert((SELECT origin_seq FROM sync.outbox WHERE event_id = '5a000000-0000-0000-0000-000000000002') = (SELECT m FROM before_jump) + 1001,
                 'and the numbering goes on without holes from there');
SELECT kt.assert(sync.outbox_holes() = 0, 'the jump is recorded, so it is not a hole');
SELECT kt.expect_error($$INSERT INTO sync.outbox_jump (after_seq, next_seq, reason) VALUES (1, 100, 'by hand')$$, '42501');
RESET ROLE;
-- A hole no jump explains is found (the numbers are made by hand here, as nothing in KITE can make one).
CREATE TEMP TABLE outbox_copy AS SELECT origin_seq FROM sync.outbox;
SELECT kt.assert((SELECT count(*) FROM (SELECT origin_seq, lag(origin_seq) OVER (ORDER BY origin_seq) AS prev FROM outbox_copy) x
                   WHERE x.prev IS NOT NULL AND x.origin_seq > x.prev + 1) = CASE WHEN (SELECT m FROM before_jump) = 0 THEN 0 ELSE 1 END,
                 'exactly the one gap in the numbers, which is the recorded jump');

-- ---------------------------------------------------------------- a branch server takes its own events back
SET ROLE kite_app;
CREATE TEMP TABLE own_last AS SELECT max(origin_seq) AS m FROM sync.outbox;
SELECT kt.expect_error($$SELECT sync.adopt_own_event('5a000000-0000-0000-0000-000000000010', (SELECT m FROM own_last) + 1, 'sync.changes', 1, 'transaction',
    gen_random_uuid(), 1, 'b0000000-0000-0000-0000-000000000001', NULL, 'c0000000-0000-0000-0000-0000000000ff', NULL, NULL, now(), '{"rows":[]}', NULL)$$, 'KT004');
SELECT kt.expect_error($$SELECT sync.adopt_own_event('5a000000-0000-0000-0000-000000000010', (SELECT m FROM own_last) + 2, 'sync.changes', 1, 'transaction',
    gen_random_uuid(), 1, 'b0000000-0000-0000-0000-000000000001', NULL, 'c0000000-0000-0000-0000-000000000001', NULL, NULL, now(), '{"rows":[]}', NULL)$$, 'KT004');
SELECT sync.adopt_own_event('5a000000-0000-0000-0000-000000000010', (SELECT m FROM own_last) + 1, 'sync.changes', 1, 'transaction',
    '5a000000-0000-0000-0000-0000000000aa', 1, 'b0000000-0000-0000-0000-000000000001', NULL, 'c0000000-0000-0000-0000-000000000001', NULL, NULL,
    now() - interval '1 hour', '{"rows":[{"t":"sales.sale","o":"i","r":{"number":"INV-B01-2026-000041"}}]}', NULL);
SELECT kt.assert((SELECT status = 'acked' AND acked_at IS NOT NULL AND origin_seq = (SELECT m FROM own_last) + 1
                         AND payload_sha256 = sha256(convert_to(payload::text, 'UTF8')) AND aggregate_id = '5a000000-0000-0000-0000-0000000000aa'
                    FROM sync.outbox WHERE event_id = '5a000000-0000-0000-0000-000000000010'), 'taken back under its number, acknowledged, as it was');
RESET ROLE;

-- ---------------------------------------------------------------- document numbers go on after the ones taken back
INSERT INTO core.number_series (id, business_id, branch_id, doc_type, prefix, fiscal_year, next_value)
VALUES ('5b000000-0000-0000-0000-000000000001', 'b0000000-0000-0000-0000-000000000001', 'a0000000-0000-0000-0000-00000000000a', 'mv_test', 'MVT-B01-2026-', 2026, 5);
SET ROLE kite_app;
SELECT kt.assert(core.number_series_catch_up(ARRAY['MVT-B01-2026-000009', 'MVT-B01-2026-00000x', 'MVT-B01-2026-', 'OTHER-000500', 'MVT-B01-2026-000007']) = 1,
                 'one series moved on');
SELECT kt.assert((SELECT next_value FROM core.number_series WHERE id = '5b000000-0000-0000-0000-000000000001') = 10, 'it goes on after the highest number used');
SELECT kt.assert(core.number_series_catch_up(ARRAY['MVT-B01-2026-000003']) = 0, 'a lower number never moves a series back');
SELECT kt.assert((SELECT next_value FROM core.number_series WHERE id = '5b000000-0000-0000-0000-000000000001') = 10, 'still 10');
RESET ROLE;

-- ---------------------------------------------------------------- archiving keeps the newest event
SET ROLE kite_app;
UPDATE sync.outbox SET status = 'acked', acked_at = now() WHERE status = 'pending';
RESET ROLE;
UPDATE sync.outbox SET acked_at = now() - interval '400 days' WHERE status = 'acked';
SET ROLE kite_app;
SELECT sync.archive_outbox(interval '90 days', now());
SELECT kt.assert((SELECT count(*) FROM sync.outbox) = 1, 'everything old is archived but the newest event');
SELECT kt.assert((SELECT origin_seq FROM sync.outbox) = (SELECT m FROM own_last) + 1, 'the newest one stays');
INSERT INTO sync.outbox (event_id, event_type, schema_version, aggregate_type, aggregate_id, aggregate_version, business_id, origin_server_id, occurred_at, payload)
VALUES ('5a000000-0000-0000-0000-000000000003', 'core.after_archive', 1, 'x', 'b0000000-0000-0000-0000-000000000001', 1,
        'b0000000-0000-0000-0000-000000000001', 'c0000000-0000-0000-0000-000000000001', now(), '{}');
SELECT kt.assert((SELECT origin_seq FROM sync.outbox WHERE event_id = '5a000000-0000-0000-0000-000000000003') = (SELECT m FROM own_last) + 2,
                 'the numbering goes on after an archive (it never starts again at 1)');
RESET ROLE;

-- ---------------------------------------------------------------- the move record and moved certificates
SET ROLE kite_app;
INSERT INTO ops.relocation (server_id, restored_at, backup_made_at, from_machine, nextdab_new_key, rekey_pending)
VALUES ('c0000000-0000-0000-0000-000000000001', now(), now() - interval '1 day', 'OLD-PC', 'k-0123456789abcdef0123456789', false);
UPDATE ops.relocation SET nextdab_new_key = NULL, nextdab_moved_at = now() WHERE server_id = 'c0000000-0000-0000-0000-000000000001';
SELECT kt.expect_error($$UPDATE ops.relocation SET retired_at = now() WHERE server_id = 'c0000000-0000-0000-0000-000000000001'$$, '23514');
SELECT kt.expect_error($$UPDATE ops.relocation SET retired_at = now(), retired_reason = 'bored' WHERE server_id = 'c0000000-0000-0000-0000-000000000001'$$, '23514');
SELECT kt.expect_error($$UPDATE ops.relocation SET nextdab_new_key = 'short' WHERE server_id = 'c0000000-0000-0000-0000-000000000001'$$, '23514');
UPDATE ops.relocation SET retired_at = now(), retired_reason = 'nextdab', retired_note = 'moved' WHERE server_id = 'c0000000-0000-0000-0000-000000000001';
SELECT kt.expect_error($$DELETE FROM ops.relocation$$, '42501');
SELECT kt.expect_error($$INSERT INTO ops.relocation (server_id) VALUES ('c0000000-0000-0000-0000-0000000000ff')$$, '23503');
RESET ROLE;
SELECT kt.assert(pg_get_constraintdef((SELECT oid FROM pg_constraint WHERE conname = 'certificate_revoked_reason_check')) LIKE '%moved%',
                 'a certificate can be revoked because its server moved');
SELECT kt.assert(has_column_privilege('kite_app', 'ops.backup_run', 'source_run_id', 'UPDATE'), 'the weekly check records which backup it restored');
SELECT kt.assert(NOT has_table_privilege('kite_app', 'sync.outbox_jump', 'INSERT'), 'jumps are made only by the restore function');
DELETE FROM ops.relocation;   -- as superuser, so later files see a server that never moved
