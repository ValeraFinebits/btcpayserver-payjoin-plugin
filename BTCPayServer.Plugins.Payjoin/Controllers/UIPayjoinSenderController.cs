using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Client;
using BTCPayServer.Data;
using BTCPayServer.Plugins.Payjoin.Data;
using BTCPayServer.Plugins.Payjoin.Models;
using BTCPayServer.Plugins.Payjoin.Services;
using BTCPayServer.Plugins.Wallets;
using BTCPayServer.Plugins.Wallets.Views.ViewModels;
using BTCPayServer.Services;
using BTCPayServer.Services.Wallets;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BTCPayServer.Plugins.Payjoin.Controllers;

[Route("~/stores/{storeId}/payjoin/send")]
// Authentication only at the class level. ASP.NET Core combines class and action policies with
// AND, so a policy here would be added to every action's own requirement rather than replaced
// by it; each action states its policy itself.
[PayjoinExceptionFilter(PayjoinErrorShape.Redirect)]
[Authorize(AuthenticationSchemes = AuthenticationSchemes.Cookie)]
public class UIPayjoinSenderController : Controller
{
    private readonly PayjoinSenderService _senderService;
    private readonly PayjoinSenderSessionStore _senderSessionStore;
    private readonly IPayjoinSenderSessionProcessor _senderSessionProcessor;
    private readonly WalletRepository _walletRepository;
    private readonly IAuthorizationService _authorizationService;

    public UIPayjoinSenderController(
        PayjoinSenderService senderService,
        PayjoinSenderSessionStore senderSessionStore,
        IPayjoinSenderSessionProcessor senderSessionProcessor,
        WalletRepository walletRepository,
        IAuthorizationService authorizationService)
    {
        _senderService = senderService;
        _senderSessionStore = senderSessionStore;
        _senderSessionProcessor = senderSessionProcessor;
        _walletRepository = walletRepository;
        _authorizationService = authorizationService;
    }

    /// <summary>
    /// Starts a session from BTCPay's own send screen. The screen posts its whole form here, so
    /// the operator keeps coin selection, labels, fee-rate presets, the balance and the fiat
    /// conversion, and this plugin only takes over the part core cannot do: the asynchronous
    /// round with a receiver who is not online.
    /// </summary>
    [HttpPost("from-wallet")]
    // This action authorizes an automatic payment, including its later signing and broadcast.
    [Authorize(AuthenticationSchemes = AuthenticationSchemes.Cookie, Policy = WalletPolicies.CanCreateWalletTransactions)]
    [Authorize(Policy = WalletPolicies.CanSignWalletTransactions)]
    [Authorize(Policy = WalletPolicies.CanBroadcastWalletTransactions)]
    public async Task<IActionResult> SendFromWallet(string storeId, WalletSendModel model, string? asyncPayjoinBip21, CancellationToken cancellationToken)
    {
        System.ArgumentNullException.ThrowIfNull(model);
        if (!ModelState.IsValid)
        {
            var bindingError = ModelState.Values
                .SelectMany(x => x.Errors)
                .Select(x => x.ErrorMessage)
                .FirstOrDefault(x => !string.IsNullOrEmpty(x));
            return RedirectWithError(
                storeId,
                new WalletId(storeId, PayjoinConstants.BitcoinCode),
                bindingError ?? "The form could not be read. Check the fields and try again.");
        }

        var walletId = new WalletId(storeId, PayjoinConstants.BitcoinCode);
        var destination = ResolveSingleDestination(model, asyncPayjoinBip21, out var destinationError);
        if (destination is null)
        {
            return RedirectWithError(storeId, walletId, destinationError!);
        }

        await SaveDestinationLabelsAsync(walletId, destination).ConfigureAwait(false);

        var result = await _senderService.StartAsync(
            storeId,
            asyncPayjoinBip21!,
            model.FeeSatoshiPerByte,
            new BTCPayServer.Abstractions.RequestBaseUrl(Request),
            model.InputSelection ? model.SelectedInputs?.ToArray() : null,
            cancellationToken).ConfigureAwait(false);
        if (!result.Success)
        {
            return RedirectWithError(storeId, walletId, result.Error!);
        }

        return RedirectAfterStart(storeId, result);
    }

