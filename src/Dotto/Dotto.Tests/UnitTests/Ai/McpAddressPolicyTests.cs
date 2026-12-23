using System.Net;
using Dotto.Ai.Http;
using Dotto.Ai.Mcp;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

public class McpAddressPolicyTests
{
    [TestCase("8.8.8.8")]
    [TestCase("1.1.1.1")]
    [TestCase("2606:4700:4700::1111")]
    [TestCase("2001:4860:4860::8888")]
    public void PublicAddresses_AreAccepted(string value) =>
        PublicAddressPolicy.IsPublic(IPAddress.Parse(value)).ShouldBeTrue();

    [TestCase("0.0.0.0")]
    [TestCase("10.0.0.5")]
    [TestCase("100.64.0.1")]
    [TestCase("127.0.0.1")]
    [TestCase("169.254.169.254")]
    [TestCase("172.16.0.1")]
    [TestCase("192.0.0.1")]
    [TestCase("192.0.2.10")]
    [TestCase("192.168.1.10")]
    [TestCase("198.18.0.1")]
    [TestCase("198.51.100.1")]
    [TestCase("203.0.113.1")]
    [TestCase("224.0.0.1")]
    [TestCase("240.0.0.1")]
    [TestCase("::1")]
    [TestCase("fd00::1")]
    [TestCase("fe80::1")]
    [TestCase("ff02::1")]
    [TestCase("2001:db8::1")]
    [TestCase("2001:2::1")]
    [TestCase("2001:10::1")]
    [TestCase("2001:0::1")]
    [TestCase("2002:7f00:1::1")]
    [TestCase("64:ff9b::7f00:1")]
    [TestCase("64:ff9b:1::1")]
    [TestCase("100::1")]
    [TestCase("::ffff:10.0.0.1")]
    public void BlockedAddresses_AreRejected(string value) =>
        PublicAddressPolicy.IsPublic(IPAddress.Parse(value)).ShouldBeFalse();

    [Test]
    public void ServerNames_FollowTheContract()
    {
        McpAddressPolicy.IsValidName("github").ShouldBeTrue();
        McpAddressPolicy.IsValidName("my-server_2").ShouldBeTrue();
        McpAddressPolicy.IsValidName("a").ShouldBeTrue();
        McpAddressPolicy.IsValidName("").ShouldBeFalse();
        McpAddressPolicy.IsValidName("_github").ShouldBeFalse();
        McpAddressPolicy.IsValidName("git hub").ShouldBeFalse();
        McpAddressPolicy.IsValidName("git:hub").ShouldBeFalse();
        McpAddressPolicy.IsValidName("a__b").ShouldBeFalse();
        McpAddressPolicy.IsValidName(new string('a', 33)).ShouldBeFalse();
    }

    [Test]
    public void UserUrls_MustBeHttpsWithoutQueryOrUserinfo()
    {
        var policy = new McpConnectionPolicy();

        Should.Throw<McpConfigurationException>(
            () => policy.Validate(Definition("http://example.com/mcp", isOperator: false)));
        Should.Throw<McpConfigurationException>(
            () => policy.Validate(Definition("https://user:pass@example.com/mcp", false)));
        Should.Throw<McpConfigurationException>(
            () => policy.Validate(Definition("https://example.com/mcp?key=1", false)));
        Should.Throw<McpConfigurationException>(
            () => policy.Validate(Definition("https://example.com/mcp#frag", false)));

        Should.NotThrow(() => policy.Validate(Definition("https://example.com/mcp", false)));
    }

    [Test]
    public void OperatorUrls_MayUseHttpAndPrivateAddresses()
    {
        var policy = new McpConnectionPolicy();

        Should.NotThrow(() => policy.Validate(Definition("http://192.168.1.10:8080/mcp", true)));
    }

    [Test]
    public void OperatorHandler_KeepsAutomaticRedirects_UserHandlerDisablesThem()
    {
        var policy = new McpConnectionPolicy();

        policy.CreateHandler(Definition("https://example.com/mcp", true))
            .AllowAutoRedirect.ShouldBeTrue();
        policy.CreateHandler(Definition("https://example.com/mcp", false))
            .AllowAutoRedirect.ShouldBeFalse();
    }

    [TestCase("Authorization")]
    [TestCase("X-API-Key")]
    [TestCase("x-custom_header")]
    public void AuthHeaders_AcceptTokenNames(string header) =>
        Should.NotThrow(() => McpConnectionPolicy.ValidateAuthHeader(header));

    [TestCase("Bad Header")]
    [TestCase("Content-Length")]
    [TestCase("Host")]
    [TestCase("X-Key: value")]
    public void AuthHeaders_RejectRestrictedOrMalformedNames(string header) =>
        Should.Throw<McpConfigurationException>(
            () => McpConnectionPolicy.ValidateAuthHeader(header));

    [TestCase(null)]
    [TestCase("")]
    [TestCase("   ")]
    public void AuthHeaders_AllowAnAbsentHeader(string? header) =>
        Should.NotThrow(() => McpConnectionPolicy.ValidateAuthHeader(header));

    [Test]
    public void AuthHeaders_RejectOverlongNames() =>
        Should.Throw<McpConfigurationException>(
            () => McpConnectionPolicy.ValidateAuthHeader(new string('a', 65)));

    private static McpServerDefinition Definition(string url, bool isOperator) => new(
        "server", new Uri(url), null, null, isOperator);
}
