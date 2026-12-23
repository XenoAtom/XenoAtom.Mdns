# Announce a service

```csharp
await using var responder = new MdnsResponder(new MdnsResponderOptions { HostName = "melody-4f2a91c0" });
var announcement = responder.Add(new MdnsService("lab-pc", "_sample._tcp", port: 7700)
{
    Text = [new("version", "1"), new("secure")],
});
responder.Changed += (_, _) => Console.WriteLine(responder.Problem ?? $"{announcement.Name} on {responder.HostName}");
responder.Start();
```

`Start` waits for nothing. It asks the network whether the names are free, which takes about a second, and then announces the services. When there is no network yet, this happens as soon as there is one. A program that wants to wait uses `await announcement.WaitUntilAnnouncedAsync(cancellationToken)`.

One responder can announce many services, and `Add` also works after `Start`.

## Names

There are two names, and both belong to only one machine in the network:

| Name | Where | When it is taken |
| :--- | :--- | :--- |
| The service, such as `lab-pc` | `MdnsAnnouncement.Name` | It becomes `lab-pc (2)`. |
| The machine, such as `melody-4f2a91c0` | `MdnsResponder.HostName` | It becomes `melody-4f2a91c0-2`. |

This can also happen later, for example when two networks are connected. `MdnsResponder.Changed` tells it. Store the new name and use it at the next start, so that the machine keeps it.

- **Give the machine a stable name** when it stays in the network. Without `HostName` it gets another random one at each start.
- **Do not use the plain name of the computer.** Its system may have an mDNS service of its own, such as Avahi, Bonjour or the one of Windows, which already has this name.

The name of a service is for people. It can have spaces and any language, and 63 bytes as UTF-8.

## Types

A type is an underscore, 1 to 15 letters, digits and hyphens, and `._tcp`. Everything that does not use TCP has `._udp`. The [list of IANA](https://www.iana.org/assignments/service-names-port-numbers/service-names-port-numbers.xhtml) has those that exist, and new ones can be registered there.

`Subtypes = ["_printer"]` makes a part of the services easy to find: who looks for `_printer._sub._http._tcp` finds only these, and who looks for `_http._tcp` finds all.

## Text

Keep the text short: what a client has to know **before** it connects, such as a version or the fingerprint of a key. 200 bytes are a good limit, and 1,300 are the largest one. A key has at least one printable ASCII character, and at most 9 are recommended.

`announcement.SetText(...)` replaces the text and tells it to the network. When it changes often, the network hears of it at most every 6 seconds, and always of the last one. So it is not for values that change all the time.

## The end

`DisposeAsync` says goodbye, and the service disappears at once from the lists of the others. On the announcement it ends one service, and on the responder all of them. When a program ends without it, some of the others show the service for up to 75 minutes more.

## When something is wrong

A responder never fails after `Start`. A card can go and come back, and what does not work is tried again. `MdnsResponder.Problem` has a text for a person, for example when another program uses the port 5353 alone.
