using System.Net;
using System.Text.Json;
using Aiursoft.MarkToHtml.Entities;
using Aiursoft.MarkToHtml.Models.AgentViewModels;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.MarkToHtml.Tests.IntegrationTests;

[TestClass]
public class AgentControllerTests : TestBase
{
    private async Task<string> GetCsrfToken(string url = "/")
    {
        var response = await Http.GetAsync(url);
        var body = await response.Content.ReadAsStringAsync();
        var match = System.Text.RegularExpressions.Regex.Match(body,
            @"<input[^>]*name=""__RequestVerificationToken""[^>]*value=""([^""]+)""");
        return match.Success ? match.Groups[1].Value : string.Empty;
    }

    private async Task<HttpResponseMessage> PostJsonWithResponseAsync(string url, object data, string csrfUrl = "/")
    {
        var token = await GetCsrfToken(csrfUrl);
        var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Add("RequestVerificationToken", token);
        request.Content = JsonContent.Create(data);
        return await Http.SendAsync(request);
    }

    [TestMethod]
    public async Task TestAnonymousAccessRejectedAndNoWidgetMarkup()
    {
        // Anonymous home page must NOT render the floating AI assistant widget
        var homeResponse = await Http.GetAsync("/");
        homeResponse.EnsureSuccessStatusCode();
        var homeHtml = await homeResponse.Content.ReadAsStringAsync();
        Assert.IsFalse(homeHtml.Contains("doc-assistant-widget"),
            "Anonymous users must not see the floating AI assistant widget.");
        Assert.IsFalse(homeHtml.Contains("agent-widget.js"),
            "Anonymous users must not load agent-widget.js.");

        // Anonymous user should NOT be able to access agent endpoints
        var response = await PostJsonWithResponseAsync("/Agent/SendMessage", new SendMessageRequest
        {
            DocumentId = Guid.Empty,
            Message = "Hello"
        });
        Assert.IsTrue(
            response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Unauthorized,
            $"Expected redirect/unauthorized but got {response.StatusCode}");

        var listResponse = await Http.GetAsync("/Agent/Conversations");
        Assert.IsTrue(
            listResponse.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.Unauthorized,
            $"Expected redirect/unauthorized for /Agent/Conversations but got {listResponse.StatusCode}");
    }

    [TestMethod]
    public async Task TestSendMessageWithoutDocumentStartsWorkspaceReadOnlyConversation()
    {
        await RegisterAndLoginAsync();

        var response = await PostJsonWithResponseAsync("/Agent/SendMessage", new SendMessageRequest
        {
            DocumentId = Guid.Empty,
            Message = "Which documents do I have?"
        });
        response.EnsureSuccessStatusCode();
        var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        var conversationId = json.GetProperty("ConversationId").GetGuid();
        Assert.AreNotEqual(Guid.Empty, conversationId);
        Assert.IsFalse(json.GetProperty("CanEditDocument").GetBoolean());

        // Conversations endpoint should list the newly created conversation
        var listResponse = await Http.GetAsync("/Agent/Conversations");
        listResponse.EnsureSuccessStatusCode();
        var listBody = await listResponse.Content.ReadAsStringAsync();
        StringAssert.Contains(listBody, conversationId.ToString());

        // Delete endpoint should remove it cleanly
        var token = await GetCsrfToken();
        var delReq = new HttpRequestMessage(HttpMethod.Post, $"/Agent/Delete?conversationId={conversationId}");
        delReq.Headers.Add("RequestVerificationToken", token);
        var delResp = await Http.SendAsync(delReq);
        delResp.EnsureSuccessStatusCode();

        var statusAfterDelete = await Http.GetAsync($"/Agent/Status?conversationId={conversationId}");
        Assert.AreEqual(HttpStatusCode.NotFound, statusAfterDelete.StatusCode);
    }

