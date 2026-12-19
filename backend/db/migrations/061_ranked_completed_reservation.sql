-- Retire the exact consumed reservation without pretending it was cancelled or returned.
ALTER TABLE ranked_queue_tickets_v1 DROP CONSTRAINT ranked_queue_ticket_reservation_state_v1;
ALTER TABLE ranked_queue_tickets_v1 ADD CONSTRAINT ranked_queue_ticket_reservation_state_v1
  CHECK ((state IN ('reserved','completed') AND reservation_id IS NOT NULL) OR
         (state IN ('queued','cancelled') AND reservation_id IS NULL));
