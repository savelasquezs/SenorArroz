BEGIN;
SET LOCAL lock_timeout = '5s';
ALTER TABLE public.user_device_token
    ADD COLUMN IF NOT EXISTS phone_check_hash varchar(64),
    ADD COLUMN IF NOT EXISTS phone_check_device varchar(64),
    ADD COLUMN IF NOT EXISTS phone_check_until timestamptz;
COMMIT;