    [TestMethod]
    public async Task TestSendMessageDocumentNotFound()
    {
        await RegisterAndLoginAsync();

        var response = await PostJsonWithResponseAsync("/Agent/SendMessage", new SendMessageRequest
        {
            DocumentId = Guid.NewGuid(),
            Message = "Test change request"
        });
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task TestSendMessagePermissionBoundariesForPrivateSharedAndEditableDocs()
    {
        var (ownerEmail, _) = await RegisterAndLoginAsync();

        // Seed three documents owned by User A: private, shared-readonly, shared-editable
        Guid privateDocId;
        Guid sharedReadOnlyId;
        Guid sharedEditableId;
        string ownerId;

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var owner = await db.Users.FirstAsync(u => u.Email == ownerEmail);
            ownerId = owner.Id;

            var privateDoc = new MarkdownDocument { Id = Guid.NewGuid(), Title = "Owner Private", Content = "Secret", UserId = ownerId };
            var roDoc = new MarkdownDocument { Id = Guid.NewGuid(), Title = "Shared RO", Content = "Read only content", UserId = ownerId };
            var editDoc = new MarkdownDocument { Id = Guid.NewGuid(), Title = "Shared Edit", Content = "Editable content", UserId = ownerId };
            db.MarkdownDocuments.AddRange(privateDoc, roDoc, editDoc);
            await db.SaveChangesAsync();
            privateDocId = privateDoc.Id;
            sharedReadOnlyId = roDoc.Id;
            sharedEditableId = editDoc.Id;
        }

        // Log out owner and register User B
        await PostForm("/Account/LogOff", new Dictionary<string, string>(), tokenUrl: "/Manage/Index");
        var (otherEmail, _) = await RegisterAndLoginAsync();

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var other = await db.Users.FirstAsync(u => u.Email == otherEmail);
            db.DocumentShares.AddRange(
                new DocumentShare { DocumentId = sharedReadOnlyId, SharedWithUserId = other.Id, Permission = SharePermission.ReadOnly },
                new DocumentShare { DocumentId = sharedEditableId, SharedWithUserId = other.Id, Permission = SharePermission.Editable });
            await db.SaveChangesAsync();
        }

        // 1. User B CANNOT open an agent conversation on User A's private doc
        var privateResp = await PostJsonWithResponseAsync("/Agent/SendMessage", new SendMessageRequest
        {
            DocumentId = privateDocId,
            Message = "Read this secret doc"
        });
        Assert.AreEqual(HttpStatusCode.Forbidden, privateResp.StatusCode);

        // 2. User B CAN open a read-only conversation on shared ReadOnly doc, with CanEditDocument = false
        var roResp = await PostJsonWithResponseAsync("/Agent/SendMessage", new SendMessageRequest
        {
            DocumentId = sharedReadOnlyId,
            Message = "Summarize this shared doc"
        });
        roResp.EnsureSuccessStatusCode();
        var roJson = JsonDocument.Parse(await roResp.Content.ReadAsStringAsync()).RootElement;
        var roConvId = roJson.GetProperty("ConversationId").GetGuid();
        Assert.IsFalse(roJson.GetProperty("CanEditDocument").GetBoolean());

        // Approving advice on a read-only conversation must be forbidden
        var token = await GetCsrfToken();
        var approveRoReq = new HttpRequestMessage(HttpMethod.Post,
            $"/Agent/ApproveAdvice?conversationId={roConvId}&adviceId={Guid.NewGuid()}");
        approveRoReq.Headers.Add("RequestVerificationToken", token);
        var approveRoResp = await Http.SendAsync(approveRoReq);
        Assert.AreEqual(HttpStatusCode.Forbidden, approveRoResp.StatusCode);

