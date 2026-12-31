using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace CrabSenseKiosk.Services.WaterBench;

internal sealed class WaterBenchWifiTransport(WaterBenchOptions options, WaterBenchSession session, ILogger log)
{
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(5);

    private static bool IsKey(string key) => key.Length == 64 && key.All(Uri.IsHexDigit);

    public async Task RunAsync(CancellationToken stopping)
    {
        if (!IPAddress.TryParse(options.WifiListenAddress, out var address) ||
            options.WifiPort is < 1 or > 65535 ||
            !WireProtocol.HardwareId(options.MasterHardwareId) ||
            !WireProtocol.HardwareId(options.SlaveHardwareId) ||
            options.MasterHardwareId == options.SlaveHardwareId ||
            !IsKey(options.WifiMasterKey) || !IsKey(options.WifiSlaveKey) ||
            string.Equals(options.WifiMasterKey, options.WifiSlaveKey, StringComparison.OrdinalIgnoreCase))
        {
            log.LogError("WaterBench Wi-Fi requires a local address, two hardware IDs and distinct 32-byte hex keys.");
            return;
        }

        var listener = new TcpListener(address, options.WifiPort);
        try
        {
            using var certificate = new X509Certificate2(options.WifiCertificatePath, options.WifiCertificatePassword);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            listener.Start(4);
            log.LogInformation("WaterBench TLS transport listening on {Endpoint}", listener.LocalEndpoint);
            if (!options.EnableSupervisedControl)
            {
                await RunCommissioningAsync(listener, certificate, stopping);
                return;
            }
            var peers = new Dictionary<bool, WifiPeer>();
            try
            {
                while (peers.Count < 2)
                {
                    using var pairDeadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                    if (peers.Count != 0) pairDeadline.CancelAfter(TimeSpan.FromSeconds(30));
                    WifiPeer? candidate;
                    try { candidate = await AcceptAsync(listener, certificate, pairDeadline.Token); }
                    catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
                    {
                        log.LogWarning("WaterBench pairing timed out; authenticated peer(s): {Roles}", string.Join(",",peers.Keys.Select(m=>m?"master":"slave")));
                        foreach (var unpaired in peers.Values) unpaired.Dispose();
                        peers.Clear();
                        continue;
                    }
                    if (candidate is null) continue;
                    if (!peers.TryAdd(candidate.Master, candidate)) candidate.Dispose();
                }
                listener.Stop();
                var master = peers[true];
                var slave = peers[false];
                session.Connected(master.Send, slave.Send);
                var workers = new[]
                {
                    ReadAsync(master, linked.Token),
                    ReadAsync(slave, linked.Token),
                    MaintainAsync(master, slave, linked.Token)
                };
                try
                {
                    master.Send("WB READY");
                    slave.Send("WB READY");
                    master.Send("inventory");
                    slave.Send("inventory");
                    var ended = await Task.WhenAny(workers);
                    var role = ended == workers[0] ? "master" : ended == workers[1] ? "slave" : "maintenance";
                    if (!stopping.IsCancellationRequested)
                        log.LogWarning("WaterBench worker ended: {Role}; {Reason}",role,ended.Exception?.GetBaseException().Message ?? ended.Status.ToString());
                    await ended;
                }
                finally
                {
                    linked.Cancel();
                    // Closing both peers also interrupts an outstanding TLS write.
                    master.Dispose();
                    slave.Dispose();
                    try { await Task.WhenAll(workers); }
                    catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or TimeoutException or ObjectDisposedException)
                    { /* The first terminating worker was logged above; cleanup must not replace it. */ }
                }
            }
            finally
            {
                foreach (var peer in peers.Values) peer.Dispose();
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or SocketException or CryptographicException or
                                   OperationCanceledException or TimeoutException or ObjectDisposedException)
        {
            log.LogWarning("WaterBench Wi-Fi session ended: {Type}. Inspect both boards before restarting Kiosk.", ex.GetType().Name);
        }
        finally
        {
            listener.Stop();
            session.Disconnected();
        }
    }

