BEGIN;
CREATE TABLE IF NOT EXISTS delivery_case_access (
    id uuid NOT NULL PRIMARY KEY,
    tenant_id integer NOT NULL,
    incident_id bigint NOT NULL REFERENCES delivery_tracking_incident(id) ON DELETE CASCADE,
    branch_id integer NOT NULL,
    deliveryman_id integer NOT NULL,
    referred_at timestamptz NOT NULL,
    expires_at timestamptz NOT NULL,
    revoked_at timestamptz,
    read_at timestamptz,
    last_access_at timestamptz,
    views integer NOT NULL,
    phone_tag text,
    challenge text,
    code_until timestamptz,
    sent_at timestamptz,
    attempts integer NOT NULL,
    sends integer NOT NULL,
    state text NOT NULL,
    retries integer NOT NULL,
    next_attempt timestamptz NOT NULL,
    message_id text,
    revision uuid NOT NULL
);
CREATE UNIQUE INDEX IF NOT EXISTS ux_case_current ON delivery_case_access(tenant_id,incident_id) WHERE revoked_at IS NULL;
CREATE INDEX IF NOT EXISTS ix_case_inbox ON delivery_case_access(tenant_id,deliveryman_id,referred_at DESC);
CREATE INDEX IF NOT EXISTS ix_case_dispatch ON delivery_case_access(next_attempt) WHERE state IN ('pending','sending') AND revoked_at IS NULL;
CREATE INDEX IF NOT EXISTS ix_case_message ON delivery_case_access(tenant_id,message_id) WHERE message_id IS NOT NULL;
ALTER TABLE delivery_case_access ENABLE ROW LEVEL SECURITY;
ALTER TABLE delivery_case_access FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_select_policy ON delivery_case_access;
CREATE POLICY tenant_select_policy ON delivery_case_access FOR SELECT USING (tenant_id = app.current_tenant_id() OR app.is_system_scope());
DROP POLICY IF EXISTS tenant_insert_policy ON delivery_case_access;
CREATE POLICY tenant_insert_policy ON delivery_case_access FOR INSERT WITH CHECK (tenant_id = app.current_tenant_id() OR app.is_system_scope());
DROP POLICY IF EXISTS tenant_update_policy ON delivery_case_access;
CREATE POLICY tenant_update_policy ON delivery_case_access FOR UPDATE USING (tenant_id = app.current_tenant_id() OR app.is_system_scope()) WITH CHECK (tenant_id = app.current_tenant_id() OR app.is_system_scope());
DROP POLICY IF EXISTS tenant_delete_policy ON delivery_case_access;
CREATE POLICY tenant_delete_policy ON delivery_case_access FOR DELETE USING (tenant_id = app.current_tenant_id() OR app.is_system_scope());
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'senorarroz_runtime') THEN
        GRANT SELECT, INSERT, UPDATE ON delivery_case_access TO senorarroz_runtime;
    END IF;
END $$;
CREATE TABLE IF NOT EXISTS delivery_case_contact (
    tenant_id integer NOT NULL,
    user_id integer NOT NULL,
    phone_tag text NOT NULL,
    verified_at timestamptz,
    challenge text,
    sent_at timestamptz NOT NULL,
    attempts integer NOT NULL,
    sends integer NOT NULL,
    revision uuid NOT NULL,
    PRIMARY KEY (tenant_id,user_id)
);
CREATE INDEX IF NOT EXISTS ix_case_challenges ON delivery_case_access(tenant_id, phone_tag, sent_at) WHERE sent_at IS NOT NULL;
ALTER TABLE delivery_case_contact ENABLE ROW LEVEL SECURITY;
ALTER TABLE delivery_case_contact FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS tenant_select_policy ON delivery_case_contact;
CREATE POLICY tenant_select_policy ON delivery_case_contact FOR SELECT USING (tenant_id = app.current_tenant_id() OR app.is_system_scope());
DROP POLICY IF EXISTS tenant_insert_policy ON delivery_case_contact;
CREATE POLICY tenant_insert_policy ON delivery_case_contact FOR INSERT WITH CHECK (tenant_id = app.current_tenant_id() OR app.is_system_scope());
DROP POLICY IF EXISTS tenant_update_policy ON delivery_case_contact;
CREATE POLICY tenant_update_policy ON delivery_case_contact FOR UPDATE USING (tenant_id = app.current_tenant_id() OR app.is_system_scope()) WITH CHECK (tenant_id = app.current_tenant_id() OR app.is_system_scope());
DROP POLICY IF EXISTS tenant_delete_policy ON delivery_case_contact;
CREATE POLICY tenant_delete_policy ON delivery_case_contact FOR DELETE USING (tenant_id = app.current_tenant_id() OR app.is_system_scope());
DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'senorarroz_runtime') THEN
        GRANT SELECT, INSERT, UPDATE ON delivery_case_contact TO senorarroz_runtime;
    END IF;
END $$;
COMMIT;
