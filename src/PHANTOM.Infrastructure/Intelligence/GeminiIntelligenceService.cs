using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PHANTOM.Application.Intelligence;
using PHANTOM.Domain.Incidents;

namespace PHANTOM.Infrastructure.Intelligence;

/// <summary>
/// Gemini <c>generateContent</c> over REST with structured JSON output. Returns the model's JSON text;
/// the application layer parses and validates it. Never logs prompts, responses or error bodies.
/// </summary>
internal sealed class GeminiIntelligenceService(
    HttpClient http,
    IOptions<AiOptions> options,
    TimeProvider time,
    ILogger<GeminiIntelligenceService> logger) : IIncidentIntelligenceService
{
    private static readonly JsonObject Schema = IntelligencePrompt.ResponseSchema();
    private readonly AiOptions _options = options.Value;

    public async Task<IntelligenceOutcome> AnalyzeAsync(IntelligenceRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var body = BuildBody(request);
        var started = time.GetTimestamp();
        var budget = TimeSpan.FromSeconds(_options.TotalTimeoutSeconds);
        var models = _options.ModelChain();
        var tried = new List<string>();
        IntelligenceOutcome? last = null;

        foreach (var model in models)
        {
            if (budget - time.GetElapsedTime(started) <= TimeSpan.Zero)
            {
                break;
            }

            tried.Add(model);
            var (outcome, tryNextModel) = await TryModelAsync(model, body, request, started, budget, cancellationToken);
            if (!tryNextModel)
            {
                return outcome;
            }

            last = outcome;
            logger.LogWarning("Gemini model {Model} unavailable ({FailureCode})", model, outcome.FailureCode);
        }

        // Every model was overloaded, unknown or too slow: report the last failure and which models were tried.
        last ??= Failure(models[0], AnalysisFailureCode.Timeout, "The AI provider did not respond in time.");
        return tried.Count > 1
            ? Failure(last.Model, last.FailureCode!.Value, $"{last.FailureMessage} Models tried: {string.Join(", ", tried)}.")
            : last;
    }

    /// <summary>
    /// One model, with retries for transient errors. <c>tryNextModel</c> is true when another model may succeed:
    /// it timed out, is unknown (404) or stayed overloaded (429/5xx). Other failures would repeat on any model.
    /// </summary>
    private async Task<(IntelligenceOutcome Outcome, bool TryNextModel)> TryModelAsync(
        string model, JsonObject body, IntelligenceRequest request, long started, TimeSpan budget, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            var remaining = budget - time.GetElapsedTime(started);
            var perAttempt = TimeSpan.FromSeconds(_options.TimeoutSeconds);
            var limit = remaining < perAttempt ? remaining : perAttempt;
            if (limit <= TimeSpan.Zero)
            {
                return (Failure(model, AnalysisFailureCode.Timeout, "The AI provider did not respond in time."), true);
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(limit);
            HttpResponseMessage response;
            try
            {
                using var message = new HttpRequestMessage(HttpMethod.Post, $"models/{Uri.EscapeDataString(model)}:generateContent")
                {
                    Content = JsonContent.Create(body),
                };
                message.Headers.Add("x-goog-api-key", _options.ApiKey);
                response = await http.SendAsync(message, timeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                var seconds = (int)Math.Ceiling(limit.TotalSeconds);
                logger.LogWarning("Gemini model {Model} timed out after {TimeoutSeconds}s (attempt {Attempt})", model, seconds, attempt + 1);
                return (Failure(model, AnalysisFailureCode.Timeout, $"The AI provider did not respond within {seconds} seconds."), true);
            }
            catch (HttpRequestException ex)
            {
                if (attempt < _options.MaxRetries)
                {
                    logger.LogWarning("Gemini request failed ({Error}); retrying", ex.HttpRequestError);
                    await DelayAsync(attempt, null, cancellationToken);
                    continue;
                }

                return (Failure(model, AnalysisFailureCode.ProviderError, "The AI provider could not be reached."), false);
            }

            using (response)
            {
                var status = (int)response.StatusCode;
                var transient = response.StatusCode == HttpStatusCode.TooManyRequests || status >= 500;
                if (transient && attempt < _options.MaxRetries)
                {
                    logger.LogWarning("Gemini model {Model} returned {StatusCode}; retrying (attempt {Attempt})", model, status, attempt + 1);
                    await DelayAsync(attempt, response.Headers.RetryAfter?.Delta, cancellationToken);
                    continue;
                }

                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    return (Failure(model, AnalysisFailureCode.RateLimited, "The AI provider's rate limit was reached. Try again later."), true);
                }

                if (!response.IsSuccessStatusCode)
                {
                    logger.LogWarning("Gemini model {Model} returned {StatusCode}", model, status);
                    var failure = Failure(model, AnalysisFailureCode.ProviderError, $"The AI provider returned an error (HTTP {status}).");
                    return (failure, status >= 500 || response.StatusCode == HttpStatusCode.NotFound);
                }

                return (await ReadEnvelopeAsync(response, model, request.Images.Count, !string.IsNullOrWhiteSpace(request.AudioTranscript), cancellationToken), false);
            }
        }
    }

    private JsonObject BuildBody(IntelligenceRequest request) => new()
    {
        ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = IntelligencePrompt.SystemInstruction }) },
        ["contents"] = new JsonArray(new JsonObject
        {
            ["role"] = "user",
            ["parts"] = Parts(request),
        }),
        ["generationConfig"] = new JsonObject
        {
            ["temperature"] = _options.Temperature,
            ["maxOutputTokens"] = _options.MaxOutputTokens,
            ["responseMimeType"] = "application/json",
            ["responseSchema"] = Schema.DeepClone(),
        },
    };

    /// <summary>The report text, then each photo as inline data (Requirement 6.10).</summary>
    private static JsonArray Parts(IntelligenceRequest request)
    {
        var parts = new JsonArray(new JsonObject { ["text"] = IntelligencePrompt.BuildUserContent(request) });
        foreach (var image in request.Images)
        {
            parts.Add(new JsonObject
            {
                ["inlineData"] = new JsonObject { ["mimeType"] = image.ContentType, ["data"] = Convert.ToBase64String(image.Data) },
            });
        }

        return parts;
    }

    private static async Task<IntelligenceOutcome> ReadEnvelopeAsync(HttpResponseMessage response, string model, int imagesSent, bool transcriptSent, CancellationToken cancellationToken)
    {
        JsonNode? envelope;
        try
        {
            envelope = await response.Content.ReadFromJsonAsync<JsonNode>(cancellationToken);
        }
        catch (JsonException)
        {
            return Failure(model, AnalysisFailureCode.ProviderError, "The AI provider returned an unreadable response.");
        }

        var reportedModel = envelope?["modelVersion"]?.GetValue<string>() ?? model;
        if (envelope?["promptFeedback"]?["blockReason"] is JsonNode block)
        {
            return Failure(reportedModel, AnalysisFailureCode.InvalidOutput, $"The AI provider declined the request ({Short(block.ToString())}).");
        }

        var candidate = envelope?["candidates"]?[0];
        var finishReason = candidate?["finishReason"]?.GetValue<string>();
        if (candidate is null)
        {
            return Failure(reportedModel, AnalysisFailureCode.InvalidOutput, "The AI provider returned no answer.");
        }

        if (finishReason is not null and not "STOP")
        {
            return Failure(reportedModel, AnalysisFailureCode.InvalidOutput, $"The AI answer was incomplete (finish reason {Short(finishReason)}).");
        }

        // Thinking models may return "thought" parts; only the answer parts form the JSON.
        var text = new StringBuilder();
        foreach (var part in candidate["content"]?["parts"]?.AsArray() ?? [])
        {
            if (part?["thought"]?.GetValue<bool>() == true)
            {
                continue;
            }

            text.Append(part?["text"]?.GetValue<string>());
        }

        return text.Length == 0
            ? Failure(reportedModel, AnalysisFailureCode.InvalidOutput, "The AI provider returned an empty answer.")
            : IntelligenceOutcome.Success(AiOptions.GeminiProvider, reportedModel, text.ToString(), imagesSent, transcriptSent);
    }

    private Task DelayAsync(int attempt, TimeSpan? retryAfter, CancellationToken cancellationToken)
    {
        var backoff = TimeSpan.FromMilliseconds(500 * Math.Pow(2, attempt) + Random.Shared.Next(0, 250));
        var delay = retryAfter is { } hint && hint > backoff ? hint : backoff;
        return Task.Delay(delay > TimeSpan.FromSeconds(10) ? TimeSpan.FromSeconds(10) : delay, time, cancellationToken);
    }

    private static IntelligenceOutcome Failure(string model, AnalysisFailureCode code, string message) =>
        IntelligenceOutcome.Failure(AiOptions.GeminiProvider, model, code, message);

    private static string Short(string value)
    {
        var safe = new string(value.Where(c => char.IsLetterOrDigit(c) || c is '_' or '-').ToArray());
        return safe.Length <= 40 ? safe : safe[..40];
    }
}
