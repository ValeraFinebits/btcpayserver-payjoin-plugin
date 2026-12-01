using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.Payjoin.Models;

namespace BTCPayServer.Plugins.Payjoin.Services;

public interface IPayjoinInvoicePaymentUrlService
{
    Task<GetBip21Response?> GetInvoicePaymentUrlAsync(string invoiceId, CancellationToken cancellationToken = default);
}
