-- V0021: Phase 12 — synchronisation between servers (blueprint 7, 8) and interbranch transfers (16.4).
--
-- Every transaction that changes a replicated table produces ONE sync event, "sync.changes", in sync.outbox: the rows it
-- wrote, in order. A row trigger (sync.capture, enabled ALWAYS) collects the rows; a deferred constraint trigger
-- (sync.seal) writes the event just before the commit, so a transaction that rolls back leaves nothing and one that
-- commits always has its event (ADR 4, 61). sync.table_rule says, per table, which way it flows and how it is applied.
--
-- The receiving server applies the rows through sync.apply_changes, a SECURITY DEFINER function owned by kite_migrator
-- that runs with session_replication_role = replica: the receiver keeps an exact copy of the sender's rows, no trigger of
-- its own fires and no foreign key is checked (the sender already checked them), except the ALWAYS capture trigger, so
-- head office can pass rows on to the branches that need them. The bootstrap grants kite_migrator SET on that parameter.
--
-- KT codes: KT090 sync rule broken, KT091 transfer rule broken.

-- ================================================================ rules
CREATE TABLE sync.table_rule (
  table_name      text PRIMARY KEY,
  flow            text NOT NULL CHECK (flow IN ('up','down','both')),
  -- Which branches head office sends a row to: every branch server; the row's branch; a setting's scope; the
  -- customer's branch; the branches a device has been transferred between; the two branches of a transfer; nobody.
  target          text NOT NULL CHECK (target IN ('all','branch','setting','origin_branch','device','transfer','via_transfer','user','none')),
  apply_mode      text NOT NULL CHECK (apply_mode IN ('insert','replace','versioned','lww')),
  allow_delete    boolean NOT NULL DEFAULT false,
  local_columns   text[] NOT NULL DEFAULT '{}',   -- never sent; kept as they are on the receiver
  secret_columns  text[] NOT NULL DEFAULT '{}',   -- encrypted per server: decrypted by the sender, encrypted again by the receiver
  key_columns     text[] NOT NULL DEFAULT '{}',
  ord             integer NOT NULL DEFAULT 100    -- order in a snapshot
);

-- ================================================================ outbox: who an event is for
ALTER TABLE sync.outbox ADD COLUMN target_branches uuid[];            -- head office: the branches the event's rows are for
ALTER TABLE sync.outbox ADD COLUMN relay_origin_server_id uuid;       -- head office: the server the rows came from (not sent back)

CREATE OR REPLACE FUNCTION sync.outbox_before_update() RETURNS trigger
LANGUAGE plpgsql AS $$
BEGIN
  IF (NEW.event_id, NEW.origin_seq, NEW.event_type, NEW.schema_version, NEW.aggregate_type,
      NEW.aggregate_id, NEW.aggregate_version, NEW.business_id, NEW.origin_branch_id,
      NEW.origin_server_id, NEW.origin_device_id, NEW.actor_user_id, NEW.occurred_at,
      NEW.recorded_at, NEW.causation_id, NEW.correlation_id, NEW.payload, NEW.payload_sha256,
      NEW.target_branches, NEW.relay_origin_server_id)
     IS DISTINCT FROM
     (OLD.event_id, OLD.origin_seq, OLD.event_type, OLD.schema_version, OLD.aggregate_type,
      OLD.aggregate_id, OLD.aggregate_version, OLD.business_id, OLD.origin_branch_id,
      OLD.origin_server_id, OLD.origin_device_id, OLD.actor_user_id, OLD.occurred_at,
      OLD.recorded_at, OLD.causation_id, OLD.correlation_id, OLD.payload, OLD.payload_sha256,
      OLD.target_branches, OLD.relay_origin_server_id) THEN
    RAISE EXCEPTION 'KITE: outbox event % is immutable; only delivery status may change', OLD.event_id
      USING ERRCODE = 'KT004';
  END IF;
  IF OLD.status <> 'pending' AND NEW.status = 'pending' THEN
    RAISE EXCEPTION 'KITE: acknowledged outbox event % cannot return to pending', OLD.event_id
      USING ERRCODE = 'KT004';
  END IF;
  RETURN NEW;
END
$$;

-- The shape of the rows in a sync.changes event. Raised by a later migration only when a replicated table changes in a
-- way an older server cannot apply (blueprint 7.6); a receiver that meets a newer shape stops at that event.
CREATE FUNCTION sync.event_schema() RETURNS integer LANGUAGE sql IMMUTABLE AS 'SELECT 1';

-- ================================================================ hybrid logical clock (8.1)
-- Orders edits of the same field on two servers: never behind the wall clock, never behind anything already seen.
CREATE TABLE sync.hlc_state (
  id   boolean PRIMARY KEY DEFAULT true CHECK (id),
  last timestamptz NOT NULL DEFAULT '2000-01-01'
);
INSERT INTO sync.hlc_state DEFAULT VALUES;

CREATE FUNCTION sync.hlc_now() RETURNS timestamptz
LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
  UPDATE sync.hlc_state SET last = greatest(clock_timestamp(), last + interval '1 microsecond') RETURNING last
$$;
CREATE FUNCTION sync.hlc_observe(p timestamptz) RETURNS void
LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
  UPDATE sync.hlc_state SET last = p WHERE last < p
$$;

-- The last write of each field of a last-writer-wins table (users, customers): its clock and the server that made it.
CREATE TABLE sync.field_stamp (
  table_name  text NOT NULL,
  row_key     text NOT NULL,
  column_name text NOT NULL,
  stamp       timestamptz NOT NULL,
  server_id   uuid NOT NULL,
  PRIMARY KEY (table_name, row_key, column_name)
);

-- ================================================================ capture
-- Rows of the transaction in progress. Unlogged: the rows only live until the commit of their own transaction (the seal
-- moves them into the outbox, which is logged), so a crash loses nothing that was committed.
CREATE UNLOGGED TABLE sync.pending_change (
  seq    bigserial PRIMARY KEY,
  xid    bigint NOT NULL DEFAULT (pg_current_xact_id()::text::bigint),
  change jsonb NOT NULL
);
CREATE INDEX pending_change_xid ON sync.pending_change (xid, seq);

-- Branches served by their own server: the only ones head office sends rows to.
CREATE FUNCTION sync.remote_branches() RETURNS uuid[]
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
  SELECT coalesce(array_agg(DISTINCT branch_id), '{}') FROM core.server
   WHERE role = 'branch' AND status = 'active' AND branch_id IS NOT NULL AND NOT is_self
$$;

CREATE FUNCTION sync.device_targets(p_unit uuid) RETURNS uuid[]
LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
BEGIN
  RETURN (SELECT coalesce(array_agg(DISTINCT b), '{}') FROM (
    SELECT t.branch_id AS b FROM inv.transfer_line l JOIN inv.transfer t ON t.id = l.transfer_id WHERE l.device_unit_id = p_unit
    UNION SELECT t.to_branch_id FROM inv.transfer_line l JOIN inv.transfer t ON t.id = l.transfer_id WHERE l.device_unit_id = p_unit) x);
END $$;

-- The branches a user's sign-in details go to (18.x: a branch server holds password hashes only for the users permitted
-- there): every branch for a user with a business-wide role, else the branches of their roles (none: the user stays at head office).
CREATE FUNCTION sync.user_targets(p_user uuid) RETURNS uuid[]
LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
BEGIN
  IF EXISTS (SELECT 1 FROM iam.user_branch_role WHERE user_id = p_user AND branch_id IS NULL) THEN RETURN NULL; END IF;
  RETURN (SELECT coalesce(array_agg(DISTINCT branch_id), '{}') FROM iam.user_branch_role WHERE user_id = p_user);
END $$;

-- The branches a row is for (NULL: every branch server).
CREATE FUNCTION sync.targets_of(p_target text, r jsonb) RETURNS uuid[]
LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
DECLARE v_t uuid;
BEGIN
  CASE p_target
    WHEN 'all' THEN RETURN NULL;
    WHEN 'none' THEN RETURN '{}';
    WHEN 'branch' THEN RETURN CASE WHEN r->>'branch_id' IS NULL THEN NULL ELSE ARRAY[(r->>'branch_id')::uuid] END;
    WHEN 'setting' THEN RETURN CASE WHEN r->>'scope' = 'branch' AND r->>'scope_id' IS NOT NULL THEN ARRAY[(r->>'scope_id')::uuid] ELSE NULL END;
    WHEN 'origin_branch' THEN RETURN CASE WHEN r->>'origin_branch_id' IS NULL THEN '{}' ELSE ARRAY[(r->>'origin_branch_id')::uuid] END;
    WHEN 'device' THEN
      RETURN sync.device_targets(coalesce(r->>'device_unit_id', r->>'id')::uuid);
    WHEN 'user' THEN RETURN sync.user_targets((r->>'id')::uuid);
    WHEN 'transfer' THEN RETURN ARRAY[(r->>'branch_id')::uuid, (r->>'to_branch_id')::uuid];
    WHEN 'via_transfer' THEN
      v_t := (r->>'transfer_id')::uuid;
      RETURN (SELECT ARRAY[t.branch_id, t.to_branch_id] FROM inv.transfer t WHERE t.id = v_t);
    ELSE RETURN '{}';
  END CASE;
END $$;

CREATE FUNCTION sync.row_key(p_keys text[], r jsonb) RETURNS text
LANGUAGE sql IMMUTABLE AS $$ SELECT string_agg(r->>k, '|' ORDER BY ord) FROM unnest(p_keys) WITH ORDINALITY AS x(k, ord) $$;

