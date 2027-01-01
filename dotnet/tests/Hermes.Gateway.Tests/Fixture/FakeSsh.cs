using System.Net;
using System.Net.Sockets;

namespace Hermes.Gateway.Fixture;

// An isolated stdio process. Only -W can make a connection and only to loopback.
public static class FakeSsh
{
    static async Task<int> Main(string[] args)
    {
        var index = Array.IndexOf(args, "-W");
        if (File.Exists(index < 0 ? "stall-command" : "stall-tunnel"))
            await Task.Delay(Timeout.InfiniteTimeSpan);
        if (index >= 0)
        {
            if (!IPEndPoint.TryParse(args[index + 1], out var endpoint) ||
                (!IPAddress.Loopback.Equals(endpoint.Address) && !IPAddress.IPv6Loopback.Equals(endpoint.Address)))
                return 255;
            using var socket = new TcpClient(endpoint.AddressFamily);
            await socket.ConnectAsync(endpoint);
            await using var stream = socket.GetStream();
            await Task.WhenAny(Console.OpenStandardInput().CopyToAsync(stream), stream.CopyToAsync(Console.OpenStandardOutput()));
            return 0;
        }

        if (File.Exists("rejected"))
        {
            Console.Error.WriteLine("private-diagnostic");
            Console.WriteLine("private-ticket");
            return 255;
        }
        Console.Write(File.ReadAllText(args.Last().Contains("--probe") ? "probe.json" : "grant.json"));
        return 0;
    }
}
