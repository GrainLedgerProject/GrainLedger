SELECT pg_advisory_xact_lock(714928352);

-- =============================================================================
-- 1. Hard cutover: drop legacy Schema-2 policy tables, triggers, and functions
-- =============================================================================
DROP TRIGGER IF EXISTS capture_residue_retired_selection ON grainledger.capture_residue_report_selections;
DROP TRIGGER IF EXISTS capture_residue_retired_group ON grainledger.capture_residue_source_group_versions;

DROP TABLE IF EXISTS grainledger.catalog_residue_rule_retirements CASCADE;
DROP TABLE IF EXISTS grainledger.catalog_residue_policy_setting_versions CASCADE;
DROP TABLE IF EXISTS grainledger.catalog_residue_rule_versions CASCADE;

DROP FUNCTION IF EXISTS grainledger.capture_residue_retirement_guard() CASCADE;
DROP FUNCTION IF EXISTS grainledger.catalog_residue_retirement_guard() CASCADE;
DROP FUNCTION IF EXISTS grainledger.catalog_retire_residue_rule(uuid, uuid, text) CASCADE;
DROP FUNCTION IF EXISTS grainledger.catalog_publish_residue_rule(uuid, jsonb) CASCADE;
DROP FUNCTION IF EXISTS grainledger.catalog_publish_residue_policy_setting(uuid, jsonb) CASCADE;
DROP FUNCTION IF EXISTS grainledger.capture_residue_profile_binding_valid(jsonb, uuid, uuid, uuid) CASCADE;

-- =============================================================================
-- 2. Composable Residue Policy Pack Schema (Layers 1-4)
-- =============================================================================

-- Layer 1: Mass-conservation defaults per commodity
CREATE TABLE grainledger.catalog_residue_mass_default_versions (
    id uuid PRIMARY KEY,
    commodity_id uuid NOT NULL REFERENCES grainledger.catalog_commodities(id),
    version_no integer NOT NULL CHECK (version_no > 0),
    supersedes_id uuid REFERENCES grainledger.catalog_residue_mass_default_versions(id),
    effective_from timestamptz NOT NULL,
    effective_to timestamptz,
    published_by uuid NOT NULL REFERENCES grainledger.identity_users("Id"),
    published_at timestamptz NOT NULL,
    payload jsonb NOT NULL CHECK (jsonb_typeof(payload) = 'object'),
    CHECK (effective_to IS NULL OR effective_to > effective_from),
    UNIQUE (commodity_id, version_no)
);
CREATE UNIQUE INDEX catalog_residue_mass_defaults_supersedes
    ON grainledger.catalog_residue_mass_default_versions(supersedes_id) WHERE supersedes_id IS NOT NULL;
CREATE TRIGGER catalog_residue_mass_defaults_immutable
    BEFORE UPDATE OR DELETE ON grainledger.catalog_residue_mass_default_versions
    FOR EACH ROW EXECUTE FUNCTION grainledger.catalog_residue_immutable();
CREATE TRIGGER catalog_residue_mass_defaults_no_truncate
    BEFORE TRUNCATE ON grainledger.catalog_residue_mass_default_versions
    FOR EACH STATEMENT EXECUTE FUNCTION grainledger.catalog_residue_immutable();

-- Layer 2a: Controlled Analytical Method Catalog (is_active / display_name mutable)
CREATE TABLE grainledger.catalog_analytical_methods (
    id uuid PRIMARY KEY,
    code text NOT NULL UNIQUE CHECK (length(btrim(code)) BETWEEN 1 AND 100 AND code = btrim(code)),
    display_name text NOT NULL CHECK (length(btrim(display_name)) BETWEEN 1 AND 200 AND display_name = btrim(display_name)),
    is_active boolean NOT NULL DEFAULT true,
    created_by uuid REFERENCES grainledger.identity_users("Id"),
    created_at timestamptz NOT NULL DEFAULT clock_timestamp()
);
CREATE UNIQUE INDEX catalog_analytical_methods_upper_code
    ON grainledger.catalog_analytical_methods(UPPER(code));

CREATE FUNCTION grainledger.catalog_analytical_method_guard() RETURNS trigger
    LANGUAGE plpgsql SET search_path TO 'pg_catalog', 'grainledger', 'pg_temp' AS $$
BEGIN
    IF TG_OP = 'DELETE' THEN
        RAISE EXCEPTION 'Analytical methods cannot be deleted' USING ERRCODE = '55000';
    END IF;
    IF (to_jsonb(NEW) - ARRAY['is_active', 'display_name'])
        IS DISTINCT FROM (to_jsonb(OLD) - ARRAY['is_active', 'display_name']) THEN
        RAISE EXCEPTION 'Analytical method identity is immutable' USING ERRCODE = '55000';
    END IF;
    RETURN NEW;
END $$;
REVOKE ALL ON FUNCTION grainledger.catalog_analytical_method_guard() FROM PUBLIC;

CREATE TRIGGER catalog_analytical_methods_guard
    BEFORE UPDATE OR DELETE ON grainledger.catalog_analytical_methods
    FOR EACH ROW EXECUTE FUNCTION grainledger.catalog_analytical_method_guard();
CREATE TRIGGER catalog_analytical_methods_no_truncate
    BEFORE TRUNCATE ON grainledger.catalog_analytical_methods
    FOR EACH STATEMENT EXECUTE FUNCTION grainledger.catalog_residue_immutable();

INSERT INTO grainledger.catalog_analytical_methods(id, code, display_name, is_active, created_by, created_at)
VALUES
    ('8c0d9b6e-2f44-4b2a-9a11-100000000001', 'LC-MS/MS', 'Liquid Chromatography-Tandem Mass Spectrometry', true, NULL, clock_timestamp()),
    ('8c0d9b6e-2f44-4b2a-9a11-100000000002', 'GC-MS/MS', 'Gas Chromatography-Tandem Mass Spectrometry', true, NULL, clock_timestamp()),
    ('8c0d9b6e-2f44-4b2a-9a11-100000000003', 'HPLC-UV', 'High-Performance Liquid Chromatography (UV)', true, NULL, clock_timestamp()),
    ('8c0d9b6e-2f44-4b2a-9a11-100000000004', 'HPLC-FLD', 'High-Performance Liquid Chromatography (Fluorescence)', true, NULL, clock_timestamp()),
    ('8c0d9b6e-2f44-4b2a-9a11-100000000005', 'ICP-MS', 'Inductively Coupled Plasma Mass Spectrometry', true, NULL, clock_timestamp()),
    ('8c0d9b6e-2f44-4b2a-9a11-100000000006', 'GC-ECD', 'Gas Chromatography-Electron Capture Detector', true, NULL, clock_timestamp()),
    ('8c0d9b6e-2f44-4b2a-9a11-100000000007', 'ELISA', 'Enzyme-Linked Immunosorbent Assay', true, NULL, clock_timestamp())
ON CONFLICT (code) DO NOTHING;

-- Layer 2b: Analytical Method Interpretation Policies
CREATE TABLE grainledger.catalog_residue_method_policy_versions (
    id uuid PRIMARY KEY,
    method_id uuid NOT NULL REFERENCES grainledger.catalog_analytical_methods(id),
    version_no integer NOT NULL CHECK (version_no > 0),
    supersedes_id uuid REFERENCES grainledger.catalog_residue_method_policy_versions(id),
    effective_from timestamptz NOT NULL,
    effective_to timestamptz,
    published_by uuid NOT NULL REFERENCES grainledger.identity_users("Id"),
    published_at timestamptz NOT NULL,
    payload jsonb NOT NULL CHECK (jsonb_typeof(payload) = 'object'),
    CHECK (effective_to IS NULL OR effective_to > effective_from),
    UNIQUE (method_id, version_no)
);
CREATE UNIQUE INDEX catalog_residue_method_policies_supersedes
    ON grainledger.catalog_residue_method_policy_versions(supersedes_id) WHERE supersedes_id IS NOT NULL;
CREATE TRIGGER catalog_residue_method_policies_immutable
    BEFORE UPDATE OR DELETE ON grainledger.catalog_residue_method_policy_versions
    FOR EACH ROW EXECUTE FUNCTION grainledger.catalog_residue_immutable();
CREATE TRIGGER catalog_residue_method_policies_no_truncate
    BEFORE TRUNCATE ON grainledger.catalog_residue_method_policy_versions
    FOR EACH STATEMENT EXECUTE FUNCTION grainledger.catalog_residue_immutable();

-- Layer 3: Substance Processing Factor Versions (system or company override)
CREATE TABLE grainledger.catalog_residue_factor_versions (
    id uuid PRIMARY KEY,
    company_id uuid REFERENCES grainledger.identity_organizations("Id"),
    commodity_id uuid NOT NULL REFERENCES grainledger.catalog_commodities(id),
    substance_id uuid NOT NULL REFERENCES grainledger.catalog_active_substances(id),
    version_no integer NOT NULL CHECK (version_no > 0),
    supersedes_id uuid REFERENCES grainledger.catalog_residue_factor_versions(id),
    effective_from timestamptz NOT NULL,
    effective_to timestamptz,
    published_by uuid NOT NULL REFERENCES grainledger.identity_users("Id"),
    published_at timestamptz NOT NULL,
    payload jsonb NOT NULL CHECK (jsonb_typeof(payload) = 'object'),
    CHECK (effective_to IS NULL OR effective_to > effective_from),
    UNIQUE NULLS NOT DISTINCT (company_id, commodity_id, substance_id, version_no)
);
CREATE UNIQUE INDEX catalog_residue_factors_supersedes
    ON grainledger.catalog_residue_factor_versions(supersedes_id) WHERE supersedes_id IS NOT NULL;
CREATE INDEX catalog_residue_factors_substance
    ON grainledger.catalog_residue_factor_versions(substance_id, published_at);
CREATE TRIGGER catalog_residue_factors_immutable
    BEFORE UPDATE OR DELETE ON grainledger.catalog_residue_factor_versions
    FOR EACH ROW EXECUTE FUNCTION grainledger.catalog_residue_immutable();
CREATE TRIGGER catalog_residue_factors_no_truncate
    BEFORE TRUNCATE ON grainledger.catalog_residue_factor_versions
    FOR EACH STATEMENT EXECUTE FUNCTION grainledger.catalog_residue_immutable();

-- Layer 4a: Commodity Policy Packs (Admin-published, formal review envelope)
CREATE TABLE grainledger.catalog_residue_pack_versions (
    id uuid PRIMARY KEY,
    code text NOT NULL CHECK (length(btrim(code)) BETWEEN 1 AND 100 AND code = btrim(code)),
    commodity_id uuid NOT NULL REFERENCES grainledger.catalog_commodities(id),
    version_no integer NOT NULL CHECK (version_no > 0),
    supersedes_id uuid REFERENCES grainledger.catalog_residue_pack_versions(id),
    mass_default_version_id uuid NOT NULL REFERENCES grainledger.catalog_residue_mass_default_versions(id),
    method_policy_version_ids uuid[] NOT NULL DEFAULT '{}',
    factor_version_ids uuid[] NOT NULL DEFAULT '{}',
    effective_from timestamptz NOT NULL,
    effective_to timestamptz,
    published_by uuid NOT NULL REFERENCES grainledger.identity_users("Id"),
    published_at timestamptz NOT NULL,
    payload jsonb NOT NULL CHECK (jsonb_typeof(payload) = 'object'),
    CHECK (effective_to IS NULL OR effective_to > effective_from),
    UNIQUE (code, version_no)
);
CREATE UNIQUE INDEX catalog_residue_packs_supersedes
    ON grainledger.catalog_residue_pack_versions(supersedes_id) WHERE supersedes_id IS NOT NULL;
CREATE TRIGGER catalog_residue_packs_immutable
    BEFORE UPDATE OR DELETE ON grainledger.catalog_residue_pack_versions
    FOR EACH ROW EXECUTE FUNCTION grainledger.catalog_residue_immutable();
CREATE TRIGGER catalog_residue_packs_no_truncate
    BEFORE TRUNCATE ON grainledger.catalog_residue_pack_versions
    FOR EACH STATEMENT EXECUTE FUNCTION grainledger.catalog_residue_immutable();

-- Layer 4b: Company Pack Adoptions (CustomerManager-published, formal review envelope)
CREATE TABLE grainledger.catalog_residue_pack_adoptions (
    id uuid PRIMARY KEY,
    company_id uuid NOT NULL REFERENCES grainledger.identity_organizations("Id"),
    pack_code text NOT NULL CHECK (length(btrim(pack_code)) BETWEEN 1 AND 100 AND pack_code = btrim(pack_code)),
    pack_version_id uuid NOT NULL REFERENCES grainledger.catalog_residue_pack_versions(id),
    version_no integer NOT NULL CHECK (version_no > 0),
    supersedes_id uuid REFERENCES grainledger.catalog_residue_pack_adoptions(id),
    override_factor_version_ids uuid[] NOT NULL DEFAULT '{}',
    effective_from timestamptz NOT NULL,
    effective_to timestamptz,
    published_by uuid NOT NULL REFERENCES grainledger.identity_users("Id"),
    published_at timestamptz NOT NULL,
    payload jsonb NOT NULL CHECK (jsonb_typeof(payload) = 'object'),
    CHECK (effective_to IS NULL OR effective_to > effective_from),
    UNIQUE (company_id, pack_code, version_no)
);
CREATE UNIQUE INDEX catalog_residue_adoptions_supersedes
    ON grainledger.catalog_residue_pack_adoptions(supersedes_id) WHERE supersedes_id IS NOT NULL;
CREATE INDEX catalog_residue_adoptions_company_snapshot
    ON grainledger.catalog_residue_pack_adoptions(company_id, published_at);
CREATE TRIGGER catalog_residue_adoptions_immutable
    BEFORE UPDATE OR DELETE ON grainledger.catalog_residue_pack_adoptions
    FOR EACH ROW EXECUTE FUNCTION grainledger.catalog_residue_immutable();
