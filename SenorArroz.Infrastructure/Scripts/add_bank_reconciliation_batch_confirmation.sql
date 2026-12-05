BEGIN;
SET LOCAL lock_timeout = '5s';
ALTER TABLE bank_reconciliation_run
    ADD COLUMN IF NOT EXISTS confirm_requested_by_id integer,
    ADD COLUMN IF NOT EXISTS reprocess_exact boolean NOT NULL DEFAULT false;
COMMIT;
