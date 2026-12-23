// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using XenoAtom.Mdns.Protocol;
using XenoAtom.Mdns.Sockets;
using static XenoAtom.Mdns.Tests.MessageText;

namespace XenoAtom.Mdns.Tests;

/// <summary>Cards that come and go, change their addresses, or do not work, and a computer that sleeps.</summary>
[TestClass]
public class CardTests
{
    private const string Service = "lab-pc._melody._tcp";

    private readonly TestNetwork _network = new();

    [TestMethod]
    public void Card_that_comes_later_is_used()
    {
        var machine = _network.CreateMachine();
        var (responder, announcement) = machine.Announce("melody");
        _network.Advance(60);
        Assert.IsFalse(announcement.IsAnnounced);
        Assert.IsNull(responder.Problem, "It is normal that there is no network yet");
        Assert.AreEqual(0, _network.Time.ActiveTimers);
        machine.Plug("eth0", _network.Cable, "192.0.2.1/24");
        _network.Advance(1);
        Assert.IsTrue(announcement.IsAnnounced);
        machine.Unplug("eth0");
        Assert.IsFalse(announcement.IsAnnounced);
        _network.Advance(1);
        Assert.AreEqual(0, machine.OpenSockets);
        machine.Plug("eth0", _network.Cable, "192.0.2.1/24");
        Assert.IsFalse(announcement.IsAnnounced, "Another machine can have the name now, so it is asked for again");
        _network.Advance(1);
        Assert.IsTrue(announcement.IsAnnounced);
        Assert.AreEqual(1, machine.OpenSockets);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task System_that_does_not_tell_its_cards_is_asked_again(bool isWatchRefused)
    {
        // A sandbox can refuse the list of the cards, and the events when they change.
        var machine = _network.CreateMachine("192.0.2.1/24");
        var cards = new SandboxCards(machine) { IsWatchRefused = isWatchRefused };
        var network = new MdnsNetwork(machine, cards);
        Assert.IsEmpty(network.Cards);
        Assert.AreEqual(0, _network.Time.ActiveTimers, "Nobody waits for them");

        var responder = new MdnsResponder(new MdnsResponderOptions { HostName = "melody", Network = network });
        var announcement = responder.Add(new MdnsService("lab-pc", "_melody._tcp", 7700));
        responder.Start();
        Assert.StartsWith("The system does not say which network cards there are (", responder.Problem);
        var browser = new MdnsBrowser(new MdnsBrowserOptions { Network = network });
        var exception = await Assert.ThrowsExactlyAsync<SocketException>(() => _network.Time.FinishAsync(browser.FindAsync("_melody._tcp", TimeSpan.FromSeconds(1)), 1));
        Assert.AreEqual(responder.Problem, exception.Message);
        cards.Calls = 0;
        _network.Advance(3600);
        Assert.IsInRange(59, 61, cards.Calls);

        cards.IsRefused = cards.IsWatchRefused = false;
        _network.Advance(70);
        Assert.IsTrue(announcement.IsAnnounced);
        Assert.IsNull(responder.Problem);

        // For a moment, the system has no answer. This is no reason to leave.
        cards.IsRefused = true;
        cards.Changed!();
        _network.Advance(70);
        Assert.IsNotNull(responder.Problem);
        Assert.IsTrue(announcement.IsAnnounced);

        var closing = responder.DisposeAsync().AsTask();
        _network.Advance(1);
        await closing.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.IsNull(cards.Changed);
        Assert.AreEqual(0, _network.Time.ActiveTimers);
    }

    [TestMethod]
    public async Task Cards_are_looked_at_every_minute_when_the_system_does_not_tell_changes()
    {
        var machine = _network.CreateMachine();
        var cards = new SandboxCards(machine) { IsRefused = false, IsWatchRefused = true };
        var responder = new MdnsResponder(new MdnsResponderOptions { HostName = "melody", Network = new MdnsNetwork(machine, cards) });
        var announcement = responder.Add(new MdnsService("lab-pc", "_melody._tcp", 7700));
        responder.Start();
        _network.Advance(1000);
        Assert.IsFalse(announcement.IsAnnounced);
        machine.Plug("eth0", _network.Cable, "192.0.2.1/24");
        _network.Advance(61);
        Assert.IsTrue(announcement.IsAnnounced);
        Assert.IsNull(responder.Problem);

        var closing = responder.DisposeAsync().AsTask();
        _network.Advance(1);
        await closing.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.AreEqual(0, _network.Time.ActiveTimers);
    }

    [TestMethod]
    public async Task Search_ends_well_when_the_system_has_no_answer_for_a_moment()
    {
        _network.CreateMachine("192.0.2.1/24").Announce("melody");
        _network.Advance(10);
        var machine = _network.CreateMachine("192.0.2.2/24");
        var cards = new SandboxCards(machine) { IsRefused = false };
        var search = new MdnsBrowser(new MdnsBrowserOptions { Network = new MdnsNetwork(machine, cards) }).FindAsync("_melody._tcp", TimeSpan.FromSeconds(1));
        cards.IsRefused = true;
        cards.Changed!();
        Assert.HasCount(1, await _network.Time.FinishAsync(search, 1));
    }

    private sealed class SandboxCards(TestMachine machine) : ISystemCards
    {
        internal bool IsRefused { get; set; } = true;

        internal bool IsWatchRefused { get; set; }

        internal int Calls { get; set; }

        internal Action? Changed { get; private set; }

        public MdnsNetworkCard[] Get()
        {
            Calls++;
            return IsRefused ? throw new NetworkInformationException(1) : [.. machine.Network.Cards];
        }

        public void Start(Action changed)
        {
            Assert.IsNull(Changed);
            Changed = IsWatchRefused ? throw new NetworkInformationException(1) : changed;
        }

        public void Stop() => Changed = Changed is null ? throw new InvalidOperationException() : null;
    }

    [TestMethod]
    public void Address_of_the_system_that_is_of_no_use_is_left_out()
    {
        // A system can have such an address for a moment, for example while it waits for one.
        var card = SystemCards.TryCreate(new SystemCard(("0.0.0.0", 0), ("192.0.2.1", 24), ("192.0.2.2", 255), ("fe80::1%7", 64), ("::", 128)));
        Assert.AreEqual("eth0 (192.0.2.1/24, fe80::1/64)", card?.ToString());
        Assert.IsNull(SystemCards.TryCreate(new SystemCard(("0.0.0.0", 0))));
    }

    private sealed class SystemCard(params (string Address, int PrefixLength)[] addresses) : NetworkInterface
    {
        public override string Name => "eth0";

        public override OperationalStatus OperationalStatus => OperationalStatus.Up;

        public override NetworkInterfaceType NetworkInterfaceType => NetworkInterfaceType.Ethernet;

        public override bool SupportsMulticast => true;

        public override IPInterfaceProperties GetIPProperties() => new Properties(addresses);

        private sealed class Properties((string Address, int PrefixLength)[] addresses) : IPInterfaceProperties
        {
            public override UnicastIPAddressInformationCollection UnicastAddresses => new Collection([.. addresses.Select(static address => new Information(IPAddress.Parse(address.Address), address.PrefixLength))]);

            public override IPv4InterfaceProperties GetIPv4Properties() => null!;

            public override IPv6InterfaceProperties GetIPv6Properties() => null!;

            public override bool IsDnsEnabled => throw new NotSupportedException();

            public override string DnsSuffix => throw new NotSupportedException();

            public override bool IsDynamicDnsEnabled => throw new NotSupportedException();

            public override MulticastIPAddressInformationCollection MulticastAddresses => throw new NotSupportedException();

            public override IPAddressInformationCollection AnycastAddresses => throw new NotSupportedException();

            public override IPAddressCollection DnsAddresses => throw new NotSupportedException();

            public override GatewayIPAddressInformationCollection GatewayAddresses => throw new NotSupportedException();

            public override IPAddressCollection DhcpServerAddresses => throw new NotSupportedException();

            public override IPAddressCollection WinsServersAddresses => throw new NotSupportedException();
        }

        private sealed class Collection(UnicastIPAddressInformation[] items) : UnicastIPAddressInformationCollection
        {
            public override IEnumerator<UnicastIPAddressInformation> GetEnumerator() => ((IEnumerable<UnicastIPAddressInformation>)items).GetEnumerator();
        }

        private sealed class Information(IPAddress address, int prefixLength) : UnicastIPAddressInformation
        {
            public override IPAddress Address => address;

            public override int PrefixLength => prefixLength;

            public override DuplicateAddressDetectionState DuplicateAddressDetectionState => DuplicateAddressDetectionState.Preferred;

            public override IPAddress IPv4Mask => throw new NotSupportedException();

            public override long AddressPreferredLifetime => throw new NotSupportedException();

            public override long AddressValidLifetime => throw new NotSupportedException();

            public override long DhcpLeaseLifetime => throw new NotSupportedException();

            public override PrefixOrigin PrefixOrigin => throw new NotSupportedException();

            public override SuffixOrigin SuffixOrigin => throw new NotSupportedException();

            public override bool IsDnsEligible => throw new NotSupportedException();

            public override bool IsTransient => throw new NotSupportedException();
        }
    }

    [TestMethod]
    public void Card_that_goes_while_the_socket_works_says_goodbye()
    {
        // The program takes the card out of its list. The network behind it hears it.
        var machine = _network.CreateMachine("192.0.2.1/24");
        var (_, _) = machine.Announce("melody");
        _network.Advance(10);
        _network.Take();
        machine.Network.Update([]);
        Assert.AreEqual(0, machine.OpenSockets);
        string[] goodbyes = ["Answer melody.local A 0 192.0.2.1", "Answer lab-pc._melody._tcp.local Srv 0 melody.local 7700", "Answer lab-pc._melody._tcp.local Txt 0 -", "Answer _melody._tcp.local Ptr 0 lab-pc._melody._tcp.local"];
        CollectionAssert.AreEqual(goodbyes, Records(_network.Take().Single().Bytes));
    }

    [TestMethod]
    public void Card_that_comes_back_at_once_is_used_again()
    {
        // The old one still says goodbye.
        var machine = _network.CreateMachine("192.0.2.1/24");
        var (_, announcement) = machine.Announce("melody");
        for (var i = 0; i < 20; i++)
        {
            _network.Advance(0.9);
            machine.Network.Update([]);
            _network.Advance(0.05 * i);
            machine.Plug("eth0", _network.Cable, "192.0.2.1/24");
        }
        _network.Advance(2);
        Assert.IsTrue(announcement.IsAnnounced);
        Assert.AreEqual(1, machine.OpenSockets);
    }

    [TestMethod]
    public void New_address_is_announced_and_the_name_stays()
    {
        // RFC 6762, section 8.4
        var machine = _network.CreateMachine("192.0.2.1/24");
        var (_, announcement) = machine.Announce("melody");
        _network.Advance(10);
        _network.Take();

        // One more
        machine.Plug("eth0", _network.Cable, "192.0.2.1/24", "192.0.2.77/24");
        Assert.IsTrue(announcement.IsAnnounced);
        _network.Advance(10);
        CollectionAssert.AreEqual((string[])["Answer melody.local A 120 192.0.2.1", "Answer melody.local A 120 192.0.2.77"], Records(_network.Take()[0].Bytes)[..2]);

        // The old one goes. The cache-flush bit removes it from the lists of the others.
        machine.Plug("eth0", _network.Cable, "192.0.2.77/24");
        Assert.IsTrue(announcement.IsAnnounced);
        _network.Advance(10);
        CollectionAssert.AreEqual((string[])["Answer melody.local A 120 192.0.2.77"], Records(_network.Take()[0].Bytes)[..1]);

        // The other kind comes. Its network does not know us yet.
        machine.Plug("eth0", _network.Cable, "192.0.2.77/24", "fe80::1/64");
        _network.Advance(10);
        var messages = _network.Take();
        CollectionAssert.AreEqual((string[])["Answer melody.local A 120 192.0.2.77", "Answer melody.local Aaaa 120 fe80::1"], Records(messages.First(static message => message.Source.IsIPv4).Bytes)[..2]);
        Assert.StartsWith("Authority", Records(messages.First(static message => !message.Source.IsIPv4).Bytes)[0]);
    }

    [TestMethod]
    public void New_address_does_not_tell_again_which_kinds_are_missing()
    {
        var machine = _network.CreateMachine("192.0.2.1/24");
        machine.Announce("melody");
        _network.Advance(10);
        _network.Take();
        for (var i = 0; i < 10; i++)
        {
            // That there is no IPv6 address goes to the group once in a second. The inspector checks it.
            _network.Send("192.0.2.9", 5353, Ask("melody", DnsType.Aaaa));
            _network.Advance(0.05);
            machine.Plug("eth0", _network.Cable, "192.0.2.1/24", $"192.0.2.{100 + i}/24");
        }
        Assert.Contains("Answer melody.local Nsec 120 A", _network.Take().SelectMany(static message => Records(message.Bytes)));
    }

    [TestMethod]
    public void Last_address_of_a_kind_is_taken_back()
    {
        // The record that says which types there are is not enough: Avahi 0.8 gives the old address to its programs until its lifetime ends.
        const string goodbye = "Answer melody.local A 0 192.0.2.1";
        var machine = _network.CreateMachine("192.0.2.1/24", "fe80::1/64");
        var (_, announcement) = machine.Announce("melody");
        _network.Advance(10);
        _network.Take();

        machine.Plug("eth0", _network.Cable, "fe80::1/64");
        _network.Advance(10);
        Assert.IsTrue(announcement.IsAnnounced);
        var sent = _network.Take();
        Assert.AreEqual(2, sent.Count(static message => !message.Source.IsIPv4 && Records(message.Bytes).Contains(goodbye)), "One of them can be lost");
        Assert.AreEqual(1, sent.Count(static message => message.Source.IsIPv4), "Those with IPv4 alone hear it while the socket still works");
        // Many keep one list for IPv4 and IPv6. The service is still there, so nobody may forget it.
        string[] goodbyes = [.. sent.SelectMany(static message => Records(message.Bytes)).Where(static record => record.Contains(" 0 ", StringComparison.Ordinal)).Distinct()];
        CollectionAssert.AreEqual((string[])[goodbye], goodbyes);

        // It comes back, and goes, and comes back before the others were told twice. They must not forget it after that.
        machine.Plug("eth0", _network.Cable, "192.0.2.1/24", "fe80::1/64");
        _network.Advance(10);
        machine.Plug("eth0", _network.Cable, "fe80::1/64");
        _network.Advance(0.5);
        machine.Plug("eth0", _network.Cable, "192.0.2.1/24", "fe80::1/64");
        _network.Advance(10);
        Assert.IsTrue(announcement.IsAnnounced);
        var last = _network.Take().Where(static message => !message.Source.IsIPv4).SelectMany(static message => Records(message.Bytes)).Last(static record => record.StartsWith("Answer melody.local A ", StringComparison.Ordinal));
        Assert.AreEqual("Answer melody.local A 120 192.0.2.1", last);
    }

    [TestMethod]
    public void Card_in_another_network_asks_again()
    {
        var machine = _network.CreateMachine("192.0.2.1/24");
        var (_, announcement) = machine.Announce("melody");
        _network.Advance(10);
        _network.Take();
        machine.Plug("eth0", _network.CreateCable(), "198.51.100.1/24");
        Assert.IsFalse(announcement.IsAnnounced);
        _network.Advance(10);
        Assert.IsTrue(announcement.IsAnnounced);
        CollectionAssert.AreEqual((string[])["Authority", "Authority", "Authority", "Answer", "Answer", "Answer"], _network.Take().Select(static message => Records(message.Bytes)[0].Split(' ')[0]).ToArray());
    }

    [TestMethod]
    public void Same_cards_change_nothing()
    {
        var machine = _network.CreateMachine("192.0.2.1/24", "fe80::1/64");
        machine.Announce("melody");
        _network.Advance(10);
        _network.Take();
        machine.Plug("eth0", _network.Cable, "fe80::1/64", "192.0.2.1/24");
        _network.Advance(10);
        Assert.IsEmpty(_network.Take());
        Assert.AreEqual(2, machine.OpenedSockets);
    }

    [TestMethod]
    public void Each_network_gets_the_addresses_of_its_card()
    {
        // RFC 6762, section 14. The inspector checks each message.
        var other = _network.CreateCable();
        var machine = _network.CreateMachine("192.0.2.1/24");
        machine.Plug("eth1", other, "198.51.100.1/24");
        var (responder, announcement) = machine.Announce("melody");
        _network.Advance(10);
        Assert.IsTrue(announcement.IsAnnounced);
        Assert.AreEqual("melody", responder.HostName);
        Assert.HasCount(6, _network.Take().Where(message => message.Cable == other).ToArray());

        // Another machine in one of the networks has the name: the machine has the same new one in both of them, and the other network forgets the old one.
        _network.Send("192.0.2.9", 5353, Answer(A("melody", "192.0.2.9")));
        _network.Sent += Defend;
        _network.Advance(20);
        Assert.AreEqual("melody-2", responder.HostName);
        var records = _network.Take().Where(message => message.Cable == other).SelectMany(static message => Records(message.Bytes)).ToArray();
        CollectionAssert.Contains(records, "Answer melody.local A 0 198.51.100.1");
        CollectionAssert.Contains(records, "Answer melody-2.local A 120 198.51.100.1");
        CollectionAssert.Contains(records, "Answer lab-pc._melody._tcp.local Srv 120 melody-2.local 7700");

        void Defend(WireMessage message)
        {
            if (message.Socket is not null && message.Cable == _network.Cable && Records(message.Bytes).Any(static record => record.StartsWith("Authority melody.", StringComparison.Ordinal))) _network.Send("192.0.2.9", 5353, Answer(A("melody", "192.0.2.9")));
        }
    }

    [TestMethod]
    public void Two_cards_in_the_same_network_are_no_conflict()
    {
        // RFC 6762, section 14: a notebook with a cable and with a radio
        var machine = _network.CreateMachine("192.0.2.1/24");
        machine.Plug("wlan0", _network.Cable, "192.0.2.2/24");
        var (responder, announcement) = machine.Announce("melody");
        _network.Advance(60);
        Assert.AreEqual("melody", responder.HostName);
        Assert.AreEqual("lab-pc", announcement.Name);
        Assert.IsTrue(announcement.IsAnnounced);
        Assert.IsLessThan(30, _network.Take().Length, "Both cards do not answer each other for ever");

        // The one who asks hears both addresses.
        _network.Send("192.0.2.9", 5353, Ask("melody", DnsType.A));
        _network.Advance(10);
        var records = _network.Take()[1..].SelectMany(static message => Records(message.Bytes)).ToHashSet();
        Assert.IsTrue(records.IsSupersetOf(["Answer melody.local A 120 192.0.2.1", "Answer melody.local A 120 192.0.2.2"]));
        _network.Advance(600);
        Assert.IsEmpty(_network.Take());
        Assert.AreEqual("melody", responder.HostName);
    }

    [TestMethod]
    public void Card_in_the_same_network_corrects_what_the_other_one_says()
    {
        var machine = _network.CreateMachine("192.0.2.1/24");
        machine.Plug("wlan0", _network.Cable, "192.0.2.2/24");
        var (_, announcement) = machine.Announce("melody");
        _network.Advance(60);
        _network.Take();

        // The new address replaces all older ones of the name (RFC 6762, sections 10.2 and 14).
        machine.Plug("wlan0", _network.Cable, "192.0.2.2/24", "fe80::2/64");
        _network.Advance(0.5);
        CollectionAssert.Contains(TakeFromCable(), "melody.local A 120 192.0.2.1");
        _network.Advance(60);
        _network.Take();

        // The goodbye for the last one does the same for those who do not look at the lifetime first.
        machine.Plug("wlan0", _network.Cable, "fe80::2/64");
        _network.Advance(0.5);
        CollectionAssert.Contains(TakeFromCable(), "melody.local A 120 192.0.2.1");
        _network.Advance(60);
        _network.Take();
        machine.Plug("wlan0", _network.Cable, "192.0.2.2/24");
        _network.Advance(60);
        _network.Take();

        // The program takes one card out of its list, and it says goodbye. But the service is still there.
        machine.Network.Update(machine.Network.Cards.Where(static card => card.Name == "eth0"));
        _network.Advance(0.5);
        var records = TakeFromCable();
        string[] expected = ["melody.local A 120 192.0.2.1", "lab-pc._melody._tcp.local Srv 120 melody.local 7700", "lab-pc._melody._tcp.local Txt 4500 -", "_melody._tcp.local Ptr 4500 lab-pc._melody._tcp.local"];
        CollectionAssert.IsSubsetOf(expected, records, string.Join('\n', records));
        _network.Advance(10);
        CollectionAssert.IsSubsetOf(expected, TakeFromCable(), "It is told again, because a message can be lost");
        Assert.IsTrue(announcement.IsAnnounced);
        _network.Advance(600);
        Assert.IsEmpty(_network.Take());

        string[] TakeFromCable() => [.. _network.Take().Where(static message => message.Socket!.CardName == "eth0").SelectMany(static message => Records(message.Bytes)).Select(static record => record[(record.IndexOf(' ') + 1)..])];
    }

    [TestMethod]
    public void Many_cards_in_the_same_network_are_no_conflict()
    {
        // Our own messages come back over each of the other cards, and many of them are on their way at the same moment.
        _network.Cable.MaxDelay = TimeSpan.FromMilliseconds(100);
        var machine = _network.CreateMachine();
        for (var i = 0; i < 60; i++) machine.Plug($"eth{i}", _network.Cable, $"192.0.2.{i + 1}/24", $"fe80::{i + 1:x}/64");
        var (responder, _) = machine.Announce("melody");
        _network.Advance(60);
        Assert.AreEqual("melody", responder.HostName);
        Assert.IsNull(responder.Problem);
    }

    [TestMethod]
    public void Bridge_that_sends_our_messages_back_is_no_conflict()
    {
        // A radio network and a cable that are connected twice, or a proxy
        var machine = _network.CreateMachine("192.0.2.1/24");
        var (responder, announcement) = machine.Announce("melody");
        _network.Sent += message =>
        {
            if (message.Socket is not null) _network.Time.Plan(TimeSpan.FromMilliseconds(3), () => _network.Send("192.0.2.200", 5353, message.Bytes));
        };
        _network.Advance(60);
        Assert.AreEqual("melody", responder.HostName);
        Assert.AreEqual("lab-pc", announcement.Name);
        Assert.IsTrue(announcement.IsAnnounced);
    }

    [TestMethod]
    public void Card_that_does_not_work_is_tried_again()
    {
        var machine = _network.CreateMachine("192.0.2.1/24");
        machine.OpenErrors["eth0"] = SocketError.AddressAlreadyInUse;
        var (responder, announcement) = machine.Announce("melody");
        Assert.AreEqual("The network card eth0 cannot be used with IPv4: another program uses the port 5353 and does not share it", responder.Problem);
        _network.Advance(3600);
        // After 1, 2, 4, 8, 16 and 32 seconds, and then each minute
        Assert.IsTrue(machine.OpenedSockets is > 60 and < 70, $"{machine.OpenedSockets} attempts in an hour");
        machine.OpenErrors.Clear();
        _network.Advance(62);
        Assert.IsNull(responder.Problem);
        Assert.IsTrue(announcement.IsAnnounced);
    }

    [TestMethod]
    [DataRow("fe80::1/64", DisplayName = "Of the other kind")]
    [DataRow("192.0.2.77/24", DisplayName = "Of the same kind")]
    public void Card_that_does_not_work_yet_can_get_another_address(string address)
    {
        // As on Linux, which checks an IPv6 address for a second or two before it can be used.
        var machine = _network.CreateMachine("192.0.2.1/24");
        machine.OpenErrors["eth0"] = SocketError.AddressNotAvailable;
        var (_, announcement) = machine.Announce("melody");
        _network.Advance(0.5);
        machine.Plug("eth0", _network.Cable, "192.0.2.1/24", address);
        _network.Advance(0.1);
        machine.OpenErrors.Clear();
        _network.Advance(10);
        Assert.IsTrue(announcement.IsAnnounced);
        Assert.IsTrue(_network.Take().Any(static message => message.Source.IsIPv4), "It was silent for ever with IPv4");
    }

    [TestMethod]
    [DataRow(false, DisplayName = "It has worked in between")]
    [DataRow(true, DisplayName = "It has other addresses now")]
    public void Old_problem_of_a_card_does_not_make_the_next_attempt_late(bool hasNewAddress)
    {
        var machine = _network.CreateMachine("192.0.2.1/24");
        machine.OpenErrors["eth0"] = SocketError.AddressNotAvailable;
        var (_, announcement) = machine.Announce("melody");
        _network.Advance(3600); // It is tried once in a minute now.
        if (hasNewAddress)
        {
            machine.Plug("eth0", _network.Cable, "192.0.2.2/24");
            _network.Advance(0.1);
        }
        else
        {
            machine.OpenErrors.Clear();
            _network.Advance(70);
            Assert.IsTrue(announcement.IsAnnounced);
            machine.SendErrors["eth0"] = SocketError.NetworkUnreachable;
            _network.Send("192.0.2.9", 5353, Ask(Service, DnsType.Srv));
            _network.Advance(0.5);
        }
        Assert.IsFalse(announcement.IsAnnounced);
        machine.OpenErrors.Clear();
        machine.SendErrors.Clear();
        _network.Advance(5);
        Assert.IsTrue(announcement.IsAnnounced);
    }

    [TestMethod]
    public void Card_that_does_not_work_does_not_disturb_the_others()
    {
        var other = _network.CreateCable();
        var machine = _network.CreateMachine("192.0.2.1/24");
        machine.Plug("eth1", other, "198.51.100.1/24");
        machine.OpenErrors["eth1"] = SocketError.AccessDenied;
        var (responder, announcement) = machine.Announce("melody");
        _network.Advance(10);
        Assert.IsTrue(announcement.IsAnnounced);
        Assert.StartsWith("The network card eth1 cannot be used with IPv4: ", responder.Problem);
    }

    [TestMethod]
    public void Card_that_cannot_send_begins_again()
    {
        var machine = _network.CreateMachine("192.0.2.1/24");
        var (responder, announcement) = machine.Announce("melody");
        _network.Advance(10);
        machine.SendErrors["eth0"] = SocketError.NetworkUnreachable;
        _network.Send("192.0.2.9", 5353, Ask(Service, DnsType.Srv));
        _network.Advance(0.5);
        Assert.IsFalse(announcement.IsAnnounced);
        Assert.StartsWith("The network card eth0 cannot be used with IPv4: ", responder.Problem);
        Assert.AreEqual(0, machine.OpenSockets);
        for (var i = 0; i < 200; i++)
        {
            // Linux opens a socket for an IPv6 address that it still checks, and refuses to send from it. The problem must not come and go then.
            _network.Advance(0.05);
            Assert.IsNotNull(responder.Problem);
        }
        Assert.IsFalse(announcement.IsAnnounced);
        machine.SendErrors.Clear();
        _network.Take();
        _network.Advance(20);
        Assert.IsTrue(announcement.IsAnnounced);
        Assert.IsNull(responder.Problem);
        Assert.StartsWith("Authority", Records(_network.Take()[0].Bytes)[0], "The card was away, so the names are asked for again");
    }

    [TestMethod]
    public void Computer_that_has_slept_asks_again()
    {
        // RFC 6762, section 8: also after sleep
        var (_, announcement) = _network.CreateMachine("192.0.2.1/24").Announce("melody");
        _network.Advance(10);
        _network.Take();
        _network.Time.Sleep(TimeSpan.FromSeconds(30));
        _network.Send("192.0.2.9", 5353, Ask("other", DnsType.A));
        _network.Advance(1);
        Assert.HasCount(1, _network.Take(), "The clock was only corrected");
        _network.Time.Sleep(TimeSpan.FromHours(8));
        _network.Send("192.0.2.9", 5353, Ask("other", DnsType.A));
        Assert.IsTrue(announcement.IsAnnounced);
        _network.Advance(0.01);
        Assert.IsFalse(announcement.IsAnnounced);
        _network.Advance(10);
        Assert.IsTrue(announcement.IsAnnounced);
        Assert.HasCount(7, _network.Take());
        // The clock is set back, for example by the program that sets it from the network.
        _network.Time.Sleep(TimeSpan.FromHours(-8));
        _network.Send("192.0.2.9", 5353, Ask("other", DnsType.A));
        _network.Advance(10);
        Assert.IsTrue(announcement.IsAnnounced);
        Assert.HasCount(1, _network.Take());
    }

    [TestMethod]
    public void Clock_that_is_corrected_all_the_time_is_no_sleep()
    {
        _network.CreateMachine("192.0.2.1/24").Announce("melody");
        _network.Advance(10);
        _network.Take();
        for (var i = 0; i < 200; i++)
        {
            _network.Time.Sleep(TimeSpan.FromSeconds(1));
            _network.Send("192.0.2.9", 5353, Ask("other", DnsType.A));
            _network.Advance(1);
        }
        Assert.HasCount(200, _network.Take(), "We say nothing");
    }

    [TestMethod]
    public void Question_of_a_machine_with_many_addresses_has_those_that_fit()
    {
        // Both sides compare what was sent (RFC 6762, section 8.2). A record that is only known here would let both of them win.
        _network.CreateMachine([.. Enumerable.Range(1, 60).Select(static i => $"2001:db8::{i:x}0/64")]).Announce("melody");
        _network.Advance(0.3);
        var records = Records(_network.Take()[0].Bytes).Where(static record => record.Contains(" Aaaa ", StringComparison.Ordinal)).ToArray();
        Assert.IsTrue(records.Length is > 30 and < 60, $"{records.Length} of 60 addresses");
        DnsRecord[] wanted = [.. records.Select(static record => A("melody", record.Split(' ')[^1]))];

        // The same as ours, and one more. It is less than our next one, which nobody knows.
        _network.Send("fe80::9", 5353, Ask([("melody", DnsType.Any)], wanted: [.. wanted, A("melody", $"2001:db8::{records.Length:x}1")]));
        _network.Advance(0.9);
        Assert.IsFalse(_network.Take().Any(static message => message.Socket is not null && Records(message.Bytes).Any(static record => record.Contains(" melody.local Aaaa ", StringComparison.Ordinal))), "The other one has more, so it wins");
    }

    [TestMethod]
    [DataRow(200, 1, 70)]
    [DataRow(64, 101, 5, DisplayName = "As many as there are bits for those that are known, and the asker knows none")]
    public void Many_addresses_are_all_told(int count, int firstKnown, int knownCount)
    {
        var addresses = Enumerable.Range(1, count).Select(static i => $"192.0.2.{i}/24").ToArray();
        var (_, announcement) = _network.CreateMachine(addresses).Announce("melody");
        _network.Advance(10);
        Assert.IsTrue(announcement.IsAnnounced);
        _network.Take();
        _network.Send("192.0.2.222", 5353, Ask([("melody", DnsType.A)], known: [.. Enumerable.Range(firstKnown, knownCount).Select(static i => A("melody", $"192.0.2.{i}"))]));
        _network.Advance(1);
        Assert.AreEqual(count, _network.Take()[1..].Sum(static message => Records(message.Bytes).Count(static record => record.StartsWith("Answer melody.local A", StringComparison.Ordinal))));
    }
}
