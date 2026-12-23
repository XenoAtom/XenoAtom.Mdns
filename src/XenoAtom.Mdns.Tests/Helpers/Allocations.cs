// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Mdns.Tests;

/// <summary>Measures how much memory the own thread takes.</summary>
internal static class Allocations
{
    /// <summary>Gets how many bytes an action allocates each time.</summary>
    /// <remarks>
    /// With .NET 11.0.1, the counter of a thread jumps by some kilobytes when a background collection happens at the wrong moment, also around code that only waits: twice in 1.5 million measurements with 480 of these collections. What really allocates does it again.
    /// </remarks>
    internal static long Measure(ReadOnlySpan<byte> message, Action<ReadOnlySpan<byte>> action)
    {
        var least = long.MaxValue;
        for (var i = 0; i < 3 && least != 0; i++)
        {
            var before = GC.GetAllocatedBytesForCurrentThread();
            action(message);
            least = Math.Min(least, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        return least;
    }
}
