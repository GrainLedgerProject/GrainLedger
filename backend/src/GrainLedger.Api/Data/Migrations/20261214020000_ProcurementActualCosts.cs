using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace GrainLedger.Api.Data.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261214020000_ProcurementActualCosts")]
public sealed class ProcurementActualCosts : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE grainledger.capture_procurement_cost_records (
            id uuid PRIMARY KEY,
            company_id uuid NOT NULL,
            procurement_id uuid NOT NULL,
            procurement_item_id uuid,
            category varchar(16) NOT NULL CHECK(category IN ('PURCHASE','TRANSPORT','HANDLING','OTHER')),
            status varchar(8) NOT NULL CHECK(status IN ('ACTIVE','VOID')),
            current_revision integer NOT NULL CHECK(current_revision > 0),
            UNIQUE(company_id,id),
            FOREIGN KEY(company_id,procurement_id) REFERENCES grainledger.capture_procurements(company_id,id) ON DELETE RESTRICT,
            FOREIGN KEY(company_id,procurement_item_id) REFERENCES grainledger.capture_procurement_items(company_id,id) ON DELETE RESTRICT,
            CHECK((category='PURCHASE') = (procurement_item_id IS NOT NULL))
        );
        CREATE INDEX "IX_capture_procurement_cost_records_company_id_procurement_id"
            ON grainledger.capture_procurement_cost_records(company_id,procurement_id);
        CREATE UNIQUE INDEX capture_ux_cost_active_purchase ON grainledger.capture_procurement_cost_records(procurement_item_id)
            WHERE category='PURCHASE' AND status='ACTIVE';
        CREATE TABLE grainledger.capture_procurement_cost_revisions (
            cost_record_id uuid NOT NULL,
            revision_no integer NOT NULL CHECK(revision_no>0),
            company_id uuid NOT NULL,
            action varchar(8) NOT NULL CHECK(action IN ('CREATE','REVISE','VOID')),
            currency varchar(3) NOT NULL CHECK(currency='VND'),
            quantity_basis_kg numeric(20,6),
            unit_price_per_kg numeric(20,6),
            amount numeric(20,0) NOT NULL CHECK(amount>=0),
            occurred_on date NOT NULL,
            description varchar(2000),
            evidence_ref varchar(500),
            reason varchar(2000),
            recorded_by uuid NOT NULL REFERENCES grainledger.identity_users("Id") ON DELETE RESTRICT,
            recorded_at timestamptz NOT NULL,
            event_id uuid NOT NULL REFERENCES grainledger.capture_business_events(id) ON DELETE RESTRICT,
            PRIMARY KEY(cost_record_id,revision_no),
            FOREIGN KEY(company_id,cost_record_id) REFERENCES grainledger.capture_procurement_cost_records(company_id,id) ON DELETE RESTRICT,
            CHECK(quantity_basis_kg IS NULL OR quantity_basis_kg>0),
            CHECK(unit_price_per_kg IS NULL OR unit_price_per_kg>=0),
            CHECK((action='CREATE' AND revision_no=1) OR (action<>'CREATE' AND revision_no>1)),
            CHECK(action='CREATE' OR coalesce(length(btrim(reason)),0)>0)
        );
        CREATE UNIQUE INDEX capture_ux_cost_revision_event ON grainledger.capture_procurement_cost_revisions(event_id);
        ALTER TABLE grainledger.capture_procurement_cost_records ADD CONSTRAINT capture_fk_cost_current_revision
            FOREIGN KEY(id,current_revision) REFERENCES grainledger.capture_procurement_cost_revisions(cost_record_id,revision_no)
            DEFERRABLE INITIALLY DEFERRED;

        CREATE FUNCTION grainledger.capture_cost_revision_immutable() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            RAISE EXCEPTION 'Cost revisions are immutable; append a new revision' USING ERRCODE='23514';
        END $$;
        CREATE TRIGGER capture_cost_revision_immutable BEFORE UPDATE OR DELETE ON grainledger.capture_procurement_cost_revisions
            FOR EACH ROW EXECUTE FUNCTION grainledger.capture_cost_revision_immutable();
        CREATE FUNCTION grainledger.capture_cost_record_guard() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            IF TG_OP='DELETE' THEN RAISE EXCEPTION 'Cost history cannot be deleted' USING ERRCODE='23514'; END IF;
            IF NEW.id IS DISTINCT FROM OLD.id OR NEW.company_id IS DISTINCT FROM OLD.company_id
               OR NEW.procurement_id IS DISTINCT FROM OLD.procurement_id OR NEW.procurement_item_id IS DISTINCT FROM OLD.procurement_item_id
               OR NEW.category IS DISTINCT FROM OLD.category OR OLD.status='VOID' OR NEW.current_revision<>OLD.current_revision+1
            THEN RAISE EXCEPTION 'Only the next cost revision may update its projection' USING ERRCODE='23514'; END IF;
            RETURN NEW;
        END $$;
        CREATE TRIGGER capture_cost_record_guard BEFORE UPDATE OR DELETE ON grainledger.capture_procurement_cost_records
            FOR EACH ROW EXECUTE FUNCTION grainledger.capture_cost_record_guard();
        CREATE FUNCTION grainledger.capture_cost_package_guard() RETURNS trigger LANGUAGE plpgsql AS $$
        DECLARE c grainledger.capture_procurement_cost_records; r grainledger.capture_procurement_cost_revisions;
                prior grainledger.capture_procurement_cost_revisions; expected numeric;
        BEGIN
            IF TG_TABLE_NAME='capture_procurement_cost_records' THEN
                SELECT * INTO c FROM grainledger.capture_procurement_cost_records WHERE id=NEW.id;
            ELSE
                SELECT * INTO c FROM grainledger.capture_procurement_cost_records WHERE id=NEW.cost_record_id;
            END IF;
            SELECT * INTO r FROM grainledger.capture_procurement_cost_revisions WHERE cost_record_id=c.id AND revision_no=c.current_revision;
            IF r.cost_record_id IS NULL OR r.company_id<>c.company_id
               OR c.current_revision<>(SELECT count(*) FROM grainledger.capture_procurement_cost_revisions WHERE cost_record_id=c.id)
               OR (c.status='VOID') IS DISTINCT FROM (r.action='VOID')
            THEN RAISE EXCEPTION 'Incomplete cost revision package' USING ERRCODE='23514'; END IF;
            IF r.action='VOID' THEN
                SELECT * INTO prior FROM grainledger.capture_procurement_cost_revisions
                    WHERE cost_record_id=c.id AND revision_no=r.revision_no-1;
                IF prior.cost_record_id IS NULL OR prior.action='VOID'
                   OR (r.quantity_basis_kg,r.unit_price_per_kg,r.amount,r.occurred_on,r.description,r.evidence_ref)
                      IS DISTINCT FROM (prior.quantity_basis_kg,prior.unit_price_per_kg,prior.amount,prior.occurred_on,prior.description,prior.evidence_ref)
                THEN RAISE EXCEPTION 'Void must retain the recorded cost facts' USING ERRCODE='23514'; END IF;
            END IF;
            IF c.category='PURCHASE' THEN
                SELECT net_mass_kg INTO expected FROM grainledger.capture_procurement_items
                    WHERE id=c.procurement_item_id AND company_id=c.company_id AND procurement_id=c.procurement_id;
                IF expected IS NULL OR r.quantity_basis_kg IS DISTINCT FROM expected OR r.unit_price_per_kg IS NULL
                   OR r.amount<>round(expected*r.unit_price_per_kg,0)
                   OR (r.unit_price_per_kg=0 AND coalesce(length(btrim(r.description)),0)=0)
                THEN RAISE EXCEPTION 'Invalid purchase cost basis or amount' USING ERRCODE='23514'; END IF;
            ELSE
                IF r.quantity_basis_kg IS NOT NULL OR r.unit_price_per_kg IS NOT NULL OR r.amount<=0
                   OR (c.category='OTHER' AND coalesce(length(btrim(r.description)),0)=0)
                THEN RAISE EXCEPTION 'Invalid additional expense' USING ERRCODE='23514'; END IF;
            END IF;
            IF NOT EXISTS(SELECT 1 FROM grainledger.capture_business_events e WHERE e.id=r.event_id AND e.company_id=c.company_id AND e.actor_id=r.recorded_by
                AND e.event_type='PROCUREMENT_COST_'||r.action)
            THEN RAISE EXCEPTION 'Cost event scope mismatch' USING ERRCODE='23514'; END IF;
            RETURN NULL;
        END $$;
        CREATE CONSTRAINT TRIGGER capture_cost_record_package AFTER INSERT OR UPDATE ON grainledger.capture_procurement_cost_records
            DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION grainledger.capture_cost_package_guard();
        CREATE CONSTRAINT TRIGGER capture_cost_revision_package AFTER INSERT ON grainledger.capture_procurement_cost_revisions
            DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION grainledger.capture_cost_package_guard();
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => throw new NotSupportedException("Use a reviewed forward migration to preserve cost history.");
}
