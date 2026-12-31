-- KITE MOBILE ERP - V0023 (0.13.1): moving KITE to a new PC by restoring a backup (blueprint 19.5).
-- A backup now carries the server's keys, so a restore on another PC moves everything: the data, the users, the settings, the
-- keys and certificates, the server's identity and the licence. The old PC then stops: a head office or single shop through
-- Nextdab (the new PC changes the Nextdab device key at its first check-in, and Nextdab refuses the old key from then on), a
-- branch server through head office (the new PC gets a new certificate and the old one is revoked as moved).

-- ================================================================ this server's move record (kept on each server, never synced)
CREATE TABLE ops.relocation (
  server_id          uuid PRIMARY KEY REFERENCES core.server(id),
  -- this PC took over from a backup
  restored_at        timestamptz,
  restored_by        uuid,
  backup_made_at     timestamptz,
  backup_sha256      text CHECK (backup_sha256 ~ '^[0-9a-f]{64}$'),
  from_machine       text,
  from_app_version   text,
  -- head office or single shop: the Nextdab check-in key this PC uses from its first check-in; the old PC keeps the old one
  nextdab_new_key    text CHECK (nextdab_new_key IS NULL OR length(nextdab_new_key) BETWEEN 20 AND 200),
  nextdab_moved_at   timestamptz,
  -- branch server: a new certificate from head office (the old one revoked as moved), then its own events head office holds
  rekey_pending      boolean NOT NULL DEFAULT false,
  rekeyed_at         timestamptz,
  recovered_events   bigint,
  recovered_at       timestamptz,
  finish_error       text,
  -- head office: its event numbers went on above any the old PC could have given its branch servers
  seq_jump_after     bigint,
  seq_jump_next      bigint,
  -- this PC was replaced by another one: it stops working
  retired_at         timestamptz,
  retired_reason     text CHECK (retired_reason IN ('nextdab','head_office')),
  retired_note       text,
  updated_at         timestamptz NOT NULL DEFAULT now(),
  CHECK ((retired_at IS NULL) = (retired_reason IS NULL))
);
REVOKE DELETE, TRUNCATE ON ops.relocation FROM kite_app;

-- ================================================================ a head office's event numbers after a restore
-- A head office restored from a backup must never give an event a number a branch server already holds from the old PC: its
-- branch servers ask for events after the last number they have, so a reused number would be skipped there. The restore makes
-- the numbering go on far above anything the old PC could have reached. Each jump is recorded, so the backup check still
-- proves the outbox has no other hole.
CREATE TABLE sync.outbox_jump (
  id          bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  after_seq   bigint NOT NULL CHECK (after_seq >= 0),
  next_seq    bigint NOT NULL,
  reason      text NOT NULL,
  made_at     timestamptz NOT NULL DEFAULT now(),
  CHECK (next_seq > after_seq + 1)
);
REVOKE ALL ON sync.outbox_jump FROM kite_app;
GRANT SELECT ON sync.outbox_jump TO kite_app, kite_ro;

CREATE OR REPLACE FUNCTION sync.outbox_before_insert() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, sync AS $$
DECLARE v_last bigint;
BEGIN
  PERFORM pg_advisory_xact_lock(hashtextextended('kite.sync.outbox.seq', 0));
  SELECT max(origin_seq) INTO v_last FROM sync.outbox;
  NEW.origin_seq := greatest(coalesce(v_last, 0) + 1, coalesce((SELECT max(next_seq) FROM sync.outbox_jump), 1));
  NEW.payload_sha256 := sha256(convert_to(NEW.payload::text, 'UTF8'));
  NEW.status := 'pending';
  NEW.attempts := 0;
  NEW.acked_at := NULL;
  NEW.recorded_at := now();
  RETURN NEW;
END
$$;

CREATE FUNCTION sync.jump_numbering(p_by bigint, p_reason text) RETURNS bigint
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
DECLARE
  v_after bigint;
  v_next  bigint;
BEGIN
  IF p_by < 2 THEN RAISE EXCEPTION 'KITE: a jump must skip at least one number' USING ERRCODE = 'KT004'; END IF;
  PERFORM pg_advisory_xact_lock(hashtextextended('kite.sync.outbox.seq', 0));
  v_after := greatest(coalesce((SELECT max(origin_seq) FROM sync.outbox), 0), coalesce((SELECT max(next_seq) - 1 FROM sync.outbox_jump), 0));
  v_next := v_after + p_by;
  INSERT INTO sync.outbox_jump (after_seq, next_seq, reason) VALUES (v_after, v_next, p_reason);
  RETURN v_next;
END $$;
REVOKE ALL ON FUNCTION sync.jump_numbering(bigint, text) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION sync.jump_numbering(bigint, text) TO kite_app;

-- Holes in the outbox's numbers that no recorded jump explains (the weekly backup check wants none).
CREATE FUNCTION sync.outbox_holes() RETURNS bigint
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
  SELECT count(*) FROM (
    SELECT origin_seq, lag(origin_seq) OVER (ORDER BY origin_seq) AS prev FROM sync.outbox
  ) x
  WHERE x.prev IS NOT NULL AND x.origin_seq > x.prev + 1
    AND NOT EXISTS (SELECT 1 FROM sync.outbox_jump j WHERE j.after_seq >= x.prev AND j.next_seq <= x.origin_seq)
