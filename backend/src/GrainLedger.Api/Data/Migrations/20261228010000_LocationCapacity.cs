using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace GrainLedger.Api.Data.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261228010000_LocationCapacity")]
public sealed class LocationCapacity : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE grainledger.ledger_locations
            ADD COLUMN IF NOT EXISTS capacity_kg numeric(18,6);

        ALTER TABLE grainledger.ledger_locations
            DROP CONSTRAINT IF EXISTS ledger_locations_capacity_kg_check;

        ALTER TABLE grainledger.ledger_locations
            ADD CONSTRAINT ledger_locations_capacity_kg_check
            CHECK (capacity_kg IS NULL OR capacity_kg > 0);

        DO $$
        BEGIN
            IF to_regprocedure('grainledger.ledger_command_before_location_capacity(uuid,text,jsonb)') IS NULL THEN
                ALTER FUNCTION grainledger.ledger_command(uuid,text,jsonb)
                    RENAME TO ledger_command_before_location_capacity;
            END IF;
            IF to_regprocedure('grainledger.ledger_read_before_location_capacity(uuid,text,jsonb)') IS NULL THEN
                ALTER FUNCTION grainledger.ledger_read(uuid,text,jsonb)
                    RENAME TO ledger_read_before_location_capacity;
            END IF;
        END $$;

        REVOKE ALL ON FUNCTION grainledger.ledger_command_before_location_capacity(uuid,text,jsonb) FROM PUBLIC;
        REVOKE ALL ON FUNCTION grainledger.ledger_read_before_location_capacity(uuid,text,jsonb) FROM PUBLIC;

        CREATE OR REPLACE FUNCTION grainledger.ledger_command(a uuid, action text, p jsonb) RETURNS jsonb
            LANGUAGE plpgsql SECURITY DEFINER
            SET search_path TO 'pg_catalog', 'grainledger', 'pg_temp'
            AS $$
        DECLARE
            v_result jsonb;
            has_cap boolean := false;
            has_cap_kg boolean := false;
            has_cap_alias boolean := false;
            cap_kg numeric := NULL;
            cap_alias numeric := NULL;
            parsed_cap numeric := NULL;
            saved_cap numeric := NULL;
            on_hand numeric := 0;
            raw_text text;
            v_location_id uuid;
        BEGIN
            IF action IN ('locations', 'locations_update') THEN
                has_cap_kg := p ? 'capacityKg';
                has_cap_alias := p ? 'capacity';
                has_cap := has_cap_kg OR has_cap_alias;

                IF has_cap_kg AND jsonb_typeof(p->'capacityKg') IS DISTINCT FROM 'null' THEN
                    IF jsonb_typeof(p->'capacityKg') = 'number' THEN
                        raw_text := p->>'capacityKg';
                    ELSIF jsonb_typeof(p->'capacityKg') = 'string'
                        AND (p->>'capacityKg') ~ '^\s*[+-]?([0-9]+(\.[0-9]+)?|\.[0-9]+)\s*$' THEN
                        raw_text := trim(p->>'capacityKg');
                    ELSE
                        RAISE EXCEPTION 'Location capacity must be a positive number' USING ERRCODE='22023';
                    END IF;
                    BEGIN
                        cap_kg := raw_text::numeric;
                    EXCEPTION WHEN numeric_value_out_of_range OR invalid_text_representation THEN
                        RAISE EXCEPTION 'Location capacity must be a positive number' USING ERRCODE='22023';
                    END;
                    IF cap_kg <= 0 OR cap_kg >= 1000000000000 OR round(cap_kg, 6) <> cap_kg THEN
                        RAISE EXCEPTION 'Location capacity must be greater than zero' USING ERRCODE='22023';
                    END IF;
                END IF;

                IF has_cap_alias AND jsonb_typeof(p->'capacity') IS DISTINCT FROM 'null' THEN
                    IF jsonb_typeof(p->'capacity') = 'number' THEN
                        raw_text := p->>'capacity';
                    ELSIF jsonb_typeof(p->'capacity') = 'string'
                        AND (p->>'capacity') ~ '^\s*[+-]?([0-9]+(\.[0-9]+)?|\.[0-9]+)\s*$' THEN
                        raw_text := trim(p->>'capacity');
                    ELSE
                        RAISE EXCEPTION 'Location capacity must be a positive number' USING ERRCODE='22023';
                    END IF;
                    BEGIN
                        cap_alias := raw_text::numeric;
                    EXCEPTION WHEN numeric_value_out_of_range OR invalid_text_representation THEN
                        RAISE EXCEPTION 'Location capacity must be a positive number' USING ERRCODE='22023';
                    END;
                    IF cap_alias <= 0 OR cap_alias >= 1000000000000 OR round(cap_alias, 6) <> cap_alias THEN
                        RAISE EXCEPTION 'Location capacity must be greater than zero' USING ERRCODE='22023';
                    END IF;
                END IF;

                IF has_cap_kg AND has_cap_alias AND cap_kg IS DISTINCT FROM cap_alias THEN
                    RAISE EXCEPTION 'Conflicting capacity and capacityKg values' USING ERRCODE='22023';
                END IF;

                parsed_cap := CASE WHEN has_cap_kg THEN cap_kg ELSE cap_alias END;

                v_result := grainledger.ledger_command_before_location_capacity(a, action, p);
                v_location_id := (v_result->>'id')::uuid;

                IF has_cap THEN
                    IF action = 'locations_update' AND parsed_cap IS NOT NULL THEN
                        SELECT coalesce(sum(pos.quantity_kg), 0) INTO on_hand
                        FROM grainledger.ledger_positions pos
                        JOIN grainledger.ledger_locations lc ON lc.id = pos.location_id
                        LEFT JOIN grainledger.ledger_mixed_bulk_pools pool ON pool.location_id = lc.id
                        WHERE pos.location_id = v_location_id
                          AND pos.quantity_kg > 0
                          AND (NOT lc.mixed_bulk OR pool.lot_id = pos.lot_id);
                        IF on_hand > parsed_cap THEN
                            RAISE EXCEPTION 'Location capacity cannot be less than current on-hand stock' USING ERRCODE='23514';
                        END IF;
                    END IF;
                    UPDATE grainledger.ledger_locations
                    SET capacity_kg = parsed_cap
                    WHERE id = v_location_id
                      AND capacity_kg IS DISTINCT FROM parsed_cap;
                END IF;

                SELECT capacity_kg INTO saved_cap
                FROM grainledger.ledger_locations
                WHERE id = v_location_id;

                v_result := (v_result - 'capacity_kg') || jsonb_build_object('capacityKg', saved_cap);
                RETURN v_result;
            END IF;

            RETURN grainledger.ledger_command_before_location_capacity(a, action, p);
        END $$;

        CREATE OR REPLACE FUNCTION grainledger.ledger_read(a uuid, action text, p jsonb) RETURNS jsonb
            LANGUAGE plpgsql SECURITY DEFINER
            SET search_path TO 'pg_catalog', 'grainledger', 'pg_temp'
            AS $$
        DECLARE
            result jsonb;
        BEGIN
            result := grainledger.ledger_read_before_location_capacity(a, action, p);
            IF action IN ('setup', 'lookups') THEN
                result := jsonb_set(result, '{locations}', coalesce((
                    SELECT jsonb_agg(
                        (entry.value - 'capacity_kg') || jsonb_build_object('capacityKg', lc.capacity_kg)
                        ORDER BY entry.ordinal
                    )
                    FROM jsonb_array_elements(coalesce(result->'locations', '[]'::jsonb)) WITH ORDINALITY entry(value, ordinal)
                    JOIN grainledger.ledger_locations lc ON lc.id = (entry.value->>'id')::uuid
                ), '[]'::jsonb), true);
            END IF;
            RETURN result;
        END $$;

        REVOKE ALL ON FUNCTION grainledger.ledger_command(uuid,text,jsonb) FROM PUBLIC;
        REVOKE ALL ON FUNCTION grainledger.ledger_read(uuid,text,jsonb) FROM PUBLIC;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP FUNCTION IF EXISTS grainledger.ledger_command(uuid,text,jsonb);
        DROP FUNCTION IF EXISTS grainledger.ledger_read(uuid,text,jsonb);

        DO $$
        BEGIN
            IF to_regprocedure('grainledger.ledger_command_before_location_capacity(uuid,text,jsonb)') IS NOT NULL THEN
                ALTER FUNCTION grainledger.ledger_command_before_location_capacity(uuid,text,jsonb)
                    RENAME TO ledger_command;
            END IF;
            IF to_regprocedure('grainledger.ledger_read_before_location_capacity(uuid,text,jsonb)') IS NOT NULL THEN
                ALTER FUNCTION grainledger.ledger_read_before_location_capacity(uuid,text,jsonb)
                    RENAME TO ledger_read;
            END IF;
        END $$;

        ALTER TABLE grainledger.ledger_locations
            DROP CONSTRAINT IF EXISTS ledger_locations_capacity_kg_check;
        ALTER TABLE grainledger.ledger_locations
            DROP COLUMN IF EXISTS capacity_kg;
        """);
}
