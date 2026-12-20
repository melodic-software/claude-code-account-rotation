using System.Text;
using ClaudeCodeAccountRotation.Core.Fleet;

namespace ClaudeCodeAccountRotation.Core.Tests.Fleet;

public sealed class SignedRequestCanonicalizerTests
{
    private static readonly string _emptyBodyHash = SignedRequestCanonicalizer.HashBodySha256Hex([]);

    [Fact]
    public void BuildProducesDeterministicCanonicalUtf8Bytes()
    {
        Result<ReadOnlyMemory<byte>, string> first = SignedRequestCanonicalizer.Build(new CanonicalRequestInput
        {
            Method = "post",
            PathAndQuery = "/api/peer/import?side=wsl",
            BodySha256Hex = _emptyBodyHash.ToUpperInvariant(),
            TimestampUnixSeconds = 1766200000,
            Nonce = "nonce-123",
            TargetMachine = "laptop-01",
        });

        Result<ReadOnlyMemory<byte>, string> second = SignedRequestCanonicalizer.Build(new CanonicalRequestInput
        {
            Method = "POST",
            PathAndQuery = "/api/peer/import?side=wsl",
            BodySha256Hex = _emptyBodyHash,
            TimestampUnixSeconds = 1766200000,
            Nonce = "nonce-123",
            TargetMachine = "laptop-01",
        });

        first.IsSuccess.ShouldBeTrue();
        second.IsSuccess.ShouldBeTrue();
        first.Value.Span.SequenceEqual(second.Value.Span).ShouldBeTrue();

        string text = Encoding.UTF8.GetString(first.Value.Span);
        text.ShouldBe("POST\n/api/peer/import?side=wsl\n" + _emptyBodyHash + "\n1766200000\nnonce-123\nlaptop-01");
    }

    [Fact]
    public void HashBodySha256HexMatchesKnownEmptyDigest()
    {
        _emptyBodyHash.ShouldBe("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855");
    }

    [Theory]
    [InlineData("GET\nPOST", "/api/dashboard", "nonce-1")]
    [InlineData("GET\rPOST", "/api/dashboard", "nonce-1")]
    [InlineData("GET", "/api/dashboard\nPOST", "nonce-1")]
    [InlineData("GET", "/api/dashboard\r\nHost: evil", "nonce-1")]
    [InlineData("GET", "/api/dashboard", "nonce\nforged")]
    [InlineData("GET", "/api/dashboard", "nonce\rforged")]
    [InlineData("GET", "/api/dashboard", "nonce\0null")]
    public void BuildRefusesNewlineAndControlCharacterInjection(string method, string pathAndQuery, string nonce)
    {
        Result<ReadOnlyMemory<byte>, string> result = SignedRequestCanonicalizer.Build(new CanonicalRequestInput
        {
            Method = method,
            PathAndQuery = pathAndQuery,
            BodySha256Hex = _emptyBodyHash,
            TimestampUnixSeconds = 1766200000,
            Nonce = nonce,
            TargetMachine = "laptop-01",
        });

        result.IsFailure.ShouldBeTrue();
    }

    [Theory]
    [InlineData("", "/api/dashboard", "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", 1766200000, "nonce-1")]
    [InlineData("GET1", "/api/dashboard", "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", 1766200000, "nonce-1")]
    [InlineData("GET", "api/dashboard", "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", 1766200000, "nonce-1")]
    [InlineData("GET", "/api/dash board", "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", 1766200000, "nonce-1")]
    [InlineData("GET", "/api/dashboard", "not-a-sha256", 1766200000, "nonce-1")]
    [InlineData("GET", "/api/dashboard", "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", -1, "nonce-1")]
    [InlineData("GET", "/api/dashboard", "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", 1766200000, "")]
    [InlineData("GET", "/api/dashboard", "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", 1766200000, "bad nonce")]
    public void BuildRefusesMalformedCanonicalComponents(
        string method,
        string pathAndQuery,
        string bodySha256Hex,
        long timestampUnixSeconds,
        string nonce)
    {
        SignedRequestCanonicalizer.Build(new CanonicalRequestInput
        {
            Method = method,
            PathAndQuery = pathAndQuery,
            BodySha256Hex = bodySha256Hex,
            TimestampUnixSeconds = timestampUnixSeconds,
            Nonce = nonce,
            TargetMachine = "laptop-01",
        }).IsFailure.ShouldBeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("LAPTOP-01")]
    [InlineData("laptop-01\nforged")]
    [InlineData("laptop 01")]
    [InlineData("../other")]
    public void BuildRefusesMalformedTargetMachine(string targetMachine)
    {
        SignedRequestCanonicalizer.Build(new CanonicalRequestInput
        {
            Method = "GET",
            PathAndQuery = "/api/peer/v2/dashboard",
            BodySha256Hex = _emptyBodyHash,
            TimestampUnixSeconds = 1766200000,
            Nonce = "nonce-1",
            TargetMachine = targetMachine,
        }).IsFailure.ShouldBeTrue();
    }

    [Fact]
    public void DefaultMaxSkewIs120Seconds()
    {
        SignedRequestCanonicalizer.MaxSkew.ShouldBe(TimeSpan.FromSeconds(120));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(120, true)]
    [InlineData(-120, true)]
    [InlineData(121, false)]
    [InlineData(-121, false)]
    public void IsWithinClockSkewEnforcesInclusiveBoundaries(int offsetSeconds, bool expectedWithinSkew)
    {
        DateTimeOffset now = new(2026, 12, 20, 4, 0, 0, TimeSpan.Zero);
        DateTimeOffset requestTime = now.AddSeconds(offsetSeconds);

        SignedRequestCanonicalizer.IsWithinClockSkew(requestTime, now).ShouldBe(expectedWithinSkew);
        SignedRequestCanonicalizer.IsWithinClockSkew(requestTime, now, SignedRequestCanonicalizer.MaxSkew)
            .ShouldBe(expectedWithinSkew);
    }

    [Fact]
    public void IsWithinClockSkewSupportsCustomSkewAndRejectsNegativeSkew()
    {
        DateTimeOffset now = new(2026, 12, 20, 4, 0, 0, TimeSpan.Zero);

        SignedRequestCanonicalizer.IsWithinClockSkew(now.AddSeconds(30), now, TimeSpan.FromSeconds(30)).ShouldBeTrue();
        SignedRequestCanonicalizer.IsWithinClockSkew(now.AddSeconds(31), now, TimeSpan.FromSeconds(30)).ShouldBeFalse();
        Should.Throw<ArgumentOutOfRangeException>(() =>
            SignedRequestCanonicalizer.IsWithinClockSkew(now, now, TimeSpan.FromSeconds(-1)));
    }
}
