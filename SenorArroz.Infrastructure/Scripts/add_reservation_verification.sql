BEGIN;
SET LOCAL lock_timeout = '5s';

CREATE TABLE IF NOT EXISTS public.reservation_verification (
    order_id integer PRIMARY KEY,
    tenant_id integer NOT NULL,
    revision bigint NOT NULL DEFAULT 1,
    status text NOT NULL CHECK (status IN (
        'reconfirm', 'awaitingReply', 'reviewSend', 'changesRequested', 'verifiedWhatsApp', 'verifiedPhone'
    )),
    outbound_message_id integer REFERENCES public.whatsapp_message(id) ON DELETE SET NULL,
    responded_at timestamptz,
    verified_by_user_id integer,
    FOREIGN KEY (tenant_id, order_id) REFERENCES public."order"(tenant_id, id) ON DELETE CASCADE
);

CREATE INDEX IF NOT EXISTS ix_reservation_verification_tenant ON public.reservation_verification (tenant_id);
CREATE INDEX IF NOT EXISTS ix_reservation_verification_outbound ON public.reservation_verification (outbound_message_id)
    WHERE outbound_message_id IS NOT NULL;

ALTER TABLE public.reservation_verification ENABLE ROW LEVEL SECURITY;
ALTER TABLE public.reservation_verification FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS reservation_verification_tenant ON public.reservation_verification;
CREATE POLICY reservation_verification_tenant ON public.reservation_verification
    USING (app.is_system_scope() OR tenant_id = app.current_tenant_id())
    WITH CHECK (app.is_system_scope() OR tenant_id = app.current_tenant_id());

CREATE OR REPLACE FUNCTION public.invalidate_reservation_verification(target_tenant integer, target_order integer)
RETURNS void LANGUAGE sql AS $$
    UPDATE public.reservation_verification
    SET revision = revision + 1, status = 'reconfirm', outbound_message_id = NULL,
        responded_at = NULL, verified_by_user_id = NULL
    WHERE tenant_id = target_tenant AND order_id = target_order;
$$;

CREATE OR REPLACE FUNCTION public.invalidate_reservation_order_change() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    PERFORM public.invalidate_reservation_verification(NEW.tenant_id, NEW.id);
    RETURN NEW;
END;
$$;

DROP TRIGGER IF EXISTS trg_reservation_verification_order ON public."order";
CREATE TRIGGER trg_reservation_verification_order
AFTER UPDATE OF branch_id, type, customer_id, address_id, reserved_for, total ON public."order"
FOR EACH ROW WHEN (
    (OLD.branch_id, OLD.type, OLD.customer_id, OLD.address_id, OLD.reserved_for, OLD.total)
        IS DISTINCT FROM
    (NEW.branch_id, NEW.type, NEW.customer_id, NEW.address_id, NEW.reserved_for, NEW.total)
)
EXECUTE FUNCTION public.invalidate_reservation_order_change();

CREATE OR REPLACE FUNCTION public.invalidate_reservation_detail_change() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF TG_OP = 'INSERT' THEN
        PERFORM public.invalidate_reservation_verification(NEW.tenant_id, NEW.order_id);
    ELSIF TG_OP = 'DELETE' THEN
        PERFORM public.invalidate_reservation_verification(OLD.tenant_id, OLD.order_id);
    ELSIF (OLD.order_id, OLD.product_id, OLD.quantity) IS DISTINCT FROM (NEW.order_id, NEW.product_id, NEW.quantity) THEN
        PERFORM public.invalidate_reservation_verification(OLD.tenant_id, OLD.order_id);
        IF OLD.order_id IS DISTINCT FROM NEW.order_id THEN
            PERFORM public.invalidate_reservation_verification(NEW.tenant_id, NEW.order_id);
        END IF;
    END IF;
    RETURN NULL;
END;
$$;

DROP TRIGGER IF EXISTS trg_reservation_verification_detail ON public.order_detail;
CREATE TRIGGER trg_reservation_verification_detail
AFTER INSERT OR UPDATE OF order_id, product_id, quantity OR DELETE ON public.order_detail
FOR EACH ROW EXECUTE FUNCTION public.invalidate_reservation_detail_change();

CREATE OR REPLACE FUNCTION public.invalidate_reservation_address_change() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    UPDATE public.reservation_verification v
    SET revision = v.revision + 1, status = 'reconfirm', outbound_message_id = NULL,
        responded_at = NULL, verified_by_user_id = NULL
    FROM public."order" o
    WHERE o.tenant_id = NEW.tenant_id AND o.address_id = NEW.id
        AND v.tenant_id = o.tenant_id AND v.order_id = o.id
        AND o.status NOT IN ('delivered', 'cancelled');
    RETURN NEW;
END;
$$;

DROP TRIGGER IF EXISTS trg_reservation_verification_address ON public.address;
CREATE TRIGGER trg_reservation_verification_address
AFTER UPDATE OF address, additional_info, neighborhood_id ON public.address
FOR EACH ROW WHEN (
    (OLD.address, OLD.additional_info, OLD.neighborhood_id)
        IS DISTINCT FROM (NEW.address, NEW.additional_info, NEW.neighborhood_id)
)
EXECUTE FUNCTION public.invalidate_reservation_address_change();

DO $$
BEGIN
    IF to_regrole('senorarroz_runtime') IS NOT NULL THEN
        GRANT SELECT, INSERT, UPDATE, DELETE ON public.reservation_verification TO senorarroz_runtime;
    END IF;
END $$;

COMMIT;
