// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using XenoAtom.Mdns.Protocol;
using XenoAtom.Mdns.Sockets;
using static XenoAtom.Mdns.Tests.MessageText;

namespace XenoAtom.Mdns.Tests;

/// <summary>Random messages, times, cards and calls of the program at the same time. <see cref="WireInspector"/> checks everything that the responders send.</summary>
[TestClass]
public class ResponderFuzzTests
{
    public required TestContext TestContext { get; set; }

    [TestMethod]
    public void Responders_survive_everything() => Fuzz.Run(TestContext, 100, static random =>
    {
        const int Count = 400;
        var network = new TestNetwork(random.Next()) { IsRecording = false };
        network.Cable.Loss = random.Next(3) * 0.2;
        network.Cable.Copies = random.Next(3) * 0.2;
        network.Cable.MaxDelay = TimeSpan.FromMilliseconds(random.Next(3) * 100);
        var other = network.CreateCable();

        List<(TestMachine Machine, MdnsResponder Responder, List<MdnsAnnouncement> Announcements)> all = [];
        for (var i = 0; i < 3; i++)
        {
            var machine = network.CreateMachine(isWindows: i == 0);
            PlugAny(machine, i);
            var responder = machine.CreateResponder(random.Next(2) == 0 ? "host" : $"host-{i}");
            all.Add((machine, responder, []));
            AddAny(i);
            if (random.Next(4) != 0) responder.Start();
        }

        var generator = new MessageGenerator(random);
        string[] names = ["lab-pc", "lab-pc (2)", "打印机"], types = ["_http._tcp", "_x._udp"];
        foreach (var type in types)
        {
            generator.Names.Add(Name(type));
            generator.Records.Add(Ptr("_services._dns-sd._udp", type));
            foreach (var name in names)
            {
                generator.Names.Add(Name($"{name}.{type}"));
                generator.Records.AddRange(Ptr(type, $"{name}.{type}"), Srv($"{name}.{type}", "host", 80), Srv($"{name}.{type}", "other", 80, 0), Txt($"{name}.{type}"), Txt($"{name}.{type}", "a=1"));
            }
        }
        for (var i = 0; i < 4; i++)
        {
            var host = i == 3 ? "host" : $"host-{i}";
            generator.Names.Add(Name(host));
            generator.Records.AddRange(A(host, "192.0.2.1"), A(host, "192.0.2.2", 0), A(host, "192.0.2.200"));
        }

        for (var i = 0; i < Count; i++)
        {
            var index = random.Next(all.Count);
            var (machine, responder, announcements) = all[index];
            switch (random.Next(40))
            {
                case 0:
                    PlugAny(machine, index);
                    break;
                case 1:
                    machine.Unplug(random.Next(2) == 0 ? "eth0" : "eth1");
                    break;
                case 2:
                    AddAny(index);
                    break;
                case 3:
                    if (announcements.Count == 0) break;
                    var removed = random.Next(announcements.Count);
                    _ = announcements[removed].DisposeAsync();
                    announcements.RemoveAt(removed);
                    break;
                case 4:
                    if (announcements.Count > 0) announcements[random.Next(announcements.Count)].SetText([new("a", $"{random.Next(3)}")]);
                    break;
                case 5:
                    network.Time.Sleep(TimeSpan.FromSeconds(random.Next(-100, 200)));
                    break;
                case 6:
                    if (random.Next(2) == 0) machine.SendErrors["eth0"] = System.Net.Sockets.SocketError.NetworkDown;
                    else machine.SendErrors.Clear();
                    break;
                case 7:
                    if (random.Next(2) == 0) machine.OpenErrors["eth0"] = System.Net.Sockets.SocketError.NetworkDown;
                    else machine.OpenErrors.Clear();
                    break;
                case 8:
                    responder.Start();
                    break;
                case 9:
                    network.Advance(random.NextDouble() * 10);
                    break;
                default:
                    var isIPv4 = random.Next(4) != 0;
                    var source = isIPv4 ? new IPAddress([192, 0, 2, (byte)random.Next(1, 6)]) : IPAddress.Parse($"fe80::{random.Next(1, 6)}");
                    if (random.Next(10) == 0) source = new IPAddress(isIPv4 ? [198, 51, 100, 1] : [0x20, 1, 0xd, 0xb8, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1]);
                    var target = isIPv4 && random.Next(4) == 0 ? Peer.Create(new IPAddress([192, 0, 2, 1]), Peer.MdnsPort) : (Peer?)null;
                    var cable = random.Next(4) == 0 ? other : network.Cable;
                    cable.Send(new WireMessage(network.Time.Now, cable, null, Peer.Create(source, random.Next(3) == 0 ? 5000 : Peer.MdnsPort), target, generator.Next().ToArray()));
                    break;
            }
            network.Advance(random.Next(3) switch { 0 => 0, 1 => random.NextDouble() * 0.05, _ => random.NextDouble() * 0.5 });
        }

        // When nothing is lost any more, each card answers, with each version of IP.
        network.Cable.Loss = network.Cable.Copies = 0;
        network.Cable.MaxDelay = TimeSpan.Zero;
        foreach (var (machine, responder, _) in all)
        {
            machine.OpenErrors.Clear();
            machine.SendErrors.Clear();
            responder.Start();
        }
        network.Advance(120);
        network.IsRecording = true;
        for (var i = 0; i < 4; i++)
        {
            network.Take();
            foreach (var cable in new[] { network.Cable, other })
            {
                foreach (var source in new[] { "192.0.2.200", "fe80::200" })
                {
                    cable.Send(new WireMessage(network.Time.Now, cable, null, Peer.Create(IPAddress.Parse(source), Peer.MdnsPort), null, Ask([.. all.Select(static entry => (entry.Responder.HostName, DnsType.Any))])));
                }
            }
            network.Advance(30);
        }
        var answers = network.Take().Where(static message => message.Socket is not null && Records(message.Bytes).Any(static record => record.StartsWith("Answer", StringComparison.Ordinal))).ToArray();
        foreach (var (machine, _, _) in all)
        {
            foreach (var card in machine.Network.Cards)
            {
                foreach (var isIPv4 in new[] { true, false })
                {
                    if (!card.HasAddress(isIPv4)) continue;
                    Assert.IsTrue(answers.Any(message => message.Socket!.Machine == machine && message.Socket.CardName == card.Name && message.Source.IsIPv4 == isIPv4), $"{card.Name} is silent with {(isIPv4 ? "IPv4" : "IPv6")}");
                }
            }
        }
        network.IsRecording = false;

        // In one network, each one has a name of its own.
        foreach (var (machine, _, _) in all)
        {
            machine.Unplug("eth1");
            machine.Plug("eth0", network.Cable, $"192.0.2.{10 + all.FindIndex(entry => entry.Machine == machine)}/24");
        }
        network.Advance(120);
        // Two can have the same name after a loss. The next traffic shows it.
        for (var i = 0; i < 3; i++)
        {
            network.Send("192.0.2.200", 5353, Ask([("_http._tcp", DnsType.Ptr), ("_x._udp", DnsType.Ptr), .. all.Select(static entry => (entry.Responder.HostName, DnsType.A))]));
            network.Advance(30);
        }
        Assert.HasCount(all.Count, all.Select(static entry => entry.Responder.HostName).ToHashSet());
        var instances = all.SelectMany(static entry => entry.Announcements).ToArray();
        Assert.IsTrue(instances.All(static announcement => announcement.IsAnnounced));
        Assert.HasCount(instances.Length, instances.Select(static announcement => (announcement.Name, announcement.Service.Type)).ToHashSet());

        network.IsRecording = true;
        network.Send("192.0.2.200", 5000, Ask([("_http._tcp", DnsType.Ptr), ("_x._udp", DnsType.Ptr)]));
        network.Advance(2);
        var found = network.Take()[1..].SelectMany(static message => Records(message.Bytes)).Where(static record => record.StartsWith("Answer", StringComparison.Ordinal)).ToArray();
        Assert.HasCount(instances.Length, found.Where(static record => record.Contains(" 10 ", StringComparison.Ordinal)).ToHashSet());

        foreach (var (_, responder, _) in all)
        {
            var closing = responder.DisposeAsync().AsTask();
            network.Advance(1);
            Assert.IsTrue(closing.IsCompletedSuccessfully);
        }
        Assert.IsEmpty(network.Cable.Sockets);
        Assert.IsEmpty(other.Sockets);
        Assert.AreEqual(0, network.Time.ActiveTimers);
        return Count;

        void PlugAny(TestMachine machine, int index)
        {
            List<string> addresses = [];
            if (random.Next(4) != 0) addresses.Add($"192.0.2.{index + 1}/24");
            if (random.Next(4) == 0) addresses.Add($"192.0.2.{index + 1 + 100}/24");
            if (random.Next(2) == 0) addresses.Add($"fe80::{index + 1}/64");
            machine.Plug(random.Next(3) == 0 ? "eth1" : "eth0", random.Next(4) == 0 ? other : network.Cable, [.. addresses]);
        }

        void AddAny(int index)
        {
            var (_, responder, announcements) = all[index];
            if (announcements.Count > 3) return;
            try
            {
                announcements.Add(responder.Add(new MdnsService(random.Next(3) == 0 ? "打印机" : "lab-pc", random.Next(2) == 0 ? "_http._tcp" : "_x._udp", 80 + index) { Subtypes = random.Next(3) == 0 ? ["_sub"] : [] }));
            }
            catch (ArgumentException exception) when (exception.ParamName == "service")
            {
                // It has this one already.
            }
        }
    });
}
