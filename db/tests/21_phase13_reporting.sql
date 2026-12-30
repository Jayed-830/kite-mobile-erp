-- Phase 13 (V0022): the report read models are exactly their sources after a refresh; every committed sale and journal -
-- this server's own or applied from a branch server in replica mode - is queued for the refresh; a refresh takes only what
-- it read; a damaged read model is found and rebuilt; credit notes count negative and a phone counts by its condition;
-- "data as of" is live for the branches kept here and, for a branch with its own server, the moment head office holds and
-- has applied all its events; a branch server lists only its own branch; the application reads read models only for its
-- branches and cannot write them or see the queue.
\set ON_ERROR_STOP 1
SET client_min_messages = warning;
SET kite.all_branches = 'on';
SELECT kt.as_server('', '', '');

-- ---------------------------------------------------------------- refreshing
-- The earlier test files wrote sales and journals; they are queued and the read models are behind until refreshed.
SELECT kt.assert((SELECT count(*) FROM rpt.queue) > 0, 'earlier sales and journals wait to be counted');
SELECT kt.assert(EXISTS (SELECT 1 FROM rpt.check()), 'the check sees the read models behind their sources');
SELECT kt.assert(rpt.refresh() > 0, 'a refresh counts them');
SELECT kt.assert(NOT EXISTS (SELECT 1 FROM rpt.check()), 'after a refresh every read model equals its source');
SELECT kt.assert(NOT EXISTS (SELECT 1 FROM rpt.queue), 'nothing is left waiting');
SELECT kt.assert(rpt.refresh() = 0, 'a second refresh has nothing to do');
SELECT kt.assert((SELECT sum(gross) FROM rpt.sales_day) =
                 (SELECT sum(CASE WHEN s.doc_type = 'credit_note' THEN -l.gross_amount ELSE l.gross_amount END) FROM sales.sale s JOIN sales.sale_line l ON l.sale_id = s.id),
                 'sales by category add up to every line, credit notes negative');
SELECT kt.assert((SELECT sum(docs) FROM rpt.sales_docs_day) = (SELECT count(*) FROM sales.sale), 'every document is counted once');
SELECT kt.assert((SELECT sum(debit) FROM rpt.ledger_day) = (SELECT sum(debit) FROM acct.journal_line)
                 AND (SELECT sum(credit) FROM rpt.ledger_day) = (SELECT sum(credit) FROM acct.journal_line), 'the ledger by day adds up to every journal line');
-- Each phone line keeps the phone's condition at the sale: the Phase 5 iPhone was sold refurbished and given back (it was later
-- put aside for parts), the other was sold new.
SELECT kt.assert((SELECT count(*) FROM sales.sale_line WHERE device_unit_id IS NOT NULL AND device_condition IS NULL) = 0, 'every phone line has its condition');
SELECT kt.assert((SELECT lines = 2 AND qty = 0 AND gross = 0 FROM rpt.sales_day WHERE category = 'refurbished_device'), 'sold refurbished, then returned: nothing left');
SELECT kt.assert((SELECT lines = 1 AND qty = 1 FROM rpt.sales_day WHERE category = 'new_device'), 'a new phone sold');

-- ---------------------------------------------------------------- a branch server's sale, applied as sync applies it
CREATE FUNCTION kt.rsale(p_sale uuid, p_doc text, p_gross numeric, p_original uuid DEFAULT NULL) RETURNS void LANGUAGE plpgsql AS $$
BEGIN
  INSERT INTO sales.sale (id, business_id, branch_id, warehouse_id, terminal_id, shift_id, cashier_id, number, doc_type, sale_date, completed_at,
                          prices_include_tax, net_total, discount_total, tax_total, gross_total, einvoice_uuid, qr_payload, original_sale_id, credit_reason)
  VALUES (p_sale, 'b0000000-0000-0000-0000-000000000001', 'a0000000-0000-0000-0000-00000000000b', 'a1000000-0000-0000-0000-00000000000b',
          gen_random_uuid(), gen_random_uuid(), gen_random_uuid(), 'INV-B02-T-' || right(p_sale::text, 4), p_doc, DATE '2026-03-10', now(), true,
          p_gross - p_gross / 21, 0, p_gross / 21, p_gross, gen_random_uuid(), 'qr', p_original, CASE WHEN p_doc = 'credit_note' THEN 'return' END);
  INSERT INTO sales.sale_line (id, sale_id, line_no, variant_id, product_type, description_en, description_ar, qty, unit_price, list_price, net_amount,
                               tax_code_id, tax_rate, tax_amount, gross_amount, cost_value)
  VALUES (gen_random_uuid(), p_sale, 1, 'a3000000-0000-0000-0000-000000000001', 'accessory', 'Cable', 'كابل', 2, p_gross / 2, p_gross / 2,
          p_gross - p_gross / 21, '70000000-0000-0000-0000-000000000001', 5, p_gross / 21, p_gross, 1.500);
