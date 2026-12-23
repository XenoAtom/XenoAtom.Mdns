// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

// Checks XenoAtom.Mdns with the mDNS service of Windows, in both directions:
//
//   dotnet run eng/interop/Windows.cs <distribution of WSL> <path of dotnet in it>
//
// Everything goes over the virtual card between Windows and WSL, with made-up names. Only "Resolve-DnsName" cannot be told
// which card to use, so Windows asks for one of these names on all cards.

#:project ../../src/XenoAtom.Mdns/XenoAtom.Mdns.csproj
#:property PublishAot=false
#:property AllowUnsafeBlocks=true

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using XenoAtom.Mdns;

const string Type = "_mdnstest._tcp";
var distribution = args.Length > 0 ? args[0] : "Alpine";
var linuxDotnet = args.Length > 1 ? args[1] : "dotnet";
var folder = Directory.CreateTempSubdirectory("mdns-interop-").FullName;
var failed = 0;

var system = NetworkInterface.GetAllNetworkInterfaces().First(static card => card.Name.StartsWith("vEthernet (WSL", StringComparison.Ordinal));
var index = system.GetIPProperties().GetIPv4Properties().Index;
var addresses = system.GetIPProperties().UnicastAddresses.Select(static unicast => $"{unicast.Address.ToString().Split('%')[0]}/{unicast.PrefixLength}").ToArray();
var ownIPv4 = system.GetIPProperties().UnicastAddresses.First(static unicast => unicast.Address.AddressFamily == AddressFamily.InterNetwork).Address;
var network = new MdnsNetwork(new MdnsNetworkCard(system.Name, addresses) { Index = index });
var browser = new MdnsBrowser(new MdnsBrowserOptions { Network = network });

var peer = Path.Combine(folder, "Peer.dll");
Run("dotnet", "publish", Path.Combine(GetFolder(), "Peer.cs"), "-c", "Release", "-o", folder);
var linuxPeer = Run("wsl.exe", "-d", distribution, "--", "wslpath", "-a", peer.Replace('\\', '/')).Trim();
var linuxCard = "card=eth0," + string.Join(',', Regex.Matches(Run("wsl.exe", "-d", distribution, "--", "ip", "-o", "address", "show", "dev", "eth0"), @"inet6? (\S+)").Select(static match => match.Groups[1].Value));
Console.WriteLine($"{RuntimeInformation.OSDescription}, .NET {Environment.Version}, WSL {distribution}");

// ---- Our responder in WSL

using (var linux = Start("announce", "mdns-check-linux", "mdns check", Type, "7700", "key=1f"))
{
    Expect("Our responder in WSL announces", "^announced 'mdns check' on 'mdns-check-linux' problem ''", linux.Read);
    var events = Browse();
    Expect("Windows finds it", "^found 'mdns check._mdnstest._tcp.local'", events);
    Expect("Windows knows its host, port, address and text", @"^'mdns check._mdnstest._tcp.local' mdns-check-linux.local 7700 [0-9.]+ \[key=1f\]$", () => Resolve("mdns check"));
    Expect("Resolve-DnsName knows its address", @"^\d+\.\d+\.\d+\.\d+", () => Run("powershell.exe", "-NoProfile", "-Command", "(Resolve-DnsName mdns-check-linux.local -Type A -ErrorAction SilentlyContinue).IPAddress"));
    linux.Write("other");
    Expect("Windows gets a new text", @"\[text=other\]$", () => Resolve("mdns check"));
    linux.Write("stop");
    Expect("Windows hears the goodbye", "^gone 'mdns check._mdnstest._tcp.local'", events);
}

// ---- The service of Windows announces, and ours beside it on the same machine

