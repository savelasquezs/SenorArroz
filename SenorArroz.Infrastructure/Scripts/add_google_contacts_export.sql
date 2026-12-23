BEGIN;
SET LOCAL lock_timeout = '5s';

CREATE TABLE IF NOT EXISTS public.google_contacts_export (
    tenant_id integer NOT NULL,
    customer_id integer NOT NULL,
    state text NOT NULL CHECK (state IN ('pending', 'created', 'matched', 'retry')),
    attempted_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id, customer_id),
    FOREIGN KEY (tenant_id, customer_id) REFERENCES public.customer(tenant_id, id) ON DELETE CASCADE
);

CREATE TABLE IF NOT EXISTS public.google_contacts_run (
    tenant_id integer NOT NULL REFERENCES public.tenant(id),
    business_date date NOT NULL,
    dry_run boolean NOT NULL,
    completed_at timestamptz NOT NULL DEFAULT now(),
    matched integer NOT NULL,
    candidates integer NOT NULL,
    created integer NOT NULL,
    uncertain integer NOT NULL,
    PRIMARY KEY (tenant_id, business_date, dry_run)
);

DO $$
DECLARE tbl text;
BEGIN
    FOREACH tbl IN ARRAY ARRAY['google_contacts_export','google_contacts_run'] LOOP
        EXECUTE format('ALTER TABLE public.%I ENABLE ROW LEVEL SECURITY', tbl);
        EXECUTE format('ALTER TABLE public.%I FORCE ROW LEVEL SECURITY', tbl);
        EXECUTE format('DROP POLICY IF EXISTS tenant_access_policy ON public.%I', tbl);
        EXECUTE format('CREATE POLICY tenant_access_policy ON public.%I
            USING (app.is_system_scope() OR tenant_id = app.current_tenant_id())
            WITH CHECK (app.is_system_scope() OR tenant_id = app.current_tenant_id())', tbl);
        IF to_regrole('senorarroz_runtime') IS NOT NULL THEN
            EXECUTE format('GRANT SELECT, INSERT, UPDATE ON public.%I TO senorarroz_runtime', tbl);
        END IF;
    END LOOP;
END $$;
COMMIT;
