BEGIN;
CREATE TABLE IF NOT EXISTS disciplinary_document (
    id uuid PRIMARY KEY,
    tenant_id integer NOT NULL,
    case_id uuid NOT NULL,
    pdf bytea NOT NULL,
    FOREIGN KEY (tenant_id,case_id) REFERENCES disciplinary_case(tenant_id,id)
);
CREATE INDEX IF NOT EXISTS ix_discipline_documents ON disciplinary_document(tenant_id,case_id);
ALTER TABLE disciplinary_document ENABLE ROW LEVEL SECURITY;
ALTER TABLE disciplinary_document FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS discipline_tenant ON disciplinary_document;
CREATE POLICY discipline_tenant ON disciplinary_document USING (tenant_id=app.current_tenant_id()) WITH CHECK (tenant_id=app.current_tenant_id());
DO $$ BEGIN
    IF EXISTS(SELECT FROM pg_roles WHERE rolname='senorarroz_runtime') THEN
        GRANT SELECT, INSERT ON disciplinary_document TO senorarroz_runtime;
        REVOKE UPDATE, DELETE ON disciplinary_document FROM senorarroz_runtime;
    END IF;
END $$;
COMMIT;
