using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;

namespace AstralPartyChatPlugin;

// Mirrors shared/types/party.ts and server/utils/party-chat.ts in astral-patch-site.
internal static class PartyProtocol
{
    public const int HistoryLimit = 300;
    public const int MaxTextLength = 1000;
    public const int MinPlayableHeroId = 1;
    public const int MaxPlayableHeroId = 999_999;
    public const int MaxCharacterImageUrlLength = 256;
    public const string CharacterImageBaseUrl = "https://file.maynutlab.com/character/";

    public static bool IsRoomId(string value) => value.Length == 6
        && value.All(character => character is >= '0' and <= '9');

    public static bool IsPlayableHeroId(int heroId) =>
        heroId is >= MinPlayableHeroId and <= MaxPlayableHeroId;

    // Canonical positive ASCII integer string matching /^[1-9][0-9]{0,5}$/.
    public static bool IsPlayableCharacterId(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 6) return false;
        if (value[0] is < '1' or > '9') return false;
        for (var index = 1; index < value.Length; index++)
            if (value[index] is < '0' or > '9') return false;
        return true;
    }

    public static int TextLength(string value)
    {
        var length = 0;
        foreach (var rune in value.EnumerateRunes()) length++;
        return length;
    }

    public static string LimitText(string value, int maxLength)
    {
        var position = 0;
        var length = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (length++ == maxLength) break;
            position += rune.Utf16SequenceLength;
        }
        return position == value.Length ? value : value[..position];
    }

    public static string NormalizeCharacter(string? value)
    {
        var normalized = value?.Trim() ?? string.Empty;
        if (normalized is "unselected" or "spectator") return normalized;
        return IsPlayableCharacterId(normalized) ? normalized : "spectator";
    }

    public static string FormatFallbackCharacterName(string? characterId)
    {
        var normalized = NormalizeCharacter(characterId);
        if (normalized == "spectator") return "관전";
        if (normalized == "unselected") return "미선택";
        return "캐릭터 #" + normalized;
    }

    public static string GetCharacterImageUrl(string? characterId)
    {
        var normalized = NormalizeCharacter(characterId);
        if (!IsPlayableCharacterId(normalized)) return string.Empty;
        return CharacterImageBaseUrl + "UT_Item_Hero_" + normalized + ".png";
    }

    public static bool TryNormalizeCharacterImageUrl(string? value, out string url)
    {
        url = string.Empty;
        var trimmed = value?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || trimmed.Length > MaxCharacterImageUrlLength) return false;
        if (trimmed.Contains("..", StringComparison.Ordinal)
            || trimmed.Contains('\\', StringComparison.Ordinal)
            || trimmed.Contains('?', StringComparison.Ordinal)
            || trimmed.Contains('#', StringComparison.Ordinal))
            return false;
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        if (!uri.IsDefaultPort || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0) return false;
        if (!string.Equals(uri.Host, "file.maynutlab.com", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(uri.Host, "astral.maynutlab.com", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!uri.AbsolutePath.StartsWith("/", StringComparison.Ordinal)
            || !uri.AbsolutePath.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            return false;
        url = uri.AbsoluteUri;
        return true;
    }

    public static string NormalizeOrder(string? value)
    {
        var normalized = value?.Trim().ToUpperInvariant() ?? string.Empty;
        return normalized is "P1" or "P2" or "P3" or "P4" ? normalized : string.Empty;
    }
}

internal sealed class PartyChatOptions
{
    public string SiteOrigin { get; init; } = "https://astral.maynutlab.com";
    public Uri RoomUri { get; init; } = new("https://astral.maynutlab.com/api/party/rooms");
    public Uri CharactersUri { get; init; } = new("https://astral.maynutlab.com/api/party/characters");
    public Uri WebSocketUri { get; init; } = new("wss://astral.maynutlab.com/ws/party");
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan MaxRetryDelay { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan RateLimitRetryDelay { get; init; } = TimeSpan.FromMinutes(1);
    public TimeSpan CharacterNamesRefreshCooldown { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan SendTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan JoinTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan HeartbeatTimeout { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan PresenceTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan PresenceRetryDelay { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan MessageTimeout { get; init; } = TimeSpan.FromSeconds(15);
    public Func<WebSocket> CreateSocket { get; init; } = () => new ClientWebSocket();
    public Func<WebSocket, Uri, CancellationToken, Task> ConnectSocket { get; init; }
        = (socket, uri, token) => ((ClientWebSocket)socket).ConnectAsync(uri, token);
}
