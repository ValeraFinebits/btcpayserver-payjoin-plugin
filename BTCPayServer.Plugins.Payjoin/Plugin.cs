using System;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Payjoin.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NicolasDorier.RateLimits;

namespace BTCPayServer.Plugins.Payjoin;

public class Plugin : BaseBTCPayServerPlugin
{
    public override IBTCPayServerPlugin.PluginDependency[] Dependencies { get; } =
    {
        new IBTCPayServerPlugin.PluginDependency { Identifier = nameof(BTCPayServer), Condition = ">=2.5.0" }
    };

    internal const string CheckoutPaymentUrlRateLimitZone = "async-payjoin-checkout-payment-url";

    public override void Execute(IApplicationBuilder applicationBuilder, IServiceProvider applicationBuilderApplicationServices)
    {
        applicationBuilderApplicationServices.GetRequiredService<IRateLimitService>()
            .SetZone($"zone={CheckoutPaymentUrlRateLimitZone} rate=30r/min burst=12 nodelay");
    }

    public override void Execute(IServiceCollection applicationBuilder)
    {
        applicationBuilder.AddHttpClient(nameof(PayjoinReceiverPoller))
            .UseSocketsHttpHandler(static (handler, _) => handler.AllowAutoRedirect = false);
        applicationBuilder.AddUIExtension("header-nav", "PayjoinHeaderNav");
        applicationBuilder.AddUIExtension("store-nav", "PayjoinStoreNavExtension");
        applicationBuilder.AddUIExtension("checkout-end", "PayJoinBitcoinCheckoutEnd");
        applicationBuilder.AddSingleton<IPayjoinInvoiceEventPublisher, PayjoinInvoiceEventPublisher>();
        applicationBuilder.AddSingleton<IPayjoinInvoiceEventWriter, PayjoinInvoiceEventWriter>();
        applicationBuilder.AddUIExtension("onchain-wallet-send", "PayjoinWalletSendExtension");
        applicationBuilder.AddSingleton<PayjoinAvailabilityService>();
        applicationBuilder.AddSingleton<PayjoinSessionUriReader>();
        applicationBuilder.AddScoped<PayjoinBitcoinCheckoutModelExtension>();
        applicationBuilder.AddScoped<PayjoinSenderAbortFilter>();
        applicationBuilder.Configure<MvcOptions>(options => options.Filters.AddService<PayjoinSenderAbortFilter>());
        applicationBuilder.AddScoped<IGlobalCheckoutModelExtension>(provider => provider.GetRequiredService<PayjoinBitcoinCheckoutModelExtension>());
        applicationBuilder.Configure<MvcOptions>(options => options.Filters.AddService<PayjoinBitcoinCheckoutModelExtension>());
        applicationBuilder.AddSingleton<IPayjoinUniqueConstraintViolationDetector, PostgresPayjoinUniqueConstraintViolationDetector>();
        applicationBuilder.AddSingleton<PayjoinOwnershipLookupStateStore>();
        applicationBuilder.AddSingleton(provider => new PayjoinReceiverSessionStore(
            provider.GetRequiredService<PayjoinPluginDbContextFactory>(),
            provider.GetRequiredService<IPayjoinUniqueConstraintViolationDetector>(),
            provider.GetRequiredService<PayjoinMailroomManager>(),
            provider.GetService<ILogger<PayjoinReceiverSessionStore>>(),
            provider.GetRequiredService<IPayjoinInvoiceEventPublisher>(),
            provider.GetRequiredService<PayjoinOwnershipLookupStateStore>()));
        applicationBuilder.AddSingleton(provider => new PayjoinSeenInputStore(
            provider.GetRequiredService<PayjoinPluginDbContextFactory>()));
        applicationBuilder.AddSingleton<IPayjoinWalletOwnershipService, PayjoinWalletOwnershipService>();
        applicationBuilder.AddSingleton<IPayjoinFeeRateProvider, PayjoinFeeRateProvider>();
        applicationBuilder.AddSingleton<IPayjoinReceiverSessionGuard, PayjoinReceiverSessionGuard>();
        applicationBuilder.AddSingleton<IPayjoinOriginalTransactionValidator, PayjoinOriginalTransactionValidator>();
        applicationBuilder.AddSingleton<IPayjoinReceiverRelayClient, PayjoinReceiverRelayClient>();
        applicationBuilder.AddSingleton<IPayjoinReceiverRelayRequestSender, PayjoinReceiverRelayRequestSender>();
        applicationBuilder.AddSingleton<IPayjoinReceiverStateProcessor, PayjoinReceiverStateProcessor>();
        applicationBuilder.AddSingleton<IPayjoinReceiverOutputBuilder, PayjoinReceiverOutputBuilder>();
        applicationBuilder.AddSingleton<IPayjoinReceiverWalletAdapter, PayjoinReceiverWalletAdapter>();
        applicationBuilder.AddSingleton<IPayjoinReceiverInputProposalOperations, PayjoinReceiverInputProposalOperations>();
        applicationBuilder.AddSingleton<IPayjoinReceiverInputSelector, PayjoinReceiverInputSelector>();
        applicationBuilder.AddSingleton<IPayjoinAccountingBridgeService>(provider => new PayjoinAccountingBridgeService(
            provider.GetRequiredService<PayjoinPluginDbContextFactory>(),
            provider.GetRequiredService<PayjoinSessionBuildLock>(),
            provider.GetRequiredService<IPayjoinInvoiceEventPublisher>()));
        applicationBuilder.AddSingleton<IPayjoinAttentionRecordSeeder, PayjoinAttentionRecordSeeder>();
        applicationBuilder.AddSingleton<IPayjoinStalePaidOverCorrectionService, PayjoinStalePaidOverCorrectionService>();
        applicationBuilder.AddSingleton<IPayjoinPlatformPaymentRecorder, PayjoinPlatformPaymentRecorder>();
        applicationBuilder.AddSingleton<IPayjoinWalletTransactionReader, PayjoinWalletTransactionReader>();
        applicationBuilder.AddSingleton<IPayjoinTransactionLabeler, PayjoinTransactionLabeler>();
        applicationBuilder.AddSingleton<IPayjoinTransactionLivenessProbe, PayjoinTransactionLivenessProbe>();
        applicationBuilder.AddSingleton(provider => new PayjoinBridgeAttentionService(
            provider.GetRequiredService<IPayjoinAccountingBridgeService>()));
        applicationBuilder.AddSingleton<IPayjoinAccountingPaymentService, PayjoinAccountingPaymentService>();
        applicationBuilder.AddSingleton<IPayjoinReceiverProposalSigner, PayjoinReceiverProposalSigner>();
        applicationBuilder.AddSingleton<IPayjoinReceiverProposalFinalizer, PayjoinReceiverProposalFinalizer>();
        applicationBuilder.AddSingleton<IPayjoinReceiverSessionProcessor, PayjoinReceiverSessionProcessor>();
        applicationBuilder.AddSingleton<PayjoinOhttpKeysProvider>();
        applicationBuilder.AddSingleton<PayjoinMailroomManager>();
        applicationBuilder.AddSingleton<PayjoinSessionBuildLock>();
        applicationBuilder.AddSingleton(provider => new PayjoinUriSessionService(
            provider.GetRequiredService<BTCPayNetworkProvider>(),
            provider.GetRequiredService<PayjoinReceiverSessionStore>(),
            provider.GetRequiredService<PayjoinMailroomManager>(),
            provider.GetRequiredService<PayjoinAvailabilityService>(),
            provider.GetRequiredService<PayjoinSessionBuildLock>(),
            provider.GetRequiredService<IPayjoinAccountingBridgeService>(),
            provider.GetRequiredService<IPayjoinFeeRateProvider>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<PayjoinUriSessionService>>()));
        applicationBuilder.AddSingleton<ISwaggerProvider, PayjoinSwaggerProvider>();
        applicationBuilder.AddSingleton<IPayjoinInvoiceLookup, PayjoinInvoiceLookup>();
        applicationBuilder.AddSingleton<PayjoinCheckoutPaymentUrl>();
        applicationBuilder.AddSingleton<PayjoinInvoicePaymentUrlService>();
        applicationBuilder.AddSingleton<IPayjoinInvoicePaymentUrlService>(provider => provider.GetRequiredService<PayjoinInvoicePaymentUrlService>());
        applicationBuilder.AddSingleton(provider => new PayjoinSenderSessionStore(
            provider.GetRequiredService<PayjoinPluginDbContextFactory>(),
            provider.GetRequiredService<IPayjoinUniqueConstraintViolationDetector>()));
        applicationBuilder.AddSingleton<PayjoinSenderService>();
        applicationBuilder.AddSingleton<PayjoinSenderSignatureHandler>();
        applicationBuilder.AddSingleton<PayjoinSenderSigningRequestService>();
        applicationBuilder.AddSingleton<IPayjoinSenderSessionProcessor, PayjoinSenderSessionProcessor>();
        applicationBuilder.AddHostedService<PayjoinSenderPoller>();
        applicationBuilder.AddHostedService<PluginMigrationRunner>();
        applicationBuilder.AddHostedService<PayjoinInvoiceEventHostedService>();
        applicationBuilder.AddHostedService(provider => new PayjoinReceiverPoller(
            provider.GetRequiredService<PayjoinReceiverSessionStore>(),
            provider.GetRequiredService<IPayjoinReceiverSessionProcessor>(),
            provider.GetRequiredService<IPayjoinAccountingBridgeService>(),
            provider.GetRequiredService<IPayjoinAccountingPaymentService>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<PayjoinReceiverPoller>>()));
        applicationBuilder.AddHostedService<PayjoinInvoiceSessionLifecycleService>();
        applicationBuilder.AddSingleton<IPayjoinStoreSettingsRepository, PayjoinStoreSettingsRepository>();
        applicationBuilder.AddSingleton<PayjoinPluginDbContextFactory>();
        applicationBuilder.AddSingleton<IRunTestPaymentService, RunTestPaymentService>();
        applicationBuilder.AddDbContext<PayjoinPluginDbContext>((provider, o) =>
        {
            var factory = provider.GetRequiredService<PayjoinPluginDbContextFactory>();
            factory.ConfigureBuilder(o);
        });
    }
}
