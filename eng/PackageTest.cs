// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

// Tests the package as a user gets it: packs the library, and builds and runs a project outside of the repository with it.
//
//   dotnet run eng/PackageTest.cs

using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.CompilerServices;

var root = Path.Combine(Path.GetTempPath(), "XenoAtom.Mdns test " + Guid.NewGuid().ToString("N")[..8]); // With spaces
try
{
    var packages = Path.Combine(root, "packages");
    var project = Path.Combine(root, "My Program");
    Directory.CreateDirectory(project);
    Run(Path.GetFullPath(Path.Combine(GetFolder(), "..")), "pack", Path.Combine("src", "XenoAtom.Mdns"), "-c", "Release", "-o", packages, "--artifacts-path", Path.Combine(root, "artifacts"), "-p:MinVerVersionOverride=0.0.1-test");

    using (var package = ZipFile.OpenRead(Directory.GetFiles(packages, "*.nupkg").Single()))
    {
        foreach (var file in (string[])["lib/net11.0/XenoAtom.Mdns.dll", "lib/net11.0/XenoAtom.Mdns.xml", "readme.md", "XenoAtom.Mdns.png"]) Check(package.GetEntry(file) is not null, $"the package contains {file}");
        using var reader = new StreamReader(package.GetEntry("XenoAtom.Mdns.nuspec")!.Open());
        Check(!reader.ReadToEnd().Contains("<dependency ", StringComparison.Ordinal), "the package has no dependency");
    }

    File.WriteAllText(Path.Combine(root, "nuget.config"), """
        <configuration>
          <packageSources>
            <clear />
            <add key="test" value="packages" />
            <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
          </packageSources>
        </configuration>
        """);
    File.WriteAllText(Path.Combine(project, "My Program.csproj"), """
        <Project Sdk="Microsoft.NET.Sdk">
          <PropertyGroup>
            <TargetFramework>net11.0</TargetFramework>
            <OutputType>Exe</OutputType>
            <ImplicitUsings>enable</ImplicitUsings>
            <Nullable>enable</Nullable>
            <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
            <IsAotCompatible>true</IsAotCompatible>
          </PropertyGroup>
          <ItemGroup>
            <PackageReference Include="XenoAtom.Mdns" Version="0.0.1-test" />
          </ItemGroup>
        </Project>
        """);
    File.WriteAllText(Path.Combine(project, "Program.cs"), """
        using XenoAtom.Mdns;

        // Only on the loopback address: nothing goes into the network.
        var network = new MdnsNetwork(new MdnsNetworkCard("loopback", "127.0.0.1/8"));
        await using var responder = new MdnsResponder(new MdnsResponderOptions { Network = network });
        responder.Add(new MdnsService("lab-pc", "_sample._tcp", port: 7700) { Text = [new("version", "1")] });
        responder.Start();
        var found = await new MdnsBrowser(new MdnsBrowserOptions { Network = network }).ResolveAsync("lab-pc", "_sample._tcp", TimeSpan.FromSeconds(30));
        Console.WriteLine($"{found} {found?.Text[0]}");
        """);
    Check(Run(project, "run", "-c", "Release").Contains("lab-pc._sample._tcp at 127.0.0.1:7700 version=1", StringComparison.Ordinal), "a program with the package finds itself");
    Console.WriteLine("Passed");
    return 0;
}
catch (InvalidOperationException exception)
{
    Console.WriteLine($"FAILED: {exception.Message}");
    return 1;
}
finally
{
    try
    {
        Directory.Delete(root, recursive: true);
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
        Console.WriteLine($"Cannot delete {root}: {exception.Message}"); // The compiler server can still have a file open
    }
}

static string GetFolder([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;

static void Check(bool condition, string text) => Console.WriteLine(condition ? $"ok: {text}" : throw new InvalidOperationException(text));

string Run(string folder, params string[] arguments)
{
    var start = new ProcessStartInfo("dotnet", arguments) { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true };
    start.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
    start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
    // "dotnet run" sets some of these for its own SDK
    foreach (var name in start.Environment.Keys.Where(static name => name.StartsWith("MSBuild", StringComparison.Ordinal) || name is "DOTNET_HOST_PATH").ToArray()) start.Environment.Remove(name);
    // The version is always the same, so the package must not go into the cache of the user.
    if (folder.StartsWith(root, StringComparison.Ordinal)) start.Environment["NUGET_PACKAGES"] = Path.Combine(root, "cache");
    using var process = Process.Start(start)!;
    var error = process.StandardError.ReadToEndAsync();
    var output = process.StandardOutput.ReadToEnd() + error.Result;
    process.WaitForExit();
    return process.ExitCode == 0 ? output : throw new InvalidOperationException($"dotnet {string.Join(' ', arguments)} ended with {process.ExitCode}\n{output}");
}
