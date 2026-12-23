# Find services

```csharp
var browser = new MdnsBrowser();

// All that answer within a second
MdnsInstance[] services = await browser.FindAsync("_sample._tcp", TimeSpan.FromSeconds(1), cancellationToken);

// One of them, as soon as it answers
MdnsInstance? service = await browser.ResolveAsync("lab-pc", "_sample._tcp", TimeSpan.FromSeconds(3), cancellationToken);

// What comes and goes. Each item is the complete list.
await foreach (MdnsInstance[] now in browser.WatchAsync("_sample._tcp", cancellationToken))
{
    Console.WriteLine(string.Join(", ", now.Select(item => item.Name)));
}
```

A browser holds nothing between two calls, so there is nothing to dispose.

## How long to wait

A packet can be lost, above all in a wireless network. The browser asks at once, and again after 1, 2, 4 and 8 seconds. So a search of **1 second** asks only once, and one of **3 seconds** three times.

`WatchAsync` asks again and again, with pauses that grow up to `MdnsBrowserOptions.WatchInterval`: 10 seconds by default, and 1 hour at most.

- A service that comes or changes is seen after this time at the latest.
- One that ends is removed about 6 seconds after the next question, so after this time and 6 seconds at the latest. It is asked for five times again, because an answer can be lost. The same happens to one that says goodbye, or leaves the subtype that is watched.
- An address or a text that nobody tells any more is left out in the same way, but later: after 3 to 8 questions without an answer. This can take two rounds of questions and 15 seconds.
- A program that watches for days, without a person who looks at it, should use some minutes. This keeps the network quiet.

## Connect

`Addresses` has at least one address. The first ones are those that work most often: IPv4, then IPv6, and last those that are only valid on one cable. Try them in this order. `HostName` is for people, because many systems cannot find a name that ends with `.local`.

> [!WARNING]
> **What a browser finds proves nothing, and was written by strangers.** Check who is there when you connect, and clean the texts before you show them. See [Security](security.md).

When two machines claim the same name, `FindAsync` and `WatchAsync` give both. `ResolveAsync` gives the one that was faster. So a program that knows a key of the right machine takes the service whose text has this key:

```csharp
await foreach (var now in browser.WatchAsync("_sample._tcp", cancellationToken))
{
    if (now.FirstOrDefault(item => item.GetText("key") == expectedKey) is { } right) return right;
}
```
