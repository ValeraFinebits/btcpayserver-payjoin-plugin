using System.Threading.Tasks;
using BTCPayServer.Services.Invoices;

namespace BTCPayServer.Plugins.Payjoin.Services;

public sealed class PayjoinInvoiceLookup(InvoiceRepository invoiceRepository) : IPayjoinInvoiceLookup
{
    private readonly InvoiceRepository _invoiceRepository = invoiceRepository;

    public Task<InvoiceEntity?> GetInvoiceAsync(string invoiceId)
    {
        return _invoiceRepository.GetInvoice(invoiceId);
    }
}
