namespace ResXManager.Translators;

using System;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

/// <summary>
/// A failed call to a translation service, including the explanation returned by the service.
/// </summary>
#pragma warning disable CA1032 // Implement standard exception constructors
public sealed class TranslatorHttpException(string message, string details, bool isRateLimit, TimeSpan? retryAfter) : HttpRequestException(message)
#pragma warning restore CA1032
{
    /// <summary>Gets the request context and the response body, for the log file only.</summary>
    public string Details { get; } = details;

    /// <summary>Gets a value indicating whether the call failed only because of too many requests in a short time.</summary>
    public bool IsRateLimit { get; } = isRateLimit;

    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>
/// Persists translation failures, since the messages shown in the UI are lost when the session ends.
/// </summary>
public static class TranslatorLog
{
    public const int MaxFileSize = 1024 * 1024;

    private const int MaxBodyLength = 2000;

    private static readonly object _lock = new();

    public static string DefaultFilePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "tom-englert.de", "ResXManager", "Translation.log");

    /// <summary>Appends an entry to the log. Never throws on I/O problems, logging must not break the translation.</summary>
    public static void Write(string filePath, string text)
    {
        try
        {
            lock (_lock)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(filePath));

                var file = new FileInfo(filePath);
                if (file.Exists && file.Length > MaxFileSize)
                {
                    var oldFilePath = filePath + ".old";
                    File.Delete(oldFilePath);
                    File.Move(filePath, oldFilePath);
                }

                var timestamp = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);
                File.AppendAllText(filePath, $"{timestamp}\t{text}{Environment.NewLine}", Encoding.UTF8);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Like <see cref="HttpResponseMessage.EnsureSuccessStatusCode"/>, but keeps the explanation sent by the service.</summary>
    public static async Task EnsureSuccessAsync(this HttpResponseMessage response, string context)
    {
        if (response.IsSuccessStatusCode)
            return;

        var body = response.Content is null ? string.Empty : await response.Content.ReadAsStringAsync().ConfigureAwait(false);

        var message = $"Response status code does not indicate success: {(int)response.StatusCode} ({response.ReasonPhrase}).";
        if (GetServiceMessage(body) is { Length: > 0 } serviceMessage)
            message += " " + serviceMessage;

        // Do not add the request URL here, it contains the API key and the source text.
        var details = $"[{context}]";
        if (response.Headers.RetryAfter is { } retryAfter)
            details += $" Retry-After: {retryAfter}";

        var singleLineBody = string.Join(" ", body.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (singleLineBody.Length > MaxBodyLength)
            singleLineBody = singleLineBody.Substring(0, MaxBodyLength) + "...";

        // Google reports rate limits as 403, with the reason "rateLimitExceeded" or "userRateLimitExceeded".
        var isRateLimit = (int)response.StatusCode == 429
            || ((int)response.StatusCode == 403 && body.IndexOf("rateLimitExceeded", StringComparison.OrdinalIgnoreCase) >= 0);

        throw new TranslatorHttpException(message, $"{details} Response: {singleLineBody}", isRateLimit, response.Headers.RetryAfter?.Delta);
    }

    // Google and Azure both respond with { "error": { "message": "..." } }
    private static string? GetServiceMessage(string body)
    {
        try
        {
            return ((JsonNode.Parse(body) as JsonObject)?["error"] as JsonObject)?["message"]?.ToString();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
