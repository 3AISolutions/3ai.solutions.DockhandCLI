using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DockhandCLI.Mcp.Data.Migrations;

/// <inheritdoc />
public partial class _20261220201809_Initial : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "DockhandCredentials",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                Kind = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                DockhandUserId = table.Column<int>(type: "INTEGER", nullable: true),
                Username = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                DisplayName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                Email = table.Column<string>(type: "TEXT", maxLength: 320, nullable: true),
                IsAdmin = table.Column<bool>(type: "INTEGER", nullable: true),
                ProtectedToken = table.Column<string>(type: "TEXT", nullable: false),
                TokenHint = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                DockhandTokenId = table.Column<int>(type: "INTEGER", nullable: true),
                DockhandTokenName = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                TokenExpiresAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                TokenDeletedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                ClientId = table.Column<string>(type: "TEXT", maxLength: 400, nullable: false),
                ClientName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                AuthorizationId = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                LastUsedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                RevokedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                RevokedReason = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_DockhandCredentials", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "OpenIddictApplications",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", nullable: false),
                ApplicationType = table.Column<string>(type: "TEXT", maxLength: 50, nullable: true),
                ClientId = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                ClientSecret = table.Column<string>(type: "TEXT", nullable: true),
                ClientType = table.Column<string>(type: "TEXT", maxLength: 50, nullable: true),
                ConcurrencyToken = table.Column<string>(type: "TEXT", maxLength: 50, nullable: true),
                ConsentType = table.Column<string>(type: "TEXT", maxLength: 50, nullable: true),
                DisplayName = table.Column<string>(type: "TEXT", nullable: true),
                DisplayNames = table.Column<string>(type: "TEXT", nullable: true),
                JsonWebKeySet = table.Column<string>(type: "TEXT", nullable: true),
                Permissions = table.Column<string>(type: "TEXT", nullable: true),
                PostLogoutRedirectUris = table.Column<string>(type: "TEXT", nullable: true),
                Properties = table.Column<string>(type: "TEXT", nullable: true),
                RedirectUris = table.Column<string>(type: "TEXT", nullable: true),
                Requirements = table.Column<string>(type: "TEXT", nullable: true),
                Settings = table.Column<string>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_OpenIddictApplications", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "OpenIddictScopes",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", nullable: false),
                ConcurrencyToken = table.Column<string>(type: "TEXT", maxLength: 50, nullable: true),
                Description = table.Column<string>(type: "TEXT", nullable: true),
                Descriptions = table.Column<string>(type: "TEXT", nullable: true),
                DisplayName = table.Column<string>(type: "TEXT", nullable: true),
                DisplayNames = table.Column<string>(type: "TEXT", nullable: true),
                Name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                Properties = table.Column<string>(type: "TEXT", nullable: true),
                Resources = table.Column<string>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_OpenIddictScopes", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "OpenIddictAuthorizations",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", nullable: false),
                ApplicationId = table.Column<string>(type: "TEXT", nullable: true),
                ConcurrencyToken = table.Column<string>(type: "TEXT", maxLength: 50, nullable: true),
                CreationDate = table.Column<DateTime>(type: "TEXT", nullable: true),
                Properties = table.Column<string>(type: "TEXT", nullable: true),
                Scopes = table.Column<string>(type: "TEXT", nullable: true),
                Status = table.Column<string>(type: "TEXT", maxLength: 50, nullable: true),
                Subject = table.Column<string>(type: "TEXT", maxLength: 400, nullable: true),
                Type = table.Column<string>(type: "TEXT", maxLength: 50, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_OpenIddictAuthorizations", x => x.Id);
                table.ForeignKey(
                    name: "FK_OpenIddictAuthorizations_OpenIddictApplications_ApplicationId",
                    column: x => x.ApplicationId,
                    principalTable: "OpenIddictApplications",
                    principalColumn: "Id");
            });

        migrationBuilder.CreateTable(
            name: "OpenIddictTokens",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", nullable: false),
                ApplicationId = table.Column<string>(type: "TEXT", nullable: true),
                AuthorizationId = table.Column<string>(type: "TEXT", nullable: true),
                ConcurrencyToken = table.Column<string>(type: "TEXT", maxLength: 50, nullable: true),
                CreationDate = table.Column<DateTime>(type: "TEXT", nullable: true),
                ExpirationDate = table.Column<DateTime>(type: "TEXT", nullable: true),
                Payload = table.Column<string>(type: "TEXT", nullable: true),
                Properties = table.Column<string>(type: "TEXT", nullable: true),
                RedemptionDate = table.Column<DateTime>(type: "TEXT", nullable: true),
                ReferenceId = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                Status = table.Column<string>(type: "TEXT", maxLength: 50, nullable: true),
                Subject = table.Column<string>(type: "TEXT", maxLength: 400, nullable: true),
                Type = table.Column<string>(type: "TEXT", maxLength: 150, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_OpenIddictTokens", x => x.Id);
                table.ForeignKey(
                    name: "FK_OpenIddictTokens_OpenIddictApplications_ApplicationId",
                    column: x => x.ApplicationId,
                    principalTable: "OpenIddictApplications",
                    principalColumn: "Id");
                table.ForeignKey(
                    name: "FK_OpenIddictTokens_OpenIddictAuthorizations_AuthorizationId",
                    column: x => x.AuthorizationId,
                    principalTable: "OpenIddictAuthorizations",
                    principalColumn: "Id");
            });

        migrationBuilder.CreateIndex(
            name: "IX_DockhandCredentials_AuthorizationId",
            table: "DockhandCredentials",
            column: "AuthorizationId");

        migrationBuilder.CreateIndex(
            name: "IX_DockhandCredentials_DockhandUserId",
            table: "DockhandCredentials",
            column: "DockhandUserId");

        migrationBuilder.CreateIndex(
            name: "IX_DockhandCredentials_RevokedAt",
            table: "DockhandCredentials",
            column: "RevokedAt");

        migrationBuilder.CreateIndex(
            name: "IX_OpenIddictApplications_ClientId",
            table: "OpenIddictApplications",
            column: "ClientId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_OpenIddictAuthorizations_ApplicationId_Status_Subject_Type",
            table: "OpenIddictAuthorizations",
            columns: new[] { "ApplicationId", "Status", "Subject", "Type" });

        migrationBuilder.CreateIndex(
            name: "IX_OpenIddictScopes_Name",
            table: "OpenIddictScopes",
            column: "Name",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_OpenIddictTokens_ApplicationId_Status_Subject_Type",
            table: "OpenIddictTokens",
            columns: new[] { "ApplicationId", "Status", "Subject", "Type" });

        migrationBuilder.CreateIndex(
            name: "IX_OpenIddictTokens_AuthorizationId",
            table: "OpenIddictTokens",
            column: "AuthorizationId");

        migrationBuilder.CreateIndex(
            name: "IX_OpenIddictTokens_ReferenceId",
            table: "OpenIddictTokens",
            column: "ReferenceId",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "DockhandCredentials");

        migrationBuilder.DropTable(
            name: "OpenIddictScopes");

        migrationBuilder.DropTable(
            name: "OpenIddictTokens");

        migrationBuilder.DropTable(
            name: "OpenIddictAuthorizations");

        migrationBuilder.DropTable(
            name: "OpenIddictApplications");
    }
}
