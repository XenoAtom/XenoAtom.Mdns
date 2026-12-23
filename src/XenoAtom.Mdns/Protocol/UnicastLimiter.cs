// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

using XenoAtom.Mdns.Sockets;

namespace XenoAtom.Mdns.Protocol;

/// <summary>
/// Limits the direct answers of a card, for each asker and for all together, so that nobody can use this machine to flood another one with a wrong source address.
/// </summary>
internal sealed class UnicastLimiter
{
    private const double SourceBurst = 50;
    private const double SourceRate = 20;
    private const double TotalBurst = 200;
    private const double TotalRate = 100;

    // The number of askers is fixed: those that share a place also share the limit.
    private readonly Bucket[] _sources = new Bucket[64];
    private Bucket _total;

    /// <summary>Takes one packet of the limit.</summary>
    /// <returns><see langword="false"/> when the limit is reached, and nothing may be sent.</returns>
    internal bool TryTake(Peer source, long now)
    {
        ref var bucket = ref _sources[(int)((uint)source.Address.GetHashCode() % (uint)_sources.Length)];
        // The one of the source comes first: one that asks too much must not use up the limit of all.
        return bucket.TryTake(now, SourceBurst, SourceRate) && _total.TryTake(now, TotalBurst, TotalRate);
    }

    private struct Bucket
    {
        private double _used;
        private long _time;

        internal bool TryTake(long now, double burst, double rate)
        {
            _used = Math.Max(0, _used - (now - _time) * rate / TimeSpan.TicksPerSecond);
            _time = now;
            if (_used + 1 > burst) return false;
            _used++;
            return true;
        }
    }
}
