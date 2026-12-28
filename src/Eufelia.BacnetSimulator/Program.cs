using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Eufelia.Core.Protocol;
using Eufelia.FieldNode;
using Eufelia.FieldNode.Offline;
using Eufelia.FieldNode.Runtime;
using Eufelia.FieldNode.Templates;

if (args is ["--help"] or ["-h"]) { Console.WriteLine(Options.Usage); return 0; }
// Offline commands must always exit here, including on invalid input.
if (args is ["offline", .. var commands]) return OfflineCommand.Run(commands);

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
using var terminate = OperatingSystem.IsLinux()
    ? PosixSignalRegistration.Create(PosixSignal.SIGTERM, e => { e.Cancel = true; stop.Cancel(); })
    : null;

try
{
    var options = Options.Parse(args);
    bool custom = !Presets.Ids.Contains(options.Template) && !options.Template.StartsWith("scale:", StringComparison.Ordinal);
    var template = custom ? TemplateJson.Parse<SiteTemplate>(File.ReadAllText(options.Template)) :
        Presets.Get(options.Template, options);
    var site = new CompiledSite(template, options, custom);
    var network = new NetworkMonitor(options.Bind);
    await network.WaitAsync(stop.Token);
    var storm = options.StormDestination(network.Current!);
    using var transport = network.Open(options.Port);
    var server = new FieldServer(options, transport, site, stop.Token);
    server.UpdateNetwork(network.Current);
    // Finish initial announcements before an HTTP client can observe a ready site.
    transport.Start();
    server.BroadcastIAm();
    var http = options.Http == 0 ? Task.CompletedTask :
        new LabStatusServer(network, transport, server, options).RunAsync(options.Bind, options.Http, stop.Token);
    if (http.IsFaulted) await http;
    Console.WriteLine($"Simulated BACnet/IP UDP {transport.LocalEndPoint} fault {server.Fault}");
    if (server.Controllers.Length >= 64)
        Console.WriteLine($"Simulated {server.Controllers.Length} controllers, {template.PointCount} points");
    else foreach (var c in server.Controllers)
        Console.WriteLine($"Simulated {c.Device.Instance} {c.Device.Name} vendor {c.Profile.Vendor} " +
            (c.Network == null ? "local" : $"network {c.Network} MAC {c.Mac}") +
            (c.Fault == server.Fault ? "" : $" fault {c.Fault}"));
    if (storm != null) await BurstAsync(storm, stop.Token);

    using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
    while (await timer.WaitForNextTickAsync(stop.Token))
    {
        if (transport.ReceiveCompletion.IsCompleted) await transport.ReceiveCompletion;
        if (http.IsFaulted) await http;
        var previous = network.Current;
        network.Refresh();
        if (previous != network.Current) server.UpdateNetwork(network.Current);
        server.Tick();
    }
    return 0;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 0; }
catch (Exception e) when (e is ArgumentException or TemplateLimitException or SocketException or IOException or UnauthorizedAccessException)
{
    Console.Error.WriteLine(e.Message);
    Console.Error.WriteLine("Run eufelia-fieldnode --help to see every option.");
    return 2;
}
finally { stop.Cancel(); }

static async Task BurstAsync(IPEndPoint destination, CancellationToken token)
{
    // Only the BVLC header says broadcast. The socket cannot send IP broadcasts.
    using var socket = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = false };
    var who = Apdu.Unconfirmed(UnconfirmedService.WhoIs, new WhoIs(7001, 7001).Encode());
    var packet = new Bvlc(BvlcFunction.OriginalBroadcastNpdu, new Npdu { Payload = who.Encode() }.Encode()).Encode();
    for (int i = 0; i < 24; i++)
    {
        await socket.SendAsync(packet, destination, token);
        await Task.Delay(20, token);
    }
}
