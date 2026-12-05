using System.Text.Json.Nodes;
using ResearchDatasetExport;
using Xunit;

namespace NiftySignal.Tests.Research;

/// <summary>Guard tests of the prospective session registry. Synthetic dates and manifests only; no market data, no real manifest.</summary>
public sealed class ProspectiveRegistryTests
{
    static readonly DateTimeOffset Before = new(2026, 12, 8, 8, 59, 0, ProspectiveSessionRegistry.Ist);

    static ResearchSessionRegistry.ManifestView Manifest()
        => ResearchSessionRegistry.ParseManifest(SessionRegistryTests.Manifest("2026-09-22,2026-10-01", other: "\"2026-10-05\",\"2026-11-23\""));

    static string Register(string existing, string date, DateTimeOffset now, string partition = "development")
        => ProspectiveSessionRegistry.Register(existing, null, Manifest(), DateOnly.Parse(date), partition, "research purpose", "protocol-v1", now, new DateOnly(2026, 12, 10), 2);

    static string Edit(string registry, Action<JsonObject> change)
    {
        var root = JsonNode.Parse(registry)!.AsObject();
        change(root["sessions"]!.AsArray()[0]!.AsObject());
        return root.ToJsonString();
    }

    [Fact]
    public void RegistrationBefore0915Ist_IsEligible_AndRecordsAllSeparateFields()
    {
        var json = Register("", "2026-12-08", Before);
        var entry = Assert.Single(ProspectiveSessionRegistry.ParseEntries(json, Manifest()));

        Assert.Equal("development", entry.Partition);
        Assert.Equal("authorized", entry.Authorization);
        Assert.Equal(Before, entry.RegisteredAt);
        Assert.Equal("research purpose", entry.Purpose);
        Assert.Equal("protocol-v1", entry.ProtocolVersion);
        Assert.Equal(new DateOnly(2026, 12, 10), entry.Expiry);
        Assert.Equal(2, entry.Dte);
        Assert.False(string.IsNullOrWhiteSpace(entry.PreviousExposure) || string.IsNullOrWhiteSpace(entry.DataQuality) || string.IsNullOrWhiteSpace(entry.Contamination)
                     || string.IsNullOrWhiteSpace(entry.SourceAvailability) || string.IsNullOrWhiteSpace(entry.MetricCoverage));
        Assert.Contains(new DateOnly(2026, 12, 8), ProspectiveSessionRegistry.Authorized(json, Manifest()));
    }

    [Fact]
    public void RegistrationAtOrAfter0915Ist_IsRefused_EvenForTheSameDate()
    {
        Assert.Throws<InvalidOperationException>(() => Register("", "2026-12-08", new DateTimeOffset(2026, 12, 8, 9, 15, 0, ProspectiveSessionRegistry.Ist)));
        Assert.Throws<InvalidOperationException>(() => Register("", "2026-12-08", new DateTimeOffset(2026, 12, 8, 20, 0, 0, ProspectiveSessionRegistry.Ist)));
        // 03:44 UTC is 09:14 IST: the offset is honoured, not the machine's zone
        Assert.NotEmpty(Register("", "2026-12-08", new DateTimeOffset(2026, 12, 8, 3, 44, 0, TimeSpan.Zero)));
        Assert.Throws<InvalidOperationException>(() => Register("", "2026-12-08", new DateTimeOffset(2026, 12, 8, 3, 45, 0, TimeSpan.Zero)));
    }

    [Fact]
    public void AnAuthorizedEntryTamperedToALateTimestamp_RefusesTheWholeRegistry()
    {
        var json = Register("", "2026-12-08", Before);
        var tampered = Edit(json, e => e["registered_at"] = "2026-12-08T10:00:00+05:30");

        Assert.Throws<InvalidOperationException>(() => ProspectiveSessionRegistry.Authorized(tampered, Manifest()));
    }

    [Theory]
    [InlineData("2026-09-22")]   // manifest development
    [InlineData("2026-10-01")]
    [InlineData("2026-10-05")]   // manifest intermediate validation
    [InlineData("2026-11-23")]   // manifest forward candidate (last classified date)
    [InlineData("2026-10-20")]   // unclassified but before the last classified date: reserved, never prospective
    public void TheRegistry_NeverOverridesOrReclassifiesAManifestDate(string date)
    {
        var json = Register("", "2026-12-08", Before);
        var conflicting = Edit(json, e => { e["date"] = date; e["registered_at"] = "2026-09-01T08:00:00+05:30"; });

        Assert.Throws<InvalidOperationException>(() => ProspectiveSessionRegistry.Authorized(conflicting, Manifest()));
        Assert.Throws<InvalidOperationException>(() => Register("", date, Before));
    }

