// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Net;
using System.Net.Sockets;
using XenoAtom.Mdns.Sockets;

namespace XenoAtom.Mdns.Tests;

/// <summary>A message on a cable.</summary>
/// <param name="Time">When it was sent.</param>
/// <param name="Cable">Where it was sent.</param>
/// <param name="Socket">The socket of the library, or <see langword="null"/> when the test itself has sent it.</param>
/// <param name="Source">The address and the port of the sender.</param>
/// <param name="Target">Who gets it, or <see langword="null"/> for the group.</param>
/// <param name="Bytes">The message.</param>
internal sealed record WireMessage(TimeSpan Time, Cable Cable, TestSocket? Socket, Peer Source, Peer? Target, byte[] Bytes);

/// <summary>A network, to which cards are connected. It loses, doubles and delays messages.</summary>
internal sealed class Cable(TestNetwork network)
{
    internal List<TestSocket> Sockets { get; } = [];

    /// <summary>Other networks that are connected with this one by a bridge.</summary>
    internal List<Cable> Bridges { get; } = [];

    /// <summary>The part of the messages that is lost, from 0 to 1. Each receiver loses other ones.</summary>
    internal double Loss { get; set; }

    /// <summary>The part of the messages that arrives twice.</summary>
    internal double Copies { get; set; }

    /// <summary>The longest time that a message needs. With more than 0, a later one can arrive first.</summary>
    internal TimeSpan MaxDelay { get; set; }

    internal void Send(WireMessage message)
    {
        network.OnSent(message);
        Deliver(message);
        foreach (var bridge in Bridges) bridge.Deliver(message);
    }

    private void Deliver(WireMessage message)
    {
        if (message.Target is { } target)
        {
            // A direct message to the shared port arrives at one of the programs on Windows. The others listen only to the group.
            var receiver = Sockets.FindLast(socket => socket.Address.Address == target.Address && socket.Address.IsIPv4 == target.IsIPv4 && (socket.IsResponder ? target.Port == Peer.MdnsPort && !socket.IsGroupOnly : socket.Address.Port == target.Port));
            if (receiver is not null) Deliver(message, receiver);
            return;
        }
        foreach (var socket in Sockets.ToArray())
        {
            if (socket.IsResponder && socket.Address.IsIPv4 == message.Source.IsIPv4) Deliver(message, socket);
        }
    }

    private void Deliver(WireMessage message, TestSocket receiver)
    {
        // Nothing is lost inside of a machine.
        var isLocal = receiver.Machine == message.Socket?.Machine && receiver.CardName == message.Socket.CardName;
        if (!isLocal && network.Random.NextDouble() < Loss) return;
        for (var i = !isLocal && network.Random.NextDouble() < Copies ? 2 : 1; i > 0; i--)
        {
            network.Time.Plan(isLocal ? TimeSpan.Zero : MaxDelay * network.Random.NextDouble(), () => receiver.Receive(message));
        }
    }
}

/// <summary>
/// Many machines with many cards in memory, with the clock of the test. The same seed gives the same run.
/// </summary>
internal sealed class TestNetwork
{
    internal TestNetwork(int seed = 1)
    {
        Random = new Random(seed);
        Cable = CreateCable();
    }

    internal ManualTime Time { get; } = new();

    internal Random Random { get; }

    /// <summary>Gets the cable that most tests use.</summary>
    internal Cable Cable { get; }

    /// <summary>Checks each message that the library sends.</summary>
    internal WireInspector Inspector { get; } = new();

    /// <summary>Gets what was sent, when <see cref="IsRecording"/> says so.</summary>
    internal List<WireMessage> Messages { get; } = [];

    internal bool IsRecording { get; set; } = true;

    internal long MessageCount { get; private set; }

    internal long ByteCount { get; private set; }

    /// <summary>Occurs for each message, before it arrives anywhere.</summary>
    internal event Action<WireMessage>? Sent;

    /// <summary>Gets all responders that were created.</summary>
    internal List<MdnsResponder> Responders { get; } = [];

    internal Cable CreateCable() => new(this);

    /// <summary>Creates a machine without a card.</summary>
    internal TestMachine CreateMachine(bool isWindows = false) => new(this, isWindows);

