using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Dotto.Common;

public static partial class StringUtils
{
    public static bool IsNullOrWhitespace([NotNullWhen(false)] this string? str)
        => string.IsNullOrWhiteSpace(str);

    public static string ReplacePrefix(this string input, string prefixToReplace, string newValue = "")
    {
        if (input.IsNullOrEmpty() || prefixToReplace.IsNullOrEmpty())
            return input;

        return input.StartsWith(prefixToReplace)
            ? string.Concat(newValue, input.AsSpan(prefixToReplace.Length))
            : input;
    }
    
    private static readonly string[] FilesizeSuffixes = [ "B", "KiB", "MiB", "GiB", "TiB", "PiB", "EiB" ];
    
    public static string HumanReadableSize(long size, int decimals = 2)
    {
        if (size == 0)
            return "0" + FilesizeSuffixes[0];

        //  0 => 0  |  1 => 1024 (KiB)  |  2 => 1024*1024 (MiB)  |  ...
        var factorNum = (int)Math.Floor(Math.Log(size, 1024));
        
        var num = Math.Round(size / Math.Pow(1024, factorNum), decimals);
        return $"{num} {FilesizeSuffixes[factorNum]}";
    }

    /// <summary>
    /// .NET HTTP throws a
    /// <a href="https://github.com/dotnet/runtime/blob/d53785bfd37b316f19f5d04f12522a27b966aac3/src/libraries/System.Net.Http/src/System/Net/Http/Headers/ContentDispositionHeaderValue.cs#L404-L408">
    /// hissy fit
    /// </a> when quotes are encountered in the header value.
    /// </summary>
    public static string SanitizeHttpHeaderValue(this string value)
        => value.Replace("\"", "");
    
    public static string VideoCodecToFriendlyName(string vcodec)
    {
        if (Regex.IsMatch(vcodec, @"^(avc|h264)")) return "H264 (AVC)";
        if (Regex.IsMatch(vcodec, @"^(hevc|h265)")) return "H265 (HEVC)";
        if (Regex.IsMatch(vcodec, @"^vp0?9")) return "VP9";

	    return vcodec;
    }

    // the scheme is optional so links pasted without http(s):// (e.g. www.reddit.com/...) are recognized too;
    // the host has to contain a dot and end in an alphabetic TLD
    [GeneratedRegex(@"(?:https?://)?(?:[\w-]+\.)+[a-z]{2,}(?:[/?#][^\s<>]*)?", RegexOptions.IgnoreCase)]
    private static partial Regex UrlRegex();

    private static readonly char[] TrailingUrlPunctuation = [ '.', ',', ';', ':', '!', '?', ')', ']', '}', '"', '\'', '*' ];

    /// <summary>
    /// Makes a link-like string absolute, defaulting to https when it has no scheme.
    /// </summary>
    private static string MakeAbsoluteUrl(string url)
    {
        url = url.TrimEnd(TrailingUrlPunctuation);
        return url.Contains("://", StringComparison.Ordinal) ? url : "https://" + url;
    }

    /// <summary>
    /// Parses a user-supplied string into an absolute URI, accepting links without a scheme
    /// (e.g. "www.reddit.com/r/x" becomes "https://www.reddit.com/r/x").
    /// </summary>
    public static bool TryParseUrl(this string? input, [NotNullWhen(true)] out Uri? uri)
    {
        uri = null;

        if (input.IsNullOrWhitespace())
            return false;

        var candidate = input.Trim();

        if (!candidate.Contains("://", StringComparison.Ordinal))
        {
            // only promote strings that actually look like a link, so plain text
            // ("hello") or yt-dlp queries ("ytsearch:cats") don't turn into bogus URLs
            var host = candidate.Split('/', '?', '#')[0];
            if (!host.Contains('.') || candidate.Any(char.IsWhiteSpace))
                return false;
        }

        return Uri.TryCreate(MakeAbsoluteUrl(candidate), UriKind.Absolute, out uri);
    }

    /// <summary>
    /// Returns the text with a scheme added to every link that lacks one, so pattern matching
    /// against schemeless patterns works regardless of how the link was pasted.
    /// </summary>
    public static string NormalizeUrls(string text)
        => UrlRegex().Replace(text, match => MakeAbsoluteUrl(match.Value));

    public static List<string> MatchUrls(string text)
    {
        return UrlRegex().Matches(text)
            .Select(match => MakeAbsoluteUrl(match.Value))
            .ToList();
    }
}