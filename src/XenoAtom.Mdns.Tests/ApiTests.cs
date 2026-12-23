// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;

namespace XenoAtom.Mdns.Tests;

/// <summary>What a program gives to the library, and what the library refuses.</summary>
[TestClass]
public class ApiTests
{
    [TestMethod]
    [DataRow("lab-pc")]
    [DataRow("Printer, 2nd floor. (new)")]
    [DataRow("打印机")]
    [DataRow("a\\b.c")]
    public void Service_accepts_names_for_people(string name) => Assert.AreEqual(name, new MdnsService(name, "_http._tcp", 80).Name);

    [TestMethod]
    [DataRow("a\nb", "control")]
    [DataRow("a\u007fb", "control")]
    [DataRow("a\u0085b", "control")]
    [DataRow("1234567890123456789012345678901234567890123456789012345678901234", "64 bytes")]
    [DataRow("ééééééééééééééééééééééééééééééééé", "66 bytes")]
    public void Service_refuses_a_name(string name, string reason)
    {
        var exception = Assert.ThrowsExactly<ArgumentException>(() => new MdnsService(name, "_http._tcp", 80));
        Assert.Contains(reason, exception.Message);
        Assert.AreEqual("name", exception.ParamName);
    }

    [TestMethod]
    public void Service_refuses_half_a_character() => Assert.Contains("Unicode", Assert.ThrowsExactly<ArgumentException>(static () => new MdnsService("a\ud800b", "_http._tcp", 80)).Message);

    [TestMethod]
    public void Service_name_is_normalized() => Assert.AreEqual("caf\u00e9", new MdnsService("cafe\u0301", "_http._tcp", 80).Name);

    [TestMethod]
    [DataRow("_http._tcp")]
    [DataRow("_a._udp")]
    [DataRow("_123456789012-ab._tcp")]
    [DataRow("_HTTP._TCP")]
    public void Service_accepts_a_type(string type) => Assert.AreEqual(type, new MdnsService("a", type, 80).Type);

    [TestMethod]
    [DataRow("_http")]
    [DataRow("http._tcp")]
    [DataRow("_http._tcp.local")]
    [DataRow("_http._sctp")]
    [DataRow("_._tcp")]
    [DataRow("_-a._tcp")]
    [DataRow("_a-._tcp")]
    [DataRow("_a--b._tcp")]
    [DataRow("_80._tcp")]
    [DataRow("_a_b._tcp")]
    [DataRow("_a.b._tcp")]
    [DataRow("_123456789012345a._tcp")]
    public void Service_refuses_a_type(string type) => Assert.AreEqual("type", Assert.ThrowsExactly<ArgumentException>(() => new MdnsService("a", type, 80)).ParamName);

