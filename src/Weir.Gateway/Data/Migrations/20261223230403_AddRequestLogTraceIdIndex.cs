using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Weir.Gateway.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddRequestLogTraceIdIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "ix_request_log_trace_id",
                table: "request_log",
                column: "trace_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_request_log_trace_id",
                table: "request_log");
        }
    }
}
