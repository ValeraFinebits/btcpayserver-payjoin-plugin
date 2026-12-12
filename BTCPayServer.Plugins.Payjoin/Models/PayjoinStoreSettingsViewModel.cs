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

    /// <summary>
    /// True when the saved settings still name a directory that is shutting down. Set from the
    /// saved settings only, never from the posted form.
    /// </summary>
    [BindNever]
    [ValidateNever]
    public bool UsesRetiredDirectory { get; set; }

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
            LayoutModel = layoutModel,
            UsesRetiredDirectory = settings.UsesRetiredDirectory()
        };
    }
}
