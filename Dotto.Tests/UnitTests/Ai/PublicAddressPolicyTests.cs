using System.Net;
using Dotto.Ai.Http;
using Shouldly;

namespace Dotto.Tests.UnitTests.Ai;

/// <summary>
/// The one address policy every untrusted destination goes through (MCP user servers, image URL
/// fetches): one representative address per blocked range, and a few genuinely public ones.
/// </summary>
public class PublicAddressPolicyTests
{
    [TestCase("8.8.8.8")]
    [TestCase("1.1.1.1")]
    [TestCase("142.250.185.78")]
    [TestCase("2606:4700:4700::1111")]
    [TestCase("2001:4860:4860::8888")]
    public void PublicAddresses_AreAccepted(string value) =>
        PublicAddressPolicy.IsPublic(IPAddress.Parse(value)).ShouldBeTrue();

    [TestCase("0.0.0.1", TestName = "0.0.0.0/8 this network")]
    [TestCase("10.1.2.3", TestName = "10.0.0.0/8 private")]
    [TestCase("100.64.1.1", TestName = "100.64.0.0/10 CGNAT")]
    [TestCase("127.0.0.1", TestName = "127.0.0.0/8 loopback")]
    [TestCase("169.254.169.254", TestName = "169.254.0.0/16 link-local metadata")]
    [TestCase("172.16.4.1", TestName = "172.16.0.0/12 private")]
    [TestCase("192.0.0.1", TestName = "192.0.0.0/24 protocol assignments")]
    [TestCase("192.0.2.10", TestName = "192.0.2.0/24 TEST-NET-1")]
    [TestCase("192.168.1.10", TestName = "192.168.0.0/16 private")]
    [TestCase("198.18.0.1", TestName = "198.18.0.0/15 benchmarking")]
    [TestCase("198.51.100.1", TestName = "198.51.100.0/24 TEST-NET-2")]
    [TestCase("203.0.113.1", TestName = "203.0.113.0/24 TEST-NET-3")]
    [TestCase("224.0.0.1", TestName = "224.0.0.0/4 multicast")]
    [TestCase("240.0.0.1", TestName = "240.0.0.0/4 reserved")]
    [TestCase("255.255.255.255", TestName = "broadcast")]
    [TestCase("::1", TestName = "IPv6 loopback")]
    [TestCase("fd00::1", TestName = "IPv6 ULA")]
    [TestCase("fe80::1", TestName = "IPv6 link-local")]
    [TestCase("ff02::1", TestName = "IPv6 multicast")]
    [TestCase("2001:db8::1", TestName = "IPv6 documentation")]
    [TestCase("2001:2::1", TestName = "IPv6 benchmarking")]
    [TestCase("2001:10::1", TestName = "ORCHID")]
    [TestCase("2001:0::1", TestName = "Teredo")]
    [TestCase("2002:7f00:1::1", TestName = "6to4 wrapping loopback")]
    [TestCase("64:ff9b::7f00:1", TestName = "NAT64 well-known prefix")]
    [TestCase("64:ff9b:1::1", TestName = "NAT64 local-use prefix")]
    [TestCase("100::1", TestName = "IPv6 discard-only")]
    [TestCase("::ffff:10.0.0.1", TestName = "IPv4-mapped private")]
    public void BlockedAddresses_AreRejected(string value) =>
        PublicAddressPolicy.IsPublic(IPAddress.Parse(value)).ShouldBeFalse();
}
