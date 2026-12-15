-- Bind new OTP challenges to their original context while preserving live legacy challenges.
ALTER TABLE phone_challenges_v1
  ADD COLUMN request_session_id UUID,
  ADD COLUMN request_device_id UUID,
  ADD COLUMN anonymous_enrollment BOOLEAN NOT NULL DEFAULT FALSE,
  ADD CONSTRAINT chk_phone_challenge_context_v1 CHECK (
    (purpose='otp-login' OR (request_session_id IS NULL AND request_device_id IS NULL AND NOT anonymous_enrollment))
    AND (NOT anonymous_enrollment OR request_session_id IS NULL)
  );

CREATE INDEX idx_phone_challenges_expiry_v1 ON phone_challenges_v1(expires_at,id);
CREATE INDEX idx_auth_sessions_expiry_v1 ON auth_sessions(expires_at,id);