CREATE FUNCTION sync.capture() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
DECLARE
  v_server  text := coalesce(current_setting('kite.capture_server', true), '');
  v_role    text;
  v_origin  text;
  v_rule    sync.table_rule%ROWTYPE;
  v_new     jsonb;
  v_old     jsonb;
  v_row     jsonb;
  v_targets uuid[];
  v_remote  uuid[];
  v_changed text[];
  v_stamp   timestamptz;
  v_change  jsonb;
BEGIN
  -- Nothing is captured outside a configured server's own transactions (migrations, setup), nor for the copies of
  -- head office's credit data that the heartbeat writes on a branch server (ADR 73).
  IF v_server = '' OR coalesce(current_setting('kite.credit_replica', true), '') = 'on' THEN RETURN NULL; END IF;
  SELECT * INTO v_rule FROM sync.table_rule WHERE table_name = TG_TABLE_SCHEMA || '.' || TG_TABLE_NAME;
  IF NOT FOUND THEN RETURN NULL; END IF;
  v_role := coalesce(current_setting('kite.capture_role', true), '');
  v_origin := coalesce(current_setting('kite.sync_apply_origin', true), '');
  IF v_role = 'branch' THEN
    -- A branch server sends its own changes to head office and never passes on what it received.
    IF v_origin <> '' OR v_rule.flow = 'down' THEN RETURN NULL; END IF;
  ELSIF v_rule.flow = 'up' AND v_rule.target = 'none' THEN
    RETURN NULL;   -- head office keeps its own operations and the branches' copies
  END IF;

  IF TG_OP = 'DELETE' THEN
    IF NOT v_rule.allow_delete THEN RETURN NULL; END IF;
    v_new := to_jsonb(OLD);
    v_row := (SELECT jsonb_object_agg(k, v_new -> k) FROM unnest(v_rule.key_columns) k);
  ELSE
    v_new := to_jsonb(NEW);
    v_row := v_new - v_rule.local_columns;
    IF TG_OP = 'UPDATE' THEN
      v_old := to_jsonb(OLD);
      SELECT array_agg(n.key ORDER BY n.key) INTO v_changed FROM jsonb_each(v_row) n WHERE (v_old -> n.key) IS DISTINCT FROM n.value;
      -- Only local columns changed (a sign-in counter), with at most the row's own bookkeeping: nothing to send.
      IF v_changed IS NULL OR v_changed <@ ARRAY['updated_at','updated_by','version'] THEN RETURN NULL; END IF;
    END IF;
  END IF;

  IF v_role <> 'branch' THEN
    v_targets := sync.targets_of(v_rule.target, v_new);
    v_remote := sync.remote_branches();
    v_targets := CASE WHEN v_targets IS NULL THEN v_remote
                      ELSE ARRAY(SELECT unnest(v_targets) INTERSECT SELECT unnest(v_remote)) END;
    IF v_origin <> '' THEN
      v_targets := array_remove(v_targets, nullif(current_setting('kite.sync_apply_branch', true), '')::uuid);
    END IF;
    IF coalesce(cardinality(v_targets), 0) = 0 THEN RETURN NULL; END IF;
  END IF;

  IF v_rule.apply_mode = 'lww' AND TG_OP <> 'DELETE' THEN
    IF v_origin <> '' THEN
      v_stamp := nullif(current_setting('kite.sync_apply_stamp', true), '')::timestamptz;   -- passed on with its own clock
    ELSE
      v_stamp := sync.hlc_now();
      INSERT INTO sync.field_stamp (table_name, row_key, column_name, stamp, server_id)
      SELECT v_rule.table_name, sync.row_key(v_rule.key_columns, v_new), c, v_stamp, v_server::uuid
        FROM unnest(coalesce(v_changed, ARRAY(SELECT jsonb_object_keys(v_row)))) c
      ON CONFLICT (table_name, row_key, column_name) DO UPDATE SET stamp = EXCLUDED.stamp, server_id = EXCLUDED.server_id;
    END IF;
  END IF;

  v_change := jsonb_build_object('t', v_rule.table_name, 'o', CASE TG_OP WHEN 'INSERT' THEN 'i' WHEN 'UPDATE' THEN 'u' ELSE 'd' END, 'r', v_row);
  IF v_targets IS NOT NULL THEN v_change := v_change || jsonb_build_object('g', to_jsonb(v_targets)); END IF;
  IF v_changed IS NOT NULL THEN v_change := v_change || jsonb_build_object('c', to_jsonb(v_changed)); END IF;
  IF v_stamp IS NOT NULL THEN v_change := v_change || jsonb_build_object('s', v_stamp); END IF;
  IF v_origin <> '' THEN v_change := v_change || jsonb_build_object('x', v_origin); END IF;
  INSERT INTO sync.pending_change (change) VALUES (v_change);
  -- A role at a branch (or business-wide) takes the user's row there, if that branch does not have it yet: added only
  -- where missing, never over a later change.
  IF v_rule.table_name = 'iam.user_branch_role' AND TG_OP <> 'DELETE' AND v_role <> 'branch' THEN
    v_targets := CASE WHEN NEW.branch_id IS NULL THEN v_remote ELSE ARRAY(SELECT NEW.branch_id INTERSECT SELECT unnest(v_remote)) END;
    IF v_origin <> '' THEN
      v_targets := array_remove(v_targets, nullif(current_setting('kite.sync_apply_branch', true), '')::uuid);
    END IF;
    IF coalesce(cardinality(v_targets), 0) > 0 THEN
      INSERT INTO sync.pending_change (change)
      SELECT jsonb_build_object('t', 'iam.user', 'o', 'i', 'f', true, 'g', to_jsonb(v_targets),
                                'r', to_jsonb(u) - (SELECT local_columns FROM sync.table_rule WHERE table_name = 'iam.user'))
             || CASE WHEN v_origin <> '' THEN jsonb_build_object('x', v_origin) ELSE '{}' END
        FROM iam."user" u WHERE u.id = NEW.user_id;
    END IF;
  END IF;
  RETURN NULL;
END $$;

-- Just before the commit: the transaction's rows become one event (one per server they came from, on head office).
CREATE FUNCTION sync.seal() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
DECLARE
  v_xid bigint := pg_current_xact_id()::text::bigint;
  g     record;
BEGIN
  IF NOT EXISTS (SELECT 1 FROM sync.pending_change WHERE xid = v_xid) THEN RETURN NULL; END IF;
  FOR g IN
    WITH p AS (SELECT seq, change->>'x' AS x, change FROM sync.pending_change WHERE xid = v_xid)
    SELECT p.x, min(p.seq) AS first, jsonb_agg(p.change - 'x' ORDER BY p.seq) AS rows,
           CASE WHEN bool_or(p.change ? 'g') THEN
             (SELECT array_agg(DISTINCT e::uuid) FROM p q, jsonb_array_elements_text(q.change->'g') e WHERE q.x IS NOT DISTINCT FROM p.x) END AS targets
      FROM p GROUP BY p.x ORDER BY min(p.seq)
  LOOP
    INSERT INTO sync.outbox (event_id, event_type, schema_version, aggregate_type, aggregate_id, aggregate_version, business_id,
                             origin_branch_id, origin_server_id, origin_device_id, actor_user_id, occurred_at, payload,
                             target_branches, relay_origin_server_id)
    VALUES (gen_random_uuid(), 'sync.changes', sync.event_schema(), 'transaction', gen_random_uuid(), 1,
            current_setting('kite.capture_business')::uuid,
            nullif(current_setting('kite.capture_branch', true), '')::uuid,
            current_setting('kite.capture_server')::uuid,
            nullif(current_setting('kite.actor_terminal', true), '')::uuid,
            nullif(current_setting('kite.actor_user', true), '')::uuid,
            now(), jsonb_build_object('rows', g.rows), g.targets, g.x::uuid);
  END LOOP;
  DELETE FROM sync.pending_change WHERE xid = v_xid;
  RETURN NULL;
END $$;
CREATE CONSTRAINT TRIGGER pending_change_seal AFTER INSERT ON sync.pending_change
  DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION sync.seal();
ALTER TABLE sync.pending_change ENABLE ALWAYS TRIGGER pending_change_seal;   -- also for rows passed on while applying

-- ================================================================ apply
-- Applies a sync.changes event's rows from another server, exactly as they are. Unknown tables (a newer sender) and
-- columns this server does not have are skipped; columns missing from the row take their defaults on insert.
-- p_snapshot: a head-office snapshot (every row replaces ours). p_fill_only: an event retried after it failed fills in
-- the rows that are missing and never overwrites a later change.
CREATE FUNCTION sync.apply_changes(p_rows jsonb, p_origin uuid, p_origin_branch uuid, p_snapshot boolean DEFAULT false, p_fill_only boolean DEFAULT false)
RETURNS integer
LANGUAGE plpgsql SECURITY DEFINER SET session_replication_role = replica SET search_path = pg_catalog, pg_temp AS $$
DECLARE
  c        jsonb;
  r        sync.table_rule%ROWTYPE;
  v_tab    regclass;
  v_row    jsonb;
  v_cols   text[];
  v_upd    text[];
  v_keys   text;
  v_sql    text;
  v_key    text;
  v_stamp  timestamptz;
  v_has_v  boolean;
  n        integer := 0;
