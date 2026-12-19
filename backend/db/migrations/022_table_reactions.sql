-- S09-W03: final-table reaction receipts. No scope for free text, bot-generated
-- content, user glyphs, per-recipient messages or in-play delivery.
CREATE TABLE table_reaction_windows_v1 (
    match_id UUID PRIMARY KEY REFERENCES recorded_matches(id) ON DELETE CASCADE,
    terminal_sequence BIGINT NOT NULL CHECK (terminal_sequence > 0),
    terminal_at TIMESTAMPTZ NOT NULL,
    release_at TIMESTAMPTZ NOT NULL,
    expires_at TIMESTAMPTZ NOT NULL,
    policy_revision TEXT NOT NULL CHECK (policy_revision = 'table-reaction-postmatch-v1'),
    CHECK (release_at >= terminal_at + interval '10 seconds' AND
           release_at <= terminal_at + interval '30 seconds'),
    CHECK (expires_at >= release_at + interval '30 seconds' AND
           expires_at <= release_at + interval '120 seconds'),
    FOREIGN KEY (match_id, terminal_sequence) REFERENCES match_events_v1(match_id, sequence)
);

CREATE TABLE table_reaction_seats_v1 (
    match_id UUID NOT NULL REFERENCES table_reaction_windows_v1(match_id) ON DELETE CASCADE,
    seat SMALLINT NOT NULL CHECK (seat BETWEEN 0 AND 3),
    account_id UUID NOT NULL REFERENCES accounts(id),
    may_send BOOLEAN NOT NULL,
    PRIMARY KEY (match_id, seat),
    UNIQUE (match_id, account_id),
    FOREIGN KEY (match_id, seat) REFERENCES match_participants(match_id, seat)
);

CREATE TABLE table_reaction_choices_v1 (
    match_id UUID NOT NULL,
    sender_seat SMALLINT NOT NULL,
    preset_id TEXT NOT NULL CHECK (preset_id IN ('gg','thanks','congrats','applause','handshake')),
    PRIMARY KEY (match_id, sender_seat),
    FOREIGN KEY (match_id, sender_seat) REFERENCES table_reaction_seats_v1(match_id, seat) ON DELETE CASCADE
);

-- A mute is private to this viewer; silence does not emit a table event.
CREATE TABLE table_reaction_mutes_v1 (
    match_id UUID NOT NULL,
    viewer_seat SMALLINT NOT NULL,
    muted_seat SMALLINT NOT NULL,
    PRIMARY KEY(match_id, viewer_seat, muted_seat),
    CHECK (viewer_seat <> muted_seat),
    FOREIGN KEY (match_id, viewer_seat) REFERENCES table_reaction_seats_v1(match_id, seat) ON DELETE CASCADE,
    FOREIGN KEY (match_id, muted_seat) REFERENCES table_reaction_seats_v1(match_id, seat) ON DELETE CASCADE
);

-- Recipient-specific evidence of eligibility for the fixed released batch,
-- not proof that the recipient actually read the associated HTTP response.
CREATE TABLE table_reaction_exposures_v1 (
    match_id UUID NOT NULL,
    viewer_seat SMALLINT NOT NULL,
    sender_seat SMALLINT NOT NULL,
    PRIMARY KEY(match_id, viewer_seat, sender_seat),
    CHECK (viewer_seat <> sender_seat),
    FOREIGN KEY (match_id, viewer_seat) REFERENCES table_reaction_seats_v1(match_id, seat) ON DELETE CASCADE,
    FOREIGN KEY (match_id, sender_seat) REFERENCES table_reaction_choices_v1(match_id, sender_seat) ON DELETE CASCADE
);

CREATE TABLE table_reaction_reports_v1 (
    match_id UUID NOT NULL,
    viewer_seat SMALLINT NOT NULL,
    sender_seat SMALLINT NOT NULL,
    reason TEXT NOT NULL CHECK (reason IN ('harassment','suspected-signaling','other-policy')),
    reported_at TIMESTAMPTZ NOT NULL,
    PRIMARY KEY(match_id, viewer_seat, sender_seat),
    FOREIGN KEY (match_id, viewer_seat, sender_seat)
        REFERENCES table_reaction_exposures_v1(match_id, viewer_seat, sender_seat) ON DELETE CASCADE
);
