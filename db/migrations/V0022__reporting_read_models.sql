-- Phase 13: owner control panel and reporting (blueprint 2.2 "Reporting (rpt)", 9.7, 17.7, 21.1; master prompt 19-20).
-- Read models for the heavy consolidated reports, refreshed after each change is committed - by this server or applied from a
-- branch server's sync batch - so reports never slow the till or the sync path, and the "data as of" time of every branch.

CREATE SCHEMA IF NOT EXISTS rpt;
GRANT USAGE ON SCHEMA rpt TO kite_app, kite_ro;

-- ================================================================ what has changed since the read models were refreshed
-- One row per committed change of a branch's day (a sale, a journal). Rows are never updated, so a till never waits on another
-- till here; the refresher deletes exactly the rows it has read, so a change committed while it works stays for the next round.
CREATE TABLE rpt.queue (
  id         bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  kind       text NOT NULL CHECK (kind IN ('sales','ledger')),
  branch_id  uuid,
  day        date NOT NULL,
  queued_at  timestamptz NOT NULL DEFAULT now()
);

-- ================================================================ a phone's condition when it was sold
-- A phone's category in the sales figures is its condition at the sale (a phone returned and later reclassified stays where it
-- was sold). Written by the till when the line is written; applied as it came on head office.
ALTER TABLE sales.sale_line ADD COLUMN device_condition text
  CHECK (device_condition IN ('brand_new','used','refurbished','damaged','for_parts'));
CREATE FUNCTION sales.sale_line_condition() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
BEGIN
  IF NEW.device_unit_id IS NOT NULL AND NEW.device_condition IS NULL THEN
    SELECT u.condition INTO NEW.device_condition FROM device.device_unit u WHERE u.id = NEW.device_unit_id;
  END IF;
  RETURN NEW;
END $$;
CREATE TRIGGER sale_line_condition BEFORE INSERT ON sales.sale_line FOR EACH ROW EXECUTE FUNCTION sales.sale_line_condition();
-- Lines written before this version take the phone's condition now: the best that is known.
UPDATE sales.sale_line l SET device_condition = u.condition FROM device.device_unit u WHERE u.id = l.device_unit_id AND l.device_condition IS NULL;

-- ================================================================ sales by branch, day and category
-- Lines of invoices count positive, lines of credit notes negative. A phone's category is its condition when sold.
CREATE TABLE rpt.sales_day (
  branch_id  uuid NOT NULL REFERENCES core.branch(id),
  day        date NOT NULL,
  category   text NOT NULL CHECK (category IN ('new_device','used_device','refurbished_device','accessory','spare_part','service','consumable')),
  lines      integer NOT NULL,
  qty        numeric(18,3) NOT NULL,
  net        numeric(18,3) NOT NULL,
  tax        numeric(18,3) NOT NULL,
  gross      numeric(18,3) NOT NULL,
  discount   numeric(18,3) NOT NULL,
  cost       numeric(18,3) NOT NULL,
  profit     numeric(18,3) NOT NULL,
  PRIMARY KEY (branch_id, day, category)
);

-- Documents by branch, day and type: how many, and their totals as printed.
CREATE TABLE rpt.sales_docs_day (
  branch_id  uuid NOT NULL REFERENCES core.branch(id),
  day        date NOT NULL,
  doc_type   text NOT NULL CHECK (doc_type IN ('simplified_invoice','tax_invoice','credit_note')),
  docs       integer NOT NULL,
  customers  integer NOT NULL,
  net        numeric(18,3) NOT NULL,
  tax        numeric(18,3) NOT NULL,
  gross      numeric(18,3) NOT NULL,
  discount   numeric(18,3) NOT NULL,
  rounding   numeric(18,3) NOT NULL,
  PRIMARY KEY (branch_id, day, doc_type)
);

-- ================================================================ the ledger by branch, day and account
-- Branch is a dimension on journal lines (17.2); a line without a branch is head office's. The year-end close is kept apart so
-- statements can leave it out.
CREATE TABLE rpt.ledger_day (
  branch_id  uuid REFERENCES core.branch(id),
  day        date NOT NULL,
  account_id uuid NOT NULL REFERENCES acct.account(id),
  year_end   boolean NOT NULL,
  lines      integer NOT NULL,
  debit      numeric(18,3) NOT NULL,
  credit     numeric(18,3) NOT NULL,
  CONSTRAINT ledger_day_key UNIQUE NULLS NOT DISTINCT (branch_id, day, account_id, year_end)
);
CREATE INDEX ledger_day_day ON rpt.ledger_day (day);

