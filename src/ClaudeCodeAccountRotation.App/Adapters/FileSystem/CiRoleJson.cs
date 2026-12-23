using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;

namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

internal static class CiRoleJson
{
    public static JsonObject Write(CiRole role)
    {
        JsonObject node = new()
        {
            ["prefix"] = role.Prefix,
            [role.Scope == CiSecretScope.Repository ? "repository" : "organization"] = role.Owner,
        };
        if (role.TokenSecretOverride is not null)
        {
            node["tokenSecret"] = role.TokenSecretOverride;
        }

        return node;
    }

    public static Result<CiRole, string> Read(JsonObject node) => CiRole.Parse(
        JsonText.NonBlank(node, "prefix"),
        JsonText.NonBlank(node, "tokenSecret"),
        JsonText.NonBlank(node, "repository"),
        JsonText.NonBlank(node, "organization"));
}
