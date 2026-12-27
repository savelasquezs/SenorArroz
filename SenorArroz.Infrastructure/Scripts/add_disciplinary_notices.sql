BEGIN;
ALTER TABLE disciplinary_case ADD COLUMN IF NOT EXISTS summary text GENERATED ALWAYS AS (left(content #>> '{Facts,0,Story}',96)) STORED;
ALTER TABLE disciplinary_case ADD COLUMN IF NOT EXISTS due_at timestamptz;
UPDATE disciplinary_case SET due_at=(content ->> CASE WHEN state='waiting' THEN 'Deadline' ELSE 'ReviewUntil' END)::timestamptz
WHERE due_at IS NULL AND state IN ('waiting','review','appealed');
CREATE UNIQUE INDEX IF NOT EXISTS ux_discipline_owner ON disciplinary_case(tenant_id,id,user_id);
CREATE UNIQUE INDEX IF NOT EXISTS ux_discipline_document_case ON disciplinary_document(tenant_id,case_id,id);
CREATE TABLE IF NOT EXISTS disciplinary_notice (
    id uuid PRIMARY KEY,
    tenant_id integer NOT NULL,
    case_id uuid NOT NULL,
    document_id uuid NOT NULL,
    user_id integer NOT NULL,
    phone_tag text NOT NULL,
    status text NOT NULL,
    created_at timestamptz NOT NULL,
    expires_at timestamptz NOT NULL,
    next_attempt timestamptz NOT NULL,
    revoked_at timestamptz,
    accessed_at timestamptz,
    message_id text,
    challenge text,
    sent_at timestamptz,
    code_until timestamptz,
    attempts integer NOT NULL,
    sends integer NOT NULL,
    revision uuid NOT NULL,
    FOREIGN KEY (tenant_id,case_id,user_id) REFERENCES disciplinary_case(tenant_id,id,user_id),
    FOREIGN KEY (tenant_id,case_id,document_id) REFERENCES disciplinary_document(tenant_id,case_id,id)
);
CREATE UNIQUE INDEX IF NOT EXISTS ux_discipline_notice ON disciplinary_notice(tenant_id,document_id) WHERE revoked_at IS NULL;
CREATE INDEX IF NOT EXISTS ix_disc_notice_dispatch ON disciplinary_notice(next_attempt) WHERE status IN ('pending','sending') AND revoked_at IS NULL;
CREATE INDEX IF NOT EXISTS ix_disc_notice_inbox ON disciplinary_notice(tenant_id,user_id,created_at DESC);
CREATE INDEX IF NOT EXISTS ix_disc_notice_msg ON disciplinary_notice(tenant_id,message_id) WHERE message_id IS NOT NULL;
ALTER TABLE disciplinary_notice ENABLE ROW LEVEL SECURITY;
ALTER TABLE disciplinary_notice FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS discipline_tenant ON disciplinary_notice;
CREATE POLICY discipline_tenant ON disciplinary_notice USING (tenant_id=app.current_tenant_id()) WITH CHECK (tenant_id=app.current_tenant_id());
DROP POLICY IF EXISTS discipline_lookup ON disciplinary_notice;
CREATE POLICY discipline_lookup ON disciplinary_notice FOR SELECT USING (app.is_system_scope());
DO $$ BEGIN
    IF EXISTS(SELECT FROM pg_roles WHERE rolname='senorarroz_runtime') THEN
        GRANT SELECT, INSERT, UPDATE ON disciplinary_notice TO senorarroz_runtime;
    END IF;
END $$;
COMMIT;