-- ================================================================ computing a day
-- The one definition of each read model: the refresh writes it, the check compares against it.
CREATE FUNCTION rpt.sales_day_of(p_branch uuid, p_day date)
RETURNS TABLE (category text, lines integer, qty numeric, net numeric, tax numeric, gross numeric, discount numeric, cost numeric, profit numeric)
LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp AS $$
  SELECT CASE WHEN l.product_type = 'device' THEN
                CASE coalesce(l.device_condition, u.condition, 'brand_new') WHEN 'brand_new' THEN 'new_device' WHEN 'refurbished' THEN 'refurbished_device' ELSE 'used_device' END
              ELSE l.product_type END,
         count(*)::integer,
         sum(CASE WHEN s.doc_type = 'credit_note' THEN -l.qty ELSE l.qty END),
         sum(CASE WHEN s.doc_type = 'credit_note' THEN -l.net_amount ELSE l.net_amount END),
         sum(CASE WHEN s.doc_type = 'credit_note' THEN -l.tax_amount ELSE l.tax_amount END),
         sum(CASE WHEN s.doc_type = 'credit_note' THEN -l.gross_amount ELSE l.gross_amount END),
         sum(CASE WHEN s.doc_type = 'credit_note' THEN -l.discount_amount ELSE l.discount_amount END),
         sum(CASE WHEN s.doc_type = 'credit_note' THEN -l.cost_value ELSE l.cost_value END),
         sum(CASE WHEN s.doc_type = 'credit_note' THEN -(l.net_amount - l.cost_value) ELSE l.net_amount - l.cost_value END)
    FROM sales.sale s JOIN sales.sale_line l ON l.sale_id = s.id
    LEFT JOIN device.device_unit u ON u.id = l.device_unit_id
   WHERE s.branch_id = p_branch AND s.sale_date = p_day
   GROUP BY 1
$$;

CREATE FUNCTION rpt.sales_docs_day_of(p_branch uuid, p_day date)
RETURNS TABLE (doc_type text, docs integer, customers integer, net numeric, tax numeric, gross numeric, discount numeric, rounding numeric)
LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp AS $$
  SELECT s.doc_type, count(*)::integer, count(DISTINCT s.customer_id)::integer,
         sum(s.net_total), sum(s.tax_total), sum(s.gross_total), sum(s.discount_total), sum(s.cash_rounding)
    FROM sales.sale s
   WHERE s.branch_id = p_branch AND s.sale_date = p_day
   GROUP BY 1
$$;

CREATE FUNCTION rpt.ledger_day_of(p_branch uuid, p_day date)
RETURNS TABLE (account_id uuid, year_end boolean, lines integer, debit numeric, credit numeric)
LANGUAGE sql STABLE SET search_path = pg_catalog, pg_temp AS $$
  SELECT jl.account_id, j.posting_kind = 'acct.year_end', count(*)::integer, sum(jl.debit), sum(jl.credit)
    FROM acct.journal_line jl JOIN acct.journal j ON j.id = jl.journal_id
   WHERE jl.branch_id IS NOT DISTINCT FROM p_branch AND j.journal_date = p_day
   GROUP BY 1, 2
$$;

-- ================================================================ refreshing
-- One refresher at a time (a lock for the whole business): a report that refreshes before it reads waits for one already
-- running, then sees its result. Returns the number of branch-days refreshed.
CREATE FUNCTION rpt.refresh(p_max integer DEFAULT 5000) RETURNS integer
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
DECLARE
  v_ids  bigint[];
  v_done integer := 0;
  r      record;
BEGIN
  PERFORM pg_advisory_xact_lock(hashtextextended('kite.rpt.refresh', 0));
  SELECT array_agg(id) INTO v_ids FROM (SELECT id FROM rpt.queue ORDER BY id LIMIT p_max) q;
  IF v_ids IS NULL THEN RETURN 0; END IF;
  FOR r IN SELECT DISTINCT kind, branch_id, day FROM rpt.queue WHERE id = ANY (v_ids) LOOP
    IF r.kind = 'sales' THEN
      DELETE FROM rpt.sales_day WHERE branch_id = r.branch_id AND day = r.day;
      INSERT INTO rpt.sales_day (branch_id, day, category, lines, qty, net, tax, gross, discount, cost, profit)
      SELECT r.branch_id, r.day, x.* FROM rpt.sales_day_of(r.branch_id, r.day) x;
      DELETE FROM rpt.sales_docs_day WHERE branch_id = r.branch_id AND day = r.day;
      INSERT INTO rpt.sales_docs_day (branch_id, day, doc_type, docs, customers, net, tax, gross, discount, rounding)
      SELECT r.branch_id, r.day, x.* FROM rpt.sales_docs_day_of(r.branch_id, r.day) x;
    ELSE
      DELETE FROM rpt.ledger_day WHERE branch_id IS NOT DISTINCT FROM r.branch_id AND day = r.day;
      INSERT INTO rpt.ledger_day (branch_id, day, account_id, year_end, lines, debit, credit)
      SELECT r.branch_id, r.day, x.* FROM rpt.ledger_day_of(r.branch_id, r.day) x;
    END IF;
    v_done := v_done + 1;
  END LOOP;
  DELETE FROM rpt.queue WHERE id = ANY (v_ids);
  RETURN v_done;