// Windows gives the addresses of a host only for the name of the computer.
var registration = Register(Environment.MachineName, "mdns check", 1234);
Expect("We find what Windows announces, on the same machine", @"^'mdns check' <computer>.local 1234 \S+ \[a=1\]", Find);
Expect("We find it by its name", @"^'mdns check' <computer>.local 1234 \S+ \[a=1\]", () => Show(browser.ResolveAsync("mdns check", Type, TimeSpan.FromSeconds(1)).GetAwaiter().GetResult()));
Expect("We find it from WSL", @"^'mdns check' <computer>.local 1234 \S+ \[a=1\]", () => RunPeer("find", Type, "1"));
await using (var responder = new MdnsResponder(new MdnsResponderOptions { HostName = "mdns-check-ours", Network = network }))
await using (var second = new MdnsResponder(new MdnsResponderOptions { HostName = "mdns-check-ours", Network = network }))
{
    var announcement = responder.Add(new MdnsService("mdns check", Type, 7701));
    responder.Start();
    Expect("Beside Windows, we take the next name", @"^mdns check \(2\) on mdns-check-ours True $", () => $"{announcement.Name} on {responder.HostName} {announcement.IsAnnounced} {responder.Problem}");
    var secondAnnouncement = second.Add(new MdnsService("mdns check", Type, 7702));
    second.Start();
    // Both have the same addresses, so the name of the host is no conflict.
    Expect("A second one of ours takes the name after it", @"^mdns check \(3\) on mdns-check-ours True $", () => $"{secondAnnouncement.Name} on {second.HostName} {secondAnnouncement.IsAnnounced} {second.Problem}");
    var events = Browse();
    Expect("Windows finds ours on its own machine", @"^found 'mdns check \(2\)._mdnstest._tcp.local'", events);
    Expect("Windows finds the second one too", @"^found 'mdns check \(3\)._mdnstest._tcp.local'", events);
    Expect("Windows knows its host and port", @"^'mdns check \(2\)._mdnstest._tcp.local' mdns-check-ours.local 7701 ", () => Resolve("mdns check (2)"));
    Expect("We find all three on the same machine", @"^'mdns check' .*\n'mdns check \(2\)' .*\n'mdns check \(3\)' ", Find);
    Expect("We find all three from WSL", @"^'mdns check' .*\n'mdns check \(2\)' .*\n'mdns check \(3\)' ", () => RunPeer("find", Type, "1"));
    await announcement.DisposeAsync();
    Expect("Windows hears our goodbye", @"^gone 'mdns check \(2\)._mdnstest._tcp.local'", events);
}
Unregister(registration);
Expect("Nobody is left", "^$", Find);

Directory.Delete(folder, recursive: true);
Console.WriteLine(failed == 0 ? "Passed" : $"{failed} FAILED");
return failed;

// ---- Helpers

// Waits until an output matches, up to 40 seconds.
void Expect(string what, string pattern, Func<string> read)
{
    var watch = Stopwatch.StartNew();
    string output;
    do
    {
        output = read().Replace($"{Environment.MachineName}.local", "<computer>.local", StringComparison.OrdinalIgnoreCase);
        if (Regex.IsMatch(output, pattern, RegexOptions.Multiline))
        {
            Console.WriteLine($"ok      {what}");
            return;
        }
        Thread.Sleep(100);
    }
    while (watch.Elapsed < TimeSpan.FromSeconds(40));
    failed++;
    Console.WriteLine($"FAILED  {what}\n        expected: {pattern}\n        {output.ReplaceLineEndings("\n        ")}");
}

string Find() => string.Join('\n', browser.FindAsync(Type, TimeSpan.FromSeconds(1)).GetAwaiter().GetResult().Select(Show));

static string Show(MdnsInstance? instance) => instance is null ? "" : $"'{instance.Name}' {instance.HostName} {instance.Port} {string.Join(',', instance.Addresses)} [{string.Join(' ', instance.Text)}]";

Tool Start(params string[] arguments) => new("wsl.exe", ["-d", distribution, "--", "env", "-u", "XDG_RUNTIME_DIR", linuxDotnet, linuxPeer, .. arguments, linuxCard]);