$$;
REVOKE ALL ON FUNCTION sync.outbox_holes() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION sync.outbox_holes() TO kite_app, kite_ro, kite_backup;

-- ================================================================ a branch server takes back its own events from head office
-- A branch server restored from a backup older than what head office holds from it gets those events back (signed by head
-- office): their rows are applied as received, and each one goes into the outbox, acknowledged, under the number it had, so
-- the branch server's numbering goes on after them. Only this server's own events, only in order and without holes.
CREATE FUNCTION sync.adopt_own_event(p_event_id uuid, p_origin_seq bigint, p_event_type text, p_schema_version integer, p_aggregate_type text,
    p_aggregate_id uuid, p_aggregate_version integer, p_business_id uuid, p_origin_branch_id uuid, p_origin_server_id uuid,
    p_origin_device_id uuid, p_actor_user_id uuid, p_occurred_at timestamptz, p_payload jsonb, p_target_branches uuid[])
RETURNS void
LANGUAGE plpgsql SECURITY DEFINER SET session_replication_role = replica SET search_path = pg_catalog, pg_temp AS $$
DECLARE
  v_self uuid;
  v_last bigint;
BEGIN
  SELECT id INTO v_self FROM core.server WHERE is_self;
  IF p_origin_server_id IS DISTINCT FROM v_self THEN
    RAISE EXCEPTION 'KITE: only this server''s own events can be taken back' USING ERRCODE = 'KT004';
  END IF;
  PERFORM pg_advisory_xact_lock(hashtextextended('kite.sync.outbox.seq', 0));
  SELECT max(origin_seq) INTO v_last FROM sync.outbox;
  IF p_origin_seq <> coalesce(v_last, 0) + 1 THEN
    RAISE EXCEPTION 'KITE: event % does not follow event % (own events come back in order, without holes)', p_origin_seq, coalesce(v_last, 0)
      USING ERRCODE = 'KT004';
  END IF;
  INSERT INTO sync.outbox (event_id, origin_seq, event_type, schema_version, aggregate_type, aggregate_id, aggregate_version, business_id,
                           origin_branch_id, origin_server_id, origin_device_id, actor_user_id, occurred_at, recorded_at, payload, payload_sha256,
                           status, attempts, acked_at, target_branches)
  VALUES (p_event_id, p_origin_seq, p_event_type, p_schema_version, p_aggregate_type, p_aggregate_id, p_aggregate_version, p_business_id,
          p_origin_branch_id, p_origin_server_id, p_origin_device_id, p_actor_user_id, p_occurred_at, now(), p_payload,
          sha256(convert_to(p_payload::text, 'UTF8')), 'acked', 0, now(), p_target_branches);
END $$;
REVOKE ALL ON FUNCTION sync.adopt_own_event(uuid, bigint, text, integer, text, uuid, integer, uuid, uuid, uuid, uuid, uuid, timestamptz, jsonb, uuid[]) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION sync.adopt_own_event(uuid, bigint, text, integer, text, uuid, integer, uuid, uuid, uuid, uuid, uuid, timestamptz, jsonb, uuid[]) TO kite_app;

-- Document numbers are kept on each server: after taking its events back, a branch server's number series go on after the
-- numbers those events used (a number is the series' prefix and digits).
CREATE FUNCTION core.number_series_catch_up(p_values text[]) RETURNS integer
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
DECLARE n integer;
BEGIN
  UPDATE core.number_series s SET next_value = m.mx + 1
    FROM (SELECT s2.id, max(substr(v, length(s2.prefix) + 1)::bigint) AS mx
            FROM core.number_series s2 JOIN unnest(p_values) v ON left(v, length(s2.prefix)) = s2.prefix
           WHERE substr(v, length(s2.prefix) + 1) ~ '^[0-9]{1,18}$'
           GROUP BY s2.id) m
   WHERE m.id = s.id AND s.next_value <= m.mx;
  GET DIAGNOSTICS n = ROW_COUNT;
  RETURN n;
END $$;
REVOKE ALL ON FUNCTION core.number_series_catch_up(text[]) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION core.number_series_catch_up(text[]) TO kite_app;

-- ================================================================ archiving keeps the newest event
-- The numbering goes on from the newest event, so archiving never takes it (a quiet server could otherwise archive all of them
-- and start again at 1).
CREATE OR REPLACE FUNCTION sync.archive_outbox(p_keep interval, p_backup_before timestamptz) RETURNS integer
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
DECLARE n integer;
BEGIN
  IF p_backup_before IS NULL THEN RETURN 0; END IF;
  UPDATE sync.outbox SET status = 'archived'
   WHERE status = 'acked' AND acked_at < least(now() - p_keep, p_backup_before)
     AND origin_seq < (SELECT max(origin_seq) FROM sync.outbox);
  DELETE FROM sync.outbox WHERE status = 'archived';
  GET DIAGNOSTICS n = ROW_COUNT;
  RETURN n;
END $$;

-- ================================================================ certificates revoked because the server moved
ALTER TABLE pki.certificate DROP CONSTRAINT certificate_revoked_reason_check;
ALTER TABLE pki.certificate ADD CONSTRAINT certificate_revoked_reason_check
  CHECK (revoked_reason IN ('branch_deactivated','server_replaced','key_compromise','superseded','moved'));

-- ================================================================ the weekly check records which backup it restored
GRANT UPDATE (source_run_id) ON ops.backup_run TO kite_app;
