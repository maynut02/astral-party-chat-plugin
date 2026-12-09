using System.Buffers.Binary;
using System.Net;
using System.Net.Http;
using UnityEngine;

namespace AstralPartyChatPlugin;

internal static class AstralPartyChatPlugin { public const string PluginVersion = "test"; }

internal static partial class ChatOverlay
{
    private static readonly List<FguiNode> _chatTexts = new();
    private static readonly Dictionary<string, Texture> PublishedTextures = new();
    private static readonly List<bool> RenderRequests = new();
    private static bool HasCharacterPortrait(string? id) =>
        PartyProtocol.IsPlayableCharacterId(PartyProtocol.NormalizeCharacter(id));
    private static void RefreshRenderedCharacterImage(string id, Texture texture) => PublishedTextures[id] = texture;
    private static void ClearRenderedTexture(Texture texture)
    {
        foreach (var id in PublishedTextures.Where(pair => ReferenceEquals(pair.Value, texture)).Select(pair => pair.Key).ToArray())
            PublishedTextures.Remove(id);
    }
    private static void RenderChatMessages(bool force) => RenderRequests.Add(force);

    private static byte[] PngHeader()
    {
        var bytes = new byte[33];
        new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }.CopyTo(bytes, 0);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8, 4), 13);
        new byte[] { 73, 72, 68, 82 }.CopyTo(bytes, 12);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16, 4), 64);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20, 4), 64);
        return bytes;
    }

    private static Texture2D DecodePortrait(string id)
    {
        Require(TryReserveCharacterImageRequest(id, out var generation, out _), "Request could not be reserved.");
        CharacterImageReady.Enqueue(new CharacterImagePayload(id, generation, PngHeader()));
        ProcessCharacterImageDownloads();
        Require(TryGetCharacterTexture(id, out var texture) && texture != null, "Decoded texture is missing.");
        return texture!;
    }

    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    private static void ResetTest()
    {
        ShutdownAssets();
        UpdateNotice.TestReleaseFontAsset();
        PublishedTextures.Clear();
        _chatTexts.Clear();
        RenderRequests.Clear();
        FguiNode.FontRegistrations.Clear();
        FguiNode.TextureReleases.Clear();
        Resources.AvailableFonts = Array.Empty<Font>();
        Time.realtimeSinceStartup = 0f;
        Time.unscaledTime = 0f;
        ImageConversion.DecodeSucceeds = true;
        ImageConversion.DecodeCalls = 0;
        ImageConversion.LastDecodedTexture = null;
        EnsureAssetsRunning();
    }

    public static int Main()
    {
        var passed = 0;
        var checks = new (string Name, Action Run)[]
        {
            ("portraits survive unused-asset cleanup before and during play", () =>
            {
                var texture = DecodePortrait("101");
                var gameOwned = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                foreach (var phase in new[] { "방", "캐릭터 선택", "플레이", "방" })
                {
                    UnityEngine.Object.UnloadUnusedAssets();
                    Require(TryGetCharacterTexture("101", out var cached) && ReferenceEquals(cached, texture), "Portrait lost in " + phase);
                    Require(!TryReserveCharacterImageRequest("101", out _, out _), "Scene change redownloaded a valid texture.");
                }
                Require(gameOwned.IsDestroyed, "Unused-asset simulation did not run.");
                Require(OwnedUnityResources.Count == 1, "Portrait should own only its displayed texture.");
            }),
            ("destroyed native cache entries can be requested and displayed again", () =>
            {
                var old = DecodePortrait("101");
                UnityEngine.Object.Destroy(old);
                Require(old == null && !ReferenceEquals(old, null), "Fixture did not model Unity native-object destruction.");
                // Reserve directly: the request must detect the invalid cache
                // without requiring the lookup/render path to run beforehand.
                Require(TryReserveCharacterImageRequest("101", out var generation, out _), "Dead cache blocked redownload forever.");
                Require(!TryGetCharacterTexture("101", out var missing) && ReferenceEquals(missing, null), "Dead wrapper escaped lookup.");
                Require(FguiNode.TextureReleases.Any(texture => ReferenceEquals(texture, old)), "Dead texture's native wrapper was retained.");
                Require(!PublishedTextures.Values.Any(texture => ReferenceEquals(texture, old)), "Loader retained the released native wrapper.");
                Require(!TryReserveCharacterImageRequest("101", out _, out _), "Duplicate pending download was allowed.");
                CharacterImageReady.Enqueue(new CharacterImagePayload("101", generation, PngHeader()));
                ProcessCharacterImageDownloads();
                Require(TryGetCharacterTexture("101", out var replacement) && replacement != null && !ReferenceEquals(old, replacement), "Replacement texture missing.");
                Require(ReferenceEquals(PublishedTextures["101"], replacement), "Replacement was not published to retained rows.");
                Require(OwnedUnityResources.Count == 1, "Destroyed cached wrapper was retained.");
            }),
            ("shutdown releases owned portraits without destroying game resources", () =>
            {
                var portrait = DecodePortrait("101");
                var gameOwned = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                ShutdownAssets();
                Require(portrait.IsDestroyed && !gameOwned.IsDestroyed, "Shutdown affected wrong resources.");
                Require(CharacterImageRequested.Count == 0 && CharacterImageRetryAfter.Count == 0 && CharacterImageReady.Count == 0,
                    "Shutdown retained pending portrait state.");
                Require(CharacterImageTextures.Count == 0 && OwnedUnityResources.Count == 0, "Shutdown retained cache/resources.");
                Require(!TryReserveCharacterImageRequest("101", out _, out _), "Shutdown allowed another request.");
            }),
            ("old scene-lifetime callbacks cannot overwrite a restarted overlay", () =>
            {
                Require(TryReserveCharacterImageRequest("101", out var oldGeneration, out var token), "Initial request missing.");
                ShutdownAssets();
                Require(token.IsCancellationRequested, "Shutdown did not cancel downloads.");
                EnsureAssetsRunning();
                var current = DecodePortrait("101");
                CharacterImageReady.Enqueue(new CharacterImagePayload("101", oldGeneration, PngHeader()));
                ProcessCharacterImageDownloads();
                Require(TryGetCharacterTexture("101", out var cached) && ReferenceEquals(current, cached), "Old payload replaced current portrait.");
                Require(OwnedUnityResources.Count == 1, "Old payload allocated a leaked texture.");
            }),
            ("decode failure cleans resources and preserves bounded retry", () =>
            {
                Require(TryReserveCharacterImageRequest("101", out var generation, out _), "Initial request missing.");
                ImageConversion.DecodeSucceeds = false;
                CharacterImageReady.Enqueue(new CharacterImagePayload("101", generation, PngHeader()));
                ProcessCharacterImageDownloads();
                Require(OwnedUnityResources.Count == 0 && !TryGetCharacterTexture("101", out _), "Failed decode leaked or cached a texture.");
                Require(ImageConversion.LastDecodedTexture is { IsDestroyed: true }, "Failed decode did not destroy its native texture.");
                Require(!CharacterImageRequested.ContainsKey("101") && !TryReserveCharacterImageRequest("101", out _, out _), "Failed decode bypassed cooldown.");
                CharacterImageRetryAfter["101"] = DateTime.UtcNow.AddSeconds(-1);
                ImageConversion.DecodeSucceeds = true;
                DecodePortrait("101");
            }),
            ("portrait decoding is limited to two payloads per frame", () =>
            {
                foreach (var id in new[] { "101", "102", "103" })
                {
                    Require(TryReserveCharacterImageRequest(id, out var generation, out _), "Request could not be reserved.");
                    CharacterImageReady.Enqueue(new CharacterImagePayload(id, generation, PngHeader()));
                }
                ProcessCharacterImageDownloads();
                Require(ImageConversion.DecodeCalls == 2 && CharacterImageReady.Count == 1, "First frame exceeded the decode budget.");
                Require(PublishedTextures.Count == 2 && CharacterImageRequested.ContainsKey("103"), "Queued portrait was published or released early.");
                ProcessCharacterImageDownloads();
                Require(ImageConversion.DecodeCalls == 3 && CharacterImageReady.Count == 0, "Second frame did not finish the queue.");
                Require(PublishedTextures.Count == 3 && CharacterImageRequested.Count == 0, "Successful portraits retained pending requests.");
                Require(ImageConversion.LastMarkNonReadable, "Portrait decoding retained unnecessary CPU-readable pixels.");
            }),
            ("invalid portrait headers are rejected before native decoding", () =>
            {
                Require(TryReserveCharacterImageRequest("101", out var generation, out _), "Initial request missing.");
                var bytes = PngHeader();
                BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(16, 4), (uint)RemotePayload.MaxPortraitDimension + 1);
                CharacterImageReady.Enqueue(new CharacterImagePayload("101", generation, bytes));
                ProcessCharacterImageDownloads();
                Require(ImageConversion.DecodeCalls == 0 && OwnedUnityResources.Count == 0, "Rejected portrait reached the native decoder.");
                Require(!TryGetCharacterTexture("101", out _) && PublishedTextures.Count == 0, "Rejected portrait was published.");
                Require(!CharacterImageRequested.ContainsKey("101") && !TryReserveCharacterImageRequest("101", out _, out _),
                    "Rejected portrait bypassed retry cooldown.");
            }),
            ("fallback chat font is registered once and released on shutdown", () =>
            {
                RefreshChatFont();
                Require(FguiNode.FontRegistrations.Count == 1, "Fallback font alias was not registered.");
                var registration = FguiNode.FontRegistrations[0];
                Require(registration.Alias == ChatFontName && registration.Font.name == "Malgun Gothic", "Wrong fallback font or alias.");
                Require(ReferenceEquals(registration.Font, _appliedChatFont), "Registered font was not applied.");
                UnityEngine.Object.UnloadUnusedAssets();
                Require(!registration.Font.IsDestroyed, "Fallback font did not survive scene cleanup.");
                RefreshChatFont();
                Require(FguiNode.FontRegistrations.Count == 1, "Unchanged fallback font was registered again.");
                ShutdownAssets();
                Require(registration.Font.IsDestroyed && _font == null && _appliedChatFont == null, "Shutdown retained fallback font state.");
                Require(registration.Disposed && registration.Unregistered, "Shutdown retained the registered native font.");
            }),
            ("preferred game font rebinds retained FairyGUI text and rerenders", () =>
            {
                RefreshChatFont();
                var fallback = FguiNode.FontRegistrations[0].Font;
                var body = new FguiNode();
                var input = new FguiNode();
                _chatTexts.Add(body);
                _chatTexts.Add(input);
                var preferred = new Font { name = PreferredChatFontName };
                Resources.AvailableFonts = new[] { new Font { name = "Other" }, preferred };
                RefreshGameKoreanFont();
                Require(FguiNode.FontRegistrations.Count == 1 && RenderRequests.Count == 0, "Font lookup ignored its retry interval.");
                Time.realtimeSinceStartup = 5f;
                RefreshGameKoreanFont();
                Require(FguiNode.FontRegistrations.Count == 2, "Preferred font was not registered.");
                var registration = FguiNode.FontRegistrations[1];
                Require(registration.Alias == ChatFontName && ReferenceEquals(registration.Font, preferred), "Wrong preferred font alias.");
                Require(FguiNode.FontRegistrations[0].Disposed && !FguiNode.FontRegistrations[0].Unregistered,
                    "Replacement must dispose the previous native font without unregistering the new alias.");
                Require(body.FontAssignments.SequenceEqual(new[] { ChatFontName }) && input.FontAssignments.SequenceEqual(new[] { ChatFontName }),
                    "Retained text did not resolve the replacement font.");
                Require(RenderRequests.SequenceEqual(new[] { true }), "Font replacement did not force message remeasurement.");
                RefreshGameKoreanFont();
                Require(FguiNode.FontRegistrations.Count == 2 && RenderRequests.Count == 1 && body.FontAssignments.Count == 1 && input.FontAssignments.Count == 1,
                    "Unchanged preferred font refreshed retained rows again.");
                ShutdownAssets();
                Require(fallback.IsDestroyed && !preferred.IsDestroyed, "Font shutdown destroyed a game-owned font or leaked the fallback.");
                Require(registration.Disposed && registration.Unregistered, "Shutdown retained the replacement native font.");
            }),
            ("embedded messages icon is decoded once and explicitly released", () =>
            {
                var texture = GetChatIconTexture();
                Require(texture.width == 96 && texture.height == 96, "Embedded messages icon dimensions changed.");
                Require(texture.name == "AstralPartyChatPluginMessagesIcon" && texture.wrapMode == TextureWrapMode.Clamp
                    && texture.filterMode == FilterMode.Bilinear, "Messages icon texture settings were not applied.");
                Require(ImageConversion.DecodeCalls == 1 && ImageConversion.LastMarkNonReadable, "Messages icon was not decoded as non-readable.");
                UnityEngine.Object.UnloadUnusedAssets();
                Require(!texture.IsDestroyed && ReferenceEquals(GetChatIconTexture(), texture), "Messages icon was unloaded or recreated.");
                Require(ImageConversion.DecodeCalls == 1 && OwnedUnityResources.Count == 1, "Cached messages icon was decoded or owned twice.");
                ShutdownAssets();
                Require(texture.IsDestroyed && _chatIconTexture == null, "Shutdown leaked the embedded messages icon.");
                EnsureAssetsRunning();
                var replacement = GetChatIconTexture();
                Require(!ReferenceEquals(texture, replacement) && ImageConversion.DecodeCalls == 2, "Restart reused the destroyed messages icon.");
            }),
            ("missing portraits (HTTP 404) apply exponential backoff and recover when available", () =>
            {
                var requests = new List<string>();
                var responses = new Queue<HttpResponseMessage>();
                for (var i = 0; i < 4; i++)
                    responses.Enqueue(new HttpResponseMessage(HttpStatusCode.NotFound));
                responses.Enqueue(new HttpResponseMessage(HttpStatusCode.InternalServerError));
                responses.Enqueue(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(PngHeader()) });
                using var handler = new FakePortraitHttpHandler(request =>
                {
                    requests.Add(request.RequestUri!.AbsoluteUri);
                    return responses.Dequeue();
                });
                var originalHttp = CharacterImageHttp;
                using var testHttp = CreateCharacterImageHttp(handler);
                CharacterImageHttp = testHttp;
                try
                {
                    var expectedBounds = new (double MinSeconds, double MaxSeconds)[]
                    {
                        (50, 70),
                        (290, 310),
                        (890, 910),
                        (890, 910)
                    };
                    foreach (var (minSeconds, maxSeconds) in expectedBounds)
                    {
                        Require(TryReserveCharacterImageRequest("309", out var generation, out var token), "404 retry could not be reserved.");
                        DownloadCharacterImageAsync("309", generation, token).GetAwaiter().GetResult();
                        Require(!CharacterImageRequested.ContainsKey("309"), "404 left in-flight reservation stuck.");
                        Require(CharacterImageRetryAfter.TryGetValue("309", out var retryAfter), "404 did not record backoff.");
                        var remaining = (retryAfter - DateTime.UtcNow).TotalSeconds;
                        Require(remaining >= minSeconds && remaining <= maxSeconds,
                            $"404 backoff expected {minSeconds}..{maxSeconds}s, got {remaining:F1}s.");
                        Require(!TryReserveCharacterImageRequest("309", out _, out _), "404 backoff was bypassed.");
                        CharacterImageRetryAfter["309"] = DateTime.UtcNow.AddSeconds(-1);
                    }

                    Require(TryReserveCharacterImageRequest("308", out var errGen, out var errToken), "500 retry could not be reserved.");
                    DownloadCharacterImageAsync("308", errGen, errToken).GetAwaiter().GetResult();
                    var transientRemaining = (CharacterImageRetryAfter["308"] - DateTime.UtcNow).TotalSeconds;
                    Require(transientRemaining >= 10 && transientRemaining <= 20,
                        $"Transient 500 error expected ~15s retry, got {transientRemaining:F1}s.");
                    Require(!CharacterImageNotFoundAttempts.ContainsKey("308"), "Transient 500 incremented 404 backoff counter.");

                    Require(TryReserveCharacterImageRequest("309", out var okGen, out var okToken), "Recovery attempt could not be reserved.");
                    DownloadCharacterImageAsync("309", okGen, okToken).GetAwaiter().GetResult();
                    ProcessCharacterImageDownloads();
                    Require(TryGetCharacterTexture("309", out var recovered) && recovered != null, "Recovered portrait was not decoded.");
                    Require(!CharacterImageNotFoundAttempts.ContainsKey("309"), "Successful decode did not clear 404 backoff counter.");
                    Require(requests.First() == "https://file.maynutlab.com/character/UT_Item_Hero_309.png",
                        "Default portrait URL did not match expected R2 path.");
                }
                finally
                {
                    CharacterImageHttp = originalHttp;
                }
            }),
            ("character image URLs prefer validated server entries and reject untrusted URLs", () =>
            {
                Require(ResolveCharacterImageUrl("309") == "https://file.maynutlab.com/character/UT_Item_Hero_309.png",
                    "Fallback portrait URL mismatch.");
                Require(TryReserveCharacterImageRequest("309", out var generation, out _), "Initial request could not be reserved.");
                MarkCharacterImageFailure("309", generation, notFound: true);
                Require(!TryReserveCharacterImageRequest("309", out _, out _), "404 cooldown was not active.");

                // Re-setting the identical default URL keeps 404 backoff intact.
                SetCharacterImageUrls(new Dictionary<string, string>
                {
                    ["309"] = "https://file.maynutlab.com/character/UT_Item_Hero_309.png"
                });
                Require(!TryReserveCharacterImageRequest("309", out _, out _), "Unchanged URL cleared 404 backoff.");

                // Updating to a different validated URL clears 404 backoff immediately; untrusted URLs are ignored.
                SetCharacterImageUrls(new Dictionary<string, string>
                {
                    ["309"] = "https://astral.maynutlab.com/character/hero_309.png",
                    ["308"] = "https://evil.example/character/UT_Item_Hero_308.png",
                    ["../307"] = "https://file.maynutlab.com/character/UT_Item_Hero_307.png"
                });
                Require(ResolveCharacterImageUrl("309") == "https://astral.maynutlab.com/character/hero_309.png",
                    "Validated server portrait URL was not applied.");
                Require(ResolveCharacterImageUrl("308") == "https://file.maynutlab.com/character/UT_Item_Hero_308.png",
                    "Untrusted server portrait URL was not rejected.");
                Require(TryReserveCharacterImageRequest("309", out _, out _),
                    "Changed server portrait URL did not clear stale 404 backoff.");
                ShutdownAssets();
                Require(CharacterImageUrls.Count == 0 && CharacterImageNotFoundAttempts.Count == 0,
                    "Shutdown did not clear character image URLs and 404 attempts.");
            }),
            ("v3 korean patch font takes priority and english-only Afacad-Regular is rejected", () =>
            {
                RefreshChatFont();
                var englishAfacad = new Font { name = GameFontLookup.LegacyGameFontName, HasHangul = false };
                Resources.AvailableFonts = new[] { englishAfacad };
                Time.realtimeSinceStartup = 5f;
                RefreshGameKoreanFont();
                Require(FguiNode.FontRegistrations.Count == 1 && _appliedChatFont!.name == "Malgun Gothic",
                    "English-only Afacad-Regular must not override the Korean fallback font.");

                var koreanV3 = new Font { name = GameFontLookup.KoreanPluginFontName, HasHangul = true };
                Resources.AvailableFonts = new[] { englishAfacad, koreanV3 };
                Time.realtimeSinceStartup = 10f;
                RefreshGameKoreanFont();
                Require(FguiNode.FontRegistrations.Count == 2 && ReferenceEquals(_appliedChatFont, koreanV3),
                    "v3 Korean patch font was not preferred over Afacad-Regular.");

                // Legacy v2 Hangul-capable Afacad-Regular still works when v3 font is absent,
                // and upgrades once the v3 Korean patch font loads later.
                ResetTest();
                RefreshChatFont();
                var legacyV2 = new Font { name = GameFontLookup.LegacyGameFontName, HasHangul = true };
                Resources.AvailableFonts = new[] { legacyV2 };
                Time.realtimeSinceStartup = 5f;
                RefreshGameKoreanFont();
                Require(FguiNode.FontRegistrations.Count == 2 && ReferenceEquals(_appliedChatFont, legacyV2),
                    "Legacy v2 Hangul Afacad-Regular was not accepted.");

                Resources.AvailableFonts = new[] { legacyV2, koreanV3 };
                Time.realtimeSinceStartup = 10f;
                RefreshGameKoreanFont();
                Require(FguiNode.FontRegistrations.Count == 3 && ReferenceEquals(_appliedChatFont, koreanV3),
                    "Legacy v2 font did not upgrade when v3 Korean patch font arrived.");
            }),
            ("update notice font resolves korean patch bundle on late load without destroying patch font", () =>
            {
                var englishAfacad = new Font { name = GameFontLookup.LegacyGameFontName, HasHangul = false };
                Resources.AvailableFonts = new[] { englishAfacad };

                var initial = UpdateNotice.TestGetFont();
                Require(initial.name == "Malgun Gothic", "Update notice should fall back to Malgun Gothic before patch font loads.");
                Require(!UpdateNotice.TestHasPreferredFontUpdate(), "English-only Afacad-Regular must not trigger update notice font upgrade.");

                var koreanV3 = new Font { name = GameFontLookup.KoreanPluginFontName, HasHangul = true };
                Resources.AvailableFonts = new[] { englishAfacad, koreanV3 };
                // Respect fast retry interval before 0.5s.
                Require(!UpdateNotice.TestHasPreferredFontUpdate(), "Update notice font search ignored its retry interval.");
                Time.unscaledTime = 0.5f;
                Require(UpdateNotice.TestHasPreferredFontUpdate(), "Update notice did not detect late-loaded Korean patch font.");

                var upgraded = UpdateNotice.TestGetFont();
                Require(ReferenceEquals(upgraded, koreanV3), "Update notice did not switch to Korean patch font.");
                Time.unscaledTime = 10f;
                Require(!UpdateNotice.TestHasPreferredFontUpdate(), "Update notice kept signaling font update after applying primary font.");

                UpdateNotice.TestReleaseFontAsset();
                Require(initial.IsDestroyed && !koreanV3.IsDestroyed,
                    "Update notice shutdown must destroy only its owned fallback font and preserve the Korean patch font.");
            })
        };
        foreach (var (name, run) in checks)
        {
            ResetTest();
            try { run(); passed++; Console.WriteLine("PASS assets: " + name); }
            catch (Exception error) { Console.Error.WriteLine("FAIL assets: " + name + ": " + error); return 1; }
            finally { ShutdownAssets(); UpdateNotice.TestReleaseFontAsset(); }
        }
        Console.WriteLine($"{passed}/{checks.Length} production portrait asset checks passed. Native cleanup is simulated; no game or network was used.");
        return 0;
    }

    private sealed class FakePortraitHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        public FakePortraitHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_respond(request));
    }
}

internal static partial class UpdateNotice
{
    internal static Font TestGetFont() => GetFont();
    internal static bool TestHasPreferredFontUpdate() => HasPreferredFontUpdate();
    internal static void TestReleaseFontAsset() => ReleaseFontAsset();
}
