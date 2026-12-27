using System.Net;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Tests.Fleet;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ClaudeCodeAccountRotation.App.Tests.Endpoints;

public sealed class ApiKeyStoredViewTests
{
    private const string Email = "lane@example.com";

    private const string PlantedKey = "sk-ant-" + "api03-planted-stored-view-2b8e";

    private static Uri Account(string email, string path) => new("/api/accounts/" + Uri.EscapeDataString(email) + path, UriKind.Relative);

    private static async Task<AppFactory> StartAsync(bool withRoles, CancellationToken cancellationToken)
    {
        AppFactory factory = new()
        {
            Overrides = services => services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new InMemorySecretStore { DisplayName = "the test vault" })),
        };
        if (withRoles)
        {
            factory.EditConfiguration(static configuration =>
                configuration["tokenOnlyRolePrefixes"] = new JsonArray("REVIEWS"));
        }
        using HttpClient client = factory.CreateMutatingClient();
        using HttpResponseMessage added = await client.PostAsJsonAsync(new Uri("/api/accounts", UriKind.Relative), new { email = Email }, cancellationToken);
        added.StatusCode.ShouldBe(HttpStatusCode.OK);
        if (withRoles)
        {
            RosterFile rosterFile = factory.Services.GetRequiredService<RosterFile>();
            RosterEntry entry = (await rosterFile.ReadAsync(cancellationToken)).Find(AccountEmail.Parse(Email).Value)!;
            RosterEntry backing = entry
                .ClaimingToken(new CiRole("PR_UNBLOCK", CiSecretScope.Organization, "octo"), new DateOnly(2026, 6, 1), null)
                .ClaimingToken(new CiRole("REVIEWS", CiSecretScope.Organization, "octo"), new DateOnly(2026, 6, 1), null)
                .ClaimingToken(new CiRole(string.Empty, CiSecretScope.Repository, "octo/lane-one"), new DateOnly(2026, 6, 1), null);
            await rosterFile.UpdateAsync(roster => roster.With(backing), cancellationToken);
        }

        return factory;
    }

    private static async Task<JsonObject> PutAsync(AppFactory factory, string path)
    {
        using HttpClient client = factory.CreateMutatingClient();
        using HttpResponseMessage response = await client.PutAsJsonAsync(Account(Email, path), new { key = PlantedKey }, TestContext.Current.CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<JsonObject>(TestContext.Current.CancellationToken))!;
    }

    [Fact]
    public async Task AStoredConsoleKeyNamesTheStoreAndEachKeySecretPushWouldSendItTo()
    {
        await using AppFactory factory = await StartAsync(withRoles: true, TestContext.Current.CancellationToken);

        JsonObject body = await PutAsync(factory, "/api-key");

        body["storedIn"]!.GetValue<string>().ShouldBe("the test vault");
        body["pushesTo"]!.AsArray().Select(static node => node!.GetValue<string>()).ShouldBe(["PR_UNBLOCK_CLAUDE_API_KEY in org octo"]);
        body["roster"]!["consoleApiKeySetOn"].ShouldNotBeNull();
        body.ToJsonString().ShouldNotContain(PlantedKey);
    }

    [Fact]
    public async Task AnAccountBackingNoKeyHalfHasNoPushTargets()
    {
        await using AppFactory factory = await StartAsync(withRoles: false, TestContext.Current.CancellationToken);

        JsonObject body = await PutAsync(factory, "/api-key");

        body["storedIn"]!.GetValue<string>().ShouldBe("the test vault");
        body["pushesTo"]!.AsArray().ShouldBeEmpty();
    }

    [Fact]
    public async Task AnAdminKeyIsNeverPushedWhateverRolesTheAccountBacks()
    {
        await using AppFactory factory = await StartAsync(withRoles: true, TestContext.Current.CancellationToken);

        JsonObject body = await PutAsync(factory, "/admin-key");

        body["storedIn"]!.GetValue<string>().ShouldBe("the test vault");
        body["pushesTo"]!.AsArray().ShouldBeEmpty();
        body["roster"]!["adminKeySetOn"].ShouldNotBeNull();
    }
}
