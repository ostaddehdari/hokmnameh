-- Admin-only IPPanel pattern configuration. Ciphertext is encrypted in the API before insertion.
CREATE TABLE admin_ip_panel_settings_v1 (
  id SMALLINT PRIMARY KEY CHECK (id = 1),
  api_key_cipher BYTEA NOT NULL,
  api_key_nonce BYTEA NOT NULL CHECK (octet_length(api_key_nonce) = 12),
  from_number TEXT NOT NULL CHECK (char_length(from_number) BETWEEN 1 AND 32),
  pattern_code TEXT NOT NULL CHECK (char_length(pattern_code) BETWEEN 1 AND 128),
  code_variable TEXT NOT NULL CHECK (char_length(code_variable) BETWEEN 1 AND 64),
  updated_at TIMESTAMPTZ NOT NULL DEFAULT now()
);