BEGIN
  PERFORM set_config('kite.sync_apply_origin', p_origin::text, true);
  PERFORM set_config('kite.sync_apply_branch', coalesce(p_origin_branch::text, ''), true);
  FOR c IN SELECT value FROM jsonb_array_elements(p_rows) LOOP
    SELECT * INTO r FROM sync.table_rule WHERE table_name = c->>'t';
    IF NOT FOUND THEN CONTINUE; END IF;
    v_tab := r.table_name::regclass;
    v_row := c->'r';
    v_keys := (SELECT string_agg(quote_ident(k), ', ') FROM unnest(r.key_columns) k);
    IF c->>'o' = 'd' THEN
      IF r.allow_delete AND NOT p_fill_only THEN
        EXECUTE format('DELETE FROM %s t WHERE (%s) = (SELECT %s FROM jsonb_populate_record(NULL::%s, $1) x)', v_tab,
                       (SELECT string_agg('t.' || quote_ident(k), ', ') FROM unnest(r.key_columns) k),
                       (SELECT string_agg('x.' || quote_ident(k), ', ') FROM unnest(r.key_columns) k), v_tab) USING v_row;
        n := n + 1;
      END IF;
      CONTINUE;
    END IF;
    v_cols := ARRAY(SELECT a.attname::text FROM pg_attribute a
                     WHERE a.attrelid = v_tab AND a.attnum > 0 AND NOT a.attisdropped AND a.attgenerated = ''
                       AND v_row ? a.attname AND NOT (a.attname::text = ANY (r.local_columns)) ORDER BY a.attnum);
    v_has_v := 'version' = ANY (v_cols);
    v_stamp := nullif(c->>'s', '')::timestamptz;
    IF p_fill_only OR coalesce((c->>'f')::boolean, false) THEN
      v_sql := format('INSERT INTO %s AS t (%s) SELECT %s FROM jsonb_populate_record(NULL::%s, $1) ON CONFLICT (%s) DO NOTHING', v_tab,
                      (SELECT string_agg(quote_ident(x), ', ') FROM unnest(v_cols) x),
                      (SELECT string_agg(quote_ident(x), ', ') FROM unnest(v_cols) x), v_tab, v_keys);
    ELSIF r.apply_mode = 'lww' AND NOT p_snapshot THEN
      v_key := sync.row_key(r.key_columns, v_row);
      PERFORM set_config('kite.sync_apply_stamp', coalesce(v_stamp::text, ''), true);
      IF v_stamp IS NOT NULL THEN PERFORM sync.hlc_observe(v_stamp); END IF;
      -- Only the fields that changed there, and only where that change is later than the last one here (8.1).
      v_upd := ARRAY(SELECT col FROM jsonb_array_elements_text(coalesce(c->'c', to_jsonb(v_cols))) col
                      WHERE col = ANY (v_cols) AND NOT (col = ANY (r.key_columns)) AND col <> 'version'
                        AND NOT EXISTS (SELECT 1 FROM sync.field_stamp f
                                         WHERE f.table_name = r.table_name AND f.row_key = v_key AND f.column_name = col
                                           AND (f.stamp > v_stamp OR (f.stamp = v_stamp AND f.server_id::text >= p_origin::text))));
      IF v_stamp IS NOT NULL THEN
        INSERT INTO sync.field_stamp (table_name, row_key, column_name, stamp, server_id)
        SELECT r.table_name, v_key, col, v_stamp, p_origin FROM unnest(CASE WHEN c->>'o' = 'i' THEN v_cols ELSE v_upd END) col
        ON CONFLICT (table_name, row_key, column_name) DO UPDATE SET stamp = EXCLUDED.stamp, server_id = EXCLUDED.server_id
         WHERE (sync.field_stamp.stamp, sync.field_stamp.server_id::text) < (EXCLUDED.stamp, EXCLUDED.server_id::text);
      END IF;
      v_sql := format('INSERT INTO %s AS t (%s) SELECT %s FROM jsonb_populate_record(NULL::%s, $1) ON CONFLICT (%s) ', v_tab,
                      (SELECT string_agg(quote_ident(x), ', ') FROM unnest(v_cols) x),
                      (SELECT string_agg(quote_ident(x), ', ') FROM unnest(v_cols) x), v_tab, v_keys);
      IF cardinality(v_upd) = 0 THEN
        v_sql := v_sql || 'DO NOTHING';
      ELSE
        v_sql := v_sql || format('DO UPDATE SET (%s) = ROW(%s)',
                                 (SELECT string_agg(quote_ident(x), ', ') FROM unnest(v_upd || CASE WHEN v_has_v THEN ARRAY['version'] ELSE '{}' END) x),
                                 (SELECT string_agg(CASE WHEN x = 'version' THEN 'greatest(t.version, EXCLUDED.version)' ELSE 'EXCLUDED.' || quote_ident(x) END, ', ')
                                    FROM unnest(v_upd || CASE WHEN v_has_v THEN ARRAY['version'] ELSE '{}' END) x));
      END IF;
    ELSE
      v_upd := ARRAY(SELECT x FROM unnest(v_cols) x WHERE NOT (x = ANY (r.key_columns)));
      v_sql := format('INSERT INTO %s AS t (%s) SELECT %s FROM jsonb_populate_record(NULL::%s, $1) ON CONFLICT (%s) ', v_tab,
                      (SELECT string_agg(quote_ident(x), ', ') FROM unnest(v_cols) x),
                      (SELECT string_agg(quote_ident(x), ', ') FROM unnest(v_cols) x), v_tab, v_keys);
      IF (r.apply_mode = 'insert' AND NOT p_snapshot) OR cardinality(v_upd) = 0 THEN
        v_sql := v_sql || 'DO NOTHING';
      ELSE
        v_sql := v_sql || format('DO UPDATE SET (%s) = ROW(%s)', (SELECT string_agg(quote_ident(x), ', ') FROM unnest(v_upd) x),
                                 (SELECT string_agg('EXCLUDED.' || quote_ident(x), ', ') FROM unnest(v_upd) x));
        IF r.apply_mode = 'versioned' AND v_has_v AND NOT p_snapshot THEN
          v_sql := v_sql || ' WHERE t.version <= EXCLUDED.version';
        END IF;
      END IF;
    END IF;
    EXECUTE v_sql USING v_row;
    n := n + 1;
  END LOOP;
  PERFORM set_config('kite.sync_apply_origin', '', true);
  PERFORM set_config('kite.sync_apply_branch', '', true);
  PERFORM set_config('kite.sync_apply_stamp', '', true);
  RETURN n;
END $$;
REVOKE ALL ON FUNCTION sync.apply_changes(jsonb, uuid, uuid, boolean, boolean) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION sync.apply_changes(jsonb, uuid, uuid, boolean, boolean) TO kite_app;

-- A re-baseline (7.7): rows of a head-office table that head office no longer has are removed, for the tables
-- whose rows may be deleted (role permissions, barcodes...).
CREATE FUNCTION sync.remove_missing(p_table text, p_keys jsonb, p_scope_branch uuid)
RETURNS integer
LANGUAGE plpgsql SECURITY DEFINER SET session_replication_role = replica SET search_path = pg_catalog, pg_temp AS $$
DECLARE r sync.table_rule%ROWTYPE; n integer;
BEGIN
  SELECT * INTO r FROM sync.table_rule WHERE table_name = p_table AND flow = 'down' AND allow_delete;
  IF NOT FOUND THEN RAISE EXCEPTION 'KITE: % is not a head-office table whose rows may be removed', p_table USING ERRCODE = 'KT090'; END IF;
  EXECUTE format('DELETE FROM %s t WHERE NOT EXISTS (SELECT 1 FROM jsonb_array_elements($1) k WHERE sync.row_key(%L, k) = sync.row_key(%L, to_jsonb(t)))%s',
                 r.table_name::regclass, r.key_columns, r.key_columns,
                 CASE WHEN r.target = 'branch' THEN ' AND (t.branch_id IS NULL OR t.branch_id = $2)' ELSE '' END)
    USING p_keys, p_scope_branch;
  GET DIAGNOSTICS n = ROW_COUNT;
  RETURN n;
END $$;
REVOKE ALL ON FUNCTION sync.remove_missing(text, jsonb, uuid) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION sync.remove_missing(text, jsonb, uuid) TO kite_app;

-- ================================================================ receiving: inbox, cursors, conflicts, history
CREATE TABLE sync.inbox (
  event_id           uuid PRIMARY KEY,
  origin_server_id   uuid NOT NULL,
  origin_seq         bigint NOT NULL CHECK (origin_seq > 0),
  origin_branch_id   uuid,
  event_type         text NOT NULL,
  schema_version     integer NOT NULL,
  aggregate_type     text NOT NULL,
  aggregate_id       uuid NOT NULL,
  aggregate_version  integer NOT NULL,
  business_id        uuid NOT NULL,
  origin_device_id   uuid,
  actor_user_id      uuid,
  occurred_at        timestamptz NOT NULL,
  recorded_at        timestamptz NOT NULL,
  payload            jsonb NOT NULL,
  payload_sha256     bytea NOT NULL CHECK (length(payload_sha256) = 32),
  target_branches    uuid[],
  relay_origin_server_id uuid,
  via                text NOT NULL DEFAULT 'online' CHECK (via IN ('online','file','replay')),
  batch_id           uuid,
  received_at        timestamptz NOT NULL DEFAULT now(),
  status             text NOT NULL DEFAULT 'received' CHECK (status IN ('received','applied','failed','waiting','skipped')),
  attempts           integer NOT NULL DEFAULT 0,
  applied_at         timestamptz,
  error              text,
  UNIQUE (origin_server_id, origin_seq),
  CHECK ((status = 'applied') = (applied_at IS NOT NULL))
);
CREATE INDEX inbox_to_apply ON sync.inbox (origin_server_id, origin_seq) WHERE status IN ('received','waiting');
CREATE INDEX inbox_failed ON sync.inbox (received_at) WHERE status = 'failed';

