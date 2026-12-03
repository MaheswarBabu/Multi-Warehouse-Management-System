using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Warehouse.Web.Migrations
{
    /// <inheritdoc />
    public partial class P01_VersionHistoryAndIdentityAudit : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "master_data_versions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    EntityType = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    EntityId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    VersionNumber = table.Column<int>(type: "integer", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uuid", nullable: true),
                    InventoryOwnerId = table.Column<Guid>(type: "uuid", nullable: true),
                    WarehouseId = table.Column<Guid>(type: "uuid", nullable: true),
                    Operation = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    BusinessKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    BusinessLabel = table.Column<string>(type: "character varying(250)", maxLength: 250, nullable: true),
                    PreviousStateJson = table.Column<string>(type: "jsonb", nullable: true),
                    NewStateJson = table.Column<string>(type: "jsonb", nullable: true),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorUsername = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    TimestampUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_master_data_versions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_master_data_versions_inventory_owners_InventoryOwnerId",
                        column: x => x.InventoryOwnerId,
                        principalTable: "inventory_owners",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_master_data_versions_organizations_OrganizationId",
                        column: x => x.OrganizationId,
                        principalTable: "organizations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_master_data_versions_warehouses_WarehouseId",
                        column: x => x.WarehouseId,
                        principalTable: "warehouses",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "platform_identity_audit_logs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorUsername = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    TargetUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    TargetUsername = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Operation = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    TimestampUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    BeforeStateJson = table.Column<string>(type: "jsonb", nullable: true),
                    AfterStateJson = table.Column<string>(type: "jsonb", nullable: false),
                    Source = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    Reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_platform_identity_audit_logs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_platform_identity_audit_logs_platform_users_ActorId",
                        column: x => x.ActorId,
                        principalTable: "platform_users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_platform_identity_audit_logs_platform_users_TargetUserId",
                        column: x => x.TargetUserId,
                        principalTable: "platform_users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_master_data_versions_EntityType_EntityId_VersionNumber",
                table: "master_data_versions",
                columns: new[] { "EntityType", "EntityId", "VersionNumber" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_master_data_versions_InventoryOwnerId",
                table: "master_data_versions",
                column: "InventoryOwnerId");

            migrationBuilder.CreateIndex(
                name: "IX_master_data_versions_OrganizationId_EntityType_EntityId",
                table: "master_data_versions",
                columns: new[] { "OrganizationId", "EntityType", "EntityId" });

            migrationBuilder.CreateIndex(
                name: "IX_master_data_versions_TimestampUtc",
                table: "master_data_versions",
                column: "TimestampUtc");

            migrationBuilder.CreateIndex(
                name: "IX_master_data_versions_WarehouseId",
                table: "master_data_versions",
                column: "WarehouseId");

            migrationBuilder.CreateIndex(
                name: "IX_platform_identity_audit_logs_ActorId",
                table: "platform_identity_audit_logs",
                column: "ActorId");

            migrationBuilder.CreateIndex(
                name: "IX_platform_identity_audit_logs_TargetUserId",
                table: "platform_identity_audit_logs",
                column: "TargetUserId");

            migrationBuilder.CreateIndex(
                name: "IX_platform_identity_audit_logs_TimestampUtc",
                table: "platform_identity_audit_logs",
                column: "TimestampUtc");

            migrationBuilder.Sql("""
                CREATE OR REPLACE FUNCTION prevent_append_only_mutation()
                RETURNS trigger AS $$
                BEGIN
                    RAISE EXCEPTION 'Table % is append-only; UPDATE and DELETE operations are prohibited.', TG_TABLE_NAME;
                END;
                $$ LANGUAGE plpgsql;

                CREATE TRIGGER trg_master_data_versions_append_only
                BEFORE UPDATE OR DELETE ON master_data_versions
                FOR EACH ROW EXECUTE FUNCTION prevent_append_only_mutation();

                CREATE TRIGGER trg_master_data_audit_logs_append_only
                BEFORE UPDATE OR DELETE ON master_data_audit_logs
                FOR EACH ROW EXECUTE FUNCTION prevent_append_only_mutation();

                CREATE TRIGGER trg_platform_identity_audit_logs_append_only
                BEFORE UPDATE OR DELETE ON platform_identity_audit_logs
                FOR EACH ROW EXECUTE FUNCTION prevent_append_only_mutation();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER IF EXISTS trg_master_data_versions_append_only ON master_data_versions;
                DROP TRIGGER IF EXISTS trg_master_data_audit_logs_append_only ON master_data_audit_logs;
                DROP TRIGGER IF EXISTS trg_platform_identity_audit_logs_append_only ON platform_identity_audit_logs;
                DROP FUNCTION IF EXISTS prevent_append_only_mutation();
                """);

            migrationBuilder.DropTable(
                name: "master_data_versions");

            migrationBuilder.DropTable(
                name: "platform_identity_audit_logs");
        }
    }
}
