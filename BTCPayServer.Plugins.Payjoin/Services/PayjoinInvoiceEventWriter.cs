using System.Threading.Tasks;
using BTCPayServer.Services.Invoices;

namespace BTCPayServer.Plugins.Payjoin.Services;

internal interface IPayjoinInvoiceEventWriter
{
    Task WriteAsync(PayjoinInvoiceEvent invoiceEvent);
}

internal sealed class PayjoinInvoiceEventWriter(InvoiceRepository invoiceRepository) : IPayjoinInvoiceEventWriter
{
    private readonly InvoiceRepository _invoiceRepository = invoiceRepository;

    public Task WriteAsync(PayjoinInvoiceEvent invoiceEvent) =>
        _invoiceRepository.AddInvoiceLogs(invoiceEvent.InvoiceId, invoiceEvent.Logs);
}
