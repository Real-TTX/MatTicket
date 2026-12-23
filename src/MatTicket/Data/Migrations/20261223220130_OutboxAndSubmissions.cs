using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace MatTicket.Data.Migrations
{
    /// <inheritdoc />
    public partial class OutboxAndSubmissions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AiWork",
                table: "Ticket",
                type: "character varying(40)",
                maxLength: 40,
                nullable: false,
                defaultValue: "None");

            migrationBuilder.AddColumn<Guid>(
                name: "SubmissionKey",
                table: "Ticket",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "OutgoingMail",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    Kind = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    TicketId = table.Column<long>(type: "bigint", nullable: false),
                    TicketMessageId = table.Column<long>(type: "bigint", nullable: true),
                    Recipient = table.Column<string>(type: "text", nullable: true),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    NextAttemptDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastError = table.Column<string>(type: "text", nullable: true),
                    CreateDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreateUserId = table.Column<long>(type: "bigint", nullable: true),
                    UpdateDate = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdateUserId = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OutgoingMail", x => x.Id);
                    table.ForeignKey(
                        name: "FK_OutgoingMail_TicketMessage_TicketMessageId",
                        column: x => x.TicketMessageId,
                        principalTable: "TicketMessage",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_OutgoingMail_Ticket_TicketId",
                        column: x => x.TicketId,
                        principalTable: "Ticket",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Ticket_SubmissionKey",
                table: "Ticket",
                column: "SubmissionKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AiJournalEntry_EntityId",
                table: "AiJournalEntry",
                column: "EntityId");

            migrationBuilder.CreateIndex(
                name: "IX_OutgoingMail_NextAttemptDate",
                table: "OutgoingMail",
                column: "NextAttemptDate");

            migrationBuilder.CreateIndex(
                name: "IX_OutgoingMail_TicketId",
                table: "OutgoingMail",
                column: "TicketId");

            migrationBuilder.CreateIndex(
                name: "IX_OutgoingMail_TicketMessageId",
                table: "OutgoingMail",
                column: "TicketMessageId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "OutgoingMail");

            migrationBuilder.DropIndex(
                name: "IX_Ticket_SubmissionKey",
                table: "Ticket");

            migrationBuilder.DropIndex(
                name: "IX_AiJournalEntry_EntityId",
                table: "AiJournalEntry");

            migrationBuilder.DropColumn(
                name: "AiWork",
                table: "Ticket");

            migrationBuilder.DropColumn(
                name: "SubmissionKey",
                table: "Ticket");
        }
    }
}
