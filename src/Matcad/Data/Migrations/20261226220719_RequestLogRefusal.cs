using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Matcad.Data.Migrations
{
    /// <inheritdoc />
    public partial class RequestLogRefusal : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Refusal",
                table: "RequestLog",
                type: "TEXT",
                maxLength: 16,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IxRequestLogRefused",
                table: "RequestLog",
                columns: new[] { "Timestamp", "Refusal", "Country", "Host", "RemoteIp" },
                filter: "\"Refusal\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IxRequestLogRefused",
                table: "RequestLog");

            migrationBuilder.DropColumn(
                name: "Refusal",
                table: "RequestLog");
        }
    }
}
