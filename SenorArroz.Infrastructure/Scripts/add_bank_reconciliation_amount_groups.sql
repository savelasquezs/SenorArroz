BEGIN;
SET LOCAL lock_timeout = '5s';
ALTER TABLE bank_reconciliation_run
    ADD COLUMN IF NOT EXISTS confirm_amount_groups boolean NOT NULL DEFAULT false;
COMMIT;
