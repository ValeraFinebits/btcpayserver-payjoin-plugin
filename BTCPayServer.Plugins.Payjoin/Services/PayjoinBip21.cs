using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Payjoin;
using PayjoinUri = Payjoin.Uri;

namespace BTCPayServer.Plugins.Payjoin.Services;

internal enum PayjoinReplayedUriVerdict
{
    Empty,
    NoPayjoinEndpoint,
    MergeLostEndpoint,
    Servable
}

internal static class PayjoinBip21
{
    internal static PayjoinReplayedUriVerdict JudgeReplayedUri(
        string? payjoinUri,
        string invoiceBip21,
        out string mergedPaymentUrl,
        out UniffiException? mergeFault)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(invoiceBip21);

        mergedPaymentUrl = invoiceBip21;
        mergeFault = null;

        if (string.IsNullOrWhiteSpace(payjoinUri))
        {
            return PayjoinReplayedUriVerdict.Empty;
        }

        var merged = MergePayjoinIntoPaymentUrl(invoiceBip21, payjoinUri);
        try
        {
            if (HasSupportedPayjoinEndpoint(merged))
            {
                mergedPaymentUrl = merged;
                return PayjoinReplayedUriVerdict.Servable;
            }

            return HasSupportedPayjoinEndpoint(payjoinUri)
                ? PayjoinReplayedUriVerdict.MergeLostEndpoint
                : PayjoinReplayedUriVerdict.NoPayjoinEndpoint;
        }
        catch (UniffiException e)
        {
            mergeFault = e;
            return PayjoinReplayedUriVerdict.MergeLostEndpoint;
        }
    }

    internal const string EndpointParameterKey = "pj";
    internal const string OutputSubstitutionParameterKey = "pjos";
    private static readonly string[] PayjoinParameterKeys = [OutputSubstitutionParameterKey, EndpointParameterKey];

    internal static bool HasAsyncPayjoinEndpoint(string? paymentUrl)
    {
        return paymentUrl is not null &&
               TryExtractPayjoinQueryParameters(paymentUrl, out var endpointParameter, out _) &&
               System.Uri.TryCreate(System.Uri.UnescapeDataString(endpointParameter[(EndpointParameterKey.Length + 1)..]), UriKind.Absolute, out var endpoint) &&
               endpoint.Fragment.Length > 0 &&
               HasSupportedPayjoinEndpoint(paymentUrl);
    }

    internal static bool HasSupportedPayjoinEndpoint(string paymentUrl)
    {
        try
        {
            using var parsedUri = PayjoinUri.Parse(paymentUrl);
            using var _ = parsedUri.CheckPjSupported();
            return true;
        }
        catch (UriParseException e)
        {
            e.Dispose();
            return false;
        }
        catch (PjNotSupported e)
        {
            e.Dispose();
            return false;
        }
    }

    internal static bool IsPublishableMergedPaymentUrl(string paymentUrl)
    {
        try
        {
            return HasSupportedPayjoinEndpoint(paymentUrl);
        }
        catch (UniffiException e)
        {
            if (e is IDisposable disposable)
            {
                disposable.Dispose();
            }

            return false;
        }
    }

    internal static string MergePayjoinIntoPaymentUrl(string baseUrl, string payjoinUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return payjoinUrl;
        }

        if (string.IsNullOrWhiteSpace(payjoinUrl))
        {
            return baseUrl;
        }

        if (!TryExtractPayjoinQueryParameters(
                payjoinUrl,
                out var endpointParameter,
                out var outputSubstitutionParameter))
        {
            return ReplacePayjoinQueryParameters(baseUrl, []);
        }

        var payjoinParameters = new List<string>();
        if (outputSubstitutionParameter is not null)
        {
            payjoinParameters.Add(outputSubstitutionParameter);
        }

        payjoinParameters.Add(endpointParameter);
        return ReplacePayjoinQueryParameters(baseUrl, payjoinParameters);
    }

    // The payjoin URI parser rejects duplicate or valueless pj/pjos parameters. Detect them before
    // replacing the base query so merging cannot turn an invalid source URI into a servable one.
    private static bool TryExtractPayjoinQueryParameters(
        string url,
        [NotNullWhen(true)] out string? endpointParameter,
        out string? outputSubstitutionParameter)
    {
        endpointParameter = null;
        outputSubstitutionParameter = null;
        var query = GetQuery(url);
        if (string.IsNullOrEmpty(query))
        {
            return false;
        }

        foreach (var segment in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            if (HasQueryKey(segment, EndpointParameterKey))
            {
                if (endpointParameter is not null || !HasNonEmptyQueryValue(segment))
                {
                    return false;
                }

                endpointParameter = segment;
            }
            else if (HasQueryKey(segment, OutputSubstitutionParameterKey))
            {
                if (outputSubstitutionParameter is not null || !HasNonEmptyQueryValue(segment))
                {
                    return false;
                }

                outputSubstitutionParameter = segment;
            }
        }

        return endpointParameter is not null;
    }

    internal static string ReplacePayjoinQueryParameters(string url, IReadOnlyList<string> rawSegments)
    {
        var querySeparatorIndex = url.IndexOf('?', StringComparison.Ordinal);
        var prefix = querySeparatorIndex >= 0 ? url[..querySeparatorIndex] : url;
        var query = querySeparatorIndex >= 0 ? url[(querySeparatorIndex + 1)..] : string.Empty;

        var segments = new List<string>();
        if (!string.IsNullOrEmpty(query))
        {
            foreach (var segment in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!HasAnyQueryKey(segment, PayjoinParameterKeys))
                {
                    segments.Add(segment);
                }
            }
        }

        if (rawSegments.Count > 0)
        {
            var lightningIndex = segments.FindIndex(segment => HasQueryKey(segment, "lightning"));
            var insertIndex = lightningIndex >= 0 ? lightningIndex : segments.Count;
            segments.InsertRange(insertIndex, rawSegments.Where(segment => !string.IsNullOrWhiteSpace(segment)));
        }

        return segments.Count == 0
            ? prefix
            : $"{prefix}?{string.Join("&", segments)}";
    }

    private static string? GetQuery(string url)
    {
        var querySeparatorIndex = url.IndexOf('?', StringComparison.Ordinal);
        return querySeparatorIndex >= 0 && querySeparatorIndex < url.Length - 1
            ? url[(querySeparatorIndex + 1)..]
            : null;
    }

    private static bool HasQueryKey(string segment, string key)
    {
        var keyValueSeparatorIndex = segment.IndexOf('=', StringComparison.Ordinal);
        var segmentKey = keyValueSeparatorIndex >= 0 ? segment[..keyValueSeparatorIndex] : segment;
        return string.Equals(segmentKey, key, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasNonEmptyQueryValue(string segment)
    {
        var keyValueSeparatorIndex = segment.IndexOf('=', StringComparison.Ordinal);
        return keyValueSeparatorIndex >= 0 && keyValueSeparatorIndex < segment.Length - 1;
    }

    private static bool HasAnyQueryKey(string segment, IEnumerable<string> keys)
    {
        return keys.Any(key => HasQueryKey(segment, key));
    }
}