    [Fact]
    public void EmptyOrMalformedRegistry_FailsClosed()
    {
        foreach (var bad in new[] { "", "{}", "[]", "not json", "{\"schema\":\"nifty-research-session-registry/1\"}",
                     "{\"schema\":\"nifty-research-session-registry/1\",\"governance\":{\"discovery_through\":\"2026-10-01\",\"sealed_from\":\"2026-10-05\"},\"sessions\":[]}",
                     "{\"schema\":\"nifty-research-session-registry/1\",\"governance\":{\"discovery_through\":\"2026-10-01\",\"sealed_from\":\"2026-11-01\"},\"sessions\":[{}]}" })
        {
            Assert.Throws<InvalidOperationException>(() => ProspectiveSessionRegistry.Authorized(bad, Manifest()));
        }
    }

    [Fact]
    public void SealedCannotBeAuthorized_AndValidationPartitionsDoNotGrantDevelopmentAccess()
    {
        Assert.Throws<InvalidOperationException>(() => Register("", "2026-12-08", Before, "sealed"));
        var sealedTampered = Edit(Register("", "2026-12-08", Before), e => e["partition"] = "sealed");
        Assert.Throws<InvalidOperationException>(() => ProspectiveSessionRegistry.Authorized(sealedTampered, Manifest()));

        var forward = Register("", "2026-12-08", Before, "forward_validation");
        Assert.Empty(ProspectiveSessionRegistry.Authorized(forward, Manifest()));
        Assert.Single(ProspectiveSessionRegistry.ParseEntries(forward, Manifest()));
    }

    [Fact]
    public void DuplicateRegistration_IsRefused_AndExistingEntriesAreNeverEdited()
    {
        var first = Register("", "2026-12-08", Before);
        Assert.Throws<InvalidOperationException>(() => Register(first, "2026-12-08", Before.AddMinutes(-5)));

        var second = Register(first, "2026-12-09", new DateTimeOffset(2026, 12, 9, 8, 0, 0, ProspectiveSessionRegistry.Ist));
        var entries = ProspectiveSessionRegistry.ParseEntries(second, Manifest());
        Assert.Equal(2, entries.Count);
        Assert.Equal(Before, entries[0].RegisteredAt);
    }

    [Fact]
    public void ProposedAndDeniedEntries_GrantNothing_AndRetroactiveNeedsApprovalAndDevelopmentOnly()
    {
        var retro = Edit(Register("", "2026-12-08", Before), e =>
        {
            e["date"] = "2026-12-01"; e["registration_kind"] = "retroactive_proposal"; e["registered_at"] = "2026-12-05T10:00:00+05:30"; e["authorization"] = "proposed";
        });
        Assert.Empty(ProspectiveSessionRegistry.Authorized(retro, Manifest()));

        var applied = Edit(retro, e => e["authorization"] = "authorized");
        Assert.Throws<InvalidOperationException>(() => ProspectiveSessionRegistry.Authorized(applied, Manifest())); // no approval reference

        var approved = Edit(applied, e => e["approval_ref"] = "owner approval 2026-12-06");
        Assert.Contains(new DateOnly(2026, 12, 1), ProspectiveSessionRegistry.Authorized(approved, Manifest()));

        var wrongPartition = Edit(approved, e => e["partition"] = "forward_validation");
        Assert.Throws<InvalidOperationException>(() => ProspectiveSessionRegistry.Authorized(wrongPartition, Manifest()));
    }

    [Fact]
    public void Describe_ExplainsEachClass_AndUnregisteredIsDenied()
    {
        var entries = ProspectiveSessionRegistry.ParseEntries(Register("", "2026-12-08", Before), Manifest());

        Assert.True(ProspectiveSessionRegistry.Describe(new DateOnly(2026, 9, 22), Manifest(), entries).Authorized);
        Assert.False(ProspectiveSessionRegistry.Describe(new DateOnly(2026, 10, 5), Manifest(), entries).Authorized);
        Assert.True(ProspectiveSessionRegistry.Describe(new DateOnly(2026, 12, 8), Manifest(), entries).Authorized);
        var d3 = ProspectiveSessionRegistry.Describe(new DateOnly(2026, 12, 3), Manifest(), entries);
        Assert.False(d3.Authorized);
        Assert.Equal("unregistered", d3.Partition);
        Assert.False(ProspectiveSessionRegistry.Describe(new DateOnly(2026, 12, 3), Manifest(), null).Authorized);
    }

