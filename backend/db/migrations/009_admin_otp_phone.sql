-- Admin OTP recipient is configured after initial protected dashboard access.
ALTER TABLE admin_ip_panel_settings_v1 ADD COLUMN admin_phone TEXT NOT NULL DEFAULT ''
  CHECK (admin_phone = '' OR admin_phone ~ '^\+[1-9][0-9]{7,14}$');
