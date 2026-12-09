using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace AstralPartyChatPlugin;

/// <summary>
/// Discovers the Korean patch font without coupling to another plugin's FairyGUI
/// font alias (which that plugin may unregister when its own UI closes).
/// </summary>
internal static class GameFontLookup
{
    // astral-party-korean-plugin v3.x loads astralkorean_fonts.bundle into a
    // UnityEngine.Font named "AstralKorean ONE Mobile POP", leaving the game's
    // original "Afacad-Regular" unmodified and English-only.
    // v2.x replaced "Afacad-Regular" in-place, so it is accepted only when it
    // actually provides Hangul glyphs.
    internal const string KoreanPluginFontName = "AstralKorean ONE Mobile POP";
    internal const string LegacyGameFontName = "Afacad-Regular";
    private const char HangulProbe = '한';

    private static readonly MethodInfo? FindAllFontsMethod = FindResourcesFontMethod();

    internal static Font? FindPreferredKoreanFont(out bool isPrimary)
    {
        isPrimary = false;
        if (FindAllFontsMethod == null)
            return null;

        try
        {
            var fonts = FindAllFontsMethod.Invoke(null, null) as IEnumerable;
            if (fonts == null)
                return null;

            Font? primary = null;
            Font? legacy = null;
            foreach (var item in fonts)
            {
                if (item is not Font font || font == null)
                    continue;

                if (string.Equals(font.name, KoreanPluginFontName, StringComparison.Ordinal))
                {
                    primary = font;
                }
                else if (primary == null
                    && string.Equals(font.name, LegacyGameFontName, StringComparison.Ordinal)
                    && SupportsHangul(font))
                {
                    legacy = font;
                }
            }

            if (primary != null)
            {
                isPrimary = true;
                return primary;
            }

            return legacy;
        }
        catch
        {
            return null;
        }
    }

    private static bool SupportsHangul(Font font)
    {
        try { return font.HasCharacter(HangulProbe); }
        catch { return false; }
    }

    private static MethodInfo? FindResourcesFontMethod()
    {
        try
        {
            return typeof(Resources)
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, "FindObjectsOfTypeAll", StringComparison.Ordinal)
                    && candidate.IsGenericMethodDefinition
                    && candidate.GetParameters().Length == 0)
                ?.MakeGenericMethod(typeof(Font));
        }
        catch
        {
            return null;
        }
    }
}
