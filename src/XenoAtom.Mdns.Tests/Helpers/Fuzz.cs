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
    private const int MaxProcessors = 4;

    /// <summary>All random tests share these processors. The long run leaves the others to those who work on the computer.</summary>
    private static readonly SemaphoreSlim s_processors = new(MaxProcessors);

    private static readonly string? s_minutes = Environment.GetEnvironmentVariable("MDNS_FUZZ_MINUTES");
    private static readonly string? s_seed = Environment.GetEnvironmentVariable("MDNS_FUZZ_SEED");

    /// <summary>Runs a test with one seed after the other. A failure says which one it was.</summary>
    /// <param name="context">Where the result is written.</param>
    /// <param name="normalCount">How many seeds a normal run takes.</param>
    /// <param name="run">The test for one seed. It returns how many inputs it had.</param>
    internal static void Run(TestContext context, int normalCount, Func<Random, long> run)
    {
        var end = Environment.TickCount64 + (s_minutes is null ? 0 : (long)(double.Parse(s_minutes, CultureInfo.InvariantCulture) * 60_000));
        var first = s_seed is not null ? int.Parse(s_seed, CultureInfo.InvariantCulture) : s_minutes is null ? 1 : Random.Shared.Next(int.MaxValue / 2);
        var count = s_seed is not null ? 1 : s_minutes is null ? normalCount : int.MaxValue / 2;
        long inputs = 0;
        var seeds = 0;
        var next = first - 1;
        // The normal run is short, and the tests beside it use the other processors.
        Parallel.For(0, s_minutes is null || s_seed is not null ? 1 : MaxProcessors, (_, state) =>
        {
            while (!state.IsStopped && (s_minutes is null || Environment.TickCount64 < end))
            {
                var seed = Interlocked.Increment(ref next);
                if (seed >= first + count) return;
                s_processors.Wait();
                try
                {
                    Interlocked.Add(ref inputs, run(new Random(seed)));
                    Interlocked.Increment(ref seeds);
                }
                catch (Exception exception)
                {
                    state.Stop();
                    throw new AssertFailedException($"Failed with MDNS_FUZZ_SEED={seed}: {exception.Message}", exception);
                }
                finally
                {
                    s_processors.Release();
                }
            }
        });
        context.WriteLine($"{context.TestName}: {inputs:N0} inputs with {seeds:N0} seeds from {first}");
    }
}
