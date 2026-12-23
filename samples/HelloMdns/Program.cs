// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

// Announces a service, or lists the services of a type.
//
//   HelloMdns announce "lab-pc" _sample._tcp 7700 version=1
//   HelloMdns list _sample._tcp
//   HelloMdns demo
//
// The demo does both by itself, and only on the loopback address: nothing goes into the network.

using System.Globalization;
using XenoAtom.Mdns;

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop.Cancel();
};

try
{
    switch (args)
    {
        case ["announce", var name, var type, var port, .. var text]:
            await AnnounceAsync(new MdnsService(name, type, int.Parse(port, CultureInfo.InvariantCulture)) { Text = [.. text.Select(ParseEntry)] }, stop.Token);
            break;
        case ["list", var type]:
            await ListAsync(type, stop.Token);
            break;
        case ["demo"]:
            await DemoAsync(stop.Token);
            break;
        default:
            Console.WriteLine("HelloMdns announce <name> <type> <port> [<key>=<value> ...]");
            Console.WriteLine("HelloMdns list <type>");
            Console.WriteLine("HelloMdns demo");
            break;
    }
}
catch (OperationCanceledException) when (stop.IsCancellationRequested)
{
    Console.WriteLine("Stopped");
}
return 0;

static async Task AnnounceAsync(MdnsService service, CancellationToken cancellationToken)
{
    await using var responder = new MdnsResponder();
    var announcement = responder.Add(service);
    responder.Changed += (_, _) => Console.WriteLine(responder.Problem ?? $"'{announcement.Name}' on {responder.HostName}.local{(announcement.IsAnnounced ? "" : ", not announced yet")}");
    responder.Start();
    await Task.Delay(Timeout.Infinite, cancellationToken);
}

static async Task ListAsync(string type, CancellationToken cancellationToken)
{
    var browser = new MdnsBrowser();
    await foreach (var services in browser.WatchAsync(type, cancellationToken))
    {
        Console.WriteLine($"{services.Length} services");
        foreach (var service in services) Console.WriteLine($"  {service} {Clean(string.Join(' ', service.Text))}");
    }
}

static async Task DemoAsync(CancellationToken cancellationToken)
{
    // Two machines want the same name. A program that names its cards itself does it like this, too.
    var network = new MdnsNetwork(new MdnsNetworkCard("loopback", "127.0.0.1/8"));
    await using var first = new MdnsResponder(new MdnsResponderOptions { HostName = "hello-first", Network = network });
    await using var second = new MdnsResponder(new MdnsResponderOptions { HostName = "hello-second", Network = network });
    var firstAnnouncement = first.Add(new MdnsService("lab-pc", "_sample._tcp", 7700) { Text = [new("version", "1")] });
    first.Start();
    await firstAnnouncement.WaitUntilAnnouncedAsync(cancellationToken);
    Console.WriteLine($"The first one is '{firstAnnouncement.Name}'");

    var secondAnnouncement = second.Add(new MdnsService("lab-pc", "_sample._tcp", 7701));
    second.Start();
    await secondAnnouncement.WaitUntilAnnouncedAsync(cancellationToken);
    Console.WriteLine($"The second one is '{secondAnnouncement.Name}'");

    // It ends when both are in the list.
    var browser = new MdnsBrowser(new MdnsBrowserOptions { Network = network });
    await foreach (var services in browser.WatchAsync("_sample._tcp", cancellationToken))
    {
        foreach (var service in services) Console.WriteLine($"Found {service} {Clean(string.Join(' ', service.Text))}");
        if (services.Any(service => service.Name == firstAnnouncement.Name) && services.Any(service => service.Name == secondAnnouncement.Name)) break;
    }
}

static MdnsTextEntry ParseEntry(string text) => text.IndexOf('=') is > 0 and var index ? new(text[..index], text[(index + 1)..]) : new(text);

// The text was written by a stranger, and a terminal obeys control characters.
static string Clean(string text) => string.Concat(text.Select(static c => char.IsControl(c) ? '\uFFFD' : c));
