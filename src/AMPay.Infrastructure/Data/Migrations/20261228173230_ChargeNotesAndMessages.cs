using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AMPay.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class ChargeNotesAndMessages : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "AutoMessagesFrom",
                table: "Tenants",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "AutoMessagesOn",
                table: "Tenants",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "BankDetailsForLetters",
                table: "Tenants",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "BureauName",
                table: "Tenants",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "CpiAfterFinalDue",
                table: "Tenants",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "CpiFullMonthForPart",
                table: "Tenants",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "CpiProvider",
                table: "Tenants",
                type: "nvarchar(max)",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<int>(
                name: "DefaultNoticeBusinessDaysAfter",
                table: "Tenants",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "DevelopmentalCreditProvider",
                table: "Tenants",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "EarlyTerminationCharge",
                table: "Tenants",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "HelpDaysAfter",
                table: "Tenants",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "InterestOnInitiationFee",
                table: "Tenants",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "KeepInitiationFeeOnSettlement",
                table: "Tenants",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "LateLetterDaysAfter",
                table: "Tenants",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "MissedDaysAfter",
                table: "Tenants",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "OtpMinutes",
                table: "Tenants",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "PriorLoansThisLenderOnly",
                table: "Tenants",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "ReminderDaysBefore",
                table: "Tenants",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "ServiceFeeAfterFinalDue",
                table: "Tenants",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "SignatoryName",
                table: "Tenants",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SignatoryTitle",
                table: "Tenants",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "VatRegistered",
                table: "Tenants",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "YearStartDay",
                table: "Tenants",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "YearStartMonth",
                table: "Tenants",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<decimal>(
                name: "InitiationFeePortion",
                table: "LoanScheduleEntries",
                type: "decimal(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<int>(
                name: "CollectionHold",
                table: "Loans",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "CollectionHoldNote",
                table: "Loans",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "CollectionHoldUtc",
                table: "Loans",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "InterestMethod",
                table: "Loans",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "PricingVersion",
                table: "Loans",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<bool>(
                name: "ComingSoon",
                table: "CreditPackages",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<decimal>(
                name: "InitiationFeeBase",
                table: "CreditPackages",
                type: "decimal(18,2)",
                precision: 18,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "InitiationFeeMax",
                table: "CreditPackages",
                type: "decimal(18,2)",
                precision: 18,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "InitiationFeeThreshold",
                table: "CreditPackages",
                type: "decimal(18,2)",
                precision: 18,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "RepoMargin",
                table: "CreditPackages",
                type: "decimal(9,6)",
                precision: 9,
                scale: 6,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<DateTime>(
                name: "DeceasedOn",
                table: "Clients",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ExecutorAddress",
                table: "Clients",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ExecutorEmail",
                table: "Clients",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ExecutorName",
                table: "Clients",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "MilestoneMessagesOff",
                table: "Clients",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "ClientMessages",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ClientId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LoanId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Code = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: false),
                    Channel = table.Column<int>(type: "int", nullable: false),
                    To = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    Heading = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    Body = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    Status = table.Column<int>(type: "int", nullable: false),
                    Note = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    DedupeKey = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    ScheduledForUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    SentUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    DeliveryResult = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    PostedOn = table.Column<DateTime>(type: "datetime2", nullable: true),
                    TrackingNumber = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    DeliveredOn = table.Column<DateTime>(type: "datetime2", nullable: true),
                    DeliveredTo = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    HandledByUserId = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    CreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClientMessages", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ClientMessages_Clients_ClientId",
                        column: x => x.ClientId,
                        principalTable: "Clients",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ClientMessages_Loans_LoanId",
                        column: x => x.LoanId,
                        principalTable: "Loans",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateTable(
                name: "LoanCharges",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LoanId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Kind = table.Column<int>(type: "int", nullable: false),
                    Amount = table.Column<decimal>(type: "decimal(18,2)", precision: 18, scale: 2, nullable: false),
                    ChargeDate = table.Column<DateTime>(type: "datetime2", nullable: false),
                    Description = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    ProofReference = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    CreatedByUserId = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    CreatedUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LoanCharges", x => x.Id);
                    table.ForeignKey(
                        name: "FK_LoanCharges_Loans_LoanId",
                        column: x => x.LoanId,
                        principalTable: "Loans",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "MessageTemplates",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Code = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: false),
                    Channel = table.Column<int>(type: "int", nullable: false),
                    Name = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    When = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    Heading = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: true),
                    Body = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    Enabled = table.Column<bool>(type: "bit", nullable: false),
                    UpdatedUtc = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MessageTemplates", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ClientMessages_ClientId",
                table: "ClientMessages",
                column: "ClientId");

            migrationBuilder.CreateIndex(
                name: "IX_ClientMessages_LoanId",
                table: "ClientMessages",
                column: "LoanId");

            migrationBuilder.CreateIndex(
                name: "IX_ClientMessages_Status_ScheduledForUtc",
                table: "ClientMessages",
                columns: new[] { "Status", "ScheduledForUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_ClientMessages_TenantId_DedupeKey",
                table: "ClientMessages",
                columns: new[] { "TenantId", "DedupeKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_LoanCharges_LoanId",
                table: "LoanCharges",
                column: "LoanId");

            migrationBuilder.CreateIndex(
                name: "IX_MessageTemplates_TenantId_Code",
                table: "MessageTemplates",
                columns: new[] { "TenantId", "Code" },
                unique: true);

            // Starting values for lenders, packages and loans that already exist (the column defaults above are zeros).
            migrationBuilder.Sql(@"UPDATE Tenants SET YearStartMonth = 1, YearStartDay = 1, PriorLoansThisLenderOnly = 1,
                KeepInitiationFeeOnSettlement = 1, CpiFullMonthForPart = 1, ServiceFeeAfterFinalDue = 1,
                CpiProvider = N'Universal', BureauName = N'Experian', ReminderDaysBefore = 3, MissedDaysAfter = 1,
                HelpDaysAfter = 5, LateLetterDaysAfter = 7, DefaultNoticeBusinessDaysAfter = 10, OtpMinutes = 10,
                VatRegistered = CASE WHEN VatNumber IS NOT NULL AND LTRIM(RTRIM(VatNumber)) <> N'' THEN 1 ELSE 0 END;");
            migrationBuilder.Sql(@"UPDATE CreditPackages SET RepoMargin = CASE Tier WHEN 3 THEN 0.17 WHEN 4 THEN 0.12 ELSE 0.21 END;");
            migrationBuilder.Sql(@"UPDATE Loans SET PricingVersion = 1;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ClientMessages");

            migrationBuilder.DropTable(
                name: "LoanCharges");

            migrationBuilder.DropTable(
                name: "MessageTemplates");

            migrationBuilder.DropColumn(
                name: "AutoMessagesFrom",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "AutoMessagesOn",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "BankDetailsForLetters",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "BureauName",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "CpiAfterFinalDue",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "CpiFullMonthForPart",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "CpiProvider",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "DefaultNoticeBusinessDaysAfter",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "DevelopmentalCreditProvider",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "EarlyTerminationCharge",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "HelpDaysAfter",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "InterestOnInitiationFee",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "KeepInitiationFeeOnSettlement",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "LateLetterDaysAfter",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "MissedDaysAfter",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "OtpMinutes",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "PriorLoansThisLenderOnly",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "ReminderDaysBefore",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "ServiceFeeAfterFinalDue",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "SignatoryName",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "SignatoryTitle",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "VatRegistered",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "YearStartDay",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "YearStartMonth",
                table: "Tenants");

            migrationBuilder.DropColumn(
                name: "InitiationFeePortion",
                table: "LoanScheduleEntries");

            migrationBuilder.DropColumn(
                name: "CollectionHold",
                table: "Loans");

            migrationBuilder.DropColumn(
                name: "CollectionHoldNote",
                table: "Loans");

            migrationBuilder.DropColumn(
                name: "CollectionHoldUtc",
                table: "Loans");

            migrationBuilder.DropColumn(
                name: "InterestMethod",
                table: "Loans");

            migrationBuilder.DropColumn(
                name: "PricingVersion",
                table: "Loans");

            migrationBuilder.DropColumn(
                name: "ComingSoon",
                table: "CreditPackages");

            migrationBuilder.DropColumn(
                name: "InitiationFeeBase",
                table: "CreditPackages");

            migrationBuilder.DropColumn(
                name: "InitiationFeeMax",
                table: "CreditPackages");

            migrationBuilder.DropColumn(
                name: "InitiationFeeThreshold",
                table: "CreditPackages");

            migrationBuilder.DropColumn(
                name: "RepoMargin",
                table: "CreditPackages");

            migrationBuilder.DropColumn(
                name: "DeceasedOn",
                table: "Clients");

            migrationBuilder.DropColumn(
                name: "ExecutorAddress",
                table: "Clients");

            migrationBuilder.DropColumn(
                name: "ExecutorEmail",
                table: "Clients");

            migrationBuilder.DropColumn(
                name: "ExecutorName",
                table: "Clients");

            migrationBuilder.DropColumn(
                name: "MilestoneMessagesOff",
                table: "Clients");
        }
    }
}
