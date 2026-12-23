using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Weir.Gateway.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddRequestLogTraceId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "trace_id",
                table: "request_log",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "trace_id",
                table: "request_log");
        }
    }
}