-- The event itself never changes; only its apply status does, and an applied event stays applied.
CREATE FUNCTION sync.inbox_guard() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
  IF TG_OP = 'DELETE' THEN
    RAISE EXCEPTION 'KITE: received event % is kept', OLD.event_id USING ERRCODE = 'KT001';
  END IF;
  IF (NEW.event_id, NEW.origin_server_id, NEW.origin_seq, NEW.event_type, NEW.schema_version, NEW.payload, NEW.payload_sha256, NEW.business_id)
     IS DISTINCT FROM (OLD.event_id, OLD.origin_server_id, OLD.origin_seq, OLD.event_type, OLD.schema_version, OLD.payload, OLD.payload_sha256, OLD.business_id) THEN
    RAISE EXCEPTION 'KITE: received event % is immutable; only its apply status may change', OLD.event_id USING ERRCODE = 'KT004';
  END IF;
  IF OLD.status = 'applied' AND NEW.status <> 'applied' THEN
    RAISE EXCEPTION 'KITE: event % is already applied', OLD.event_id USING ERRCODE = 'KT090';
  END IF;
  RETURN NEW;
END $$;
CREATE TRIGGER inbox_protect BEFORE UPDATE OR DELETE ON sync.inbox FOR EACH ROW EXECUTE FUNCTION sync.inbox_guard();
CREATE TRIGGER inbox_no_truncate BEFORE TRUNCATE ON sync.inbox FOR EACH STATEMENT EXECUTE FUNCTION core.forbid_change();

CREATE TABLE sync.peer_cursor (
  peer_server_id       uuid NOT NULL,
  direction            text NOT NULL CHECK (direction IN ('in','out')),   -- in: events from the peer; out: our events to the peer
  last_acked_seq       bigint NOT NULL DEFAULT 0 CHECK (last_acked_seq >= 0),   -- in: highest contiguous stored; out: highest the peer confirmed
  last_applied_seq     bigint NOT NULL DEFAULT 0 CHECK (last_applied_seq >= 0),
  last_contact_at      timestamptz,
  peer_app_version     text,
  peer_schema_version  integer,
  peer_protocol        text,
  peer_pending         bigint,
  peer_oldest_pending  timestamptz,
  gate_seq             bigint,      -- a branch stopped applying at this head-office event: it needs a newer version
  gate_schema          integer,
  last_error           text,
  updated_at           timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (peer_server_id, direction)
);

CREATE TABLE sync.conflict (
  id               uuid PRIMARY KEY,
  business_id      uuid NOT NULL,
  branch_id        uuid,
  kind             text NOT NULL CHECK (kind IN ('failed_event','customer_duplicate','version_gate','security','sequence')),
  event_id         uuid,
  origin_server_id uuid,
  subject_type     text,
  subject_id       uuid,
  other_id         uuid,
  details          jsonb NOT NULL DEFAULT '{}',
  assignee_role    text,
  status           text NOT NULL DEFAULT 'open' CHECK (status IN ('open','resolved','dismissed')),
  opened_at        timestamptz NOT NULL DEFAULT now(),
  resolved_at      timestamptz,
  resolved_by      uuid,
  resolution       text,
  resolution_note  text,
  CHECK ((status = 'open') = (resolved_at IS NULL))
);
CREATE UNIQUE INDEX conflict_one_open_per_event ON sync.conflict (event_id) WHERE status = 'open' AND event_id IS NOT NULL;
CREATE UNIQUE INDEX conflict_one_open_duplicate ON sync.conflict (subject_id, other_id) WHERE status = 'open' AND kind = 'customer_duplicate';

CREATE FUNCTION sync.conflict_guard() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
  IF TG_OP = 'DELETE' THEN RAISE EXCEPTION 'KITE: conflicts are kept' USING ERRCODE = 'KT001'; END IF;
  IF OLD.status <> 'open' THEN RAISE EXCEPTION 'KITE: conflict % is closed', OLD.id USING ERRCODE = 'KT090'; END IF;
  IF (NEW.id, NEW.kind, NEW.event_id, NEW.subject_id, NEW.other_id, NEW.opened_at) IS DISTINCT FROM (OLD.id, OLD.kind, OLD.event_id, OLD.subject_id, OLD.other_id, OLD.opened_at) THEN
    RAISE EXCEPTION 'KITE: a conflict''s subject does not change' USING ERRCODE = 'KT090';
  END IF;
  RETURN NEW;
END $$;
CREATE TRIGGER conflict_protect BEFORE UPDATE OR DELETE ON sync.conflict FOR EACH ROW EXECUTE FUNCTION sync.conflict_guard();