    [Fact]
    public void Load_MergesRegistry_OnlyWhenConfigured_AndRefusesEverythingWhenItIsBroken()
    {
        var manifest = SessionRegistryTests.Manifest("2026-09-22,2026-10-01", other: "\"2026-10-05\",\"2026-11-23\"");
        var registry = Register("", "2026-12-08", Before);
        string Read(string p) => p == "m" ? manifest : p == "r" ? registry : p == "empty" ? "" : throw new FileNotFoundException();

        var onlyManifest = ResearchSessionRegistry.Load(n => n == ResearchSessionRegistry.EnvVar ? "m" : null, Read);
        Assert.DoesNotContain(new DateOnly(2026, 12, 8), onlyManifest);

        var merged = ResearchSessionRegistry.Load(n => n == ResearchSessionRegistry.EnvVar ? "m" : n == ProspectiveSessionRegistry.EnvVar ? "r" : null, Read);
        Assert.Contains(new DateOnly(2026, 12, 8), merged);
        Assert.Contains(new DateOnly(2026, 9, 22), merged);
        Assert.DoesNotContain(new DateOnly(2026, 12, 3), merged);

        foreach (var broken in new[] { "empty", "missing" })
        {
            Assert.Throws<InvalidOperationException>(() => ResearchSessionRegistry.Load(n => n == ResearchSessionRegistry.EnvVar ? "m" : n == ProspectiveSessionRegistry.EnvVar ? broken : null, Read));
        }
    }

    [Fact]
    public void RegisterAndVerifyCommands_WorkEndToEnd_OnTemporaryFiles()
    {
        var dir = Path.Combine(Path.GetTempPath(), "registry-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var old = (Environment.GetEnvironmentVariable(ResearchSessionRegistry.EnvVar), Environment.GetEnvironmentVariable(ProspectiveSessionRegistry.EnvVar));
        try
        {
            var manifest = Path.Combine(dir, "manifest.json");
            var registry = Path.Combine(dir, "registry.json");
            File.WriteAllText(manifest, SessionRegistryTests.Manifest("2026-09-22,2026-10-01", other: "\"2026-10-05\",\"2026-11-23\""));
            Environment.SetEnvironmentVariable(ResearchSessionRegistry.EnvVar, manifest);
            Environment.SetEnvironmentVariable(ProspectiveSessionRegistry.EnvVar, registry);
            var lines = new List<string>();

            Assert.Equal(0, RegistryCommands.Run(["register", "--date", "2026-12-08", "--purpose", "test", "--protocol-version", "v1"], () => Before, lines.Add));
            Assert.Equal(0, RegistryCommands.Run(["verify", "--date", "2026-12-08,2026-12-03"], () => Before, lines.Add));
            Assert.Contains(lines, l => l.StartsWith("2026-12-08  ELIGIBLE"));
            Assert.Contains(lines, l => l.StartsWith("2026-12-03  DENIED"));
            Assert.Throws<InvalidOperationException>(() => RegistryCommands.Run(["register", "--date", "2026-12-09", "--purpose", "t", "--protocol-version", "v1"],
                () => new DateTimeOffset(2026, 12, 9, 9, 16, 0, ProspectiveSessionRegistry.Ist), lines.Add));
            Assert.DoesNotContain("2026-12-09", File.ReadAllText(registry));
        }
        finally
        {
            Environment.SetEnvironmentVariable(ResearchSessionRegistry.EnvVar, old.Item1);
            Environment.SetEnvironmentVariable(ProspectiveSessionRegistry.EnvVar, old.Item2);
            Directory.Delete(dir, true);
        }
    }
    static string Retro(string existing, string date, DateTimeOffset now, string approval = "owner 2026-12-05")
        => ProspectiveSessionRegistry.RegisterRetroactive(existing, Manifest(), DateOnly.Parse(date), "dataset v3 development", "dataset-v3", now, approval,
            "L5 audit", "production database", "holes recorded", "degraded outage", "to be measured", null, null);

    [Fact]
    public void RetroactiveAuthorization_IsRecordedAsRetroactive_WithTheMachineClock_AndNeverAsProspective()
    {
        var now = new DateTimeOffset(2026, 12, 5, 21, 0, 0, ProspectiveSessionRegistry.Ist);
        var json = Retro("", "2026-11-30", now);
        var e = Assert.Single(ProspectiveSessionRegistry.ParseEntries(json, Manifest()));
        Assert.Equal("retroactive_proposal", e.Kind);
        Assert.Equal("authorized", e.Authorization);
        Assert.Equal(now, e.RegisteredAt);                      // not backdated
        Assert.Contains(new DateOnly(2026, 11, 30), ProspectiveSessionRegistry.Authorized(json, Manifest()));
        Assert.Throws<InvalidOperationException>(() => Retro(json, "2026-11-30", now));               // duplicate
        Assert.Throws<InvalidOperationException>(() => Retro("", "2026-11-30", now, approval: ""));   // no approval reference
        Assert.Throws<InvalidOperationException>(() => Retro("", "2026-12-05", now));                 // not a finished session
        Assert.Throws<InvalidOperationException>(() => Retro("", "2026-11-23", now));                 // classified by the manifest
        Assert.DoesNotContain(new DateOnly(2026, 12, 3), ProspectiveSessionRegistry.Authorized(json, Manifest()));
    }
}
