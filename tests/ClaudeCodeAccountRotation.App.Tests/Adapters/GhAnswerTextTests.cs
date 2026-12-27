using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Tests.Adapters;

public sealed class GhAnswerTextTests
{
    [Theory]
    [InlineData("", 4, "gh api exited with code 4 for some/path; check `gh auth status`, the name, and that the sign-in may read it (admin:org for organization secrets)", null)]
    [InlineData("HTTP/2.0 502 Bad Gateway\n\n{}", 1, "GitHub answered HTTP 502 for some/path; check `gh auth status`, the name, and that the sign-in may read it (admin:org for organization secrets)", 502)]
    public void ReaderNamesTheHttpStatusOrElseTheExitCode(string output, int exitCode, string message, int? status) =>
        GhApiReader.Read("some/path", new GhExit(exitCode, output, string.Empty)).Error
            .ShouldBe(new GhApiFailure(message, RateLimited: false, status));

    [Theory]
    [InlineData("", 4, "gh api exited with code 4 for some/path; check `gh auth status` and that the sign-in may write it (admin:org)", null)]
    [InlineData("gh: Bad Gateway (HTTP 502)\n", 1, "GitHub answered HTTP 502 for some/path; check `gh auth status` and that the sign-in may write it (admin:org)", 502)]
    public void VariableWriterNamesTheHttpStatusOrElseTheExitCode(string error, int exitCode, string message, int? status) =>
        GhVariableWriter.Read("some/path", new GhExit(exitCode, string.Empty, error)).Error
            .ShouldBe(new GhApiFailure(message, RateLimited: false, status));
}
