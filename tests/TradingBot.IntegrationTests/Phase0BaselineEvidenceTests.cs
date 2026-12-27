using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;

namespace TradingBot.IntegrationTests;

/// <summary>
/// Offline witness for the S742 tests-only overlay, not a statement about deployed binaries.
/// An ordinary test run exercises semantic pins and tamper detection. Export additionally
/// requires an exact isolated source tree and the four previously mapped Release DLLs.
/// </summary>
public sealed class Phase0BaselineEvidenceTests
{
    private const string Index = "413D4BD79EE722DC26151DD4360C8BEB51CB5DEC347208284C355EC49EAD2573";
    private const string Packages = "E469DA9B362029CACC53DE4056460B628A25BCB47C910006782718EE832F06CE";
    private const string Sdk = "10.0.401";
    private const string App = "2B301860119ABF5CEDF709DAD26EAB7E8E003EF4D2FA784C0D4A091BE5B6974C";
    private const string Core = "E9DDE333729FE02E232F7296A38CE7C84EA9BC113A25340868E704E911C5239E";
    private const string Backtesting = "3047776B980BE9384A7919029D30F002D11E59756B243369D11F343F507F1863";
    private const string Infrastructure = "4F9654B88A28432500B4386EC718F7EC300F338C69FB76827C1905769921928C";
    private const string ExchangeDll = "A41A4707894E0F49EEA038F373F169CF785957629778DA798BDC32D0F931F43E";
    private const string TestDir = "tests/TradingBot.IntegrationTests/";
    private static readonly Lazy<Build> Evidence = new(ReadBuild);
    private static readonly JsonSerializerOptions Options = new() { IncludeFields = true };

    private sealed record Build(string InputIndexSha256, string LockedPackagesSha256, string ReportedSdk,
        string AppSha256, string CoreSha256, string BacktestingSha256, string InfrastructureSha256,
        string ExchangeSha256, string TestAssemblySha256, string HarnessSourcesSha256);

    private sealed record Oracle(string Algorithm, string Configuration, string Fixture, string Decisions);

    private static (string Name, string Digest) Baseline(string strategy) => strategy switch
    {
        "Donchian" => ("DONCHIAN_FLOW_v1", "AD1CCAD4A6682DDA4F677C5A4DD9459E4F2F55AED6F930181A3A5EBA29092E3E"),
        "Compression" => ("COMPRESSION_EXPANSION_v1", "78251072223E2A59752A9A7A243E92D2E6A109EE348733836107A02D1F762A45"),
        "Prizrak" => ("PRIZRAK_C134_v1", "BCED3771F16FEFFE0952981DCA4B893F6815B633F039159C278C1D9BCEB32F77"),
        "Retest" => ("RETEST_v1", "89994C51327B3D7648C753530C6EDD7E780D7864D0B304C45AB204F8036CFE75"),
        _ => throw new InvalidDataException("unregistered algorithm")
    };

    private static string Sha(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string FileSha(string path)
    {
        using FileStream file = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(file));
    }

    private static void Check(string field, string expected, string actual)
    {
        if (string.IsNullOrWhiteSpace(actual) || expected != actual)
        {
            throw new InvalidDataException(field);
        }
    }

    private static void CheckInputs(Dictionary<string, string> expected, Dictionary<string, string> observed)
    {
        foreach ((string path, string pin) in expected)
        {
            if (!observed.TryGetValue(path, out string? actual))
            {
                throw new InvalidDataException("missing input");
            }

            Check(path, pin, actual);
        }

        if (observed.Count != expected.Count)
        {
            throw new InvalidDataException("extra input");
        }
    }

    private static void CheckBuild(Build build)
    {
        Check("source index", Index, build.InputIndexSha256);
        Check("package inventory", Packages, build.LockedPackagesSha256);
        Check("sdk", Sdk, build.ReportedSdk);
        Check("App", App, build.AppSha256);
        Check("Core", Core, build.CoreSha256);
        Check("Backtesting", Backtesting, build.BacktestingSha256);
        Check("Infrastructure", Infrastructure, build.InfrastructureSha256);
        Check("Exchange", ExchangeDll, build.ExchangeSha256);
    }

