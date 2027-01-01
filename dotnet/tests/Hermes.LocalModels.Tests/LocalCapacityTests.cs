namespace Hermes.LocalModels.Tests;

public sealed class LocalCapacityTests
{
    const long MiB = 1L << 20;
    const long GiB = 1L << 30;
    static readonly LocalHardware Room = new("X64", 8, 32 * GiB, 16 * GiB, "Fixture");
    static readonly GgufHeader Dense = new()
    {
        Architecture = "llama", FileBytes = GiB, TensorBytes = GiB - 1024, ContextLength = 131_072,
        BlockCount = 1, Layers = [new(8, 128, 64, false)], VocabularySize = 32_768
    };

    [Fact]
    public void SyntheticGgufFeedsItsTrainedLimitAndDerivedDimensionsIntoTheEstimate()
    {
        using var stream = new MemoryStream(GgufFixture.Model());
        var header = GgufReader.Read(stream, "tiny.gguf", TestContext.Current.CancellationToken);
        var proposed = LocalCapacity.Estimate(header, Room);
        Assert.Equal(LocalFitState.UnsupportedContext, proposed.State);
        Assert.Equal(4096, proposed.SuggestedContext);
        var fit = LocalCapacity.Estimate(header, Room, 4096);
        Assert.Equal(LocalFitState.LikelyFits, fit.State);
        Assert.Equal(stream.Length, fit.WeightsBytes);
        Assert.Equal(4L * 2 * (64 + 64) * 2 * 4096, fit.CacheBytes);
    }

    [Fact]
    public void FullFileAndProjectorAreResidentAndQuantizedWeightsStillUseF16Cache()
    {
        var estimate = LocalCapacity.Estimate(Dense with { FileType = 7 }, Room, projectorBytes: 512 * MiB);
        Assert.Equal(LocalFitState.LikelyFits, estimate.State);
        Assert.Equal(8192, estimate.Context);
        Assert.Equal(8192, estimate.SuggestedContext);
        Assert.Equal(1536 * MiB, estimate.WeightsBytes);
        Assert.Equal(2L * 8 * (128 + 64) * 8192, estimate.CacheBytes);
        Assert.Equal(1536 * MiB + 512 * 32_768 * 4, estimate.OverheadBytes);
        Assert.Equal(3160 * MiB, estimate.RequiredBytes);
        Assert.Equal(estimate.CacheBytes * 2, LocalCapacity.Estimate(Dense, Room, 16_384).CacheBytes);
        Assert.Throws<ArgumentOutOfRangeException>(() => LocalCapacity.Estimate(Dense, Room, projectorBytes: -1));
    }

    [Fact]
    public void MixedLayersChargeRepeatsAndOnlyCapExplicitSlidingWindows()
    {
        var mixed = Dense with
        {
            BlockCount = 3, SlidingWindow = 1024,
            Layers = [new(2, 64, 32, false), new(8, 96, 32, true), new(0, 0, 0, false), new(2, 64, 32, false)]
        };
        var at4K = LocalCapacity.Estimate(mixed, Room, 4096);
        var at8K = LocalCapacity.Estimate(mixed, Room);
        Assert.Equal(768L * 4096 + 2048L * 1024 + 4 * MiB, at4K.CacheBytes);
        Assert.Equal(768L * 4096, at8K.CacheBytes - at4K.CacheBytes);
        Assert.Equal(60 * MiB, LocalCapacity.Estimate(mixed with { RecurrentStateBytes = 64 * MiB }, Room).CacheBytes - at8K.CacheBytes);
        var uncapped = LocalCapacity.Estimate(mixed with { SlidingWindow = null }, Room);
        Assert.Equal(2048L * (8192 - 1024), uncapped.CacheBytes - at8K.CacheBytes);
    }

    [Fact]
    public void VocabularyAndArchitectureBuffersAreAccountedFor()
    {
        var missing = LocalCapacity.Estimate(Dense with { VocabularySize = null }, Room);
        Assert.Equal(2 * GiB, missing.OverheadBytes);
        Assert.Contains("262,144", missing.Detail);
        var qsa = LocalCapacity.Estimate(Dense with { Architecture = "qwen4exp" }, Room);
        Assert.Equal(46L * 512 * 8192, qsa.OverheadBytes - LocalCapacity.Estimate(Dense, Room).OverheadBytes);
    }