    [TestMethod]
    [DataRow(0)]
    [DataRow(-1)]
    [DataRow(65536)]
    public void Service_refuses_a_port(int port) => Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new MdnsService("a", "_http._tcp", port));

    [TestMethod]
    public void Service_refuses_a_text()
    {
        Assert.Contains("twice", Assert.ThrowsExactly<ArgumentException>(() => new MdnsService("a", "_http._tcp", 80) { Text = [new("key", "1"), new("KEY")] }).Message);
        var large = Enumerable.Range(0, 6).Select(static i => new MdnsTextEntry($"key{i}", new string('x', 250))).ToArray();
        Assert.Contains("1536 bytes", Assert.ThrowsExactly<ArgumentException>(() => new MdnsService("a", "_http._tcp", 80) { Text = large }).Message);
        Assert.HasCount(5, new MdnsService("a", "_http._tcp", 80) { Text = large[..5] }.Text);
    }

    [TestMethod]
    public void Service_refuses_a_subtype()
    {
        Assert.Contains("twice", Assert.ThrowsExactly<ArgumentException>(() => new MdnsService("a", "_http._tcp", 80) { Subtypes = ["_printer", "_Printer"] }).Message);
        Assert.ThrowsExactly<ArgumentException>(() => new MdnsService("a", "_http._tcp", 80) { Subtypes = [""] });
    }

    [TestMethod]
    public void Text_entry_tells_no_value_from_an_empty_one()
    {
        Assert.IsNull(new MdnsTextEntry("key").Value);
        Assert.AreEqual("", new MdnsTextEntry("key", "").Value);
        Assert.AreEqual("a=b", new MdnsTextEntry("key", "a=b").Value);
        Assert.AreEqual("\uFFFD", new MdnsTextEntry("key", [0xFF]).Value);
        CollectionAssert.AreEqual(new byte[] { 0xFF }, new MdnsTextEntry("key", [0xFF]).ValueBytes.ToArray());
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("a=b")]
    [DataRow("é")]
    [DataRow("a\n")]
    [DataRow("a\u007F")]
    public void Text_entry_refuses_a_key(string key) => Assert.ThrowsExactly<ArgumentException>(() => new MdnsTextEntry(key));

    [TestMethod]
    public void Text_entry_has_255_bytes_at_most()
    {
        Assert.HasCount(251, new MdnsTextEntry("key", new string('x', 251)).Value!);
        Assert.ThrowsExactly<ArgumentException>(() => new MdnsTextEntry("key", new string('x', 252)));
    }

    [TestMethod]
    public void Instance_finds_a_key()
    {
        var instance = new MdnsInstance { Name = "a", Type = "_http._tcp", HostName = "a.local", Port = 80, Addresses = [IPAddress.Parse("fe80::1%3")], Text = [new("Key", "1"), new("key", "2"), new("empty", ""), new("none")] };
        Assert.AreEqual("1", instance.GetText("KEY"));
        Assert.AreEqual("", instance.GetText("empty"));
        Assert.IsNull(instance.GetText("none"));
        Assert.IsNull(instance.GetText("missing"));
    }

    [TestMethod]
    [DataRow('\u001b')]
    [DataRow('\u0085', DisplayName = "A new line, from the second block of control characters")]
    [DataRow('\u2028', DisplayName = "A new line")]
    [DataRow('\u202e', DisplayName = "What follows is written from right to left")]
    [DataRow('\u2066', DisplayName = "The same for a part of the text")]
    public void Instance_in_a_log_controls_nothing(char c)
    {
        var instance = new MdnsInstance { Name = $"a{c}[2J", Type = "_http._tcp", HostName = "a.local", Port = 80, Addresses = [IPAddress.Parse("fe80::1%3")] };
        Assert.AreEqual("a\uFFFD[2J._http._tcp at [fe80::1%3]:80", instance.ToString());
    }

    [TestMethod]
    public void Card_has_addresses_with_their_network()
    {
        var card = new MdnsNetworkCard("eth0", "192.168.1.50/24", "fe80::1%7/64", "192.168.1.50/24");
        CollectionAssert.AreEqual(new[] { "192.168.1.50/24", "fe80::1/64" }, card.Addresses.ToArray());
        Assert.AreEqual("eth0 (192.168.1.50/24, fe80::1/64)", card.ToString());
    }

    [TestMethod]
    [DataRow("192.168.1.50")]
    [DataRow("192.168.1.50/33")]
    [DataRow("192.168.1.50/-1")]
    [DataRow("fe80::1/129")]
    [DataRow("0.0.0.0/0")]
    [DataRow("224.0.0.251/24")]
    [DataRow("ff02::fb/64")]
    [DataRow("::ffff:10.0.0.1/96")]
    [DataRow("lab-pc/24")]
    [DataRow("")]
    [DataRow(null)]
    public void Card_refuses_an_address(string? address) => Assert.AreEqual("addresses", Assert.ThrowsExactly<ArgumentException>(() => new MdnsNetworkCard("eth0", [address!])).ParamName);

    [TestMethod]
    public void Only_a_network_of_the_program_can_be_updated()
    {
        var network = new MdnsNetwork();
        Assert.IsEmpty(network.Cards);
        network.Update([new MdnsNetworkCard("eth0", "10.0.0.1/8")]);
        Assert.HasCount(1, network.Cards);
        Assert.ThrowsExactly<ArgumentException>(() => network.Update([new MdnsNetworkCard("eth0"), new MdnsNetworkCard("eth0")]));
        Assert.HasCount(1, network.Cards);
        Assert.ThrowsExactly<InvalidOperationException>(() => MdnsNetwork.Default.Update([]));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("a.local")]
    [DataRow("a b")]
    [DataRow("a\t")]
    public void Options_refuse_a_host_name(string name) => Assert.ThrowsExactly<ArgumentException>(() => new MdnsResponderOptions { HostName = name });

    [TestMethod]
    [DataRow("DESKTOP-1", "DESKTOP-1-")]
    [DataRow("server.example.com", "server-")]
    [DataRow("-ä-", "machine-")]
    [DataRow("", "machine-")]
    public void Host_name_is_the_one_of_the_computer_with_a_random_part(string machine, string start)
    {
        var name = MdnsResponder.CreateHostName(machine);
        Assert.StartsWith(start, name);
        Assert.HasCount(start.Length + 6, name);
        Assert.AreNotEqual(name, MdnsResponder.CreateHostName(machine));
    }

    [TestMethod]
    public void Browser_checks_its_arguments_at_once()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new MdnsBrowserOptions { WatchInterval = TimeSpan.FromMilliseconds(999) });
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new MdnsBrowserOptions { WatchInterval = TimeSpan.FromMinutes(61) });
        Assert.ThrowsExactly<ArgumentException>(() => new MdnsBrowser().WatchAsync(""));
    }
}
