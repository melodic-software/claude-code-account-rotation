using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Endpoints;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Tests.Endpoints;

public sealed class AssignJobsTests
{
    [Fact]
    public async Task AHoldOverSeveralRolesReleasesEachRoleAndItsBlockOnAStopWhenItEnds()
    {
        AssignJobs jobs = new(TimeProvider.System, NullLogger<AssignJobs>.Instance);
        CiRole first = new("INTAKE", CiSecretScope.Organization, "acme-org");
        CiRole second = new("REVIEWS", CiSecretScope.Organization, "acme-org");

        Result<Result<bool, AssignRefusal>, AssignRefusal> held = await jobs.HoldingAllAsync([first, second], async () =>
        {
            jobs.TryCloseAdmission().ShouldBeFalse();
            return await jobs.HoldingAsync(second, static () => Task.FromResult(true));
        });

        held.Value.Error.Code.ShouldBe("RoleBusy");
        (await jobs.HoldingAsync(first, static () => Task.FromResult(true))).IsSuccess.ShouldBeTrue();
        (await jobs.HoldingAsync(second, static () => Task.FromResult(true))).IsSuccess.ShouldBeTrue();
        jobs.TryCloseAdmission().ShouldBeTrue();
    }
}