END $$;
BEGIN;
SET LOCAL session_replication_role = replica;
SELECT kt.rsale('ae000000-0000-0000-0000-000000000001', 'simplified_invoice', 10.500);
SELECT kt.rsale('ae000000-0000-0000-0000-000000000002', 'simplified_invoice', 21.000);
COMMIT;
SELECT kt.assert((SELECT count(*) FROM rpt.queue WHERE kind = 'sales' AND branch_id = 'a0000000-0000-0000-0000-00000000000b' AND day = '2026-03-10') >= 1,
                 'rows applied in replica mode are queued too');
SELECT kt.assert(EXISTS (SELECT 1 FROM rpt.check() WHERE model = 'sales_day'), 'not yet counted');
SELECT rpt.refresh();
SELECT kt.assert((SELECT lines = 2 AND qty = 4 AND gross = 31.500 AND cost = 3.000 AND profit = net - 3.000
                    FROM rpt.sales_day WHERE branch_id = 'a0000000-0000-0000-0000-00000000000b' AND day = '2026-03-10' AND category = 'accessory'),
                 'Sohar''s accessories that day: two sales');
SELECT kt.assert((SELECT docs = 2 AND gross = 31.500 FROM rpt.sales_docs_day
                   WHERE branch_id = 'a0000000-0000-0000-0000-00000000000b' AND day = '2026-03-10' AND doc_type = 'simplified_invoice'), 'two invoices');
BEGIN;
SET LOCAL session_replication_role = replica;
SELECT kt.rsale('ae000000-0000-0000-0000-000000000003', 'credit_note', 10.500, 'ae000000-0000-0000-0000-000000000001');
COMMIT;
SELECT rpt.refresh();
SELECT kt.assert((SELECT lines = 3 AND qty = 2 AND gross = 21.000 AND cost = 1.500 FROM rpt.sales_day
                   WHERE branch_id = 'a0000000-0000-0000-0000-00000000000b' AND day = '2026-03-10' AND category = 'accessory'),
                 'a return takes its sale back out');
SELECT kt.assert(NOT EXISTS (SELECT 1 FROM rpt.check()), 'still exact');
-- A refurbished phone sold, and later reclassified: it stays a refurbished phone in the figures.
BEGIN;
SET LOCAL session_replication_role = replica;
INSERT INTO device.device_unit (id, business_id, branch_id, warehouse_id, variant_id, status, condition, acquisition_cost, accumulated_cost, source,
                                source_doc_type, source_doc_id, sold_sale_id, sold_at)
VALUES ('a9000000-0000-0000-0000-000000000013', 'b0000000-0000-0000-0000-000000000001', 'a0000000-0000-0000-0000-00000000000b', 'a1000000-0000-0000-0000-00000000000b',
        'a3000000-0000-0000-0000-000000000002', 'sold', 'refurbished', 90, 90, 'opening', 'test', gen_random_uuid(), 'ae000000-0000-0000-0000-000000000004', now());
COMMIT;
BEGIN;
INSERT INTO sales.sale (id, business_id, branch_id, warehouse_id, terminal_id, shift_id, cashier_id, number, doc_type, sale_date, completed_at,
                        prices_include_tax, net_total, discount_total, tax_total, gross_total, einvoice_uuid, qr_payload)
SELECT 'ae000000-0000-0000-0000-000000000004', 'b0000000-0000-0000-0000-000000000001', 'a0000000-0000-0000-0000-00000000000b', 'a1000000-0000-0000-0000-00000000000b',
       terminal_id, shift_id, cashier_id, 'INV-B02-T-PHONE', 'simplified_invoice', DATE '2026-03-10', now(), true, 100, 0, 5, 105, gen_random_uuid(), 'qr'
  FROM sales.sale WHERE number = 'INV-B01-2026-007002';