CREATE TRIGGER catalog_residue_adoptions_no_truncate
    BEFORE TRUNCATE ON grainledger.catalog_residue_pack_adoptions
    FOR EACH STATEMENT EXECUTE FUNCTION grainledger.catalog_residue_immutable();

-- =============================================================================
-- 3. Internal Validation Helpers & Protected Publishers
-- =============================================================================
CREATE FUNCTION grainledger.catalog_validate_residue_lightweight(p jsonb) RETURNS void
    LANGUAGE plpgsql SET search_path TO 'pg_catalog', 'grainledger', 'pg_temp' AS $_$
DECLARE now_at timestamptz := clock_timestamp();
BEGIN
    IF jsonb_typeof(p) IS DISTINCT FROM 'object'
        OR EXISTS(SELECT 1 FROM unnest(ARRAY['Id','EffectiveFrom','PublishedBy','PublishedAt']) k
            WHERE jsonb_typeof(p->k) IS DISTINCT FROM 'string')
        OR p->>'Id' = '00000000-0000-0000-0000-000000000000'
        OR COALESCE(jsonb_typeof(p->'EffectiveTo'), 'null') NOT IN ('null', 'string')
        OR COALESCE(jsonb_typeof(p->'SupersedesId'), 'null') NOT IN ('null', 'string')
        OR COALESCE(jsonb_typeof(p->'EvidenceRef'), 'null') NOT IN ('null', 'string')
        OR COALESCE(jsonb_typeof(p->'Note'), 'null') NOT IN ('null', 'string')
        OR (p->>'EvidenceRef' IS NOT NULL AND length(p->>'EvidenceRef') > 4000)
        OR (p->>'Note' IS NOT NULL AND length(p->>'Note') > 4000)
        OR EXISTS(SELECT 1 FROM unnest(ARRAY['Id','PublishedBy','SupersedesId','CompanyId','SubstanceId','CommodityId','MethodId']) k
            WHERE p->>k IS NOT NULL AND (jsonb_typeof(p->k) IS DISTINCT FROM 'string'
                OR p->>k !~ '^[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}$'))
    THEN RAISE EXCEPTION 'Incomplete residue building block metadata' USING ERRCODE = '22023'; END IF;
    IF EXISTS(SELECT 1 FROM unnest(ARRAY['EffectiveFrom','EffectiveTo','PublishedAt']) k
        WHERE p->>k IS NOT NULL AND p->>k !~
            '^[0-9]{4}-(0[1-9]|1[0-2])-(0[1-9]|[12][0-9]|3[01])T([01][0-9]|2[0-3]):[0-5][0-9]:[0-5][0-9](\.[0-9]{1,7})?(Z|[+-](0[0-9]|1[0-3]):[0-5][0-9]|[+-]14:00)$')
    THEN RAISE EXCEPTION 'Residue dates require JSON ISO DateTimeOffset syntax' USING ERRCODE = '22023'; END IF;
    IF EXISTS(SELECT 1 FROM unnest(ARRAY['EffectiveFrom','EffectiveTo','PublishedAt']) k
        WHERE p->>k IS NOT NULL AND ((p->>k)::timestamptz < '0001-01-01 00:00:00+00'::timestamptz
            OR (p->>k)::timestamptz >= '10000-01-01 00:00:00+00'::timestamptz))
    THEN RAISE EXCEPTION 'Residue dates exceed DateTimeOffset range' USING ERRCODE = '22023'; END IF;
    IF NOT isfinite((p->>'EffectiveFrom')::timestamptz)
        OR (p->>'EffectiveFrom')::timestamptz = '0001-01-01 00:00:00+00'::timestamptz
        OR (p->>'EffectiveTo') IS NOT NULL AND (NOT isfinite((p->>'EffectiveTo')::timestamptz)
            OR (p->>'EffectiveTo')::timestamptz <= (p->>'EffectiveFrom')::timestamptz)
        OR NOT isfinite((p->>'PublishedAt')::timestamptz)
        OR (p->>'PublishedAt')::timestamptz = '0001-01-01 00:00:00+00'::timestamptz
        OR (p->>'PublishedAt')::timestamptz > now_at
    THEN RAISE EXCEPTION 'Invalid residue building block dates' USING ERRCODE = '22023'; END IF;
END $_$;
REVOKE ALL ON FUNCTION grainledger.catalog_validate_residue_lightweight(jsonb) FROM PUBLIC;

CREATE FUNCTION grainledger.catalog_validate_residue_steps(steps jsonb, allowed_processes text[], require_unit_factor boolean) RETURNS void
    LANGUAGE plpgsql SET search_path TO 'pg_catalog', 'grainledger', 'pg_temp' AS $_$
DECLARE item jsonb;
BEGIN
    IF jsonb_typeof(steps) IS DISTINCT FROM 'array' THEN
        RAISE EXCEPTION 'Steps must be an array' USING ERRCODE = '22023';
    END IF;
    FOR item IN SELECT value FROM jsonb_array_elements(steps) LOOP
        IF jsonb_typeof(item) IS DISTINCT FROM 'object'
            OR EXISTS(SELECT 1 FROM jsonb_object_keys(item) k WHERE k <> ALL(ARRAY['Id','Process','InputStage','OutputStage','OutputFraction','Conditions','FactorLower','FactorUpper','FactorSemantics','AnchorStage','HomogeneousMixing']))
            OR COALESCE(item->>'Id','') !~ '^[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}$'
            OR item->>'Id' = '00000000-0000-0000-0000-000000000000'
            OR EXISTS(SELECT 1 FROM unnest(ARRAY['Process','InputStage','OutputStage','OutputFraction','Conditions','FactorLower','FactorUpper','FactorSemantics']) k
                WHERE jsonb_typeof(item->k) IS DISTINCT FROM 'string' OR length(btrim(item->>k)) = 0)
            OR item->>'Process' <> ALL(allowed_processes)
            OR item->>'FactorLower' !~ '^[0-9]{1,24}(\.[0-9]{1,18})?$'
            OR item->>'FactorUpper' !~ '^[0-9]{1,24}(\.[0-9]{1,18})?$'
            OR jsonb_typeof(item->'HomogeneousMixing') IS DISTINCT FROM 'boolean'
            OR item->>'FactorSemantics' NOT IN ('STEP_CONCENTRATION', 'CUMULATIVE_CONCENTRATION')
            OR item->>'FactorSemantics' = 'STEP_CONCENTRATION' AND item->>'AnchorStage' IS NOT NULL
            OR item->>'FactorSemantics' = 'CUMULATIVE_CONCENTRATION' AND COALESCE(item->>'AnchorStage','') NOT IN ('RAW_PADDY','DRIED_PADDY','HEAD_RICE','BROKEN_RICE','BRAN','HUSK','BLENDED_RICE','BAGGED_RICE')
        THEN RAISE EXCEPTION 'Invalid residue process entry' USING ERRCODE = '22023'; END IF;
        IF require_unit_factor AND ((item->>'FactorLower')::numeric <> 1 OR (item->>'FactorUpper')::numeric <> 1 OR item->>'FactorSemantics' <> 'STEP_CONCENTRATION') THEN
            RAISE EXCEPTION 'Mass-conservation defaults require unit concentration factor 1' USING ERRCODE = '22023';
        END IF;
        IF (item->>'FactorLower')::numeric > (item->>'FactorUpper')::numeric OR NOT (
            item->>'Process' = 'DRYING' AND item->>'InputStage' = 'RAW_PADDY' AND item->>'OutputStage' = 'DRIED_PADDY' AND item->>'OutputFraction' = 'DRIED_PADDY'
            OR item->>'Process' = 'MILLING' AND item->>'InputStage' = 'DRIED_PADDY' AND item->>'OutputStage' = item->>'OutputFraction' AND item->>'OutputStage' IN ('HEAD_RICE','BROKEN_RICE','BRAN','HUSK')
            OR item->>'Process' = 'BLENDING' AND item->>'InputStage' IN ('HEAD_RICE','BROKEN_RICE','BLENDED_RICE') AND item->>'OutputStage' = 'BLENDED_RICE' AND item->>'OutputFraction' = 'BLENDED_RICE'
            OR item->>'Process' = 'BAGGING' AND item->>'InputStage' IN ('HEAD_RICE','BROKEN_RICE','BLENDED_RICE') AND item->>'OutputStage' = 'BAGGED_RICE' AND item->>'OutputFraction' = item->>'InputStage'
            OR item->>'Process' IN ('MERGE','CUSTODY_INGRESS','CUSTODY_WITHDRAW') AND item->>'InputStage' = item->>'OutputStage' AND
                (item->>'InputStage' IN ('RAW_PADDY','DRIED_PADDY','HEAD_RICE','BROKEN_RICE','BRAN','HUSK','BLENDED_RICE') AND item->>'OutputFraction' = item->>'InputStage'
                 OR item->>'InputStage' = 'BAGGED_RICE' AND item->>'OutputFraction' IN ('HEAD_RICE','BROKEN_RICE','BLENDED_RICE')))
        THEN RAISE EXCEPTION 'Invalid residue process path or interval' USING ERRCODE = '22023'; END IF;
        IF item->>'FactorSemantics' = 'CUMULATIVE_CONCENTRATION' AND NOT (
            item->>'AnchorStage' = 'RAW_PADDY'
            OR item->>'AnchorStage' = 'DRIED_PADDY' AND item->>'InputStage' <> 'RAW_PADDY'
            OR item->>'AnchorStage' IN ('HEAD_RICE','BROKEN_RICE') AND
                (item->>'AnchorStage' = item->>'InputStage' OR item->>'InputStage' IN ('BLENDED_RICE','BAGGED_RICE'))
            OR item->>'AnchorStage' IN ('BRAN','HUSK','BAGGED_RICE') AND item->>'AnchorStage' = item->>'InputStage'
            OR item->>'AnchorStage' = 'BLENDED_RICE' AND item->>'InputStage' IN ('BLENDED_RICE','BAGGED_RICE'))
        THEN RAISE EXCEPTION 'Unsupported cumulative anchor' USING ERRCODE = '22023'; END IF;
    END LOOP;
    IF EXISTS(SELECT 1 FROM jsonb_array_elements(steps) x GROUP BY (x->>'Id')::uuid HAVING count(*) > 1)
        OR EXISTS(SELECT 1 FROM jsonb_array_elements(steps) WITH ORDINALITY x(v, n)
            JOIN jsonb_array_elements(steps) WITH ORDINALITY y(v, n) ON x.n < y.n
            AND x.v->>'Process' = y.v->>'Process' AND x.v->>'InputStage' = y.v->>'InputStage'
            AND x.v->>'OutputStage' = y.v->>'OutputStage' AND x.v->>'OutputFraction' = y.v->>'OutputFraction'
            AND (x.v->>'Conditions' = y.v->>'Conditions' OR x.v->>'Conditions' = 'UNCONDITIONAL' OR y.v->>'Conditions' = 'UNCONDITIONAL'))
    THEN RAISE EXCEPTION 'Duplicate or overlapping residue process entry' USING ERRCODE = '22023'; END IF;
END $_$;
REVOKE ALL ON FUNCTION grainledger.catalog_validate_residue_steps(jsonb, text[], boolean) FROM PUBLIC;

-- Create Controlled Analytical Method
CREATE FUNCTION grainledger.catalog_create_analytical_method(a uuid, p jsonb) RETURNS void
    LANGUAGE plpgsql SECURITY DEFINER SET search_path TO 'pg_catalog', 'grainledger', 'pg_temp' AS $$
BEGIN
    PERFORM pg_advisory_xact_lock(714928352);
    IF NOT EXISTS(SELECT 1 FROM grainledger.identity_users u JOIN grainledger.identity_organizations o ON o."Id" = u."OrganizationId"
        WHERE u."Id" = a AND u."IsActive" AND u."Role" = 'Administrator' AND o."Kind" = 'Mill') THEN
        RAISE EXCEPTION 'Analytical method creation denied' USING ERRCODE = '42501';
    END IF;
    IF jsonb_typeof(p) IS DISTINCT FROM 'object'
        OR EXISTS(SELECT 1 FROM jsonb_object_keys(p) k WHERE k <> ALL(ARRAY['Id','Code','DisplayName','IsActive','CreatedBy','CreatedAt']))
        OR COALESCE(p->>'Id','') !~ '^[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}$'
        OR p->>'Id' = '00000000-0000-0000-0000-000000000000'
        OR jsonb_typeof(p->'Code') IS DISTINCT FROM 'string' OR length(btrim(p->>'Code')) NOT BETWEEN 1 AND 100 OR p->>'Code' <> btrim(p->>'Code')
        OR jsonb_typeof(p->'DisplayName') IS DISTINCT FROM 'string' OR length(btrim(p->>'DisplayName')) NOT BETWEEN 1 AND 200 OR p->>'DisplayName' <> btrim(p->>'DisplayName')
        OR jsonb_typeof(p->'IsActive') IS DISTINCT FROM 'boolean'
        OR (p->>'CreatedBy')::uuid IS DISTINCT FROM a
    THEN RAISE EXCEPTION 'Invalid analytical method payload' USING ERRCODE = '22023'; END IF;
    INSERT INTO grainledger.catalog_analytical_methods(id, code, display_name, is_active, created_by, created_at)
    VALUES((p->>'Id')::uuid, p->>'Code', p->>'DisplayName', (p->>'IsActive')::boolean, a, COALESCE((p->>'CreatedAt')::timestamptz, clock_timestamp()));
END $$;
REVOKE ALL ON FUNCTION grainledger.catalog_create_analytical_method(uuid, jsonb) FROM PUBLIC;

-- Toggle Analytical Method Active Status
CREATE FUNCTION grainledger.catalog_set_analytical_method_status(a uuid, method_id uuid, active boolean) RETURNS void
    LANGUAGE plpgsql SECURITY DEFINER SET search_path TO 'pg_catalog', 'grainledger', 'pg_temp' AS $$
