BEGIN;
SET LOCAL lock_timeout = '5s';

ALTER TABLE bank_payment_receipt ALTER COLUMN message_id DROP NOT NULL;
ALTER TABLE bank_payment_receipt ALTER COLUMN conversation_id DROP NOT NULL;

COMMIT;
