namespace ResXManager.Translators;

using System;
using System.Collections.Generic;
using System.Composition;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.Serialization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using ResXManager.Infrastructure;

using TomsToolbox.Essentials;

[Export(typeof(ITranslator)), Shared]
public class GoogleTranslator() : TranslatorBase("Google", "Google", _uri, _credentialItems)
{
    private static readonly Uri _uri = new("https://developers.google.com/translate/");
    private static readonly IList<ICredentialItem> _credentialItems = [new CredentialItem("APIKey", "API Key")];

    private const int MaxItemsPerRequest = 10;
    private const int MaxCharactersPerRequest = 5000;

    [DataMember]
    public int MaxCharactersPerMinute { get; set; } = 33300;

    [DataMember(Name = "ApiKey")]
    public string? SerializedApiKey
    {
        get => SaveCredentials ? Credentials[0].Value : null;
        set => Credentials[0].Value = value;
    }

    private string? ApiKey => Credentials[0].Value;

    protected override async Task Translate(ITranslationSession translationSession)
    {
        if (ApiKey.IsNullOrEmpty())
        {
            translationSession.AddMessage("Google Translator requires API Key.");
            return;
        }

        foreach (var languageGroup in translationSession.Items.GroupBy(item => item.TargetCulture))
        {
            if (translationSession.IsCanceled)
                break;

            var targetCulture = languageGroup.Key.Culture ?? translationSession.NeutralResourcesLanguage;

            using var httpClient = new HttpClient();

            foreach (var sourceItems in SplitIntoChunks(languageGroup, MaxItemsPerRequest, GetMaxCharactersPerRequest(MaxCharactersPerRequest, MaxCharactersPerMinute)))
            {
                if (translationSession.IsCanceled)
                    break;

                // Build out list of parameters
                var parameters = new List<string?>(30);
                foreach (var item in sourceItems)
                {
                    parameters.AddRange(["q", RemoveKeyboardShortcutIndicators(item.Source)]);
                }

                parameters.AddRange([
                    "target", GoogleLangCode(targetCulture),
                    "format", "html",
                    "source", GoogleLangCode(translationSession.SourceLanguage),
                    "model", "nmt",
                    "key", ApiKey
                ]);

                // Call the Google API
                // ReSharper disable once AssignNullToNotNullAttribute
                var uri = new Uri(BuildUrl("https://translation.googleapis.com/language/translate/v2", parameters));
                var characters = sourceItems.Sum(item => item.Source.Length);
                var context = $"{translationSession.SourceLanguage.Name} -> {targetCulture.Name}, {sourceItems.Count} items, {characters} characters";

                using var httpResponse = await SendAsync(translationSession, characters, MaxCharactersPerMinute, context,
                    () => httpClient.GetAsync(uri, translationSession.CancellationToken)).ConfigureAwait(false);

                var response = await ReadResponse<TranslationRootObject>(httpResponse).ConfigureAwait(false);

                await translationSession.MainThread.StartNew(() =>
                {
                    foreach (var tuple in sourceItems.Zip(response.Data?.Translations ?? [], (a, b) => new Tuple<ITranslationItem, Translation>(a, b)))
                    {
                        tuple.Item1.Results.Add(new TranslationMatch(this, tuple.Item2.TranslatedText, Ranking));
                    }
                }).ConfigureAwait(false);

            }
        }
    }

    private static string GoogleLangCode(CultureInfo cultureInfo)
    {
        var iso1 = cultureInfo.TwoLetterISOLanguageName;
        var name = cultureInfo.Name;

        if (string.Equals(iso1, "zh", StringComparison.OrdinalIgnoreCase))
            return new[] { "zh-hant", "zh-cht", "zh-hk", "zh-mo", "zh-tw" }.Contains(name, StringComparer.OrdinalIgnoreCase) ? "zh-TW" : "zh-CN";

        if (string.Equals(name, "haw-us", StringComparison.OrdinalIgnoreCase))
            return "haw";

        return iso1;
    }

    private static async Task<T> ReadResponse<T>(HttpResponseMessage response)
        where T : class
    {
#pragma warning disable CA2016 // Forward the 'CancellationToken' parameter to methods => not available in NetFramework
        using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        return JsonConverter<T>(stream) ?? throw new InvalidOperationException("Empty response.");
    }

    private static T? JsonConverter<T>(Stream stream)
        where T : class
    {
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return JsonConvert.DeserializeObject<T>(reader.ReadToEnd());
    }

    [DataContract]
    private sealed class Translation
    {
        [DataMember(Name = "translatedText")]
        public string? TranslatedText { get; set; }
    }

    [DataContract]
    private sealed class Data
    {
        [DataMember(Name = "translations")]
        public Translation[]? Translations { get; set; }
    }

    [DataContract]
    private sealed class TranslationRootObject
    {
        [DataMember(Name = "data")]
        public Data? Data { get; set; }
    }

    /// <summary>Builds the URL from a base, method name, and name/value paired parameters. All parameters are encoded.</summary>
    /// <param name="url">The base URL.</param>
    /// <param name="pairs">The name/value paired parameters.</param>
    /// <returns>Resulting URL.</returns>
    /// <exception cref="ArgumentException">There must be an even number of strings supplied for parameters.</exception>
    private static string BuildUrl(string url, ICollection<string?> pairs)
    {
        if (pairs.Count % 2 != 0)
            throw new ArgumentException("There must be an even number of strings supplied for parameters.");

        var sb = new StringBuilder(url);
        if (pairs.Count > 0)
        {
            sb.Append('?');
            sb.Append(string.Join("&", pairs.Where((_, i) => i % 2 == 0).Zip(pairs.Where((_, i) => i % 2 == 1), Format)));
        }
        return sb.ToString();

        static string Format(string? a, string? b)
        {
            return string.Concat(WebUtility.UrlEncode(a), "=", WebUtility.UrlEncode(b));
        }
    }
}
