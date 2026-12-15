ALTER TABLE public."user"
    ADD COLUMN IF NOT EXISTS delivery_login_blocked_at_utc timestamptz;
