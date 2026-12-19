using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace DaHub.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class WorkerImportPermissions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.InsertData(
                schema: "dahub_ita",
                table: "AppPermissions",
                columns: new[] { "Id", "Category", "CreatedAt", "Description", "IsActive", "Name" },
                values: new object[,]
                {
                    { 20, "Workers", new DateTime(2026, 12, 18, 0, 0, 0, 0, DateTimeKind.Utc), "Preview and import selected existing directory users without changing accounts or access", true, "workers.import" },
                    { 21, "Workers", new DateTime(2026, 12, 18, 0, 0, 0, 0, DateTimeKind.Utc), "Confirm imported worker identity, manager, type, dates and primary assignments", true, "workers.verify" }
                });

            migrationBuilder.InsertData(
                schema: "dahub_ita",
                table: "AppRolePermissions",
                columns: new[] { "PermissionId", "RoleId", "GrantedAt", "GrantedBy" },
                values: new object[,]
                {
                    { 21, 1, new DateTime(2026, 12, 18, 0, 0, 0, 0, DateTimeKind.Utc), "system:seed" },
                    { 20, 2, new DateTime(2026, 12, 18, 0, 0, 0, 0, DateTimeKind.Utc), "system:seed" },
                    { 20, 5, new DateTime(2026, 12, 18, 0, 0, 0, 0, DateTimeKind.Utc), "system:seed" },
                    { 21, 5, new DateTime(2026, 12, 18, 0, 0, 0, 0, DateTimeKind.Utc), "system:seed" }
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DeleteData(
                schema: "dahub_ita",
                table: "AppRolePermissions",
                keyColumns: new[] { "PermissionId", "RoleId" },
                keyValues: new object[] { 21, 1 });

            migrationBuilder.DeleteData(
                schema: "dahub_ita",
                table: "AppRolePermissions",
                keyColumns: new[] { "PermissionId", "RoleId" },
                keyValues: new object[] { 20, 2 });

            migrationBuilder.DeleteData(
                schema: "dahub_ita",
                table: "AppRolePermissions",
                keyColumns: new[] { "PermissionId", "RoleId" },
                keyValues: new object[] { 20, 5 });

            migrationBuilder.DeleteData(
                schema: "dahub_ita",
                table: "AppRolePermissions",
                keyColumns: new[] { "PermissionId", "RoleId" },
                keyValues: new object[] { 21, 5 });

            migrationBuilder.DeleteData(
                schema: "dahub_ita",
                table: "AppPermissions",
                keyColumn: "Id",
                keyValue: 20);

            migrationBuilder.DeleteData(
                schema: "dahub_ita",
                table: "AppPermissions",
                keyColumn: "Id",
                keyValue: 21);
        }
    }
}
