using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace GrainLedger.Api.Data.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261214030000_FarmerDeclarations")]
public sealed class FarmerDeclarations : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE grainledger.capture_farmer_access_links (
          id uuid PRIMARY KEY, company_id uuid NOT NULL REFERENCES grainledger.identity_organizations("Id"),
          farmer_id uuid NOT NULL, user_id uuid NOT NULL REFERENCES grainledger.identity_users("Id"),
          status text NOT NULL CHECK(status IN ('ACTIVE','REVOKED')), version integer NOT NULL CHECK(version>0),
          granted_by uuid NOT NULL REFERENCES grainledger.identity_users("Id"), granted_at timestamptz NOT NULL,
          UNIQUE(company_id,farmer_id,user_id), UNIQUE(company_id,id),
          FOREIGN KEY(company_id,farmer_id) REFERENCES grainledger.capture_farmers(company_id,id));
        CREATE TABLE grainledger.capture_farmer_access_invitations (
          id uuid PRIMARY KEY, company_id uuid NOT NULL REFERENCES grainledger.identity_organizations("Id"), farmer_id uuid NOT NULL,
          email text NOT NULL CHECK(length(email) BETWEEN 3 AND 320), token_hash text NOT NULL UNIQUE CHECK(length(token_hash)=64),
          status text NOT NULL CHECK(status IN ('PENDING','ACCEPTED','REVOKED')),
          invited_by uuid NOT NULL REFERENCES grainledger.identity_users("Id"), expires_at timestamptz NOT NULL,
          created_at timestamptz NOT NULL, accepted_by uuid REFERENCES grainledger.identity_users("Id"), link_id uuid,
          FOREIGN KEY(company_id,farmer_id) REFERENCES grainledger.capture_farmers(company_id,id),
          FOREIGN KEY(company_id,link_id) REFERENCES grainledger.capture_farmer_access_links(company_id,id));
        CREATE TABLE grainledger.capture_farmer_plot_season_assignments (
          id uuid PRIMARY KEY, company_id uuid NOT NULL REFERENCES grainledger.identity_organizations("Id"), access_link_id uuid NOT NULL,
          plot_season_id uuid NOT NULL, starts_on date NOT NULL, ends_on date NOT NULL CHECK(ends_on>=starts_on),
          status text NOT NULL CHECK(status IN ('ACTIVE','REVOKED')), version integer NOT NULL CHECK(version>0),
          assigned_by uuid NOT NULL REFERENCES grainledger.identity_users("Id"), assigned_at timestamptz NOT NULL,
          UNIQUE(company_id,id), FOREIGN KEY(company_id,access_link_id) REFERENCES grainledger.capture_farmer_access_links(company_id,id),
          FOREIGN KEY(company_id,plot_season_id) REFERENCES grainledger.capture_plot_seasons(company_id,id));
        CREATE UNIQUE INDEX capture_farmer_active_assignment ON grainledger.capture_farmer_plot_season_assignments(access_link_id,plot_season_id) WHERE status='ACTIVE';
        CREATE TABLE grainledger.capture_farmer_spray_submissions (
          id uuid PRIMARY KEY, company_id uuid NOT NULL REFERENCES grainledger.identity_organizations("Id"), assignment_id uuid NOT NULL,
          farmer_user_id uuid NOT NULL REFERENCES grainledger.identity_users("Id"),
          status text NOT NULL CHECK(status IN ('DRAFT','SUBMITTED','NEEDS_INFORMATION','ACCEPTED','REJECTED','WITHDRAWN')),
          version integer NOT NULL CHECK(version>0), revision_no integer NOT NULL CHECK(revision_no>0), payload jsonb NOT NULL,
          created_at timestamptz NOT NULL, updated_at timestamptz NOT NULL, official_declaration_id uuid,
          UNIQUE(company_id,id), FOREIGN KEY(company_id,assignment_id) REFERENCES grainledger.capture_farmer_plot_season_assignments(company_id,id),
          FOREIGN KEY(company_id,official_declaration_id) REFERENCES grainledger.capture_spray_declarations(company_id,id),
          CHECK((status='ACCEPTED')=(official_declaration_id IS NOT NULL)));
        CREATE TABLE grainledger.capture_farmer_spray_submission_revisions (
          submission_id uuid NOT NULL, revision_no integer NOT NULL CHECK(revision_no>0), company_id uuid NOT NULL,
          payload jsonb NOT NULL, recorded_by uuid NOT NULL REFERENCES grainledger.identity_users("Id"), recorded_at timestamptz NOT NULL,
          PRIMARY KEY(submission_id,revision_no), FOREIGN KEY(company_id,submission_id) REFERENCES grainledger.capture_farmer_spray_submissions(company_id,id));
        CREATE TABLE grainledger.capture_farmer_spray_review_events (
          id uuid PRIMARY KEY, submission_id uuid NOT NULL, company_id uuid NOT NULL, revision_no integer NOT NULL CHECK(revision_no>0),
          action text NOT NULL CHECK(action IN ('SUBMITTED','WITHDRAWN','ACCEPT_NEW','LINK_EXISTING','NEEDS_INFORMATION','REJECTED')),
          reason text CHECK(length(reason)<=2000), actor_id uuid NOT NULL REFERENCES grainledger.identity_users("Id"), recorded_at timestamptz NOT NULL,
          declaration_id uuid, FOREIGN KEY(company_id,submission_id) REFERENCES grainledger.capture_farmer_spray_submissions(company_id,id),
          FOREIGN KEY(company_id,declaration_id) REFERENCES grainledger.capture_spray_declarations(company_id,id));
        CREATE TABLE grainledger.capture_farmer_spray_correction_requests (
          id uuid PRIMARY KEY, company_id uuid NOT NULL, farmer_user_id uuid NOT NULL REFERENCES grainledger.identity_users("Id"),
          submission_id uuid NOT NULL, official_declaration_id uuid NOT NULL, reason text NOT NULL CHECK(length(btrim(reason)) BETWEEN 1 AND 2000),
          status text NOT NULL CHECK(status='PENDING'), recorded_at timestamptz NOT NULL,
          FOREIGN KEY(company_id,submission_id) REFERENCES grainledger.capture_farmer_spray_submissions(company_id,id),
          FOREIGN KEY(company_id,official_declaration_id) REFERENCES grainledger.capture_spray_declarations(company_id,id));
        CREATE INDEX capture_farmer_submission_owner ON grainledger.capture_farmer_spray_submissions(farmer_user_id,updated_at DESC,id);
        CREATE INDEX capture_farmer_submission_review ON grainledger.capture_farmer_spray_submissions(company_id,updated_at DESC,id);
        CREATE FUNCTION grainledger.capture_farmer_refuse_history_mutation() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN RAISE EXCEPTION 'Farmer submission history is append-only' USING ERRCODE='23514'; END $$;
        CREATE TRIGGER capture_farmer_revisions_immutable BEFORE UPDATE OR DELETE ON grainledger.capture_farmer_spray_submission_revisions FOR EACH ROW EXECUTE FUNCTION grainledger.capture_farmer_refuse_history_mutation();
        CREATE TRIGGER capture_farmer_reviews_immutable BEFORE UPDATE OR DELETE ON grainledger.capture_farmer_spray_review_events FOR EACH ROW EXECUTE FUNCTION grainledger.capture_farmer_refuse_history_mutation();
        CREATE TRIGGER capture_farmer_corrections_immutable BEFORE UPDATE OR DELETE ON grainledger.capture_farmer_spray_correction_requests FOR EACH ROW EXECUTE FUNCTION grainledger.capture_farmer_refuse_history_mutation();
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => throw new NotSupportedException("Use a reviewed forward migration to preserve Farmer evidence.");
}