    private static Build ReadBuild()
    {
        string root = TestRepositoryPaths.FindRoot();
        string plan = Path.Combine(root, "docs/plan");
        string index = Path.Combine(plan, "ENG001_INDEX_BINDING.jsonl");
        string packages = Path.Combine(plan, "ENG001_LOCKED_PACKAGES.json");
        byte[] inventory = File.ReadAllBytes(index);
        string indexSha = Convert.ToHexString(SHA256.HashData(inventory));
        Check("source index", Index, indexSha); // Never resolve paths from an unpinned index.
        Dictionary<string, string> expected = new(StringComparer.Ordinal);
        using StringReader lines = new(Encoding.UTF8.GetString(inventory));
        while (lines.ReadLine() is { } line)
        {
            using var row = JsonDocument.Parse(line);
            expected.Add(row.RootElement[0].GetString()!, row.RootElement[3].GetString()!.ToUpperInvariant());
        }

        Assert.Equal(742, expected.Count);
        var observed = expected.Keys.ToDictionary(p => p, p => FileSha(Path.Combine(root, p)), StringComparer.Ordinal);
        string[] overlays = [TestDir + "Phase0BaselineEvidenceTests.cs", TestDir + "Phase0StrategyDecisionTests.cs"];
        foreach (string top in new[] { "src", "tests", "tools" })
        {
            foreach (string path in Directory.EnumerateFiles(Path.Combine(root, top), "*.cs", SearchOption.AllDirectories))
            {
                string relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                if (!relative.Split('/').Any(s => s is "bin" or "obj") && !overlays.Contains(relative, StringComparer.Ordinal))
                {
                    observed.TryAdd(relative, "unexpected C# source");
                }
            }
        }

        CheckInputs(expected, observed);
        foreach (string strategy in new[] { "Donchian", "Compression", "Prizrak", "Retest" })
        {
            var (name, digest) = Baseline(strategy);
            Check(name, digest, FileSha(Path.Combine(plan, "baselines", name + ".md")));
        }

        Build build = new(indexSha, FileSha(packages), Environment.GetEnvironmentVariable("TRENDBOT_P01_SDK") ?? "",
            FileSha(typeof(TradingBot.App.SignalOnlyCommand).Assembly.Location),
            FileSha(typeof(TradingBot.Core.ConfirmedBreakoutStrategy).Assembly.Location),
            FileSha(typeof(TradingBot.Backtesting.FourHourSignalEngine).Assembly.Location),
            FileSha(typeof(TradingBot.Infrastructure.AssemblyMarker).Assembly.Location),
            FileSha(typeof(Exchange.Binance.AssemblyMarker).Assembly.Location),
            FileSha(typeof(Phase0BaselineEvidenceTests).Assembly.Location),
            Sha(string.Join("\n", overlays.Select(p => p + ":" + FileSha(Path.Combine(root, p))))));
        CheckBuild(build);
        return build;
    }

    private static void Verify(Oracle pin, Oracle actual)
    {
        Check("algorithm", pin.Algorithm, actual.Algorithm);
        Check("configuration", pin.Configuration, actual.Configuration);
        Check("fixture", pin.Fixture, actual.Fixture);
        Check("decisions", pin.Decisions, actual.Decisions);
    }

    private static Oracle Fingerprint(string algorithm, object configuration, object fixture, object decisions) =>
        new(algorithm, Sha(JsonSerializer.Serialize(configuration, Options)), Sha(JsonSerializer.Serialize(fixture, Options)),
            Sha(JsonSerializer.Serialize(decisions, Options)));

