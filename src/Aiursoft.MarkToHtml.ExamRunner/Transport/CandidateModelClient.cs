using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Aiursoft.MarkToHtml.ExamRunner.Configuration;
using Aiursoft.MarkToHtml.Services.Agent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aiursoft.MarkToHtml.ExamRunner.Transport;

public sealed class CandidateModelClient : ClaudeClient, IDisposable
{
    private readonly Uri _endpoint;
    private readonly string _model;
    private readonly CandidateAuthentication _authentication;
    private readonly string? _credential;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsClient;
    private readonly double? _temperature;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true
    };

    public CandidateModelClient(
        string endpoint,
        string model,
        CandidateAuthentication authentication,
        string? credential,
        HttpClient? httpClient = null,
        double? temperature = null)
        : base(EmptyScopeFactory.Instance, NullLogger<ClaudeClient>.Instance)
    {
        _endpoint = new Uri(endpoint, UriKind.Absolute);
        _model = model;
        _authentication = authentication;
        ValidateAuthentication(authentication, credential);
        _credential = credential;
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        _ownsClient = httpClient == null;
        _temperature = temperature;
    }

    public override async Task<ClaudeResponse> SendAsync(
        string systemPrompt,
        List<ClaudeMessage> messages,
        List<ClaudeTool>? tools,
        CancellationToken ct = default,
        int maxTokens = 4096)
    {
        var body = JsonSerializer.Serialize(new ClaudeRequest
        {
            Model = _model,
            MaxTokens = maxTokens,
            Temperature = _temperature,
            System = systemPrompt,
            Messages = messages,
            Tools = tools,
            Stream = false
        }, JsonOptions);

        using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint);
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        ApplyAuthentication(request);

        using var response = await _httpClient.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException(
                $"Candidate model endpoint returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).");
        }

        var responseBody = await response.Content.ReadAsStringAsync(ct);
        try
        {
            return JsonSerializer.Deserialize<ClaudeResponse>(responseBody, JsonOptions) ??
                   throw new InvalidOperationException(
                       "Candidate model endpoint returned an empty Messages response.");
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException(
                "Candidate model endpoint returned an invalid Messages response.",
                exception);
        }
    }

    private static void ValidateAuthentication(
        CandidateAuthentication authentication,
        string? credential)
    {
        ArgumentNullException.ThrowIfNull(authentication);
        if (authentication.Mode is not ("none" or "apiKey" or "bearer"))
        {
            throw new ArgumentException("Unknown candidate authentication mode.", nameof(authentication));
        }
        if (authentication.Mode == "none" && credential != null)
        {
            throw new ArgumentException(
                "Authentication credential is not allowed in none mode.",
                nameof(credential));
        }
        if (authentication.Mode != "none" && string.IsNullOrWhiteSpace(credential))
        {
            throw new ArgumentException(
                "Authentication credential is required for the configured mode.",
                nameof(credential));
        }
    }

    private void ApplyAuthentication(HttpRequestMessage request)
    {
        if (_authentication.Mode == "apiKey")
        {
            request.Headers.Add("x-api-key", _credential);
        }
        else if (_authentication.Mode == "bearer")
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _credential);
        }
    }

    public void Dispose()
    {
        if (_ownsClient)
        {
            _httpClient.Dispose();
        }
    }

    private sealed class EmptyScopeFactory : IServiceScopeFactory
    {
        public static readonly EmptyScopeFactory Instance = new();
        public IServiceScope CreateScope() => throw new NotSupportedException("CandidateModelClient does not read GlobalSettings.");
    }
}