        // 3. User B CAN open an editable conversation on shared Editable doc, with CanEditDocument = true
        var editResp = await PostJsonWithResponseAsync("/Agent/SendMessage", new SendMessageRequest
        {
            DocumentId = sharedEditableId,
            Message = "Help polish this doc"
        });
        editResp.EnsureSuccessStatusCode();
        var editJson = JsonDocument.Parse(await editResp.Content.ReadAsStringAsync()).RootElement;
        Assert.IsTrue(editJson.GetProperty("CanEditDocument").GetBoolean());
    }

    [TestMethod]
    public async Task TestStatusConversationNotFound()
    {
        await RegisterAndLoginAsync();

        var response = await Http.GetAsync($"/Agent/Status?conversationId={Guid.NewGuid()}");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task TestCancelConversationNotFound()
    {
        await RegisterAndLoginAsync();

        var token = await GetCsrfToken();
        var request = new HttpRequestMessage(HttpMethod.Post,
            $"/Agent/Cancel?conversationId={Guid.NewGuid()}");
        request.Headers.Add("RequestVerificationToken", token);
        var response = await Http.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task TestApproveAdviceConversationNotFound()
    {
        await RegisterAndLoginAsync();

        var token = await GetCsrfToken();
        var request = new HttpRequestMessage(HttpMethod.Post,
            $"/Agent/ApproveAdvice?conversationId={Guid.NewGuid()}&adviceId={Guid.NewGuid()}");
        request.Headers.Add("RequestVerificationToken", token);
        var response = await Http.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task TestFloatingAssistantRendersSiteWideWithCorrectModes()
    {
        await RegisterAndLoginAsync();

        // 1. History page -> workspace read-only mode
        var historyResp = await Http.GetAsync("/Home/History");
        historyResp.EnsureSuccessStatusCode();
        var historyHtml = await historyResp.Content.ReadAsStringAsync();
        StringAssert.Contains(historyHtml, "doc-assistant-widget");
        StringAssert.Contains(historyHtml, "data-can-edit=\"false\"");
        StringAssert.Contains(historyHtml, "data-mode=\"workspace\"");
        StringAssert.Contains(historyHtml, "agent-widget.js");
        StringAssert.Contains(historyHtml, "agent-widget.css");

        // 2. Create a document via SaveNew -> Edit page renders editable mode
        var saveResponse = await PostForm("/Home/SaveNew", new Dictionary<string, string>
        {
            { "DocumentId", Guid.NewGuid().ToString() },
            { "Title", "Test Floating Assistant" },
            { "InputMarkdown", "# Hello World" }
        });
        Assert.AreEqual(HttpStatusCode.Found, saveResponse.StatusCode);

        var editLocation = saveResponse.Headers.Location?.OriginalString ?? "";
        Assert.IsTrue(editLocation.Contains("/Home/Edit/"),
            $"Expected redirect to Edit page, got {editLocation}");

        var editResponse = await Http.GetAsync(editLocation);
        editResponse.EnsureSuccessStatusCode();
        var editHtml = await editResponse.Content.ReadAsStringAsync();

        StringAssert.Contains(editHtml, "doc-assistant-widget");
        StringAssert.Contains(editHtml, "data-can-edit=\"true\"");
        StringAssert.Contains(editHtml, "data-mode=\"edit\"");
        StringAssert.Contains(editHtml, "doc-assistant-send");
        StringAssert.Contains(editHtml, "agent-widget.js");

        // 3. Shared/Public view page renders read-only document mode for authenticated user
        var docIdStr = editLocation.Split("/Home/Edit/")[1].Split('?')[0];
        var viewResponse = await Http.GetAsync($"/share/{docIdStr}");
        viewResponse.EnsureSuccessStatusCode();
        var viewHtml = await viewResponse.Content.ReadAsStringAsync();
        StringAssert.Contains(viewHtml, "doc-assistant-widget");
        StringAssert.Contains(viewHtml, "data-can-edit=\"false\"");
        StringAssert.Contains(viewHtml, "data-mode=\"readonly-doc\"");
    }

    [TestMethod]
    public async Task TestRejectAdviceConversationNotFound()
    {
        await RegisterAndLoginAsync();

        var token = await GetCsrfToken();
        var request = new HttpRequestMessage(HttpMethod.Post,
            $"/Agent/RejectAdvice?conversationId={Guid.NewGuid()}&adviceId={Guid.NewGuid()}");
        request.Headers.Add("RequestVerificationToken", token);
        var response = await Http.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}
