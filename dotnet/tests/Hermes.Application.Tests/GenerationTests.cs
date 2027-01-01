using Hermes.Core;
using Hermes.Images;

namespace Hermes.Application.Tests;

public sealed partial class AgentHostTests
{
    [Fact]
    public async Task ImageGenerationRequiresAnExplicitRouteAndInteractivePermissionForEachPrompt()
    {
        var route = new ImageOptions("http://127.0.0.1:1/v1", "fixture", "HERMES_FAKE_IMAGE_TOKEN");
        async Task<string[]> Offered(AccessMode access = AccessMode.Ask, bool unattended = false, bool workspaceOnly = false)
        {
            await _host.SendAsync(_host.CreateChat().Id, "List tools", new(Approve: Allow), cancellationToken: Token,
                accessOverride: access, unattended: unattended, workspaceOnly: workspaceOnly);
            return _provider.Requests.Last().Tools;
        }

        Assert.DoesNotContain("image_generate", await Offered());
        _host.Configure(_host.Settings with { Images = route });
        Assert.Equal(route, _profile.Load().Images);
        Assert.DoesNotContain("image_generate", await Offered(AccessMode.ReadOnly));
        Assert.DoesNotContain("image_generate", await Offered(AccessMode.Chat));
        Assert.DoesNotContain("image_generate", await Offered(unattended: true));
        Assert.DoesNotContain("image_generate", await Offered(workspaceOnly: true));
        Assert.Contains("image_generate", await Offered());
        _host.Configure(_host.Settings with { DisabledToolsets = Toolset.Images });
        Assert.DoesNotContain("image_generate", await Offered());
        _host.Configure(_host.Settings with { DisabledToolsets = Toolset.None });

        RequestTool("image_generate", """{"prompt":"A cabin in snow","aspect_ratio":"portrait"}""");
        var approvals = new List<ApprovalRequest>();
        var id = _host.CreateChat().Id;
        await _host.SendAsync(id, "Propose a picture", new(Approve: (request, _) =>
        {
            approvals.Add(request);
            return Task.FromResult(false);
        }), cancellationToken: Token);
        var request = Assert.Single(approvals);
        Assert.Equal("image_generate", request.ToolName);
        Assert.Contains("A cabin in snow", request.Details);
        Assert.Contains(route.BaseUrl, request.Details);
        Assert.Contains(route.Model, request.Details);
        Assert.Contains("portrait", request.Details);
        Assert.True(_host.Store.Messages(id)[^2].IsError);
        Assert.Empty(_host.Images.List());
    }
}
