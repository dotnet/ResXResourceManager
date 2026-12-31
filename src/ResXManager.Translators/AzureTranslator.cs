using ResXManager.Infrastructure;
using System;
using System.Collections.Generic;
using System.Composition;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.Serialization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TomsToolbox.Essentials;

namespace ResXManager.Translators;

[Export(typeof(ITranslator)), Shared]
public class AzureTranslator() : TranslatorBase("Azure", "Azure", _uri, GetCredentials())
{
    private static readonly Uri _uri = new("https://www.microsoft.com/en-us/translator/");

    const string DefaultEndpoint = "https://api.cognitive.microsofttranslator.com";

    // Azure has a 5000-character translation limit across all Texts in a single request
    private const int MaxCharsPerApiCall = 5000;
    private const int MaxItemsPerApiCall = 100;


    [DataMember]
    public bool AutoDetectHtml { get; set; } = true;

    [DataMember]
    public int MaxCharactersPerMinute { get; set; } = 33300;

    /// <summary>
    /// Category ID for custom trained Models on Azure
    /// </summary>
    [DataMember]
    public string CustomCategoryId { get; set; } = string.Empty;

    protected override async Task Translate(ITranslationSession translationSession)
    {
        var authenticationKey = AuthenticationKey;

        if (authenticationKey.IsNullOrEmpty())
        {
            translationSession.AddMessage("Azure Translator requires API key.");
            return;
        }

        if (!Uri.TryCreate(Endpoint, UriKind.Absolute, out var endpoint))
        {
            translationSession.AddMessage($"Azure Translator: Invalid end point URL: {DefaultEndpoint}");
            return;
        }

        using var client = new HttpClient();

        client.DefaultRequestHeaders.Add("Ocp-Apim-Subscription-Key", authenticationKey);
        if (!Region.IsNullOrEmpty())
        {
            client.DefaultRequestHeaders.Add("Ocp-Apim-Subscription-Region", Region);
        }

        var itemsByLanguage = translationSession.Items.GroupBy(item => item.TargetCulture);

        foreach (var languageGroup in itemsByLanguage)
        {
            var cultureKey = languageGroup.Key;
            var targetLanguage = cultureKey.Culture ?? translationSession.NeutralResourcesLanguage;

            var itemsByTextType = languageGroup.GroupBy(GetTextType);

            foreach (var textTypeGroup in itemsByTextType)
            {
                var textType = textTypeGroup.Key;

                foreach (var sourceItems in SplitIntoChunks(RemoveOversizedItems(translationSession, textTypeGroup), MaxItemsPerApiCall, GetMaxCharactersPerRequest(MaxCharsPerApiCall, MaxCharactersPerMinute)))
                {
                    var sourceStrings = sourceItems
                        .Select(item => item.Source)
                        .Select(RemoveKeyboardShortcutIndicators)
                        .ToList();

                    if (translationSession.IsCanceled)
                        return;

                    var uri = CreateUriWithSettings(translationSession, endpoint, targetLanguage, textType);

                    var characters = sourceItems.Sum(item => item.Source.Length);
                    var context = $"{translationSession.SourceLanguage.Name} -> {targetLanguage.Name}, {sourceItems.Count} items, {characters} characters";

                    using var response = await SendAsync(translationSession, characters, MaxCharactersPerMinute, context, async () =>
                    {
                        using var content = CreateRequestContent(sourceStrings);
                        return await client.PostAsync(uri, content, translationSession.CancellationToken).ConfigureAwait(false);
                    }).ConfigureAwait(false);

                    var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);

                    using var reader = new StreamReader(stream, Encoding.UTF8);

                    var translations = JsonConvert.DeserializeObject<List<AzureTranslationResponse>>(await reader.ReadToEndAsync().ConfigureAwait(false));
                    if (translations != null)
                    {
                        await translationSession.MainThread.StartNew(() => ReturnResults(sourceItems, translations)).ConfigureAwait(false);
                    }
                }
            }
        }
    }

    private Uri CreateUriWithSettings(ITranslationSession translationSession, Uri endpoint, CultureInfo targetLanguage, string textType)
    {
        var argumentStringBuilder = new StringBuilder("translate?api-version=3.0");
        argumentStringBuilder.Append($"&from={Uri.EscapeDataString(translationSession.SourceLanguage.IetfLanguageTag)}");
        argumentStringBuilder.Append($"&to={Uri.EscapeDataString(targetLanguage.IetfLanguageTag)}");
        argumentStringBuilder.Append($"&textType={Uri.EscapeDataString(textType)}");
        if (!string.IsNullOrWhiteSpace(CustomCategoryId))
        {
            argumentStringBuilder.Append($"&category={Uri.EscapeDataString(CustomCategoryId)}");
        }
        var uri = new Uri(endpoint, argumentStringBuilder.ToString());
        return uri;
    }

    [DataMember(Name = "AuthenticationKey")]
    public string? SerializedAuthenticationKey
    {
        get => SaveCredentials ? Credentials[0].Value : null;
        set => Credentials[0].Value = value;
    }

    [DataMember(Name = "Region")]
    public string? Region
    {
        get => Credentials[1].Value;
        set => Credentials[1].Value = value;
    }

    [DataMember(Name = "Endpoint")]
    public string? Endpoint
    {
        get => Credentials[2].Value;
        set => Credentials[2].Value = value;
    }

    private string? AuthenticationKey => Credentials[0].Value;

    private void ReturnResults(IEnumerable<ITranslationItem> items, IEnumerable<AzureTranslationResponse> responses)
    {
        foreach (var tuple in Enumerate.AsTuples(items, responses))
        {
            var response = tuple.Item2;
            var translationItem = tuple.Item1;
            var translations = response.Translations;
            if (translations == null)
                continue;

            foreach (var match in translations)
            {
                translationItem.Results.Add(new TranslationMatch(this, match.Text, Ranking));
            }
        }
    }

    private static IList<ICredentialItem> GetCredentials()
    {
        return new ICredentialItem[]
        {
            new CredentialItem("AuthenticationKey", "Key"),
            new CredentialItem("Region", "Region", false),
            new CredentialItem("Endpoint", "Endpoint", false) { Value = DefaultEndpoint }
        };
    }

    private static HttpContent CreateRequestContent(IEnumerable<string> texts)
    {
        var payload = texts.Select(text => new { Text = text }).ToArray();

        var serialized = JsonConvert.SerializeObject(payload);

        Debug.Assert(serialized != null, nameof(serialized) + " != null");

        var serializedBytes = Encoding.UTF8.GetBytes(serialized);

        var byteContent = new ByteArrayContent(serializedBytes);

        byteContent.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        return byteContent;
    }

    private string GetTextType(ITranslationItem item)
    {
        return AutoDetectHtml && item.Source.ContainsHtml() ? "html" : "plain";
    }

    private static IEnumerable<ITranslationItem> RemoveOversizedItems(ITranslationSession translationSession, IEnumerable<ITranslationItem> items)
    {
        foreach (var item in items)
        {
            if (item.Source.Length > MaxCharsPerApiCall)
            {
                translationSession.AddMessage($"Resource length exceeds Azure's {MaxCharsPerApiCall}-character limit: {item.Source.Substring(0, 20)}...");
                continue;
            }

            yield return item;
        }
    }
}
