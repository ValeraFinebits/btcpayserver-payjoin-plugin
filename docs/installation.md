# Install Async Payjoin (Beta)

> [!WARNING]
> Test on a separate BTCPay Server instance with funds you can afford to lose. This beta can disrupt payments or lose funds; a separate store on a production instance is not isolation.

Installation requires server administrator access and BTCPay Server 2.5.0 or later.

## Install

1. Open the top-right **Plugins → Plugin Directory** menu. In the search field, enter the full plugin name **Async Payjoin (Beta)** or `async-payjoin`. Open the result by **ValeraFinebits** and select version **0.5.1**.

   ![Top-right Plugins menu with Plugin Directory and Installed Plugins links](images/02-plugins-menu.png)

2. On the plugin page, select **Install in BTCPay Server → Install → Restart now**. When BTCPay returns, open **Plugins → Installed Plugins** and check the author and version.

For manual installation or an upgrade from Alpha RC3, download `BTCPayServer.Plugins.AsyncPayjoin.btcpay` from the [Beta RC4 release](https://github.com/ValeraFinebits/btcpayserver-payjoin-plugin/releases/tag/v0.5.1-beta.rc.4). Upload the file in **Plugins → Installed Plugins → Upload plugin**, then select **Restart now**. Upgrading from Alpha RC3 records a metadata-only database migration on startup.

Async Payjoin is enabled by default for stores without saved plugin settings. Disable it in stores outside this test.

## Prepare a store

Async Payjoin supports hot wallets created or restored through BTCPay when the wallet is used exclusively through one BTCPay/NBXplorer installation and all used receive/change scripts of its hot signing account are registered in NBXplorer. An offline seed backup is allowed. The wallet's `Source`, NBXplorer's `IsTracked` result, synchronization and importing a seed do not prove that this registration is complete. Restoring a seed with the existing NBXplorer registration is supported; external address generation and incomplete NBXplorer recovery are outside this supported mode. The plugin does not automatically detect or repair a missing address index. Other wallet profiles can still receive ordinary BTCPay payments.

1. The receiving store needs a **hot Bitcoin wallet** with a backed-up recovery phrase and at least one confirmed, spendable native SegWit or Taproot UTXO. A watch-only wallet cannot sign the receiver's inputs. For a new wallet, follow [BTCPay's hot-wallet setup](https://docs.btcpayserver.org/CreateWallet/) and keep the default Segwit address type.
2. In the receiving store's left sidebar, open **Settings → Async Payjoin**. Enable it, keep the default **Directory URLs** and **OHTTP Relay URLs**, leave **Cold wallet** and **Maximum fee rate** empty, and save.

   ![Store Settings menu with Async Payjoin selected and its settings page open](images/05-store-settings-menu.png)

3. Open **Plugins → Async Payjoin** in the left sidebar and check for **Basic prerequisites present** and confirmed receiver inputs. The overview does not test directory or relay reachability.

## Test a payment

1. Open **Payments → Invoices → Create Invoice** and select **Async Payjoin** at checkout. Scan the QR code or open the full `bitcoin:` URI in your own BIP 77 wallet on the same Bitcoin network. Copying only the address omits Payjoin data.

   ![Payments menu with Invoices selected and the Create Invoice button](images/07-create-invoice-menu.png)

2. Send a payment. On the receiving store's **Dashboard → Recent Transactions**, find the matching transaction labeled **Async Payjoin**. Use your sending wallet's result to confirm v2. The invoice settles after the required confirmations.

   ![Store Dashboard showing the Async Payjoin label in Recent Transactions](images/08-recent-transactions.png)

## Running a store with Async Payjoin

- **The customer must pay the exact invoice amount.** A payjoin is prepared only when the customer's transaction pays exactly the amount in the payment link. Any other amount is handled as an ordinary Bitcoin payment.
- **Keep several confirmed coins in the hot wallet.** Each payjoin in progress holds one confirmed coin of the store until it completes or is given up. While every coin is held, new customers pay with an ordinary transaction.
- **Ship and refund only when the invoice is Settled.** Like any unconfirmed payment, an unconfirmed payjoin can still be replaced by another transaction. The invoice follows what confirms, so **Processing** is not final.
- **Maximum fee rate.** The store pays the fee for the input it adds. With the field empty, the limit follows the node's fee estimate: three times the next-block estimate, and never below 25 sat/vB. A customer wallet that asks for a higher rate gets no payjoin and pays with an ordinary transaction.

## When a payjoin does not complete

A payjoin that stops halfway does not block the payment: the customer's wallet first hands over an ordinary transaction that pays the invoice, and that transaction is used instead.

| What happened | What you see | What to do |
|---|---|---|
| The customer's wallet has no BIP 77 support, or the directory or relay could not be reached | An ordinary Bitcoin payment on the invoice, without the **Async Payjoin** label | Nothing |
| The customer's wallet started a payjoin and never signed the store's proposal | The customer's original transaction is broadcast instead and pays the invoice | Nothing |
| The payjoin transaction was replaced before it confirmed | Its payment stops counting toward the invoice, and the invoice shows the transaction that confirmed, if any | Wait for **Settled** before shipping |
| The plugin could not match a payjoin to its invoice | The invoice appears under **Plugins → Async Payjoin → Settlement records needing attention** | Review the invoice, then select **Retry** |

The invoice's event log lists each step in lines that start with `Async Payjoin:`.

BTCPay Server 2.5 removed built-in Payjoin v1. Bitcoin checkout falls back to **Standard Bitcoin** when Async Payjoin is unavailable.

If **Async Payjoin** is missing at checkout, check the store settings and overview. For help, [report an issue](https://github.com/ValeraFinebits/btcpayserver-payjoin-plugin/issues) with server/plugin versions, network, sender wallet, and reproduction steps; remove sensitive data from logs. Report vulnerabilities privately through [SECURITY.md](../SECURITY.md).