    // Commissioning has no physical control authority. Keep each authenticated socket
    // alive independently; rebuild only the logical pair when membership changes.
    private async Task RunCommissioningAsync(TcpListener listener, X509Certificate2 certificate, CancellationToken stopping)
    {
        var gate = new object();
        var peers = new Dictionary<bool, WifiPeer>();
        var workers = new List<Task>();
        bool paired = false;
        void Remove(WifiPeer peer)
        {
            lock(gate)
            {
                if (!peers.TryGetValue(peer.Master,out var current) || current != peer) return;
                peers.Remove(peer.Master);
                if(paired) { paired=false; session.Disconnected(commissioningPeerLoss:true); }
                session.CommissioningPeerOffline(peer.Master);
            }
        }
        async Task Work(WifiPeer peer)
        {
            using var ct = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            async Task Ping()
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
                while(await timer.WaitForNextTickAsync(ct.Token))
                {
                    peer.Send("WB PING");
                    lock(gate)
                    {
                        if(paired && session.NeedsWifiInventory(peer.Master)) peer.Send("inventory");
                    }
                }
            }
            async Task Read()
            {
                var last=System.Diagnostics.Stopwatch.StartNew();
                while(!ct.IsCancellationRequested)
                {
                    using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct.Token);
                    deadline.CancelAfter(Deadline);
                    try
                    {
                        var line=await peer.Reader.ReadAsync(WireProtocol.MaxLine,deadline.Token);
                        last.Restart();
                        lock(gate)
                        {
                            if(!peers.TryGetValue(peer.Master,out var current)||current!=peer) return;
                            if(line=="WB PONG") session.ObserveWifiPong(peer.Master,peer.IpAddress);
                            else if(paired && line.Length>0) session.Feed(peer.Master,line);
                        }
                    }
                    catch(OperationCanceledException) when(!ct.IsCancellationRequested)
                    {
                        if(last.Elapsed>TimeSpan.FromSeconds(15)) throw new TimeoutException("WaterBench TLS peer sent no line.");
                    }
                }
            }
            var read=Read(); var ping=Ping();
            try { await await Task.WhenAny(read,ping); }
            catch(Exception ex) when(ex is IOException or SocketException or OperationCanceledException or TimeoutException or ObjectDisposedException)
            { if(!stopping.IsCancellationRequested) log.LogWarning("WaterBench commissioning peer ended: {Role}; {Reason}",peer.Master?"master":"slave",ex.Message); }
            finally
            {
                Remove(peer); ct.Cancel(); peer.Dispose();
                try { await Task.WhenAll(read,ping); }
                catch(Exception ex) when(ex is IOException or SocketException or OperationCanceledException or TimeoutException or ObjectDisposedException) {}
            }
        }
        async Task Maintain()
        {
            using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(250));
            while(await timer.WaitForNextTickAsync(stopping))
                lock(gate) { if(paired) session.Maintain(); }
        }
        var maintenance=Maintain();
        try
        {
            while(!stopping.IsCancellationRequested)
            {
                var peer=await AcceptAsync(listener,certificate,stopping);
                if(peer is null) continue;
                lock(gate)
                {
                    if(peers.TryGetValue(peer.Master,out var old)) { Remove(old); old.Dispose(); }
                    try
                    {
                        peer.Send("WB READY");
                        peers.Add(peer.Master,peer);
                        if(peers.Count==2)
                        {
                            session.Connected(peers[true].Send,peers[false].Send);
                            paired=true;
                        }
                        workers.RemoveAll(x=>x.IsCompletedSuccessfully);
                        workers.Add(Work(peer));
                    }
                    catch(Exception ex) when(ex is IOException or SocketException or TimeoutException or ObjectDisposedException)
                    { Remove(peer); peer.Dispose(); log.LogWarning("WaterBench commissioning attach failed: {Reason}",ex.Message); }
                }
            }
        }
        finally
        {
            lock(gate) { foreach(var peer in peers.Values.ToArray()) peer.Dispose(); }
            try { await Task.WhenAll(workers.Append(maintenance)); }
            catch(OperationCanceledException) when(stopping.IsCancellationRequested) {}
        }
    }

    private async Task<WifiPeer?> AcceptAsync(TcpListener listener, X509Certificate2 certificate, CancellationToken ct)
    {
        var tcp = await listener.AcceptTcpClientAsync(ct);
        var remote=tcp.Client.RemoteEndPoint;
        var tls = new SslStream(tcp.GetStream());
        WifiPeer? peer = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Deadline);
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, timeout.Token);
            var reader = new WifiLineReader(tls);
            var hello = (await reader.ReadAsync(85, timeout.Token)).Split(' ');
            if (hello.Length != 3 || hello[0] != "WB1" || !IsKey(hello[2])) return null;
            var master = hello[1] == options.MasterHardwareId;
            if (!master && hello[1] != options.SlaveHardwareId) return null;
            var expected = master ? options.WifiMasterKey : options.WifiSlaveKey;
            if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(expected), Convert.FromHexString(hello[2]))) return null;
            log.LogInformation("WaterBench TLS peer accepted: {Role}", master ? "master" : "slave");
            var address = (remote as IPEndPoint)?.Address;
            if (address?.IsIPv4MappedToIPv6 == true) address = address.MapToIPv4();
            peer = new WifiPeer(master, tcp, tls, reader, address?.ToString());
            return peer;
        }
        catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException ||
                                   ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            log.LogWarning("Rejected WaterBench TLS connection from {Peer}: {Type}; {Reason}",remote,ex.GetType().Name,ex.Message);
            return null;
        }
        finally
        {
            if (peer is null) { tls.Dispose(); tcp.Dispose(); }
        }
    }

    private async Task ReadAsync(WifiPeer peer, CancellationToken ct)
    {
        var silentSince = DateTime.UtcNow;
        while (!ct.IsCancellationRequested)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(Deadline);
            try
            {
                var line = await peer.Reader.ReadAsync(WireProtocol.MaxLine, timeout.Token);
                silentSince = DateTime.UtcNow;
                if (line == "WB PONG") session.ObserveWifiPong(peer.Master,peer.IpAddress);
                else if (line.Length > 0) session.Feed(peer.Master, line);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                if (DateTime.UtcNow - silentSince > TimeSpan.FromSeconds(15))
                    throw new TimeoutException("WaterBench TLS peer sent no line.");
            }
        }
    }

    private async Task MaintainAsync(WifiPeer master, WifiPeer slave, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        var ticks = 0;
        while (await timer.WaitForNextTickAsync(ct))
        {
            session.Maintain();
            if (++ticks % 4 != 0) continue;
            master.Send("WB PING");
            slave.Send("WB PING");
            // Read-only inventory requests are safe to retry; never replay a control command.
            if (ticks % 12 == 0)
            {
                if (session.NeedsWifiInventory(true)) master.Send("inventory");
                if (session.NeedsWifiInventory(false)) slave.Send("inventory");
            }
        }
    }

    private sealed class WifiPeer(bool master, TcpClient tcp, SslStream tls, WifiLineReader reader, string? ipAddress) : IDisposable
    {
        private readonly object writeLock = new();
        public bool Master => master;
        public string? IpAddress => ipAddress;
        public WifiLineReader Reader => reader;

        public void Send(string line)
        {
            lock (writeLock)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                try
                {
                    tls.WriteAsync(Encoding.ASCII.GetBytes(line + "\n"), timeout.Token).AsTask().GetAwaiter().GetResult();
                    tls.Flush();
                }
                catch (OperationCanceledException ex) { throw new TimeoutException($"WaterBench {(master?"master":"slave")} TLS write deadline expired.",ex); }
                catch (Exception ex) when(ex is IOException or SocketException or ObjectDisposedException)
                { throw new IOException($"WaterBench {(master?"master":"slave")} TLS write failed: {ex.Message}",ex); }
            }
        }

        public void Dispose() { tcp.Dispose(); tls.Dispose(); }
    }

    internal sealed class WifiLineReader(Stream stream)
    {
        private readonly byte[] buffer = new byte[1024];
        private int offset, count;
        private readonly StringBuilder line = new();

        public async Task<string> ReadAsync(int limit, CancellationToken ct)
        {
            while (true)
            {
                if (offset == count)
                {
                    count = await stream.ReadAsync(buffer, ct);
                    offset = 0;
                    if (count == 0) throw new IOException("WaterBench TLS peer closed the stream.");
                }
                var value = buffer[offset++];
                if (value == '\n') { var complete=line.ToString(); line.Clear(); return complete; }
                if (value == '\r') continue;
                if (value is < 32 or > 126 || line.Length >= limit)
                    throw new IOException("Malformed or oversized WaterBench TLS line.");
                line.Append((char)value);
            }
        }
    }
}