INSERT INTO sales.sale_line (id, sale_id, line_no, variant_id, product_type, description_en, description_ar, qty, unit_price, list_price, net_amount,
                             tax_code_id, tax_rate, tax_amount, gross_amount, cost_value, device_unit_id)
VALUES (gen_random_uuid(), 'ae000000-0000-0000-0000-000000000004', 1, 'a3000000-0000-0000-0000-000000000002', 'device', 'iPhone 15', 'آيفون 15', 1, 105, 105, 100,
        '70000000-0000-0000-0000-000000000001', 5, 5, 105, 90, 'a9000000-0000-0000-0000-000000000013');
COMMIT;
SELECT kt.assert((SELECT device_condition = 'refurbished' FROM sales.sale_line WHERE sale_id = 'ae000000-0000-0000-0000-000000000004'), 'the line keeps the condition at the sale');
BEGIN;
SET LOCAL session_replication_role = replica;
UPDATE device.device_unit SET condition = 'for_parts', status = 'for_parts', sold_sale_id = NULL WHERE id = 'a9000000-0000-0000-0000-000000000013';
COMMIT;
SELECT rpt.rebuild();
SELECT rpt.refresh(1000000);
SELECT kt.assert((SELECT gross = 105 AND cost = 90 FROM rpt.sales_day WHERE branch_id = 'a0000000-0000-0000-0000-00000000000b' AND day = '2026-03-10'
                   AND category = 'refurbished_device'), 'reclassified later, it stays a refurbished phone sold');
SELECT kt.assert(NOT EXISTS (SELECT 1 FROM rpt.check()), 'and the figures stay exact');

-- ---------------------------------------------------------------- journals, a refresh that takes only what it read, a repair
SELECT kt.jv('a0000000-0000-0000-0000-00000000000a', NULL, 'e0000000-0000-0000-0000-000000000001', DATE '2026-01-21');
SELECT kt.jv('a0000000-0000-0000-0000-00000000000a', NULL, 'e0000000-0000-0000-0000-000000000001', DATE '2026-01-22');
SELECT kt.assert((SELECT count(DISTINCT day) FROM rpt.queue WHERE kind = 'ledger') = 2, 'two days queued');
SELECT kt.assert(rpt.refresh(1) = 1, 'a refresh of one queued change');
SELECT kt.assert(EXISTS (SELECT 1 FROM rpt.queue WHERE day = '2026-01-22'), 'the rest stays queued for the next round');
SELECT rpt.refresh();
SELECT kt.assert(NOT EXISTS (SELECT 1 FROM rpt.check()), 'both days counted');
UPDATE rpt.sales_day SET gross = gross + 1 WHERE category = 'accessory' AND day = '2026-03-10';
DELETE FROM rpt.ledger_day WHERE day = '2026-01-22';
SELECT kt.assert((SELECT count(*) FROM rpt.check()) >= 2, 'a damaged read model is found');
SELECT kt.assert(rpt.rebuild() > 0, 'a rebuild queues every branch-day');
SELECT rpt.refresh(1000000);
SELECT kt.assert(NOT EXISTS (SELECT 1 FROM rpt.check()), 'and puts it right');

-- ---------------------------------------------------------------- data as of
-- Head office (combined) keeps Muscat itself; Sohar (B02) and Nizwa (B03) have their own servers.
SELECT kt.assert((SELECT kept_here AND as_of > now() - interval '1 minute' FROM rpt.branch_as_of() WHERE code = 'B01'), 'a branch kept here is live');
SELECT kt.assert((SELECT NOT kept_here AND as_of IS NULL FROM rpt.branch_as_of() WHERE code = 'B03'), 'a branch server never heard from has no time yet');
-- A branch server older than 0.13.0 sends no completeness: the newest change applied from it stands in.
INSERT INTO sync.inbox (event_id, origin_server_id, origin_seq, origin_branch_id, event_type, schema_version, aggregate_type, aggregate_id, aggregate_version,
                        business_id, occurred_at, recorded_at, payload, payload_sha256, via, status, applied_at)
