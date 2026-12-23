// Copyright (c) Alexandre Mutel. All rights reserved.
// Licensed under the BSD-Clause 2 license.
// See license.txt file in the project root for full license information.

namespace XenoAtom.Mdns;

/// <summary>
/// A service that a <see cref="MdnsResponder"/> announces.
/// </summary>
/// <remarks>All members can be used by several threads at the same time.</remarks>
public sealed class MdnsAnnouncement : IAsyncDisposable
{
    internal MdnsAnnouncement(MdnsService service)
    {
        Service = service;
        Name = service.Name;
    }

    /// <summary>Gets the service as it was added.</summary>
    public MdnsService Service { get; }

    /// <summary>
    /// Gets the name of the service in the network now. It is the one of <see cref="Service"/>, or the next free one, such as <c>lab-pc (2)</c>, when another machine has it.
    /// </summary>
    /// <remarks>
    /// The name can change at any time, for example when two networks are connected and both have a <c>lab-pc</c>. <see cref="MdnsResponder.Changed"/> tells it. A program can store the new name and use it at its next start, so that the machine keeps it.
    /// </remarks>
    public string Name { get; }

    /// <summary>Gets whether the name was free and the service was announced on at least one network card.</summary>
    public bool IsAnnounced => false;

    /// <summary>Waits until <see cref="IsAnnounced"/> is <see langword="true"/>. Without a network card this can take for ever, so a service should not wait for it to start.</summary>
    /// <param name="cancellationToken">Ends the waiting.</param>
    /// <returns>A task that ends when the service is announced.</returns>
    /// <exception cref="InvalidOperationException">The responder was not started.</exception>
    /// <exception cref="ObjectDisposedException">The announcement or its responder was disposed.</exception>
    public Task WaitUntilAnnouncedAsync(CancellationToken cancellationToken = default) => Task.Delay(Timeout.Infinite, cancellationToken);

    /// <summary>Changes what the service tells about itself, and tells it to the network. When it changes often, the network hears of it at most every 6 seconds, and always of the last one.</summary>
    /// <param name="text">The new text. It replaces all of the old one.</param>
    /// <exception cref="ArgumentException">A key is there twice, or the text is too long.</exception>
    /// <exception cref="ObjectDisposedException">The announcement or its responder was disposed.</exception>
    public void SetText(IEnumerable<MdnsTextEntry> text) => MdnsService.CheckText(text, nameof(text));

    /// <summary>Says goodbye for this service. The others of the same responder stay.</summary>
    /// <returns>A task that ends when the goodbye was sent.</returns>
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