    internal static void Record(string strategy, string scenario, object config, object fixture, object decisions)
    {
        var (name, digest) = Baseline(strategy);
        string key = strategy + "-" + scenario;
        Oracle actual = Fingerprint(name, config, fixture, decisions);
        Verify(Golden(key), actual);
        string? destination = Environment.GetEnvironmentVariable("TRENDBOT_P01_RECEIPTS");
        if (destination is null)
        {
            // Normal tests verify the vector, but cannot certify an arbitrary development checkout.
            TestContext.Current.TestOutputHelper?.WriteLine($"Vector only, build unqualified: {key} {actual}");
            return;
        }

        string relative = Path.GetRelativePath(Path.GetFullPath(Path.GetTempPath()), destination);
        if (!Path.IsPathFullyQualified(destination) || Path.IsPathRooted(relative) ||
            relative.StartsWith('.') || !Directory.Exists(destination))
        {
            throw new InvalidDataException("receipt directory must be an existing isolated temp subfolder");
        }

        var receipt = new
        {
            Format = "S742-Phase0-v1",
            Scenario = key,
            BaselineManifestSha256 = digest,
            LegacyParity = "UNKNOWN",
            Method = "semantic assertions + pinned SHA-256 of ordered UTF-8 System.Text.Json (IncludeFields)",
            Build = Evidence.Value,
            Sha256 = actual,
            Configuration = config,
            Fixture = fixture,
            Decisions = decisions
        };
        string path = Path.Combine(destination, key + ".json");
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(receipt, Options);
        using (FileStream output = new(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            output.Write(bytes);
        }

        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    // Manually reviewed against the LONG/SHORT semantic assertions in Phase0StrategyDecisionTests.
    // These byte checks are regression tripwires, not an independent derivation of all numeric fields.
    private static Oracle Golden(string key) => key switch
    {
        "Compression-Long" => new("COMPRESSION_EXPANSION_v1",
            "F7B477CFE3041120A4F8FBF10F907ABF4259572C6D992F881171C561AF5D7727",
            "DF79D5F664C97AFFF03533333713DC109D29228C668D958786A4308141CF215C",
            "DDEAB3619254E00F6DA921EA84A0118CA4F8DAABA3A2F016F530D94DCDE7DFFD"),
        "Compression-Short" => new("COMPRESSION_EXPANSION_v1",
            "F7B477CFE3041120A4F8FBF10F907ABF4259572C6D992F881171C561AF5D7727",
            "75C0A5183E6C6B8A59F4848A9B71C35ECDE5695E5EFB399C23B4BDA821D156E4",
            "4372A591C9CD5943F44A95BA054CD60471C284112C2A7F36B3711563520153A4"),
        "Donchian-Long" => new("DONCHIAN_FLOW_v1",
            "2D107F8D4FF0BAE3485934A9CF73267CC42C8CC2A0F8E8B0D7A6D9A64437AAEB",
            "90964C4E5055F87C15FC3A122626E1193B2D5ACD11A8FC7553913F6FA38BBEEF",
            "C48F1A294E7931799C4C136EF4A6CD9FE2B8F9D1BEABC080834E7CA2A25A9B6A"),
        "Donchian-Short" => new("DONCHIAN_FLOW_v1",
            "2D107F8D4FF0BAE3485934A9CF73267CC42C8CC2A0F8E8B0D7A6D9A64437AAEB",
            "C4E9708265EC26D34E5D8FC0BCFBA8FD2F6853501B6F596B615C72F06E6125D2",
            "710D7BAB292A61D79F06258C9ED9E62E4686FDA8BB35E9B13B1E217C9C614229"),
        "Prizrak-Long" => new("PRIZRAK_C134_v1",
            "FCEDE083EC7864B52A790A2EDD64A97ED04E9C758B2DF5D88ACE68639B3C73DC",
            "711686A5357733351DF79CECA551A303A717AF53047B64D1BF29BE4F6638AFA1",
            "E631308ECD04C0910255BCE7DD94201E201A9953BE94FE3E02408A47D8A900D4"),
        "Prizrak-Short" => new("PRIZRAK_C134_v1",
            "FCEDE083EC7864B52A790A2EDD64A97ED04E9C758B2DF5D88ACE68639B3C73DC",
            "FEF8C882DEE1CD546E7143F4DE2FECA9133F67A23E71107B9CD9E260B93639F0",
            "5083D742F5527521CBA9C6DB99DE89A2D667B6EF77EA08D9658728CF5331A23B"),
        "Retest-Long" => new("RETEST_v1",
            "C7081A3B457404D967F64E985D966DDFF10F609404D623DF4EFD0EAA13776878",
            "60ECFC2C3A793CCD488E271C630A41C96E230C354A22F58155C940A79897CA93",
            "281F80A73382EF0F1A49F309AC3C41CED60A3E85C3C78E5FB7F563FA488106C4"),
        "Retest-Short" => new("RETEST_v1",
            "C7081A3B457404D967F64E985D966DDFF10F609404D623DF4EFD0EAA13776878",
            "E4446316448D896C833332E0E3B2B9550FC94C23A173EADB7CE3903ECF2715EA",
            "85DDEA16FB8D9742C3FF455427AD6D1A9034ECF9CAD6E0ADF8347D3BEC2E0500"),
        _ => throw new InvalidDataException("unregistered scenario")
    };

    [Theory]
    [InlineData("fixture")]
    [InlineData("configuration")]
    [InlineData("algorithm")]
    [InlineData("decisions")]
    [InlineData("event order")]
    public void EvidenceRejectsSemanticSubstitution(string mutation)
    {
        var config = new { Span = 7 };
        var input = new[] { (At: 100, Seq: 1), (At: 100, Seq: 2), (At: 101, Seq: 3) };
        string[] transitions = ["Pending", "Confirmed"];
        Oracle actual = Fingerprint("test-v1", config, input, transitions);
        Verify(actual, Fingerprint("test-v1", config, input, transitions));
        Oracle changed = mutation switch
        {
            "fixture" => Fingerprint("test-v1", config, input[..2], transitions),
            "configuration" => Fingerprint("test-v1", new { Span = 8 }, input, transitions),
            "algorithm" => Fingerprint("test-v2", config, input, transitions),
            "decisions" => actual with { Decisions = Sha("substituted expected decision") },
            "event order" => Fingerprint("test-v1", config, new[] { input[1], input[0], input[2] }, transitions),
            _ => throw new ArgumentOutOfRangeException(nameof(mutation))
        };
        var error = Assert.Throws<InvalidDataException>(() => Verify(changed, actual));
        Assert.Equal(mutation == "event order" ? "fixture" : mutation, error.Message);
    }

    [Theory]
    [InlineData("missing input")]
    [InlineData("extra input")]
    [InlineData("packages.lock.json")]
    public void EvidenceRequiresExactInputs(string mutation)
    {
        Dictionary<string, string> expected = new(StringComparer.Ordinal)
        {
            ["packages.lock.json"] = Sha("locked"),
            ["entry.cs"] = Sha("required")
        };
        Dictionary<string, string> observed = new(expected, StringComparer.Ordinal);
        CheckInputs(expected, observed);
        switch (mutation)
        {
            case "missing input": observed.Remove("entry.cs"); break;
            case "extra input": observed.Add("extra.cs", Sha("unexpected")); break;
            case "packages.lock.json": observed[mutation] = Sha("drift"); break;
        }

        var error = Assert.Throws<InvalidDataException>(() => CheckInputs(expected, observed));
        Assert.Equal(mutation, error.Message);
    }

    [Theory]
    [InlineData("App")]
    [InlineData("Exchange")]
    [InlineData("sdk")]
    [InlineData("source index")]
    [InlineData("package inventory")]
    public void EvidenceRejectsIdentityDriftEvenIfProductVersionUnchanged(string mutation)
    {
        Build valid = new(Index, Packages, Sdk, App, Core, Backtesting, Infrastructure, ExchangeDll, Sha("test"), Sha("overlay"));
        CheckBuild(valid);
        Build changed = mutation switch
        {
            "App" => valid with { AppSha256 = Sha("same ProductVersion, other bytes") },
            "Exchange" => valid with { ExchangeSha256 = Sha("other exchange binary") },
            "sdk" => valid with { ReportedSdk = "10.0.402" },
            "source index" => valid with { InputIndexSha256 = Sha("other index") },
            "package inventory" => valid with { LockedPackagesSha256 = Sha("other inventory") },
            _ => throw new ArgumentOutOfRangeException(nameof(mutation))
        };
        var error = Assert.Throws<InvalidDataException>(() => CheckBuild(changed));
        Assert.Equal(mutation, error.Message);
    }
}
