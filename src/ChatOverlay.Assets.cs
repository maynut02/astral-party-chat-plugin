using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;

namespace AstralPartyChatPlugin;

internal static partial class ChatOverlay
{
    private const string PreferredChatFontName = "Afacad-Regular";
    private static readonly TimeSpan TransientPortraitRetryDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan[] NotFoundPortraitBackoffDelays =
    {
        TimeSpan.FromSeconds(60),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(15)
    };
    private static readonly object CharacterImageSync = new();
    private static readonly Dictionary<string, Texture2D> CharacterImageTextures =
        new(StringComparer.Ordinal);
    private static readonly Dictionary<string, long> CharacterImageRequested =
        new(StringComparer.Ordinal);
    private static readonly Dictionary<string, DateTime> CharacterImageRetryAfter =
        new(StringComparer.Ordinal);
    private static readonly Dictionary<string, int> CharacterImageNotFoundAttempts =
        new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string> CharacterImageUrls =
        new(StringComparer.Ordinal);
    private static readonly Queue<CharacterImagePayload> CharacterImageReady = new();
    private static HttpClient CharacterImageHttp = CreateCharacterImageHttp();
    private static readonly List<UnityEngine.Object> OwnedUnityResources = new();
    private static readonly MethodInfo? FindAllFontsMethod = FindResourcesFontMethod();

    private static CancellationTokenSource? _characterImageLifetime;
    private static long _characterImageGeneration;
    private static bool _assetsShutdown = true;
    private static Font? _gameKoreanFont;
    private static Font? _appliedChatFont;
    private static Font? _font;
    private static Texture2D? _chatIconTexture;
    private static float _nextFontSearchAt;
    private static bool _fontWasFound;

