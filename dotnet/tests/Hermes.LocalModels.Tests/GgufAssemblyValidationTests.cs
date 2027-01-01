using System.Buffers.Binary;
using static Hermes.LocalModels.Tests.GgufFixture;

namespace Hermes.LocalModels.Tests;

public sealed partial class GgufAssemblyTests
{
    private static void Reject(params byte[][] data)
    {
        var streams = data.Select(bytes => new MemoryStream(bytes, writable: false) { Position = 3 }).ToArray();
        try
        {
            Assert.Throws<InvalidDataException>(() => GgufAssembly.Read(streams, Token));
            Assert.All(streams, stream => Assert.Equal(3, stream.Position));
        }
        finally { foreach (var stream in streams) stream.Dispose(); }
    }

    [Theory]
    [InlineData("split.no")]
    [InlineData("split.count")]
    [InlineData("split.tensors.count")]
    public void EveryControlHasExactlyOneOccurrenceAndTheCanonicalTypeOnEveryPart(string key)
    {
        foreach (ushort number in new ushort[] { 0, 1 })
        {
            var fields = Controls(number).ToList();
            var field = fields.Single(f => f.Key == key);
            fields.Remove(field);
            if (number == 0) fields.Add(("general.architecture", "llama"));
            void Bad(params (string, object)[] mutations)
            {
                var bytes = Build([..fields, ..mutations], [new("other", 0, [16])]);
                if (number == 0) Reject(bytes, Next());
                else Reject(Primary(), bytes);
            }
            Bad();
            Bad(field, field);
            Bad((key, Convert.ToUInt32(field.Value)));
            Bad((key.ToUpperInvariant(), field.Value));
            Bad(field, ("split.shadow", 3));
        }
    }

    [Theory]
    [InlineData("adapter")]
    [InlineData("projector")]
    [InlineData("mtp_head")]
    public void NonModelRolesCannotBecomeStandaloneModels(string role) =>
        Reject(Build([("general.architecture", "llama"), ("general.type", role), ..Controls(0)]), Next());

    [Theory]
    [InlineData("mmproj-00001-of-00002.gguf", true)]
    [InlineData("chat.mmproj-q8-00001-of-00002.gguf", true)]
    [InlineData("MTP-00001-of-00002.gguf", true)]
    [InlineData("mtp_model-00001-of-00002.gguf", true)]
    [InlineData("promptpilot-00001-of-00002.gguf", false)]
    public void CompanionFilenamesAreRecognizableBeforeDroppingTheSplitSuffix(string leaf, bool companion) =>
        Assert.Equal(companion, GgufReader.IsCompanionName(leaf));

    [Fact]
    public void RejectsUnmatchedSetsAndSilentMetadataOverrides()
    {
        Reject(Next(), Primary());
        Reject(Primary(), Primary());
        Reject(Primary(), Build(Controls(1), [new("same", 0, [16])], version: 2));
        Reject(Primary(), Build(Controls(1, count: 3), [new("different", 0, [16])]));
        Reject(Primary(), Next(3));
        Reject(Primary(3), Next(3));
        Reject(Primary(1), Next(1));
        Reject(Primary(-1), Next(-1));
        Reject(Primary(131073), Next(131073));
        Reject(Primary(), Build(Controls(1), [], dataBytes: 0));
        Reject(Build(Controls(0)), Next());
        Reject(Primary(), Build([..Controls(1), ("general.architecture", "mamba")], [new("more", 0, [16])]));
        Reject(Primary(), Build([..Controls(1), ("general.name", "unreviewed")], [new("more", 0, [16])]));
        Reject(Primary(), Build(Controls(1), [new("outside.lora_a", 0, [16])]));
        Reject(Primary(), Build(Controls(1), [new("token_embd.weight", 0, [16])]));
    }

    [Fact]
    public void RefusesOffsetOverflowsBadRowsInvalidAlignmentAndTruncatedOrOverlappingTensors()
    {
        Reject(Primary(), Next()[..^1]);
        Reject(Primary(), [..Next(), 1]);
        Reject(Primary(), Build(Controls(1), [new("x", 0, [16], ulong.MaxValue)]));
        Reject(Primary(), Build(Controls(1), [new("x", 0, [1UL << 39, 1UL << 39])]));
        Reject(Primary(), Build(Controls(1), [new("x", 0, [1], 4)]));
        Reject(Primary(), Build(Controls(1), [new("x", 2, [16, 2])]));
        Reject(Primary(), Build(Controls(1), [new("x", uint.MaxValue, [1])]));
        Reject(Primary(3), Build(Controls(1, 3), [new("x", 0, [16]), new("y", 0, [8], 32)]));
        Reject(Build([("general.architecture", "llama"), ("general.alignment", 17), ..Controls(0)]), Next());
    }

    [Fact]
    public void EnforcesPartLimitsAndOrderBeforeReadingWeights()
    {
        Reject();
        Reject(Primary());
        Reject(Enumerable.Repeat(Primary(), GgufAssembly.MaxParts + 1).ToArray());
        using var single = new MemoryStream(Primary());
        Assert.Throws<InvalidDataException>(() => GgufAssembly.Read([single, single], Token));
        var bytes = Next();
        BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(8, 8), 131072);
        Reject(Primary(), bytes);
    }
}
