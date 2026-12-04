-- Apply before deploying supplier shortcuts for operational reminders.
BEGIN;
SET LOCAL lock_timeout = '5s';
SET LOCAL statement_timeout = '60s';

CREATE UNIQUE INDEX IF NOT EXISTS ux_supplier_tenant_id_id ON public.supplier(tenant_id, id);
CREATE TABLE IF NOT EXISTS public.operational_reminder_supplier (
    tenant_id integer NOT NULL,
    branch_id integer NOT NULL,
    reminder_id integer NOT NULL,
    supplier_id integer NOT NULL,
    PRIMARY KEY (tenant_id, reminder_id, supplier_id),
    FOREIGN KEY (tenant_id, branch_id, reminder_id)
        REFERENCES public.operational_reminder(tenant_id, branch_id, id) ON DELETE CASCADE,
    FOREIGN KEY (tenant_id, supplier_id)
        REFERENCES public.supplier(tenant_id, id) ON DELETE CASCADE
);
CREATE INDEX IF NOT EXISTS ix_reminder_supplier_tenant ON public.operational_reminder_supplier(tenant_id);
CREATE INDEX IF NOT EXISTS ix_reminder_supplier_supplier ON public.operational_reminder_supplier(tenant_id, supplier_id);
ALTER TABLE public.operational_reminder_supplier ENABLE ROW LEVEL SECURITY;
ALTER TABLE public.operational_reminder_supplier FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_isolation ON public.operational_reminder_supplier;
CREATE POLICY tenant_isolation ON public.operational_reminder_supplier
    USING (tenant_id = app.current_tenant_id() OR app.is_system_scope())
    WITH CHECK (tenant_id = app.current_tenant_id() OR app.is_system_scope());
DO $$ BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'senorarroz_runtime') THEN
        GRANT SELECT, INSERT, DELETE ON public.operational_reminder_supplier TO senorarroz_runtime;
    END IF;
END $$;
COMMIT;