    /// <summary>
    /// An async payjoin pays one destination, because the library takes its fee contribution from
    /// the first output that is not the payee, and with a second payee that output would be
    /// someone else's payment rather than this wallet's change.
    /// </summary>
    internal static WalletSendModel.TransactionOutput? ResolveSingleDestination(WalletSendModel model, string? bip21, out string? error)
    {
        if (model.InputSelection && model.SelectedInputs?.Any() is not true)
        {
            error = "Select at least one coin, or turn off coin selection.";
            return null;
        }
        if (model.NoChange)
        {
            error = "Async payjoin does not support No change. Turn off this option to continue.";
            return null;
        }
        if (string.IsNullOrWhiteSpace(bip21))
        {
            error = "This destination does not advertise async payjoin.";
            return null;
        }

        var outputs = model.Outputs?.Where(x => !string.IsNullOrWhiteSpace(x.DestinationAddress)).ToArray() ?? [];
        if (outputs.Length != 1)
        {
            error = "An async payjoin pays one destination. Remove the other destinations, or send them separately.";
            return null;
        }

        if (outputs[0].SubtractFeesFromOutput)
        {
            error = "An async payjoin cannot subtract the fee from the amount the receiver expects.";
            return null;
        }

        // The payjoin pays what the URI says. The fields on the screen stay editable after the
        // URI resolves, so an edit there would otherwise be silently ignored.
        var uriAddress = System.Text.RegularExpressions.Regex.Match(
            bip21, "^bitcoin:([^?]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (uriAddress.Success &&
            !string.Equals(System.Uri.UnescapeDataString(uriAddress.Groups[1].Value), outputs[0].DestinationAddress?.Trim(), System.StringComparison.OrdinalIgnoreCase))
        {
            error = "The destination no longer matches the payment link. Paste the link again to send an async payjoin.";
            return null;
        }

        var uriAmount = System.Text.RegularExpressions.Regex.Match(
            bip21, "[?&]amount=([0-9.]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (uriAmount.Success &&
            decimal.TryParse(uriAmount.Groups[1].Value, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var expectedAmount) &&
            outputs[0].Amount is decimal formAmount &&
            formAmount != expectedAmount)
        {
            error = "The amount no longer matches the payment link. An async payjoin pays the amount the link asks for.";
            return null;
        }

        error = null;
        return outputs[0];
    }

    /// <summary>
    /// Keeps the labels the operator typed on the send screen, the way core's own send does:
    /// they attach to the destination address, not to the transaction.
    /// </summary>
    private async Task SaveDestinationLabelsAsync(WalletId walletId, WalletSendModel.TransactionOutput destination)
    {
        var labels = destination.Labels?.Where(x => !string.IsNullOrWhiteSpace(x)).ToArray() ?? [];
        if (labels.Length == 0 || !(await _authorizationService.AuthorizeAsync(
                User, walletId.StoreId, WalletPolicies.CanManageWalletTransactions).ConfigureAwait(false)).Succeeded)
        {
            return;
        }

        var walletObjectAddress = new WalletObjectId(walletId, WalletObjectData.Types.Address, destination.DestinationAddress);
        if (await _walletRepository.GetWalletObject(walletObjectAddress).ConfigureAwait(false) is null)
        {
            await _walletRepository.EnsureWalletObject(walletObjectAddress).ConfigureAwait(false);
        }

        await _walletRepository.AddWalletObjectLabels(walletObjectAddress, labels).ConfigureAwait(false);
    }

