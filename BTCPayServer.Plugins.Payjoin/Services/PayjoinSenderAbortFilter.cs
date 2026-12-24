using System.Threading.Tasks;
using BTCPayServer.Controllers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace BTCPayServer.Plugins.Payjoin.Services;

// Core's Abort releases the pending transaction's inputs immediately. Intercept both the
// confirmation page and a stale POST, including a first signature becoming a reservation.
internal sealed class PayjoinSenderAbortFilter(PayjoinSenderSessionStore store) : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (context.Controller is UIWalletsController &&
            context.ActionDescriptor.RouteValues["action"] is nameof(UIWalletsController.CancelPendingTransaction)
                or nameof(UIWalletsController.CancelPendingTransactionConfirmed) &&
            context.ActionArguments.TryGetValue("walletId", out var wallet) &&
            wallet is WalletId { CryptoCode: PayjoinConstants.BitcoinCode } id &&
            context.ActionArguments.TryGetValue("pendingTransactionId", out var pending) &&
            pending is string transactionId && store.ProtectsReservation(id.StoreId, transactionId))
        {
            context.Result = new RedirectToActionResult("Send", "UIPayjoinSender", new { area = "", storeId = id.StoreId });
            return;
        }

        await next().ConfigureAwait(false);
    }
}
