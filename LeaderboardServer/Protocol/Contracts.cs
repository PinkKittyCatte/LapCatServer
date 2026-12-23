using System;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace LapCatCounter.Leaderboard;

public sealed record LeaderboardTotals(long TotalSeconds, long Sessions)
{
    public static readonly LeaderboardTotals Empty = new(0, 0);
    [JsonIgnore]
    public bool IsValid => TotalSeconds is >= 0 and <= 3_155_760_000 && Sessions is >= 0 and <= 1_000_000_000;
    public bool Exceeds(LeaderboardTotals other) => TotalSeconds > other.TotalSeconds || Sessions > other.Sessions;
}
public sealed record RegisterRequest(string Username);
public sealed record ProfileReply(string Username, LeaderboardTotals Totals);
public sealed record LeaderboardRow(long Rank, string Username, long Seconds, long Sessions, bool IsYou);
public sealed record LeaderboardReply(int ApiMajor, string Board, LeaderboardRow[] Entries, ProfileReply? Me);
public sealed record ServiceInfo(int ApiMajor, string Notice);
public sealed record ApiError(string Error);

public static class LeaderboardProtocol
{
    public const int ApiMajor = 1;
    public static bool ValidName(string? name) => name is { Length: >= 3 and <= 24 } && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
    public static bool ValidCode(string? code) => code is { Length: 47 } && code.StartsWith("LCC-", StringComparison.Ordinal) && code.AsSpan(4).ToString().All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    public static string GenerateCode() => "LCC-" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    public static bool ValidBoard(string board) => board == "total";
    public static Uri ServerUri(string text)
    {
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.HostNameType != UriHostNameType.Dns || IPAddress.TryParse(uri.Host, out _) || uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException("Use an HTTPS URL with a DNS hostname, without credentials, a query or a fragment.");
        return new Uri(uri.AbsoluteUri.TrimEnd('/') + "/");
    }
}