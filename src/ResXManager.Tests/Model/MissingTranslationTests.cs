namespace ResXManager.Tests.Model;

using System.Globalization;
using System.IO;
using System.Linq;

using NSubstitute;

using ResXManager.Infrastructure;
using ResXManager.Model;

using Xunit;

public class MissingTranslationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReportsMissingTranslationsAccordingToTheNeutralValue(bool ignoreEmpty)
    {
        var directory = Path.GetFullPath(@"Resources\Files\GH0747");
        var configuration = Substitute.For<IConfiguration>();
        configuration.IgnoreMissingTranslationsForEmptyNeutralValues.Returns(ignoreEmpty);
        var manager = new ResourceManager(configuration, Substitute.For<ITracer>());
        var files = Directory.GetFiles(directory, "*.resx")
            .Select(path => new ProjectFile(path, directory, "Control", null)).ToArray();
        var entity = new ResourceEntity(manager, "Control", "Control", directory, files, CultureInfo.GetCultureInfo("en"), DuplicateKeyHandling.Fail);
        var entries = entity.Entries.ToDictionary(entry => entry.Key);
        var german = CultureKey.Parse("de");

        Assert.Equal(!ignoreEmpty, entries["Empty"].GetError(CultureKey.Neutral, out _));
        Assert.Equal(!ignoreEmpty, entries["Empty"].GetError(german, out _));
        Assert.True(entries["Text"].GetError(german, out _));
        Assert.True(entries["Whitespace"].GetError(german, out _));
        Assert.True(entries["OnlyInGerman"].GetError(CultureKey.Neutral, out _));
        Assert.True(entries["Invariant"].GetError(german, out _));

        entries["Empty"].Values.SetValue(CultureKey.Neutral, "Now needs a translation");
        Assert.True(entries["Empty"].GetError(german, out _));
    }
}