SELECT 'ad000000-0000-0000-0000-0000000000f3', 'c0000000-0000-0000-0000-000000000003', 1, b.id, 'sync.changes', 1, 'transaction', gen_random_uuid(), 1,
       b.business_id, now() - interval '3 hours', now() - interval '3 hours', '{"rows":[]}', sha256(convert_to('{"rows": []}', 'UTF8')), 'online', 'applied', now()
  FROM core.branch b WHERE b.code = 'B03';
SELECT kt.assert((SELECT as_of = (SELECT occurred_at FROM sync.inbox WHERE event_id = 'ad000000-0000-0000-0000-0000000000f3') FROM rpt.branch_as_of() WHERE code = 'B03'),
  'an older branch server is as current as the newest change applied from it');
INSERT INTO sync.peer_cursor (peer_server_id, direction, complete_until, last_contact_at, peer_pending)
VALUES ('c0000000-0000-0000-0000-000000000002', 'in', now() - interval '1 hour', now() - interval '5 minutes', 0)
ON CONFLICT (peer_server_id, direction) DO UPDATE SET complete_until = EXCLUDED.complete_until, last_contact_at = EXCLUDED.last_contact_at, peer_pending = 0;
SELECT kt.assert((SELECT as_of = (SELECT complete_until FROM sync.peer_cursor WHERE peer_server_id = 'c0000000-0000-0000-0000-000000000002' AND direction = 'in')
                    FROM rpt.branch_as_of() WHERE code = 'B02'), 'Sohar is as current as head office holds all its events');
INSERT INTO sync.inbox (event_id, origin_server_id, origin_seq, event_type, schema_version, aggregate_type, aggregate_id, aggregate_version, business_id,
                        occurred_at, recorded_at, payload, payload_sha256)
VALUES ('ad000000-0000-0000-0000-000000000013', 'c0000000-0000-0000-0000-000000000002', 13, 'sync.changes', 1, 'transaction', gen_random_uuid(), 1,
        'b0000000-0000-0000-0000-000000000001', now() - interval '2 hours', now(), '{"rows":[]}', sha256('{"rows":[]}'));
SELECT kt.assert((SELECT as_of < now() - interval '2 hours' AND waiting_here = 1 FROM rpt.branch_as_of() WHERE code = 'B02'),
                 'an event stored but not yet applied holds the time back to just before it');
UPDATE sync.inbox SET status = 'failed', error = 'test' WHERE event_id = 'ad000000-0000-0000-0000-000000000013';
SELECT kt.assert((SELECT as_of < now() - interval '2 hours' AND failed_here = 1 FROM rpt.branch_as_of() WHERE code = 'B02'), 'so does a failed one');
UPDATE sync.inbox SET status = 'applied', applied_at = now(), error = NULL WHERE event_id = 'ad000000-0000-0000-0000-000000000013';
SELECT kt.assert((SELECT as_of > now() - interval '61 minutes' FROM rpt.branch_as_of() WHERE code = 'B02'), 'once applied, the time moves on');
-- A branch server holds only its own branch's figures, live.
BEGIN;
UPDATE core.server SET role = 'branch', branch_id = 'a0000000-0000-0000-0000-00000000000b' WHERE is_self;
SELECT kt.assert((SELECT count(*) = 1 AND bool_and(kept_here) AND min(code) = 'B02' FROM rpt.branch_as_of()), 'a branch server lists only its own branch');
ROLLBACK;

-- ---------------------------------------------------------------- access
GRANT SELECT ON ALL TABLES IN SCHEMA kt TO kite_app;
SET ROLE kite_app;
SET kite.all_branches = '';
SET kite.branch_ids = '{a0000000-0000-0000-0000-00000000000a}';
SELECT kt.assert((SELECT count(*) FROM rpt.sales_day WHERE branch_id = 'a0000000-0000-0000-0000-00000000000b') = 0, 'a Muscat user does not see Sohar''s figures');
SELECT kt.assert((SELECT count(*) FROM rpt.sales_day) > 0, 'but sees Muscat''s');
SELECT kt.expect_error($$SELECT count(*) FROM rpt.queue$$, '42501');
SELECT kt.expect_error($$UPDATE rpt.sales_day SET gross = 0$$, '42501');
SELECT kt.expect_error($$DELETE FROM rpt.ledger_day$$, '42501');
SELECT kt.assert(rpt.refresh() >= 0, 'the application may run a refresh');
RESET ROLE;
SET kite.all_branches = 'on';
