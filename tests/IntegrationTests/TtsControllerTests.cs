using System.Net;
using System.Text.Json;
using Aiursoft.MarkToHtml.Controllers;

namespace Aiursoft.MarkToHtml.Tests.IntegrationTests;

[TestClass]
public class TtsControllerTests : TestBase
{
    [TestMethod]
    public async Task AnonymousAccess_ToVoicesAndSpeech_IsRejectedAndNoTtsUiRendered()
    {
        var homeResponse = await Http.GetAsync("/");
        homeResponse.EnsureSuccessStatusCode();
        var homeHtml = await homeResponse.Content.ReadAsStringAsync();
        Assert.IsFalse(homeHtml.Contains("read-aloud-button", StringComparison.Ordinal),
            "Anonymous users must not see the Read Aloud TTS button.");
        Assert.IsFalse(homeHtml.Contains("tts-player.js", StringComparison.Ordinal),
            "Anonymous users must not load tts-player.js.");

        var voicesResponse = await Http.GetAsync("/tts/voices");
        Assert.IsTrue(
            voicesResponse.StatusCode is HttpStatusCode.Found or HttpStatusCode.Unauthorized,
            $"Anonymous GET /tts/voices must be rejected, got {voicesResponse.StatusCode}.");

        var speechResponse = await Http.PostAsync("/tts/speech",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                { "input", "Hello world" }
            }));
        Assert.IsTrue(
            speechResponse.StatusCode is HttpStatusCode.Found or HttpStatusCode.Unauthorized,
            $"Anonymous POST /tts/speech must be rejected, got {speechResponse.StatusCode}.");
    }

    [TestMethod]
    public async Task AuthenticatedSpeech_WithoutAntiforgeryToken_ReturnsBadRequest()
    {
        await RegisterAndLoginAsync();

        var response = await Http.PostAsync("/tts/speech",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                { "input", "Hello world" }
            }));
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task AuthenticatedGetVoices_ReturnsJsonArray()
    {
        await RegisterAndLoginAsync();

        var response = await Http.GetAsync("/tts/voices");
        response.EnsureSuccessStatusCode();

        var content = await response.Content.ReadAsStringAsync();
        var parsed = JsonSerializer.Deserialize<JsonElement>(content);
        Assert.AreEqual(JsonValueKind.Array, parsed.ValueKind);
    }

    [TestMethod]
    public async Task AuthenticatedSpeech_InvalidInputs_ReturnBadRequest()
    {
        await RegisterAndLoginAsync();

        var emptyResponse = await PostForm("/tts/speech", new Dictionary<string, string>(), tokenUrl: "/");
        Assert.AreEqual(HttpStatusCode.BadRequest, emptyResponse.StatusCode);

        var oversizedResponse = await PostForm("/tts/speech", new Dictionary<string, string>
        {
            { "input", new string('a', TtsController.MaxInputLength + 1) }
        }, tokenUrl: "/");
        Assert.AreEqual(HttpStatusCode.BadRequest, oversizedResponse.StatusCode);

        var badVoiceResponse = await PostForm("/tts/speech", new Dictionary<string, string>
        {
            { "input", "Hello world" },
            { "voice", "../evil voice" }
        }, tokenUrl: "/");
        Assert.AreEqual(HttpStatusCode.BadRequest, badVoiceResponse.StatusCode);

        var badFormatResponse = await PostForm("/tts/speech", new Dictionary<string, string>
        {
            { "input", "Hello world" },
            { "response_format", "exe" }
        }, tokenUrl: "/");
        Assert.AreEqual(HttpStatusCode.BadRequest, badFormatResponse.StatusCode);

        var badSpeedLowResponse = await PostForm("/tts/speech", new Dictionary<string, string>
        {
            { "input", "Hello world" },
            { "speed", "0.1" }
        }, tokenUrl: "/");
        Assert.AreEqual(HttpStatusCode.BadRequest, badSpeedLowResponse.StatusCode);

        var badSpeedHighResponse = await PostForm("/tts/speech", new Dictionary<string, string>
        {
            { "input", "Hello world" },
            { "speed", "9.9" }
        }, tokenUrl: "/");
        Assert.AreEqual(HttpStatusCode.BadRequest, badSpeedHighResponse.StatusCode);
    }

    [TestMethod]
    public async Task AuthenticatedSpeech_ValidInputWithCsrf_DoesNotLeakConfigDetails()
    {
        await RegisterAndLoginAsync();

        var response = await PostForm("/tts/speech", new Dictionary<string, string>
        {
            { "input", "Hello world" },
            { "voice", "alloy" },
            { "response_format", "mp3" },
            { "speed", "1.0" }
        }, tokenUrl: "/");

        var content = await response.Content.ReadAsStringAsync();

        if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
        {
            var parsed = JsonSerializer.Deserialize<JsonElement>(content);
            Assert.IsTrue(parsed.TryGetProperty("error", out var errorProp));
            var errorMessage = errorProp.GetString() ?? string.Empty;
            Assert.DoesNotContain("TtsSettings", errorMessage, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ApiToken", errorMessage, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            response.EnsureSuccessStatusCode();
            Assert.IsTrue(response.Content.Headers.ContentType?.MediaType?.StartsWith("audio/") ?? false);
        }
    }
}
