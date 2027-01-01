namespace ResXManager.Tests.Model;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using NSubstitute;

using ResXManager.Infrastructure;
using ResXManager.Translators;

using Xunit;

public sealed class TranslatorLogTests : IDisposable
{
    private const string Secret = "my+secret/key";

    private const string QuotaResponse = """
        { "error": { "code": 403, "message": "User Rate Limit Exceeded", "errors": [ { "reason": "userRateLimitExceeded" } ] } }
        """;

    private readonly string _folder = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    private string LogFile => Path.Combine(_folder, "Translation.log");

    public void Dispose()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, true);
    }

    [Fact]
    public async Task HttpFailure_IsLoggedWithServiceExplanationAndContext()
    {
        var messages = await Run(() => Fail(HttpStatusCode.Forbidden, QuotaResponse));

        var log = File.ReadAllText(LogFile);
        Assert.Contains("Stub", log, StringComparison.Ordinal);
        Assert.Contains("403", log, StringComparison.Ordinal);
        Assert.Contains("userRateLimitExceeded", log, StringComparison.Ordinal);
        Assert.Contains("en -> de, 3 items", log, StringComparison.Ordinal);

        var message = Assert.Single(messages);
        Assert.Contains("403", message, StringComparison.Ordinal);
        Assert.Contains("User Rate Limit Exceeded", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Credentials_AreNeverLoggedOrDisplayed()
    {
        var messages = await Run(() => Fail(HttpStatusCode.Forbidden,
            $$"""{ "error": { "message": "bad key {{Secret}} or {{WebUtility.UrlEncode(Secret)}}" } }"""));

        var output = File.ReadAllText(LogFile) + string.Concat(messages);
        Assert.Contains("bad key ***", output, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, output, StringComparison.Ordinal);
        Assert.DoesNotContain(WebUtility.UrlEncode(Secret), output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NonJsonErrorPage_IsLoggedButNotDisplayed()
    {
        var messages = await Run(() => Fail((HttpStatusCode)429, "<html>\r\n<b>We're sorry</b></html>"));

        Assert.Contains("We're sorry", File.ReadAllText(LogFile), StringComparison.Ordinal);
        Assert.DoesNotContain("html", Assert.Single(messages), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SuccessAndUserCancellation_AreNotLogged()
    {
        await Run(() => Task.CompletedTask);
        await Run(() => throw new OperationCanceledException(), isCanceled: true);

        Assert.False(File.Exists(LogFile));
    }

    [Fact]
    public async Task UnwritableLog_DoesNotBreakTranslation()
    {
        Directory.CreateDirectory(LogFile); // a folder is in the way of the file

        var messages = await Run(() => Fail(HttpStatusCode.Forbidden, QuotaResponse));

        Assert.Single(messages);
    }

    [Fact]
    public void LargeLog_IsRolledOver()
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllText(LogFile, new string('x', TranslatorLog.MaxFileSize + 1));

        TranslatorLog.Write(LogFile, "new entry");

        Assert.True(new FileInfo(LogFile).Length < 1000);
        Assert.True(File.Exists(LogFile + ".old"));
    }

    private static async Task Fail(HttpStatusCode status, string body)
    {
        using var response = new HttpResponseMessage(status) { Content = new StringContent(body) };
        await response.EnsureSuccessAsync("en -> de, 3 items");
    }

    private async Task<List<string>> Run(Func<Task> action, bool isCanceled = false)
    {
        var messages = new List<string>();
        using var session = Substitute.For<ITranslationSession>();
        session.IsCanceled.Returns(isCanceled);
        session.CancellationToken.Returns(CancellationToken.None);
        session.SourceLanguage.Returns(CultureInfo.GetCultureInfo("en"));
        session.When(s => s.AddMessage(Arg.Any<string>())).Do(c => messages.Add(c.Arg<string>()));

        ITranslator translator = new StubTranslator(LogFile, action);
        await translator.Translate(session);
        return messages;
    }

    private sealed class StubTranslator(string logFile, Func<Task> action)
        : TranslatorBase("Stub", "Stub", null, [new CredentialItem("Key", "Key") { Value = Secret }])
    {
        protected override string LogFilePath => logFile;

        protected override Task Translate(ITranslationSession translationSession) => action();
    }
}