END $$;

-- Every branch-day again (after an upgrade, or on request). Queued, so the refresher does the work.
CREATE FUNCTION rpt.rebuild() RETURNS integer
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
DECLARE n integer;
BEGIN
  INSERT INTO rpt.queue (kind, branch_id, day)
  SELECT 'sales', branch_id, sale_date FROM sales.sale GROUP BY 2, 3
  UNION ALL
  SELECT 'ledger', jl.branch_id, j.journal_date FROM acct.journal_line jl JOIN acct.journal j ON j.id = jl.journal_id GROUP BY 2, 3
  UNION ALL
  SELECT 'sales', branch_id, day FROM rpt.sales_day GROUP BY 2, 3
  UNION ALL
  SELECT 'ledger', branch_id, day FROM rpt.ledger_day GROUP BY 2, 3;
  GET DIAGNOSTICS n = ROW_COUNT;
  RETURN n;
END $$;

-- Where a read model differs from its source (nothing, after a refresh). Used by the tests and the owner's alerts.
CREATE FUNCTION rpt.check() RETURNS TABLE (model text, branch_id uuid, day date, item text, expected numeric, actual numeric)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
  WITH sd AS (SELECT DISTINCT branch_id, sale_date AS day FROM sales.sale UNION SELECT branch_id, day FROM rpt.sales_day UNION SELECT branch_id, day FROM rpt.sales_docs_day),
       ld AS (SELECT DISTINCT jl.branch_id, j.journal_date AS day FROM acct.journal_line jl JOIN acct.journal j ON j.id = jl.journal_id
              UNION SELECT branch_id, day FROM rpt.ledger_day),
       s_src AS (SELECT sd.branch_id, sd.day, x.category, x.gross, x.cost, x.qty FROM sd, rpt.sales_day_of(sd.branch_id, sd.day) x),
       d_src AS (SELECT sd.branch_id, sd.day, x.doc_type, x.docs, x.gross FROM sd, rpt.sales_docs_day_of(sd.branch_id, sd.day) x),
       l_src AS (SELECT ld.branch_id, ld.day, x.account_id, x.year_end, x.debit, x.credit FROM ld, rpt.ledger_day_of(ld.branch_id, ld.day) x)
  SELECT 'sales_day', coalesce(a.branch_id, b.branch_id), coalesce(a.day, b.day), coalesce(a.category, b.category),
         coalesce(a.gross, 0) + coalesce(a.cost, 0) + coalesce(a.qty, 0), coalesce(b.gross, 0) + coalesce(b.cost, 0) + coalesce(b.qty, 0)
    FROM s_src a FULL JOIN rpt.sales_day b ON b.branch_id = a.branch_id AND b.day = a.day AND b.category = a.category
   WHERE a.gross IS DISTINCT FROM b.gross OR a.cost IS DISTINCT FROM b.cost OR a.qty IS DISTINCT FROM b.qty
  UNION ALL
  SELECT 'sales_docs_day', coalesce(a.branch_id, b.branch_id), coalesce(a.day, b.day), coalesce(a.doc_type, b.doc_type),
         coalesce(a.gross, 0) + coalesce(a.docs, 0), coalesce(b.gross, 0) + coalesce(b.docs, 0)
    FROM d_src a FULL JOIN rpt.sales_docs_day b ON b.branch_id = a.branch_id AND b.day = a.day AND b.doc_type = a.doc_type
   WHERE a.gross IS DISTINCT FROM b.gross OR a.docs IS DISTINCT FROM b.docs
  UNION ALL
  SELECT 'ledger_day', coalesce(a.branch_id, b.branch_id), coalesce(a.day, b.day), coalesce(a.account_id, b.account_id)::text,
         coalesce(a.debit, 0) - coalesce(a.credit, 0), coalesce(b.debit, 0) - coalesce(b.credit, 0)
    FROM l_src a FULL JOIN rpt.ledger_day b
      ON b.branch_id IS NOT DISTINCT FROM a.branch_id AND b.day = a.day AND b.account_id = a.account_id AND b.year_end = a.year_end
   WHERE a.debit IS DISTINCT FROM b.debit OR a.credit IS DISTINCT FROM b.credit
