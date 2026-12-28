using AMPay.Domain.Contracts;
using AMPay.Domain.Credit;
using AMPay.Domain.Documents;
using AMPay.Domain.Messaging;
using AMPay.Domain.Netcash;
using AMPay.Infrastructure.Contracts;
using AMPay.Infrastructure.Credit;
using AMPay.Infrastructure.Data;
using AMPay.Infrastructure.Documents;
using AMPay.Infrastructure.Messaging;
using AMPay.Infrastructure.Netcash;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace AMPay.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddAMPayInfrastructure(
        this IServiceCollection services, IConfiguration configuration)
    {
        // Interceptors registered by the host (the web app's portal change tracker) join in.
        services.AddDbContext<AppDbContext>((sp, options) =>
        {
            options.UseSqlServer(
                configuration.GetConnectionString("DefaultConnection"),
                sql => sql.EnableRetryOnFailure());
            options.AddInterceptors(sp.GetServices<Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor>());
        });

        services.Configure<NetcashOptions>(configuration.GetSection(NetcashOptions.SectionName));

        // Credit origination. The statutory ceilings and the Regulation 23A expense norms
        // bind from configuration so that a gazetted rate change is a settings edit rather
        // than a code change and a release.
        services.Configure<AffordabilityNorms>(configuration.GetSection(AffordabilityNorms.SectionName));

        services.AddScoped<ILoanPricingService, LoanPricingService>();
        services.AddScoped<IAffordabilityService, AffordabilityService>();

        // Screening before the credit check. Home Affairs has no provider yet, so the stub answers
        // (and says so). The AI statement assessment goes live when StatementAnalysis:ApiKey is set.
        services.AddScoped<ScreeningService>();
        // Home Affairs: Experian Realtime ID Verification once Experian:IdVerificationLive is on, else the stub.
        services.AddScoped<ILifeStatusVerifier>(sp =>
            sp.GetRequiredService<IOptions<AMPay.Infrastructure.Experian.ExperianOptions>>().Value.IsIdVerificationConfigured
                ? ActivatorUtilities.CreateInstance<AMPay.Infrastructure.Experian.ExperianIdVerificationClient>(sp)
                : ActivatorUtilities.CreateInstance<StubLifeStatusVerifier>(sp));
        services.Configure<StatementAnalysisOptions>(configuration.GetSection(StatementAnalysisOptions.SectionName));
        var statements = configuration.GetSection(StatementAnalysisOptions.SectionName).Get<StatementAnalysisOptions>()
                         ?? new StatementAnalysisOptions();
        if (statements.IsConfigured)
            services.AddScoped<IBankStatementAnalyst, ClaudeBankStatementAnalyst>();
        else
            services.AddScoped<IBankStatementAnalyst, StubBankStatementAnalyst>();

        // Supporting documents. Local disk today; swap in a blob implementation for
        // anything running on more than one server.
        services.Configure<DocumentStorageOptions>(
            configuration.GetSection(DocumentStorageOptions.SectionName));
        services.AddSingleton<IDocumentStore, LocalDocumentStore>();

        // Contract packs and the SMS / email that carry them. Messages go to the outbox
        // table until a provider is chosen - see OutboxMessageSender.
        services.Configure<MessagingOptions>(configuration.GetSection(MessagingOptions.SectionName));
        var messaging = configuration.GetSection(MessagingOptions.SectionName).Get<MessagingOptions>()
                        ?? new MessagingOptions();
        if (!messaging.UseStubs)
            throw new InvalidOperationException(
                "Messaging:UseStubs is false but no SMS or email provider is registered. " +
                "Implement IMessageSender against the chosen provider and register it in AddAMPayInfrastructure.");

        // Email goes out through the business's mailbox once one is configured (Email section);
        // SMS stays recorded-only until an SMS provider is chosen.
        services.Configure<EmailOptions>(configuration.GetSection(EmailOptions.SectionName));
        var email = configuration.GetSection(EmailOptions.SectionName).Get<EmailOptions>() ?? new EmailOptions();
        if (email.IsConfigured) services.AddScoped<IMessageSender, SmtpMessageSender>();
        else services.AddScoped<IMessageSender, OutboxMessageSender>();
        services.AddSingleton<IContractRenderer, MigraDocContractRenderer>();
        services.AddScoped<ContractService>();
        services.AddScoped<QuoteService>();
        services.AddScoped<SettlementService>();

        services.AddSingleton<INetcashSecretStore, ConfigurationSecretStore>();

        var netcash = configuration.GetSection(NetcashOptions.SectionName).Get<NetcashOptions>()
                      ?? new NetcashOptions();

        if (netcash.UseStubs)
        {
            // No Netcash credentials required. Every call is answered locally and logged
            // at Warning so a stubbed response is never mistaken for a real one.
            // Switched live one service at a time (Netcash:Live:*), the rest stay stubbed.
            if (netcash.Live.Partner)
                services.AddScoped<INetcashPartnerService, LiveNetcashPartnerService>();
            else
                services.AddScoped<INetcashPartnerService, StubNetcashPartnerService>();
            if (netcash.Live.DebiCheck)
                services.AddScoped<INetcashDebiCheckService, LiveNetcashDebiCheckService>();
            else
                services.AddScoped<INetcashDebiCheckService, StubNetcashDebiCheckService>();
            // The eMandate (AddMandate) is live with DebiCheck: same debit order service key.
            services.AddScoped<StubNetcashDebitOrderService>();
            if (netcash.Live.DebiCheck)
                services.AddScoped<INetcashDebitOrderService, LiveNetcashDebitOrderService>();
            else
                services.AddScoped<INetcashDebitOrderService>(sp => sp.GetRequiredService<StubNetcashDebitOrderService>());
            // Bank, ID and AVS checks: the live client answers its switched-on half and hands the
            // rest to the stub. It needs INetcashKeyProvider, which the web app registers.
            services.AddScoped<StubNetcashValidationService>();
            if (netcash.Live.Validation || netcash.Live.Avs)
                services.AddScoped<INetcashValidationService, LiveNetcashValidationService>();
            else
                services.AddScoped<INetcashValidationService>(sp => sp.GetRequiredService<StubNetcashValidationService>());
            if (netcash.Live.PayNow)
                services.AddScoped<INetcashPayNowService, LiveNetcashPayNowService>();
            else
                services.AddScoped<INetcashPayNowService, StubNetcashPayNowService>();

            if (netcash.Live.Risk)
                services.AddScoped<NetcashRiskReportService>();
            else
                services.AddScoped<StubCreditBureauClient>();
            AddCreditBureau(services, configuration, netcash.Live.Risk);
        }
        else
        {
            // GAP - live Netcash clients.
            // Generate the SOAP clients with dotnet-svcutil, add an implementation of each
            // interface, and register it here in place of the stub. Until that exists, failing
            // loudly at startup is safer than silently falling back to fake payment responses.
            throw new InvalidOperationException(
                "Netcash:UseStubs is false but no live Netcash client is registered. " +
                "Implement the INetcash* interfaces against the NIWS SOAP endpoints and " +
                "register them in AddAMPayInfrastructure before disabling stubs.");
        }

        return services;
    }

    /// <summary>
    /// The credit bureau: Netcash risk reports (or the stub), with Experian enquiries going straight to
    /// Experian once Experian:Live is on and its username and password are loaded.
    /// </summary>
    private static void AddCreditBureau(IServiceCollection services, IConfiguration configuration, bool netcashRiskLive)
    {
        services.AddMemoryCache();
        services.Configure<AMPay.Infrastructure.Experian.ExperianOptions>(configuration.GetSection(AMPay.Infrastructure.Experian.ExperianOptions.Section));
        services.AddSingleton<AMPay.Infrastructure.Experian.ExperianNormalSearchClient>();
        services.AddScoped<ICreditBureauClient>(sp => new AMPay.Infrastructure.Experian.RoutingCreditBureauClient(
            netcashRiskLive ? sp.GetRequiredService<NetcashRiskReportService>() : sp.GetRequiredService<StubCreditBureauClient>(),
            sp.GetRequiredService<IOptions<AMPay.Infrastructure.Experian.ExperianOptions>>().Value.IsConfigured
                ? sp.GetRequiredService<AMPay.Infrastructure.Experian.ExperianNormalSearchClient>() : null));
    }
}