    private IActionResult RedirectWithError(string storeId, WalletId walletId, string error)
    {
        TempData.SetStatusMessageModel(new StatusMessageModel
        {
            Severity = StatusMessageModel.StatusSeverity.Error,
            Message = error
        });
        return RedirectToAction("WalletSend", "UIWallets", new { area = "Wallets", walletId = walletId.ToString() });
    }

    [HttpGet]
    [Authorize(AuthenticationSchemes = AuthenticationSchemes.Cookie, Policy = WalletPolicies.CanViewWallet)]
    public IActionResult Send(string storeId)
    {
        return View(BuildViewModel(storeId));
    }

    private IActionResult RedirectAfterStart(string storeId, PayjoinSenderStartResult result)
    {
        if (result.PendingTransactionId is not null)
        {
            // The wallet cannot sign on the server, so BTCPay's own screen collects the signature
            // from the vault, a hardware device, a seed or the other multisig signers. Nothing
            // reaches the payjoin directory until that signature arrives.
            TempData.SetStatusMessageModel(new StatusMessageModel
            {
                Severity = StatusMessageModel.StatusSeverity.Info,
                Message = "The payment is ready to sign. The payjoin session starts as soon as the transaction is signed."
            });
            return RedirectToAction(
                "ViewPendingTransaction",
                "UIWallets",
                new
                {
                    area = "Wallets",
                    walletId = new WalletId(storeId, PayjoinConstants.BitcoinCode).ToString(),
                    pendingTransactionId = result.PendingTransactionId
                });
        }

        TempData.SetStatusMessageModel(new StatusMessageModel
        {
            Severity = StatusMessageModel.StatusSeverity.Success,
            Message = $"Payjoin sender session started. If the payjoin does not complete, the plain payment {result.OriginalTransactionId} waits here for your decision."
        });
        return RedirectToAction(nameof(Send), new { storeId });
    }

    [HttpPost("{senderSessionId}/cancel")]
    [Authorize(AuthenticationSchemes = AuthenticationSchemes.Cookie, Policy = WalletPolicies.CanCancelWalletTransactions)]
    public async Task<IActionResult> Cancel(string storeId, string senderSessionId, CancellationToken cancellationToken)
    {
        var result = await _senderSessionProcessor
            .CancelAsync(storeId, senderSessionId, cancellationToken)
            .ConfigureAwait(false);
        return RedirectAfterStop(storeId, result);
    }

    [HttpPost("{senderSessionId}/pay-now")]
    [Authorize(AuthenticationSchemes = AuthenticationSchemes.Cookie, Policy = WalletPolicies.CanBroadcastWalletTransactions)]
    public async Task<IActionResult> PayNow(string storeId, string senderSessionId, CancellationToken cancellationToken)
    {
        var result = await _senderSessionProcessor.PayNowAsync(storeId, senderSessionId, cancellationToken).ConfigureAwait(false);
        return RedirectAfterStop(storeId, result);
    }

    [HttpGet("{senderSessionId}/cancel-on-chain")]
    [Authorize(Policy = WalletPolicies.CanViewWallet)]
    public async Task<IActionResult> ReviewCancellation(string storeId, string senderSessionId)
    {
        var fee = await _senderSessionProcessor.CancellationFeeAsync(storeId, senderSessionId).ConfigureAwait(false);
        if (fee is null || !_senderSessionStore.TryGetSession(senderSessionId, out var session) ||
            session is not { CanCancelOnChain: true } || session.StoreId != storeId)
            return RedirectAfterStop(storeId, PayjoinSenderCancelResult.Failed("Cannot verify the cancellation fee. Check the payment status."));
        return View("Confirm", new ConfirmModel("Cancel this payment on-chain?",
            $"Cancel the {session.AmountSats} sat payment to {session.DestinationAddress} by sending the same coins back to this wallet. " +
            $"The network fee is {fee} sats. The receiver can still send the original. " +
            "If it confirms first, the payment goes through. Do not pay another way until cancellation confirms.",
            "Cancel payment", actionName: nameof(CancelOnChain))
        {
            ActionValues = new { storeId, senderSessionId, feeSats = fee },
            Antiforgery = true
        });
    }