    private static HttpClient CreateCharacterImageHttp(HttpMessageHandler? handler = null)
    {
        var client = handler == null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        client.Timeout = TimeSpan.FromSeconds(12);
        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "AstralPartyChatPlugin/" + AstralPartyChatPlugin.PluginVersion);
        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "Origin",
            "https://astral.maynutlab.com");
        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "Accept",
            "image/png,image/*;q=0.8,*/*;q=0.5");
        return client;
    }

    public static void SetCharacterImageUrls(IReadOnlyDictionary<string, string>? urls)
    {
        lock (CharacterImageSync)
        {
            var previous = new Dictionary<string, string>(CharacterImageUrls, StringComparer.Ordinal);
            CharacterImageUrls.Clear();
            if (urls == null)
                return;

            foreach (var pair in urls)
            {
                var id = pair.Key?.Trim() ?? string.Empty;
                if (!PartyProtocol.IsPlayableCharacterId(id))
                    continue;
                if (!PartyProtocol.TryNormalizeCharacterImageUrl(pair.Value, out var normalizedUrl))
                    continue;

                CharacterImageUrls[id] = normalizedUrl;
                var previousUrl = previous.TryGetValue(id, out var existing)
                    ? existing
                    : PartyProtocol.GetCharacterImageUrl(id);
                if (!string.Equals(previousUrl, normalizedUrl, StringComparison.Ordinal))
                {
                    CharacterImageRetryAfter.Remove(id);
                    CharacterImageNotFoundAttempts.Remove(id);
                }
            }
        }
    }

    private static string ResolveCharacterImageUrl(string characterId)
    {
        var normalized = PartyProtocol.NormalizeCharacter(characterId);
        if (!PartyProtocol.IsPlayableCharacterId(normalized))
            return string.Empty;

        lock (CharacterImageSync)
        {
            if (CharacterImageUrls.TryGetValue(normalized, out var configuredUrl)
                && configuredUrl.Length > 0)
                return configuredUrl;
        }
        return PartyProtocol.GetCharacterImageUrl(normalized);
    }

    private static void EnsureAssetsRunning()
    {
        lock (CharacterImageSync)
        {
            if (!_assetsShutdown
                && _characterImageLifetime != null
                && !_characterImageLifetime.IsCancellationRequested)
                return;

            _characterImageLifetime?.Dispose();
            _characterImageLifetime = new CancellationTokenSource();
            _characterImageGeneration++;
            _assetsShutdown = false;
        }
    }

    private static void ShutdownAssets()
    {
        CancellationTokenSource? lifetime;
        lock (CharacterImageSync)
        {
            _assetsShutdown = true;
            _characterImageGeneration++;
            lifetime = _characterImageLifetime;
            _characterImageLifetime = null;
            CharacterImageRequested.Clear();
            CharacterImageRetryAfter.Clear();
            CharacterImageNotFoundAttempts.Clear();
            CharacterImageUrls.Clear();
            CharacterImageReady.Clear();
            CharacterImageTextures.Clear();
        }

        try { lifetime?.Cancel(); }
        catch { }
        lifetime?.Dispose();
        // Nodes have already been disposed by Shutdown. Free FairyGUI's
        // materials and font callbacks before destroying owned Unity assets.
        try { FguiNode.ShutdownResources(); }
        catch { }

        for (var index = OwnedUnityResources.Count - 1; index >= 0; index--)
        {
            var resource = OwnedUnityResources[index];
            try
            {
                if (resource != null)
                    UnityEngine.Object.Destroy(resource);
            }
            catch { }
        }
        OwnedUnityResources.Clear();

        _gameKoreanFont = null;
        _appliedChatFont = null;
        _font = null;
        _chatIconTexture = null;
        _fontWasFound = false;
        _nextFontSearchAt = 0f;
    }

    private static T TrackOwnedUnityResource<T>(T resource)
        where T : UnityEngine.Object
    {
        if (resource is null)
            throw new ArgumentNullException(nameof(resource));

        // Keep overlay-owned resources alive across Unity's scene cleanup;
        // ShutdownAssets explicitly releases them.
        resource.hideFlags |= HideFlags.DontUnloadUnusedAsset;
        OwnedUnityResources.Add(resource);
        return resource;
    }

    private static void ReleaseOwnedUnityResource(UnityEngine.Object? resource)
    {
        if (resource is null)
            return;

        if (resource is Texture texture)
        {
            ClearRenderedTexture(texture);
            FguiNode.ReleaseTexture(texture);
        }

        OwnedUnityResources.Remove(resource);
        if (resource == null)
            return;
        try { UnityEngine.Object.Destroy(resource); }
        catch { }
    }

    private static void RequestCharacterImage(string characterId)
    {
        var id = PartyProtocol.NormalizeCharacter(characterId);
        if (!HasCharacterPortrait(id))
            return;

        if (TryReserveCharacterImageRequest(id, out var generation, out var token))
            _ = DownloadCharacterImageAsync(id, generation, token);
    }

    private static bool TryReserveCharacterImageRequest(string id, out long generation, out CancellationToken token)
    {
        generation = 0;
        token = default;
        lock (CharacterImageSync)
        {
            if (_assetsShutdown
                || _characterImageLifetime == null
                || _characterImageLifetime.IsCancellationRequested
                || TryGetCharacterTexture(id, out _)
                || CharacterImageRequested.ContainsKey(id))
                return false;

            if (CharacterImageRetryAfter.TryGetValue(id, out var retryAfter)
                && DateTime.UtcNow < retryAfter)
                return false;

            generation = _characterImageGeneration;
            token = _characterImageLifetime.Token;
            CharacterImageRequested[id] = generation;
            return true;
        }
    }

    private static async Task DownloadCharacterImageAsync(
        string characterId,
        long generation,
        CancellationToken cancellationToken)
    {
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(12));
            var url = ResolveCharacterImageUrl(characterId);
            if (url.Length == 0)
            {
                MarkCharacterImageFailure(characterId, generation, notFound: true);
                return;
            }
            using var response = await CharacterImageHttp.GetAsync(
                url, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                MarkCharacterImageFailure(characterId, generation, notFound: true);
                return;
            }
            response.EnsureSuccessStatusCode();
            var bytes = await RemotePayload.ReadBytesAsync(
                response.Content, RemotePayload.MaxPortraitBytes, deadline.Token).ConfigureAwait(false);
            if (!RemotePayload.IsSafePortraitPng(bytes, out _, out _))
                throw new System.IO.InvalidDataException("Portrait PNG dimensions or format rejected.");

            lock (CharacterImageSync)
            {
                if (_assetsShutdown
                    || generation != _characterImageGeneration
                    || cancellationToken.IsCancellationRequested)
                    return;

                CharacterImageReady.Enqueue(
                    new CharacterImagePayload(characterId, generation, bytes));
            }
        }
        catch
        {
            MarkCharacterImageFailure(characterId, generation);
        }
    }

    private static TimeSpan GetPortraitFailureDelayLocked(string characterId, bool notFound)
    {
        if (!notFound)
            return TransientPortraitRetryDelay;

        CharacterImageNotFoundAttempts.TryGetValue(characterId, out var attempts);
        CharacterImageNotFoundAttempts[characterId] = attempts + 1;
        var index = Math.Min(attempts, NotFoundPortraitBackoffDelays.Length - 1);
        return NotFoundPortraitBackoffDelays[index];
    }

    private static void MarkCharacterImageFailure(string characterId, long generation, bool notFound = false)
    {
        lock (CharacterImageSync)
        {
            if (generation != _characterImageGeneration)
                return;

            if (CharacterImageRequested.TryGetValue(characterId, out var requestedGeneration)
                && requestedGeneration == generation)
                CharacterImageRequested.Remove(characterId);

            CharacterImageRetryAfter[characterId] =
                DateTime.UtcNow + GetPortraitFailureDelayLocked(characterId, notFound);
        }
    }

    private static void ProcessCharacterImageDownloads()
    {
        // Spread native decoding work over frames when several portraits arrive together.
        for (var processed = 0; processed < 2; processed++)
        {
            CharacterImagePayload item;
            lock (CharacterImageSync)
            {
                if (CharacterImageReady.Count == 0)
                    return;

                item = CharacterImageReady.Dequeue();
                if (_assetsShutdown || item.Generation != _characterImageGeneration)
                    continue;
            }

            Texture2D? texture = null;
            try
            {
                if (!RemotePayload.IsSafePortraitPng(item.Bytes, out var width, out var height))
                    throw new System.IO.InvalidDataException("Portrait PNG dimensions or format rejected.");
                texture = TrackOwnedUnityResource(
                    new Texture2D(2, 2, TextureFormat.RGBA32, false));
                texture.name = "AstralPartyChatPluginCharacter_" + item.CharacterId;
                texture.wrapMode = TextureWrapMode.Clamp;
                texture.filterMode = FilterMode.Bilinear;

                var il2CppBytes = new Il2CppStructArray<byte>(item.Bytes);
                if (!ImageConversion.LoadImage(texture, il2CppBytes, true)
                    || texture.width != width || texture.height != height)
                {
                    ReleaseOwnedUnityResource(texture);
                    MarkCharacterImageFailure(item.CharacterId, item.Generation);
                    continue;
                }

                var accepted = false;
                lock (CharacterImageSync)
                {
                    if (!_assetsShutdown
                        && item.Generation == _characterImageGeneration)
                    {
                        CharacterImageTextures[item.CharacterId] = texture;
                        CharacterImageRequested.Remove(item.CharacterId);
                        CharacterImageRetryAfter.Remove(item.CharacterId);
                        CharacterImageNotFoundAttempts.Remove(item.CharacterId);
                        accepted = true;
                    }
                }

                if (accepted)
                {
                    RefreshRenderedCharacterImage(item.CharacterId, texture);
                }
                else
                {
                    ReleaseOwnedUnityResource(texture);
                }
            }
            catch
            {
                ReleaseOwnedUnityResource(texture);
                MarkCharacterImageFailure(item.CharacterId, item.Generation);
            }
        }
    }

    private static bool TryGetCharacterTexture(string characterId, out Texture2D? texture)
    {
        lock (CharacterImageSync)
        {
            if (CharacterImageTextures.TryGetValue(characterId, out texture))
            {
                if (texture != null)
                    return true;

                // A destroyed Unity object still has a managed wrapper. Evict
                // it so the next refresh can request this exact ID again.
                CharacterImageTextures.Remove(characterId);
                ReleaseOwnedUnityResource(texture);
            }
            texture = null;
            return false;
        }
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

    /// <summary>
    /// FairyGUI font alias for all chat text. It maps to the game's regular
    /// font once loaded, and to the Windows Korean font until then.
    /// </summary>
    private const string ChatFontName = "AstralPartyChat";

    private static void RefreshChatFont()
    {
        var font = FindGameKoreanFont() ?? GetFont();
        if (font == _appliedChatFont)
            return;
        FguiNode.RegisterFont(ChatFontName, font);
        _appliedChatFont = font;
    }

    private static Texture2D GetChatIconTexture()
    {
        if (_chatIconTexture != null)
            return _chatIconTexture;

        var texture = TrackOwnedUnityResource(new Texture2D(2, 2, TextureFormat.RGBA32, false));
        texture.name = "AstralPartyChatPluginMessagesIcon";
        texture.wrapMode = TextureWrapMode.Clamp;
        texture.filterMode = FilterMode.Bilinear;
        var pngBytes = Convert.FromBase64String(MessagesIconData.PngBase64);
        if (!ImageConversion.LoadImage(texture, new Il2CppStructArray<byte>(pngBytes), true))
            throw new InvalidOperationException("Failed to load embedded messages.svg raster.");
        return _chatIconTexture = texture;
    }

    private static Font? FindGameKoreanFont()
    {
        if (_gameKoreanFont != null)
            return _gameKoreanFont;

        var now = Time.realtimeSinceStartup;
        if (now < _nextFontSearchAt)
            return null;

        _nextFontSearchAt = now + 5f;
        if (FindAllFontsMethod == null)
            return null;

        try
        {
            var fonts = FindAllFontsMethod.Invoke(null, null) as IEnumerable;
            if (fonts == null)
                return null;

            Font? match = null;
            foreach (var item in fonts)
            {
                if (item is Font font
                    && string.Equals(font.name, PreferredChatFontName, StringComparison.Ordinal))
                    match = font;
            }

            _gameKoreanFont = match;
            _fontWasFound = match != null;
            return match;
        }
        catch
        {
            return null;
        }
    }

    private static void RefreshGameKoreanFont()
    {
        // A destroyed cached Unity font is the only reason to invalidate a
        // successful lookup. Missing fonts are retried on a five-second timer.
        if (_fontWasFound && _gameKoreanFont == null)
        {
            _fontWasFound = false;
            _nextFontSearchAt = 0f;
        }

        var preferred = FindGameKoreanFont();
        if (preferred == null || preferred == _appliedChatFont)
            return;

        RefreshChatFont();
        // Each text resolves the alias again and re-measures with the new font.
        foreach (var text in _chatTexts)
            text.SetFont(ChatFontName);
        RenderChatMessages(force: true);
    }

    private static Font GetFont()
    {
        if (_font != null)
            return _font;

        try { _font = CreateOwnedFallbackFont("Malgun Gothic"); }
        catch { }

        if (_font == null)
        {
            try { _font = CreateOwnedFallbackFont("맑은 고딕"); }
            catch { }
        }

        if (_font == null)
            _font = Resources.GetBuiltinResource<Font>("Arial.ttf");

        return _font;
    }

    private static Font? CreateOwnedFallbackFont(string fontName)
    {
        var font = Font.CreateDynamicFontFromOSFont(fontName, 24);
        return font == null ? null : TrackOwnedUnityResource(font);
    }

    private readonly struct CharacterImagePayload
    {
        public CharacterImagePayload(string characterId, long generation, byte[] bytes)
        {
            CharacterId = characterId;
            Generation = generation;
            Bytes = bytes;
        }

        public string CharacterId { get; }
        public long Generation { get; }
        public byte[] Bytes { get; }
    }
}
