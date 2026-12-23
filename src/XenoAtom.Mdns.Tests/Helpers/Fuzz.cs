// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using System.Globalization;

namespace XenoAtom.Mdns.Tests;

/// <summary>
/// How long the random tests run. In a normal run, they take the same few seeds each time. <c>MDNS_FUZZ_MINUTES</c> makes them run for this time with other ones, and <c>MDNS_FUZZ_SEED</c> repeats one.
/// </summary>
internal static class Fuzz
{
    private static readonly string? s_minutes = Environment.GetEnvironmentVariable("MDNS_FUZZ_MINUTES");
    private static readonly string? s_seed = Environment.GetEnvironmentVariable("MDNS_FUZZ_SEED");

    /// <summary>Runs a test with one seed after the other. A failure says which one it was.</summary>
    /// <param name="context">Where the result is written.</param>
    /// <param name="normalCount">How many seeds a normal run takes.</param>
    /// <param name="run">The test for one seed. It returns how many inputs it had.</param>
    internal static void Run(TestContext context, int normalCount, Func<Random, long> run)
    {
        var end = Environment.TickCount64 + (s_minutes is null ? 0 : (long)(double.Parse(s_minutes, CultureInfo.InvariantCulture) * 60_000));
        var first = s_seed is not null ? int.Parse(s_seed, CultureInfo.InvariantCulture) : s_minutes is null ? 1 : Random.Shared.Next();
        long inputs = 0;
        var seed = first;
        for (; s_seed is not null ? seed == first : s_minutes is null ? seed < first + normalCount : Environment.TickCount64 < end; seed = unchecked(seed + 1))
        {
            try
            {
                inputs += run(new Random(seed));
            }
            catch (Exception exception)
            {
                throw new AssertFailedException($"Failed with MDNS_FUZZ_SEED={seed}: {exception.Message}", exception);
            }
        }
        context.WriteLine($"{context.TestName}: {inputs:N0} inputs with the seeds {first} to {unchecked(seed - 1)}");
    }
}
