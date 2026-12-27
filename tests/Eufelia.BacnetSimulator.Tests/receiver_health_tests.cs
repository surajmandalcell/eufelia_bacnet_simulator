using System.Net;
using System.Net.Sockets;
using Eufelia.Core.Transport;
using Eufelia.FieldNode.Runtime;

namespace Eufelia.Tests;

public sealed class ReceiverHealthTests
{
    private static readonly LanAddress Card = new("mock", IPAddress.Loopback, 8, "");
    private static BacnetUdpTransport Offline() => new(new(), new(IPAddress.Loopback, 1), (_, _) => { });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReceiverFailureReachesHealthAndSupervisor(bool broadcast)
    {
        using var wire = Offline();
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Sibling(CancellationToken token)
        {
            try { await Task.Delay(Timeout.Infinite, token); }
            finally { stopped.SetResult(); }
        }
        Task Receiver(CancellationToken token) => failed.Task;
        wire.StartReceiving(broadcast ? Sibling : Receiver, broadcast ? Receiver : Sibling);
        Assert.Equal(("200 OK", true, true), LabStatusServer.ReceiverHealth(wire, Card));
        var error = new SocketException((int)SocketError.NotSocket);
        failed.SetException(error);
        var reported = await Assert.ThrowsAsync<IOException>(() => wire.ReceiveCompletion.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Same(error, reported.InnerException);
        Assert.Equal(("503 Service Unavailable", false, false), LabStatusServer.ReceiverHealth(wire, Card));
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task UnexpectedExitIsFailure()
    {
        using var wire = Offline();
        wire.StartReceiving(_ => Task.CompletedTask);
        await Assert.ThrowsAsync<IOException>(() => wire.ReceiveCompletion.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(wire.IsReceiving);
    }

    [Fact]
    public async Task ShutdownCompletesNormally()
    {
        using var wire = Offline();
        wire.StartReceiving(token => Task.Delay(Timeout.Infinite, token));
        Assert.Equal(("200 OK", false, true), LabStatusServer.ReceiverHealth(wire, null));
        wire.Dispose();
        await wire.ReceiveCompletion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(wire.IsReceiving);
    }
}
