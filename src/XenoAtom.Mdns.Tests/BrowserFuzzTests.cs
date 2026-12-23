// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Net.Sockets;
using XenoAtom.Mdns.Protocol;
using XenoAtom.Mdns.Sockets;
using static XenoAtom.Mdns.Tests.MessageText;

namespace XenoAtom.Mdns.Tests;

/// <summary>Strangers who answer the questions of a browser with everything they can think of, in a bad network with cards that come and go.</summary>
[TestClass]
public class BrowserFuzzTests
{
    private const string Type = "_http._tcp";

    public required TestContext TestContext { get; set; }

    [TestMethod]
    public void Browser_survives_everything() => Fuzz.Run(TestContext, 100, static random =>
    {
        const int Count = 400;
        var network = new TestNetwork(random.Next()) { IsRecording = false };
        network.Cable.Loss = random.Next(3) * 0.2;
        network.Cable.Copies = random.Next(3) * 0.2;
        network.Cable.MaxDelay = TimeSpan.FromMilliseconds(random.Next(3) * 100);
        network.CreateMachine("192.0.2.1/24", "fe80::1/64").Announce("melody", type: Type, text: new MdnsTextEntry("key", "right"));
        var pc = network.CreateMachine();
        PlugAny();

        // Strangers see the questions, so they know the number and the port.
        List<(Peer Source, ushort Id)> questions = [];
        var questionCount = 0;
        network.Sent += message =>
        {
            if (message.Socket is not { IsResponder: false }) return;
            questionCount++;
            questions.Add((message.Source, (ushort)((message.Bytes[0] << 8) | message.Bytes[1])));
            if (questions.Count > 20) questions.RemoveAt(0);
        };

        var generator = new MessageGenerator(random);
        generator.Names.Add(Name(Type));
        foreach (var name in (string[])["lab-pc", "x", "打印机", "\u0007"])
        {
            var instance = DnsName.Create(name, Name(Type));
            generator.Names.Add(instance);
            for (var ttl = 0u; ttl <= 10; ttl += 5)
            {
                generator.Records.Add(DnsRecord.CreatePointer(Name(Type), ttl, instance));
                generator.Records.Add(DnsRecord.CreateService(instance, ttl, random.Next(3), Name(random.Next(2) == 0 ? "host" : "melody")));
                generator.Records.Add(DnsRecord.CreateText(instance, ttl, [new MdnsTextEntry("a", $"{ttl}")]));
                generator.Records.Add(A("host", $"192.0.2.{ttl}", ttl));
                generator.Records.Add(A("host", $"fe80::{ttl}", ttl));
            }
        }

        List<BrowserCore> watches = [], searches = [];
        var lists = new Dictionary<BrowserCore, MdnsInstance[]>();
        for (var i = random.Next(1, 3); i > 0; i--) watches.Add(Begin(BrowserQuestion.CreateForType(Type, "type"), null));
        for (var i = 0; i < Count; i++)
        {
            switch (random.Next(40))
            {
                case 0:
                    PlugAny();
                    break;
                case 1:
                    pc.Unplug("eth0");
                    break;
                case 2:
                    if (random.Next(2) == 0) pc.SendErrors["eth0"] = SocketError.NetworkDown;
                    else pc.SendErrors.Clear();
                    break;
                case 3:
                    if (random.Next(2) == 0) pc.OpenErrors["eth0"] = SocketError.NetworkDown;
                    else pc.OpenErrors.Clear();
                    break;
                case 4 or 5:
                    searches.Add(Begin(random.Next(2) == 0 ? BrowserQuestion.CreateForType(Type, "type") : BrowserQuestion.CreateForInstance("lab-pc", "name", Type, "type"), TimeSpan.FromSeconds(random.NextDouble() * 5 + 0.001)));
                    break;
                case 6:
                    network.Advance(random.NextDouble() * 10);
                    break;
                default:
                    if (questions.Count == 0) break;
                    var (target, id) = questions[random.Next(questions.Count)];
                    if (random.Next(4) == 0) id = 0;
                    var source = target.IsIPv4 ? new IPAddress([192, 0, 2, (byte)random.Next(1, 6)]) : IPAddress.Parse($"fe80::{random.Next(1, 6)}");
                    var message = generator.Next();
                    if (message.Length > 12 && random.Next(10) != 0)
                    {
                        (message[0], message[1], message[2], message[3]) = ((byte)(id >> 8), (byte)id, 0x84, 0);
                    }
                    network.Cable.Send(new WireMessage(network.Time.Now, network.Cable, null, Peer.Create(source, random.Next(20) == 0 ? 5000 : Peer.MdnsPort), target, message.ToArray()));
                    break;
            }
            network.Advance(random.Next(3) switch { 0 => 0, 1 => random.NextDouble() * 0.05, _ => random.NextDouble() * 0.5 });
            ReadLists();
        }
        Assert.IsLessThan((network.Time.Now.TotalSeconds + 1) * 100 * (watches.Count + searches.Count), questionCount);

        // When all is well again, only the right one is left.
        network.Cable.Loss = network.Cable.Copies = 0;
        network.Cable.MaxDelay = TimeSpan.Zero;
        pc.OpenErrors.Clear();
        pc.SendErrors.Clear();
        pc.Plug("eth0", network.Cable, "192.0.2.50/24", "fe80::50/64");
        network.Advance(100);
        ReadLists();
        foreach (var watch in watches)
        {
            var list = lists[watch];
            Assert.AreEqual("lab-pc._http._tcp at 192.0.2.1:7700", list.Single().ToString());
            Assert.AreEqual("key=right", string.Join(", ", list[0].Text));
            Assert.AreEqual($"192.0.2.1, fe80::1%{pc.Network.Cards.Single().Index}", string.Join(", ", list[0].Addresses));
            watch.Dispose();
        }
        foreach (var search in searches)
        {
            Assert.IsTrue(search.Result.IsCompleted);
            if (search.Result.Exception is not { } exception) Check(search.Result.Result);
            else Assert.AreEqual(SocketError.NetworkDown, ((SocketException)exception.InnerException!).SocketErrorCode);
        }
        Assert.AreEqual(0, pc.OpenSockets);
        return Count;

        BrowserCore Begin(BrowserQuestion question, TimeSpan? duration)
        {
            var core = new BrowserCore(pc.Network, question, duration, TimeSpan.FromSeconds(random.Next(1, 20)));
            core.Start();
            return core;
        }

        void ReadLists()
        {
            foreach (var watch in watches)
            {
                if (!watch.Lists.TryRead(out var list)) continue;
                Check(list);
                lists[watch] = list;
            }
        }

        void PlugAny()
        {
            List<string> addresses = [];
            if (random.Next(4) != 0) addresses.Add("192.0.2.50/24");
            if (random.Next(2) == 0) addresses.Add("fe80::50/64");
            pc.Plug("eth0", network.Cable, [.. addresses]);
        }
    });

    /// <summary>Checks what a program relies on.</summary>
    private static void Check(MdnsInstance[] list)
    {
        CollectionAssert.AreEqual(list.OrderBy(static instance => instance.Name, StringComparer.OrdinalIgnoreCase).Select(static instance => instance.Name).ToArray(), list.Select(static instance => instance.Name).ToArray());
        foreach (var instance in list)
        {
            Assert.AreEqual(Type, instance.Type);
            Assert.IsTrue(instance.Port is > 0 and < 65536);
            Assert.IsNotEmpty(instance.Addresses);
            Assert.HasCount(instance.Addresses.Count, instance.Addresses.ToHashSet());
            Assert.IsFalse(instance.Addresses.Any(static address => address.IsIPv6Multicast || IPAddress.IsLoopback(address) || address.IsIPv4MappedToIPv6 || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) || (address.IsIPv6LinkLocal && address.ScopeId == 0)));
            foreach (var text in (string[])[instance.Name, instance.HostName, instance.ToString()]) Assert.IsTrue(text.Length > 0 && !text.Any(char.IsControl), text);
        }
    }
}