BEGIN
    PERFORM pg_advisory_xact_lock(714928352);
    IF NOT EXISTS(SELECT 1 FROM grainledger.identity_users u JOIN grainledger.identity_organizations o ON o."Id" = u."OrganizationId"
        WHERE u."Id" = a AND u."IsActive" AND u."Role" = 'Administrator' AND o."Kind" = 'Mill') THEN
        RAISE EXCEPTION 'Analytical method status update denied' USING ERRCODE = '42501';
    END IF;
    UPDATE grainledger.catalog_analytical_methods SET is_active = active WHERE id = method_id;
    IF NOT FOUND THEN
        RAISE EXCEPTION 'Analytical method not found' USING ERRCODE = 'P0002';
    END IF;
END $$;
REVOKE ALL ON FUNCTION grainledger.catalog_set_analytical_method_status(uuid, uuid, boolean) FROM PUBLIC;

-- Layer 1 Publisher: Mass-Conservation Defaults
CREATE FUNCTION grainledger.catalog_publish_residue_mass_default(a uuid, p jsonb) RETURNS void
    LANGUAGE plpgsql SECURITY DEFINER SET search_path TO 'pg_catalog', 'grainledger', 'pg_temp' AS $$
DECLARE previous grainledger.catalog_residue_mass_default_versions%ROWTYPE;
BEGIN
    PERFORM pg_advisory_xact_lock(714928352);
    IF NOT EXISTS(SELECT 1 FROM grainledger.identity_users u JOIN grainledger.identity_organizations o ON o."Id" = u."OrganizationId"
        WHERE u."Id" = a AND u."IsActive" AND u."Role" = 'Administrator' AND o."Kind" = 'Mill') THEN
        RAISE EXCEPTION 'Residue mass default publication denied' USING ERRCODE = '42501';
    END IF;
    PERFORM grainledger.catalog_validate_residue_lightweight(p);
    IF (p->>'PublishedBy')::uuid IS DISTINCT FROM a
        OR EXISTS(SELECT 1 FROM jsonb_object_keys(p) k WHERE k <> ALL(ARRAY['Id','CommodityId','VersionNo','SupersedesId','Steps','EffectiveFrom','EffectiveTo','EvidenceRef','Note','PublishedBy','PublishedAt']))
        OR jsonb_typeof(p->'CommodityId') IS DISTINCT FROM 'string'
        OR jsonb_typeof(p->'VersionNo') IS DISTINCT FROM 'number' OR p->>'VersionNo' !~ '^[0-9]+$' OR (p->>'VersionNo')::int < 1
        OR jsonb_typeof(p->'Steps') IS DISTINCT FROM 'array' OR jsonb_array_length(p->'Steps') = 0
        OR NOT EXISTS(SELECT 1 FROM grainledger.catalog_commodities WHERE id = (p->>'CommodityId')::uuid)
    THEN RAISE EXCEPTION 'Invalid mass-conservation defaults payload' USING ERRCODE = '22023'; END IF;
    PERFORM grainledger.catalog_validate_residue_steps(p->'Steps', ARRAY['BLENDING','BAGGING','MERGE','CUSTODY_INGRESS','CUSTODY_WITHDRAW'], true);
    IF EXISTS(SELECT 1 FROM grainledger.catalog_residue_mass_default_versions
        WHERE commodity_id = (p->>'CommodityId')::uuid AND version_no >= (p->>'VersionNo')::int) THEN
        RAISE EXCEPTION 'Mass default version must advance' USING ERRCODE = '23505';
    END IF;
    IF p->>'SupersedesId' IS NOT NULL THEN
        SELECT * INTO previous FROM grainledger.catalog_residue_mass_default_versions WHERE id = (p->>'SupersedesId')::uuid;
        IF previous.id IS NULL OR previous.commodity_id IS DISTINCT FROM (p->>'CommodityId')::uuid
            OR EXISTS(SELECT 1 FROM grainledger.catalog_residue_mass_default_versions WHERE supersedes_id = (p->>'SupersedesId')::uuid) THEN
            RAISE EXCEPTION 'Invalid mass default supersession' USING ERRCODE = '23505';
        END IF;
    END IF;
    INSERT INTO grainledger.catalog_residue_mass_default_versions(id, commodity_id, version_no, supersedes_id, effective_from, effective_to, published_by, published_at, payload)
    VALUES((p->>'Id')::uuid, (p->>'CommodityId')::uuid, (p->>'VersionNo')::int, (p->>'SupersedesId')::uuid,
        (p->>'EffectiveFrom')::timestamptz, (p->>'EffectiveTo')::timestamptz, a, (p->>'PublishedAt')::timestamptz, p);
END $$;
REVOKE ALL ON FUNCTION grainledger.catalog_publish_residue_mass_default(uuid, jsonb) FROM PUBLIC;

-- Layer 2b Publisher: Analytical Method Interpretation Policy
CREATE FUNCTION grainledger.catalog_publish_residue_method_policy(a uuid, p jsonb) RETURNS void
    LANGUAGE plpgsql SECURITY DEFINER SET search_path TO 'pg_catalog', 'grainledger', 'pg_temp' AS $$
DECLARE previous grainledger.catalog_residue_method_policy_versions%ROWTYPE; method_row grainledger.catalog_analytical_methods%ROWTYPE;
BEGIN
    PERFORM pg_advisory_xact_lock(714928352);
    IF NOT EXISTS(SELECT 1 FROM grainledger.identity_users u JOIN grainledger.identity_organizations o ON o."Id" = u."OrganizationId"
        WHERE u."Id" = a AND u."IsActive" AND u."Role" = 'Administrator' AND o."Kind" = 'Mill') THEN
        RAISE EXCEPTION 'Residue method policy publication denied' USING ERRCODE = '42501';
    END IF;
    PERFORM grainledger.catalog_validate_residue_lightweight(p);
    IF (p->>'PublishedBy')::uuid IS DISTINCT FROM a
        OR EXISTS(SELECT 1 FROM jsonb_object_keys(p) k WHERE k <> ALL(ARRAY['Id','MethodId','MethodCode','VersionNo','SupersedesId','NumericInterpretationKind','RelativeUncertaintyPercent','RelativeUncertaintyAtZero','BelowLimit','NdThresholdKind','EffectiveFrom','EffectiveTo','EvidenceRef','Note','PublishedBy','PublishedAt']))
        OR jsonb_typeof(p->'MethodId') IS DISTINCT FROM 'string'
        OR jsonb_typeof(p->'MethodCode') IS DISTINCT FROM 'string'
        OR jsonb_typeof(p->'VersionNo') IS DISTINCT FROM 'number' OR p->>'VersionNo' !~ '^[0-9]+$' OR (p->>'VersionNo')::int < 1
        OR COALESCE(jsonb_typeof(p->'NumericInterpretationKind'), 'null') NOT IN ('null', 'string')
        OR (p->>'NumericInterpretationKind' IS NOT NULL AND p->>'NumericInterpretationKind' NOT IN ('NUMERIC_ABSOLUTE_UNCERTAINTY', 'NUMERIC_RELATIVE_UNCERTAINTY'))
        OR COALESCE(jsonb_typeof(p->'NdThresholdKind'), 'null') NOT IN ('null', 'string')
        OR (p->>'NdThresholdKind' IS NOT NULL AND p->>'NdThresholdKind' NOT IN ('REPORTING_THRESHOLD', 'LOD', 'LOQ'))
        OR jsonb_typeof(p->'BelowLimit') IS DISTINCT FROM 'boolean'
        OR jsonb_typeof(p->'RelativeUncertaintyAtZero') IS DISTINCT FROM 'boolean'
        OR (p->>'NumericInterpretationKind' IS NULL AND NOT (p->>'BelowLimit')::boolean AND p->>'NdThresholdKind' IS NULL)
        OR (p->>'NumericInterpretationKind' = 'NUMERIC_RELATIVE_UNCERTAINTY' AND
            (jsonb_typeof(p->'RelativeUncertaintyPercent') IS DISTINCT FROM 'string' OR p->>'RelativeUncertaintyPercent' !~ '^[0-9]{1,24}(\.[0-9]{1,18})?$'))
        OR (p->>'NumericInterpretationKind' IS DISTINCT FROM 'NUMERIC_RELATIVE_UNCERTAINTY'
            AND (p->>'RelativeUncertaintyPercent' IS NOT NULL OR (p->>'RelativeUncertaintyAtZero')::boolean))
    THEN RAISE EXCEPTION 'Invalid analytical method policy payload' USING ERRCODE = '22023'; END IF;
    SELECT * INTO method_row FROM grainledger.catalog_analytical_methods WHERE id = (p->>'MethodId')::uuid;
    IF method_row.id IS NULL OR NOT method_row.is_active OR method_row.code IS DISTINCT FROM p->>'MethodCode' THEN
        RAISE EXCEPTION 'Active analytical method matching code is required' USING ERRCODE = '22023';
    END IF;
    IF EXISTS(SELECT 1 FROM grainledger.catalog_residue_method_policy_versions
        WHERE method_id = method_row.id AND version_no >= (p->>'VersionNo')::int) THEN
        RAISE EXCEPTION 'Method policy version must advance' USING ERRCODE = '23505';
    END IF;
    IF p->>'SupersedesId' IS NOT NULL THEN
        SELECT * INTO previous FROM grainledger.catalog_residue_method_policy_versions WHERE id = (p->>'SupersedesId')::uuid;
        IF previous.id IS NULL OR previous.method_id IS DISTINCT FROM method_row.id
            OR EXISTS(SELECT 1 FROM grainledger.catalog_residue_method_policy_versions WHERE supersedes_id = (p->>'SupersedesId')::uuid) THEN
            RAISE EXCEPTION 'Invalid method policy supersession' USING ERRCODE = '23505';
        END IF;
    END IF;
    INSERT INTO grainledger.catalog_residue_method_policy_versions(id, method_id, version_no, supersedes_id, effective_from, effective_to, published_by, published_at, payload)
    VALUES((p->>'Id')::uuid, method_row.id, (p->>'VersionNo')::int, (p->>'SupersedesId')::uuid,
        (p->>'EffectiveFrom')::timestamptz, (p->>'EffectiveTo')::timestamptz, a, (p->>'PublishedAt')::timestamptz, p);
END $$;
REVOKE ALL ON FUNCTION grainledger.catalog_publish_residue_method_policy(uuid, jsonb) FROM PUBLIC;

-- Layer 3 Publisher: System Substance Factor or Company Factor Override
CREATE FUNCTION grainledger.catalog_publish_residue_factor(a uuid, p jsonb) RETURNS void
    LANGUAGE plpgsql SECURITY DEFINER SET search_path TO 'pg_catalog', 'grainledger', 'pg_temp' AS $$
DECLARE previous grainledger.catalog_residue_factor_versions%ROWTYPE; company uuid;
BEGIN
    PERFORM pg_advisory_xact_lock(714928352);
    IF jsonb_typeof(p) IS DISTINCT FROM 'object' OR COALESCE(jsonb_typeof(p->'CompanyId'), 'null') NOT IN ('null', 'string') THEN
        RAISE EXCEPTION 'Invalid residue factor scope' USING ERRCODE = '22023';
    END IF;
    company := (p->>'CompanyId')::uuid;
    IF NOT EXISTS(SELECT 1 FROM grainledger.identity_users u JOIN grainledger.identity_organizations o ON o."Id" = u."OrganizationId"
        WHERE u."Id" = a AND u."IsActive" AND
        (company IS NULL AND u."Role" = 'Administrator' AND o."Kind" = 'Mill'
         OR company IS NOT NULL AND u."Role" = 'CustomerManager' AND o."Kind" = 'Customer' AND o."Id" = company)) THEN
        RAISE EXCEPTION 'Residue factor publication denied' USING ERRCODE = '42501';
    END IF;
    IF company IS NOT NULL THEN
        PERFORM grainledger.catalog_validate_residue_policy_review(p);
    ELSE
        PERFORM grainledger.catalog_validate_residue_lightweight(p);
    END IF;
    IF (p->>'PublishedBy')::uuid IS DISTINCT FROM a
        OR p->'AsReceivedConfirmed' IS DISTINCT FROM 'true'::jsonb
        OR EXISTS(SELECT 1 FROM jsonb_object_keys(p) k WHERE k <> ALL(ARRAY[
            'Id','CompanyId','CommodityId','SubstanceId','VersionNo','SupersedesId','ResidueDefinition','Unit','DecimalPlaces',
            'Steps','MassOverrides','AsReceivedConfirmed','EffectiveFrom','EffectiveTo','EvidenceRef','Note',
            'ApplicabilityStatement','ReviewedBy','ReviewAuthority','ReviewedAt','PublishedBy','PublishedAt']))
        OR EXISTS(SELECT 1 FROM unnest(ARRAY['CommodityId','SubstanceId','ResidueDefinition','Unit']) k
            WHERE jsonb_typeof(p->k) IS DISTINCT FROM 'string' OR length(btrim(p->>k)) = 0)
        OR p->>'Unit' IS DISTINCT FROM 'mg/kg'
        OR jsonb_typeof(p->'VersionNo') IS DISTINCT FROM 'number' OR p->>'VersionNo' !~ '^[0-9]+$' OR (p->>'VersionNo')::int < 1
        OR jsonb_typeof(p->'DecimalPlaces') IS DISTINCT FROM 'number' OR p->>'DecimalPlaces' !~ '^[0-9]+$' OR (p->>'DecimalPlaces')::int NOT BETWEEN 0 AND 18
        OR jsonb_typeof(p->'Steps') IS DISTINCT FROM 'array'
        OR jsonb_typeof(p->'MassOverrides') IS DISTINCT FROM 'array'
        OR jsonb_array_length(p->'Steps') + jsonb_array_length(p->'MassOverrides') = 0
        OR NOT EXISTS(SELECT 1 FROM grainledger.catalog_active_substances WHERE id = (p->>'SubstanceId')::uuid)
        OR NOT EXISTS(SELECT 1 FROM grainledger.catalog_commodities WHERE id = (p->>'CommodityId')::uuid)
    THEN RAISE EXCEPTION 'Invalid residue factor payload' USING ERRCODE = '22023'; END IF;
    PERFORM grainledger.catalog_validate_residue_steps(p->'Steps', ARRAY['DRYING','MILLING'], false);
    PERFORM grainledger.catalog_validate_residue_steps(p->'MassOverrides', ARRAY['BLENDING','BAGGING','MERGE','CUSTODY_INGRESS','CUSTODY_WITHDRAW'], false);
    IF EXISTS(SELECT 1 FROM jsonb_array_elements(p->'Steps') s JOIN jsonb_array_elements(p->'MassOverrides') m ON (s->>'Id')::uuid = (m->>'Id')::uuid) THEN
        RAISE EXCEPTION 'Step IDs must be unique across chemical steps and mass overrides' USING ERRCODE = '22023';
    END IF;
    IF EXISTS(SELECT 1 FROM grainledger.catalog_residue_factor_versions
        WHERE company_id IS NOT DISTINCT FROM company AND commodity_id = (p->>'CommodityId')::uuid
          AND substance_id = (p->>'SubstanceId')::uuid AND version_no >= (p->>'VersionNo')::int) THEN
        RAISE EXCEPTION 'Residue factor version must advance' USING ERRCODE = '23505';
    END IF;
    IF p->>'SupersedesId' IS NOT NULL THEN
        SELECT * INTO previous FROM grainledger.catalog_residue_factor_versions WHERE id = (p->>'SupersedesId')::uuid;
        IF previous.id IS NULL OR previous.company_id IS DISTINCT FROM company
            OR previous.commodity_id IS DISTINCT FROM (p->>'CommodityId')::uuid
            OR previous.substance_id IS DISTINCT FROM (p->>'SubstanceId')::uuid
            OR EXISTS(SELECT 1 FROM grainledger.catalog_residue_factor_versions WHERE supersedes_id = (p->>'SupersedesId')::uuid) THEN
            RAISE EXCEPTION 'Invalid residue factor supersession' USING ERRCODE = '23505';
        END IF;
    END IF;
    INSERT INTO grainledger.catalog_residue_factor_versions(id, company_id, commodity_id, substance_id, version_no, supersedes_id, effective_from, effective_to, published_by, published_at, payload)
    VALUES((p->>'Id')::uuid, company, (p->>'CommodityId')::uuid, (p->>'SubstanceId')::uuid, (p->>'VersionNo')::int,
        (p->>'SupersedesId')::uuid, (p->>'EffectiveFrom')::timestamptz, (p->>'EffectiveTo')::timestamptz,
        a, (p->>'PublishedAt')::timestamptz, p);
