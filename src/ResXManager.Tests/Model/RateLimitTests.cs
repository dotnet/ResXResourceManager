namespace ResXManager.Tests.Model;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

using NSubstitute;

using ResXManager.Infrastructure;
using ResXManager.Translators;

using Xunit;

public sealed class RateLimitTests : IDisposable
{
    private const string RateLimitResponse = """{ "error": { "message": "User Rate Limit Exceeded", "errors": [ { "reason": "userRateLimitExceeded" } ] } }""";
    private const string DailyLimitResponse = """{ "error": { "message": "Daily Limit Exceeded", "errors": [ { "reason": "dailyLimitExceeded" } ] } }""";

    private readonly string _logFile = Path.GetTempFileName();

    public void Dispose() => File.Delete(_logFile);

    [Theory]
    [InlineData(500, 100)]
    [InlineData(500, 180)]
    [InlineData(500, 760)]
    [InlineData(1000, 1000)]
    public async Task Throttle_NeverExceedsTheAverageLimit(int limit, int characters)
    {
        var start = new DateTime(2026, 1, 1);
        var now = start;
        var throttle = new CharacterThrottle((delay, _) => { now += delay; return Task.CompletedTask; }, () => now);
        var sent = new List<(DateTime Time, int Characters)>();

        for (var i = 0; i < 50; i++)
        {
            await throttle.WaitAsync(characters, limit, CancellationToken.None);
            sent.Add((now, characters));
        }

        if (characters <= limit)
        {
            foreach (var (time, _) in sent)
                Assert.True(sent.Where(s => s.Time >= time && s.Time < time.AddMinutes(1)).Sum(s => s.Characters) <= limit);
        }

        // everything but the last request must have been paid for by the elapsed time
        Assert.True((now - start).TotalMinutes * limit >= sent.Sum(s => s.Characters) - Math.Max(limit, characters));
    }

    [Fact]
    public async Task Throttle_ZeroMeansUnlimited()
    {
        var throttle = new CharacterThrottle((_, _) => throw new InvalidOperationException("must not wait"));

        for (var i = 0; i < 10; i++)
            await throttle.WaitAsync(100000, 0, CancellationToken.None);
    }

    [Fact]
    public void Chunks_RespectBothLimitsAndKeepAllItems()
    {
        var items = new[] { 700, 100, 300, 200, 1, 1, 1 }.Select(CreateItem).ToArray();

        var chunks = TranslatorBase.SplitIntoChunks(items, 3, 500).ToArray();

        Assert.Equal(items, chunks.SelectMany(c => c));
        Assert.All(chunks, c => Assert.InRange(c.Count, 1, 3));
        Assert.All(chunks, c => Assert.True(c.Count == 1 || c.Sum(i => i.Source.Length) <= 500));
    }

    [Theory]
    [InlineData(403, RateLimitResponse)]
    [InlineData(429, "")]
    public async Task RateLimit_IsRetriedUntilItSucceeds(int status, string body)
    {
        var sut = new Stub(_logFile, (status, body), (status, body), (200, "ok"));

        var messages = await sut.Run();

        Assert.Equal(3, sut.Calls);
        Assert.Equal(2, sut.Delays.Count);
        Assert.True(sut.Delays[1] > sut.Delays[0]);
        Assert.True(sut.Succeeded);
        Assert.All(messages, m => Assert.Contains("retry", m, StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(403, DailyLimitResponse)]
    [InlineData(403, "")]
    [InlineData(400, "")]
    public async Task OtherErrors_AreNotRetried(int status, string body)
    {
        var sut = new Stub(_logFile, (status, body));

        await sut.Run();

        Assert.Equal(1, sut.Calls);
        Assert.Empty(sut.Delays);
        Assert.False(sut.Succeeded);
    }

    [Fact]
    public async Task PermanentRateLimit_GivesUp()
    {
        var sut = new Stub(_logFile, (429, ""));

        await sut.Run();

        Assert.False(sut.Succeeded);
        Assert.InRange(sut.Calls, 2, 10);
    }

    private static ITranslationItem CreateItem(int length)
    {
        var item = Substitute.For<ITranslationItem>();
        item.Source.Returns(new string('x', length));
        return item;
    }

    private sealed class Stub(string logFile, params (int Status, string Body)[] responses) : TranslatorBase("Stub", "Stub", null, null)
    {
        public int Calls { get; private set; }
        public bool Succeeded { get; private set; }
        public List<TimeSpan> Delays { get; } = [];

        protected override string LogFilePath => logFile;

        protected override Task Delay(TimeSpan delay, CancellationToken cancellationToken)
        {
            Delays.Add(delay);
            return Task.CompletedTask;
        }

        public async Task<List<string>> Run()
        {
            var messages = new List<string>();
            using var session = Substitute.For<ITranslationSession>();
            session.SourceLanguage.Returns(CultureInfo.GetCultureInfo("en"));
            session.When(s => s.AddMessage(Arg.Any<string>())).Do(c => messages.Add(c.Arg<string>()));
            await ((ITranslator)this).Translate(session);
            return messages;
        }

        protected override async Task Translate(ITranslationSession translationSession)
        {
            using var response = await SendAsync(translationSession, 10, 0, "context", () =>
            {
                var (status, body) = responses[Math.Min(Calls++, responses.Length - 1)];
                return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body) });
            });
            Succeeded = response.IsSuccessStatusCode;
        }
    }
}
