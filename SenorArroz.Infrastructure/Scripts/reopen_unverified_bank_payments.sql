BEGIN;
SET LOCAL lock_timeout = '5s';

ALTER TABLE bank_payment_receipt
    ADD COLUMN IF NOT EXISTS requires_manual_confirmation boolean NOT NULL DEFAULT false;

CREATE OR REPLACE FUNCTION app.reopen_bank_payment_receipt(payment_tenant integer, payment_id integer)
RETURNS void LANGUAGE sql AS $reopen$
    WITH previous AS (
        SELECT id, tenant_id, bank_payment_id, message_id, alert_id
        FROM bank_payment_receipt
        WHERE tenant_id = payment_tenant AND bank_payment_id = payment_id
        FOR UPDATE
    ), reopened AS (
        UPDATE bank_payment_receipt receipt
        SET status = 'pending', auto_blocked = false, requires_manual_confirmation = true,
            alert_id = NULL, rule = NULL, next_check_at = now()
        FROM previous
        WHERE receipt.id = previous.id
        RETURNING previous.tenant_id, previous.bank_payment_id, previous.message_id, previous.alert_id
    )
    INSERT INTO bank_reconciliation_audit(tenant_id, bank_payment_id, message_id, alert_id, action)
    SELECT tenant_id, bank_payment_id, message_id, alert_id, 'paymentReopened' FROM reopened;
$reopen$;

CREATE OR REPLACE FUNCTION app.invalidate_bank_payment_receipt() RETURNS trigger
LANGUAGE plpgsql AS $trigger$
BEGIN
    IF TG_OP = 'UPDATE' THEN
        IF NEW.amount IS NOT DISTINCT FROM OLD.amount
            AND NEW.bank_id IS NOT DISTINCT FROM OLD.bank_id
            AND NEW.order_id IS NOT DISTINCT FROM OLD.order_id THEN
            IF OLD.is_verified AND NOT NEW.is_verified THEN
                PERFORM app.reopen_bank_payment_receipt(OLD.tenant_id, OLD.id);
                NEW.verified_at := NULL;
            ELSIF NOT OLD.is_verified AND NEW.is_verified THEN
                UPDATE bank_payment_receipt SET requires_manual_confirmation = false
                WHERE tenant_id = OLD.tenant_id AND bank_payment_id = OLD.id AND requires_manual_confirmation;
            END IF;
            RETURN NEW;
        END IF;
    END IF;

    INSERT INTO bank_reconciliation_audit(tenant_id, bank_payment_id, message_id, alert_id, action)
    SELECT tenant_id, bank_payment_id, message_id, alert_id,
        CASE WHEN TG_OP = 'DELETE' THEN 'paymentDeleted' ELSE 'paymentChanged' END
    FROM bank_payment_receipt WHERE tenant_id = OLD.tenant_id AND bank_payment_id = OLD.id;

    IF TG_OP = 'DELETE' THEN
        UPDATE bank_payment_receipt
        SET status = 'paymentDeleted', auto_blocked = true, requires_manual_confirmation = false,
            next_check_at = 'infinity'
        WHERE tenant_id = OLD.tenant_id AND bank_payment_id = OLD.id;
        RETURN OLD;
    END IF;

    UPDATE bank_payment_receipt
    SET status = 'paymentChanged', auto_blocked = true, requires_manual_confirmation = false, next_check_at = now()
    WHERE tenant_id = OLD.tenant_id AND bank_payment_id = OLD.id;

    IF FOUND THEN
        NEW.is_verified := false;
        NEW.verified_at := NULL;
    END IF;
    RETURN NEW;
END
$trigger$;

COMMIT;
