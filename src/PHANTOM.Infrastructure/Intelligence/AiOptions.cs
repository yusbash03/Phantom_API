namespace PHANTOM.Infrastructure.Intelligence;

public sealed class AiOptions
{
    public const string SectionName = "Ai";
    public const string GeminiProvider = "Gemini";

    /// <summary>Replays a recorded Gemini response; Development and Testing environments only (design §12).</summary>
    public const string RecordedFixtureProvider = "RecordedFixture";

    public string Provider { get; set; } = GeminiProvider;

    /// <summary>Secret. From <c>Ai__ApiKey</c> or user-secrets, never from source.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Model names change over time (design R9), so this is configuration.</summary>
    public string Model { get; set; } = "gemini-3.8-flash";

    public Uri BaseUrl { get; set; } = new("https://generativelanguage.googleapis.com/v1beta/");

    /// <summary>
    /// Comma-separated models tried in order when <see cref="Model"/> is overloaded (429/5xx after retries), unknown
    /// (404) or does not answer in time. On 2026-11-30 gemini-3.8-flash hung for 90 s and returned 503 "high demand"
    /// while 3.6 and 3.5 answered. Empty disables fallback. The analysis records the model that actually answered.
    /// </summary>
    public string FallbackModels { get; set; } = "gemini-3.6-flash,gemini-3.5-flash";

    /// <summary>Upper bound for one analysis or one transcription across all models and retries.</summary>
    public int TotalTimeoutSeconds { get; set; } = 120;

    /// <summary>
    /// Per attempt. Observed gemini-3.8-flash latency on 2026-11-20 was 13-30+ s for one report, so 30 s (design §5)
    /// was too tight; 40 s leaves headroom while handing a hung model over to a fallback sooner than 60 s did.
    /// </summary>
    public int TimeoutSeconds { get; set; } = 40;
    public int MaxRetries { get; set; } = 2;
    public double Temperature { get; set; } = 0.2;
    public int MaxOutputTokens { get; set; } = 8192;

    /// <summary>Lets tests and tooling run the API without the background worker.</summary>
    public bool WorkerEnabled { get; set; } = true;

    /// <summary>Requirement 6.11: transcribe voice recordings via Gemini audio input. Needs the Gemini provider and key.</summary>
    public bool TranscriptionEnabled { get; set; } = true;

    public int PollIntervalSeconds { get; set; } = 10;
    public int StuckAfterMinutes { get; set; } = 5;

    public bool HasApiKey => !string.IsNullOrWhiteSpace(ApiKey);

    /// <summary>The primary model, then each distinct fallback.</summary>
    public IReadOnlyList<string> ModelChain() =>
        new[] { Model.Trim() }
            .Concat((FallbackModels ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
}
