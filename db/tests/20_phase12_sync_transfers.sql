-- Phase 12 (V0021): every committed transaction that changes a replicated table becomes one sync event with its rows
-- (none when it rolls back, none outside a configured server's transactions); a branch server sends its own operations
-- and never head office's data; head office sends its data to the branch servers named in the rows, and passes rows on
-- without sending them back where they came from; rows from another server are applied exactly (no trigger, no foreign
-- key), versioned rows never go back, inserts are never overwritten, local columns stay, deletes only where allowed;
-- users and customers merge field by field, later edit wins; received events and conflicts are kept and frozen;
-- transfers are written by the right branch only and never receive or write off more than is on the way.
\set ON_ERROR_STOP 1
SET client_min_messages = warning;
SET kite.all_branches = 'on';

-- a third branch with its own server, and a branch server for Sohar (B02)
INSERT INTO core.branch (id, business_id, code, name_en, name_ar) VALUES
  ('a0000000-0000-0000-0000-00000000000c', 'b0000000-0000-0000-0000-000000000001', 'B03', 'Nizwa', 'نزوى');
INSERT INTO core.warehouse (id, business_id, branch_id, code, name_en, name_ar, kind) VALUES
  ('a1000000-0000-0000-0000-00000000000c', 'b0000000-0000-0000-0000-000000000001', 'a0000000-0000-0000-0000-00000000000c', 'SHOP', 'Shop', 'المحل', 'shop');
-- Sohar's branch server (c...02) was registered by the Phase 3 tests.
SELECT kt.assert((SELECT role = 'branch' AND status = 'active' FROM core.server WHERE id = 'c0000000-0000-0000-0000-000000000002'), 'Sohar has its own server');
INSERT INTO core.server (id, business_id, branch_id, role, name, is_self, status) VALUES
  ('c0000000-0000-0000-0000-000000000003', 'b0000000-0000-0000-0000-000000000001', 'a0000000-0000-0000-0000-00000000000c', 'branch', 'Nizwa PC', false, 'active');
INSERT INTO iam."user" (id, business_id, username, display_name_en, display_name_ar, password_hash, status)
VALUES ('ee000000-0000-0000-0000-000000000001', 'b0000000-0000-0000-0000-000000000001', 'salim', 'Salim', 'سالم', 'hash-1', 'active');
SELECT kt.assert(sync.remote_branches() @> ARRAY['a0000000-0000-0000-0000-00000000000b','a0000000-0000-0000-0000-00000000000c']::uuid[]
                 AND cardinality(sync.remote_branches()) = 2, 'the branches with their own server');

CREATE FUNCTION kt.events() RETURNS bigint LANGUAGE sql AS $$ SELECT count(*) FROM sync.outbox WHERE event_type = 'sync.changes' $$;
CREATE FUNCTION kt.last_rows() RETURNS jsonb LANGUAGE sql AS $$
  SELECT payload->'rows' FROM sync.outbox WHERE event_type = 'sync.changes' ORDER BY origin_seq DESC LIMIT 1 $$;
CREATE FUNCTION kt.as_server(p_server text, p_role text, p_branch text) RETURNS void LANGUAGE sql AS $$
  SELECT set_config('kite.capture_server', p_server, false), set_config('kite.capture_role', p_role, false),
         set_config('kite.capture_business', 'b0000000-0000-0000-0000-000000000001', false), set_config('kite.capture_branch', p_branch, false) $$;

-- ---------------------------------------------------------------- nothing outside a configured server's transactions
INSERT INTO catalog.brand (id, business_id, name_en, name_ar) VALUES ('ab000000-0000-0000-0000-000000000001', 'b0000000-0000-0000-0000-000000000001', 'Apple', 'أبل');
SELECT kt.assert(kt.events() = 0, 'migrations and setup are not captured');

-- ---------------------------------------------------------------- head office (combined): its data goes to the branch servers
SELECT kt.as_server('c0000000-0000-0000-0000-000000000001', 'combined', 'a0000000-0000-0000-0000-00000000000a');
BEGIN;
INSERT INTO catalog.brand (id, business_id, name_en, name_ar) VALUES ('ab000000-0000-0000-0000-000000000002', 'b0000000-0000-0000-0000-000000000001', 'Samsung', 'سامسونج');
UPDATE catalog.brand SET name_en = 'Samsung Electronics' WHERE id = 'ab000000-0000-0000-0000-000000000002';
COMMIT;
SELECT kt.assert(kt.events() = 1, 'one transaction, one event');
SELECT kt.assert(jsonb_array_length(kt.last_rows()) = 2 AND kt.last_rows()->0->>'o' = 'i' AND kt.last_rows()->1->>'o' = 'u'
                 AND kt.last_rows()->1->'c' ? 'name_en' AND NOT (kt.last_rows()->1->'c' ? 'name_ar'), 'its rows in order, with the changed columns');
SELECT kt.assert((SELECT target_branches @> ARRAY['a0000000-0000-0000-0000-00000000000b','a0000000-0000-0000-0000-00000000000c']::uuid[]
                    AND relay_origin_server_id IS NULL AND origin_server_id = 'c0000000-0000-0000-0000-000000000001'
                    FROM sync.outbox WHERE event_type = 'sync.changes' ORDER BY origin_seq DESC LIMIT 1), 'for every branch server');
BEGIN;
INSERT INTO catalog.brand (id, business_id, name_en, name_ar) VALUES ('ab000000-0000-0000-0000-000000000003', 'b0000000-0000-0000-0000-000000000001', 'Nokia', 'نوكيا');
ROLLBACK;
SELECT kt.assert(kt.events() = 1 AND NOT EXISTS (SELECT 1 FROM sync.pending_change), 'a rolled-back transaction leaves nothing');
-- a setting for one branch goes to that branch only; one for head office's own branch to nobody
INSERT INTO core.setting (id, business_id, scope, scope_id, key, value) VALUES
  (gen_random_uuid(), 'b0000000-0000-0000-0000-000000000001', 'branch', 'a0000000-0000-0000-0000-00000000000c', 'p12.test', '"x"');
SELECT kt.assert((SELECT target_branches = ARRAY['a0000000-0000-0000-0000-00000000000c']::uuid[] FROM sync.outbox WHERE event_type = 'sync.changes' ORDER BY origin_seq DESC LIMIT 1),
                 'a branch setting goes to its branch');
INSERT INTO core.setting (id, business_id, scope, scope_id, key, value) VALUES
  (gen_random_uuid(), 'b0000000-0000-0000-0000-000000000001', 'branch', 'a0000000-0000-0000-0000-00000000000a', 'p12.test', '"y"');
SELECT kt.assert(kt.events() = 2, 'a setting for head office''s own branch goes nowhere');
-- head office's own operations stay at head office
SELECT kt.move(5, 2.000, 'opening');
SELECT kt.assert(kt.events() = 2, 'head office''s stock movements are not sent down');
-- a user without a role stays at head office: password hashes go only where the user works (18.x)
UPDATE iam."user" SET phone = '+96890000001' WHERE id = 'ee000000-0000-0000-0000-000000000001';
SELECT kt.assert(kt.events() = 2, 'a user with no role is sent nowhere');
-- a role at Nizwa takes the user's row to Nizwa only, added where missing
BEGIN;
INSERT INTO iam.role (id, business_id, code, name_en, name_ar) VALUES ('e1000000-0000-0000-0000-000000000001', 'b0000000-0000-0000-0000-000000000001', 'p12_cashier', 'Cashier', 'أمين صندوق');
INSERT INTO iam.user_branch_role (id, user_id, branch_id, role_id)
VALUES (gen_random_uuid(), 'ee000000-0000-0000-0000-000000000001', 'a0000000-0000-0000-0000-00000000000c', 'e1000000-0000-0000-0000-000000000001');
COMMIT;
SELECT kt.assert(kt.events() = 3, 'the role grant is one event');
SELECT kt.assert((SELECT count(*) = 1 FROM jsonb_array_elements(kt.last_rows()) x
                   WHERE x->>'t' = 'iam.user' AND x->>'o' = 'i' AND (x->>'f')::boolean AND x->'g' = '["a0000000-0000-0000-0000-00000000000c"]'::jsonb
                     AND x->'r'->>'password_hash' = 'hash-1' AND NOT (x->'r' ? 'failed_login_count')), 'with the user''s row for Nizwa, to fill in');
SELECT kt.assert((SELECT x->'g' IS NULL OR cardinality(ARRAY(SELECT jsonb_array_elements_text(x->'g'))) = 2 FROM jsonb_array_elements(kt.last_rows()) x WHERE x->>'t' = 'iam.user_branch_role'),
                 'roles themselves go to every branch server');
-- a user edited at head office: last-writer-wins, field by field, with the clock, to the branches the user works at
UPDATE iam."user" SET display_name_en = 'Salim A.' WHERE id = 'ee000000-0000-0000-0000-000000000001';
SELECT kt.assert(kt.last_rows()->0->'c' ? 'display_name_en' AND kt.last_rows()->0 ? 's', 'a user edit carries its changed fields and its clock');
SELECT kt.assert(kt.last_rows()->0->'g' = '["a0000000-0000-0000-0000-00000000000c"]'::jsonb, 'to Nizwa, where the user works');
SELECT kt.assert(EXISTS (SELECT 1 FROM sync.field_stamp WHERE table_name = 'iam.user' AND row_key = 'ee000000-0000-0000-0000-000000000001'
                          AND column_name = 'display_name_en' AND server_id = 'c0000000-0000-0000-0000-000000000001'), 'the field''s stamp is kept');
-- a sign-in counter alone is not sent
UPDATE iam."user" SET failed_login_count = 2 WHERE id = 'ee000000-0000-0000-0000-000000000001';
SELECT kt.assert(kt.events() = 4, 'local columns alone are not sent');

-- ---------------------------------------------------------------- a branch server sends its operations, not head office's data
SELECT kt.as_server('c0000000-0000-0000-0000-000000000002', 'branch', 'a0000000-0000-0000-0000-00000000000b');
SELECT kt.move(3, 1.500, 'opening', 'a3000000-0000-0000-0000-000000000001', 'a0000000-0000-0000-0000-00000000000b', 'a1000000-0000-0000-0000-00000000000b');
SELECT kt.assert(kt.events() = 5 AND kt.last_rows() @> '[{"t":"inv.stock_movement","o":"i"}]' AND kt.last_rows() @> '[{"t":"inv.stock_balance"}]'
                 AND NOT (kt.last_rows()->0 ? 'g'), 'a branch''s stock movement and balance go up, with no targets');
INSERT INTO catalog.brand (id, business_id, name_en, name_ar) VALUES ('ab000000-0000-0000-0000-000000000004', 'b0000000-0000-0000-0000-000000000001', 'Local', 'محلي');
SELECT kt.assert(kt.events() = 5, 'head office''s tables written on a branch server are not sent');
SELECT set_config('kite.credit_replica', 'on', false);
UPDATE iam."user" SET phone = '+96890000001' WHERE id = 'ee000000-0000-0000-0000-000000000001';
SELECT set_config('kite.credit_replica', '', false);
SELECT kt.assert(kt.events() = 5, 'copies written for head office (credit replica) are not sent back');
SELECT kt.as_server('', '', '');

-- ---------------------------------------------------------------- applying another server's rows, exactly
-- A phone "in stock" with no stock ledger would fail the deferred check here; applied as a copy, nothing of this server checks it.
SELECT sync.apply_changes(jsonb_build_array(jsonb_build_object('t', 'device.device_unit', 'o', 'i', 'r', jsonb_build_object(
  'id', 'a9100000-0000-0000-0000-000000000001', 'business_id', 'b0000000-0000-0000-0000-000000000001', 'branch_id', 'a0000000-0000-0000-0000-00000000000b',
  'warehouse_id', 'a1000000-0000-0000-0000-00000000000b', 'variant_id', 'a3000000-0000-0000-0000-000000000002', 'status', 'in_stock', 'condition', 'brand_new',
  'acquisition_cost', 200, 'accumulated_cost', 200, 'source', 'opening', 'source_doc_type', 'test', 'source_doc_id', gen_random_uuid(), 'version', 3))),
  'c0000000-0000-0000-0000-000000000002', 'a0000000-0000-0000-0000-00000000000b');
SELECT kt.assert((SELECT version = 3 AND status = 'in_stock' FROM device.device_unit WHERE id = 'a9100000-0000-0000-0000-000000000001'), 'applied as it was');
-- (an event always carries the whole row, as it was after the change)
SELECT sync.apply_changes(jsonb_build_array(jsonb_build_object('t', 'device.device_unit', 'o', 'u',
  'r', (SELECT to_jsonb(u) || jsonb_build_object('status', 'sold', 'sold_sale_id', gen_random_uuid(), 'version', 2) FROM device.device_unit u
         WHERE id = 'a9100000-0000-0000-0000-000000000001'))),
  'c0000000-0000-0000-0000-000000000002', 'a0000000-0000-0000-0000-00000000000b');
SELECT kt.assert((SELECT version = 3 AND status = 'in_stock' FROM device.device_unit WHERE id = 'a9100000-0000-0000-0000-000000000001'), 'an older version never goes back over a newer one');
-- insert-only rows are never overwritten
SELECT sync.apply_changes(jsonb_build_array(jsonb_build_object('t', 'device.device_event', 'o', 'i', 'r', jsonb_build_object(
  'id', 'a9200000-0000-0000-0000-000000000001', 'business_id', 'b0000000-0000-0000-0000-000000000001', 'branch_id', 'a0000000-0000-0000-0000-00000000000b',
  'device_unit_id', 'a9100000-0000-0000-0000-000000000001', 'seq', 1, 'event_type', 'received', 'to_status', 'in_stock', 'to_condition', 'brand_new', 'cost_delta', 0))),
  'c0000000-0000-0000-0000-000000000002', NULL);
SELECT sync.apply_changes(jsonb_build_array(jsonb_build_object('t', 'device.device_event', 'o', 'u',
  'r', (SELECT to_jsonb(e) || jsonb_build_object('event_type', 'sold') FROM device.device_event e WHERE id = 'a9200000-0000-0000-0000-000000000001'))),
  'c0000000-0000-0000-0000-000000000002', NULL);
SELECT kt.assert((SELECT event_type = 'received' FROM device.device_event WHERE id = 'a9200000-0000-0000-0000-000000000001'), 'a history row is never rewritten');
-- local columns: the receiver keeps its own; a new row takes the default
SELECT sync.apply_changes(jsonb_build_array(jsonb_build_object('t', 'iam.user', 'o', 'i', 'r', jsonb_build_object(
  'id', 'ee000000-0000-0000-0000-000000000002', 'business_id', 'b0000000-0000-0000-0000-000000000001', 'username', 'huda', 'display_name_en', 'Huda',
  'display_name_ar', 'هدى', 'password_hash', 'hash-2', 'status', 'active', 'version', 1), 's', clock_timestamp())),
  'c0000000-0000-0000-0000-000000000002', 'a0000000-0000-0000-0000-00000000000b');
SELECT kt.assert((SELECT failed_login_count = 0 FROM iam."user" WHERE id = 'ee000000-0000-0000-0000-000000000002'), 'a new user starts with this server''s own counter');
-- users merge field by field: an older edit of a field loses, an edit of another field is taken
SELECT sync.apply_changes(jsonb_build_array(jsonb_build_object('t', 'iam.user', 'o', 'u',
  'r', (SELECT to_jsonb(u) || jsonb_build_object('display_name_en', 'Salim (old)', 'phone', '+96899999999', 'failed_login_count', 9, 'version', 5)
          FROM iam."user" u WHERE id = 'ee000000-0000-0000-0000-000000000001'),
  'c', '["display_name_en","phone","failed_login_count"]'::jsonb, 's', '2001-01-01T00:00:00Z')),
  'c0000000-0000-0000-0000-000000000002', 'a0000000-0000-0000-0000-00000000000b');
SELECT kt.assert((SELECT display_name_en = 'Salim A.' AND phone = '+96899999999' AND failed_login_count = 2 AND version >= 5
                    FROM iam."user" WHERE id = 'ee000000-0000-0000-0000-000000000001'),
                 'the later edit of a field wins, other fields merge, local counters stay, the version never goes back');
SELECT sync.apply_changes(jsonb_build_array(jsonb_build_object('t', 'iam.user', 'o', 'u',
  'r', (SELECT to_jsonb(u) || jsonb_build_object('display_name_en', 'Salim Al Harthy') FROM iam."user" u WHERE id = 'ee000000-0000-0000-0000-000000000001'),
  'c', '["display_name_en"]'::jsonb, 's', clock_timestamp() + interval '1 minute')),
  'c0000000-0000-0000-0000-000000000002', 'a0000000-0000-0000-0000-00000000000b');
SELECT kt.assert((SELECT display_name_en = 'Salim Al Harthy' FROM iam."user" WHERE id = 'ee000000-0000-0000-0000-000000000001'), 'a later edit of the field wins');
SELECT kt.assert((SELECT last >= clock_timestamp() + interval '50 seconds' FROM sync.hlc_state), 'the clock never runs behind what it has seen');
-- deletes only where the table allows them
INSERT INTO iam.role (id, business_id, code, name_en, name_ar) VALUES ('ef000000-0000-0000-0000-000000000001', 'b0000000-0000-0000-0000-000000000001', 'p12', 'P12', 'ف١٢');
INSERT INTO iam.role_permission (role_id, permission_code) VALUES ('ef000000-0000-0000-0000-000000000001', 'INV.VIEW');
SELECT sync.apply_changes(jsonb_build_array(
  jsonb_build_object('t', 'iam.role_permission', 'o', 'd', 'r', jsonb_build_object('role_id', 'ef000000-0000-0000-0000-000000000001', 'permission_code', 'INV.VIEW')),
  jsonb_build_object('t', 'device.device_event', 'o', 'd', 'r', jsonb_build_object('id', 'a9200000-0000-0000-0000-000000000001')),
  jsonb_build_object('t', 'no.such_table', 'o', 'i', 'r', '{}'::jsonb)),
  'c0000000-0000-0000-0000-000000000001', NULL);
SELECT kt.assert(NOT EXISTS (SELECT 1 FROM iam.role_permission WHERE role_id = 'ef000000-0000-0000-0000-000000000001'), 'a removed role permission is removed');
SELECT kt.assert(EXISTS (SELECT 1 FROM device.device_event WHERE id = 'a9200000-0000-0000-0000-000000000001'), 'history is never deleted; unknown tables are skipped');
-- head office passes rows on to the branch they are for, never back to where they came from
SELECT kt.as_server('c0000000-0000-0000-0000-000000000001', 'combined', 'a0000000-0000-0000-0000-00000000000a');
SELECT sync.apply_changes(jsonb_build_array(jsonb_build_object('t', 'inv.transfer', 'o', 'i', 'r', jsonb_build_object(
  'id', 'ac000000-0000-0000-0000-000000000099', 'business_id', 'b0000000-0000-0000-0000-000000000001', 'branch_id', 'a0000000-0000-0000-0000-00000000000b',
  'to_branch_id', 'a0000000-0000-0000-0000-00000000000c', 'peer_branch_id', 'a0000000-0000-0000-0000-00000000000c', 'from_warehouse_id', 'a1000000-0000-0000-0000-00000000000b',
  'number', 'TR-B02-2026-000099', 'total_cost', 0, 'dispatched_by', 'ee000000-0000-0000-0000-000000000001', 'version', 1))),
  'c0000000-0000-0000-0000-000000000002', 'a0000000-0000-0000-0000-00000000000b');
SELECT kt.assert((SELECT target_branches = ARRAY['a0000000-0000-0000-0000-00000000000c']::uuid[] AND relay_origin_server_id = 'c0000000-0000-0000-0000-000000000002'
                    FROM sync.outbox WHERE event_type = 'sync.changes' ORDER BY origin_seq DESC LIMIT 1),
                 'Sohar''s transfer to Nizwa is passed on to Nizwa only, marked as Sohar''s');
SELECT kt.as_server('', '', '');
-- the application may call the apply function but never switch triggers off itself
SET ROLE kite_app;
SELECT kt.expect_error($$SET session_replication_role = replica$$, '42501');
SELECT sync.apply_changes('[]'::jsonb, 'c0000000-0000-0000-0000-000000000002', NULL);
SELECT kt.assert(current_setting('session_replication_role') = 'origin', 'the function puts the setting back');
SELECT kt.expect_error($$DELETE FROM sync.inbox$$, '42501');
RESET ROLE;

-- ---------------------------------------------------------------- received events and conflicts are kept
INSERT INTO sync.inbox (event_id, origin_server_id, origin_seq, event_type, schema_version, aggregate_type, aggregate_id, aggregate_version, business_id,
                        occurred_at, recorded_at, payload, payload_sha256)
VALUES ('ad000000-0000-0000-0000-000000000001', 'c0000000-0000-0000-0000-000000000002', 1, 'sync.changes', 1, 'transaction', gen_random_uuid(), 1,
        'b0000000-0000-0000-0000-000000000001', now(), now(), '{"rows":[]}', sha256('{"rows":[]}'));
SELECT kt.expect_error($$INSERT INTO sync.inbox (event_id, origin_server_id, origin_seq, event_type, schema_version, aggregate_type, aggregate_id, aggregate_version,
                          business_id, occurred_at, recorded_at, payload, payload_sha256) VALUES (gen_random_uuid(), 'c0000000-0000-0000-0000-000000000002', 1,
                          'sync.changes', 1, 'transaction', gen_random_uuid(), 1, 'b0000000-0000-0000-0000-000000000001', now(), now(), '{}', sha256('{}'))$$, '23505');
SELECT kt.expect_error($$UPDATE sync.inbox SET payload = '{"rows":[1]}' WHERE event_id = 'ad000000-0000-0000-0000-000000000001'$$, 'KT004');
UPDATE sync.inbox SET status = 'applied', applied_at = now() WHERE event_id = 'ad000000-0000-0000-0000-000000000001';
SELECT kt.expect_error($$UPDATE sync.inbox SET status = 'failed', applied_at = NULL WHERE event_id = 'ad000000-0000-0000-0000-000000000001'$$, 'KT090');
SELECT kt.expect_error($$DELETE FROM sync.inbox$$, 'KT001');
INSERT INTO sync.conflict (id, business_id, kind, details) VALUES ('ae000000-0000-0000-0000-000000000001', 'b0000000-0000-0000-0000-000000000001', 'security', '{}');
UPDATE sync.conflict SET status = 'resolved', resolved_at = now(), resolution = 'noted' WHERE id = 'ae000000-0000-0000-0000-000000000001';
SELECT kt.expect_error($$UPDATE sync.conflict SET resolution_note = 'x' WHERE id = 'ae000000-0000-0000-0000-000000000001'$$, 'KT090');
SELECT kt.expect_error($$DELETE FROM sync.conflict$$, 'KT001');

-- ---------------------------------------------------------------- transfers: the right branch, never more than is on the way
INSERT INTO acct.account (id, business_id, code, name_en, name_ar, type) VALUES
  ('f0000000-0000-0000-0000-000000001450', 'b0000000-0000-0000-0000-000000000001', '1450', 'Goods in transit', 'بضاعة في الطريق', 'asset')
ON CONFLICT DO NOTHING;
INSERT INTO inv.transfer (id, business_id, branch_id, to_branch_id, peer_branch_id, from_warehouse_id, number, total_cost, dispatched_by)
VALUES ('ac000000-0000-0000-0000-000000000001', 'b0000000-0000-0000-0000-000000000001', 'a0000000-0000-0000-0000-00000000000a', 'a0000000-0000-0000-0000-00000000000b',
        'a0000000-0000-0000-0000-00000000000b', 'a1000000-0000-0000-0000-00000000000a', 'TR-B01-2026-000001', 6.000, 'ee000000-0000-0000-0000-000000000001');
SELECT kt.expect_error($$INSERT INTO inv.transfer (id, business_id, branch_id, to_branch_id, peer_branch_id, from_warehouse_id, number, total_cost, dispatched_by)
  VALUES (gen_random_uuid(), 'b0000000-0000-0000-0000-000000000001', 'a0000000-0000-0000-0000-00000000000a', 'a0000000-0000-0000-0000-00000000000b',
          'a0000000-0000-0000-0000-00000000000b', 'a1000000-0000-0000-0000-00000000000b', 'TR-X', 0, 'ee000000-0000-0000-0000-000000000001')$$, 'KT091');  -- another branch's warehouse
INSERT INTO inv.transfer_line (id, transfer_id, business_id, branch_id, peer_branch_id, line_no, variant_id, posting_class, qty, unit_cost, value) VALUES
  ('ac100000-0000-0000-0000-000000000001', 'ac000000-0000-0000-0000-000000000001', 'b0000000-0000-0000-0000-000000000001', 'a0000000-0000-0000-0000-00000000000a',
   'a0000000-0000-0000-0000-00000000000b', 1, 'a3000000-0000-0000-0000-000000000001', 'accessory', 3, 2.000, 6.000);
SELECT kt.expect_error($$INSERT INTO inv.transfer_line (id, transfer_id, business_id, branch_id, peer_branch_id, line_no, variant_id, posting_class, qty, unit_cost, value)
  VALUES (gen_random_uuid(), 'ac000000-0000-0000-0000-000000000001', 'b0000000-0000-0000-0000-000000000001', 'a0000000-0000-0000-0000-00000000000b',
          'a0000000-0000-0000-0000-00000000000a', 2, 'a3000000-0000-0000-0000-000000000001', 'accessory', 1, 1, 1)$$, 'KT091');   -- lines are the sender's
SELECT kt.expect_error($$UPDATE inv.transfer_line SET qty = 4$$, 'KT001');
SELECT kt.expect_error($$UPDATE inv.transfer SET total_cost = 1 WHERE id = 'ac000000-0000-0000-0000-000000000001'$$, 'KT091');
-- a receipt by the wrong branch, more than is on the way, a write-off before the receiving branch says what is missing
SELECT kt.expect_error($$INSERT INTO inv.transfer_receipt (id, transfer_id, business_id, branch_id, peer_branch_id, warehouse_id, number, value, received_by)
  VALUES (gen_random_uuid(), 'ac000000-0000-0000-0000-000000000001', 'b0000000-0000-0000-0000-000000000001', 'a0000000-0000-0000-0000-00000000000c',
          'a0000000-0000-0000-0000-00000000000a', 'a1000000-0000-0000-0000-00000000000c', 'TRR-X', 0, 'ee000000-0000-0000-0000-000000000001')$$, 'KT091');
INSERT INTO inv.transfer_receipt (id, transfer_id, business_id, branch_id, peer_branch_id, warehouse_id, number, value, received_by) VALUES
  ('ac200000-0000-0000-0000-000000000001', 'ac000000-0000-0000-0000-000000000001', 'b0000000-0000-0000-0000-000000000001', 'a0000000-0000-0000-0000-00000000000b',
   'a0000000-0000-0000-0000-00000000000a', 'a1000000-0000-0000-0000-00000000000b', 'TRR-B02-2026-000001', 4.000, 'ee000000-0000-0000-0000-000000000001');
INSERT INTO inv.transfer_receipt_line (id, receipt_id, transfer_id, transfer_line_id, business_id, branch_id, peer_branch_id, qty, value) VALUES
  (gen_random_uuid(), 'ac200000-0000-0000-0000-000000000001', 'ac000000-0000-0000-0000-000000000001', 'ac100000-0000-0000-0000-000000000001',
   'b0000000-0000-0000-0000-000000000001', 'a0000000-0000-0000-0000-00000000000b', 'a0000000-0000-0000-0000-00000000000a', 2, 4.000);
SELECT kt.assert(inv.transfer_line_open('ac100000-0000-0000-0000-000000000001') = 1, 'one still on the way');
SELECT kt.expect_error($$INSERT INTO inv.transfer_receipt_line (id, receipt_id, transfer_id, transfer_line_id, business_id, branch_id, peer_branch_id, qty, value)
  VALUES (gen_random_uuid(), 'ac200000-0000-0000-0000-000000000001', 'ac000000-0000-0000-0000-000000000001', 'ac100000-0000-0000-0000-000000000001',
          'b0000000-0000-0000-0000-000000000001', 'a0000000-0000-0000-0000-00000000000b', 'a0000000-0000-0000-0000-00000000000a', 1, 2.000)$$, '23505');
SELECT kt.expect_error($$INSERT INTO inv.transfer_write_off (id, transfer_id, transfer_line_id, business_id, branch_id, peer_branch_id, side, qty, value, reason, written_by)
  VALUES (gen_random_uuid(), 'ac000000-0000-0000-0000-000000000001', 'ac100000-0000-0000-0000-000000000001', 'b0000000-0000-0000-0000-000000000001',
          'a0000000-0000-0000-0000-00000000000a', 'a0000000-0000-0000-0000-00000000000b', 'sender', 1, 2.000, 'lost', 'ee000000-0000-0000-0000-000000000001')$$, 'KT091');
INSERT INTO inv.transfer_receipt (id, transfer_id, business_id, branch_id, peer_branch_id, warehouse_id, number, value, received_by, final) VALUES
  ('ac200000-0000-0000-0000-000000000002', 'ac000000-0000-0000-0000-000000000001', 'b0000000-0000-0000-0000-000000000001', 'a0000000-0000-0000-0000-00000000000b',
   'a0000000-0000-0000-0000-00000000000a', 'a1000000-0000-0000-0000-00000000000b', 'TRR-B02-2026-000002', 0, 'ee000000-0000-0000-0000-000000000001', true);
SELECT kt.expect_error($$INSERT INTO inv.transfer_receipt (id, transfer_id, business_id, branch_id, peer_branch_id, warehouse_id, number, value, received_by)
  VALUES (gen_random_uuid(), 'ac000000-0000-0000-0000-000000000001', 'b0000000-0000-0000-0000-000000000001', 'a0000000-0000-0000-0000-00000000000b',
          'a0000000-0000-0000-0000-00000000000a', 'a1000000-0000-0000-0000-00000000000b', 'TRR-B02-2026-000003', 0, 'ee000000-0000-0000-0000-000000000001')$$, 'KT091');
SELECT kt.expect_error($$INSERT INTO inv.transfer_write_off (id, transfer_id, transfer_line_id, business_id, branch_id, peer_branch_id, side, qty, value, reason, written_by)
  VALUES (gen_random_uuid(), 'ac000000-0000-0000-0000-000000000001', 'ac100000-0000-0000-0000-000000000001', 'b0000000-0000-0000-0000-000000000001',
          'a0000000-0000-0000-0000-00000000000b', 'a0000000-0000-0000-0000-00000000000a', 'sender', 1, 2.000, 'lost', 'ee000000-0000-0000-0000-000000000001')$$, 'KT091'); -- the sender's write-off is the sender's
SELECT kt.expect_error($$INSERT INTO inv.transfer_write_off (id, transfer_id, transfer_line_id, business_id, branch_id, peer_branch_id, side, qty, value, reason, written_by)
  VALUES (gen_random_uuid(), 'ac000000-0000-0000-0000-000000000001', 'ac100000-0000-0000-0000-000000000001', 'b0000000-0000-0000-0000-000000000001',
          'a0000000-0000-0000-0000-00000000000a', 'a0000000-0000-0000-0000-00000000000b', 'sender', 2, 4.000, 'lost', 'ee000000-0000-0000-0000-000000000001')$$, 'KT091'); -- only one is missing
INSERT INTO inv.transfer_write_off (id, transfer_id, transfer_line_id, business_id, branch_id, peer_branch_id, side, qty, value, reason, written_by) VALUES
  ('ac300000-0000-0000-0000-000000000001', 'ac000000-0000-0000-0000-000000000001', 'ac100000-0000-0000-0000-000000000001', 'b0000000-0000-0000-0000-000000000001',
   'a0000000-0000-0000-0000-00000000000b', 'a0000000-0000-0000-0000-00000000000a', 'receiver', 1, 2.000, 'broken in the shop', 'ee000000-0000-0000-0000-000000000001');
SELECT kt.assert(inv.transfer_line_open('ac100000-0000-0000-0000-000000000001') = 0, 'every unit received or written off');
SELECT kt.expect_error($$UPDATE inv.transfer_write_off SET qty = 2$$, 'KT001');
-- close entries are the sender's; a closed transfer stays closed
SELECT kt.jv('a0000000-0000-0000-0000-00000000000a');
SELECT kt.expect_error(format($$INSERT INTO inv.transfer_close (id, transfer_id, business_id, branch_id, peer_branch_id, receipt_id, value, journal_id)
  VALUES (gen_random_uuid(), 'ac000000-0000-0000-0000-000000000001', 'b0000000-0000-0000-0000-000000000001', 'a0000000-0000-0000-0000-00000000000b',
          'a0000000-0000-0000-0000-00000000000a', 'ac200000-0000-0000-0000-000000000001', 4.000, %L)$$,
  (SELECT id FROM acct.journal WHERE posting_kind = 'test.p11' ORDER BY id DESC LIMIT 1)), 'KT091');
INSERT INTO inv.transfer_close (id, transfer_id, business_id, branch_id, peer_branch_id, receipt_id, value, journal_id)
SELECT gen_random_uuid(), 'ac000000-0000-0000-0000-000000000001', 'b0000000-0000-0000-0000-000000000001', 'a0000000-0000-0000-0000-00000000000a',
       'a0000000-0000-0000-0000-00000000000b', 'ac200000-0000-0000-0000-000000000001', 4.000, (SELECT id FROM acct.journal WHERE posting_kind = 'test.p11' ORDER BY id DESC LIMIT 1);
UPDATE inv.transfer SET status = 'closed', closed_at = now() WHERE id = 'ac000000-0000-0000-0000-000000000001';
SELECT kt.expect_error($$UPDATE inv.transfer SET status = 'dispatched', closed_at = NULL WHERE id = 'ac000000-0000-0000-0000-000000000001'$$, 'KT091');
SELECT kt.expect_error($$DELETE FROM inv.transfer_line$$, 'KT001');

-- ---------------------------------------------------------------- a phone in transit is received by the branch it was sent to
BEGIN;
INSERT INTO device.device_unit (id, business_id, branch_id, warehouse_id, variant_id, status, condition, acquisition_cost, source, source_doc_type, source_doc_id)
VALUES ('a9100000-0000-0000-0000-000000000002', 'b0000000-0000-0000-0000-000000000001', 'a0000000-0000-0000-0000-00000000000a', 'a1000000-0000-0000-0000-00000000000a',
        'a3000000-0000-0000-0000-000000000002', 'in_stock', 'brand_new', 180.000, 'opening', 'test', gen_random_uuid());
INSERT INTO inv.stock_movement (id, business_id, branch_id, warehouse_id, variant_id, movement_type, qty, value, device_unit_id, source_doc_type, source_doc_id)
VALUES (gen_random_uuid(), 'b0000000-0000-0000-0000-000000000001', 'a0000000-0000-0000-0000-00000000000a', 'a1000000-0000-0000-0000-00000000000a',
        'a3000000-0000-0000-0000-000000000002', 'opening', 1, 180.000, 'a9100000-0000-0000-0000-000000000002', 'test', gen_random_uuid());
COMMIT;
BEGIN;
INSERT INTO inv.transfer (id, business_id, branch_id, to_branch_id, peer_branch_id, from_warehouse_id, number, total_cost, dispatched_by)
VALUES ('ac000000-0000-0000-0000-000000000002', 'b0000000-0000-0000-0000-000000000001', 'a0000000-0000-0000-0000-00000000000a', 'a0000000-0000-0000-0000-00000000000b',
        'a0000000-0000-0000-0000-00000000000b', 'a1000000-0000-0000-0000-00000000000a', 'TR-B01-2026-000002', 180.000, 'ee000000-0000-0000-0000-000000000001');
INSERT INTO inv.transfer_line (id, transfer_id, business_id, branch_id, peer_branch_id, line_no, variant_id, device_unit_id, posting_class, qty, unit_cost, value) VALUES
  ('ac100000-0000-0000-0000-000000000002', 'ac000000-0000-0000-0000-000000000002', 'b0000000-0000-0000-0000-000000000001', 'a0000000-0000-0000-0000-00000000000a',
   'a0000000-0000-0000-0000-00000000000b', 1, 'a3000000-0000-0000-0000-000000000002', 'a9100000-0000-0000-0000-000000000002', 'device', 1, 180.000, 180.000);
SELECT device.apply_event(gen_random_uuid(), 'a9100000-0000-0000-0000-000000000002', 'transferred_out', 'in_transit', NULL, NULL, NULL, NULL, 'transfer',
                          'ac000000-0000-0000-0000-000000000002', NULL, NULL, 0);
INSERT INTO inv.stock_movement (id, business_id, branch_id, warehouse_id, variant_id, movement_type, qty, value, device_unit_id, source_doc_type, source_doc_id)
VALUES (gen_random_uuid(), 'b0000000-0000-0000-0000-000000000001', 'a0000000-0000-0000-0000-00000000000a', 'a1000000-0000-0000-0000-00000000000a',
        'a3000000-0000-0000-0000-000000000002', 'transfer_out', -1, -180.000, 'a9100000-0000-0000-0000-000000000002', 'transfer', 'ac000000-0000-0000-0000-000000000002');
COMMIT;
SELECT kt.expect_error($$SELECT inv.receive_unit('a9100000-0000-0000-0000-000000000002', 'ac000000-0000-0000-0000-000000000002', 'a0000000-0000-0000-0000-00000000000c',
                                                 'a1000000-0000-0000-0000-00000000000c', gen_random_uuid(), NULL)$$, 'KT091');   -- not sent to Nizwa
BEGIN;
SELECT inv.receive_unit('a9100000-0000-0000-0000-000000000002', 'ac000000-0000-0000-0000-000000000002', 'a0000000-0000-0000-0000-00000000000b',
                        'a1000000-0000-0000-0000-00000000000b', gen_random_uuid(), NULL);
INSERT INTO inv.stock_movement (id, business_id, branch_id, warehouse_id, variant_id, movement_type, qty, value, device_unit_id, source_doc_type, source_doc_id)
VALUES (gen_random_uuid(), 'b0000000-0000-0000-0000-000000000001', 'a0000000-0000-0000-0000-00000000000b', 'a1000000-0000-0000-0000-00000000000b',
        'a3000000-0000-0000-0000-000000000002', 'transfer_in', 1, 180.000, 'a9100000-0000-0000-0000-000000000002', 'transfer_receipt', gen_random_uuid());
COMMIT;
SELECT kt.assert((SELECT status = 'in_stock' AND branch_id = 'a0000000-0000-0000-0000-00000000000b' AND warehouse_id = 'a1000000-0000-0000-0000-00000000000b'
                    FROM device.device_unit WHERE id = 'a9100000-0000-0000-0000-000000000002'), 'in stock at Sohar, and the ledger agrees at commit');
SELECT kt.assert((SELECT array_agg(event_type ORDER BY seq) = ARRAY['received','transferred_out','transferred_in'] FROM device.device_event
                   WHERE device_unit_id = 'a9100000-0000-0000-0000-000000000002'), 'its history: received, sent, received again');
SELECT kt.assert(sync.device_targets('a9100000-0000-0000-0000-000000000002') @> ARRAY['a0000000-0000-0000-0000-00000000000a','a0000000-0000-0000-0000-00000000000b']::uuid[],
                 'a transferred phone''s changes go to both branches');
SELECT kt.expect_error($$SELECT inv.receive_unit('a9100000-0000-0000-0000-000000000002', 'ac000000-0000-0000-0000-000000000002', 'a0000000-0000-0000-0000-00000000000b',
                                                 'a1000000-0000-0000-0000-00000000000b', gen_random_uuid(), NULL)$$, 'KT020');   -- received once

-- ---------------------------------------------------------------- either party reads a transfer; only its branch writes
SET ROLE kite_app;
SET kite.all_branches = '';
SET kite.branch_ids = '{a0000000-0000-0000-0000-00000000000b}';
SELECT kt.assert((SELECT count(*) FROM inv.transfer WHERE id IN ('ac000000-0000-0000-0000-000000000001','ac000000-0000-0000-0000-000000000002')) = 2, 'the receiving branch sees the transfers sent to it');
UPDATE inv.transfer SET note = 'x' WHERE id = 'ac000000-0000-0000-0000-000000000002';
SELECT kt.assert((SELECT note IS NULL FROM inv.transfer WHERE id = 'ac000000-0000-0000-0000-000000000002'), 'and cannot change them');
SET kite.branch_ids = '{a0000000-0000-0000-0000-00000000000c}';
SELECT kt.assert((SELECT count(*) FROM inv.transfer) = 1, 'another branch sees only transfers it is party to (the one passed on to it)');
RESET kite.branch_ids;
RESET ROLE;
SET kite.all_branches = 'on';

-- ---------------------------------------------------------------- archiving: only acknowledged events older than a verified backup
SELECT kt.assert(sync.archive_outbox(interval '0 days', NULL) = 0, 'no verified backup, nothing archived');
UPDATE sync.outbox SET status = 'acked', acked_at = now() - interval '100 days' WHERE origin_seq = (SELECT min(origin_seq) FROM sync.outbox);
SELECT kt.assert(sync.archive_outbox(interval '90 days', now() - interval '1 day') = 1, 'the old acknowledged event is archived');
SELECT kt.assert(NOT EXISTS (SELECT 1 FROM sync.outbox WHERE status = 'acked' AND acked_at < now() - interval '90 days')
                 AND EXISTS (SELECT 1 FROM sync.outbox WHERE status = 'pending'), 'pending events stay');

-- ---------------------------------------------------------------- every table is replicated by rule, or kept where it is on purpose
-- Kept at each server: sessions, terminals, printers, parked carts, approvals, backups, number series, licence and control
-- state, certificates, the audit chain (verified where it is written), WhatsApp traffic, the ledger check's results.
-- Carried by their own channels (Phases 6, 10, 11): the IMEI register and its conflicts, customer credit, suppliers and their ledger.
-- Derived on each server from what it holds (Phase 13): the report read models and their queue.
SELECT kt.assert(NOT EXISTS (
  SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
   WHERE c.relkind IN ('r','p') AND n.nspname NOT IN ('pg_catalog','information_schema','sync','public','kt')
     AND NOT EXISTS (SELECT 1 FROM sync.table_rule r WHERE r.table_name = n.nspname || '.' || c.relname)
     AND n.nspname || '.' || c.relname <> ALL (ARRAY[
       'acct.subledger_check','audit.audit_log','core.number_series','core.registration_token','core.server','core.terminal',
       'crm.credit_account','crm.credit_allowance','crm.credit_authorisation','crm.credit_breach','crm.credit_decision','crm.credit_entry_ack',
       'crm.credit_hold_event','crm.credit_ledger','crm.credit_link','crm.credit_policy','crm.credit_reminder','crm.receivable_allocation','crm.receivable_item',
       'device.blocked_imei','device.central_check','device.central_instruction','device.central_link','device.central_registry','device.imei_conflict',
       'device.imei_conflict_side','device.imei_registry','device.reservation','device.transition','iam.approval','iam.permission','iam.session',
       'inv.reservation','lic.command','lic.control_state','lic.licence','lic.message','lic.web_state','notif.gateway_event','notif.gateway_message',
       'notif.inbound_message','notif.outbound_message','notif.relay_state','notif.settings','notif.suppression','notif.test_chat','notif.webhook_seen',
       'ops.backup_run','ops.relocation','pki.authority','pki.certificate','pki.crl','purch.supplier','purch.supplier_entry_ack','purch.supplier_ledger','purch.supplier_push',
       'repair.photo','repair.transition','sales.parked_cart','sales.printer','tax.vat_return',
       'rpt.queue','rpt.sales_day','rpt.sales_docs_day','rpt.ledger_day'])),
  'every table has a sync rule or is listed as kept where it is');
