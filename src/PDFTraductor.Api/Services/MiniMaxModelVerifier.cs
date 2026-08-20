using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Options;
using PDFTraductor.Api.Configuration;
using PDFTraductor.Api.Logging;
using PDFTraductor.Api.Models;

namespace PDFTraductor.Api.Services;

public sealed class MiniMaxModelVerifier : IMiniMaxModelVerifier
{
    private readonly HttpClient _http;
    private readonly MiniMaxOptions _options;
    private readonly ISensitiveValueProvider _secrets;
    private readonly ILogger<MiniMaxModelVerifier> _logger;
    private readonly TimeProvider _time;
    private readonly object _gate = new();
    private MiniMaxVerification? _cached;
    private DateTime _lastVerificationUtc = DateTime.MinValue;

    public MiniMaxModelVerifier(
        HttpClient http,
        IOptions<MiniMaxOptions> options,
        ISensitiveValueProvider secrets,
        ILogger<MiniMaxModelVerifier> logger,
        TimeProvider? time = null)
    {
        _http = http;
        _options = options.Value;
        _secrets = secrets;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        _http.BaseAddress = EnsureTrailingSlash(_options.BaseUrl);
        _http.Timeout = TimeSpan.FromSeconds(_options.VerificationTimeoutSeconds);
    }

    public Task<MiniMaxVerification> VerifyAsync(CancellationToken cancellationToken)
    {
        var key = _secrets.GetMiniMaxApiKey();
        var model = _secrets.GetMiniMaxModel();

        if (string.IsNullOrWhiteSpace(key))
        {
            lock (_gate)
            {
                _cached = new MiniMaxVerification
                {
                    KeyPresent = false,
                    NetworkAttempted = false,
                    NetworkReachable = false,
                    KeyValid = false,
                    ModelAvailable = false,
                    ModelName = model,
                    Message = $"No API key set in environment variable {_options.EnvironmentVariableForKey}.",
                    VerifiedAtUtc = _time.GetUtcNow().UtcDateTime
                };
                _lastVerificationUtc = _cached.VerifiedAtUtc;
            }

            return Task.FromResult(_cached!);
        }

        return ProbeAsync(key, model, cancellationToken);
    }

    public MiniMaxVerification GetCachedIfFresh()
    {
        lock (_gate)
        {
            if (_cached is null)
            {
                return new MiniMaxVerification
                {
                    NetworkAttempted = false,
                    NetworkReachable = false,
                    KeyValid = false,
                    ModelAvailable = false,
                    Message = "Verification not yet run."
                };
            }

            var age = _time.GetUtcNow().UtcDateTime - _lastVerificationUtc;
            if (age.TotalSeconds > _options.VerificationCacheSeconds)
            {
                return new MiniMaxVerification
                {
                    NetworkAttempted = false,
                    NetworkReachable = false,
                    KeyValid = false,
                    ModelAvailable = false,
                    Message = "Verification cache expired."
                };
            }

            return _cached;
        }
    }

    private async Task<MiniMaxVerification> ProbeAsync(string apiKey, string model, CancellationToken cancellationToken)
    {
        var verification = new MiniMaxVerification
        {
            KeyPresent = true,
            ModelName = model,
            NetworkAttempted = true
        };

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "models");
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);

            using var response = await _http.SendAsync(request, cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden)
            {
                verification.NetworkReachable = true;
                verification.KeyValid = false;
                verification.ModelAvailable = false;
                verification.Message = $"MiniMax rejected the API key (HTTP {(int)response.StatusCode}).";
            }
            else if (!response.IsSuccessStatusCode)
            {
                verification.NetworkReachable = true;
                verification.KeyValid = false;
                verification.ModelAvailable = false;
                verification.Message = $"MiniMax /models returned HTTP {(int)response.StatusCode}.";
            }
            else
            {
                verification.NetworkReachable = true;
                verification.KeyValid = true;

                var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                var found = await TryFindModelAsync(stream, model, cancellationToken);

                if (found)
                {
                    verification.ModelAvailable = true;
                    verification.Message = $"Model '{model}' is accessible.";
                }
                else
                {
                    verification.ModelAvailable = false;
                    verification.Message = $"API key is valid but the subscription does not include model '{model}'.";
                }
            }
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            verification.NetworkReachable = false;
            verification.Message = $"Timeout contacting MiniMax at {_http.BaseAddress}.";
        }
        catch (HttpRequestException ex)
        {
            verification.NetworkReachable = false;
            verification.Message = $"Network error contacting MiniMax: {ex.Message}";
        }
        catch (Exception ex)
        {
            verification.NetworkReachable = false;
            verification.Message = $"Unexpected error verifying MiniMax: {ex.Message}";
        }

        lock (_gate)
        {
            verification.VerifiedAtUtc = _time.GetUtcNow().UtcDateTime;
            _cached = verification;
            _lastVerificationUtc = verification.VerifiedAtUtc;
        }

        _logger.LogInformation("MiniMaxVerification keyPresent={KeyPresent} keyValid={KeyValid} modelAvailable={Available} message={Message}",
            verification.KeyPresent, verification.KeyValid, verification.ModelAvailable, verification.Message);

        return verification;
    }

    private static async Task<bool> TryFindModelAsync(Stream stream, string model, CancellationToken cancellationToken)
    {
        try
        {
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            foreach (var item in data.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                if (item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                {
                    if (string.Equals(id.GetString(), model, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
        }
        catch (JsonException)
        {
            return false;
        }

        return false;
    }

    private static Uri EnsureTrailingSlash(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return new Uri("https://api.minimax.io/v1/");
        }

        return url.EndsWith('/') ? new Uri(url) : new Uri(url + "/");
    }
}