$$;

-- ================================================================ queueing changes
-- Statement triggers that fire for this server's own writes and for rows applied from a branch server (ENABLE ALWAYS: sync
-- applies in replica mode, where ordinary triggers are off). Sales and journals are never changed after they are written.
CREATE FUNCTION rpt.queue_sales() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
BEGIN
  INSERT INTO rpt.queue (kind, branch_id, day) SELECT DISTINCT 'sales', n.branch_id, n.sale_date FROM new_rows n;
  RETURN NULL;
END $$;
CREATE TRIGGER zz_rpt_queue AFTER INSERT ON sales.sale REFERENCING NEW TABLE AS new_rows FOR EACH STATEMENT EXECUTE FUNCTION rpt.queue_sales();
ALTER TABLE sales.sale ENABLE ALWAYS TRIGGER zz_rpt_queue;

-- A phone's line is written after the phone; its condition is read when the day is refreshed.
CREATE FUNCTION rpt.queue_sale_lines() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
BEGIN
  INSERT INTO rpt.queue (kind, branch_id, day)
  SELECT DISTINCT 'sales', s.branch_id, s.sale_date FROM new_rows n JOIN sales.sale s ON s.id = n.sale_id;
  RETURN NULL;
END $$;
CREATE TRIGGER zz_rpt_queue AFTER INSERT ON sales.sale_line REFERENCING NEW TABLE AS new_rows FOR EACH STATEMENT EXECUTE FUNCTION rpt.queue_sale_lines();
ALTER TABLE sales.sale_line ENABLE ALWAYS TRIGGER zz_rpt_queue;

CREATE FUNCTION rpt.queue_journal_lines() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
BEGIN
  INSERT INTO rpt.queue (kind, branch_id, day)
  SELECT DISTINCT 'ledger', n.branch_id, j.journal_date FROM new_rows n JOIN acct.journal j ON j.id = n.journal_id;
  RETURN NULL;
END $$;
CREATE TRIGGER zz_rpt_queue AFTER INSERT ON acct.journal_line REFERENCING NEW TABLE AS new_rows FOR EACH STATEMENT EXECUTE FUNCTION rpt.queue_journal_lines();
ALTER TABLE acct.journal_line ENABLE ALWAYS TRIGGER zz_rpt_queue;

-- ================================================================ data as of (blueprint 0.3, 3.3, 17.7)
-- Head office knows a branch server's events are all stored up to this moment (the branch's clock): when a batch, a file or a
-- heartbeat says nothing older is waiting there. It only moves forward.
ALTER TABLE sync.peer_cursor ADD COLUMN complete_until timestamptz;

-- The branches whose figures this server holds, and how current they are. A branch kept here is live. A branch with its own
-- server is as current as the moment head office has every one of its events and has applied them; an event set aside as
-- failed holds the time back until it is retried or dismissed. A branch server holds only its own branch's figures.
CREATE FUNCTION rpt.branch_as_of()
RETURNS TABLE (branch_id uuid, code text, name_en text, name_ar text, is_head_office boolean, kept_here boolean, server_id uuid, server_name text,
               as_of timestamptz, last_contact_at timestamptz, pending_at_branch bigint, waiting_here bigint, failed_here bigint)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
  WITH self AS (SELECT role FROM core.server WHERE is_self),
       loc AS (SELECT sync.local_branches() AS ids),
       srv AS (SELECT DISTINCT ON (s.branch_id) s.branch_id, s.id, s.name FROM core.server s
                WHERE s.role = 'branch' AND NOT s.is_self AND s.status = 'active' AND s.branch_id IS NOT NULL
                ORDER BY s.branch_id, s.created_at DESC),
       inb AS (SELECT i.origin_server_id, min(i.occurred_at) FILTER (WHERE i.status IN ('received','failed')) AS oldest,
                      count(*) FILTER (WHERE i.status = 'received') AS waiting, count(*) FILTER (WHERE i.status = 'failed') AS failed
                 FROM sync.inbox i GROUP BY 1)
  SELECT b.id, b.code, b.name_en, b.name_ar, b.is_head_office, b.id = ANY (loc.ids), srv.id, srv.name,
         CASE WHEN b.id = ANY (loc.ids) THEN now()
              -- A branch server older than 0.13.0 does not say how complete head office is: the newest change applied from it stands in.
              ELSE least(coalesce(c.complete_until, (SELECT max(x.occurred_at) FROM sync.inbox x WHERE x.origin_server_id = srv.id AND x.status = 'applied')),
                         inb.oldest - interval '1 microsecond') END,
         c.last_contact_at, c.peer_pending, coalesce(inb.waiting, 0), coalesce(inb.failed, 0)
    FROM core.branch b CROSS JOIN loc CROSS JOIN self
    LEFT JOIN srv ON srv.branch_id = b.id
    LEFT JOIN sync.peer_cursor c ON c.peer_server_id = srv.id AND c.direction = 'in'
    LEFT JOIN inb ON inb.origin_server_id = srv.id
   WHERE b.status = 'active' AND (b.id = ANY (loc.ids) OR (self.role <> 'branch' AND srv.id IS NOT NULL))
   ORDER BY b.code
