using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace Malx_AI
{
    /// <summary>
    /// How an OpenRouter model is doing right now, read from its public endpoint list
    /// (/api/v1/models/{id}/endpoints: uptime over the last 5 and 30 minutes and the last day, per
    /// provider). Free models go down often (2026-12-20: Nemotron 3 Ultra at 0% for a day; every
    /// Nvidia free model refusing images), and a run that only finds out mid-way loses the user's
    /// time. Dependency-free so tests can read real responses.
    /// </summary>
    public sealed record OpenRouterModelHealth(
        bool Known,
        double? Uptime5Minutes,
        double? Uptime30Minutes,
        double? UptimeDay,
        bool TakesImages,
        string Providers)
    {
        public static OpenRouterModelHealth Unknown { get; } = new(false, null, null, null, false, string.Empty);

        /// <summary>Practically nothing answered in the last few minutes and little in the last half hour.</summary>
        public bool IsDown => Known
            && (Uptime5Minutes ?? Uptime30Minutes ?? 100) < 10
            && (Uptime30Minutes ?? 0) < 50;

        /// <summary>Up, but a noticeable share of requests failed in the last half hour.</summary>
        public bool IsDegraded => Known && !IsDown && (Uptime30Minutes ?? 100) < 80;

        /// <summary>"Nvidia answered 20% of requests in the last 30 minutes (0% in the last 5)".</summary>
        public string Describe()
        {
            if (!Known)
                return string.Empty;
            string who = string.IsNullOrWhiteSpace(Providers) ? "Its provider" : Providers;
            string text = $"{who} answered {Percent(Uptime30Minutes)} of requests in the last 30 minutes";
            if (Uptime5Minutes != null)
                text += $" ({Percent(Uptime5Minutes)} in the last 5)";
            return text;
        }

        private static string Percent(double? value)
            => value == null ? "an unknown share" : Math.Round(value.Value).ToString(CultureInfo.InvariantCulture) + "%";

        /// <summary>Reads OpenRouter's endpoint list; the best provider stands for the model.</summary>
        public static OpenRouterModelHealth Parse(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return Unknown;
            try
            {
                using JsonDocument document = JsonDocument.Parse(json);
                if (!document.RootElement.TryGetProperty("data", out JsonElement data) || data.ValueKind != JsonValueKind.Object)
                    return Unknown;

                bool images = data.TryGetProperty("architecture", out JsonElement architecture)
                    && architecture.ValueKind == JsonValueKind.Object
                    && architecture.TryGetProperty("input_modalities", out JsonElement modalities)
                    && modalities.ValueKind == JsonValueKind.Array
                    && modalities.EnumerateArray().Any(m => m.ValueKind == JsonValueKind.String
                        && string.Equals(m.GetString(), "image", StringComparison.OrdinalIgnoreCase));

                if (!data.TryGetProperty("endpoints", out JsonElement endpoints) || endpoints.ValueKind != JsonValueKind.Array)
                    return Unknown with { TakesImages = images };

                var rows = new List<(double? Five, double? Thirty, double? Day, string Provider)>();
                foreach (JsonElement endpoint in endpoints.EnumerateArray())
                {
                    if (endpoint.ValueKind != JsonValueKind.Object)
                        continue;
                    rows.Add((Number(endpoint, "uptime_last_5m"), Number(endpoint, "uptime_last_30m"),
                        Number(endpoint, "uptime_last_1d"),
                        endpoint.TryGetProperty("provider_name", out JsonElement name) && name.ValueKind == JsonValueKind.String
                            ? name.GetString() ?? string.Empty
                            : string.Empty));
                }

                // No endpoints at all: nothing serves this model.
                if (rows.Count == 0)
                    return new OpenRouterModelHealth(true, 0, 0, 0, images, string.Empty);

                var best = rows.OrderByDescending(r => r.Thirty ?? r.Five ?? r.Day ?? -1).First();
                string providers = string.Join(", ", rows.Select(r => r.Provider).Where(p => p.Length > 0).Distinct());
                return new OpenRouterModelHealth(true,
                    rows.Max(r => r.Five),
                    best.Thirty,
                    rows.Max(r => r.Day),
                    images,
                    providers);
            }
            catch (JsonException)
            {
                return Unknown;
            }
        }

        private static double? Number(JsonElement element, string name)
            => element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number
                ? value.GetDouble()
                : null;
    }

    /// <summary>
    /// Remembers, for a few minutes, that a model's provider refused requests carrying images.
    /// Uptime figures can't show it: on 2026-12-20 Nvidia's free endpoints answered text at 97%
    /// uptime while every image request got 503 "content safety screening is temporarily
    /// unavailable", so Computer Use on Hepha sent the user's screen and failed each time.
    /// A later image request that works clears it.
    /// </summary>
    public sealed class ImageInputFailureMemory
    {
        public static readonly TimeSpan HoldFor = TimeSpan.FromMinutes(10);

        private readonly Dictionary<string, (DateTime Utc, string Reason)> _failures = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _gate = new();

        public void RecordFailure(string modelId, string reason, DateTime nowUtc)
        {
            if (string.IsNullOrWhiteSpace(modelId))
                return;
            lock (_gate)
                _failures[modelId.Trim()] = (nowUtc, (reason ?? string.Empty).Trim());
        }

        public void RecordSuccess(string modelId)
        {
            if (string.IsNullOrWhiteSpace(modelId))
                return;
            lock (_gate)
                _failures.Remove(modelId.Trim());
        }

        public bool TryGetRecentFailure(string modelId, DateTime nowUtc, out string reason)
        {
            reason = string.Empty;
            if (string.IsNullOrWhiteSpace(modelId))
                return false;
            lock (_gate)
            {
                if (!_failures.TryGetValue(modelId.Trim(), out var failure))
                    return false;
                if (nowUtc - failure.Utc > HoldFor)
                {
                    _failures.Remove(modelId.Trim());
                    return false;
                }
                reason = failure.Reason;
                return true;
            }
        }
    }
}
