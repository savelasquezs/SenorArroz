BEGIN;
CREATE TABLE IF NOT EXISTS disciplinary_read (
    tenant_id integer NOT NULL,
    case_id uuid NOT NULL,
    reader_id integer NOT NULL,
    event_key text NOT NULL,
    read_at timestamptz NOT NULL DEFAULT now(),
    PRIMARY KEY (tenant_id,reader_id,case_id,event_key),
    FOREIGN KEY (tenant_id,case_id) REFERENCES disciplinary_case(tenant_id,id),
    FOREIGN KEY (tenant_id,reader_id) REFERENCES public."user"(tenant_id,id)
);
ALTER TABLE disciplinary_read ENABLE ROW LEVEL SECURITY;
ALTER TABLE disciplinary_read FORCE ROW LEVEL SECURITY;
DROP POLICY IF EXISTS discipline_tenant ON disciplinary_read;
CREATE POLICY discipline_tenant ON disciplinary_read USING (tenant_id=app.current_tenant_id()) WITH CHECK (tenant_id=app.current_tenant_id());

CREATE OR REPLACE VIEW disciplinary_alert WITH (security_invoker=true) AS
SELECT c.tenant_id,c.branch_id,c.user_id,c.id AS case_id,c.employee,e.*
FROM disciplinary_case c
CROSS JOIN LATERAL (
    SELECT p->>'Id' AS event_key,p->>'Kind' AS kind,(p->>'At')::timestamptz AS event_at
    FROM jsonb_array_elements(c.content->'Publications') p
    WHERE p->>'Kind' IN ('response','requestVerbal','appeal')
    UNION ALL
    SELECT phase || '-' || extract(epoch FROM c.due_at)::text,phase,c.due_at
    FROM (SELECT CASE WHEN c.due_at<=now() THEN 'expired' ELSE 'due' END AS phase) d
    WHERE c.state IN ('waiting','review','appealed') AND c.due_at<=now()+interval '24 hours'
) e
WHERE c.state NOT IN ('closed','draft');
DO $$ BEGIN
    IF EXISTS(SELECT FROM pg_roles WHERE rolname='senorarroz_runtime') THEN
        GRANT SELECT, INSERT ON disciplinary_read TO senorarroz_runtime;
        GRANT SELECT ON disciplinary_alert TO senorarroz_runtime;
    END IF;
END $$;
COMMIT;