$$;

-- ================================================================ access
ALTER TABLE rpt.queue ENABLE ROW LEVEL SECURITY;
ALTER TABLE rpt.sales_day ENABLE ROW LEVEL SECURITY;
ALTER TABLE rpt.sales_docs_day ENABLE ROW LEVEL SECURITY;
ALTER TABLE rpt.ledger_day ENABLE ROW LEVEL SECURITY;
CREATE POLICY branch_read ON rpt.sales_day FOR SELECT USING (core.branch_visible(branch_id));
CREATE POLICY branch_read ON rpt.sales_docs_day FOR SELECT USING (core.branch_visible(branch_id));
CREATE POLICY branch_read ON rpt.ledger_day FOR SELECT USING (core.branch_visible(branch_id));
GRANT SELECT ON rpt.sales_day, rpt.sales_docs_day, rpt.ledger_day TO kite_app, kite_ro;
GRANT SELECT ON rpt.queue TO kite_ro;
REVOKE ALL ON FUNCTION rpt.refresh(integer), rpt.rebuild(), rpt.check(), rpt.branch_as_of() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION rpt.refresh(integer), rpt.rebuild(), rpt.check(), rpt.branch_as_of() TO kite_app;
GRANT EXECUTE ON FUNCTION rpt.check(), rpt.branch_as_of() TO kite_ro;
GRANT EXECUTE ON FUNCTION rpt.sales_day_of(uuid, date), rpt.sales_docs_day_of(uuid, date), rpt.ledger_day_of(uuid, date) TO kite_app, kite_ro;
-- The application writes the cursor column through the sync code it already uses.
GRANT UPDATE (complete_until) ON sync.peer_cursor TO kite_app;

-- ================================================================ permissions
INSERT INTO iam.permission (code, module_code, description_en, description_ar) VALUES
  ('RPT.VIEW',         'rpt',  'See business reports for the branches the user works at',          'عرض تقارير العمل للفروع التي يعمل بها المستخدم'),
  ('RPT.EXPORT',       'rpt',  'Export reports to PDF, Excel and CSV (recorded in the audit log)', 'تصدير التقارير إلى PDF وExcel وCSV (يُسجل في سجل التدقيق)'),
  ('OWNER.DASHBOARD',  'rpt',  'See the owner control panel across all branches',                  'عرض لوحة تحكم المالك لجميع الفروع')
ON CONFLICT DO NOTHING;

INSERT INTO iam.role_permission (role_id, permission_code)
SELECT r.id, p.code FROM iam.role r CROSS JOIN (VALUES ('RPT.VIEW'),('RPT.EXPORT'),('OWNER.DASHBOARD')) AS p(code) WHERE r.code = 'owner'
ON CONFLICT DO NOTHING;
INSERT INTO iam.role_permission (role_id, permission_code)
SELECT r.id, p.code FROM iam.role r CROSS JOIN (VALUES ('RPT.VIEW'),('RPT.EXPORT')) AS p(code) WHERE r.code IN ('branch_manager','accountant')
ON CONFLICT DO NOTHING;
INSERT INTO iam.role_permission (role_id, permission_code)
SELECT r.id, 'RPT.VIEW' FROM iam.role r WHERE r.code = 'inventory_controller'
ON CONFLICT DO NOTHING;

-- ================================================================ start from what is already there
SELECT rpt.rebuild();
SELECT rpt.refresh(1000000);
