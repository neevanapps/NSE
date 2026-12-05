using ResearchDatasetExport;
using Xunit;

namespace NiftySignal.Tests.Research;

public sealed class SealedDatesTests
{
    static string Write(string text)
    {
        var path = Path.Combine(Path.GetTempPath(), "sealed-" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public void FailsClosed_WhenTheListIsNotConfigured()
    {
        Assert.Throws<InvalidOperationException>(() => SealedDates.Load(_ => null));
        Assert.Throws<InvalidOperationException>(() => SealedDates.Load(_ => Path.Combine(Path.GetTempPath(), "does-not-exist-" + Guid.NewGuid().ToString("N"))));
    }

    [Fact]
    public void EmptyFile_MeansNoSealedDates_AndCommentsAreIgnored()
    {
        var path = Write("# nothing sealed yet\n\n");
        try
        {
            Assert.Empty(SealedDates.Load(_ => path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void SealedDates_AreRemovedFromEnumerations_AndRefusedByName()
    {
        var path = Write("2026-10-12 # sealed\n2026-10-13\n");
        try
        {
            var sealedDates = SealedDates.Load(_ => path);
            var days = new[] { new DateOnly(2026, 10, 9), new DateOnly(2026, 10, 12), new DateOnly(2026, 10, 14) };

            Assert.Equal([new DateOnly(2026, 10, 9), new DateOnly(2026, 10, 14)], SealedDates.Allowed(days, sealedDates));
            Assert.Throws<InvalidOperationException>(() => SealedDates.Allowed(days, sealedDates, new HashSet<DateOnly> { new(2026, 10, 13) }));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
