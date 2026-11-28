using System.Net;
using DocumentFlow.Application.Documents;
using DocumentFlow.Application.Workspace;
using DocumentFlow.Domain.Audit;
using DocumentFlow.Domain.Documents;
using DocumentFlow.Domain.Notifications;
using DocumentFlow.IntegrationTests.Infrastructure;

namespace DocumentFlow.IntegrationTests;

/// <summary>
/// Racing requests that change the same document. Both requests are held until each has loaded the
/// document, so they decide on the same state; the document's concurrency token (PostgreSQL
/// <c>xmin</c>) must let exactly one of them commit.
/// </summary>
[Collection(ApiCollection.Name)]
public sealed class ConcurrentDecisionTests(ApiFactory factory)
{
    [Fact]
    public async Task An_approver_approving_twice_at_once_records_one_decision()
    {
        var (owner, _) = await factory.CreateUserAsync("Owner");
        var (legal, legalUser) = await factory.CreateUserAsync("Legal");
        var (finance, financeUser) = await factory.CreateUserAsync("Finance");
        var document = await CreateAndSubmitAsync(owner, legalUser.Id, financeUser.Id);

        // Two tabs, one double click: the same approver sends the decision twice.
        var responses = await RaceAsync(
            () => legal.PostJsonAsync($"/api/documents/{document.Id}/approve", new DecisionRequest("Looks good")),
            () => legal.PostJsonAsync($"/api/documents/{document.Id}/approve", new DecisionRequest("Looks good")));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        var conflict = Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Conflict);
        Assert.Contains("changed by another request", await conflict.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // One step approved, the document moved on to the second approver exactly once.
        var detail = await (await owner.GetAsync($"/api/documents/{document.Id}")).ReadAsync<DocumentDetailDto>();
        Assert.Equal(DocumentStatus.InReview, detail.Status);
        Assert.Equal([StepStatus.Approved, StepStatus.Pending], detail.Steps.Select(s => s.Status));

        var activity = await (await owner.GetAsync($"/api/documents/{document.Id}/activity")).ReadAsync<List<ActivityDto>>();
        Assert.Single(activity, a => a.Action == AuditAction.StepApproved);

        var financeFeed = await (await finance.GetAsync("/api/notifications")).ReadAsync<NotificationFeed>();
        Assert.Single(financeFeed.Items, n => n.DocumentId == document.Id && n.Type == NotificationType.ApprovalRequested);
    }

    [Fact]
    public async Task Approving_while_the_owner_withdraws_lets_exactly_one_win()
    {
        var (owner, _) = await factory.CreateUserAsync("Owner");
        var (legal, legalUser) = await factory.CreateUserAsync("Legal");
        var document = await CreateAndSubmitAsync(owner, legalUser.Id);

        var responses = await RaceAsync(
            () => legal.PostJsonAsync($"/api/documents/{document.Id}/approve", new DecisionRequest(null)),
            () => owner.PostAsync($"/api/documents/{document.Id}/withdraw", null));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Conflict);

        var detail = await (await owner.GetAsync($"/api/documents/{document.Id}")).ReadAsync<DocumentDetailDto>();
        var activity = (await (await owner.GetAsync($"/api/documents/{document.Id}/activity")).ReadAsync<List<ActivityDto>>())
            .Select(a => a.Action)
            .ToList();

        if (responses[0].StatusCode == HttpStatusCode.OK)
        {
            Assert.Equal(DocumentStatus.Approved, detail.Status);
            Assert.Contains(AuditAction.Approved, activity);
            Assert.DoesNotContain(AuditAction.Withdrawn, activity);
        }
        else
        {
            Assert.Equal(DocumentStatus.Draft, detail.Status);
            Assert.Empty(detail.Steps);
            Assert.Contains(AuditAction.Withdrawn, activity);
            Assert.DoesNotContain(AuditAction.StepApproved, activity);
        }
    }

    /// <summary>Starts both requests and holds each at the document load until the other has reached it too.</summary>
    private async Task<HttpResponseMessage[]> RaceAsync(params Func<Task<HttpResponseMessage>>[] requests)
    {
        factory.QueryGate.Arm(DocumentQueryTags.LoadDocument, requests.Length, TimeSpan.FromSeconds(5));
        try
        {
            var responses = await Task.WhenAll(requests.Select(request => Task.Run(request)));
            Assert.True(factory.QueryGate.Arrivals >= requests.Length, "Both requests should have loaded the document before either saved.");
            return responses;
        }
        finally
        {
            factory.QueryGate.Disarm();
        }
    }

    private static async Task<DocumentDetailDto> CreateAndSubmitAsync(HttpClient owner, params Guid[] approverIds)
    {
        var document = await (await owner.PostAsync("/api/documents", ApiFactory.DocumentForm("Master services agreement"))).ReadAsync<DocumentDetailDto>();
        return await (await owner.PostJsonAsync($"/api/documents/{document.Id}/submit", new SubmitRequest(approverIds))).ReadAsync<DocumentDetailDto>();
    }
}