CREATE TABLE sync.batch_log (
  id              uuid PRIMARY KEY,
  batch_id        uuid,
  peer_server_id  uuid,
  direction       text NOT NULL CHECK (direction IN ('up_sent','up_received','down_sent','down_received','file_export','file_import','snapshot')),
  from_seq        bigint,
  to_seq          bigint,
  count           integer NOT NULL DEFAULT 0,
  bytes           bigint NOT NULL DEFAULT 0,
  result          text NOT NULL CHECK (result IN ('ok','duplicate','gap','refused','failed')),
  error           text,
  duration_ms     integer,
  created_at      timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX batch_log_recent ON sync.batch_log (peer_server_id, created_at DESC);

-- ================================================================ archiving the outbox (7.3, 19.6)
-- Acknowledged events older than the retention and older than the last verified backup leave the live outbox; the
-- backups keep them. An unacknowledged event is never touched. Head office counts an event as acknowledged when every
-- branch server it was for has confirmed it.
CREATE FUNCTION sync.archive_outbox(p_keep interval, p_backup_before timestamptz) RETURNS integer
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
DECLARE n integer;
BEGIN
  IF p_backup_before IS NULL THEN RETURN 0; END IF;
  UPDATE sync.outbox SET status = 'archived'
   WHERE status = 'acked' AND acked_at < least(now() - p_keep, p_backup_before);
  DELETE FROM sync.outbox WHERE status = 'archived';
  GET DIAGNOSTICS n = ROW_COUNT;
  RETURN n;
END $$;
REVOKE ALL ON FUNCTION sync.archive_outbox(interval, timestamptz) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION sync.archive_outbox(interval, timestamptz) TO kite_app;

-- Server-local tables: kite_app keeps them, nobody deletes from the inbox or the conflicts.
GRANT SELECT, INSERT, UPDATE ON sync.inbox, sync.peer_cursor, sync.conflict TO kite_app;
GRANT SELECT, INSERT, DELETE ON sync.batch_log TO kite_app;
GRANT SELECT ON sync.table_rule, sync.field_stamp, sync.hlc_state TO kite_app;
REVOKE DELETE ON sync.inbox, sync.conflict, sync.peer_cursor FROM kite_app;
REVOKE INSERT, UPDATE, DELETE ON sync.table_rule, sync.field_stamp, sync.hlc_state FROM kite_app;
REVOKE ALL ON sync.pending_change FROM kite_app;

-- ================================================================ interbranch transfers (16.4)
-- A transfer is sent by one branch and received by another, each writing only its own rows (8.1): the sender the
-- transfer, its lines, its write-offs and the close entries; the receiver its receipts and its write-offs. Every row
-- carries its own branch (branch_id) and the other party (peer_branch_id); both may read it, only its branch may write.
CREATE TABLE inv.transfer (
  id                 uuid PRIMARY KEY,
  business_id        uuid NOT NULL REFERENCES core.business(id),
  branch_id          uuid NOT NULL REFERENCES core.branch(id),       -- sender
  to_branch_id       uuid NOT NULL REFERENCES core.branch(id),
  peer_branch_id     uuid NOT NULL REFERENCES core.branch(id),
  from_warehouse_id  uuid NOT NULL REFERENCES core.warehouse(id),
  number             text NOT NULL,
  status             text NOT NULL DEFAULT 'dispatched' CHECK (status IN ('dispatched','closed')),
  note               text,
  total_cost         numeric(18,3) NOT NULL CHECK (total_cost >= 0),
  journal_id         uuid REFERENCES acct.journal(id),
  dispatched_at      timestamptz NOT NULL DEFAULT now(),
  dispatched_by      uuid NOT NULL,
  closed_at          timestamptz,
  version            integer NOT NULL DEFAULT 1,
  origin_server_id   uuid,
  created_at         timestamptz NOT NULL DEFAULT now(),
  updated_at         timestamptz NOT NULL DEFAULT now(),
  UNIQUE (business_id, number),
  CHECK (to_branch_id <> branch_id),
  CHECK (peer_branch_id = to_branch_id),
  CHECK ((status = 'closed') = (closed_at IS NOT NULL))
);
CREATE INDEX transfer_to ON inv.transfer (to_branch_id, status);

CREATE TABLE inv.transfer_line (
  id               uuid PRIMARY KEY,
  transfer_id      uuid NOT NULL REFERENCES inv.transfer(id),
  business_id      uuid NOT NULL REFERENCES core.business(id),
  branch_id        uuid NOT NULL REFERENCES core.branch(id),
  peer_branch_id   uuid NOT NULL REFERENCES core.branch(id),
  line_no          integer NOT NULL CHECK (line_no > 0),
  variant_id       uuid NOT NULL REFERENCES catalog.variant(id),
  device_unit_id   uuid REFERENCES device.device_unit(id),
  posting_class    text NOT NULL,
  qty              numeric(18,3) NOT NULL CHECK (qty > 0),
  unit_cost        numeric(18,3) NOT NULL CHECK (unit_cost >= 0),
  value            numeric(18,3) NOT NULL CHECK (value >= 0),
  snapshot         jsonb,            -- a phone: its identifiers and its history, for the receiving branch
  UNIQUE (transfer_id, line_no),
  CHECK (device_unit_id IS NULL OR qty = 1)
);
CREATE INDEX transfer_line_unit ON inv.transfer_line (device_unit_id) WHERE device_unit_id IS NOT NULL;

CREATE TABLE inv.transfer_receipt (
  id               uuid PRIMARY KEY,
  transfer_id      uuid NOT NULL REFERENCES inv.transfer(id),
  business_id      uuid NOT NULL REFERENCES core.business(id),
  branch_id        uuid NOT NULL REFERENCES core.branch(id),       -- receiver
  peer_branch_id   uuid NOT NULL REFERENCES core.branch(id),
  warehouse_id     uuid NOT NULL REFERENCES core.warehouse(id),
  number           text NOT NULL,
  final            boolean NOT NULL DEFAULT false,                 -- nothing more is coming: what is missing is short
  value            numeric(18,3) NOT NULL CHECK (value >= 0),
  note             text,
  journal_id       uuid REFERENCES acct.journal(id),
  received_at      timestamptz NOT NULL DEFAULT now(),
  received_by      uuid NOT NULL,
  origin_server_id uuid,
  UNIQUE (business_id, number)
);

CREATE TABLE inv.transfer_receipt_line (
  id                uuid PRIMARY KEY,
  receipt_id        uuid NOT NULL REFERENCES inv.transfer_receipt(id),
  transfer_id       uuid NOT NULL REFERENCES inv.transfer(id),
  transfer_line_id  uuid NOT NULL REFERENCES inv.transfer_line(id),
  business_id       uuid NOT NULL REFERENCES core.business(id),
  branch_id         uuid NOT NULL REFERENCES core.branch(id),
  peer_branch_id    uuid NOT NULL REFERENCES core.branch(id),
  qty               numeric(18,3) NOT NULL CHECK (qty > 0),
  value             numeric(18,3) NOT NULL CHECK (value >= 0),
  UNIQUE (receipt_id, transfer_line_id)
);

CREATE TABLE inv.transfer_write_off (
  id                uuid PRIMARY KEY,
  transfer_id       uuid NOT NULL REFERENCES inv.transfer(id),
  transfer_line_id  uuid NOT NULL REFERENCES inv.transfer_line(id),
  business_id       uuid NOT NULL REFERENCES core.business(id),
  branch_id         uuid NOT NULL REFERENCES core.branch(id),      -- the branch that bears the loss
  peer_branch_id    uuid NOT NULL REFERENCES core.branch(id),
  side              text NOT NULL CHECK (side IN ('sender','receiver')),
  qty               numeric(18,3) NOT NULL CHECK (qty > 0),
  value             numeric(18,3) NOT NULL CHECK (value >= 0),
  reason            text NOT NULL CHECK (length(trim(reason)) > 0),
  journal_id        uuid REFERENCES acct.journal(id),
  written_at        timestamptz NOT NULL DEFAULT now(),
  written_by        uuid NOT NULL,
  origin_server_id  uuid
);

-- The sender's entry for what the receiver took: a receipt, or a write-off the receiver bore (Dr due from, Cr in transit).
CREATE TABLE inv.transfer_close (
  id                uuid PRIMARY KEY,
  transfer_id       uuid NOT NULL REFERENCES inv.transfer(id),
  business_id       uuid NOT NULL REFERENCES core.business(id),
  branch_id         uuid NOT NULL REFERENCES core.branch(id),      -- sender
  peer_branch_id    uuid NOT NULL REFERENCES core.branch(id),
  receipt_id        uuid UNIQUE REFERENCES inv.transfer_receipt(id),
  write_off_id      uuid UNIQUE REFERENCES inv.transfer_write_off(id),
  value             numeric(18,3) NOT NULL CHECK (value >= 0),
  journal_id        uuid NOT NULL REFERENCES acct.journal(id),
  closed_at         timestamptz NOT NULL DEFAULT now(),
  origin_server_id  uuid,
  CHECK ((receipt_id IS NULL) <> (write_off_id IS NULL))
);

-- What each line still waits for: dispatched less received less written off.
CREATE FUNCTION inv.transfer_line_open(p_line uuid) RETURNS numeric
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
  SELECT l.qty - coalesce((SELECT sum(qty) FROM inv.transfer_receipt_line WHERE transfer_line_id = l.id), 0)
               - coalesce((SELECT sum(qty) FROM inv.transfer_write_off WHERE transfer_line_id = l.id), 0)
    FROM inv.transfer_line l WHERE l.id = p_line
$$;

-- Lines, receipts, receipt lines, write-offs and close entries never change; the transfer changes only to close, and
-- links its journal once. A receipt line or write-off never takes more than the line still waits for, and is written by
-- the right branch: receipts by the receiving branch, a write-off by the side named, close entries by the sender.
CREATE FUNCTION inv.transfer_guard() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
DECLARE t inv.transfer%ROWTYPE; v_open numeric; v_own uuid;
BEGIN
  IF TG_OP = 'DELETE' THEN RAISE EXCEPTION 'KITE: transfer records are kept' USING ERRCODE = 'KT001'; END IF;
  IF TG_TABLE_NAME = 'transfer' THEN
    IF TG_OP = 'UPDATE' THEN
      IF (NEW.id, NEW.business_id, NEW.branch_id, NEW.to_branch_id, NEW.from_warehouse_id, NEW.number, NEW.total_cost, NEW.dispatched_at, NEW.dispatched_by)
         IS DISTINCT FROM (OLD.id, OLD.business_id, OLD.branch_id, OLD.to_branch_id, OLD.from_warehouse_id, OLD.number, OLD.total_cost, OLD.dispatched_at, OLD.dispatched_by) THEN
        RAISE EXCEPTION 'KITE: a transfer''s branches, lines and cost do not change' USING ERRCODE = 'KT091';
      END IF;
      IF OLD.journal_id IS NOT NULL AND NEW.journal_id IS DISTINCT FROM OLD.journal_id THEN
        RAISE EXCEPTION 'KITE: a transfer''s journal is linked once' USING ERRCODE = 'KT091';
      END IF;
      IF OLD.status = 'closed' AND NEW.status <> 'closed' THEN
        RAISE EXCEPTION 'KITE: a closed transfer stays closed' USING ERRCODE = 'KT091';
      END IF;
    END IF;
    PERFORM 1 FROM core.warehouse w WHERE w.id = NEW.from_warehouse_id AND w.branch_id = NEW.branch_id;
    IF NOT FOUND THEN RAISE EXCEPTION 'KITE: the warehouse is not at the sending branch' USING ERRCODE = 'KT091'; END IF;
    RETURN NEW;
  END IF;

  IF TG_OP = 'UPDATE' THEN
    -- receipts and write-offs link their journal once; nothing else changes
    IF TG_TABLE_NAME IN ('transfer_receipt','transfer_write_off') THEN
      IF to_jsonb(OLD)->>'journal_id' IS NULL AND to_jsonb(NEW)->>'journal_id' IS NOT NULL
         AND (to_jsonb(NEW) - 'journal_id') = (to_jsonb(OLD) - 'journal_id') THEN
        RETURN NEW;
      END IF;
    END IF;
    RAISE EXCEPTION 'KITE: % rows do not change', replace(TG_TABLE_NAME, '_', ' ') USING ERRCODE = 'KT001';
  END IF;

  SELECT * INTO t FROM inv.transfer WHERE id = NEW.transfer_id;
  IF NOT FOUND THEN RAISE EXCEPTION 'KITE: no transfer %', NEW.transfer_id USING ERRCODE = 'KT091'; END IF;
  IF NEW.business_id <> t.business_id THEN RAISE EXCEPTION 'KITE: wrong business' USING ERRCODE = 'KT091'; END IF;
  CASE TG_TABLE_NAME
    WHEN 'transfer_line' THEN
      IF NEW.branch_id <> t.branch_id OR NEW.peer_branch_id <> t.to_branch_id THEN
        RAISE EXCEPTION 'KITE: a transfer line belongs to the sending branch' USING ERRCODE = 'KT091';
      END IF;
      IF t.journal_id IS NOT NULL THEN RAISE EXCEPTION 'KITE: a dispatched transfer takes no more lines' USING ERRCODE = 'KT091'; END IF;
    WHEN 'transfer_receipt' THEN
      IF NEW.branch_id <> t.to_branch_id OR NEW.peer_branch_id <> t.branch_id THEN
        RAISE EXCEPTION 'KITE: only the receiving branch receives a transfer' USING ERRCODE = 'KT091';
      END IF;
      PERFORM 1 FROM core.warehouse w WHERE w.id = NEW.warehouse_id AND w.branch_id = NEW.branch_id;
      IF NOT FOUND THEN RAISE EXCEPTION 'KITE: the warehouse is not at the receiving branch' USING ERRCODE = 'KT091'; END IF;
      IF EXISTS (SELECT 1 FROM inv.transfer_receipt r WHERE r.transfer_id = t.id AND r.final) THEN
        RAISE EXCEPTION 'KITE: the receiving branch already said nothing more was coming' USING ERRCODE = 'KT091';
      END IF;
    WHEN 'transfer_receipt_line' THEN
      IF NEW.branch_id <> t.to_branch_id OR NEW.peer_branch_id <> t.branch_id THEN
        RAISE EXCEPTION 'KITE: only the receiving branch receives a transfer' USING ERRCODE = 'KT091';
      END IF;
      PERFORM 1 FROM inv.transfer_line l WHERE l.id = NEW.transfer_line_id AND l.transfer_id = t.id;
      IF NOT FOUND THEN RAISE EXCEPTION 'KITE: that line is not on this transfer' USING ERRCODE = 'KT091'; END IF;
      PERFORM 1 FROM inv.transfer_receipt r WHERE r.id = NEW.receipt_id AND r.transfer_id = t.id;
      IF NOT FOUND THEN RAISE EXCEPTION 'KITE: that receipt is not for this transfer' USING ERRCODE = 'KT091'; END IF;
      PERFORM 1 FROM inv.transfer_line WHERE id = NEW.transfer_line_id FOR UPDATE;
      v_open := inv.transfer_line_open(NEW.transfer_line_id);
      IF NEW.qty > v_open THEN
        RAISE EXCEPTION 'KITE: % received but only % still on the way', NEW.qty, v_open USING ERRCODE = 'KT091';
      END IF;
    WHEN 'transfer_write_off' THEN
      v_own := CASE NEW.side WHEN 'sender' THEN t.branch_id ELSE t.to_branch_id END;
      IF NEW.branch_id <> v_own OR NEW.peer_branch_id <> (CASE WHEN v_own = t.branch_id THEN t.to_branch_id ELSE t.branch_id END) THEN
        RAISE EXCEPTION 'KITE: a write-off is written by the branch that bears the loss' USING ERRCODE = 'KT091';
      END IF;
      PERFORM 1 FROM inv.transfer_line l WHERE l.id = NEW.transfer_line_id AND l.transfer_id = t.id;
      IF NOT FOUND THEN RAISE EXCEPTION 'KITE: that line is not on this transfer' USING ERRCODE = 'KT091'; END IF;
      IF NOT EXISTS (SELECT 1 FROM inv.transfer_receipt r WHERE r.transfer_id = t.id AND r.final) THEN
        RAISE EXCEPTION 'KITE: write off only what the receiving branch said is missing' USING ERRCODE = 'KT091';
      END IF;
      PERFORM 1 FROM inv.transfer_line WHERE id = NEW.transfer_line_id FOR UPDATE;
      v_open := inv.transfer_line_open(NEW.transfer_line_id);
      IF NEW.qty > v_open THEN
        RAISE EXCEPTION 'KITE: % written off but only % is missing', NEW.qty, v_open USING ERRCODE = 'KT091';
      END IF;
    WHEN 'transfer_close' THEN
      IF NEW.branch_id <> t.branch_id OR NEW.peer_branch_id <> t.to_branch_id THEN
        RAISE EXCEPTION 'KITE: the sending branch closes its transfer' USING ERRCODE = 'KT091';
      END IF;
      IF NEW.write_off_id IS NOT NULL AND NOT EXISTS (SELECT 1 FROM inv.transfer_write_off w WHERE w.id = NEW.write_off_id AND w.side = 'receiver' AND w.transfer_id = t.id) THEN
        RAISE EXCEPTION 'KITE: the sender closes only what the receiving branch wrote off' USING ERRCODE = 'KT091';
      END IF;
      IF NEW.receipt_id IS NOT NULL AND NOT EXISTS (SELECT 1 FROM inv.transfer_receipt r WHERE r.id = NEW.receipt_id AND r.transfer_id = t.id) THEN
        RAISE EXCEPTION 'KITE: that receipt is not for this transfer' USING ERRCODE = 'KT091';
      END IF;
    ELSE NULL;
  END CASE;
  RETURN NEW;
END $$;
CREATE TRIGGER transfer_guard BEFORE INSERT OR UPDATE OR DELETE ON inv.transfer FOR EACH ROW EXECUTE FUNCTION inv.transfer_guard();
CREATE TRIGGER transfer_line_guard BEFORE INSERT OR UPDATE OR DELETE ON inv.transfer_line FOR EACH ROW EXECUTE FUNCTION inv.transfer_guard();
CREATE TRIGGER transfer_receipt_guard BEFORE INSERT OR UPDATE OR DELETE ON inv.transfer_receipt FOR EACH ROW EXECUTE FUNCTION inv.transfer_guard();
CREATE TRIGGER transfer_receipt_line_guard BEFORE INSERT OR UPDATE OR DELETE ON inv.transfer_receipt_line FOR EACH ROW EXECUTE FUNCTION inv.transfer_guard();
CREATE TRIGGER transfer_write_off_guard BEFORE INSERT OR UPDATE OR DELETE ON inv.transfer_write_off FOR EACH ROW EXECUTE FUNCTION inv.transfer_guard();
CREATE TRIGGER transfer_close_guard BEFORE INSERT OR UPDATE OR DELETE ON inv.transfer_close FOR EACH ROW EXECUTE FUNCTION inv.transfer_guard();
CREATE TRIGGER transfer_touch BEFORE UPDATE ON inv.transfer FOR EACH ROW EXECUTE FUNCTION core.touch_row();

-- The receiving branch takes a phone in: it was in transit to this branch on this transfer, and now it is in stock
-- here (11.3). Head office's copy and the sender's follow by sync.
CREATE FUNCTION inv.receive_unit(p_unit uuid, p_transfer uuid, p_branch uuid, p_warehouse uuid, p_receipt uuid, p_actor uuid)
RETURNS uuid
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
DECLARE
  u        device.device_unit%ROWTYPE;
  next_seq integer;
  ev       uuid := gen_random_uuid();
BEGIN
  SELECT * INTO u FROM device.device_unit WHERE id = p_unit FOR UPDATE;
  IF NOT FOUND THEN RAISE EXCEPTION 'KITE: this branch does not have phone % yet; sync with head office first', p_unit USING ERRCODE = 'KT091'; END IF;
  IF NOT core.branch_writable(p_branch) THEN RAISE EXCEPTION 'KITE: branch % is outside your branches', p_branch USING ERRCODE = '42501'; END IF;
  IF u.status <> 'in_transit' THEN
    RAISE EXCEPTION 'KITE: a % phone cannot be received from a transfer', replace(u.status, '_', ' ') USING ERRCODE = 'KT020';
  END IF;
  PERFORM 1 FROM inv.transfer t JOIN inv.transfer_line l ON l.transfer_id = t.id
   WHERE t.id = p_transfer AND t.to_branch_id = p_branch AND l.device_unit_id = p_unit;
  IF NOT FOUND THEN RAISE EXCEPTION 'KITE: that phone is not on this transfer to this branch' USING ERRCODE = 'KT091'; END IF;
  PERFORM 1 FROM core.warehouse w WHERE w.id = p_warehouse AND w.branch_id = p_branch;
  IF NOT FOUND THEN RAISE EXCEPTION 'KITE: warehouse % is not in branch %', p_warehouse, p_branch USING ERRCODE = 'KT020'; END IF;
  UPDATE device.device_unit SET status = 'in_stock', branch_id = p_branch, warehouse_id = p_warehouse, updated_by = p_actor WHERE id = p_unit;
  SELECT coalesce(max(seq), 0) + 1 INTO next_seq FROM device.device_event WHERE device_unit_id = p_unit;
  INSERT INTO device.device_event (id, business_id, branch_id, device_unit_id, seq, event_type, from_status, to_status, from_condition,
                                   to_condition, grade_id, cost_delta, selling_price, source_doc_type, source_doc_id, details, actor_id)
  VALUES (ev, u.business_id, p_branch, p_unit, next_seq, 'transferred_in', 'in_transit', 'in_stock', u.condition, u.condition, u.grade_id,
          0, u.selling_price, 'transfer_receipt', p_receipt, jsonb_build_object('transfer', p_transfer), p_actor);
  RETURN ev;
END $$;
REVOKE ALL ON FUNCTION inv.receive_unit(uuid, uuid, uuid, uuid, uuid, uuid) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION inv.receive_unit(uuid, uuid, uuid, uuid, uuid, uuid) TO kite_app;

-- A phone's identifiers and history arrive with its transfer line; the receiving branch keeps the same rows (same ids),
-- so its history and its checks are complete (11.6).
CREATE FUNCTION inv.adopt_unit_history(p_unit uuid, p_snapshot jsonb) RETURNS integer
LANGUAGE plpgsql SECURITY DEFINER SET session_replication_role = replica SET search_path = pg_catalog, pg_temp AS $$
DECLARE n integer := 0; m integer;
BEGIN
  IF p_snapshot IS NULL THEN RETURN 0; END IF;
  INSERT INTO device.imei_registry SELECT * FROM jsonb_populate_recordset(NULL::device.imei_registry, coalesce(p_snapshot->'identifiers', '[]'))
   WHERE device_unit_id = p_unit ON CONFLICT DO NOTHING;
  GET DIAGNOSTICS m = ROW_COUNT; n := n + m;
  INSERT INTO device.device_event SELECT * FROM jsonb_populate_recordset(NULL::device.device_event, coalesce(p_snapshot->'events', '[]'))
   WHERE device_unit_id = p_unit ON CONFLICT DO NOTHING;
  GET DIAGNOSTICS m = ROW_COUNT; n := n + m;
  RETURN n;
END $$;
REVOKE ALL ON FUNCTION inv.adopt_unit_history(uuid, jsonb) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION inv.adopt_unit_history(uuid, jsonb) TO kite_app;

-- Row-level security: either party reads, only the row's own branch writes (18.3).
DO $$
DECLARE t text;
BEGIN
  FOREACH t IN ARRAY ARRAY['inv.transfer','inv.transfer_line','inv.transfer_receipt','inv.transfer_receipt_line','inv.transfer_write_off','inv.transfer_close'] LOOP
    EXECUTE format('ALTER TABLE %s ENABLE ROW LEVEL SECURITY', t);
    EXECUTE format('CREATE POLICY party_read ON %s FOR SELECT USING (core.branch_visible(branch_id) OR core.branch_visible(peer_branch_id))', t);
    EXECUTE format('CREATE POLICY own_insert ON %s FOR INSERT WITH CHECK (core.branch_writable(branch_id))', t);
    EXECUTE format('CREATE POLICY own_update ON %s FOR UPDATE USING (core.branch_writable(branch_id)) WITH CHECK (core.branch_writable(branch_id))', t);
    EXECUTE format('GRANT SELECT, INSERT, UPDATE ON %s TO kite_app', t);
    EXECUTE format('REVOKE DELETE ON %s FROM kite_app', t);
  END LOOP;
END $$;

-- ================================================================ which tables sync, and how
INSERT INTO sync.table_rule (table_name, flow, target, apply_mode, allow_delete, local_columns, secret_columns, ord) VALUES
  -- head office's data, sent to the branch servers (4.3)
  ('core.business',          'down', 'all',     'replace', false, '{}', '{}', 1),
  ('core.branch',            'down', 'all',     'replace', false, '{}', '{}', 2),
  ('core.warehouse',         'down', 'branch',  'replace', false, '{}', '{}', 3),
  ('core.module_setting',    'down', 'branch',  'replace', false, '{}', '{}', 4),
  ('core.setting',           'down', 'setting', 'replace', false, '{}', '{}', 5),
  ('tax.tax_code',           'down', 'all',     'replace', false, '{}', '{}', 10),
  ('tax.tax_rate',           'down', 'all',     'replace', false, '{}', '{}', 11),
  ('tax.margin_scheme',      'down', 'all',     'replace', false, '{}', '{}', 12),
  ('tax.vat_box',            'down', 'all',     'replace', false, '{}', '{}', 13),
  ('acct.account',           'down', 'all',     'replace', false, '{}', '{}', 20),
  ('acct.posting_rule',      'down', 'all',     'replace', false, '{}', '{}', 21),
  ('acct.policy',            'down', 'all',     'replace', false, '{}', '{}', 22),
  ('acct.fiscal_period',     'down', 'branch',  'replace', false, '{}', '{}', 23),
  ('iam.role',               'down', 'all',     'replace', false, '{}', '{}', 30),
  ('iam.role_permission',    'down', 'all',     'replace', true,  '{}', '{}', 31),
  ('iam.user',               'both', 'user',    'lww',     false, '{failed_login_count,locked_until,last_login_at,totp_last_step}', '{totp_secret_enc}', 32),
  ('iam.user_branch_role',   'down', 'all',     'replace', true,  '{}', '{}', 33),
  ('catalog.brand',          'down', 'all',     'replace', false, '{}', '{}', 40),
  ('catalog.category',       'down', 'all',     'replace', false, '{}', '{}', 41),
  ('catalog.product',        'down', 'all',     'replace', false, '{}', '{}', 42),
  ('catalog.variant',        'down', 'all',     'replace', false, '{}', '{}', 43),
  ('catalog.barcode',        'down', 'all',     'replace', true,  '{}', '{}', 44),
  ('catalog.price_list',     'down', 'all',     'replace', false, '{}', '{}', 45),
  ('catalog.price',          'down', 'all',     'replace', false, '{}', '{}', 46),
  ('catalog.branch_variant', 'down', 'branch',  'replace', false, '{}', '{}', 47),
  ('comm.rule',              'down', 'branch',  'replace', false, '{}', '{}', 50),
  ('comm.settings',          'down', 'all',     'replace', false, '{}', '{}', 51),
  ('device.checklist',       'down', 'all',     'replace', false, '{}', '{}', 60),
  ('device.checklist_item',  'down', 'all',     'replace', true,  '{}', '{}', 61),
  ('device.grade',           'down', 'all',     'replace', false, '{}', '{}', 62),
  ('device.settings',        'down', 'all',     'replace', false, '{}', '{}', 63),
  ('device.tac_model',       'down', 'all',     'replace', true,  '{}', '{}', 64),
  ('repair.category',        'down', 'all',     'replace', false, '{}', '{}', 70),
  ('repair.fault_code',      'down', 'all',     'replace', false, '{}', '{}', 71),
  ('repair.settings',        'down', 'all',     'replace', false, '{}', '{}', 72),
  ('sales.pos_policy',       'down', 'branch',  'replace', false, '{}', '{}', 80),
  ('tradein.deduction',      'down', 'all',     'replace', false, '{}', '{}', 81),
  ('tradein.price_guide',    'down', 'all',     'replace', false, '{}', '{}', 82),
  ('tradein.settings',       'down', 'all',     'replace', false, '{}', '{}', 83),
  ('notif.template',         'down', 'all',     'replace', false, '{}', '{}', 84),
  ('purch.policy',           'down', 'all',     'replace', false, '{}', '{}', 85),
  ('purch.approval_limit',   'down', 'branch',  'replace', true,  '{}', '{}', 86),
  ('purch.branch_supplier',  'down', 'branch',  'replace', true,  '{}', '{}', 87),
  -- customers: made anywhere; head office sends its edits back to the customer's own branch (8.2)
  ('crm.customer',           'both', 'origin_branch', 'lww', false, '{}', '{}', 90),
  -- the branches' operations, sent to head office (4.3)
  ('acct.journal',           'up', 'none', 'insert',  false, '{}', '{}', 200),
  ('acct.journal_line',      'up', 'none', 'insert',  false, '{}', '{}', 201),
  ('acct.card_settlement',   'up', 'none', 'insert',  false, '{}', '{}', 202),
  ('acct.manual_journal',    'up', 'none', 'replace', false, '{}', '{}', 203),
  ('acct.manual_journal_line','up','none', 'replace', true,  '{}', '{}', 204),
  ('comm.accrual',           'up', 'none', 'insert',  false, '{}', '{}', 210),
  ('comm.job_share',         'up', 'none', 'replace', true,  '{}', '{}', 211),
  ('comm.payout',            'up', 'none', 'replace', false, '{}', '{}', 212),
  ('comm.payout_line',       'up', 'none', 'insert',  false, '{}', '{}', 213),
  ('crm.customer_receipt',   'up', 'none', 'insert',  false, '{}', '{}', 220),
  ('device.device_unit',     'up', 'device', 'versioned', false, '{}', '{}', 230),
  ('device.device_event',    'up', 'device', 'insert',  false, '{}', '{}', 231),
  ('device.acquisition',     'up', 'none', 'insert',  false, '{}', '{}', 232),
  ('device.customer_device', 'up', 'none', 'replace', false, '{}', '{}', 233),
  ('device.inspection',      'up', 'none', 'replace', false, '{}', '{}', 234),
  ('device.unit_count',      'up', 'none', 'replace', false, '{}', '{}', 235),
  ('device.unit_count_scan', 'up', 'none', 'insert',  false, '{}', '{}', 236),
  ('device.unit_hold',       'up', 'device', 'replace', false, '{}', '{}', 237),
  ('exp.expense',            'up', 'none', 'insert',  false, '{}', '{}', 240),
  ('inv.stock_movement',     'up', 'none', 'insert',  false, '{}', '{}', 250),
  ('inv.stock_balance',      'up', 'none', 'replace', false, '{}', '{}', 251),
  ('inv.adjustment',         'up', 'none', 'insert',  false, '{}', '{}', 252),
  ('inv.adjustment_line',    'up', 'none', 'insert',  false, '{}', '{}', 253),
  ('inv.stock_count',        'up', 'none', 'replace', false, '{}', '{}', 254),
  ('inv.stock_count_line',   'up', 'none', 'replace', false, '{}', '{}', 255),
  ('inv.stock_exception',    'up', 'none', 'replace', false, '{}', '{}', 256),
  ('inv.transfer',           'up', 'transfer', 'replace', false, '{}', '{}', 260),
  ('inv.transfer_line',      'up', 'via_transfer', 'insert', false, '{}', '{}', 261),
  ('inv.transfer_receipt',   'up', 'via_transfer', 'replace', false, '{}', '{}', 262),
  ('inv.transfer_receipt_line','up','via_transfer', 'insert', false, '{}', '{}', 263),
  ('inv.transfer_write_off', 'up', 'via_transfer', 'replace', false, '{}', '{}', 264),
  ('inv.transfer_close',     'up', 'via_transfer', 'insert', false, '{}', '{}', 265),
  ('notif.consent',          'up', 'none', 'replace', false, '{}', '{}', 270),
  ('purch.purchase_order',   'up', 'none', 'replace', false, '{}', '{}', 280),
  ('purch.po_line',          'up', 'none', 'replace', true,  '{}', '{}', 281),
  ('purch.goods_receipt',    'up', 'none', 'replace', false, '{}', '{}', 282),
  ('purch.receipt_line',     'up', 'none', 'insert',  false, '{}', '{}', 283),
  ('purch.receipt_charge',   'up', 'none', 'insert',  false, '{}', '{}', 284),
  ('purch.receipt_unit',     'up', 'none', 'insert',  false, '{}', '{}', 285),
  ('purch.grni_entry',       'up', 'none', 'insert',  false, '{}', '{}', 286),
  ('purch.purchase_invoice', 'up', 'none', 'replace', false, '{}', '{}', 287),
  ('purch.invoice_line',     'up', 'none', 'replace', true,  '{}', '{}', 288),
  ('purch.supplier_return',  'up', 'none', 'replace', false, '{}', '{}', 289),
  ('purch.supplier_return_line','up','none', 'insert', false, '{}', '{}', 290),
  ('purch.supplier_payment', 'up', 'none', 'replace', false, '{}', '{}', 291),
  ('purch.supplier_allocation','up','none', 'insert', false, '{}', '{}', 292),
  ('refurb.refurb_order',    'up', 'none', 'replace', false, '{}', '{}', 300),
  ('refurb.refurb_cost',     'up', 'none', 'insert',  false, '{}', '{}', 301),
  ('repair.repair_job',      'up', 'none', 'replace', false, '{passcode_enc}', '{}', 310),
  ('repair.status_history',  'up', 'none', 'insert',  false, '{}', '{}', 311),
  ('repair.assignment',      'up', 'none', 'insert',  false, '{}', '{}', 312),
  ('repair.credential_view', 'up', 'none', 'insert',  false, '{}', '{}', 313),
  ('repair.estimate',        'up', 'none', 'replace', false, '{}', '{}', 314),
  ('repair.estimate_line',   'up', 'none', 'replace', true,  '{}', '{}', 315),
  ('repair.repair_line',     'up', 'none', 'replace', false, '{}', '{}', 316),
  ('repair.part_request',    'up', 'none', 'replace', false, '{}', '{}', 317),
  ('repair.deposit',         'up', 'none', 'replace', false, '{}', '{}', 318),
  ('repair.invoice_correction','up','none', 'insert', false, '{}', '{}', 319),
  ('repair.wip_clearing',    'up', 'none', 'insert',  false, '{}', '{}', 320),
  ('sales.shift',            'up', 'none', 'replace', false, '{}', '{}', 330),
  ('sales.sale',             'up', 'none', 'replace', false, '{}', '{}', 331),
  ('sales.sale_line',        'up', 'none', 'replace', false, '{}', '{}', 332),
  ('sales.payment',          'up', 'none', 'insert',  false, '{}', '{}', 333),
  ('sales.cash_event',       'up', 'none', 'insert',  false, '{}', '{}', 334),
  ('sales.card_settlement',  'up', 'none', 'replace', false, '{}', '{}', 335),
  ('sales.emergency_record', 'up', 'none', 'replace', false, '{}', '{}', 336),
  ('sales.emergency_settlement','up','none', 'insert', false, '{}', '{}', 337),
  ('tradein.tradein',        'up', 'none', 'replace', false, '{civil_id_enc}', '{}', 340),
  ('tradein.tradein_issue',  'up', 'none', 'insert',  false, '{}', '{}', 341),
  ('tradein.settlement',     'up', 'none', 'insert',  false, '{}', '{}', 342);

UPDATE sync.table_rule r SET key_columns = (
  SELECT array_agg(a.attname::text ORDER BY array_position(i.indkey::int2[], a.attnum))
    FROM pg_index i JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = ANY (i.indkey)
   WHERE i.indrelid = r.table_name::regclass AND i.indisprimary);

DO $$
DECLARE t text;
BEGIN
  IF EXISTS (SELECT 1 FROM sync.table_rule WHERE cardinality(key_columns) = 0) THEN
    RAISE EXCEPTION 'KITE: a replicated table has no primary key';
  END IF;
  FOR t IN SELECT table_name FROM sync.table_rule LOOP
    EXECUTE format('CREATE TRIGGER zz_sync_capture AFTER INSERT OR UPDATE OR DELETE ON %s FOR EACH ROW EXECUTE FUNCTION sync.capture()', t);
    EXECUTE format('ALTER TABLE %s ENABLE ALWAYS TRIGGER zz_sync_capture', t);
  END LOOP;
END $$;

-- ================================================================ number series, permissions
INSERT INTO core.number_series (id, business_id, branch_id, doc_type, prefix, fiscal_year)
SELECT gen_random_uuid(), s.business_id, s.branch_id, d.doc_type, d.prefix || '-' || br.code || '-' || s.fiscal_year || '-', s.fiscal_year
  FROM (SELECT DISTINCT business_id, branch_id, fiscal_year FROM core.number_series WHERE branch_id IS NOT NULL AND terminal_id IS NULL) s
  JOIN core.branch br ON br.id = s.branch_id
 CROSS JOIN (VALUES ('transfer','TR'), ('transfer_receipt','TRR')) AS d(doc_type, prefix)
ON CONFLICT DO NOTHING;

INSERT INTO iam.permission (code, module_code, description_en, description_ar) VALUES
  ('INV.TRANSFER',    'inv',  'Send stock to another branch and receive transfers',                   'إرسال المخزون إلى فرع آخر واستلام التحويلات'),
  ('INV.TRANSFER.WRITE_OFF', 'inv',  'Write off what a transfer is missing',                          'شطب ما ينقص من التحويل'),
  ('SYNC.VIEW',       'core', 'See how the servers are keeping in sync',                              'عرض حالة المزامنة بين الخوادم'),
  ('SYNC.MANAGE',     'core', 'Retry failed events, move sync files and refresh head-office data',    'إعادة محاولة الأحداث الفاشلة ونقل ملفات المزامنة وتحديث بيانات المكتب الرئيسي'),
  ('SYNC.CONFLICTS',  'core', 'Settle sync conflicts and merge duplicate customers',                  'تسوية تعارضات المزامنة ودمج العملاء المكررين')
ON CONFLICT DO NOTHING;

INSERT INTO iam.role_permission (role_id, permission_code)
SELECT r.id, p.code FROM iam.role r CROSS JOIN (VALUES ('INV.TRANSFER'),('INV.TRANSFER.WRITE_OFF'),('SYNC.VIEW'),('SYNC.MANAGE'),('SYNC.CONFLICTS')) AS p(code)
 WHERE r.code = 'owner'
ON CONFLICT DO NOTHING;
INSERT INTO iam.role_permission (role_id, permission_code)
SELECT r.id, p.code FROM iam.role r CROSS JOIN (VALUES ('INV.TRANSFER'),('INV.TRANSFER.WRITE_OFF'),('SYNC.VIEW'),('SYNC.MANAGE')) AS p(code)
 WHERE r.code = 'branch_manager'
ON CONFLICT DO NOTHING;
INSERT INTO iam.role_permission (role_id, permission_code)
SELECT r.id, p.code FROM iam.role r CROSS JOIN (VALUES ('INV.TRANSFER'),('SYNC.VIEW')) AS p(code)
 WHERE r.code = 'inventory_controller'
ON CONFLICT DO NOTHING;
INSERT INTO iam.role_permission (role_id, permission_code)
SELECT r.id, p.code FROM iam.role r CROSS JOIN (VALUES ('SYNC.VIEW'),('SYNC.CONFLICTS'),('INV.TRANSFER.WRITE_OFF')) AS p(code)
 WHERE r.code = 'accountant'
ON CONFLICT DO NOTHING;

-- A phone lost on the way is written off by the sender, from in transit (16.4).
INSERT INTO device.transition (from_status, to_status, event_type) VALUES ('in_transit', 'written_off', 'written_off') ON CONFLICT DO NOTHING;

-- ================================================================ checks cover what this server holds
-- The branches this server keeps itself: a branch server's own; on head office every branch without its own server. A
-- branch server also holds copies of phones on their way to it (with only the history that came with them); head office
-- holds copies of every branch's records, each checked by its own server.
CREATE FUNCTION sync.local_branches() RETURNS uuid[]
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
  SELECT CASE WHEN (SELECT role FROM core.server WHERE is_self) = 'branch'
              THEN ARRAY(SELECT branch_id FROM core.server WHERE is_self AND branch_id IS NOT NULL)
              ELSE ARRAY(SELECT id FROM core.branch WHERE NOT (id = ANY (sync.remote_branches()))) END
$$;
GRANT EXECUTE ON FUNCTION sync.local_branches() TO kite_app, kite_ro;

CREATE OR REPLACE FUNCTION device.check_units()
RETURNS TABLE (device_unit_id uuid, problem text, expected numeric, actual numeric)
LANGUAGE sql STABLE AS $$
  WITH mine AS (SELECT * FROM device.device_unit u WHERE u.branch_id = ANY (sync.local_branches())),
       led AS (SELECT m.device_unit_id AS id, sum(m.qty) AS qty, sum(m.value) AS value
                 FROM inv.stock_movement m WHERE m.device_unit_id IS NOT NULL GROUP BY 1),
       ev AS (SELECT e.device_unit_id AS id, sum(e.cost_delta) AS added, count(*) FILTER (WHERE e.event_type = 'received') AS received
                FROM device.device_event e GROUP BY 1)
  SELECT u.id, 'cost is not acquisition plus the costs in its history', u.acquisition_cost + coalesce(ev.added, 0), u.accumulated_cost
    FROM mine u LEFT JOIN ev ON ev.id = u.id
   WHERE u.accumulated_cost <> u.acquisition_cost + coalesce(ev.added, 0)
  UNION ALL
  SELECT u.id, 'stock ledger quantity does not match the status',
         CASE WHEN device.in_stock_status(u.status, u.held_from_status) THEN 1 ELSE 0 END, coalesce(led.qty, 0)
    FROM mine u LEFT JOIN led ON led.id = u.id
   WHERE u.status <> 'in_transit' AND coalesce(led.qty, 0) <> CASE WHEN device.in_stock_status(u.status, u.held_from_status) THEN 1 ELSE 0 END
  UNION ALL
  SELECT u.id, 'stock ledger value does not match the unit''s cost',
         CASE WHEN device.in_stock_status(u.status, u.held_from_status) THEN u.accumulated_cost ELSE 0 END, coalesce(led.value, 0)
    FROM mine u LEFT JOIN led ON led.id = u.id
   WHERE u.status <> 'in_transit' AND coalesce(led.value, 0) <> CASE WHEN device.in_stock_status(u.status, u.held_from_status) THEN u.accumulated_cost ELSE 0 END
  UNION ALL
  SELECT u.id, 'history has no single received event', 1, coalesce(ev.received, 0)
    FROM mine u LEFT JOIN ev ON ev.id = u.id WHERE coalesce(ev.received, 0) <> 1
$$;

-- The daily ledger check at head office also compares interbranch receivables and payables across every server's copies:
-- after a full sync, what each branch is owed equals what the others owe it, business-wide (23.2: interbranch eliminates).
ALTER TABLE acct.subledger_check DROP CONSTRAINT subledger_check_ledger_check;
ALTER TABLE acct.subledger_check ADD CONSTRAINT subledger_check_ledger_check CHECK (ledger IN
  ('customers','suppliers','inventory','grni','vat_output','vat_input','store_credit','deposits','repair_wip','interbranch','trial_balance','consolidated_interbranch'));
