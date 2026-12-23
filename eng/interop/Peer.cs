// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

// Our side of the checks with other implementations: see run.sh. Each line of the output is one event.
//
//   Peer announce <host> <name> <type> <port> [card=<name>,<address>,...] [<key>=<value> ...]
//   Peer find <type> <seconds>
//   Peer resolve <name> <type> <seconds>
//   Peer watch <type>

#:project ../../src/XenoAtom.Mdns/XenoAtom.Mdns.csproj
#:property PublishAot=false

using System.Globalization;
using System.Runtime.InteropServices;
using XenoAtom.Mdns;

using var stop = new CancellationTokenSource();
using var signal = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
{
    context.Cancel = true;
    stop.Cancel();
});

var network = MdnsNetwork.Default;
if (Array.Find(args, static arg => arg.StartsWith("card=", StringComparison.Ordinal)) is { } card)
{
    var parts = card[5..].Split(',');
    network = new MdnsNetwork(new MdnsNetworkCard(parts[0], parts[1..]));
    args = [.. args.Where(arg => arg != card)];
}
var browser = new MdnsBrowser(new MdnsBrowserOptions { Network = network, WatchInterval = TimeSpan.FromSeconds(2) });

try
{
    switch (args)
    {
        case ["announce", var host, var name, var type, var port, .. var text]:
            await using (var responder = new MdnsResponder(new MdnsResponderOptions { HostName = host, Network = network }))
            {
                string[] subtypes = [.. text.Where(static entry => entry.StartsWith("subtype=", StringComparison.Ordinal)).Select(static entry => entry[8..])];
                var announcement = responder.Add(new MdnsService(name, type, Parse(port))
                {
                    Text = [.. text.Where(static entry => !entry.StartsWith("subtype=", StringComparison.Ordinal)).Select(static entry => entry.Split('=', 2)).Select(static parts => parts.Length == 1 ? new MdnsTextEntry(parts[0]) : new MdnsTextEntry(parts[0], parts[1]))],
                    Subtypes = subtypes,
                });
                responder.Changed += (_, _) => Console.WriteLine($"{(announcement.IsAnnounced ? "announced" : "waiting")} '{announcement.Name}' on '{responder.HostName}' problem '{responder.Problem}'");
                responder.Start();
                // Each line changes the text, and "stop" ends the program.
                _ = Task.Run(async () =>
                {
                    while (await Console.In.ReadLineAsync() is { } line)
                    {
                        if (line == "stop") stop.Cancel();
                        else announcement.SetText([new("text", line)]);
                    }
                });
                await Task.Delay(Timeout.Infinite, stop.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
            Console.WriteLine("closed");
            break;
        case ["find", var type, var seconds]:
            foreach (var instance in await browser.FindAsync(type, TimeSpan.FromSeconds(Parse(seconds)))) Show(instance);
            break;
        case ["resolve", var name, var type, var seconds]:
            if (await browser.ResolveAsync(name, type, TimeSpan.FromSeconds(Parse(seconds))) is { } found) Show(found);
            else Console.WriteLine("nothing");
            break;
        case ["watch", var type]:
            await foreach (var list in browser.WatchAsync(type, stop.Token)) Console.WriteLine($"list: {string.Join(", ", list.Select(static instance => instance.Name))}.");
            break;
        default:
            Console.WriteLine("Look at the beginning of the file for the arguments");
            return 1;
    }
}
catch (OperationCanceledException) when (stop.IsCancellationRequested)
{
}
return 0;

static void Show(MdnsInstance instance) => Console.WriteLine($"'{instance.Name}' {instance.HostName} {instance.Port} {string.Join(',', instance.Addresses)} [{string.Join(' ', instance.Text)}]");

static int Parse(string text) => int.Parse(text, CultureInfo.InvariantCulture);
