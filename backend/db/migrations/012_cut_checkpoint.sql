-- S04-W04: sealed pending cut metadata on the same checkpoint row.
-- Existing checkpoints remain readable; old pending cuts without sealed data fail closed.
ALTER TABLE match_room_checkpoints_v1
    ADD COLUMN sealed_cut_capable BOOLEAN NOT NULL DEFAULT false,
    ADD COLUMN pending_round BIGINT,
    ADD COLUMN pending_commitment CHAR(64),
    ADD COLUMN pending_nonce BYTEA,
    ADD COLUMN pending_ciphertext BYTEA,
    ADD COLUMN pending_tag BYTEA,
    ADD CONSTRAINT ck_pending_cut_sealed_v1 CHECK (
      (pending_round IS NULL AND pending_commitment IS NULL AND pending_nonce IS NULL AND
       pending_ciphertext IS NULL AND pending_tag IS NULL)
      OR (pending_round IS NOT NULL AND pending_round > 0 AND requires_cut AND
          pending_commitment IS NOT NULL AND pending_commitment ~ '^[0-9a-f]{64}$' AND
          pending_nonce IS NOT NULL AND octet_length(pending_nonce)=12 AND
          pending_ciphertext IS NOT NULL AND octet_length(pending_ciphertext)=48 AND
          pending_tag IS NOT NULL AND octet_length(pending_tag)=16));
