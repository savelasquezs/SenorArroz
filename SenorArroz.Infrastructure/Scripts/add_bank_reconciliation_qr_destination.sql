BEGIN;
SET LOCAL lock_timeout = '5s';

ALTER TABLE bank_transfer_alert ADD COLUMN IF NOT EXISTS destination_code text;

COMMIT;
