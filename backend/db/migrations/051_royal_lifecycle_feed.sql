-- S08-W06-T05: durable in-app publication of authorized lifecycle notices.
-- No push service, personal data, receipt of viewing or external delivery is implied.
CREATE TABLE royal_content_feed_v1 (
    feed_sequence BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    evidence_id UUID NOT NULL UNIQUE REFERENCES royal_content_notification_outbox_v1(evidence_id),
    published_at TIMESTAMPTZ NOT NULL DEFAULT clock_timestamp()
);
