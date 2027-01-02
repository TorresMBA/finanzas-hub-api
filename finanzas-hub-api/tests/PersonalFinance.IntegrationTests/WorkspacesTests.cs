using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PersonalFinance.BuildingBlocks.Application.Abstractions;
using PersonalFinance.Infrastructure.Email;
using PersonalFinance.Infrastructure.Persistence;
using PersonalFinance.Infrastructure.Platform;
using PersonalFinance.IntegrationTests.Support;

namespace PersonalFinance.IntegrationTests;

/// <summary>Workspaces, members, roles and invitations, with real accounts and the real membership check.</summary>
[Collection(ApiCollection.Name)]
public class WorkspacesTests(ApiFixture api)
{
    [Fact]
    public async Task Brian_sets_up_his_workspace_and_invites_Juan_who_joins_as_a_member_and_cannot_invite()
    {
        var brian = await api.RegisterWithActiveWorkspaceAsync("Brian");
        var workspaceId = brian.PersonalWorkspaceId;
        var juanEmail = Accounts.NewEmail("juan");
        var token = await api.InviteAsync(brian, workspaceId, juanEmail);

        var juan = await api.RegisterAsync("Juan", invitationToken: token, email: juanEmail);

        // Juan belongs to two workspaces: his own and Brian's, and opens on the one he was invited to.
        var juansWorkspaces = (await juan.Client.GetFromJsonAsync<JsonElement>("/api/v1/me/workspaces")).EnumerateArray().ToList();
        Assert.Equal(2, juansWorkspaces.Count);
        Assert.Contains(juansWorkspaces, workspace => workspace.GetProperty("id").GetGuid() == workspaceId && workspace.GetProperty("role").GetString() == "member");
        var me = await juan.Client.GetFromJsonAsync<JsonElement>("/api/v1/me");
        Assert.Equal(workspaceId, me.GetProperty("preferences").GetProperty("defaultWorkspaceId").GetGuid());

        var members = (await brian.Client.GetFromJsonAsync<JsonElement>($"/api/v1/workspaces/{workspaceId}/members")).EnumerateArray().ToList();
        Assert.Equal(["Brian", "Juan"], members.Select(member => member.GetProperty("displayName").GetString()));
        Assert.Equal(["owner", "member"], members.Select(member => member.GetProperty("role").GetString()));

        var invite = await juan.Client.PostAsJsonAsync($"/api/v1/workspaces/{workspaceId}/invitations", new { email = Accounts.NewEmail(), role = "member" });
        var rename = await juan.Client.PatchAsJsonAsync($"/api/v1/workspaces/{workspaceId}", new { name = "De Juan", timeZone = "America/Lima" });
        var listInvitations = await juan.Client.GetAsync($"/api/v1/workspaces/{workspaceId}/invitations");
        Assert.Equal(HttpStatusCode.Forbidden, invite.StatusCode);
        Assert.Equal("workspace.insufficient_role", await Accounts.CodeOfAsync(invite));
        Assert.Equal(HttpStatusCode.Forbidden, rename.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, listInvitations.StatusCode);

        var joined = await api.ExecuteAsync(services => services.GetRequiredService<AppDbContext>().AuditLog.AsNoTracking()
            .SingleAsync(entry => entry.Action == "workspaces.member.joined" && entry.ResourceId == juan.UserId));
        Assert.Equal(workspaceId, joined.WorkspaceId);
    }