    /// <summary>Creates a machine with one card on <see cref="Cable"/>.</summary>
    internal TestMachine CreateMachine(params string[] addresses)
    {
        var machine = CreateMachine();
        machine.Plug("eth0", Cable, addresses);
        return machine;
    }

    /// <summary>Moves the clock, and checks that nothing was wrong meanwhile.</summary>
    internal void Advance(double seconds)
    {
        Time.Advance(seconds);
        Check();
    }

    /// <summary>Checks that no message has broken a rule, and that no responder had an error inside.</summary>
    internal void Check()
    {
        Assert.AreEqual("", string.Join('\n', Inspector.Errors));
        foreach (var responder in Responders)
        {
            if (responder.Problem?.Contains("An error in", StringComparison.Ordinal) == true) Assert.Fail(responder.Problem);
        }
    }

    /// <summary>Gets what was sent since the last call.</summary>
    internal WireMessage[] Take()
    {
        WireMessage[] messages = [.. Messages];
        Messages.Clear();
        return messages;
    }

    internal void OnSent(WireMessage message)
    {
        MessageCount++;
        ByteCount += message.Bytes.Length;
        if (IsRecording) Messages.Add(message);
        Inspector.Check(message);
        Sent?.Invoke(message);
    }

    /// <summary>Sends a message from somebody who does not use the library.</summary>
    internal void Send(string source, int port, ReadOnlySpan<byte> message, string? target = null, int targetPort = Peer.MdnsPort)
        => Cable.Send(new WireMessage(Time.Now, Cable, null, Peer.Create(IPAddress.Parse(source), port), target is null ? null : Peer.Create(IPAddress.Parse(target), targetPort), message.ToArray()));
}

/// <summary>A machine in a <see cref="TestNetwork"/>. It is the system for the library, with several programs when a test wants it.</summary>
internal sealed class TestMachine : IMdnsSystem
{
    private readonly TestNetwork _network;
    private readonly Dictionary<string, (MdnsNetworkCard Card, Cable Cable)> _cards = [];
    private int _index;

    internal TestMachine(TestNetwork network, bool isWindows)
    {
        _network = network;
        IsWindows = isWindows;
        Network = new MdnsNetwork(this, []);
    }

    /// <summary>Gets whether a responder gets direct messages too, as on Windows.</summary>
    internal bool IsWindows { get; }

    internal MdnsNetwork Network { get; }

    /// <summary>Whether a direct message to a free port only arrives up to 3 seconds after the last question to the group, as with the firewall of Windows. Its documentation says 3 seconds in one place and 4 in another.</summary>
    internal bool HasFirewall { get; set; }

    /// <summary>What the cards say when somebody opens a socket, by the name of the card.</summary>
    internal Dictionary<string, SocketError> OpenErrors { get; } = [];

    /// <summary>What the cards say when somebody sends.</summary>
    internal Dictionary<string, SocketError> SendErrors { get; } = [];

    /// <summary>What nobody expects when a socket is opened.</summary>
    internal Exception? OpenFault { get; set; }

    /// <summary>What nobody expects when something is sent.</summary>
    internal Exception? SendFault { get; set; }

    /// <summary>Gets how many sockets are open.</summary>
    internal int OpenSockets { get; set; }

    /// <summary>Gets how often a socket was opened.</summary>
    internal int OpenedSockets { get; private set; }

    public TimeProvider Time => _network.Time;

    public Random CreateRandom() => new(_network.Random.Next());

    /// <summary>Connects a card, or gives it other addresses.</summary>
    internal void Plug(string name, Cable cable, params string[] addresses)
    {
        _cards[name] = (new MdnsNetworkCard(name, addresses) { Index = _cards.TryGetValue(name, out var old) ? old.Card.Index : ++_index }, cable);
        Update();
    }

    internal void Unplug(string name)
    {
        if (_cards.Remove(name, out var old)) old.Cable.Sockets.RemoveAll(socket => socket.Machine == this && socket.CardName == name);
        Update();
    }

    /// <summary>Creates a browser.</summary>
    internal MdnsBrowser CreateBrowser(double watchInterval = 10) => new(new MdnsBrowserOptions { Network = Network, WatchInterval = TimeSpan.FromSeconds(watchInterval) });

