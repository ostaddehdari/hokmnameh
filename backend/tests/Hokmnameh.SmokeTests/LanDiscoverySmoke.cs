using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Hokmnameh.Unity;

internal static class LanDiscoverySmoke
{
    internal static async Task RunAsync()
    {
        // Independent reference vectors: ReportLab 4.4.10 QRCode version 1,
        // QR8bitByte, level L, forced mask 0. Hash of 441 row-major ASCII bits.
        var vectors=new Dictionary<string,string>
        {
            ["192.168.1.1"]="c5ea8361ed54349d162c3a4c1fdb90056ef70e6047a8ef53d7302af45f14fa9d",
            ["10.0.0.1"]="5cbd132f6748a86b1ecf4f17f98bac5d352d1d541b01088e18d70523bb5b5b41",
            ["172.16.255.254"]="281331c1861696e3dc22d1ad278316ffc609280b814cc6b49cb6469ac15c0440",
            ["192.168.100.100"]="9b35ad01604cf9050d5312c2185b868e756ebe97eae1568d6dbc56f6c9236147"
        };
        foreach(var (address,expected) in vectors)
        {
            var m=LanAddressQrMatrix.Create(address);
            Require(m!=null && m.GetLength(0)==21 && m.GetLength(1)==21,"QR matrix dimensions");
            var bits=new StringBuilder(441);
            for(int y=0;y<21;y++) for(int x=0;x<21;x++) bits.Append(m![x,y]?'1':'0');
            Require(Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(bits.ToString())))
                .Equals(expected,StringComparison.OrdinalIgnoreCase),"QR matrix matches independent byte-mode version-1 reference");
        }
        foreach(string invalid in new[] {"https://example.invalid","8.8.8.8","127.0.0.1","192.168.1","192.168.001.1",""})
            Require(LanAddressQrMatrix.Create(invalid)==null,"noncanonical/nonlocal QR rejected");
        // Local-only transport acceptance. Three synthetic peers use separately
        // issued seat secrets; runtime implementation handles challenge, MAC,
        // encryption and frame sequence. No external endpoint or real device.
        var codes=new[] {Array.Empty<byte>(),LanSecureChannel.NewSecret(),LanSecureChannel.NewSecret(),LanSecureChannel.NewSecret()};
        var server=new TcpListener(IPAddress.Loopback,0);
        server.Start();
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(20));
        int port=((IPEndPoint)server.LocalEndpoint).Port;
        try
        {
            var host=Task.Run(async () =>
            {
                var seen=new HashSet<int>();
                for(int i=0;i<3;i++)
                {
                    using var peer=await server.AcceptTcpClientAsync(deadline.Token);
                    peer.ReceiveTimeout=5000; peer.SendTimeout=5000;
                    using var stream=peer.GetStream();
                    var channel=LanSecureChannel.Accept(stream,codes,out int seat);
                    Require(seen.Add(seat),"pairing allocates a distinct seat");
                    Require(channel.Read()=="peer-"+seat,"host receives authenticated peer message");
                    channel.Write("paired-"+seat);
                }
                return seen;
            });
            var peerTasks=Enumerable.Range(1,3).Select(seat=>Task.Run(async () =>
            {
                string code=LanSecureChannel.FormatCode(codes[seat]);
                if (!LanInvite.TryBuild("192.168.4.1",code,out var envelope) ||
                    !LanInvite.TryParse(envelope,out var addr,out var parsed) || addr!="192.168.4.1" ||
                    !LanSecureChannel.TryParseCode(parsed,out var ownSecret))
                    throw new Exception("FAILED: synthetic client parses shared address and seat code");
                try
                {
                    using var peer=new TcpClient();
                    await peer.ConnectAsync(IPAddress.Loopback,port,deadline.Token);
                    peer.ReceiveTimeout=5000; peer.SendTimeout=5000;
                    using var stream=peer.GetStream();
                    var channel=LanSecureChannel.Connect(stream,ownSecret);
                    channel.Write("peer-"+seat);
                    Require(channel.Read()=="paired-"+seat,"client authenticates its own host response");
                }
                finally { CryptographicOperations.ZeroMemory(ownSecret); }
            })).ToArray();
            await Task.WhenAll(peerTasks.Concat(new Task[]{host})).WaitAsync(deadline.Token);
            Require((await host).SetEquals(new[]{1,2,3}),"three isolated peers paired on distinct local seats");
        }
        finally
        {
            server.Stop();
            foreach(var secret in codes) CryptographicOperations.ZeroMemory(secret);
        }
        Console.WriteLine("PASS: S05-W01-T01 four reference QR matrices and three loopback peers with independent seat codes");
    }
    private static void Require(bool ok,string message)
    {
        if(!ok) throw new Exception("FAILED: "+message);
    }
}
