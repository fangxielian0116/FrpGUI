using System;
using System.ComponentModel;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace FrpGui
{
    internal static class ProxyConfig
    {
        public static string NewCode() { return "FG1-" + ConfigText.NewToken(); }
        public static bool ValidCode(string code)
        {
            return code != null && Regex.IsMatch(code, @"\AFG1-[A-Za-z0-9_-]{32}\z");
        }

        public static string Tunnel(Role role, Profile profile, int endpointPort, string addressOverride = null)
        {
            if (!ValidCode(profile.PairingCode)) throw new InvalidDataException("请粘贴客户端生成的完整配对码。");
            string name;
            using (var hash = SHA256.Create())
                name = "frpgui-" + BitConverter.ToString(hash.ComputeHash(Encoding.ASCII.GetBytes(profile.PairingCode)), 0, 12).Replace("-", "");
            var address = role == Role.Client && !String.IsNullOrWhiteSpace(addressOverride) ? addressOverride : profile.Address;
            if (role == Role.Server && address == "0.0.0.0") address = "127.0.0.1";
            if (role == Role.Server && address == "::") address = "::1";
            var text = new StringBuilder();
            text.AppendLine("serverAddr = " + ConfigText.Quote(address));
            text.AppendLine("serverPort = " + ConfigText.Number(profile.Port));
            text.AppendLine("auth.token = " + ConfigText.Quote(profile.Token));
            text.AppendLine("transport.tcpMux = false");
            bool visitor = role == Role.Server;
            if (!visitor)
            {
                text.AppendLine("transport.poolCount = 8");
                text.AppendLine("transport.heartbeatInterval = 15");
                text.AppendLine("transport.heartbeatTimeout = 45");
            }
            text.AppendLine("loginFailExit = false");
            text.AppendLine("log.disablePrintColor = true");
            text.AppendLine(visitor ? "[[visitors]]" : "[[proxies]]");
            text.AppendLine("name = " + ConfigText.Quote(visitor ? name + "-visitor" : name));
            text.AppendLine("type = \"stcp\"");
            text.AppendLine("secretKey = " + ConfigText.Quote(profile.PairingCode));
            if (visitor) text.AppendLine("serverName = " + ConfigText.Quote(name));
            text.AppendLine((visitor ? "bindAddr" : "localIP") + " = \"127.0.0.1\"");
            text.AppendLine((visitor ? "bindPort" : "localPort") + " = " + ConfigText.Number(endpointPort));
            return text.ToString();
        }

        public static string Direct(int port)
        {
            return "{\"log\":{\"access\":\"none\",\"loglevel\":\"warning\"}," +
                "\"dns\":{\"servers\":[\"https+local://1.1.1.1/dns-query\",\"https+local://8.8.8.8/dns-query\"," +
                "{\"address\":\"localhost\",\"domains\":[\"domain:local\",\"domain:lan\",\"domain:home.arpa\",\"regexp:^[^.]+$\"],\"skipFallback\":true},\"localhost\"]," +
                "\"queryStrategy\":\"UseIPv4\"}," +
                "\"inbounds\":[{\"listen\":\"127.0.0.1\",\"port\":" +
                ConfigText.Number(port) + ",\"protocol\":\"socks\",\"settings\":{\"auth\":\"noauth\",\"udp\":false}}]," +
                "\"outbounds\":[{\"protocol\":\"freedom\",\"settings\":{},\"streamSettings\":{\"sockopt\":{\"domainStrategy\":\"UseIPv4\"}}}]}";
        }
    }

    internal sealed class ProxyRuntime
    {
        private readonly Role role;
        private readonly Profile profile;
        private readonly ProcessJob job;
        private readonly string root, runtime;
        private readonly Action<string, bool> status;
        private readonly Action<string> log;
        private readonly Action onDisconnectHint;
        private readonly SystemProxyLease lease;
        private readonly SemaphoreSlim wake = new SemaphoreSlim(0, 1);
        private volatile bool shared;
        private volatile string serverAddress;
        private volatile bool publisherReconnectPending;

        public ProxyRuntime(Role role, Profile profile, ProcessJob job, string root, string runtime,
            SystemProxyLease lease, Action<string, bool> status, Action<string> log,
            string initialAddress = null, Action onDisconnectHint = null)
        {
            this.role = role; this.profile = profile; this.job = job; this.root = root; this.runtime = runtime;
            this.lease = lease; this.status = status; this.log = log;
            this.serverAddress = String.IsNullOrWhiteSpace(initialAddress) ? profile.Address : initialAddress;
            this.onDisconnectHint = onDisconnectHint;
        }

        public void UpdateServerAddress(string address)
        {
            if (role != Role.Client || String.IsNullOrWhiteSpace(address)) return;
            if (String.Equals(serverAddress, address, StringComparison.Ordinal)) return;
            serverAddress = address;
            publisherReconnectPending = true;
            try { wake.Release(); }
            catch (SemaphoreFullException) { }
            catch (ObjectDisposedException) { }
        }

        private sealed class Core : IDisposable
        {
            public readonly ChildProcess Child;
            private readonly string path;
            public Core(ProcessJob job, string executable, string runtime, string extension, string config, Action<string> log)
            {
                path = Path.Combine(runtime, "frpgui-" + Guid.NewGuid().ToString("N") + extension);
                try
                {
                    File.WriteAllText(path, config, new UTF8Encoding(false));
                    Child = job.Start(executable, path, false, log);
                }
                catch { ProfileStore.TryDelete(path); throw; }
            }
            public void Dispose()
            {
                try
                {
                    Child.Stop();
                    Child.Completion.GetAwaiter().GetResult();
                }
                finally { Child.Dispose(); ProfileStore.TryDelete(path); }
            }
        }

        private Core StartTunnel(int port)
        {
            string activeAddress = serverAddress;
            return new Core(job, Path.Combine(root, "frp", "frpc.exe"), runtime, ".toml", ProxyConfig.Tunnel(role, profile, port, activeAddress), line =>
            {
                if (line.Contains("start proxy success")) shared = true;
                if (line.Contains("reconnect") || line.Contains("connect to server error") || line.Contains("try to connect to server"))
                {
                    shared = false;
                    if (onDisconnectHint != null) onDisconnectHint();
                }
                // The user-visible name is derived from the key; never log the key or the FRP token.
                log(RolePane.Redact(line, profile.Token, profile.PairingCode, profile.SyncToken));
            });
        }

        public async Task Run(CancellationToken stop)
        {
            Core listener = null, publisher = null, visitor = null;
            int port = profile.LocalProxyPort;
            bool client = role == Role.Client;
            string failure = null, shareFailure = null;
            try
            {
                int tunnelPort = port;
                var check = new TcpListener(IPAddress.Loopback, port);
                try
                {
                    check.ExclusiveAddressUse = true;
                    check.Start();
                    if (!client)
                    {
                        var allocation = new TcpListener(IPAddress.Loopback, 0);
                        try { allocation.Start(); tunnelPort = ((IPEndPoint)allocation.LocalEndpoint).Port; }
                        finally { allocation.Stop(); }
                    }
                }
                catch (SocketException) { throw new IOException("端口 " + port + " 无法监听，请在设置中更换端口。"); }
                finally { check.Stop(); }
                var routing = new ProxyRouting(profile.DirectRules);
                string bypass = routing.WindowsBypass();
                if (!client) visitor = StartTunnel(tunnelPort);
                listener = new Core(job, Path.Combine(root, "xray", "xray.exe"), runtime,
                    ".json", client ? ProxyConfig.Direct(port) : routing.Router(port, tunnelPort), log);
                while (!stop.IsCancellationRequested)
                {
                    if (listener.Child.Completion.IsCompleted || (visitor != null && visitor.Child.Completion.IsCompleted))
                        throw new IOException("代理进程已退出，请查看日志。");
                    bool ready = OwnsListener(listener.Child.Id, port) &&
                        (client || OwnsListener(visitor.Child.Id, tunnelPort)) && await Probe(tunnelPort, stop);
                    stop.ThrowIfCancellationRequested();
                    if (ready)
                    {
                        if (client && publisherReconnectPending)
                        {
                            publisherReconnectPending = false;
                            shared = false;
                            shareFailure = null;
                            if (publisher != null)
                            {
                                try { publisher.Dispose(); }
                                catch (Exception error) { log("重启代理隧道失败：" + error.Message); }
                                publisher = null;
                            }
                        }
                        if (client && publisher == null && shareFailure == null)
                        {
                            try { publisher = StartTunnel(port); }
                            catch (Exception error) { shareFailure = "共享失败：" + error.Message; log(shareFailure); }
                        }
                        if (publisher != null && publisher.Child.Completion.IsCompleted)
                            shareFailure = "共享进程已退出";
                        string systemStatus;
                        try
                        {
                            lease.Enable(port, bypass);
                            systemStatus = lease.UserChanged ? "已保留手动代理设置" :
                                client ? "本机代理已开启" : "系统代理已开启";
                        }
                        catch (Exception error) { systemStatus = "系统代理设置失败：" + error.Message; }
                        status(systemStatus + (shareFailure != null ? " · " + shareFailure :
                            client && !shared ? " · 等待连接" : ""), true);
                    }
                    else
                    {
                        lease.Suspend();
                        status(client ? "正在启动本地代理" : "等待客户端 · 请确认客户端已启动且配对码一致", false);
                    }
                    await Task.WhenAny(listener.Child.Completion, wake.WaitAsync(ready ? 4000 : 1500, stop));
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception error) { failure = error.Message; log(failure); }
            finally
            {
                wake.Dispose();
                try { lease.Dispose(); }
                catch (Exception error) { failure = "系统代理恢复失败：" + error.Message; log(failure); }
                foreach (var core in new[] { publisher, listener, visitor })
                {
                    try { if (core != null) core.Dispose(); }
                    catch (Exception error) { failure = "停止代理进程失败：" + error.Message; log(failure); }
                }
                status(failure ?? "已停止", false);
            }
        }

        // A visitor accepts TCP even with a missing publisher. A valid SOCKS5
        // negotiation proves the remote proxy answered without contacting a website.
        internal static Task<bool> Probe(int port, CancellationToken stop)
        {
            return Task.Run(() =>
            {
                using (var client = new TcpClient(AddressFamily.InterNetwork))
                using (stop.Register(client.Close))
                {
                    try
                    {
                        client.ReceiveTimeout = client.SendTimeout = 1200;
                        client.Connect(IPAddress.Loopback, port);
                        var stream = client.GetStream();
                        stream.Write(new byte[] { 5, 1, 0 }, 0, 3);
                        return stream.ReadByte() == 5 && stream.ReadByte() == 0;
                    }
                    catch (IOException) { return false; }
                    catch (SocketException) { return false; }
                    catch (ObjectDisposedException) { return false; }
                    catch (InvalidOperationException) { return false; }
                }
            });
        }

        [DllImport("iphlpapi.dll")]
        private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool sort, int family, int type, int reserved);
        private static bool OwnsListener(int pid, int port)
        {
            // MIB_TCPTABLE_OWNER_PID, IPv4 listener rows. The PID check prevents
            // adopting another program's proxy when a bind races the preflight.
            int size = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2, 3, 0);
            if (size < 4) return false;
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                uint error = GetExtendedTcpTable(buffer, ref size, false, 2, 3, 0);
                if (error == 122) return false;
                if (error != 0) throw new Win32Exception((int)error);
                int count = Marshal.ReadInt32(buffer);
                for (int i = 0; i < count; i++)
                {
                    IntPtr row = IntPtr.Add(buffer, 4 + 24 * i);
                    if (Marshal.ReadInt32(row, 20) == pid && Marshal.ReadInt32(row, 4) == 0x0100007f &&
                        (Marshal.ReadByte(row, 8) * 256 + Marshal.ReadByte(row, 9)) == port) return true;
                }
                return false;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }
}
