using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Aiursoft.MarkToHtml.Configuration;
using Aiursoft.MarkToHtml.Services;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace Aiursoft.MarkToHtml.Controllers;

/// <summary>
/// TTS (Text-to-Speech) controller that proxies authenticated requests to the configured TTS API.
/// </summary>
[Authorize]
[LimitPerMin(60)]
[Route("tts")]
public partial class TtsController(TtsService ttsService, IOptions<TtsSettings> options, ILogger<TtsController> logger) : Controller
{
    public const int MaxInputLength = 2000;
    public const float MinSpeed = 0.25f;
    public const float MaxSpeed = 4.0f;

    private static readonly HashSet<string> AllowedFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        "mp3", "opus", "aac", "flac", "wav", "pcm"
    };

    [GeneratedRegex("^[A-Za-z0-9._-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidVoiceRegex();

    private readonly TtsSettings _settings = options.Value;

    /// <summary>
    /// JSON serializer options for camelCase output to the frontend.
    /// (Uses System.Text.Json instead of the globally-configured Newtonsoft.Json
    /// with DefaultContractResolver, which would emit PascalCase property names.)
    /// </summary>
    private static readonly JsonSerializerOptions CamelCaseJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// Get the list of available voices from the TTS API.
    /// </summary>
    [HttpGet("voices")]
    public async Task<IActionResult> Voices()
    {
        if (string.IsNullOrWhiteSpace(_settings.ApiToken))
        {
            logger.LogWarning("TTS ApiToken is not configured — returning empty voice list");
            return Content("[]", "application/json", System.Text.Encoding.UTF8);
        }

        try
        {
            var voices = await ttsService.GetVoicesAsync();
            logger.LogInformation("Returning {Count} voices to client", voices.Count);

            var result = voices.Select(v => new { v.Name });
            var json = JsonSerializer.Serialize(result, CamelCaseJsonOptions);
            return Content(json, "application/json", System.Text.Encoding.UTF8);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to fetch voices from TTS API");
            return StatusCode(StatusCodes.Status502BadGateway, new { error = "Failed to fetch voices from TTS service." });
        }
    }

    /// <summary>
    /// Generate speech audio from text. Accepts form-encoded parameters.
    /// </summary>
    [HttpPost("speech")]
    [LimitPerMin]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Speech([FromForm] string input, [FromForm] string? voice, [FromForm] string? response_format, [FromForm] float? speed)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return BadRequest(new { error = "The 'input' field is required." });
        }

        if (input.Length > MaxInputLength)
        {
            return BadRequest(new { error = $"The 'input' field must not exceed {MaxInputLength} characters." });
        }

        string? normalizedVoice = null;
        if (!string.IsNullOrWhiteSpace(voice))
        {
            normalizedVoice = voice.Trim();
            if (!ValidVoiceRegex().IsMatch(normalizedVoice))
            {
                return BadRequest(new { error = "The 'voice' parameter contains invalid characters." });
            }
        }

        string? normalizedFormat = null;
        if (!string.IsNullOrWhiteSpace(response_format))
        {
            normalizedFormat = response_format.Trim().ToLowerInvariant();
            if (!AllowedFormats.Contains(normalizedFormat))
            {
                return BadRequest(new { error = "Unsupported 'response_format'. Allowed values: mp3, opus, aac, flac, wav, pcm." });
            }
        }

        if (speed.HasValue && (float.IsNaN(speed.Value) || float.IsInfinity(speed.Value) || speed.Value < MinSpeed || speed.Value > MaxSpeed))
        {
            return BadRequest(new { error = $"The 'speed' parameter must be between {MinSpeed} and {MaxSpeed}." });
        }

        if (string.IsNullOrWhiteSpace(_settings.ApiToken))
        {
            logger.LogWarning("TTS ApiToken is not configured — speech request rejected");
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "TTS service is not configured." });
        }

        try
        {
            var (stream, contentType) = await ttsService.GenerateSpeechAsync(input, normalizedVoice, normalizedFormat, speed);
            return File(stream, contentType);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to generate TTS speech");
            return StatusCode(StatusCodes.Status502BadGateway, new { error = "Failed to generate speech from TTS service." });
        }
    }
}