END $$;
REVOKE ALL ON FUNCTION grainledger.catalog_publish_residue_factor(uuid, jsonb) FROM PUBLIC;

-- Layer 4a Publisher: Commodity Policy Pack
CREATE FUNCTION grainledger.catalog_publish_residue_pack(a uuid, p jsonb) RETURNS void
    LANGUAGE plpgsql SECURITY DEFINER SET search_path TO 'pg_catalog', 'grainledger', 'pg_temp' AS $$
DECLARE previous grainledger.catalog_residue_pack_versions%ROWTYPE;
    method_ids uuid[]; factor_ids uuid[];
    mass_commodity uuid;
BEGIN
    PERFORM pg_advisory_xact_lock(714928352);
    IF NOT EXISTS(SELECT 1 FROM grainledger.identity_users u JOIN grainledger.identity_organizations o ON o."Id" = u."OrganizationId"
        WHERE u."Id" = a AND u."IsActive" AND u."Role" = 'Administrator' AND o."Kind" = 'Mill') THEN
        RAISE EXCEPTION 'Residue policy pack publication denied' USING ERRCODE = '42501';
    END IF;
    PERFORM grainledger.catalog_validate_residue_policy_review(p);
    IF (p->>'PublishedBy')::uuid IS DISTINCT FROM a
        OR p->'AsReceivedConfirmed' IS DISTINCT FROM 'true'::jsonb
        OR EXISTS(SELECT 1 FROM jsonb_object_keys(p) k WHERE k <> ALL(ARRAY[
            'Id','Code','CommodityId','VersionNo','SupersedesId','MassDefaultVersionId','MethodPolicyVersionIds','FactorVersionIds',
            'AsReceivedConfirmed','EffectiveFrom','EffectiveTo','EvidenceRef','ApplicabilityStatement','ReviewedBy','ReviewAuthority','ReviewedAt','PublishedBy','PublishedAt']))
        OR jsonb_typeof(p->'Code') IS DISTINCT FROM 'string' OR length(btrim(p->>'Code')) NOT BETWEEN 1 AND 100 OR p->>'Code' <> btrim(p->>'Code')
        OR jsonb_typeof(p->'CommodityId') IS DISTINCT FROM 'string'
        OR jsonb_typeof(p->'MassDefaultVersionId') IS DISTINCT FROM 'string'
        OR jsonb_typeof(p->'VersionNo') IS DISTINCT FROM 'number' OR p->>'VersionNo' !~ '^[0-9]+$' OR (p->>'VersionNo')::int < 1
        OR jsonb_typeof(p->'MethodPolicyVersionIds') IS DISTINCT FROM 'array'
        OR jsonb_typeof(p->'FactorVersionIds') IS DISTINCT FROM 'array'
        OR jsonb_array_length(p->'FactorVersionIds') < 1
        OR EXISTS(SELECT 1 FROM jsonb_array_elements(p->'MethodPolicyVersionIds') x WHERE jsonb_typeof(x) IS DISTINCT FROM 'string' OR x#>>'{}' !~* '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$')
        OR EXISTS(SELECT 1 FROM jsonb_array_elements(p->'FactorVersionIds') x WHERE jsonb_typeof(x) IS DISTINCT FROM 'string' OR x#>>'{}' !~* '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$')
        OR NOT EXISTS(SELECT 1 FROM grainledger.catalog_commodities WHERE id = (p->>'CommodityId')::uuid)
    THEN RAISE EXCEPTION 'Incomplete reviewed residue policy pack' USING ERRCODE = '22023'; END IF;

    SELECT ARRAY(SELECT value::uuid FROM jsonb_array_elements_text(p->'MethodPolicyVersionIds')) INTO method_ids;
    SELECT ARRAY(SELECT value::uuid FROM jsonb_array_elements_text(p->'FactorVersionIds')) INTO factor_ids;

    SELECT commodity_id INTO mass_commodity FROM grainledger.catalog_residue_mass_default_versions WHERE id = (p->>'MassDefaultVersionId')::uuid;
    IF mass_commodity IS DISTINCT FROM (p->>'CommodityId')::uuid THEN
        RAISE EXCEPTION 'Mass default must belong to pack commodity' USING ERRCODE = '22023';
    END IF;

    IF EXISTS(SELECT 1 FROM unnest(method_ids) m GROUP BY m HAVING count(*) > 1)
        OR EXISTS(SELECT 1 FROM unnest(method_ids) m LEFT JOIN grainledger.catalog_residue_method_policy_versions mp ON mp.id = m WHERE mp.id IS NULL)
        OR EXISTS(SELECT 1 FROM unnest(method_ids) m JOIN grainledger.catalog_residue_method_policy_versions mp ON mp.id = m GROUP BY mp.method_id HAVING count(*) > 1)
    THEN RAISE EXCEPTION 'Pack method policy versions must exist and be unique per analytical method' USING ERRCODE = '22023'; END IF;

    IF EXISTS(SELECT 1 FROM unnest(factor_ids) f GROUP BY f HAVING count(*) > 1)
        OR EXISTS(SELECT 1 FROM unnest(factor_ids) f LEFT JOIN grainledger.catalog_residue_factor_versions fv ON fv.id = f
            WHERE fv.id IS NULL OR fv.company_id IS NOT NULL OR fv.commodity_id IS DISTINCT FROM (p->>'CommodityId')::uuid)
        OR EXISTS(SELECT 1 FROM unnest(factor_ids) f JOIN grainledger.catalog_residue_factor_versions fv ON fv.id = f GROUP BY fv.substance_id HAVING count(*) > 1)
    THEN RAISE EXCEPTION 'Pack factor versions must be system-scoped, match commodity, and be unique per substance' USING ERRCODE = '22023'; END IF;

    IF EXISTS(SELECT 1 FROM grainledger.catalog_residue_pack_versions WHERE code = p->>'Code' AND commodity_id IS DISTINCT FROM (p->>'CommodityId')::uuid) THEN
        RAISE EXCEPTION 'Pack code must retain commodity scope' USING ERRCODE = '23505';
    END IF;
    IF EXISTS(SELECT 1 FROM grainledger.catalog_residue_pack_versions WHERE code = p->>'Code' AND version_no >= (p->>'VersionNo')::int) THEN
        RAISE EXCEPTION 'Pack version must advance' USING ERRCODE = '23505';
    END IF;
    IF p->>'SupersedesId' IS NOT NULL THEN
        SELECT * INTO previous FROM grainledger.catalog_residue_pack_versions WHERE id = (p->>'SupersedesId')::uuid;
        IF previous.id IS NULL OR previous.code IS DISTINCT FROM p->>'Code' OR previous.commodity_id IS DISTINCT FROM (p->>'CommodityId')::uuid
            OR EXISTS(SELECT 1 FROM grainledger.catalog_residue_pack_versions WHERE supersedes_id = (p->>'SupersedesId')::uuid) THEN
            RAISE EXCEPTION 'Invalid pack supersession' USING ERRCODE = '23505';
        END IF;
    END IF;

    INSERT INTO grainledger.catalog_residue_pack_versions(id, code, commodity_id, version_no, supersedes_id,
        mass_default_version_id, method_policy_version_ids, factor_version_ids,
        effective_from, effective_to, published_by, published_at, payload)
    VALUES((p->>'Id')::uuid, p->>'Code', (p->>'CommodityId')::uuid, (p->>'VersionNo')::int, (p->>'SupersedesId')::uuid,
        (p->>'MassDefaultVersionId')::uuid, method_ids, factor_ids,
        (p->>'EffectiveFrom')::timestamptz, (p->>'EffectiveTo')::timestamptz, a, (p->>'PublishedAt')::timestamptz, p);
END $$;
REVOKE ALL ON FUNCTION grainledger.catalog_publish_residue_pack(uuid, jsonb) FROM PUBLIC;

-- Layer 4b Publisher: Company Pack Adoption (+ optional per-substance overrides)
CREATE FUNCTION grainledger.catalog_publish_residue_pack_adoption(a uuid, p jsonb) RETURNS void
    LANGUAGE plpgsql SECURITY DEFINER SET search_path TO 'pg_catalog', 'grainledger', 'pg_temp' AS $$
DECLARE company uuid; pack grainledger.catalog_residue_pack_versions%ROWTYPE;
    previous grainledger.catalog_residue_pack_adoptions%ROWTYPE;
    override_ids uuid[];
BEGIN
    PERFORM pg_advisory_xact_lock(714928352);
    IF jsonb_typeof(p) IS DISTINCT FROM 'object' OR jsonb_typeof(p->'CompanyId') IS DISTINCT FROM 'string' THEN
        RAISE EXCEPTION 'Explicit company scope required for pack adoption' USING ERRCODE = '22023';
    END IF;
    company := (p->>'CompanyId')::uuid;
    IF NOT EXISTS(SELECT 1 FROM grainledger.identity_users u JOIN grainledger.identity_organizations o ON o."Id" = u."OrganizationId"
        WHERE u."Id" = a AND u."IsActive" AND u."Role" = 'CustomerManager' AND o."Kind" = 'Customer' AND o."Id" = company) THEN
        RAISE EXCEPTION 'Company pack adoption denied' USING ERRCODE = '42501';
    END IF;
    PERFORM grainledger.catalog_validate_residue_policy_review(p);
    IF (p->>'PublishedBy')::uuid IS DISTINCT FROM a
        OR EXISTS(SELECT 1 FROM jsonb_object_keys(p) k WHERE k <> ALL(ARRAY[
            'Id','CompanyId','PackCode','PackVersionId','VersionNo','SupersedesId','OverrideFactorVersionIds',
            'EffectiveFrom','EffectiveTo','EvidenceRef','ApplicabilityStatement','ReviewedBy','ReviewAuthority','ReviewedAt','PublishedBy','PublishedAt']))
        OR jsonb_typeof(p->'PackCode') IS DISTINCT FROM 'string' OR length(btrim(p->>'PackCode')) NOT BETWEEN 1 AND 100 OR p->>'PackCode' <> btrim(p->>'PackCode')
        OR jsonb_typeof(p->'PackVersionId') IS DISTINCT FROM 'string'
        OR p->>'PackVersionId' !~* '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$'
        OR jsonb_typeof(p->'VersionNo') IS DISTINCT FROM 'number' OR p->>'VersionNo' !~ '^[0-9]+$' OR (p->>'VersionNo')::int < 1
        OR jsonb_typeof(p->'OverrideFactorVersionIds') IS DISTINCT FROM 'array'
        OR EXISTS(SELECT 1 FROM jsonb_array_elements(p->'OverrideFactorVersionIds') x WHERE jsonb_typeof(x) IS DISTINCT FROM 'string' OR x#>>'{}' !~* '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$')
    THEN RAISE EXCEPTION 'Incomplete reviewed pack adoption' USING ERRCODE = '22023'; END IF;

    SELECT * INTO pack FROM grainledger.catalog_residue_pack_versions WHERE id = (p->>'PackVersionId')::uuid;
    IF pack.id IS NULL OR pack.code IS DISTINCT FROM p->>'PackCode' THEN
        RAISE EXCEPTION 'Adopted pack version not found or code mismatch' USING ERRCODE = '22023';
    END IF;

    SELECT ARRAY(SELECT value::uuid FROM jsonb_array_elements_text(p->'OverrideFactorVersionIds')) INTO override_ids;
    IF EXISTS(SELECT 1 FROM unnest(override_ids) o GROUP BY o HAVING count(*) > 1)
        OR EXISTS(SELECT 1 FROM unnest(override_ids) o LEFT JOIN grainledger.catalog_residue_factor_versions fv ON fv.id = o
            WHERE fv.id IS NULL OR fv.company_id IS DISTINCT FROM company OR fv.commodity_id IS DISTINCT FROM pack.commodity_id)
        OR EXISTS(SELECT 1 FROM unnest(override_ids) o JOIN grainledger.catalog_residue_factor_versions fv ON fv.id = o GROUP BY fv.substance_id HAVING count(*) > 1)
        OR EXISTS(SELECT 1 FROM unnest(override_ids) o
            JOIN grainledger.catalog_residue_factor_versions ov ON ov.id = o
            JOIN grainledger.catalog_residue_factor_versions sf ON sf.id = ANY(pack.factor_version_ids) AND sf.substance_id = ov.substance_id
            WHERE ov.payload->>'ResidueDefinition' IS DISTINCT FROM sf.payload->>'ResidueDefinition')
    THEN RAISE EXCEPTION 'Override factors must belong to company, match pack commodity and residue definition, and be unique per substance' USING ERRCODE = '22023'; END IF;

    IF EXISTS(SELECT 1 FROM grainledger.catalog_residue_pack_adoptions WHERE company_id = company AND pack_code = pack.code AND version_no >= (p->>'VersionNo')::int) THEN
        RAISE EXCEPTION 'Pack adoption version must advance' USING ERRCODE = '23505';
    END IF;
    IF p->>'SupersedesId' IS NOT NULL THEN
        SELECT * INTO previous FROM grainledger.catalog_residue_pack_adoptions WHERE id = (p->>'SupersedesId')::uuid;
        IF previous.id IS NULL OR previous.company_id IS DISTINCT FROM company OR previous.pack_code IS DISTINCT FROM pack.code
            OR EXISTS(SELECT 1 FROM grainledger.catalog_residue_pack_adoptions WHERE supersedes_id = (p->>'SupersedesId')::uuid) THEN
            RAISE EXCEPTION 'Invalid pack adoption supersession' USING ERRCODE = '23505';
        END IF;
    END IF;

    INSERT INTO grainledger.catalog_residue_pack_adoptions(id, company_id, pack_code, pack_version_id, version_no, supersedes_id,
        override_factor_version_ids, effective_from, effective_to, published_by, published_at, payload)
    VALUES((p->>'Id')::uuid, company, pack.code, pack.id, (p->>'VersionNo')::int, (p->>'SupersedesId')::uuid,
        override_ids, (p->>'EffectiveFrom')::timestamptz, (p->>'EffectiveTo')::timestamptz, a, (p->>'PublishedAt')::timestamptz, p);
END $$;
REVOKE ALL ON FUNCTION grainledger.catalog_publish_residue_pack_adoption(uuid, jsonb) FROM PUBLIC;

-- =============================================================================
-- 4. Update Evaluation Append & Capture Schema-3 Binding Functions
-- =============================================================================
CREATE OR REPLACE FUNCTION grainledger.ledger_residue_append(a uuid, l uuid, evaluation uuid, p jsonb, s jsonb) RETURNS jsonb
    LANGUAGE plpgsql SECURITY DEFINER SET search_path TO 'pg_catalog', 'grainledger', 'pg_temp' AS $$
DECLARE old jsonb; persisted timestamptz;
BEGIN
    IF current_setting('transaction_isolation') <> 'read committed' THEN
        RAISE EXCEPTION 'Residue persistence requires READ COMMITTED isolation' USING ERRCODE = '23514';
    END IF;
    PERFORM grainledger.ledger_lock_writes();
    old := grainledger.ledger_residue_replay(a, l, evaluation, p);
    IF old IS NOT NULL THEN RETURN old; END IF;
    IF s->>'id' IS DISTINCT FROM evaluation::text OR s->>'lotId' IS DISTINCT FROM l::text
       OR s->>'companyId' IS DISTINCT FROM (SELECT owner_id::text FROM grainledger.ledger_lots WHERE id = l) THEN
        RAISE EXCEPTION 'Residue snapshot identity mismatch' USING ERRCODE = '23514';
    END IF;
    IF s->>'engineVersion' IS DISTINCT FROM 'residue-flow-as-received-3' THEN
        RAISE EXCEPTION 'Unsupported residue engine' USING ERRCODE = '23514';
    END IF;
    persisted := clock_timestamp();
    s := s || jsonb_build_object('persistedAt', persisted);
    INSERT INTO grainledger.ledger_residue_evaluations(id, lot_id, actor_id, request, snapshot, persisted_at)
    VALUES(evaluation, l, a, p, s, persisted);
    RETURN s;
END $$;
REVOKE ALL ON FUNCTION grainledger.ledger_residue_append(uuid, uuid, uuid, jsonb, jsonb) FROM PUBLIC;

CREATE OR REPLACE FUNCTION grainledger.capture_residue_review_gate(a uuid, p jsonb) RETURNS void
    LANGUAGE plpgsql SET search_path TO 'pg_catalog', 'grainledger', 'pg_temp' AS $$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM grainledger.identity_users u JOIN grainledger.identity_organizations o ON o."Id" = u."OrganizationId"
        WHERE u."Id" = a AND u."IsActive" AND u."Role" = 'CustomerManager' AND o."Kind" = 'Customer'
            AND u."OrganizationId" = (p->>'CompanyId')::uuid) THEN
        RAISE EXCEPTION 'Residue evidence publication denied' USING ERRCODE = '42501';
    END IF;
    PERFORM grainledger.catalog_validate_residue_policy_review(p);
    IF p->'SchemaVersion' IS DISTINCT FROM '3'::jsonb OR p->'AsReceivedConfirmed' IS DISTINCT FROM 'true'::jsonb
        OR p ?| ARRAY['MaterialBasis','InputBasis','OutputBasis','Basis','materialBasis','inputBasis','outputBasis','basis']
        OR p->>'Id' IS NULL OR (p->>'Id')::uuid = '00000000-0000-0000-0000-000000000000'
        OR (p->>'PublishedBy')::uuid IS DISTINCT FROM a OR (p->>'PublishedAt')::timestamptz IS NULL
        OR (p->>'PublishedAt')::timestamptz > clock_timestamp()
        OR (p->>'ReviewedAt')::timestamptz IS NULL OR (p->>'ReviewedAt')::timestamptz > clock_timestamp()
        OR (p->>'EffectiveFrom')::timestamptz IS NULL
        OR (p->>'EffectiveTo')::timestamptz <= (p->>'EffectiveFrom')::timestamptz
        OR EXISTS(SELECT 1 FROM unnest(ARRAY['EvidenceRef','ApplicabilityStatement','ReviewedBy','ReviewAuthority','ResidueDefinition','PackCode','ProfileCode']) k
            WHERE length(btrim(COALESCE(p->>k,''))) = 0)
        OR NOT EXISTS(SELECT 1 FROM grainledger.catalog_active_substances WHERE id = (p->>'SubstanceId')::uuid)
    THEN RAISE EXCEPTION 'Incomplete reviewed residue evidence' USING ERRCODE = '22023'; END IF;
END $$;
REVOKE ALL ON FUNCTION grainledger.capture_residue_review_gate(uuid, jsonb) FROM PUBLIC;

CREATE FUNCTION grainledger.capture_residue_pack_binding_valid(
    p jsonb, source_id uuid, pack_version_id uuid, pack_adoption_id uuid, factor_version_id uuid
) RETURNS boolean
    LANGUAGE sql STABLE SET search_path TO 'pg_catalog', 'grainledger', 'pg_temp' AS $$
    SELECT EXISTS(
        SELECT 1
        FROM grainledger.capture_source_lots sl
        JOIN grainledger.capture_procurement_items i ON i.id = sl.procurement_item_id AND i.company_id = sl.company_id
        JOIN grainledger.capture_procurements pr ON pr.id = i.procurement_id AND pr.company_id = i.company_id
        JOIN grainledger.ledger_lots l ON l.id = sl.lot_id
        LEFT JOIN grainledger.ledger_catalog_commodities mapping ON mapping.ledger_commodity_id = l.commodity_id
        JOIN grainledger.catalog_residue_pack_adoptions a ON a.id = pack_adoption_id
        JOIN grainledger.catalog_residue_pack_versions pk ON pk.id = pack_version_id AND a.pack_version_id = pk.id
        JOIN grainledger.catalog_residue_factor_versions fv ON fv.id = factor_version_id
        WHERE sl.id = source_id
          AND sl.company_id = (p->>'CompanyId')::uuid
          AND l.owner_id = sl.company_id
          AND a.company_id = sl.company_id
          AND a.pack_code = p->>'PackCode'
          AND pk.code = p->>'PackCode'
          AND pk.commodity_id = COALESCE(mapping.catalog_commodity_id, l.commodity_id)
          AND fv.substance_id = (p->>'SubstanceId')::uuid
          AND fv.commodity_id = pk.commodity_id
          AND fv.payload->>'ResidueDefinition' = p->>'ResidueDefinition'
          AND fv.payload->>'Unit' = 'mg/kg'
          AND p->>'ProfileCode' = 'PACK:' || pk.code || ':' || (p->>'SubstanceId')
          AND a.published_at <= (p->>'PublishedAt')::timestamptz
          AND pk.published_at <= (p->>'PublishedAt')::timestamptz
          AND fv.published_at <= (p->>'PublishedAt')::timestamptz
          AND a.effective_from <= pr.received_at AND (a.effective_to IS NULL OR pr.received_at < a.effective_to)
          AND pk.effective_from <= pr.received_at AND (pk.effective_to IS NULL OR pr.received_at < pk.effective_to)
          AND fv.effective_from <= pr.received_at AND (fv.effective_to IS NULL OR pr.received_at < fv.effective_to)
          AND (
              (fv.company_id = sl.company_id AND fv.id = ANY(a.override_factor_version_ids))
              OR (fv.company_id IS NULL AND fv.id = ANY(pk.factor_version_ids)
                  AND NOT EXISTS(
                      SELECT 1 FROM grainledger.catalog_residue_factor_versions ov
                      WHERE ov.id = ANY(a.override_factor_version_ids)
                        AND ov.substance_id = (p->>'SubstanceId')::uuid))
          )
          AND (WITH RECURSIVE removed(id) AS (
              SELECT v.supersedes_id FROM grainledger.catalog_residue_pack_adoptions v
              WHERE v.company_id = a.company_id AND v.pack_code = a.pack_code
                AND v.published_at <= (p->>'PublishedAt')::timestamptz
                AND v.effective_from <= pr.received_at AND (v.effective_to IS NULL OR pr.received_at < v.effective_to)
                AND v.supersedes_id IS NOT NULL
              UNION
              SELECT v.supersedes_id FROM removed x
              JOIN grainledger.catalog_residue_pack_adoptions v ON v.id = x.id
              WHERE v.supersedes_id IS NOT NULL
          )
          SELECT count(*) = 1 AND bool_or(v.id = a.id) FROM grainledger.catalog_residue_pack_adoptions v
          WHERE v.company_id = a.company_id AND v.pack_code = a.pack_code
            AND v.published_at <= (p->>'PublishedAt')::timestamptz
            AND v.effective_from <= pr.received_at AND (v.effective_to IS NULL OR pr.received_at < v.effective_to)
            AND NOT EXISTS(SELECT 1 FROM removed WHERE id = v.id))
    )
$$;
REVOKE ALL ON FUNCTION grainledger.capture_residue_pack_binding_valid(jsonb, uuid, uuid, uuid, uuid) FROM PUBLIC;

CREATE OR REPLACE FUNCTION grainledger.capture_publish_residue_selection(a uuid, p jsonb) RETURNS void
    LANGUAGE plpgsql SECURITY DEFINER SET search_path TO 'pg_catalog', 'grainledger', 'pg_temp' AS $$
DECLARE previous jsonb; raw_result grainledger.capture_lab_results;
BEGIN
    PERFORM pg_advisory_xact_lock(714928352);
    PERFORM grainledger.capture_residue_review_gate(a, p);
    IF p->>'SchemaVersion' IS DISTINCT FROM '3' OR jsonb_typeof(p) IS DISTINCT FROM 'object'
        OR EXISTS(SELECT 1 FROM jsonb_object_keys(p) k WHERE k <> ALL(ARRAY[
            'Id','CompanyId','SourceId','SubstanceId','SelectedResultId','SupersededResultIds','ResidueDefinition',
            'AbsoluteUncertainty','ReportingThreshold','EffectiveFrom','EffectiveTo','SupersedesId','EvidenceRef',
            'ApplicabilityStatement','ReviewedBy','ReviewAuthority','ReviewedAt','PublishedBy','PublishedAt',
            'BindingReportId','PackCode','PackVersionId','PackAdoptionId','MethodPolicyVersionId','FactorVersionId',
            'BindingRequest','BindingFingerprint','BindingNote',
            'SchemaVersion','AsReceivedConfirmed','ProfileCode','LaboratoryMethod']))
        OR EXISTS(SELECT 1 FROM unnest(ARRAY['Id','CompanyId','SourceId','SubstanceId','SelectedResultId',
            'ResidueDefinition','EffectiveFrom','EvidenceRef','ApplicabilityStatement','ReviewedBy','ReviewAuthority',
            'ReviewedAt','PublishedBy','PublishedAt','PackCode','PackVersionId','PackAdoptionId',
            'MethodPolicyVersionId','FactorVersionId','ProfileCode','LaboratoryMethod']) k
            WHERE jsonb_typeof(p->k) IS DISTINCT FROM 'string')
        OR EXISTS(SELECT 1 FROM unnest(ARRAY['AbsoluteUncertainty','ReportingThreshold','EffectiveTo','SupersedesId',
            'BindingReportId','BindingRequest','BindingFingerprint','BindingNote']) k
            WHERE p ? k AND jsonb_typeof(p->k) NOT IN ('string', 'null'))
        OR jsonb_typeof(p->'SupersededResultIds') IS DISTINCT FROM 'array'
    THEN RAISE EXCEPTION 'Invalid selection evidence payload' USING ERRCODE = '22023'; END IF;
    IF EXISTS(SELECT 1 FROM jsonb_array_elements(p->'SupersededResultIds') item WHERE jsonb_typeof(item) IS DISTINCT FROM 'string')
        OR EXISTS(SELECT 1 FROM unnest(ARRAY['EffectiveFrom','EffectiveTo','ReviewedAt','PublishedAt']) k
            WHERE p->>k IS NOT NULL AND p->>k !~ '^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]{1,7})?(Z|[+-](0[0-9]|1[0-3]):[0-5][0-9]|[+-]14:00)$')
    THEN RAISE EXCEPTION 'Invalid selection evidence payload' USING ERRCODE = '22023'; END IF;
    IF EXISTS(SELECT 1 FROM unnest(ARRAY['Id','CompanyId','SourceId','SubstanceId','SelectedResultId','SupersedesId',
        'PublishedBy','BindingReportId','PackVersionId','PackAdoptionId','MethodPolicyVersionId','FactorVersionId']) k
        WHERE p->>k IS NOT NULL AND p->>k !~* '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$')
        OR EXISTS(SELECT 1 FROM jsonb_array_elements_text(p->'SupersededResultIds') item
            WHERE item !~* '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$')
    THEN RAISE EXCEPTION 'Invalid selection evidence identifier' USING ERRCODE = '22023'; END IF;
    p := jsonb_set(p, '{PublishedAt}', to_jsonb(clock_timestamp()));
    IF NOT grainledger.capture_residue_confirmed_result((p->>'CompanyId')::uuid, (p->>'SourceId')::uuid,
        (p->>'SelectedResultId')::uuid, (p->>'SubstanceId')::uuid)
        OR jsonb_array_length(p->'SupersededResultIds') > 1000
        OR EXISTS(SELECT 1 FROM jsonb_array_elements_text(p->'SupersededResultIds') r WHERE r::uuid = (p->>'SelectedResultId')::uuid
            OR NOT grainledger.capture_residue_confirmed_result((p->>'CompanyId')::uuid, (p->>'SourceId')::uuid, r::uuid, (p->>'SubstanceId')::uuid))
        OR NOT grainledger.capture_residue_pack_binding_valid(p, (p->>'SourceId')::uuid,
            (p->>'PackVersionId')::uuid, (p->>'PackAdoptionId')::uuid, (p->>'FactorVersionId')::uuid)
    THEN RAISE EXCEPTION 'Selection evidence or pack binding not applicable' USING ERRCODE = '22023'; END IF;
    SELECT * INTO raw_result FROM grainledger.capture_lab_results WHERE id = (p->>'SelectedResultId')::uuid;
    IF raw_result.method IS DISTINCT FROM p->>'LaboratoryMethod' OR NOT EXISTS(
        SELECT 1
        FROM grainledger.capture_source_lots sl
        JOIN grainledger.capture_procurement_items i ON i.id = sl.procurement_item_id AND i.company_id = sl.company_id
        JOIN grainledger.capture_procurements pr ON pr.id = i.procurement_id AND pr.company_id = i.company_id
        JOIN grainledger.catalog_residue_pack_versions pk ON pk.id = (p->>'PackVersionId')::uuid
        JOIN grainledger.catalog_residue_method_policy_versions mp ON mp.id = (p->>'MethodPolicyVersionId')::uuid
        JOIN grainledger.catalog_analytical_methods am ON am.id = mp.method_id
        WHERE sl.id = (p->>'SourceId')::uuid
          AND mp.id = ANY(pk.method_policy_version_ids)
          AND am.is_active
          AND am.code = raw_result.method
          AND mp.published_at <= (p->>'PublishedAt')::timestamptz
          AND mp.effective_from <= pr.received_at AND (mp.effective_to IS NULL OR pr.received_at < mp.effective_to)
          AND (raw_result.result_kind = 'NUMERIC' AND mp.payload->>'NumericInterpretationKind' IN ('NUMERIC_ABSOLUTE_UNCERTAINTY', 'NUMERIC_RELATIVE_UNCERTAINTY')
               OR raw_result.result_kind = 'BELOW_LIMIT' AND mp.payload->'BelowLimit' = 'true'::jsonb
               OR raw_result.result_kind = 'NOT_DETECTED' AND mp.payload->>'NdThresholdKind' IS NOT NULL)
    ) THEN RAISE EXCEPTION 'Analytical method policy does not support result' USING ERRCODE = '22023'; END IF;
    IF raw_result.unit NOT IN ('mg/kg','µg/kg','μg/kg','ug/kg') OR raw_result.unit IS NULL
        OR (SELECT count(DISTINCT a.pack_code)
            FROM grainledger.catalog_residue_pack_adoptions a
            JOIN grainledger.catalog_residue_pack_versions pk ON pk.id = a.pack_version_id
            JOIN grainledger.catalog_residue_method_policy_versions mp ON mp.id = ANY(pk.method_policy_version_ids)
            JOIN grainledger.catalog_analytical_methods am ON am.id = mp.method_id
            JOIN grainledger.catalog_residue_factor_versions fv ON fv.substance_id = (p->>'SubstanceId')::uuid
                AND ((fv.company_id = a.company_id AND fv.id = ANY(a.override_factor_version_ids))
                     OR (fv.company_id IS NULL AND fv.id = ANY(pk.factor_version_ids)
                         AND NOT EXISTS(SELECT 1 FROM grainledger.catalog_residue_factor_versions ov
                             WHERE ov.id = ANY(a.override_factor_version_ids) AND ov.substance_id = (p->>'SubstanceId')::uuid)))
            JOIN grainledger.capture_source_lots sl ON sl.id = (p->>'SourceId')::uuid
            JOIN grainledger.capture_procurement_items i ON i.id = sl.procurement_item_id AND i.company_id = sl.company_id
            JOIN grainledger.capture_procurements pr ON pr.id = i.procurement_id AND pr.company_id = i.company_id
            WHERE a.company_id = (p->>'CompanyId')::uuid
              AND am.is_active AND am.code = raw_result.method
              AND mp.published_at <= (p->>'PublishedAt')::timestamptz
              AND mp.effective_from <= pr.received_at AND (mp.effective_to IS NULL OR pr.received_at < mp.effective_to)
              AND (raw_result.result_kind = 'NUMERIC' AND mp.payload->>'NumericInterpretationKind' IN ('NUMERIC_ABSOLUTE_UNCERTAINTY', 'NUMERIC_RELATIVE_UNCERTAINTY')
                   OR raw_result.result_kind = 'BELOW_LIMIT' AND mp.payload->'BelowLimit' = 'true'::jsonb
                   OR raw_result.result_kind = 'NOT_DETECTED' AND mp.payload->>'NdThresholdKind' IS NOT NULL)
              AND grainledger.capture_residue_pack_binding_valid(
                    jsonb_set(jsonb_set(jsonb_set(p, '{PackCode}', to_jsonb(a.pack_code)),
                        '{ProfileCode}', to_jsonb('PACK:' || a.pack_code || ':' || (p->>'SubstanceId'))),
                        '{ResidueDefinition}', fv.payload->'ResidueDefinition'),
                    (p->>'SourceId')::uuid, pk.id, a.id, fv.id)) <> 1
    THEN RAISE EXCEPTION 'Selection requires exactly one compatible adopted pack' USING ERRCODE = '22023'; END IF;
    IF p->>'AbsoluteUncertainty' IS NOT NULL AND (p->>'AbsoluteUncertainty' !~ '^[0-9]{1,24}(\.[0-9]{1,18})?$'
        OR raw_result.result_kind <> 'NUMERIC' OR length(btrim(COALESCE(raw_result.uncertainty,''))) = 0)
        OR p->>'ReportingThreshold' IS NOT NULL AND (p->>'ReportingThreshold' !~ '^[0-9]{1,24}(\.[0-9]{1,18})?$'
            OR (p->>'ReportingThreshold')::numeric <= 0 OR raw_result.result_kind <> 'NOT_DETECTED')
    THEN RAISE EXCEPTION 'Normalized uncertainty/threshold lacks applicable raw evidence' USING ERRCODE = '22023'; END IF;
    IF p->>'SupersedesId' IS NOT NULL THEN
        SELECT payload INTO previous FROM grainledger.capture_residue_report_selections WHERE id = (p->>'SupersedesId')::uuid;
        IF previous IS NULL OR previous->>'SchemaVersion' IS DISTINCT FROM '3'
            OR (previous->>'CompanyId')::uuid IS DISTINCT FROM (p->>'CompanyId')::uuid
            OR (previous->>'SourceId')::uuid IS DISTINCT FROM (p->>'SourceId')::uuid
            OR (previous->>'SubstanceId')::uuid IS DISTINCT FROM (p->>'SubstanceId')::uuid
            OR EXISTS(SELECT 1 FROM grainledger.capture_residue_report_selections WHERE (payload->>'SupersedesId')::uuid = (p->>'SupersedesId')::uuid)
        THEN RAISE EXCEPTION 'Invalid reviewed selection supersession' USING ERRCODE = '23505'; END IF;
    END IF;
    INSERT INTO grainledger.capture_residue_report_selections VALUES((p->>'Id')::uuid, (p->>'CompanyId')::uuid,
        (p->>'SourceId')::uuid, (p->>'SubstanceId')::uuid, (p->>'EffectiveFrom')::timestamptz, (p->>'EffectiveTo')::timestamptz,
        a, (p->>'PublishedAt')::timestamptz, p);
END $$;
REVOKE ALL ON FUNCTION grainledger.capture_publish_residue_selection(uuid, jsonb) FROM PUBLIC;

CREATE OR REPLACE FUNCTION grainledger.capture_publish_residue_group(a uuid, p jsonb) RETURNS void
    LANGUAGE plpgsql SECURITY DEFINER SET search_path TO 'pg_catalog', 'grainledger', 'pg_temp' AS $$
DECLARE members uuid[]; previous jsonb;
BEGIN
    PERFORM pg_advisory_xact_lock(714928352);
    PERFORM grainledger.capture_residue_review_gate(a, p);
    IF p->>'SchemaVersion' IS DISTINCT FROM '3' OR jsonb_typeof(p) IS DISTINCT FROM 'object'
        OR EXISTS(SELECT 1 FROM jsonb_object_keys(p) k WHERE k <> ALL(ARRAY[
            'Id','CompanyId','Code','VersionNo','SubstanceId','SourceIds','ProductStage','ProductIdentity',
            'ResidueDefinition','Lower','Upper','Unit','Precedence','SupportingResultIds','EffectiveFrom','EffectiveTo',
            'SupersedesId','EvidenceRef','ApplicabilityStatement','ReviewedBy','ReviewAuthority','ReviewedAt',
            'PublishedBy','PublishedAt','DecimalPlaces','SchemaVersion','AsReceivedConfirmed','PackCode','ProfileCode','PackBindings']))
        OR EXISTS(SELECT 1 FROM unnest(ARRAY['Id','CompanyId','Code','SubstanceId','ProductStage','ProductIdentity',
            'ResidueDefinition','Lower','Upper','Unit','Precedence','EffectiveFrom','EvidenceRef','ApplicabilityStatement',
            'ReviewedBy','ReviewAuthority','ReviewedAt','PublishedBy','PublishedAt','PackCode','ProfileCode']) k
            WHERE jsonb_typeof(p->k) IS DISTINCT FROM 'string')
        OR EXISTS(SELECT 1 FROM unnest(ARRAY['EffectiveTo','SupersedesId']) k
            WHERE p ? k AND jsonb_typeof(p->k) NOT IN ('string', 'null'))
        OR EXISTS(SELECT 1 FROM unnest(ARRAY['VersionNo','DecimalPlaces']) k
            WHERE jsonb_typeof(p->k) IS DISTINCT FROM 'number' OR p->>k !~ '^(0|[1-9][0-9]*)$')
        OR EXISTS(SELECT 1 FROM unnest(ARRAY['SourceIds','SupportingResultIds','PackBindings']) k
            WHERE jsonb_typeof(p->k) IS DISTINCT FROM 'array')
    THEN RAISE EXCEPTION 'Invalid group evidence payload' USING ERRCODE = '22023'; END IF;
    IF EXISTS(SELECT 1 FROM jsonb_array_elements(p->'SourceIds') item WHERE jsonb_typeof(item) IS DISTINCT FROM 'string')
        OR EXISTS(SELECT 1 FROM jsonb_array_elements(p->'SupportingResultIds') item WHERE jsonb_typeof(item) IS DISTINCT FROM 'string')
        OR EXISTS(SELECT 1 FROM jsonb_array_elements(p->'PackBindings') item WHERE jsonb_typeof(item) IS DISTINCT FROM 'object')
        OR EXISTS(SELECT 1 FROM unnest(ARRAY['EffectiveFrom','EffectiveTo','ReviewedAt','PublishedAt']) k
            WHERE p->>k IS NOT NULL AND p->>k !~ '^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]{1,7})?(Z|[+-](0[0-9]|1[0-3]):[0-5][0-9]|[+-]14:00)$')
    THEN RAISE EXCEPTION 'Invalid group evidence payload' USING ERRCODE = '22023'; END IF;
    IF EXISTS(SELECT 1 FROM jsonb_array_elements(p->'PackBindings') item
        WHERE EXISTS(SELECT 1 FROM jsonb_object_keys(item) k WHERE k <> ALL(ARRAY['SourceId','PackVersionId','PackAdoptionId','FactorVersionId']))
            OR EXISTS(SELECT 1 FROM unnest(ARRAY['SourceId','PackVersionId','PackAdoptionId','FactorVersionId']) k
                WHERE jsonb_typeof(item->k) IS DISTINCT FROM 'string'))
    THEN RAISE EXCEPTION 'Invalid group pack binding payload' USING ERRCODE = '22023'; END IF;
    IF EXISTS(SELECT 1 FROM unnest(ARRAY['Id','CompanyId','SubstanceId','SupersedesId','PublishedBy']) k
        WHERE p->>k IS NOT NULL AND p->>k !~* '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$')
        OR EXISTS(SELECT 1 FROM jsonb_array_elements_text(p->'SourceIds') item
            WHERE item !~* '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$')
        OR EXISTS(SELECT 1 FROM jsonb_array_elements_text(p->'SupportingResultIds') item
            WHERE item !~* '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$')
        OR EXISTS(SELECT 1 FROM jsonb_array_elements(p->'PackBindings') item,
            unnest(ARRAY['SourceId','PackVersionId','PackAdoptionId','FactorVersionId']) k
            WHERE item->>k !~* '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$')
    THEN RAISE EXCEPTION 'Invalid group evidence identifier' USING ERRCODE = '22023'; END IF;
    p := jsonb_set(p, '{PublishedAt}', to_jsonb(clock_timestamp()));
    IF jsonb_array_length(p->'SourceIds') NOT BETWEEN 1 AND 1000
        OR jsonb_array_length(p->'SupportingResultIds') > 1000
        OR COALESCE((p->>'VersionNo')::int, 0) < 1 OR length(btrim(COALESCE(p->>'Code',''))) = 0
        OR p->>'ProductStage' IS DISTINCT FROM 'RAW_PADDY' OR p->>'ProductIdentity' IS DISTINCT FROM 'RAW_PADDY'
        OR COALESCE((p->>'DecimalPlaces')::int, -1) NOT BETWEEN 0 AND 18
        OR p->>'Unit' IS DISTINCT FROM 'mg/kg' OR COALESCE(p->>'Precedence','') NOT IN ('DIRECT_FIRST','GROUP_FIRST','UNTESTED_ONLY')
        OR p->>'Lower' IS NULL OR p->>'Upper' IS NULL OR p->>'Lower' !~ '^[0-9]{1,24}(\.[0-9]{1,18})?$'
        OR p->>'Upper' !~ '^[0-9]{1,24}(\.[0-9]{1,18})?$' OR (p->>'Lower')::numeric > (p->>'Upper')::numeric
    THEN RAISE EXCEPTION 'Invalid reviewed residue group' USING ERRCODE = '22023'; END IF;
    SELECT array_agg(value::uuid) INTO members FROM jsonb_array_elements_text(p->'SourceIds');
    IF cardinality(members) <> (SELECT count(DISTINCT x) FROM unnest(members) x)
        OR jsonb_array_length(p->'PackBindings') <> cardinality(members)
        OR EXISTS(SELECT 1 FROM unnest(members) member WHERE
            (SELECT count(*) FROM jsonb_array_elements(p->'PackBindings') b WHERE (b->>'SourceId')::uuid = member) <> 1
            OR NOT EXISTS(SELECT 1 FROM grainledger.capture_source_lots sl
                JOIN grainledger.capture_procurement_items i ON i.id = sl.procurement_item_id AND i.company_id = sl.company_id
                JOIN grainledger.capture_procurements procurement ON procurement.id = i.procurement_id AND procurement.company_id = i.company_id
                WHERE sl.id = member AND sl.company_id = (p->>'CompanyId')::uuid
                    AND procurement.received_at >= (p->>'EffectiveFrom')::timestamptz
                    AND (p->>'EffectiveTo' IS NULL OR procurement.received_at < (p->>'EffectiveTo')::timestamptz)))
        OR EXISTS(SELECT 1 FROM jsonb_array_elements(p->'PackBindings') b
            WHERE NOT grainledger.capture_residue_pack_binding_valid(
                p, (b->>'SourceId')::uuid, (b->>'PackVersionId')::uuid, (b->>'PackAdoptionId')::uuid, (b->>'FactorVersionId')::uuid))
        OR EXISTS(SELECT 1 FROM jsonb_array_elements_text(p->'SupportingResultIds') result WHERE NOT EXISTS(
            SELECT 1 FROM unnest(members) member WHERE grainledger.capture_residue_confirmed_result((p->>'CompanyId')::uuid, member, result::uuid, (p->>'SubstanceId')::uuid)))
    THEN RAISE EXCEPTION 'Group membership, pack binding or supporting evidence not applicable' USING ERRCODE = '22023'; END IF;
    IF EXISTS(SELECT 1 FROM grainledger.capture_residue_source_group_versions WHERE company_id = (p->>'CompanyId')::uuid
        AND code = p->>'Code' AND (substance_id <> (p->>'SubstanceId')::uuid OR payload->>'SchemaVersion' IS DISTINCT FROM '3')) THEN
        RAISE EXCEPTION 'Group code must retain schema and substance scope' USING ERRCODE = '23505';
    END IF;
    IF EXISTS(SELECT 1 FROM grainledger.capture_residue_source_group_versions WHERE company_id = (p->>'CompanyId')::uuid
        AND code = p->>'Code' AND version_no >= (p->>'VersionNo')::int) THEN
        RAISE EXCEPTION 'Group version must advance' USING ERRCODE = '23505';
    END IF;
    IF p->>'SupersedesId' IS NOT NULL THEN
        SELECT payload INTO previous FROM grainledger.capture_residue_source_group_versions WHERE id = (p->>'SupersedesId')::uuid;
        IF previous IS NULL OR previous->>'SchemaVersion' IS DISTINCT FROM '3'
            OR (previous->>'CompanyId')::uuid IS DISTINCT FROM (p->>'CompanyId')::uuid OR previous->>'Code' IS DISTINCT FROM p->>'Code'
            OR (previous->>'SubstanceId')::uuid IS DISTINCT FROM (p->>'SubstanceId')::uuid
            OR EXISTS(SELECT 1 FROM grainledger.capture_residue_source_group_versions WHERE (payload->>'SupersedesId')::uuid = (p->>'SupersedesId')::uuid)
        THEN RAISE EXCEPTION 'Invalid reviewed group supersession' USING ERRCODE = '23505'; END IF;
    END IF;
    INSERT INTO grainledger.capture_residue_source_group_versions VALUES((p->>'Id')::uuid, (p->>'CompanyId')::uuid, p->>'Code',
        (p->>'VersionNo')::int, (p->>'SubstanceId')::uuid, members, (p->>'EffectiveFrom')::timestamptz, (p->>'EffectiveTo')::timestamptz,
        a, (p->>'PublishedAt')::timestamptz, p);
END $$;
REVOKE ALL ON FUNCTION grainledger.capture_publish_residue_group(uuid, jsonb) FROM PUBLIC;

-- =============================================================================
-- 5. F12 Change Publication & Worker Discovery Updates
-- =============================================================================
ALTER TABLE grainledger.ledger_residue_changes DROP CONSTRAINT ledger_residue_changes_cause_kind_check;
ALTER TABLE grainledger.ledger_residue_changes ADD CONSTRAINT ledger_residue_changes_cause_kind_check CHECK (
    cause_kind IN ('REPORT_SELECTION','SOURCE_GROUP','PROFILE_PUBLISHED','PROFILE_RETIRED','POLICY_ADOPTION',
                   'PACK_PUBLISHED','PACK_ADOPTED','PROCESSING_COMMITTED','MATERIAL_CHANGED','REPORT_CONFIRMED')
);

DO $$
DECLARE c record;
BEGIN
    FOR c IN
        SELECT conname
        FROM pg_constraint
        WHERE conrelid = 'grainledger.ledger_residue_changes'::regclass
          AND contype = 'c'
          AND pg_get_constraintdef(oid) LIKE '%company_id IS NOT NULL%'
    LOOP
        EXECUTE format('ALTER TABLE grainledger.ledger_residue_changes DROP CONSTRAINT %I', c.conname);
    END LOOP;
END $$;

ALTER TABLE grainledger.ledger_residue_changes ADD CONSTRAINT ledger_residue_changes_company_scope_check CHECK (
    company_id IS NOT NULL OR cause_kind IN ('PROFILE_PUBLISHED', 'PROFILE_RETIRED', 'PACK_PUBLISHED')
);

CREATE OR REPLACE FUNCTION grainledger.ledger_residue_publication_journal() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, grainledger, pg_temp AS $$
DECLARE company uuid; actor uuid; subject uuid; version text; cause text;
    substances uuid[]; roots uuid[] := '{}'; sources uuid[] := '{}'; origin jsonb;
    effective_from timestamptz; effective_to timestamptz; known timestamptz := clock_timestamp();
    code text;
BEGIN
    PERFORM pg_advisory_xact_lock(714928352);
    actor := NEW.published_by;
    subject := NEW.id;
    effective_from := NEW.effective_from;
    effective_to := NEW.effective_to;
    IF TG_TABLE_NAME = 'capture_residue_report_selections' THEN
        company := NEW.company_id;
        cause := 'REPORT_SELECTION';
        version := '1';
        substances := ARRAY[NEW.substance_id];
        sources := ARRAY[NEW.source_id];
    ELSIF TG_TABLE_NAME = 'capture_residue_source_group_versions' THEN
        company := NEW.company_id;
        cause := 'SOURCE_GROUP';
        version := NEW.version_no::text;
        substances := ARRAY[NEW.substance_id];
        sources := NEW.source_ids;
        code := NEW.code;
    ELSIF TG_TABLE_NAME = 'catalog_residue_pack_versions' THEN
        company := NULL;
        cause := 'PACK_PUBLISHED';
        version := NEW.version_no::text;
        code := NEW.code;
        SELECT coalesce(array_agg(DISTINCT f.substance_id ORDER BY f.substance_id), '{}')
        INTO substances
        FROM grainledger.catalog_residue_factor_versions f
        WHERE f.id = ANY(NEW.factor_version_ids);
    ELSIF TG_TABLE_NAME = 'catalog_residue_pack_adoptions' THEN
        company := NEW.company_id;
        cause := 'PACK_ADOPTED';
        version := NEW.version_no::text;
        code := NEW.pack_code;
        SELECT coalesce(array_agg(DISTINCT f.substance_id ORDER BY f.substance_id), '{}')
        INTO substances
        FROM grainledger.catalog_residue_pack_versions pk
        JOIN grainledger.catalog_residue_factor_versions f
            ON f.id = ANY(pk.factor_version_ids || NEW.override_factor_version_ids)
        WHERE pk.id = NEW.pack_version_id;
    ELSE
        RAISE EXCEPTION 'Unsupported residue publication journal table %', TG_TABLE_NAME USING ERRCODE = '23514';
    END IF;
    SELECT coalesce(array_agg(DISTINCT s.lot_id ORDER BY s.lot_id), '{}') INTO roots
    FROM grainledger.capture_source_lots s WHERE s.company_id = company AND s.id = ANY(sources);
    origin := jsonb_strip_nulls(jsonb_build_object(
        'table', TG_TABLE_NAME, 'subjectId', subject,
        'code', code, 'sourceIds', to_jsonb(sources),
        'effectiveFrom', effective_from, 'effectiveTo', effective_to));
    INSERT INTO grainledger.ledger_residue_changes(company_id, cause_kind, subject_id, subject_version, phase,
        actor_id, origin, substance_ids, root_lot_ids, known_at, due_at)
    SELECT company, cause, subject, version, s.phase, actor, origin, substances, roots, known, s.due
    FROM (VALUES ('PUBLICATION', known), ('EFFECTIVE_FROM', effective_from), ('EFFECTIVE_TO', effective_to)) s(phase, due)
    WHERE s.phase = 'PUBLICATION' OR s.due > known;
    RETURN NEW;
END $$;
REVOKE ALL ON FUNCTION grainledger.ledger_residue_publication_journal() FROM PUBLIC;

CREATE TRIGGER residue_pack_journal AFTER INSERT ON grainledger.catalog_residue_pack_versions
    FOR EACH ROW EXECUTE FUNCTION grainledger.ledger_residue_publication_journal();
CREATE TRIGGER residue_pack_adoption_journal AFTER INSERT ON grainledger.catalog_residue_pack_adoptions
    FOR EACH ROW EXECUTE FUNCTION grainledger.ledger_residue_publication_journal();

CREATE OR REPLACE FUNCTION grainledger.ledger_residue_lot_job(job uuid, token uuid, gen integer, action text, target uuid, p jsonb) RETURNS jsonb
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, grainledger, pg_temp AS $$
DECLARE j grainledger.ledger_residue_changes; t grainledger.ledger_residue_change_targets;
    children uuid[]; seeds uuid[]; all_substances uuid[]; root_after uuid;
    f grainledger.ledger_residue_frontier; finished boolean; at_time timestamptz;
    revision text; evaluation uuid; snapshot jsonb; partition_row record; result jsonb; batch integer := coalesce((p->>'batchSize')::integer, 25);
BEGIN
    IF action IS NULL OR action NOT IN ('DISCOVER','NEXT','READ','APPEND','YIELD','RETRY','FINISH')
        OR jsonb_typeof(p) IS DISTINCT FROM 'object' OR batch NOT BETWEEN 1 AND 100 THEN
        RAISE EXCEPTION 'Invalid residue worker request' USING ERRCODE = '22023';
    END IF;
    IF action IN ('NEXT', 'READ') THEN
        j := grainledger.ledger_residue_job_check(job, token, gen);
    ELSE
        IF current_setting('transaction_isolation') <> 'read committed' THEN
            RAISE EXCEPTION 'Residue writes require READ COMMITTED' USING ERRCODE = '23514';
        END IF;
        PERFORM pg_advisory_xact_lock(714928352);
        PERFORM 1 FROM grainledger.ledger_residue_changes WHERE id = job FOR UPDATE;
        j := grainledger.ledger_residue_job_check(job, token, gen);
    END IF;
    IF action = 'DISCOVER' THEN
        IF j.discovery_complete THEN RETURN jsonb_build_object('discoveryComplete', true); END IF;
        IF NOT j.discovery_cursor ? 'substances' THEN
            all_substances := j.substance_ids;
            IF cardinality(all_substances) = 0 THEN
                SELECT coalesce(array_agg(DISTINCT substance ORDER BY substance), '{}') INTO all_substances FROM (
                    SELECT fv.substance_id substance
                    FROM grainledger.catalog_residue_pack_adoptions a
                    JOIN grainledger.catalog_residue_pack_versions pk ON pk.id = a.pack_version_id
                    JOIN grainledger.catalog_residue_factor_versions fv ON fv.id = ANY(pk.factor_version_ids || a.override_factor_version_ids)
                    WHERE a.company_id = j.company_id
                    UNION SELECT substance_id FROM grainledger.capture_residue_report_selections WHERE company_id = j.company_id
                    UNION SELECT substance_id FROM grainledger.capture_residue_source_group_versions WHERE company_id = j.company_id
                    UNION SELECT substance_id FROM grainledger.capture_lab_results WHERE company_id = j.company_id AND substance_id IS NOT NULL
                ) a;
            END IF;
            j.discovery_cursor := j.discovery_cursor || jsonb_build_object('substances', to_jsonb(all_substances));
        END IF;
        IF NOT coalesce((j.discovery_cursor->>'seedsDone')::boolean, false) THEN
            root_after := (j.discovery_cursor->>'rootAfter')::uuid;
            SELECT coalesce(array_agg(id ORDER BY id), '{}') INTO seeds FROM (
                SELECT l.id FROM grainledger.ledger_lots l WHERE (root_after IS NULL OR l.id > root_after)
                    AND (j.company_id IS NULL OR l.owner_id = j.company_id) AND (
                        l.id = ANY(j.root_lot_ids) OR
                        coalesce((j.origin->>'cutover')::boolean, false) OR
                        j.cause_kind IN ('PACK_PUBLISHED', 'PACK_ADOPTED') AND EXISTS(
                            SELECT 1 FROM grainledger.catalog_residue_pack_adoptions a
                            WHERE a.company_id = l.owner_id AND a.pack_code = j.origin->>'code') OR
                        j.cause_kind = 'REPORT_SELECTION' AND EXISTS(
                            SELECT 1 FROM grainledger.capture_residue_report_selections s JOIN grainledger.capture_source_lots sl ON sl.id = s.source_id
                            WHERE s.id = j.subject_id AND sl.lot_id = l.id AND sl.company_id = l.owner_id) OR
                        j.cause_kind = 'SOURCE_GROUP' AND EXISTS(
                            SELECT 1 FROM grainledger.capture_residue_source_group_versions g JOIN grainledger.capture_source_lots sl ON sl.id = ANY(g.source_ids)
                            WHERE g.company_id = l.owner_id AND g.code = j.origin->>'code' AND sl.lot_id = l.id AND sl.company_id = g.company_id) OR
                        j.cause_kind = 'REPORT_CONFIRMED' AND EXISTS(
                            SELECT 1 FROM grainledger.capture_lab_confirmed_associations a JOIN grainledger.capture_samples s ON s.id = a.sample_id
                                JOIN grainledger.capture_source_lots sl ON sl.id = s.source_lot_id
                            WHERE a.confirmation_id = j.subject_id AND a.company_id = l.owner_id AND s.company_id = l.owner_id
                                AND sl.company_id = l.owner_id AND sl.lot_id = l.id)
                    ) ORDER BY l.id LIMIT batch
            ) root_page;
            INSERT INTO grainledger.ledger_residue_frontier(change_id, lot_id) SELECT job, unnest(seeds) ON CONFLICT DO NOTHING;
            j.discovery_cursor := j.discovery_cursor || jsonb_build_object('seedsDone', cardinality(seeds) < batch);
            IF cardinality(seeds) > 0 THEN j.discovery_cursor := j.discovery_cursor || jsonb_build_object('rootAfter', seeds[cardinality(seeds)]); END IF;
        END IF;
        SELECT * INTO f FROM grainledger.ledger_residue_frontier WHERE change_id = job AND NOT expanded ORDER BY lot_id LIMIT 1;
        IF f.lot_id IS NOT NULL THEN
            SELECT coalesce(array_agg(id ORDER BY id), '{}') INTO children FROM (
                SELECT DISTINCT child.id FROM (
                    SELECT e.output_lot_id id FROM grainledger.ledger_custody_edges e WHERE e.input_lot_id = f.lot_id
                    UNION
                    SELECT l.id FROM grainledger.ledger_events e
                        CROSS JOIN LATERAL jsonb_array_elements(coalesce(e.details->'resolvedInputs', e.details->'content'->'inputs', '[]')) i
                        JOIN grainledger.ledger_lots l ON l.operation_id = e.operation_id
                        WHERE e.kind IN ('DRYING','MILLING','MERGE','BLENDING','BAGGING') AND (i->>'lotId')::uuid = f.lot_id
                ) child JOIN grainledger.ledger_lots l ON l.id = child.id
                WHERE (f.child_after IS NULL OR child.id > f.child_after) AND (j.company_id IS NULL OR l.owner_id = j.company_id)
                ORDER BY child.id LIMIT batch
            ) child_page;
            INSERT INTO grainledger.ledger_residue_frontier(change_id, lot_id) SELECT job, unnest(children) ON CONFLICT DO NOTHING;
            UPDATE grainledger.ledger_residue_frontier SET expanded = cardinality(children) < batch,
                child_after = CASE WHEN cardinality(children) > 0 THEN children[cardinality(children)] ELSE child_after END
            WHERE change_id = job AND lot_id = f.lot_id;
            SELECT coalesce(array_agg(value::uuid ORDER BY value::uuid), '{}') INTO all_substances
            FROM jsonb_array_elements_text(j.discovery_cursor->'substances');
            FOR partition_row IN SELECT (n - 1) / 200 panel_no, array_agg(substance ORDER BY substance) substances
                FROM unnest(all_substances) WITH ORDINALITY s(substance, n) GROUP BY (n - 1) / 200
            LOOP
                INSERT INTO grainledger.ledger_residue_change_targets(change_id, company_id, target_kind, target_id, context_key, relationship_basis, substance_ids)
                SELECT job, l.owner_id, 'LOT', l.id, 'panel:' || md5(partition_row.substances::text), 'MATERIAL', partition_row.substances
                FROM grainledger.ledger_lots l WHERE l.id = f.lot_id ON CONFLICT DO NOTHING;
            END LOOP;
        END IF;
        finished := coalesce((j.discovery_cursor->>'seedsDone')::boolean, false) AND NOT EXISTS(
            SELECT 1 FROM grainledger.ledger_residue_frontier WHERE change_id = job AND NOT expanded);
        UPDATE grainledger.ledger_residue_changes SET discovery_cursor = j.discovery_cursor, discovery_complete = finished,
            lease_until = clock_timestamp() + interval '60 seconds', updated_at = clock_timestamp() WHERE id = job;
        RETURN jsonb_build_object('discoveryComplete', finished);
    ELSIF action = 'NEXT' THEN
        SELECT coalesce(jsonb_agg(id ORDER BY id), '[]') INTO result FROM (
            SELECT id FROM grainledger.ledger_residue_change_targets WHERE change_id = job AND target_kind = 'LOT' AND state <> 'COMPLETED'
            ORDER BY id LIMIT batch) page;
        RETURN result;
    ELSIF action IN ('READ', 'APPEND') THEN
        SELECT * INTO t FROM grainledger.ledger_residue_change_targets WHERE id = target AND change_id = job AND target_kind = 'LOT';
        IF t.id IS NULL THEN RAISE EXCEPTION 'Residue job target mismatch' USING ERRCODE = '42501'; END IF;
        at_time := clock_timestamp();
        revision := grainledger.ledger_residue_basis(t.target_id, at_time);
        IF action = 'READ' THEN
            RETURN jsonb_build_object('lotId', t.target_id, 'companyId', t.company_id, 'substanceIds', t.substance_ids,
                'graph', grainledger.ledger_residue_graph_core(t.target_id), 'revision', revision, 'snapshotAt', at_time);
        END IF;
        IF revision IS DISTINCT FROM p->>'revision' THEN RAISE EXCEPTION 'Residue basis changed' USING ERRCODE = '40001'; END IF;
        snapshot := p->'snapshot';
        IF snapshot->>'lotId' IS DISTINCT FROM t.target_id::text OR snapshot->>'companyId' IS DISTINCT FROM t.company_id::text
            OR snapshot->>'engineVersion' IS DISTINCT FROM 'residue-flow-as-received-3'
            OR snapshot->>'snapshotAt' IS NULL OR (snapshot->>'snapshotAt')::timestamptz < j.known_at
            OR (snapshot->>'snapshotAt')::timestamptz > at_time OR jsonb_typeof(snapshot->'results') IS DISTINCT FROM 'array'
            OR EXISTS(SELECT 1 FROM jsonb_array_elements(snapshot->'results') r
                WHERE coalesce(r->>'status', '') NOT IN ('COMPLETE', 'UNRESOLVED')
                    OR r->>'status' = 'COMPLETE' AND (coalesce(r->>'lower', '') !~ '^[0-9]+(\.[0-9]+)?$'
                        OR coalesce(r->>'upper', '') !~ '^[0-9]+(\.[0-9]+)?$' OR r->>'unit' IS DISTINCT FROM 'mg/kg')
                    OR r->>'status' = 'COMPLETE' AND CASE WHEN r->>'lower' ~ '^[0-9]+(\.[0-9]+)?$' AND r->>'upper' ~ '^[0-9]+(\.[0-9]+)?$'
                        THEN (r->>'lower')::numeric > (r->>'upper')::numeric ELSE false END
                    OR r->>'status' = 'UNRESOLVED' AND (r->>'lower' IS NOT NULL OR r->>'upper' IS NOT NULL))
            OR (SELECT array_agg((r->>'substanceId')::uuid ORDER BY (r->>'substanceId')::uuid) FROM jsonb_array_elements(snapshot->'results') r)
                IS DISTINCT FROM t.substance_ids
        THEN RAISE EXCEPTION 'Invalid system residue snapshot' USING ERRCODE = '22023'; END IF;
        SELECT id INTO evaluation FROM grainledger.ledger_residue_evaluations WHERE change_target_id = t.id AND dependency_revision = revision;
        IF evaluation IS NULL THEN
            evaluation := gen_random_uuid();
            snapshot := snapshot || jsonb_build_object('id', evaluation, 'persistedAt', at_time, 'createdByKind', 'SYSTEM',
                'changeId', job, 'targetEntryId', t.id, 'dependencyRevision', revision);
            INSERT INTO grainledger.ledger_residue_evaluations(id, lot_id, actor_id, request, snapshot, persisted_at, change_target_id, dependency_revision)
            VALUES(evaluation, t.target_id, NULL, jsonb_build_object('substanceIds', t.substance_ids), snapshot, at_time, t.id, revision);
            INSERT INTO grainledger.ledger_residue_risk_events(target_entry_id, dependency_revision, assessment_status, snapshot_at, evaluation_id, snapshot)
            VALUES(t.id, revision, CASE WHEN EXISTS(SELECT 1 FROM jsonb_array_elements(snapshot->'results') r WHERE r->>'status' <> 'COMPLETE')
                THEN 'UNRESOLVED' ELSE 'COMPLETE' END, (snapshot->>'snapshotAt')::timestamptz, evaluation, snapshot);
            INSERT INTO grainledger.ledger_residue_current(lot_id, panel, evaluation_id, snapshot_at, dependency_revision)
            VALUES(t.target_id, t.context_key, evaluation, (snapshot->>'snapshotAt')::timestamptz, revision)
            ON CONFLICT(lot_id, panel) DO UPDATE SET evaluation_id = excluded.evaluation_id, snapshot_at = excluded.snapshot_at, dependency_revision = excluded.dependency_revision
                WHERE excluded.snapshot_at >= ledger_residue_current.snapshot_at;
        END IF;
        UPDATE grainledger.ledger_residue_change_targets SET state = 'COMPLETED', evaluation_id = evaluation,
            dependency_revision = revision, last_error = NULL, updated_at = at_time WHERE id = t.id;
        UPDATE grainledger.ledger_residue_changes SET lease_until = clock_timestamp() + interval '60 seconds', updated_at = clock_timestamp() WHERE id = job;
        RETURN jsonb_build_object('evaluationId', evaluation);
    ELSIF action = 'FINISH' THEN
        finished := j.discovery_complete AND NOT EXISTS(SELECT 1 FROM grainledger.ledger_residue_change_targets WHERE change_id = job AND state <> 'COMPLETED');
        IF finished THEN UPDATE grainledger.ledger_residue_changes SET state = 'COMPLETED', lease_id = NULL, lease_until = NULL, last_error = NULL, updated_at = clock_timestamp() WHERE id = job; END IF;
        RETURN jsonb_build_object('completed', finished);
    ELSE
        UPDATE grainledger.ledger_residue_changes SET state = CASE WHEN action = 'RETRY' THEN 'FAILED_RETRYABLE' ELSE 'PENDING' END,
            lease_id = NULL, lease_until = NULL, due_at = clock_timestamp() + CASE WHEN action = 'RETRY' THEN interval '5 seconds' ELSE interval '0 seconds' END,
            last_error = CASE WHEN action = 'RETRY' THEN 'F12_RETRY_REQUIRED' ELSE NULL END, updated_at = clock_timestamp() WHERE id = job;
        RETURN '{}'::jsonb;
    END IF;
END $$;
REVOKE ALL ON FUNCTION grainledger.ledger_residue_lot_job(uuid, uuid, integer, text, uuid, jsonb) FROM PUBLIC;
