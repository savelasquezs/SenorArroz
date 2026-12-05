BEGIN;
SET LOCAL lock_timeout = '5s';
ALTER TABLE bank_reconciliation_run
    ADD COLUMN IF NOT EXISTS completed_stages smallint NOT NULL DEFAULT 0;
COMMIT;
