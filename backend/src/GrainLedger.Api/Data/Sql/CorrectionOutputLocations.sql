-- Review the recorded source positions separately from the intended replacement destinations.
-- The existing correction command still requires exact current original positions and the
-- exact replacement version. Commit atomically reverses the old outputs and posts the new ones.
CREATE OR REPLACE FUNCTION grainledger.ledger_review_replacement(a uuid, corr uuid, replacement uuid, reviewed uuid, physical_positions jsonb) RETURNS void
    LANGUAGE plpgsql
    SET search_path TO 'pg_catalog', 'grainledger', 'pg_temp'
    AS $$
DECLARE
    original grainledger.ledger_operations;
    replacement_draft grainledger.ledger_operations;
    output jsonb;
    destination grainledger.ledger_locations;
BEGIN
    SELECT op.* INTO STRICT original
    FROM grainledger.ledger_corrections c JOIN grainledger.ledger_operations op ON op.id=c.operation_id
    WHERE c.id=corr;
    PERFORM grainledger.ledger_require_active_operation(replacement);
    SELECT * INTO STRICT replacement_draft FROM grainledger.ledger_operations
    WHERE id=replacement FOR UPDATE;
    PERFORM grainledger.ledger_require_staff(a,original.facility_id,ARRAY['MillManager']);

    IF replacement_draft.status<>'DRAFT'
       OR replacement_draft.owner_id<>original.owner_id
       OR replacement_draft.facility_id<>original.facility_id
       OR replacement_draft.version IS DISTINCT FROM reviewed THEN
        RAISE EXCEPTION 'Replacement review stale or outside original owner/facility'
            USING ERRCODE='23514';
    END IF;
    FOR output IN SELECT value FROM jsonb_array_elements(replacement_draft.content->'outputs') LOOP
        PERFORM grainledger.ledger_require_active_location((output->>'locationId')::uuid);
        SELECT * INTO STRICT destination FROM grainledger.ledger_locations
        WHERE id=(output->>'locationId')::uuid FOR SHARE;
        IF NOT EXISTS (
            SELECT 1 FROM jsonb_array_elements(physical_positions) pos
            WHERE pos->>'locationId'=output->>'locationId'
        ) AND (destination.facility_id<>original.facility_id OR destination.kind='ISOLATION') THEN
            RAISE EXCEPTION 'Replacement output requires a non-isolation location in the original facility'
                USING ERRCODE='23514';
        END IF;
        PERFORM grainledger.ledger_require_staff(a,destination.facility_id,ARRAY['MillManager']);
    END LOOP;
    UPDATE grainledger.ledger_corrections
    SET replacement_operation_id=replacement_draft.id,
        replacement_version=replacement_draft.version,
        replacement_content=replacement_draft.content
    WHERE id=corr;
END $$;
