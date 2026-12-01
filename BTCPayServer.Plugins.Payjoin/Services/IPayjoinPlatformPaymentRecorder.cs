using System.Collections.Generic;
using System.Threading.Tasks;
using BTCPayServer.Data;
using BTCPayServer.Services.Invoices;

namespace BTCPayServer.Plugins.Payjoin.Services;

// Narrows the platform PaymentService (whose methods are not overridable) so accounting
// reconciliation can be exercised end to end in tests against an in-memory payment store.
internal interface IPayjoinPlatformPaymentRecorder
{
    Task<PaymentEntity?> AddPaymentAsync(PaymentData paymentData, HashSet<string> searchTerms);

    Task UpdatePaymentsAsync(List<PaymentEntity> payments);
}

internal sealed class PayjoinPlatformPaymentRecorder(PaymentService paymentService) : IPayjoinPlatformPaymentRecorder
{
    private readonly PaymentService _paymentService = paymentService;

    public Task<PaymentEntity?> AddPaymentAsync(PaymentData paymentData, HashSet<string> searchTerms)
    {
        return _paymentService.AddPayment(paymentData, searchTerms)!;
    }

    public Task UpdatePaymentsAsync(List<PaymentEntity> payments)
    {
        return _paymentService.UpdatePayments(payments);
    }
}
