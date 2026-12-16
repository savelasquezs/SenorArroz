-- Apply transactionally after the base Data Gateway migration.
-- Read-only expense projections requested by the restaurant owner.
-- No operational rows, credentials, or permissions of other roles are changed.
SET LOCAL lock_timeout = '500ms';
SET LOCAL statement_timeout = '15000ms';

DO $gateway$
DECLARE
  reader oid;
  entry record;
  relation regclass;
  projection text;
  all_columns text;
  manifest constant jsonb := '{"expense":["id","tenant_id","category_id","name","unit","created_at","updated_at"],"expense_header":["id","tenant_id","branch_id","total","vat_amount","created_at","updated_at"],"expense_detail":["id","tenant_id","header_id","expense_id","quantity","amount","total","include_vat","created_at","updated_at"]}'::jsonb;
BEGIN
  SELECT oid INTO reader FROM pg_roles WHERE rolname='senorarroz_db_reader'
    AND rolcanlogin AND NOT (rolsuper OR rolbypassrls OR rolcreaterole OR rolcreatedb OR rolreplication);
  IF reader IS NULL OR EXISTS (SELECT 1 FROM pg_auth_members WHERE member=reader)
    OR EXISTS (SELECT 1 FROM pg_class WHERE relowner=reader)
    OR EXISTS (SELECT 1 FROM pg_namespace WHERE nspowner=reader)
    OR has_schema_privilege(reader,'public','CREATE') OR to_regnamespace('diagnostics') IS NULL THEN
    RAISE EXCEPTION 'Reader or diagnostics schema missing or unsafe';
  END IF;

  FOR entry IN SELECT key,value FROM jsonb_each(manifest) LOOP
    relation := to_regclass(format('public.%I',entry.key));
    IF relation IS NULL OR NOT EXISTS (SELECT 1 FROM pg_class
      WHERE oid=relation AND relkind='r' AND relrowsecurity AND relforcerowsecurity) THEN
      RAISE EXCEPTION 'Missing forced RLS on %',entry.key;
    END IF;
    IF EXISTS (SELECT 1 FROM jsonb_array_elements_text(entry.value) AS x(name)
      WHERE NOT EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid=relation
        AND attnum>0 AND NOT attisdropped AND attname=x.name)) THEN
      RAISE EXCEPTION 'Missing audited column on %',entry.key;
    END IF;
    IF EXISTS (SELECT 1 FROM pg_policies WHERE schemaname='public' AND tablename=entry.key
      AND policyname='db_reader_tenant_guard' AND (permissive<>'RESTRICTIVE' OR cmd<>'SELECT'
        OR qual<>'(tenant_id = 1)' OR roles::text<>'{senorarroz_db_reader}')) THEN
      RAISE EXCEPTION 'Conflicting reader tenant guard on %',entry.key;
    END IF;
    IF NOT EXISTS (SELECT 1 FROM pg_policies WHERE schemaname='public' AND tablename=entry.key
      AND policyname='db_reader_tenant_guard') THEN
      EXECUTE format('CREATE POLICY db_reader_tenant_guard ON %s AS RESTRICTIVE FOR SELECT TO senorarroz_db_reader USING (tenant_id=1)',relation);
    END IF;

    -- Preserve the established column-level reader model; never grant SELECT *.
    EXECUTE format('REVOKE ALL PRIVILEGES ON TABLE %s FROM senorarroz_db_reader',relation);
    SELECT string_agg(format('%I',attname),', ') INTO all_columns FROM pg_attribute
      WHERE attrelid=relation AND attnum>0 AND NOT attisdropped;
    EXECUTE format('REVOKE SELECT (%s), INSERT (%s), UPDATE (%s), REFERENCES (%s) ON %s FROM senorarroz_db_reader',
      all_columns,all_columns,all_columns,all_columns,relation);
    SELECT string_agg(format('%I',name),', ' ORDER BY position) INTO projection
      FROM jsonb_array_elements_text(entry.value) WITH ORDINALITY AS x(name,position);
    EXECUTE format('GRANT SELECT (%s) ON %s TO senorarroz_db_reader',projection,relation);
    IF has_table_privilege(reader,relation,'INSERT,UPDATE,DELETE,TRUNCATE,TRIGGER,REFERENCES')
      OR has_any_column_privilege(reader,relation,'INSERT,UPDATE,REFERENCES')
      OR EXISTS (SELECT 1 FROM pg_attribute WHERE attrelid=relation AND attnum>0 AND NOT attisdropped
        AND NOT (entry.value ? attname::text) AND has_column_privilege(reader,relation,attname,'SELECT')) THEN
      RAISE EXCEPTION 'Unexpected reader privileges remain on %',entry.key;
    END IF;
  END LOOP;
END $gateway$;

CREATE OR REPLACE VIEW diagnostics.expense
WITH (security_invoker=true, security_barrier=true) AS
SELECT id,tenant_id,category_id,name,unit,created_at,updated_at
FROM public.expense
WHERE tenant_id=1 AND tenant_id=NULLIF(current_setting('app.current_tenant_id',true),'')::integer
  AND current_setting('app.system_scope',true) IS DISTINCT FROM 'on';

CREATE OR REPLACE VIEW diagnostics.expense_header
WITH (security_invoker=true, security_barrier=true) AS
SELECT id,tenant_id,branch_id,total,vat_amount,created_at,updated_at
FROM public.expense_header
WHERE tenant_id=1 AND tenant_id=NULLIF(current_setting('app.current_tenant_id',true),'')::integer
  AND current_setting('app.system_scope',true) IS DISTINCT FROM 'on';

-- A line may be added/edited after its invoice date. Filter expense_created_at,
-- not the line's created_at, when selecting an accounting period.
CREATE OR REPLACE VIEW diagnostics.expense_detail
WITH (security_invoker=true, security_barrier=true) AS
SELECT d.id,d.tenant_id,d.header_id,d.expense_id,d.quantity,d.amount,d.total,
  d.include_vat,d.created_at,d.updated_at,h.branch_id,h.created_at AS expense_created_at
FROM public.expense_detail d
JOIN public.expense_header h ON h.id=d.header_id AND h.tenant_id=d.tenant_id
WHERE d.tenant_id=1 AND h.tenant_id=1
  AND d.tenant_id=NULLIF(current_setting('app.current_tenant_id',true),'')::integer
  AND current_setting('app.system_scope',true) IS DISTINCT FROM 'on';

REVOKE ALL ON diagnostics.expense,diagnostics.expense_header,diagnostics.expense_detail
  FROM PUBLIC,senorarroz_db_reader;
GRANT SELECT ON diagnostics.expense,diagnostics.expense_header,diagnostics.expense_detail
  TO senorarroz_db_reader;
