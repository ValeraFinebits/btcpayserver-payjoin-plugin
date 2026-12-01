using System.Threading.Tasks;
using BTCPayServer.Services.Invoices;

namespace BTCPayServer.Plugins.Payjoin.Services;

public interface IPayjoinInvoiceLookup
{
    Task<InvoiceEntity?> GetInvoiceAsync(string invoiceId);
}
