using System;
using BTCPayServer.Abstractions.Models;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ModelBinding.Validation;

namespace BTCPayServer.Plugins.Payjoin.Models;

public class PayjoinStoreSettingsViewModel : PayjoinStoreSettingsInput
{
    public required string StoreId { get; set; }

    [BindNever]
    [ValidateNever]
    public LayoutModel LayoutModel { get; set; } = default!;

    // The saved cold wallet setting no longer parses, so payjoins settle to the hot wallet.
    [BindNever]
    [ValidateNever]
    public bool ColdWalletSettingUnreadable { get; set; }

    public static PayjoinStoreSettingsViewModel FromSettings(string storeId, PayjoinStoreSettings settings, LayoutModel layoutModel)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(layoutModel);

        return new PayjoinStoreSettingsViewModel
        {
            StoreId = storeId,
            PayjoinV2Enabled = settings.PayjoinV2Enabled,
            DirectoryUrls = settings.GetEffectiveDirectoryUrls(),
            DirectoryUrlsText = FormatDirectoryUrlsText(settings.GetEffectiveDirectoryUrls()),
            OhttpRelayUrls = settings.GetEffectiveOhttpRelayUrls(),
            OhttpRelayUrlsText = FormatOhttpRelayUrlsText(settings.GetEffectiveOhttpRelayUrls()),
            ColdWalletDerivationScheme = settings.ColdWalletDerivationScheme,
            MaxFeeRateSatPerVb = settings.MaxFeeRateSatPerVb,
            LayoutModel = layoutModel
        };
    }
}
