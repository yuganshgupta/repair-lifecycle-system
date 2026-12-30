using Microsoft.VisualStudio.TestTools.UnitTesting;
using RepairSystem.Api.Reporting;

namespace RepairSystem.Api.Tests;

[TestClass]
public sealed class ReportGenerationGateTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [TestMethod]
    public async Task AllowsThreeConcurrentRendersAndQueuesTheNextRequest()
    {
        using var gate = new ReportGenerationGate(3, TimeSpan.FromSeconds(5));
        using var first = await gate.TryEnterAsync(Ct) ?? throw new AssertFailedException("First slot was not granted.");
        using var second = await gate.TryEnterAsync(Ct) ?? throw new AssertFailedException("Second slot was not granted.");
        using var third = await gate.TryEnterAsync(Ct) ?? throw new AssertFailedException("Third slot was not granted.");

        var queued = gate.TryEnterAsync(Ct).AsTask();
        Assert.IsFalse(queued.IsCompleted, "A fourth render should wait while all three permits are occupied.");

        first.Dispose();
        using var fourth = await queued.WaitAsync(TimeSpan.FromSeconds(3))
            ?? throw new AssertFailedException("The queued render did not receive the released permit.");

        // Disposing a lease twice must not release an extra permit.
        first.Dispose();
        using var excessCancellation = new CancellationTokenSource();
        var excessPending = gate.TryEnterAsync(excessCancellation.Token).AsTask();
        excessCancellation.Cancel();
        ReportGenerationGate.Lease? excess = null;
        var excessWasCancelled = false;
        try { excess = await excessPending; }
        catch (OperationCanceledException) { excessWasCancelled = true; }
        excess?.Dispose();
        Assert.IsTrue(excessWasCancelled,
            "Disposing one lease twice must not release an extra permit.");
    }

    [TestMethod]
    public async Task QueueWaitIsBoundedAndCapacityRecoversAfterTimeout()
    {
        using var gate = new ReportGenerationGate(2, TimeSpan.FromMilliseconds(250));
        using var first = await gate.TryEnterAsync(Ct) ?? throw new AssertFailedException("First slot was not granted.");
        using var second = await gate.TryEnterAsync(Ct) ?? throw new AssertFailedException("Second slot was not granted.");

        var timedOut = await gate.TryEnterAsync(Ct);
        Assert.IsNull(timedOut, "The request should stop waiting after the configured timeout.");

        first.Dispose();
        using var recovered = await gate.TryEnterAsync(Ct)
            ?? throw new AssertFailedException("A freed permit was not reusable.");
    }

    [TestMethod]
    public async Task CancellationWhileQueuedDoesNotConsumeOrLeakAPermit()
    {
        using var gate = new ReportGenerationGate(2, TimeSpan.FromSeconds(5));
        using var first = await gate.TryEnterAsync(Ct) ?? throw new AssertFailedException("First slot was not granted.");
        using var second = await gate.TryEnterAsync(Ct) ?? throw new AssertFailedException("Second slot was not granted.");
        using var cancellation = new CancellationTokenSource();

        var pending = gate.TryEnterAsync(cancellation.Token).AsTask();
        cancellation.Cancel();
        var wasCancelled = false;
        try { await pending; }
        catch (OperationCanceledException) { wasCancelled = true; }
        Assert.IsTrue(wasCancelled, "A queued request must honor request cancellation.");

        first.Dispose();
        using var recovered = await gate.TryEnterAsync(Ct)
            ?? throw new AssertFailedException("Cancellation left the gate unavailable.");
    }

    [TestMethod]
    public async Task LeaseReleasesPermitWhenCallerExitsThroughAnException()
    {
        using var gate = new ReportGenerationGate(2, TimeSpan.FromSeconds(1));
        try
        {
            using var lease = await gate.TryEnterAsync(Ct)
                ?? throw new AssertFailedException("A permit was not granted.");
            throw new InvalidOperationException("Simulated report failure.");
        }
        catch (InvalidOperationException ex) when (ex.Message == "Simulated report failure.")
        {
        }

        using var recovered = await gate.TryEnterAsync(Ct)
            ?? throw new AssertFailedException("An exception path leaked its report permit.");
    }
}