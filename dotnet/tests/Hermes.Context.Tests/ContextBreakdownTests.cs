using System.Text.Json;
using Hermes.Core;

namespace Hermes.Context.Tests;

public sealed class ContextBreakdownTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private const string SkillHeader = "Available skills. Load a matching guide with skill_view before applying it.";

    [Fact]
    public void FullEstimateAgreesWithCompressionAndSeparatesNestedCosts()
    {
        ChatMessage[] messages =
        [
            new("system", "初めまして😀\r\n\r\n# Project Context\r\nprivate-rules\nWorking directory: /private-project\n" +
                "# Skills\n\n" + SkillHeader + "\n- private-skill — private-description\n# Memory\nprivate-note"),
            new("user", "private-message", Attachments: [new("private-photo", "image/png", "private-bytes")]),
            new("assistant", "private-reply", [new("private-id", "private-tool", "private-args")], Reasoning: "private-reason"),
            new("tool", "private-output", ToolCallId: "private-id", ToolName: "private-tool",
                Attachments: [new("private-note", "text/plain", "YWJjZA==")]),
            new("user", "private-summary", Sequence: 9),
            new("private-role", "private-text")
        ];
        ToolDefinition[] tools =
        [
            new("private-tool", "private-description", "private-schema"),
            new("mcp__private-name", "private-peer", "{}"),
            new("delegate_task", "private-instructions", "{}")
        ];
        var report = ContextEstimator.Measure(messages, tools, 64_000, 4_096, new HashSet<long> { 9 }, Token);
        var total = ContextCompressor.EstimateTokens(messages) + ContextCompressor.EstimateTools(tools);
        Assert.Equal(total, report.ContextUsed);
        Assert.Equal(total, report.EstimatedTotal);
        Assert.Equal(total, report.Categories.Sum(row => row.Tokens));
        Assert.Equal(59_904 - total, report.Headroom);
        Assert.Equal(50_918, report.Threshold);
        Assert.Equal(4_096, report.OutputReserve);
        Assert.Equal(59_904, report.InputWindow);
        Assert.Equal(64_000, report.ContextMax);
        Assert.Equal(Math.Round(100.0 * total / 64_000, 1), report.ContextPercent);
        Assert.Equal(ContextCompressor.EstimateTools(tools), report.ToolTokens);
        Assert.Equal(3, report.ToolCount);
        Assert.Equal(1, report.Compressions);
        Assert.Equal(8, report.Categories.Count);
        Assert.All(report.Categories, row => Assert.Equal(row, ContextBreakdown.Category(row.Id, row.Tokens)));
        Assert.Equal(report.ToolTokens, report.Categories
            .Where(c => c.Id is "tool_definitions" or "subagent_definitions" or "mcp").Sum(c => c.Tokens));
        Assert.Equal(report.Categories.Single(row => row.Id == "conversation").Tokens, report.Messages.Sum(row => row.Tokens));
        Assert.Equal(8, report.Messages.Count);
        Assert.Equal(1_502, report.Messages.Single(row => row.Id == "attachments").Tokens);
        Assert.Equal(ContextCompressor.EstimateTokens([messages[4]]), report.Messages.Single(row => row.Id == "summaries").Tokens);
        Assert.Equal("Skill 1", Assert.Single(report.Skills).Label);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(report), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PromptAndIndexDetectionUseNativeHeadingsOnly()
    {
        var divider = new string('═', 46);
        var prompt = SystemPromptBuilder.Build(null, skills:
            $"{divider}\nMEMORY (your personal notes) [10%]\n{divider}\nPrivate note\n" +
            $"{divider}\nUSER PROFILE (who the user is) [30%]\n{divider}\n- unsafe — arbitrary\n" +
            $"{SkillHeader}\n- private — description");
        ChatMessage[] messages = [new("system", prompt), new("user", $"{SkillHeader}\n- unsafe — user message")];
        var report = ContextEstimator.Measure(messages, [], token: Token);
        Assert.True(report.Categories.Single(row => row.Id == "memory").Tokens > 10);
        Assert.True(report.Categories.Single(row => row.Id == "skills").Tokens > Assert.Single(report.Skills).Tokens);
        Assert.Equal(ContextCompressor.EstimateTokens(messages), report.ContextUsed);
        Assert.Equal("user", Assert.Single(report.Messages).Id);
        Assert.False(report.ThresholdReached);
        Assert.False(report.OverBudget);
    }

    [Fact]
    public void MemoryOnlyPromptDoesNotChargeTheSkillIndex()
    {
        var divider = new string('═', 46);
        var prompt = SystemPromptBuilder.Build(null, skills:
            $"{divider}\nMEMORY (your personal notes) [10%]\n{divider}\nPrivate note");
        var report = ContextEstimator.Measure([new("system", prompt)], [], token: Token);
        Assert.Empty(report.Skills);
        Assert.DoesNotContain(report.Categories, row => row.Id == "skills");
        Assert.Contains(report.Categories, row => row.Id == "memory");
    }

    [Fact]
    public void SkillRowsStayBoundedForAnImportedPromptWithManyNames()
    {
        var prompt = SkillHeader + "\n" + string.Concat(Enumerable.Repeat("- private-name — description\n", 8_000));
        var report = ContextEstimator.Measure([new("developer", prompt)], [], token: Token);
        Assert.Equal(129, report.Skills.Count);
        Assert.Equal("additional_skills", report.Skills[^1].Id);
        Assert.True(report.Skills[^1].Tokens > report.Skills[0].Tokens);
        Assert.True(report.Skills.Sum(row => row.Tokens) <= report.Categories.Single(row => row.Id == "skills").Tokens);
        Assert.DoesNotContain("private-name", JsonSerializer.Serialize(report));
    }

    [Theory]
    [InlineData(84, false, false, 16)]
    [InlineData(85, true, false, 15)]
    [InlineData(100, true, false, 0)]
    [InlineData(101, true, true, 0)]
    [InlineData(151, true, true, 0)]
    public void ThresholdAndOverflowAgreeWithEffectiveInputWindow(int cost, bool reached, bool overflow, int headroom)
    {
        var report = ContextEstimator.Measure([new("assistant", new string('x', 4 * (cost - 10)))], [], 150, 50, token: Token);
        Assert.Equal(85, report.Threshold);
        Assert.Equal(reached, report.ThresholdReached);
        Assert.Equal(overflow, report.OverBudget);
        Assert.Equal(headroom, report.Headroom);
        Assert.Equal(cost, report.ContextUsed);
        Assert.Equal(Math.Round(100.0 * cost / 150, 1), report.ContextPercent);
    }

    [Theory]
    [InlineData(0, 0, 256000)]
    [InlineData(0, 300000, 256000)]
    [InlineData(12000, 12000, 12000)]
    public void EmptyInputUsesEffectivePolicyWithoutPhantomRows(int window, int reserve, int input)
    {
        var report = ContextEstimator.Measure([], [], window, reserve, token: Token);
        Assert.Equal(input, report.InputWindow);
        Assert.Equal(0, report.OutputReserve);
        Assert.Equal(input, report.Headroom);
        Assert.Empty(report.Categories);
        Assert.Empty(report.Messages);
        Assert.Empty(report.Skills);
        Assert.Equal(0, report.EstimatedTotal);
        Assert.True(report.ContextEstimated);
        Assert.True(report.HasBudgetDetails);
        Assert.Equal("local_estimate", report.ContextSource);
    }

    [Fact]
    public void UnknownPeerCategoriesAreNeverDisplayed()
    {
        Assert.Null(ContextBreakdown.Category("private-data", 100));
        Assert.Null(ContextBreakdown.Category("TOOL_DEFINITIONS", 100));
        Assert.Null(ContextBreakdown.Category("conversation\n", 100));
    }

    [Fact]
    public void CancelledEstimateDoesNotInspectInput()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        Assert.Throws<OperationCanceledException>(() => ContextEstimator.Measure([], [], token: cancelled.Token));
    }
}
