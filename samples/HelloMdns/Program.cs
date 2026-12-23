// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

// Announces a service, or lists the services of a type.
//
//   HelloMdns announce "lab-pc" _sample._tcp 7700 version=1
//   HelloMdns list _sample._tcp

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
        default:
            Console.WriteLine("HelloMdns announce <name> <type> <port> [<key>=<value> ...]");
            Console.WriteLine("HelloMdns list <type>");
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

static MdnsTextEntry ParseEntry(string text) => text.IndexOf('=') is > 0 and var index ? new(text[..index], text[(index + 1)..]) : new(text);

// The text was written by a stranger, and a terminal obeys control characters.
static string Clean(string text) => string.Concat(text.Select(static c => char.IsControl(c) ? '\uFFFD' : c));