    [Fact]
    public void OneByteOverTheLiveBudgetCanRequireASmallerWindowOrNoRecommendation()
    {
        var hardware = Room with { AvailableBytes = 5 * GiB };
        Assert.Equal(4 * GiB, hardware.BudgetBytes);
        var sized = Dense with { FileBytes = 4 * GiB - 1624 * MiB };
        var exact = LocalCapacity.Estimate(sized, hardware);
        Assert.Equal(exact.BudgetBytes, exact.RequiredBytes);
        Assert.Equal(LocalFitState.LikelyFits, exact.State);
        var smaller = LocalCapacity.Estimate(sized with { FileBytes = sized.FileBytes + 1 }, hardware);
        Assert.Equal(LocalFitState.TooLarge, smaller.State);
        Assert.Equal(8192, smaller.Context);
        Assert.Equal(4096, smaller.SuggestedContext);
        var large = LocalCapacity.Estimate(sized with { FileBytes = sized.FileBytes + 12 * MiB + 1 }, hardware);
        Assert.Equal(LocalFitState.TooLarge, large.State);
        Assert.Null(large.SuggestedContext);
    }

    [Theory]
    [InlineData(0, 65_536, 4096)]
    [InlineData(4095, 65_536, 4096)]
    [InlineData(4096, 2048, null)]
    [InlineData(8192, 4096, 4096)]
    [InlineData(131_073, 262_144, 8192)]
    public void UnsupportedContextsNeverSilentlyChangeTheRequestedWindow(int request, int trained, int? suggested)
    {
        var fit = LocalCapacity.Estimate(Dense with { ContextLength = trained }, Room, request);
        Assert.Equal(LocalFitState.UnsupportedContext, fit.State);
        Assert.Equal(request, fit.Context);
        Assert.Equal(suggested, fit.SuggestedContext);
        Assert.Null(fit.RequiredBytes);
    }

    [Fact]
    public void MissingMetadataCannotIssueAPositiveFitOrHideAnAlreadyExcessiveCost()
    {
        var incomplete = Dense with { Layers = [] };
        var unknown = LocalCapacity.Estimate(incomplete, Room);
        Assert.Equal(LocalFitState.Unknown, unknown.State);
        Assert.Null(unknown.RequiredBytes);
        Assert.Null(unknown.SuggestedContext);
        var tooLarge = LocalCapacity.Estimate(incomplete with { FileBytes = 20 * GiB }, Room);
        Assert.Equal(LocalFitState.TooLarge, tooLarge.State);
        Assert.Null(tooLarge.SuggestedContext);
        var constrained = Room with { AvailableBytes = 3200 * MiB };
        Assert.Equal(LocalFitState.TooLarge, LocalCapacity.Estimate(incomplete, constrained).State);
        Assert.Equal(LocalFitState.Unknown, LocalCapacity.Estimate(incomplete with { VocabularySize = null }, constrained).State);
        var noContext = LocalCapacity.Estimate(Dense with { ContextLength = null }, Room);
        Assert.Equal(LocalFitState.Unknown, noContext.State);
        Assert.NotNull(noContext.RequiredBytes);
        Assert.Null(noContext.SuggestedContext);
        var noBudget = LocalCapacity.Estimate(Dense, Room with { AvailableBytes = null });
        Assert.Equal(LocalFitState.Unknown, noBudget.State);
        Assert.NotNull(noBudget.RequiredBytes);
        Assert.Null(noBudget.SuggestedContext);
        var exhausted = LocalCapacity.Estimate(Dense, Room with { AvailableBytes = 0 });
        Assert.Equal(LocalFitState.TooLarge, exhausted.State);
        Assert.Null(exhausted.SuggestedContext);
    }

    [Fact]
    public void AuxiliaryFilesAndIncompleteOrInvalidShapesAreNeverSizedAsPrimaryModels()
    {
        GgufHeader[] invalid =
        [
            Dense with { Role = GgufRole.Adapter }, Dense with { Role = GgufRole.MtpHead },
            Dense with { Role = GgufRole.Projector }, Dense with { FileBytes = 0 },
            Dense with { TensorBytes = 2 * GiB }, Dense with { Layers = [new(1, 0, 128, false)] },
            Dense with { Layers = [new(-1, 128, 128, false)] }, Dense with { BlockCount = 2 },
            Dense with { RecurrentStateBytes = -1 }
        ];
        foreach (var header in invalid)
        {
            var estimate = LocalCapacity.Estimate(header, Room);
            Assert.Equal(LocalFitState.Unknown, estimate.State);
            Assert.Null(estimate.SuggestedContext);
        }
    }

    [Fact]
    public void ProductsOutsideInt64NeverWrapIntoAnAffordableCandidate()
    {
        var extreme = Dense with
        {
            BlockCount = 256,
            Layers = Enumerable.Repeat(new GgufLayer(65_536, 1 << 20, 1 << 20, false), 256).ToArray()
        };
        var fit = LocalCapacity.Estimate(extreme, Room, 131_072);
        Assert.Equal(LocalFitState.TooLarge, fit.State);
        Assert.Null(fit.RequiredBytes);
        Assert.Null(fit.SuggestedContext);
        var sum = LocalCapacity.Estimate(Dense, Room, projectorBytes: long.MaxValue);
        Assert.Equal(LocalFitState.TooLarge, sum.State);
        Assert.Null(sum.RequiredBytes);
    }
}
