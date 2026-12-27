BEGIN;
CREATE TABLE IF NOT EXISTS disciplinary_case (
    id uuid PRIMARY KEY,
    tenant_id integer NOT NULL,
    branch_id integer NOT NULL,
    user_id integer NOT NULL,
    employee text NOT NULL,
    state text NOT NULL,
    version bigint NOT NULL,
    updated_at timestamptz NOT NULL,
    content jsonb NOT NULL,
    FOREIGN KEY (tenant_id,user_id) REFERENCES public."user"(tenant_id,id),
    FOREIGN KEY (tenant_id,branch_id) REFERENCES public.branch(tenant_id,id),
    UNIQUE (tenant_id,id)
);
CREATE INDEX IF NOT EXISTS ix_discipline_queue ON disciplinary_case(tenant_id, branch_id, state, updated_at DESC);
CREATE INDEX IF NOT EXISTS ix_discipline_employee ON disciplinary_case(tenant_id, user_id, updated_at DESC);
CREATE TABLE IF NOT EXISTS disciplinary_source (
    tenant_id integer NOT NULL,
    incident_id bigint NOT NULL,
    case_id uuid NOT NULL,
    snapshot jsonb NOT NULL,
    PRIMARY KEY (tenant_id,incident_id),
    FOREIGN KEY (tenant_id,case_id) REFERENCES disciplinary_case(tenant_id,id)
);
CREATE INDEX IF NOT EXISTS ix_discipline_sources ON disciplinary_source(tenant_id,case_id);
DO $$
DECLARE item text;
BEGIN
    FOREACH item IN ARRAY ARRAY['disciplinary_case','disciplinary_source'] LOOP
        EXECUTE format('ALTER TABLE %I ENABLE ROW LEVEL SECURITY',item);
        EXECUTE format('ALTER TABLE %I FORCE ROW LEVEL SECURITY',item);
        EXECUTE format('DROP POLICY IF EXISTS discipline_tenant ON %I',item);
        EXECUTE format('CREATE POLICY discipline_tenant ON %I USING (tenant_id = app.current_tenant_id()) WITH CHECK (tenant_id = app.current_tenant_id())',item);
        IF EXISTS(SELECT FROM pg_roles WHERE rolname='senorarroz_runtime') THEN
            EXECUTE format('GRANT SELECT,INSERT,UPDATE ON %I TO senorarroz_runtime',item);
        END IF;
    END LOOP;
END $$;
COMMIT;