string RunPeer(params string[] arguments)
{
    using var tool = Start(arguments);
    return tool.ReadAll();
}

static string Run(string program, params string[] arguments)
{
    using var tool = new Tool(program, arguments);
    return tool.ReadAll();
}

static string GetFolder([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

// ---- The functions of Windows

unsafe Func<string> Browse()
{
    // What has to live as long as the search is never freed.
    var request = (QueryRequest*)NativeMemory.AllocZeroed((nuint)sizeof(QueryRequest));
    *request = new QueryRequest { Version = 1, InterfaceIndex = (uint)index, Name = (char*)Marshal.StringToHGlobalUni($"{Type}.local"), Callback = (delegate* unmanaged<uint, void*, void*, void>)&Callbacks.OnFound };
    Callbacks.Found.Clear();
    Callbacks.Check(Native.DnsServiceBrowse(request, NativeMemory.AllocZeroed(8)));
    return static () => string.Join('\n', Callbacks.Found);
}

unsafe string Resolve(string name)
{
    var request = (QueryRequest*)NativeMemory.AllocZeroed((nuint)sizeof(QueryRequest));
    *request = new QueryRequest { Version = 1, InterfaceIndex = (uint)index, Name = (char*)Marshal.StringToHGlobalUni($"{name}.{Type}.local"), Callback = (delegate* unmanaged<uint, void*, void*, void>)&Callbacks.OnResolved };
    Callbacks.Results.Clear();
    Callbacks.Check(Native.DnsServiceResolve(request, NativeMemory.AllocZeroed(8)));
    return Callbacks.Results.TryTake(out var result, TimeSpan.FromSeconds(5)) ? result : "no answer";
}

unsafe nint Register(string host, string name, ushort port)
{
    var address = BitConverter.ToUInt32(ownIPv4.GetAddressBytes());
    var key = Marshal.StringToHGlobalUni("a");
    var value = Marshal.StringToHGlobalUni("1");
    var request = (RegisterRequest*)NativeMemory.AllocZeroed((nuint)sizeof(RegisterRequest));
    *request = new RegisterRequest { Version = 1, InterfaceIndex = (uint)index, Callback = &Callbacks.OnRegistered, Instance = Native.DnsServiceConstructInstance($"{name}.{Type}.local", $"{host}.local", &address, null, port, 0, 0, 1, &key, &value) };
    Callbacks.Results.Clear();
    Callbacks.Check(Native.DnsServiceRegister(request, null));
    Expect("Windows announces a service", $"^done '{name}", static () => Callbacks.Results.TryTake(out var result, TimeSpan.FromSeconds(20)) ? result : "no answer");
    return (nint)request;
}

unsafe void Unregister(nint request)
{
    Callbacks.Check(Native.DnsServiceDeRegister((RegisterRequest*)request, null));
    Expect("Windows ends it", "^done", static () => Callbacks.Results.TryTake(out var result, TimeSpan.FromSeconds(20)) ? result : "no answer");
}

/// <summary>A program that runs beside the checks.</summary>
internal sealed class Tool : IDisposable
{
    private readonly ConcurrentQueue<string> _lines = [];
    private readonly Process _process;

    internal Tool(string program, IEnumerable<string> arguments)
    {
        _process = new Process { StartInfo = new ProcessStartInfo(program, arguments) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8 } };
        _process.OutputDataReceived += OnLine;
        _process.ErrorDataReceived += OnLine;
        _process.Start();
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
    }

    internal string Read() => string.Join('\n', _lines);

    internal string ReadAll()
    {
        _process.WaitForExit();
        return Read();
    }

    internal void Write(string line) => _process.StandardInput.WriteLine(line);

    public void Dispose()
    {
        if (!_process.HasExited)
        {
            Write("stop");
            _process.WaitForExit(TimeSpan.FromSeconds(10));
        }
        _process.Dispose();
    }

    private void OnLine(object sender, DataReceivedEventArgs e)
    {
        if (e.Data is not null) _lines.Enqueue(e.Data);
    }
}

internal static unsafe class Callbacks
{
    internal static readonly ConcurrentQueue<string> Found = [];
    internal static readonly BlockingResults Results = new();

    internal static void Check(int status)
    {
        const int pending = 9506;
        if (status is not (0 or pending)) throw new System.ComponentModel.Win32Exception(status);
    }

    [UnmanagedCallersOnly]
    internal static void OnFound(uint status, void* context, void* records)
    {
        // DNS_RECORD: the next one, the name, the type, the length, flags, the lifetime, a reserved number, the data
        for (var record = (byte*)records; record is not null; record = *(byte**)record)
        {
            if (*(ushort*)(record + 16) == 12) Found.Enqueue($"{(*(uint*)(record + 24) == 0 ? "gone" : "found")} '{new string(*(char**)(record + 32))}'");
        }
    }

    [UnmanagedCallersOnly]
    internal static void OnResolved(uint status, void* context, void* data)
    {
        var instance = (Instance*)data;
        if (instance is null)
        {
            Results.Add($"nothing ({status})");
            return;
        }
        List<string> text = [];
        for (var i = 0; i < instance->TextCount; i++) text.Add($"{new string(instance->Keys[i])}={new string(instance->Values[i])}");
        Results.Add($"'{new string(instance->Name)}' {new string(instance->Host)} {instance->Port} {(instance->IPv4 is null ? null : new IPAddress(*instance->IPv4))} [{string.Join(' ', text)}]");
    }

    [UnmanagedCallersOnly]
    internal static void OnRegistered(uint status, void* context, Instance* instance) => Results.Add(status == 0 ? $"done '{(instance is null ? null : new string(instance->Name))}'" : $"error {status}");
}

/// <summary>What the functions of Windows give on their threads.</summary>
internal sealed class BlockingResults
{
    private readonly BlockingCollection<string> _results = [];

    internal void Add(string result) => _results.Add(result);

    internal bool TryTake(out string result, TimeSpan timeout) => _results.TryTake(out result!, timeout);

    internal void Clear()
    {
        while (_results.TryTake(out _)) { }
    }
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct QueryRequest
{
    internal uint Version;
    internal uint InterfaceIndex;
    internal char* Name;
    internal void* Callback;
    internal void* Context;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct RegisterRequest
{
    internal uint Version;
    internal uint InterfaceIndex;
    internal Instance* Instance;
    internal delegate* unmanaged<uint, void*, Instance*, void> Callback;
    internal void* Context;
    internal nint Credentials;
    internal int IsUnicast;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Instance
{
    internal char* Name;
    internal char* Host;
    internal uint* IPv4;
    internal byte* IPv6;
    internal ushort Port;
    internal ushort Priority;
    internal ushort Weight;
    internal uint TextCount;
    internal char** Keys;
    internal char** Values;
    internal uint InterfaceIndex;
}

internal static unsafe class Native
{
    [DllImport("dnsapi.dll")]
    internal static extern int DnsServiceBrowse(QueryRequest* request, void* cancel);

    [DllImport("dnsapi.dll")]
    internal static extern int DnsServiceResolve(QueryRequest* request, void* cancel);

    [DllImport("dnsapi.dll", CharSet = CharSet.Unicode)]
    internal static extern Instance* DnsServiceConstructInstance(string name, string host, uint* v4, byte* v6, ushort port, ushort priority, ushort weight, uint count, nint* keys, nint* values);

    [DllImport("dnsapi.dll")]
    internal static extern int DnsServiceRegister(RegisterRequest* request, void* cancel);

    [DllImport("dnsapi.dll")]
    internal static extern int DnsServiceDeRegister(RegisterRequest* request, void* cancel);
}