    [Fact]
    public async Task Onboarding_happens_once_and_only_with_a_supported_currency()
    {
        var brian = await api.RegisterAsync("Brian");
        var url = $"/api/v1/workspaces/{brian.PersonalWorkspaceId}/onboarding/complete";

        var unsupported = await brian.Client.PostAsJsonAsync(url, new { baseCurrency = "XXX", timeZone = "America/Lima" });
        var completed = await brian.Client.PostAsJsonAsync(url, new { baseCurrency = "PEN", timeZone = "America/Lima" });
        var again = await brian.Client.PostAsJsonAsync(url, new { baseCurrency = "USD", timeZone = "America/Lima" });

        Assert.Equal(HttpStatusCode.BadRequest, unsupported.StatusCode);
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        var workspace = await completed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("active", workspace.GetProperty("status").GetString());
        Assert.Equal("PEN", workspace.GetProperty("baseCurrency").GetString());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, again.StatusCode);
        Assert.Equal("workspaces.onboarding_already_completed", await Accounts.CodeOfAsync(again));
    }

    [Fact]
    public async Task Someone_who_is_not_a_member_cannot_tell_that_the_workspace_exists()
    {
        var brian = await api.RegisterWithActiveWorkspaceAsync("Brian");
        var pedro = await api.RegisterAsync("Pedro");

        foreach (var path in new[] { "", "/members", "/invitations" })
        {
            var response = await pedro.Client.GetAsync($"/api/v1/workspaces/{brian.PersonalWorkspaceId}{path}");
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("workspace.not_found", await Accounts.CodeOfAsync(response));
        }
    }

    [Fact]
    public async Task An_existing_user_accepts_the_invitation_only_if_it_was_sent_to_their_email_and_only_once()
    {
        var brian = await api.RegisterWithActiveWorkspaceAsync("Brian");
        var juan = await api.RegisterAsync("Juan");
        var pedro = await api.RegisterAsync("Pedro");
        // Whoever invites gets the link in the answer, to hand it over when the email does not arrive. The list never repeats it.
        var invitations = $"/api/v1/workspaces/{brian.PersonalWorkspaceId}/invitations";
        var invited = await brian.Client.PostAsJsonAsync(invitations, new { email = juan.Email, role = "member" });
        Assert.Equal(HttpStatusCode.Created, invited.StatusCode);
        var link = (await invited.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("acceptLink").GetString()!;
        var token = link[(link.LastIndexOf('/') + 1)..];
        Assert.Contains("/invite/", link);
        Assert.Equal(JsonValueKind.Null, Assert.Single((await brian.Client.GetFromJsonAsync<JsonElement>(invitations)).EnumerateArray()).GetProperty("acceptLink").ValueKind);

        var preview = await api.AnonymousClient().GetFromJsonAsync<JsonElement>($"/api/v1/invitations/{token}");
        Assert.Equal("Personal", preview.GetProperty("workspaceName").GetString());
        Assert.Equal("Brian", preview.GetProperty("invitedBy").GetString());
        Assert.True(preview.GetProperty("available").GetBoolean());

        var byPedro = await pedro.Client.PostAsync($"/api/v1/invitations/{token}/accept", null);
        var byJuan = await juan.Client.PostAsync($"/api/v1/invitations/{token}/accept", null);
        var again = await juan.Client.PostAsync($"/api/v1/invitations/{token}/accept", null);

        Assert.Equal(HttpStatusCode.Forbidden, byPedro.StatusCode);
        Assert.Equal("workspaces.invitation.other_recipient", await Accounts.CodeOfAsync(byPedro));
        Assert.Equal(HttpStatusCode.OK, byJuan.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, again.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await juan.Client.GetAsync($"/api/v1/workspaces/{brian.PersonalWorkspaceId}")).StatusCode);

        // Juan now has two workspaces called "Personal": the list says whose each one is, so he can tell them apart.
        var mine = (await juan.Client.GetFromJsonAsync<JsonElement>("/api/v1/me/workspaces")).EnumerateArray()
            .ToDictionary(workspace => workspace.GetProperty("id").GetGuid(), workspace => workspace.GetProperty("ownerName").GetString());
        Assert.Equal(("Brian", "Juan"), (mine[brian.PersonalWorkspaceId], mine[juan.PersonalWorkspaceId]));
        Assert.Equal(HttpStatusCode.NotFound, (await pedro.Client.GetAsync($"/api/v1/workspaces/{brian.PersonalWorkspaceId}")).StatusCode);
        Assert.False((await api.AnonymousClient().GetFromJsonAsync<JsonElement>($"/api/v1/invitations/{token}")).GetProperty("available").GetBoolean());
    }

    [Fact]
    public async Task Accepting_an_invitation_needs_a_session_and_an_unknown_link_is_not_found()
    {
        var anonymous = await api.BrowserClient().PostAsync("/api/v1/invitations/whatever/accept", null);
        var unknown = await api.AnonymousClient().GetAsync("/api/v1/invitations/no-such-token");

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task A_revoked_invitation_disappears_from_the_list_and_stops_working()
    {
        var brian = await api.RegisterWithActiveWorkspaceAsync("Brian");
        var juan = await api.RegisterAsync("Juan");
        var workspace = $"/api/v1/workspaces/{brian.PersonalWorkspaceId}";
        var token = await api.InviteAsync(brian, brian.PersonalWorkspaceId, juan.Email);
        var invitation = Assert.Single((await brian.Client.GetFromJsonAsync<JsonElement>($"{workspace}/invitations")).EnumerateArray());

        var revoked = await brian.Client.DeleteAsync($"{workspace}/invitations/{invitation.GetProperty("id").GetGuid()}");

        Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);
        Assert.Empty((await brian.Client.GetFromJsonAsync<JsonElement>($"{workspace}/invitations")).EnumerateArray());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await juan.Client.PostAsync($"/api/v1/invitations/{token}/accept", null)).StatusCode);
    }

    [Fact]
    public async Task An_email_is_not_invited_twice_a_member_is_not_invited_at_all_and_nobody_is_invited_as_owner()
    {
        var brian = await api.RegisterWithActiveWorkspaceAsync("Brian");
        var invitations = $"/api/v1/workspaces/{brian.PersonalWorkspaceId}/invitations";
        var email = Accounts.NewEmail("juan");
        await api.InviteAsync(brian, brian.PersonalWorkspaceId, email);

        var duplicate = await brian.Client.PostAsJsonAsync(invitations, new { email = email.ToUpperInvariant(), role = "member" });
        var alreadyMember = await brian.Client.PostAsJsonAsync(invitations, new { email = brian.Email, role = "member" });
        var asOwner = await brian.Client.PostAsJsonAsync(invitations, new { email = Accounts.NewEmail(), role = "owner" });

        Assert.Equal("workspaces.invitation.already_pending", await Accounts.CodeOfAsync(duplicate));
        Assert.Equal("workspaces.already_member", await Accounts.CodeOfAsync(alreadyMember));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, asOwner.StatusCode);
    }

    [Fact]
    public async Task An_admin_invites_members_but_only_the_owner_makes_admins()
    {
        var brian = await api.RegisterWithActiveWorkspaceAsync("Brian");
        var workspace = $"/api/v1/workspaces/{brian.PersonalWorkspaceId}";
        var juanEmail = Accounts.NewEmail("juan");
        var juan = await api.RegisterAsync("Juan", await api.InviteAsync(brian, brian.PersonalWorkspaceId, juanEmail), juanEmail);
        var pedroEmail = Accounts.NewEmail("pedro");
        var pedro = await api.RegisterAsync("Pedro", await api.InviteAsync(brian, brian.PersonalWorkspaceId, pedroEmail), pedroEmail);

        var promoteSelf = await juan.Client.PatchAsJsonAsync($"{workspace}/members/{juan.UserId}", new { role = "admin" });
        var promoted = await brian.Client.PatchAsJsonAsync($"{workspace}/members/{juan.UserId}", new { role = "admin" });
        Assert.Equal(HttpStatusCode.Forbidden, promoteSelf.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, promoted.StatusCode);

        var inviteMember = await juan.Client.PostAsJsonAsync($"{workspace}/invitations", new { email = Accounts.NewEmail(), role = "member" });
        var inviteAdmin = await juan.Client.PostAsJsonAsync($"{workspace}/invitations", new { email = Accounts.NewEmail(), role = "admin" });
        var promotePedro = await juan.Client.PatchAsJsonAsync($"{workspace}/members/{pedro.UserId}", new { role = "admin" });
        var demoteOwner = await juan.Client.PatchAsJsonAsync($"{workspace}/members/{brian.UserId}", new { role = "member" });
        Assert.Equal(HttpStatusCode.Created, inviteMember.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, inviteAdmin.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, promotePedro.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, demoteOwner.StatusCode);
    }

    [Fact]
    public async Task A_removed_member_loses_access_at_once_and_a_member_can_leave_but_the_owner_cannot()
    {
        var brian = await api.RegisterWithActiveWorkspaceAsync("Brian");
        var workspace = $"/api/v1/workspaces/{brian.PersonalWorkspaceId}";
        var juanEmail = Accounts.NewEmail("juan");
        var juan = await api.RegisterAsync("Juan", await api.InviteAsync(brian, brian.PersonalWorkspaceId, juanEmail), juanEmail);
        var pedroEmail = Accounts.NewEmail("pedro");
        var pedro = await api.RegisterAsync("Pedro", await api.InviteAsync(brian, brian.PersonalWorkspaceId, pedroEmail), pedroEmail);

        Assert.Equal(HttpStatusCode.Forbidden, (await juan.Client.DeleteAsync($"{workspace}/members/{pedro.UserId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await brian.Client.DeleteAsync($"{workspace}/members/{juan.UserId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await juan.Client.GetAsync(workspace)).StatusCode);
        Assert.Single((await juan.Client.GetFromJsonAsync<JsonElement>("/api/v1/me/workspaces")).EnumerateArray());

        Assert.Equal(HttpStatusCode.NoContent, (await pedro.Client.DeleteAsync($"{workspace}/members/{pedro.UserId}")).StatusCode);
        var ownerLeaves = await brian.Client.DeleteAsync($"{workspace}/members/{brian.UserId}");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, ownerLeaves.StatusCode);
        Assert.Equal("workspaces.owner_cannot_leave", await Accounts.CodeOfAsync(ownerLeaves));
        Assert.Single((await brian.Client.GetFromJsonAsync<JsonElement>($"{workspace}/members")).EnumerateArray());
    }

    [Fact]
    public async Task Nobody_leaves_with_a_debt_or_with_money_in_a_goal_and_nobody_gets_a_debt_once_out()
    {
        var brian = await api.RegisterWithActiveWorkspaceAsync("Brian");
        var workspace = $"/api/v1/workspaces/{brian.PersonalWorkspaceId}";
        var juanEmail = Accounts.NewEmail("juan");
        var juan = await api.RegisterAsync("Juan", await api.InviteAsync(brian, brian.PersonalWorkspaceId, juanEmail), juanEmail);
        var bank = (await juan.OpenAccountAsync("Interbank", 500m)).Id();
        var juansMembership = $"{workspace}/members/{juan.UserId}";

        async Task<JsonElement> PostAsync(TestAccount person, string url, object body)
        {
            var response = await person.Client.PostWithKeyAsync(url, body);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        // Juan owes 50 of a dinner and has 100 in a goal.
        var group = $"{workspace}/shared-groups/{(await PostAsync(brian, $"{workspace}/shared-groups", new { name = "Depa", memberUserIds = new[] { juan.UserId } })).GetProperty("group").Id()}";
        var dinner = new
        {
            description = "Cena", totalAmount = 100m, paidByUserId = brian.UserId, splitType = "equal",
            participants = new[] { new { userId = brian.UserId }, new { userId = juan.UserId } }
        };
        await PostAsync(brian, $"{group}/expenses", dinner);
        var goal = $"{workspace}/goals/{(await PostAsync(brian, $"{workspace}/goals", new { name = "Viaje", targetAmount = 1000m, participantUserIds = new[] { juan.UserId } })).Id()}";
        await PostAsync(juan, $"{goal}/contributions", new { amount = 100m, accountId = bank });

        // He is told what is missing. Brian, who administers, only that something is.
        Assert.Equal("workspaces.member_has_pending", await Accounts.CodeOfAsync(await brian.Client.DeleteAsync(juansMembership)));
        await PostAsync(juan, $"{goal}/withdrawals", new { amount = 100m, accountId = bank });
        Assert.Equal("shared.leave_workspace.has_balance", await Accounts.CodeOfAsync(await juan.Client.DeleteAsync(juansMembership)));
        var paid = await PostAsync(brian, $"{group}/settlements", new { fromUserId = juan.UserId, toUserId = brian.UserId, amount = 50m });
        await PostAsync(juan, $"{goal}/contributions", new { amount = 100m, accountId = bank });
        Assert.Equal("goals.leave_workspace.has_balance", await Accounts.CodeOfAsync(await juan.Client.DeleteAsync(juansMembership)));

        // What stays in an archived goal is only withdrawn from the goal, so it keeps him too.
        Assert.True((await brian.Client.PostAsync($"{goal}/archive", null)).IsSuccessStatusCode);
        Assert.Equal("goals.leave_workspace.has_balance", await Accounts.CodeOfAsync(await juan.Client.DeleteAsync(juansMembership)));
        await PostAsync(juan, $"{goal}/withdrawals", new { amount = 100m, accountId = bank });
        Assert.Equal(HttpStatusCode.NoContent, (await juan.Client.DeleteAsync(juansMembership)).StatusCode);

        // Out of the workspace, he cannot be given a debt he would neither see nor be able to pay.
        Assert.Equal("shared.member.left_workspace", await Accounts.CodeOfAsync(await brian.Client.PostWithKeyAsync($"{group}/expenses", dinner)));
        var payment = Assert.Single(paid.GetProperty("settlements").EnumerateArray()).Id();
        Assert.Equal("shared.member.left_workspace", await Accounts.CodeOfAsync(await brian.Client.PostAsync($"{group}/settlements/{payment}/void", null)));
        var detail = await brian.Client.GetFromJsonAsync<JsonElement>(group);
        Assert.Equal("Brian", Assert.Single(detail.GetProperty("members").EnumerateArray()).GetProperty("displayName").GetString());
        Assert.False(Assert.Single(detail.GetProperty("settlements").EnumerateArray()).GetProperty("canVoid").GetBoolean());
    }

    [Fact]
    public async Task Ownership_moves_to_another_member_and_the_former_owner_becomes_admin()
    {
        // A workspace made to be shared can change hands. The personal one cannot: the finances of its owner live there.
        var brian = await api.RegisterWithActiveWorkspaceAsync("Brian");
        var created = await brian.Client.PostAsJsonAsync("/api/v1/workspaces", new { name = "Hogar" });
        var homeId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var workspace = $"/api/v1/workspaces/{homeId}";
        Assert.Equal(HttpStatusCode.OK, (await brian.Client.PostAsJsonAsync($"{workspace}/onboarding/complete", new { baseCurrency = "PEN", timeZone = "America/Lima" })).StatusCode);
        var juan = await api.RegisterWithActiveWorkspaceAsync("Juan");
        var token = await api.InviteAsync(brian, homeId, juan.Email);
        Assert.Equal(HttpStatusCode.OK, (await juan.Client.PostAsync($"/api/v1/invitations/{token}/accept", null)).StatusCode);
        var personal = await brian.Client.PostAsJsonAsync($"/api/v1/workspaces/{brian.PersonalWorkspaceId}/ownership-transfer", new { userId = juan.UserId });
        Assert.NotEqual(HttpStatusCode.NoContent, personal.StatusCode);

        var byMember = await juan.Client.PostAsJsonAsync($"{workspace}/ownership-transfer", new { userId = juan.UserId });
        var byOwner = await brian.Client.PostAsJsonAsync($"{workspace}/ownership-transfer", new { userId = juan.UserId });

        Assert.Equal(HttpStatusCode.Forbidden, byMember.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, byOwner.StatusCode);
        Assert.Equal("owner", (await juan.Client.GetFromJsonAsync<JsonElement>(workspace)).GetProperty("role").GetString());
        Assert.Equal("admin", (await brian.Client.GetFromJsonAsync<JsonElement>(workspace)).GetProperty("role").GetString());
    }

    [Fact]
    public async Task A_person_can_create_more_workspaces_and_rename_the_ones_they_administer()
    {
        var brian = await api.RegisterAsync("Brian");

        var created = await brian.Client.PostAsJsonAsync("/api/v1/workspaces", new { name = "Hogar Quispe" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var renamed = await brian.Client.PatchAsJsonAsync($"/api/v1/workspaces/{id}", new { name = "Casa", timeZone = "America/Bogota" });
        var badZone = await brian.Client.PatchAsJsonAsync($"/api/v1/workspaces/{id}", new { name = "Casa", timeZone = "Mars/Olympus" });

        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, badZone.StatusCode);
        var names = (await brian.Client.GetFromJsonAsync<JsonElement>("/api/v1/me/workspaces")).EnumerateArray().Select(workspace => workspace.GetProperty("name").GetString());
        Assert.Equal(["Personal", "Casa"], names);
    }

    [Fact]
    public async Task Queued_emails_are_delivered_once_and_their_body_is_erased()
    {
        var brian = await api.RegisterAsync("Brian");

        // One that cannot be sent, older than the rest, fails on its own and the others go out.
        await api.ExecuteAsync(async services =>
        {
            var db = services.GetRequiredService<AppDbContext>();
            db.OutgoingEmails.Add(OutgoingEmail.Create("ana..b@example.com", "Hola", "Hola", DateTimeOffset.UtcNow.AddYears(-1), null));
            return await db.SaveChangesAsync();
        });

        // Other tests queue emails too and a pass sends one batch, so drain the queue.
        var sent = 0;
        while (await api.ExecuteAsync(services => services.GetRequiredService<IEmailDispatcher>().SendPendingAsync(CancellationToken.None)) is > 0 and var batch)
        {
            sent += batch;
        }

        var sentAgain = await api.ExecuteAsync(services => services.GetRequiredService<IEmailDispatcher>().SendPendingAsync(CancellationToken.None));

        Assert.True(sent >= 1);
        Assert.Equal(0, sentAgain);
        var email = await api.ExecuteAsync(services => services.GetRequiredService<AppDbContext>().OutgoingEmails.AsNoTracking().SingleAsync(row => row.To == brian.Email));
        Assert.NotNull(email.SentAt);
        Assert.Null(email.Body);
        Assert.Contains(Directory.EnumerateFiles(api.MailDirectory, "*.eml"), file => File.ReadAllText(file).Contains(brian.Email));

        // A server that takes the connection and never answers fails that email, which is tried again later; the rest do not wait for it.
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        var waiting = await api.ExecuteAsync(async services =>
        {
            var db = services.GetRequiredService<AppDbContext>();
            var held = OutgoingEmail.Create("nadie@example.com", "Hola", "Hola", DateTimeOffset.UtcNow.AddYears(-1), null);
            db.OutgoingEmails.Add(held);
            await db.SaveChangesAsync();
            var options = new EmailOptions { SmtpHost = "127.0.0.1", SmtpPort = ((IPEndPoint)silent.LocalEndpoint).Port, SmtpEnableSsl = false, SendLimit = TimeSpan.FromMilliseconds(300) };
            var dispatcher = new EmailDispatcher(db, Options.Create(options), services.GetRequiredService<IClock>(), NullLogger<EmailDispatcher>.Instance);
            Assert.Equal(0, await dispatcher.SendPendingAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30)));
            return held;
        });
        Assert.Equal((1, null), (waiting.Attempts, waiting.SentAt));
    }
}
