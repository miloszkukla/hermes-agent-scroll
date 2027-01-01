namespace Hermes.LocalModels.Tests;

public sealed class LocalCapacityProbeTests
{
    const string Linux = "MemTotal: 8388608 kB\nMemFree: 524288 kB\nMemAvailable: 5242880 kB";
    const long GiB = 1L << 30;

    static LocalHardware Read(string? meminfo, string? groups = null, Dictionary<string, string>? limits = null) =>
        LocalCapacity.LinuxMemory(path => path switch
        {
            "/proc/meminfo" => meminfo,
            "/proc/self/cgroup" => groups,
            _ => limits?.GetValueOrDefault(path)
        });

    [Fact]
    public void LinuxUsesReclaimableRamAndDistinguishesZeroFromAnAbsentReading()
    {
        var hardware = Read(Linux);
        Assert.False(string.IsNullOrWhiteSpace(hardware.Architecture));
        Assert.True(hardware.LogicalProcessors > 0);
        Assert.Equal(8 * GiB, hardware.TotalBytes);
        Assert.Equal(5 * GiB, hardware.AvailableBytes);
        Assert.Equal(4 * GiB, hardware.BudgetBytes);
        Assert.Equal(0, Read("MemTotal: 10 kB\nMemFree: 2 kB\nMemAvailable: 0 kB").BudgetBytes);
        var legacy = Read("MemTotal: 10 kB\nMemFree: 2 kB");
        Assert.Equal(2048, legacy.AvailableBytes);
        Assert.Equal(1638, legacy.BudgetBytes);
        Assert.Contains("MemFree", legacy.Source);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("MemAvailable: 1024 kB")]
    [InlineData("MemTotal: 10 kB")]
    [InlineData("MemTotal: 10 kB\nMemAvailable: 11 kB")]
    [InlineData("MemTotal: 10 kB\nMemAvailable: -1 kB\nMemFree: 2 kB")]
    [InlineData("MemTotal: 10 kB\nMemAvailable: 5 MB\nMemFree: 2 kB")]
    [InlineData("MemTotal: 10 kB\nMemAvailable: 1 kB\nMemAvailable: 2 kB")]
    [InlineData("MemTotal: 9223372036854775807 kB\nMemFree: 1 kB")]
    public void InvalidOrAmbiguousLinuxMeasurementsHaveNoBudget(string? sample) =>
        Assert.Null(Read(sample).BudgetBytes);

    [Fact]
    public void ParentCgroupCanHaveLessRoomThanTheLeaf()
    {
        var memory = Read(Linux, "0::/work/agent", new()
        {
            ["/sys/fs/cgroup/memory.max"] = "max",
            ["/sys/fs/cgroup/work/memory.max"] = "6442450944",
            ["/sys/fs/cgroup/work/memory.current"] = "5368709120",
            ["/sys/fs/cgroup/work/agent/memory.max"] = "4294967296",
            ["/sys/fs/cgroup/work/agent/memory.current"] = "2147483648"
        });
        Assert.Equal(4 * GiB, memory.TotalBytes);
        Assert.Equal(GiB, memory.AvailableBytes);
        Assert.Equal(GiB * 4 / 5, memory.BudgetBytes);
        Assert.Contains("cgroup", memory.Source);
    }

    [Fact]
    public void LegacyCgroupCanBeOutOfMemoryEvenWhenTheSystemIsNot()
    {
        var memory = Read(Linux, "2:cpu:/task\n1:memory,cpuacct:/task", new()
        {
            ["/sys/fs/cgroup/memory/memory.limit_in_bytes"] = "9223372036854771712",
            ["/sys/fs/cgroup/memory/task/memory.limit_in_bytes"] = "2147483648",
            ["/sys/fs/cgroup/memory/task/memory.usage_in_bytes"] = "2500000000"
        });
        Assert.Equal(2 * GiB, memory.TotalBytes);
        Assert.Equal(0, memory.AvailableBytes);
        Assert.Equal(0, memory.BudgetBytes);
    }

    [Theory]
    [InlineData("1000", null)]
    [InlineData("1000", "bogus")]
    [InlineData("-100", "50")]
    [InlineData("100", "-50")]
    public void UncertainContainerUsageCannotInheritTheLargerHostBudget(string cap, string? usage)
    {
        var paths = new Dictionary<string, string> { ["/sys/fs/cgroup/memory.max"] = cap };
        if (usage != null) paths["/sys/fs/cgroup/memory.current"] = usage;
        Assert.Null(Read(Linux, "0::/", paths).BudgetBytes);
    }

    [Fact]
    public void GroupNamesCannotDirectTheProbeOutsideItsSystemFiles()
    {
        var memory = LocalCapacity.LinuxMemory(path => path switch
        {
            "/proc/meminfo" => Linux,
            "/proc/self/cgroup" => "0::/../../private",
            _ => throw new InvalidOperationException("Unexpected file read.")
        });
        Assert.Null(memory.BudgetBytes);
    }

    [Fact]
    public void WindowsUsesTheLowerOfPhysicalAvailabilityAndCommitRoom()
    {
        Assert.Equal(4 * GiB, LocalCapacity.WindowsMemory(8 * GiB, 5 * GiB, null).BudgetBytes);
        Assert.Equal(4 * GiB, LocalCapacity.WindowsMemory(8 * GiB, 5 * GiB, 10 * GiB).BudgetBytes);
        Assert.Equal(GiB, LocalCapacity.WindowsMemory(8 * GiB, 5 * GiB, GiB).AvailableBytes);
        Assert.Equal(0, LocalCapacity.WindowsMemory(8 * GiB, 5 * GiB, 0).BudgetBytes);
        Assert.Null(LocalCapacity.WindowsMemory(5 * GiB, 6 * GiB, null).BudgetBytes);
        Assert.Null(LocalCapacity.WindowsMemory(ulong.MaxValue, 5 * GiB, null).BudgetBytes);
    }

    [Fact]
    public void TheReserveCannotOverflowOrAcceptInconsistentInput()
    {
        var hardware = new LocalHardware("Arm64", 4, long.MaxValue, long.MaxValue, "Fixture");
        Assert.Equal(7_378_697_629_483_820_645L, hardware.BudgetBytes);
        Assert.Null((hardware with { AvailableBytes = -1 }).BudgetBytes);
        Assert.Null((hardware with { TotalBytes = 8192 }).BudgetBytes);
        Assert.Null((hardware with { TotalBytes = null }).BudgetBytes);
    }
}
