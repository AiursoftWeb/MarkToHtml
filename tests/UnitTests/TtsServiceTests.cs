using System.Net;
using System.Text;
using System.Text.Json;
using Aiursoft.MarkToHtml.Configuration;
using Aiursoft.MarkToHtml.Controllers;
using Aiursoft.MarkToHtml.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Aiursoft.MarkToHtml.Tests.UnitTests;

[TestClass]
public class TtsServiceTests
{
    private class FakeHttpMessageHandler(HttpResponseMessage response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(response);
        }
    }

    private class FakeHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    [TestMethod]
    public async Task GetVoicesAsync_ReturnsVoices()
    {
        var jsonResponse = "[{\"name\":\"alloy\",\"filename\":\"alloy.wav\",\"size_kb\":123.4}]";
        var fakeResponse = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(jsonResponse, Encoding.UTF8, "application/json")
        };
        var handler = new FakeHttpMessageHandler(fakeResponse);
        var httpClient = new HttpClient(handler);
        var factory = new FakeHttpClientFactory(httpClient);
        var settings = Options.Create(new TtsSettings { BaseUrl = "http://tts.local", ApiToken = "token" });

        var service = new TtsService(factory, settings, NullLogger<TtsService>.Instance);
        var voices = await service.GetVoicesAsync();

        Assert.AreEqual(1, voices.Count);
        Assert.AreEqual("alloy", voices[0].Name);
    }

    [TestMethod]
    public async Task GenerateSpeechAsync_ReturnsStreamAndContentType()
    {
        var fakeResponse = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([1, 2, 3, 4])
        };
        var handler = new FakeHttpMessageHandler(fakeResponse);
        var httpClient = new HttpClient(handler);
        var factory = new FakeHttpClientFactory(httpClient);
        var settings = Options.Create(new TtsSettings { BaseUrl = "http://tts.local", ApiToken = "token" });

        var service = new TtsService(factory, settings, NullLogger<TtsService>.Instance);
        var (stream, contentType) = await service.GenerateSpeechAsync("hello", format: "mp3");

        Assert.IsNotNull(stream);
        Assert.AreEqual("audio/mpeg", contentType);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("   ")]
    public void ChunkText_EmptyOrNull_ReturnsEmptyList(string? text)
    {
        var result = TtsService.ChunkText(text!);
        Assert.AreEqual(0, result.Count);
    }

    [TestMethod]
    public void ChunkText_ShortText_ReturnsSingleChunk()
    {
        var result = TtsService.ChunkText("Hello world.");
        Assert.AreEqual(1, result.Count);
        Assert.AreEqual("Hello world.", result[0]);
    }

    [TestMethod]
    public void ChunkText_SplitsAtPeriod()
    {
        var text = string.Join(" ", Enumerable.Repeat("This is a sentence.", 20));
        var result = TtsService.ChunkText(text);

        Assert.IsTrue(result.Count > 1);
        for (var i = 0; i < result.Count - 1; i++)
        {
            var endsWithDelimiter = result[i].EndsWith('.') || result[i].EndsWith('。') ||
                                     result[i].EndsWith(',') || result[i].EndsWith('，') ||
                                     result[i].EndsWith('!') || result[i].EndsWith('！') ||
                                     result[i].EndsWith('?') || result[i].EndsWith('？') ||
                                     result[i].EndsWith(';') || result[i].EndsWith('；');
            Assert.IsTrue(endsWithDelimiter, $"Chunk {i} does not end with a delimiter: '{result[i][^10..]}'");
        }
    }

    [TestMethod]
    public void ChunkText_SplitsAtChinesePunctuation()
    {
        var text = string.Join("", Enumerable.Repeat("这是一句话。", 100));
        var result = TtsService.ChunkText(text);

        Assert.IsTrue(result.Count > 1);
        foreach (var chunk in result.SkipLast(1))
        {
            Assert.IsTrue(chunk.EndsWith('。'), $"Chunk should end with '。': '{chunk[^5..]}'");
        }
    }

    [TestMethod]
    public void ChunkText_SplitsAtNewline()
    {
        var text = string.Join("\n", Enumerable.Repeat("Line of text here.", 30));
        var result = TtsService.ChunkText(text);

        Assert.IsTrue(result.Count > 1);
    }

    [TestMethod]
    public void ChunkText_NoDelimiter_FallbackSplit()
    {
        var text = new string('A', 500);
        var result = TtsService.ChunkText(text, 100);

        Assert.IsTrue(result.Count > 1);
        var recombined = string.Join("", result);
        Assert.AreEqual(text, recombined);
    }

    [TestMethod]
    public void ChunkText_NoChunkExceedsMax()
    {
        var text = string.Join(". ", Enumerable.Repeat("This is a sentence", 50)) + ".";
        const int max = 200;
        var result = TtsService.ChunkText(text, max);

        foreach (var chunk in result)
        {
            Assert.IsTrue(chunk.Length <= max,
                $"Chunk length {chunk.Length} exceeds max {max}: '{chunk[..Math.Min(50, chunk.Length)]}...'");
        }
    }

    [TestMethod]
    public void ChunkText_PreservesContent()
    {
        var sentences = new[] {
            "第一句话。",
            "第二句话！",
            "第三句话？",
            "Fourth sentence.",
            "Fifth sentence!"
        };
        var text = string.Join("", sentences);
        var result = TtsService.ChunkText(text);

        Assert.IsTrue(result.Count > 0);
        var recombined = string.Join("", result);
        Assert.AreEqual(text, recombined);
    }

    [TestMethod]
    public async Task TtsController_Voices_OmitsInternalFileMetadata()
    {
        var jsonResponse = "[{\"name\":\"broadcasting\",\"filename\":\"/internal/voices/secret-model.onnx\",\"size_kb\":4567.8}]";
        using var fakeResponse = new HttpResponseMessage(HttpStatusCode.OK);
        fakeResponse.Content = new StringContent(jsonResponse, Encoding.UTF8, "application/json");
        using var httpClient = new HttpClient(new FakeHttpMessageHandler(fakeResponse));
        var settings = Options.Create(new TtsSettings { BaseUrl = "http://tts.local", ApiToken = "token" });
        var service = new TtsService(new FakeHttpClientFactory(httpClient), settings, NullLogger<TtsService>.Instance);
        using var controller = new TtsController(service, settings, NullLogger<TtsController>.Instance);

        var actionResult = await controller.Voices();
        var contentResult = actionResult as ContentResult;
        Assert.IsNotNull(contentResult);
        var body = contentResult.Content ?? string.Empty;
        Assert.Contains("broadcasting", body);
        Assert.DoesNotContain("secret-model.onnx", body);
        Assert.DoesNotContain("filename", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sizeKb", body, StringComparison.OrdinalIgnoreCase);
    }

    [TestMethod]
    public async Task TtsController_UpstreamError_DoesNotLeakUpstreamBodyOrException()
    {
        const string internalSecret = "INTERNAL_UPSTREAM_STACKTRACE_AND_KEY_999";
        using var voicesFailure = new HttpResponseMessage(HttpStatusCode.InternalServerError);
        voicesFailure.Content = new StringContent(internalSecret, Encoding.UTF8, "text/plain");
        using var voicesClient = new HttpClient(new FakeHttpMessageHandler(voicesFailure));
        var settings = Options.Create(new TtsSettings { BaseUrl = "http://tts.local", ApiToken = "token" });
        var voicesService = new TtsService(new FakeHttpClientFactory(voicesClient), settings, NullLogger<TtsService>.Instance);
        using var voicesController = new TtsController(voicesService, settings, NullLogger<TtsController>.Instance);

        var voicesResult = await voicesController.Voices() as ObjectResult;
        Assert.IsNotNull(voicesResult);
        Assert.AreEqual(502, voicesResult.StatusCode);
        var voicesPayload = JsonSerializer.Serialize(voicesResult.Value);
        Assert.DoesNotContain(internalSecret, voicesPayload);

        using var speechFailure = new HttpResponseMessage(HttpStatusCode.InternalServerError);
        speechFailure.Content = new StringContent(internalSecret, Encoding.UTF8, "text/plain");
        using var speechClient = new HttpClient(new FakeHttpMessageHandler(speechFailure));
        var speechService = new TtsService(new FakeHttpClientFactory(speechClient), settings, NullLogger<TtsService>.Instance);
        using var speechController = new TtsController(speechService, settings, NullLogger<TtsController>.Instance);

        var speechResult = await speechController.Speech("Hello world", "broadcasting", "mp3", 1.0f) as ObjectResult;
        Assert.IsNotNull(speechResult);
        Assert.AreEqual(502, speechResult.StatusCode);
        var speechPayload = JsonSerializer.Serialize(speechResult.Value);
        Assert.DoesNotContain(internalSecret, speechPayload);
    }
}
