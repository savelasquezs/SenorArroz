BEGIN;
SET LOCAL lock_timeout = '5s';
SET LOCAL app.system_scope = 'on';

CREATE UNIQUE INDEX IF NOT EXISTS ux_whatsapp_conversation_tenant_id
    ON public.whatsapp_conversation(tenant_id, id);

CREATE TABLE IF NOT EXISTS public.whatsapp_product_suggestion_audit (
    tenant_id integer NOT NULL,
    conversation_id integer NOT NULL,
    branch_id integer NOT NULL CHECK (branch_id >= 0),
    suggestion_id varchar(64) NOT NULL,
    message_id integer NOT NULL,
    kind text NOT NULL CHECK (kind IN ('add', 'choices', 'clarify', 'reply')),
    product_id integer,
    choice_group_id integer,
    choice_index integer,
    quantity integer NOT NULL,
    unit_price integer,
    availability text NOT NULL CHECK (availability IN ('available', 'unavailable', 'no_branch', 'not_applicable')),
    generated_at timestamptz NOT NULL DEFAULT now(),
    shown_at timestamptz,
    blocked_at timestamptz,
    added_at timestamptz,
    options_sent_at timestamptz,
    reply_prepared_at timestamptz,
    reply_sent_at timestamptz,
    reply_edited_at timestamptz,
    superseded_at timestamptz,
    PRIMARY KEY (tenant_id, suggestion_id),
    FOREIGN KEY (tenant_id, conversation_id)
        REFERENCES public.whatsapp_conversation(tenant_id, id) ON DELETE CASCADE
);

CREATE INDEX IF NOT EXISTS ix_wa_product_suggestion_audit_source
    ON public.whatsapp_product_suggestion_audit(tenant_id, conversation_id, message_id);
CREATE INDEX IF NOT EXISTS ix_wa_product_suggestion_audit_retention
    ON public.whatsapp_product_suggestion_audit(generated_at);

ALTER TABLE public.whatsapp_product_suggestion_audit ENABLE ROW LEVEL SECURITY;
ALTER TABLE public.whatsapp_product_suggestion_audit FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_access_policy ON public.whatsapp_product_suggestion_audit;
CREATE POLICY tenant_access_policy ON public.whatsapp_product_suggestion_audit
    USING (app.is_system_scope() OR tenant_id = app.current_tenant_id())
    WITH CHECK (app.is_system_scope() OR tenant_id = app.current_tenant_id());

DO $$
BEGIN
    IF to_regrole('senorarroz_runtime') IS NOT NULL THEN
        GRANT SELECT, INSERT, UPDATE ON public.whatsapp_product_suggestion_audit TO senorarroz_runtime;
    END IF;
END $$;

COMMIT;
