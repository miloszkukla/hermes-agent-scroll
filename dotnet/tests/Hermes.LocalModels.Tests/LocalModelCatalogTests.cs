using System.Security.Cryptography;

namespace Hermes.LocalModels.Tests;

public sealed class LocalModelCatalogTests
{
    private static LocalHardware Ram(long? bytes) => new("x64", 8, bytes == 0 ? 1 : bytes, bytes, "fixture");

    [Fact]
    public void BundledDataMatchesPinnedMainAndKeepsSplitAndManualBuildsDistinct()
    {
        using var stream = typeof(LocalModelCatalog).Assembly.GetManifestResourceStream("Hermes.LocalModels.catalog.json")!;
        Assert.Equal("bc82bb3e930b6394a0b477cd49a57696020c2d45370649d28b8d482a82246fdc",
            Convert.ToHexStringLower(SHA256.HashData(stream)));
        var report = LocalModelCatalog.Read(Ram(256L << 30));
        Assert.Equal(7, report.Models.Count);
        var qwen = Assert.Single(report.Models, m => m.Id == "qwen4-35b-a3b");
        Assert.Equal(32_036_540_704, qwen.ModelBytes);
        Assert.Equal(902_822_144, qwen.CompanionBytes);
        Assert.Equal("b12969", qwen.MinimumEngine);
        Assert.Equal("UD-IQ4_XS", qwen.Quant);
        Assert.Equal(2, qwen.FileCount);
        Assert.True(qwen.Validated);
        Assert.Equal(3, report.Models.Count(m => !m.Standalone));
        Assert.All(report.Models.Where(m => !m.Standalone), item =>
        {
            Assert.True(item.RequiresAssembly);
            Assert.Contains($"Assemble all {item.FileCount} parts first.", item.Detail);
            Assert.EndsWith($"-00001-of-{item.FileCount:D5}.gguf", item.FileName);
            Assert.Equal("best-fits", item.FitReason);
            Assert.Equal(LocalFitState.LikelyFits, item.State);
            Assert.Equal(LocalCapacity.MaximumContext, item.Context);
            Assert.True(item.RequiredBytes > item.ModelBytes);
            Assert.True(item.Recommendable);
        });
        var manual = Assert.Single(report.Models, m => m.Id == "nemotron-3.5-bolt-74b-a9b");
        Assert.True(manual.Standalone);
        Assert.False(manual.Recommendable);
        Assert.False(manual.Recommended);
    }

    [Fact]
    public void QualitySelectionConsidersAllPartsAndExcludesSlowCandidatesEvenWithAmpleRam()
    {
        var report = LocalModelCatalog.Read(Ram(256L << 30));
        Assert.Equal("qwen4-35b-a3b", report.RecommendedId);
        Assert.Equal("speed-gated-quality", report.RecommendationReason);
        var pick = Assert.Single(report.Models, m => m.Recommended);
        Assert.Equal(LocalCapacity.MaximumContext, pick.Context);
        Assert.Equal(LocalFitState.LikelyFits, pick.State);
        Assert.True(pick.RequiresAssembly);
        Assert.Equal(32036540704L + (1536L << 20) + 512L * 4 * 248320 + (30L * 4 << 20) +
            10 * 2560L * 131072 + 15L * 512 * 131072, pick.RequiredBytes);
        var slow = Assert.Single(report.Models, m => m.Id == "qwen3.8-27b");
        Assert.Equal(LocalFitState.LikelyFits, slow.State);
        Assert.False(slow.Recommended);
    }

    [Theory]
    [InlineData(0L, LocalFitState.TooLarge)]
    [InlineData(8L << 30, LocalFitState.TooLarge)]
    [InlineData(null, LocalFitState.Unknown)]
    [InlineData(-1L, LocalFitState.Unknown)]
    public void MissingOrInsufficientRamNeverRecommends(long? available, LocalFitState expected)
    {
        var report = LocalModelCatalog.Read(Ram(available));
        Assert.Null(report.RecommendedId);
        Assert.Null(report.RecommendationReason);
        Assert.DoesNotContain(report.Models, m => m.Recommended);
        Assert.All(report.Models, item => Assert.Equal(expected, item.State));
    }

    [Fact]
    public void BelowTheSpeedFloorThereIsNoAutomaticSelection()
    {
        var report = LocalModelCatalog.Read(Ram(24L << 30));
        Assert.Contains(report.Models, m => m.State == LocalFitState.LikelyFits);
        Assert.Null(report.RecommendedId);
        Assert.Null(report.RecommendationReason);
    }

    [Fact]
    public void LargestResidentRungUsesWholeTextWeightsAndDoesNotChargeVisionAssets()
    {
        const long fixedBytes = 22_663_387_424L + (1536L << 20) + 512L * 4 * 248320 + (30L * 4 << 20);
        foreach (int context in new[] { 65536, 98304, 131072 })
        {
            long cost = fixedBytes + 10L * 2048 * context;
            long available = (cost * 5 + 3) / 4;
            var exact = LocalModelCatalog.Read(Ram(available));
            var selected = Assert.Single(exact.Models, m => m.Recommended);
            Assert.Equal(context, selected.Context);
            Assert.Equal(cost, selected.RequiredBytes);
            var prior = LocalModelCatalog.Read(Ram(available - 1));
            if (context == 65536) Assert.Null(prior.RecommendedId);
            else Assert.True(Assert.Single(prior.Models, m => m.Recommended).Context < context);
        }
    }

    [Fact]
    public void AssemblyEstimatesIncludeAllInputsEvenForAMetadataOnlyFirstPart()
    {
        var report = LocalModelCatalog.Read(Ram(40L << 30));
        var flash = Assert.Single(report.Models, item => item.Id == "qwen3.8-flash-next");
        Assert.Equal(93_682_584_224L, flash.ModelBytes);
        Assert.Equal(3, flash.FileCount);
        Assert.Equal(LocalFitState.TooLarge, flash.State);
        Assert.False(flash.Recommended);
        Assert.Equal(93_682_584_224L + (1536L << 20) + 512L * 4 * 248320 + (36L * 4 << 20) +
            12L * 2048 * 65536 + 46L * 512 * 65536, flash.RequiredBytes);
        Assert.Equal("qwen3.6-35b-a3b", report.RecommendedId);
        Assert.False(Assert.Single(report.Models, item => item.Recommended).RequiresAssembly);
    }

    [Fact]
    public void SlidingLayersUseCappedWindowAndMeasuredWindowCompute()
    {
        var report = LocalModelCatalog.Read(Ram(256L << 30));
        var entry = Assert.Single(report.Models, item => item.Id == "inkling-2-mini");
        Assert.Equal(11_663_310_784L + (1536L << 20) + 512L * 4 * 201024 + 5060L * (8 * 131072 + 40 * 1024) +
            12L * 512 * 131072, entry.RequiredBytes);
    }
}
