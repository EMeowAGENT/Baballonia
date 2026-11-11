using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Baballonia.PaperTrackerCapture;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Baballonia.Tests.PaperTracker;

[TestClass]
public class LatestFrameChannelTests
{
    private sealed class Item(string name) : IDisposable
    {
        public string Name { get; } = name;
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    [TestMethod]
    public void Offer_WhenFull_KeepsNewestFrame()
    {
        using var queue = new LatestFrameChannel<Item>(capacity: 1);

        Assert.AreEqual(FrameOfferResult.Accepted, queue.Offer(new Item("first")));
        Assert.AreEqual(FrameOfferResult.ReplacedPending, queue.Offer(new Item("second")));
        Assert.AreEqual(1, queue.Dropped);

        Assert.IsTrue(queue.TryReadLatest(out var latest));
        Assert.AreEqual("second", latest.Name);
        Assert.IsFalse(queue.TryReadLatest(out _));
    }

    [TestMethod]
    public void TryReadLatest_WithBacklog_ReturnsOnlyNewestAndDiscardsOlder()
    {
        var discarded = new List<Item>();
        using var queue = new LatestFrameChannel<Item>(capacity: 2, discarded.Add);

        Assert.AreEqual(FrameOfferResult.Accepted, queue.Offer(new Item("one")));
        Assert.AreEqual(FrameOfferResult.Accepted, queue.Offer(new Item("two")));
        // Capacity 2 also exercises DropOldest: "one" is evicted by "three".
        Assert.AreEqual(FrameOfferResult.ReplacedPending, queue.Offer(new Item("three")));

        Assert.IsTrue(queue.TryReadLatest(out var latest));
        Assert.AreEqual("three", latest.Name);
        Assert.AreEqual(1, discarded.Count);
        Assert.AreEqual("two", discarded[0].Name);
        Assert.AreEqual(1, queue.Dropped);
    }

    [TestMethod]
    public void Dispose_RejectsFurtherOffers_AndDiscardsPendingFrames()
    {
        var discarded = new List<Item>();
        var queue = new LatestFrameChannel<Item>(capacity: 1, discarded.Add);

        queue.Offer(new Item("pending"));
        queue.Dispose();

        Assert.AreEqual(FrameOfferResult.Rejected, queue.Offer(new Item("late")));
        Assert.IsFalse(queue.TryReadLatest(out _));
        Assert.AreEqual(1, discarded.Count);
        Assert.AreEqual("pending", discarded[0].Name);
    }

    [TestMethod]
    public async Task WaitToReadAsync_ReturnsFalseAfterComplete()
    {
        using var queue = new LatestFrameChannel<Item>(capacity: 1);

        queue.Complete();

        Assert.IsFalse(await queue.WaitToReadAsync(CancellationToken.None));
        Assert.AreEqual(FrameOfferResult.Rejected, queue.Offer(new Item("late")));
    }
}
