-- V0024: WhatsApp gateway events become visible in the order of their numbers (0.13.1).
--
-- Relays read the gateway's events by number: everything after the last number they applied (WhatsAppGateway.EventsAsync, here and
-- for branch servers over /wa). An identity column hands out its number when the row is inserted, not when the transaction commits.
-- When two transactions wrote events at the same time (a delivery status and a customer's tap), the later number could commit and be
-- read first; the earlier one, committed a moment after, was then behind the relay's mark and never read. A customer's Approve tap or
-- a delivery status was lost that way. It showed as a rare failure of the Phase 8 exit gate ("the Approve tap ... did not approve it
-- in time"), where several workers send, tap and relay at once.
--
-- As in sync.outbox (V0007), each event now takes its number under a lock held until its transaction ends, so a number is never
-- visible before a smaller one that is still to commit. Numbers come from a sequence (a rolled-back event leaves a gap, which readers
-- skip), never from max+1, so they never go back.

ALTER TABLE notif.gateway_event ALTER COLUMN seq DROP IDENTITY;

CREATE SEQUENCE notif.gateway_event_seq AS bigint OWNED BY notif.gateway_event.seq;
SELECT setval('notif.gateway_event_seq', coalesce((SELECT max(seq) FROM notif.gateway_event), 0) + 1, false);
REVOKE ALL ON SEQUENCE notif.gateway_event_seq FROM PUBLIC;

CREATE FUNCTION notif.gateway_event_before_insert() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, pg_temp AS $$
BEGIN
  PERFORM pg_advisory_xact_lock(hashtextextended('kite.notif.gateway_event.seq', 0));
  NEW.seq := nextval('notif.gateway_event_seq');
  RETURN NEW;
END
$$;
REVOKE ALL ON FUNCTION notif.gateway_event_before_insert() FROM PUBLIC;

CREATE TRIGGER gateway_event_seq BEFORE INSERT ON notif.gateway_event
  FOR EACH ROW EXECUTE FUNCTION notif.gateway_event_before_insert();

COMMENT ON COLUMN notif.gateway_event.seq IS
  'Given under a transaction lock (trigger gateway_event_seq), so events become visible in this order and relays reading "after N" miss none.';
