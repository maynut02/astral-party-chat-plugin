using UnityEngine;

namespace AstralPartyChatPlugin;

internal static partial class UpdateNotice
{
    private const float FastFontSearchSeconds = 0.5f;
    private const float SlowFontSearchSeconds = 5f;
    private const int FastFontSearchAttempts = 10;

    private static Font? _preferredFont;
    private static bool _preferredFontIsPrimary;
    private static bool _preferredFontWasFound;
    private static Font? _fallbackFont;
    private static Font? _ownedFallbackFont;
    private static Font? _appliedFont;
    private static float _nextFontSearchAt;
    private static int _fontSearchAttempts;

    // Prefer the Korean patch font when loaded; fall back to a Windows font
    // when the notice appears before the patch bundle loads or without it.
    private static Font GetFont()
    {
        var preferred = FindPreferredFont(force: true);
        if (preferred != null)
            return _appliedFont = preferred;

        return _appliedFont = GetFallbackFont();
    }

    private static bool HasPreferredFontUpdate()
    {
        if (_appliedFont == null)
            return true;

        var preferred = FindPreferredFont(force: false);
        return preferred != null && preferred != _appliedFont;
    }

    private static Font? FindPreferredFont(bool force)
    {
        if (_preferredFontWasFound && _preferredFont == null)
        {
            _preferredFontWasFound = false;
            _preferredFontIsPrimary = false;
            _nextFontSearchAt = 0f;
            _fontSearchAttempts = 0;
        }

        if (_preferredFont != null && _preferredFontIsPrimary)
            return _preferredFont;

        var now = Time.unscaledTime;
        if (!force && now < _nextFontSearchAt)
            return _preferredFont;

        _fontSearchAttempts++;
        _nextFontSearchAt = now + (_fontSearchAttempts <= FastFontSearchAttempts
            ? FastFontSearchSeconds
            : SlowFontSearchSeconds);

        var match = GameFontLookup.FindPreferredKoreanFont(out var isPrimary);
        if (match != null)
        {
            _preferredFont = match;
            _preferredFontIsPrimary = isPrimary;
            _preferredFontWasFound = true;
            return match;
        }

        return _preferredFont;
    }

    private static Font GetFallbackFont()
    {
        if (_fallbackFont != null)
            return _fallbackFont;

        foreach (var name in new[] { "Malgun Gothic", "맑은 고딕" })
        {
            try { _ownedFallbackFont = Font.CreateDynamicFontFromOSFont(name, 24); }
            catch { }
            if (_ownedFallbackFont != null)
                break;
        }
        if (_ownedFallbackFont == null)
            return _fallbackFont = Resources.GetBuiltinResource<Font>("Arial.ttf");

        // Survive Unity's unused-asset sweep on scene changes; Shutdown destroys it.
        _ownedFallbackFont.hideFlags |= HideFlags.DontUnloadUnusedAsset;
        return _fallbackFont = _ownedFallbackFont;
    }

    private static void ReleaseFontAsset()
    {
        var owned = _ownedFallbackFont;
        _preferredFont = null;
        _preferredFontIsPrimary = false;
        _preferredFontWasFound = false;
        _fallbackFont = _ownedFallbackFont = _appliedFont = null;
        _nextFontSearchAt = 0f;
        _fontSearchAttempts = 0;
        try
        {
            if (owned != null)
                UnityEngine.Object.Destroy(owned);
        }
        catch { }
    }
}
