using System.Text.Json.Nodes;

namespace ClaudeCodeAccountRotation.App.Tests;

internal sealed class LoginChildScript : ChildScript<ScriptedLoginChild>
{
    public const string AuthorizeBase = "https://claude.com/cai/oauth/authorize";

    public Func<ScriptedLoginChild, string, Task> OnCode { get; set; } = (child, code) =>
    {
        child.Emit("Invalid code (" + code + "). Please make sure the full code was copied.\r\n");
        return Task.CompletedTask;
    };

    public static async Task CompleteLoginAsync(ScriptedLoginChild child, string code)
    {
        ArgumentNullException.ThrowIfNull(child);
        await CredentialFiles.WriteAsync(child.ConfigDirectory, "refresh-" + child.Email, CancellationToken.None);
        JsonObject state = new() { ["numStartups"] = 1, ["oauthAccount"] = AppFactory.AccountJson(child.Email) };
        await File.WriteAllTextAsync(Path.Combine(child.ConfigDirectory, ".claude.json"), state.ToJsonString(), CancellationToken.None);
        Directory.CreateDirectory(Path.Combine(child.ConfigDirectory, "backups"));
        child.Emit("Login successful. Logged in as " + child.Email + ".\r\n");
        child.Exit();
    }

    protected override ScriptedLoginChild CreateChild(IReadOnlyList<string> arguments, string configDirectory) => new(this, arguments, configDirectory);
}

internal sealed class ScriptedLoginChild : ScriptedChild
{
    private const char Bell = (char)0x07;

    private readonly LoginChildScript _script;

    public ScriptedLoginChild(LoginChildScript script, IReadOnlyList<string> arguments, string configDirectory)
        : base(arguments, configDirectory)
    {
        _script = script;
        Email = arguments.SkipWhile(static argument => argument != "--email").Skip(1).FirstOrDefault() ?? "unknown@example.com";
        SignInUrl = LoginChildScript.AuthorizeBase + "?code=true&client_id=cli&redirect_uri="
            + Uri.EscapeDataString("https://platform.claude.com/oauth/code/callback")
            + "&login_hint=" + Uri.EscapeDataString(Email);
        if (script.PrintsUrl)
        {
            Emit(Escape + "]8;;" + SignInUrl + Bell + SignInUrl + Escape + "]8;;" + Bell
                + "\r\nPaste code here if prompted > ");
        }
        else
        {
            Emit("Opening browser...\r\n");
        }
    }

    public string Email { get; }

    public string SignInUrl { get; }

    protected override Task AnswerAsync(string code) => _script.OnCode(this, code);
}