    /// <summary>Creates a responder that is not started.</summary>
    internal MdnsResponder CreateResponder(string hostName)
    {
        var responder = new MdnsResponder(new MdnsResponderOptions { HostName = hostName, Network = Network });
        _network.Responders.Add(responder);
        return responder;
    }

    /// <summary>Creates a responder with one service, and starts it.</summary>
    internal (MdnsResponder Responder, MdnsAnnouncement Announcement) Announce(string hostName, string name = "lab-pc", string type = "_melody._tcp", int port = 7700, params MdnsTextEntry[] text)
    {
        var responder = CreateResponder(hostName);
        var announcement = responder.Add(new MdnsService(name, type, port) { Text = text });
        responder.Start();
        return (responder, announcement);
    }

    MdnsSocket IMdnsSystem.Open(MdnsNetworkCard card, bool isIPv4, bool isResponder, MessageHandler handler)
    {
        OpenedSockets++;
        if (OpenFault is not null) throw OpenFault;
        if (OpenErrors.TryGetValue(card.Name, out var error)) throw new SocketException((int)error);
        if (!_cards.TryGetValue(card.Name, out var entry)) throw new SocketException((int)SocketError.AddressNotAvailable);
        var addresses = card.CardAddresses.ToArray().Where(address => address.IsIPv4 == isIPv4).Select(static address => address.Address).ToArray();
        var address = Array.Find(addresses, static address => address.IsIPv6LinkLocal) ?? addresses[0];
        var socket = new TestSocket(_network, this, entry.Cable, card.Name, Peer.Create(address, isResponder ? Peer.MdnsPort : _network.Random.Next(49152, 65536)), isResponder, handler);
        entry.Cable.Sockets.Add(socket);
        OpenSockets++;
        return socket;
    }

    private void Update() => Network.Update(_cards.Values.Select(static entry => entry.Card));
}

internal sealed class TestSocket(TestNetwork network, TestMachine machine, Cable cable, string cardName, Peer address, bool isResponder, MessageHandler handler) : MdnsSocket
{
    private bool _isClosed;
    private TimeSpan? _lastQuestion;

    internal TestMachine Machine => machine;

    internal string CardName => cardName;

    internal Peer Address => address;

    internal bool IsResponder => isResponder;

    internal MessageHandler Handler => handler;

    /// <summary>Gets what the library uses the socket for. It is the same for the next socket of the same card.</summary>
    internal object User => handler.Target!;

    internal override long Index => machine.Network.Cards.FirstOrDefault(card => card.Name == cardName)?.Index ?? 0;

    internal override bool IsGroupOnly => isResponder && !machine.IsWindows;

    internal override SocketError Send(ReadOnlySpan<byte> message, Peer? target)
    {
        Assert.IsFalse(_isClosed, "A closed socket is not used");
        if (machine.SendFault is not null) throw machine.SendFault;
        if (machine.SendErrors.TryGetValue(cardName, out var error)) return error;
        if (target is null) _lastQuestion = network.Time.Now;
        // A cable that is not there takes everything, as on most systems.
        if (cable.Sockets.Contains(this)) cable.Send(new WireMessage(network.Time.Now, cable, this, target is { } peer ? GetSource(peer) : address, target, message.ToArray()));
        return SocketError.Success;
    }

    /// <summary>A machine with several addresses uses the one in the network of the target.</summary>
    private Peer GetSource(Peer target)
    {
        if (machine.Network.Cards.FirstOrDefault(card => card.Name == cardName) is { } card)
        {
            foreach (var own in card.CardAddresses)
            {
                if (own.Contains(target)) return Peer.Create(own.Address, address.Port);
            }
        }
        return address;
    }

    internal void Receive(WireMessage message)
    {
        if (_isClosed || !cable.Sockets.Contains(this)) return;
        if (machine.HasFirewall && !isResponder && !(network.Time.Now - _lastQuestion <= TimeSpan.FromSeconds(3))) return;
        handler(message.Bytes, message.Source);
    }

    public override void Dispose()
    {
        if (_isClosed) return;
        _isClosed = true;
        machine.OpenSockets--;
        cable.Sockets.Remove(this);
    }
}