    [HttpPost("{senderSessionId}/cancel-on-chain")]
    [Authorize(Policy = WalletPolicies.CanCancelWalletTransactions)]
    [Authorize(Policy = WalletPolicies.CanCreateWalletTransactions)]
    [Authorize(Policy = WalletPolicies.CanSignWalletTransactions)]
    [Authorize(Policy = WalletPolicies.CanBroadcastWalletTransactions)]
    public async Task<IActionResult> CancelOnChain(string storeId, string senderSessionId, long feeSats, CancellationToken cancellationToken)
    {
        var result = await _senderSessionProcessor.CancelOnChainAsync(storeId, senderSessionId, feeSats, cancellationToken).ConfigureAwait(false);
        return RedirectAfterStop(storeId, result);
    }

    private IActionResult RedirectAfterStop(string storeId, PayjoinSenderCancelResult result)
    {
        TempData.SetStatusMessageModel(new StatusMessageModel
        {
            Severity = result.Success ? StatusMessageModel.StatusSeverity.Success : StatusMessageModel.StatusSeverity.Error,
            Message = !result.Success ? result.Error
                : result.Cancelling
                ? "Cancellation requested. Sign if prompted and wait for confirmation before paying another way."
                : result.BroadcastTransactionId is null
                ? "The payment was cancelled. Nothing was broadcast, so the coins are free again."
                : $"The payjoin was skipped and the plain payment was broadcast as {result.BroadcastTransactionId}."
        });
        return RedirectToAction(nameof(Send), new { storeId });
    }

    private PayjoinSenderViewModel BuildViewModel(string storeId)
    {
        return new PayjoinSenderViewModel
        {
            StoreId = storeId,
            WalletId = new WalletId(storeId, PayjoinConstants.BitcoinCode).ToString(),
            Sessions = _senderSessionStore.GetSessions(storeId)
                .OrderByDescending(x => x.CreatedAt)
                .Select(x => new PayjoinSenderSessionViewModel
                {
                    SenderSessionId = x.SenderSessionId,
                    DestinationAddress = x.DestinationAddress,
                    AmountSats = x.AmountSats,
                    Status = x.Cancelling ? "Cancelling" : x.AwaitsOperator ? "Waiting for your decision" : x.Status switch
                    {
                        PayjoinSenderSessionStatus.Pending => "Pending",
                        PayjoinSenderSessionStatus.CompletedPayjoin => "Completed (payjoin)",
                        PayjoinSenderSessionStatus.CompletedFallback => "Completed (fallback)",
                        PayjoinSenderSessionStatus.Cancelled => "Cancelled on-chain",
                        PayjoinSenderSessionStatus.Failed => "Failed",
                        PayjoinSenderSessionStatus.AwaitingSignature => "Waiting for signature",
                        _ => x.Status.ToString()
                    },
                    Cancelling = x.Cancelling,
                    PendingTransactionId = x.NeedsCancellationSignature ? x.CancellationRequestId : x.Status == PayjoinSenderSessionStatus.AwaitingSignature && !x.AwaitsOperator
                        ? x.PendingTransactionId
                        : null,
                    CanCancel = !x.Cancelling && x.Status is (PayjoinSenderSessionStatus.Pending
                        or PayjoinSenderSessionStatus.AwaitingSignature),
                    PaymentShared = (x.Status is PayjoinSenderSessionStatus.Pending
                        or PayjoinSenderSessionStatus.AwaitingSignature) && x.PaymentExposed,
                    BroadcastTransactionId = x.BroadcastTransactionId ?? x.Cancellation?.GetHash().ToString(),
                    FailureMessage = x.FailureMessage,
                    CreatedAt = x.CreatedAt
                })
                .ToArray()
        };
    }
}
