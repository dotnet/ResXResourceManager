namespace ResXManager.Translators;

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using ResXManager.Infrastructure;

using TomsToolbox.Essentials;

[DataContract]
public abstract partial class TranslatorBase(string id, string displayName, Uri? uri, IList<ICredentialItem>? credentials)
    : ITranslator, INotifyPropertyChanged
{
    private static readonly Regex _removeKeyboardShortcutIndicatorsRegex = new(@"[&_](?=[\w\d])", RegexOptions.Compiled);

    // Quotas are per minute, so the retries have to span more than that.
    private static readonly int[] _rateLimitRetrySeconds = [15, 30, 60, 60, 60];
    private static readonly TimeSpan _maxRetryAfter = TimeSpan.FromMinutes(5);

    private CharacterThrottle? _throttle;

    protected static readonly IWebProxy WebProxy = TryGetDefaultProxy();

    public string Id { get; } = id;

    public string DisplayName { get; } = displayName;

    public Uri? Uri { get; } = uri;

    [DataMember]
    public bool IsEnabled { get; set; } = true;

    public bool IsActive { get; protected set; }

    [DataMember]
    public bool SaveCredentials { get; set; }

    [DataMember]
    public double Ranking { get; set; } = 1.0;

    public IList<ICredentialItem> Credentials { get; } = credentials ?? Array.Empty<ICredentialItem>();

    async Task ITranslator.Translate(ITranslationSession translationSession)
    {
        try
        {
            IsActive = true;

            await Translate(translationSession).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!translationSession.IsCanceled)
            {
                LogFailure(ex);
            }

            translationSession.AddMessage(RemoveSecrets(DisplayName + ": " + string.Join(" => ", ex.ExceptionChain().Select(item => item.Message))));
        }
        finally
        {
            IsActive = false;
        }
    }

    protected abstract Task Translate(ITranslationSession translationSession);

    /// <summary>Splits the items into chunks that respect both limits; an item that exceeds the character limit gets its own chunk.</summary>
    public static IEnumerable<IReadOnlyList<ITranslationItem>> SplitIntoChunks(IEnumerable<ITranslationItem> items, int maxItems, int maxCharacters)
    {
        var chunk = new List<ITranslationItem>();
        var characters = 0;

        foreach (var item in items)
        {
            var length = item.Source.Length;

            if (chunk.Count > 0 && (chunk.Count >= maxItems || characters + length > maxCharacters))
            {
                yield return chunk;
                chunk = [];
                characters = 0;
            }

            chunk.Add(item);
            characters += length;
        }

        if (chunk.Count > 0)
            yield return chunk;
    }

    protected static int GetMaxCharactersPerRequest(int serviceLimit, int maxCharactersPerMinute)
    {
        return maxCharactersPerMinute > 0 ? Math.Min(serviceLimit, maxCharactersPerMinute) : serviceLimit;
    }

    /// <summary>Sends a request within the character limit, and repeats it when the service reports a rate limit.</summary>
    /// <param name="send">Creates and sends the request; must create a new request each time.</param>
    protected async Task<HttpResponseMessage> SendAsync(ITranslationSession translationSession, int characters, int maxCharactersPerMinute, string context, Func<Task<HttpResponseMessage>> send)
    {
        var cancellationToken = translationSession.CancellationToken;
        var throttle = _throttle ??= new CharacterThrottle(Delay);

        for (var attempt = 0; ; attempt++)
        {
            await throttle.WaitAsync(characters, maxCharactersPerMinute, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            var response = await send().ConfigureAwait(false);

            try
            {
                await response.EnsureSuccessAsync(context).ConfigureAwait(false);
                return response;
            }
            catch (TranslatorHttpException ex) when (ex.IsRateLimit && attempt < _rateLimitRetrySeconds.Length)
            {
                response.Dispose();
                LogFailure(ex);

                var delay = TimeSpan.FromSeconds(_rateLimitRetrySeconds[attempt]);
                if (ex.RetryAfter is { } retryAfter && retryAfter > delay)
                    delay = retryAfter < _maxRetryAfter ? retryAfter : _maxRetryAfter;

                translationSession.AddMessage($"{DisplayName}: Rate limit reached, retry {attempt + 1} of {_rateLimitRetrySeconds.Length} in {delay.TotalSeconds:0} seconds.");
                await Delay(delay, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }
    }

    protected virtual Task Delay(TimeSpan delay, CancellationToken cancellationToken) => Task.Delay(delay, cancellationToken);

    protected virtual string LogFilePath => TranslatorLog.DefaultFilePath;

    protected void LogFailure(Exception exception)
    {
        var text = DisplayName + ": " + string.Join(" => ", exception.ExceptionChain().Select(item => $"{item.GetType().Name}: {item.Message}"));

        if (exception is TranslatorHttpException httpException)
        {
            text += " " + httpException.Details;
        }

        TranslatorLog.Write(LogFilePath, RemoveSecrets(text));
    }

    private string RemoveSecrets(string text)
    {
        foreach (var credential in Credentials)
        {
            if (!credential.IsPassword || credential.Value is not { Length: > 0 } secret)
                continue;

            text = text.Replace(secret, "***").Replace(WebUtility.UrlEncode(secret), "***");
        }

        return text;
    }

    protected static string RemoveKeyboardShortcutIndicators(string value)
    {
        return _removeKeyboardShortcutIndicatorsRegex.Replace(value, string.Empty);
    }

    private static IWebProxy TryGetDefaultProxy()
    {
        try
        {
            var webProxy = WebRequest.DefaultWebProxy ?? new WebProxy();
            webProxy.Credentials = CredentialCache.DefaultNetworkCredentials;
            return webProxy;
        }
        catch
        {
            return new WebProxy();
        }
    }
}
