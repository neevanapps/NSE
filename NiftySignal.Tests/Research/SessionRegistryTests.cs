using ResearchDatasetExport;
using Xunit;

namespace NiftySignal.Tests.Research;

public sealed class SessionRegistryTests
{
    /// <summary>A synthetic manifest in the shape of nifty-research-dataset-manifest/1 (test data only).</summary>
    public static string Manifest(string development, string discoveryThrough = "2026-10-01", string sealedFrom = "2026-10-05", string other = "\"2026-10-05\"")
        => "{\"schema\":\"nifty-research-dataset-manifest/1\",\"governance\":{\"discovery_through\":\"" + discoveryThrough + "\",\"sealed_from\":\"" + sealedFrom + "\"},"
           + "\"partitions\":{\"development\":[" + string.Join(",", development.Split(',').Where(x => x.Length > 0).Select(x => "\"" + x + "\"")) + "],\"intermediate_validation\":[" + other + "]}}";

    static void Refused(string json) => Assert.Throws<InvalidOperationException>(() => ResearchSessionRegistry.Parse(json));

    [Fact]
    public void FailsClosed_WithoutAUsableManifest()
    {
        Assert.Throws<InvalidOperationException>(() => ResearchSessionRegistry.Load(_ => null));
        Assert.Throws<InvalidOperationException>(() => ResearchSessionRegistry.Load(_ => "missing.json", _ => throw new FileNotFoundException()));
        Refused("");
        Refused("{}");
        Refused("[]");
        Refused("{\"schema\":\"other/1\"}");
    }

    [Fact]
    public void AnEmptyOrNoDevelopmentList_AuthorizesNothing_AndNeverMeansUnrestricted()
    {
        Refused(Manifest(""));
        var days = new[] { new DateOnly(2026, 9, 22), new DateOnly(2026, 12, 3) };

        Assert.Empty(ResearchSessionRegistry.Allowed(days, new HashSet<DateOnly>()));
    }

    [Fact]
    public void OnlyDevelopmentSessions_AreAuthorized_AndUnregisteredOnesAreDenied()
    {
        var authorized = ResearchSessionRegistry.Parse(Manifest("2026-09-22,2026-10-01"));
        var days = new[] { new DateOnly(2026, 9, 22), new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 5), new DateOnly(2026, 11, 30), new DateOnly(2026, 12, 3) };

        Assert.Equal([new DateOnly(2026, 9, 22), new DateOnly(2026, 10, 1)], ResearchSessionRegistry.Allowed(days, authorized));
        Assert.Throws<InvalidOperationException>(() => ResearchSessionRegistry.Allowed(days, authorized, new HashSet<DateOnly> { new(2026, 12, 3) }));
        Assert.Throws<InvalidOperationException>(() => ResearchSessionRegistry.Allowed(days, authorized, new HashSet<DateOnly> { new(2026, 9, 22), new(2026, 10, 5) }));
    }

    [Fact]
    public void AManifest_ThatWidensAccessOrDisagreesWithAdr004_IsRefused()
    {
        Refused(Manifest("2026-09-22,2026-10-05"));                       // development reaching into the sealed period
        Refused(Manifest("2026-09-22,2026-10-02"));                       // after discovery_through
        Refused(Manifest("2026-09-22", sealedFrom: "2026-11-01"));         // governance dates moved without an ADR
        Refused(Manifest("2026-09-22", discoveryThrough: "2026-12-01"));
        Refused(Manifest("2026-09-22", other: "\"2026-09-22\""));          // same session in two partitions
    }
}
