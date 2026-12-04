-- Production OTP challenges have a distinct purpose from local Development codes.
ALTER TABLE phone_challenges_v1 DROP CONSTRAINT phone_challenges_v1_purpose_check;
ALTER TABLE phone_challenges_v1 ADD CONSTRAINT phone_challenges_v1_purpose_check
  CHECK (purpose IN ('login','upgrade','otp-login'));
CREATE INDEX idx_phone_challenges_otp_quota_v1
  ON phone_challenges_v1(phone_e164,created_at DESC)
  WHERE purpose='otp-login';
