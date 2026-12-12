using System;
using System.Collections.Generic;
using System.Linq;

namespace BTCPayServer.Plugins.Payjoin.Models;

public class PayjoinStoreSettings
{
    // A relay and a directory run by the same operator could link the merchant's IP address to
    // its mailbox, so every default directory sits on a different domain from every default relay.
    private static readonly Uri[] DefaultDirectoryUrlValues =
    [
        new("https://pj.pow.plan-b.foundation/"),
        new("https://payjoin.lab.vinteum.org/")
    ];

    // Directories that earlier versions shipped as defaults and that are shutting down. A store
    // that saved its settings keeps them until its owner switches; saved settings are never
    // rewritten without the owner asking.
    private static readonly string[] RetiredDirectoryHosts =
    [
        "payjo.in",
        "lets.payjo.in"
    ];

    private static readonly Uri[] DefaultOhttpRelayUrlValues =
    [
        new("https://pj.benalleng.com"),
        new("https://pj.bobspacebkk.com"),
        new("https://payjoin.achow101.com")
    ];

    public const bool DefaultPayjoinV2Enabled = true;

    /// <summary>
    /// Bounds for <see cref="MaxFeeRateSatPerVb"/>. Every path that accepts or derives the cap
    /// applies these, so the UI form, the API model, and the estimate-driven fallback cannot
    /// disagree about what a valid fee rate is.
    /// </summary>
    public const long MinFeeRateSatPerVb = 1;

    public const long MaxFeeRateSatPerVbLimit = 100_000;

    public static IReadOnlyList<Uri> DefaultDirectoryUrls { get; } = Array.AsReadOnly(DefaultDirectoryUrlValues);

    public static IReadOnlyList<Uri> DefaultOhttpRelayUrls { get; } = Array.AsReadOnly(DefaultOhttpRelayUrlValues);

    public bool PayjoinV2Enabled { get; set; } = DefaultPayjoinV2Enabled;

    public IReadOnlyList<Uri>? DirectoryUrls { get; set; } = DefaultDirectoryUrls;

    public IReadOnlyList<Uri>? OhttpRelayUrls { get; set; } = DefaultOhttpRelayUrls;

    public string? ColdWalletDerivationScheme { get; set; }

    /// <summary>
    /// Maximum effective fee rate the receiver session accepts, in sat/vB. When unset, the cap is
    /// derived from the platform's fee estimation.
    /// </summary>
    public long? MaxFeeRateSatPerVb { get; set; }

    public IReadOnlyList<Uri> GetEffectiveDirectoryUrls()
    {
        var directoryUrls = NormalizeUrls(DirectoryUrls);
        return directoryUrls.Count > 0 ? directoryUrls : [];
    }

    public IReadOnlyList<Uri> GetEffectiveOhttpRelayUrls()
    {
        var relayUrls = NormalizeUrls(OhttpRelayUrls);
        return relayUrls.Count > 0 ? relayUrls : [];
    }

    public static bool IsRetiredDirectoryUrl(Uri? directoryUrl)
    {
        return directoryUrl is { IsAbsoluteUri: true } &&
               RetiredDirectoryHosts.Contains(directoryUrl.Host, StringComparer.OrdinalIgnoreCase);
    }

    public bool UsesRetiredDirectory()
    {
        return GetEffectiveDirectoryUrls().Any(IsRetiredDirectoryUrl);
    }

    /// <summary>
    /// The store's directories with every retired one taken out and the current defaults added.
    /// Directories the owner added on their own stay, in their saved order, ahead of the defaults.
    /// A default directory on the same domain as one of the store's relays is left out, so custom
    /// relays keep the same separation from the directories as the default relays.
    /// </summary>
    public IReadOnlyList<Uri> GetDirectoryUrlsWithRetiredReplaced()
    {
        var relayDomains = GetEffectiveOhttpRelayUrls()
            .Select(OperatorDomain)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return NormalizeUrls(GetEffectiveDirectoryUrls()
            .Where(static directoryUrl => !IsRetiredDirectoryUrl(directoryUrl))
            .Concat(DefaultDirectoryUrls.Where(directoryUrl => !relayDomains.Contains(OperatorDomain(directoryUrl)))));
    }

    // The last two host labels stand in for the operator's registrable domain. That holds for
    // every default directory, none of which sits under a multi-label public suffix, so a relay
    // under such a suffix can never match a default directory by mistake.
    internal static string OperatorDomain(Uri url)
    {
        return string.Join('.', url.Host.Split('.').TakeLast(2));
    }

    public void NormalizeUrlSettings()
    {
        DirectoryUrls = NormalizeUrls(DirectoryUrls);
        OhttpRelayUrls = NormalizeUrls(OhttpRelayUrls);
    }

    internal static IReadOnlyList<Uri> NormalizeDirectoryUrls(IEnumerable<Uri?>? directoryUrls)
    {
        return NormalizeUrls(directoryUrls);
    }

    internal static IReadOnlyList<Uri> NormalizeOhttpRelayUrls(IEnumerable<Uri?>? relayUrls)
    {
        return NormalizeUrls(relayUrls);
    }

    internal static bool IsSupportedUrl(Uri? url)
    {
        return url is { IsAbsoluteUri: true } &&
               string.Equals(url.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyList<Uri> NormalizeUrls(IEnumerable<Uri?>? urls)
    {
        if (urls is null)
        {
            return [];
        }

        return urls
            .Where(IsSupportedUrl)
            .Select(static url => url!)
            .DistinctBy(static url => url.AbsoluteUri, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
}
