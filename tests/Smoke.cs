using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Serialization.Json;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace FrpGui
{
    internal static class Smoke
    {
        private static int result = 1;
        private static int exitControlPort;
        private static int exitProxyPort;
        private static readonly FakeInternet ClientInternet = new FakeInternet();
        private static readonly FakeInternet ServerInternet = new FakeInternet();
        private sealed class FakeInternet : IInternetSettings
        {
            public readonly InternetSettings Original = new InternetSettings { Flags = 13, Server = "old.test:88",
                Bypass = "old.test", Pac = "http://pac.test/config" };
            public InternetSettings Current;
            public FakeInternet() { Current = Original; }
            public InternetSettings Read() { return Current; }
            public void Write(InternetSettings value) { Current = value; }
            public void Clear() { Current = new InternetSettings { Flags = 1, Server = "", Bypass = "", Pac = "" }; }
        }

        [STAThread]
        private static int Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            string root = Path.GetFullPath(args[0]);
            using (var timeout = new System.Threading.Timer(state =>
            {
                Console.Error.WriteLine("Smoke test timed out.");
                Environment.Exit(1);
            }, null, 110000, System.Threading.Timeout.Infinite))
            using (var certificate = new X509Certificate2(args[1], "smoke-test", X509KeyStorageFlags.UserKeySet))
            using (var store = new ProfileStore(Path.Combine(root, "data")))
            using (var job = new ProcessJob())
            using (var window = new MainWindow(store, job, root, r => new SystemProxyLease(
                Path.Combine(root, "test-user-" + r), r == Role.Client ? ClientInternet : ServerInternet)))
            {
                window.Shown += async (sender, e) =>
                {
                    try { await Run(window, store, root, certificate, args.Length > 2 && args[2] == "--server-only"); }
                    catch (Exception error) { Console.Error.WriteLine(error); result = 1; Application.Exit(); }
                };
                Application.Run(window);
            }
            if (result == 0)
            {
                Check(ClientInternet.Current.Matches(ClientInternet.Original) && ServerInternet.Current.Matches(ServerInternet.Original),
                    "Tray exit restores both users");
                Check(!CanConnect(exitControlPort) && (exitProxyPort == 0 || !CanConnect(exitProxyPort)), "Tray exit stops FRP");
                Console.WriteLine("TRAY EXIT RELEASED TEST PORTS");
            }
            return result;
        }

        private static async Task Run(MainWindow window, ProfileStore store, string root, X509Certificate2 certificate, bool serverOnly)
        {
            var tabs = Find<TabControl>(window, "Roles");
            var client = tabs.TabPages[0].Controls.OfType<RolePane>().Single();
            var server = tabs.TabPages[1].Controls.OfType<RolePane>().Single();
            var pair = store.Get(Role.Client).Selected;
            Check(pair.Token == store.Get(Role.Server).Selected.Token && pair.Token.Length >= 30, "Initial paired token");
            Check(Find<TextBox>(client, "Token").UseSystemPasswordChar, "Token masking");
            Check(!pair.ProxyEnabled && pair.LocalProxyPort == 17890, "Default proxy settings");
            string legacy = Path.Combine(root, "old-format");
            Directory.CreateDirectory(legacy);
            const string roleJson = "{\"SelectedId\":\"old\",\"Profiles\":[{\"Id\":\"old\",\"Name\":\"old\",\"Mappings\":[],\"Port\":7000,\"Address\":\"127.0.0.1\"}]}";
            File.WriteAllText(Path.Combine(legacy, "profiles.json"), "{\"Client\":" + roleJson + ",\"Server\":" + roleJson + "}");
            using (var upgraded = new ProfileStore(legacy))
            {
                var old = upgraded.Get(Role.Client).Selected;
                Check(!old.ProxyEnabled && old.LocalProxyPort == 17890 && old.Id == "old", "Load legacy profiles");
            }
            TestRecovery(root);
            TestWinInetSession();
            TestLogFilter();
            TestAddressSyncCrypto();
            if (!serverOnly) await TestRouting(root);

            ProfileMenu(client, 0, "新建配置", "验收配置");
            Check((string)Find<ComboBox>(client, "Profiles").SelectedItem == "验收配置", "New profile");
            ProfileMenu(client, 1, "重命名配置", "转发验收");
            Check(store.Get(Role.Client).Selected.Name == "转发验收", "Rename profile");
            Find<ComboBox>(client, "Profiles").SelectedIndex = 0;
            Check(store.Get(Role.Client).Selected.Id == pair.Id, "Switch profile");
            Find<ComboBox>(client, "Profiles").SelectedIndex = 1;

            using (var tcp = new TcpBackend("tcp-echo", null))
            using (var http = new TcpBackend("http-echo", null))
            using (var https = new TcpBackend("https-echo", certificate))
            using (var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                var udpTask = Task.Run(async () =>
                {
                    var request = await udp.ReceiveAsync();
                    await udp.SendAsync(request.Buffer, request.Buffer.Length, request.RemoteEndPoint);
                });
                int controlPort = FreeTcpPort();
                int proxyTcp = FreeTcpPort();
                int proxyUdp = FreeUdpPort();
                int proxyHttp = FreeTcpPort();
                int proxyHttps = FreeTcpPort();
                int disabled = FreeTcpPort();
                const string token = "smoke-测试{{.Envs.FRPGUI_TEST_NOT_DEFINED}}\"\\ ";

                Fill(client, "ConnectionPort", controlPort);
                Fill(client, "Token", token);
                Add(client, "测试 TCP", 0, tcp.Port, proxyTcp.ToString());
                Dialog("编辑映射", () => Click(client, "EditMapping"), form => Fill(form, "MappingName", "转发 TCP"));
                Add(client, "测试 UDP", 1, ((IPEndPoint)udp.Client.LocalEndPoint).Port, proxyUdp.ToString());
                Add(client, "本地网页", 2, http.Port, "plain.test");
                Add(client, "本地 TLS", 3, https.Port, "tls.test");
                Add(client, "停用测试", 0, tcp.Port, disabled.ToString());
                Click(client, "ToggleMapping");
                Check(Find<DataGridView>(client, "Mappings").Rows.Count == 5, "Mapping form");
                Click(client, "SaveProfile");
                var persisted = store.Get(Role.Client).Selected;
                Check(persisted.Mappings.Count == 5 && persisted.Mappings[0].Name == "转发 TCP" &&
                    !persisted.Mappings.Last().Enabled, "Mapping persistence, edit and disable");
                string config = ConfigText.Render(Role.Client, persisted);
                Check(config.Contains("customDomains = [\"plain.test\"]") && config.Contains("customDomains = [\"tls.test\"]") &&
                    config.Contains("type = \"tcp\"") && config.Contains("type = \"udp\"") && !config.Contains("停用测试"),
                    "TOML generation for all protocols");
                Capture(window, Path.Combine(root, "client-preview.png"));

                tabs.SelectedIndex = 1;
                Fill(server, "ConnectionPort", controlPort);
                Fill(server, "Token", token);
                Fill(server, "HttpPort", proxyHttp);
                Fill(server, "HttpsPort", proxyHttps);
                string serverExe = Path.Combine(root, "frp", "frps.exe");
                string hiddenExe = serverExe + ".fixture";
                File.Move(serverExe, hiddenExe);
                try
                {
                    Click(server, "ToggleCore");
                    await server.ActiveTask;
                    Check(Logs(server).Contains("缺少 FRP 核心 frps.exe"), "Missing core shown");
                }
                finally { File.Move(hiddenExe, serverExe); }

                var occupied = new TcpListener(IPAddress.Loopback, controlPort);
                try
                {
                    occupied.Start();
                    Click(server, "ToggleCore");
                    await server.ActiveTask;
                    Check(Logs(server).IndexOf("bind", StringComparison.OrdinalIgnoreCase) >= 0, "Port conflict shown");
                }
                finally { occupied.Stop(); }

                Click(server, "ToggleCore");
                await Until(() => Logs(server).Contains("frps started successfully"), "frps startup", server);
                Check(Find<TextBox>(server, "ConnectionPort").ReadOnly, "Running server locks config");
                Capture(window, Path.Combine(root, "server-preview.png"));

                tabs.SelectedIndex = 0;
                Click(client, "ToggleCore");
                if (serverOnly)
                {
                    await Until(() => Logs(client).Contains("Windows 拒绝运行 frpc.exe"), "Windows block shown", client);
                    window.Close();
                    Check(!window.Visible && CanConnect(controlPort), "Closing window keeps server active");
                    Tray(window, 0);
                    Check(window.Visible, "Tray reopens the window");
                    Console.WriteLine("PROFILES, MAPPINGS, SERVER, PORT CONFLICT, MISSING CORE, WINDOWS BLOCK AND TRAY PASSED");
                    exitControlPort = controlPort;
                    result = 0;
                    Tray(window, 1);
                    return;
                }
                await Until(() => Logs(client).Split(new[] { "start proxy success" }, StringSplitOptions.None).Length >= 5,
                    "4 proxies registered", client);
                Check(!Logs(client).Contains(token), "Token excluded from logs");
                Check(await Request(proxyTcp, null, false) == "tcp-echo", "TCP forwarding");
                using (var probe = new UdpClient())
                {
                    probe.Connect(IPAddress.Loopback, proxyUdp);
                    byte[] message = Encoding.ASCII.GetBytes("udp-echo");
                    await probe.SendAsync(message, message.Length);
                    var reply = probe.ReceiveAsync();
                    Check(await Task.WhenAny(reply, Task.Delay(3000)) == reply &&
                        Encoding.ASCII.GetString((await reply).Buffer) == "udp-echo", "UDP forwarding");
                }
                await udpTask;
                Check((await Request(proxyHttp, "plain.test", false)).EndsWith("http-echo"), "HTTP forwarding");
                Check((await Request(proxyHttps, "tls.test", true)).EndsWith("https-echo"), "HTTPS forwarding");
                Check(!CanConnect(disabled), "Disabled proxy does not listen");

                window.Close();
                Check(!window.Visible && await Request(proxyTcp, null, false) == "tcp-echo", "Closing window keeps tunnel active");
                Tray(window, 0);
                Check(window.Visible, "Tray reopens the window");

                Click(client, "ToggleCore");
                await client.ActiveTask;
                Fill(client, "Token", "wrong-smoke-token");
                Click(client, "ToggleCore");
                await client.ActiveTask;
                Check(Logs(client).IndexOf("token", StringComparison.OrdinalIgnoreCase) >= 0 &&
                    Logs(client).Contains("退出代码"), "Authentication failure shown");
                Fill(client, "Token", token);
                Click(client, "ToggleCore");
                await Until(() => CanConnect(proxyTcp), "Restart client", client);

                await ProxyChecks(window, client, server, store, root, http.Port, https.Port, proxyTcp);
                await TestDynamicAddressSync(window, client, server, store, proxyTcp);

                exitControlPort = controlPort;
                exitProxyPort = proxyTcp;
                Console.WriteLine("SAVED PROFILES, FOUR PROTOCOLS, DISABLED MAPPING, TRAY AND AUTH CHECKS PASSED");
                result = 0;
                Tray(window, 1);
            }
        }

        private static void TestRecovery(string root)
        {
            var fake = new FakeInternet();
            string dir = Path.Combine(root, "recovery-test");
            using (var lease = new SystemProxyLease(dir, fake))
            {
                lease.Enable(17890, "<local>");
                Check(fake.Current.Server == "127.0.0.1:17890", "Apply manual proxy");
                lease.Suspend();
                Check(fake.Current.Matches(fake.Original), "Restore flags, PAC, bypass and previous proxy");
                lease.Enable(17890, "<local>");
                fake.Current = new InternetSettings { Flags = 1, Bypass = "manual" };
                lease.Suspend();
                lease.Enable(17890, "<local>");
                Check(lease.UserChanged && fake.Current.Bypass == "manual", "Retain user's override on reconnect");
            }
            var applied = new InternetSettings { Flags = 3, Server = "127.0.0.1:17890" };
            fake.Current = applied;
            using (var file = File.Create(Path.Combine(dir, "restore.json")))
                new DataContractJsonSerializer(typeof(ProxyChange)).WriteObject(file,
                    new ProxyChange { Before = fake.Original, Applied = applied });
            using (var lease = new SystemProxyLease(dir, fake)) lease.Recover();
            Check(fake.Current.Matches(fake.Original) && !File.Exists(Path.Combine(dir, "restore.json")), "Crash recovery");
            using (var lease = new SystemProxyLease(dir, fake)) lease.Clear();
            Check(fake.Current.Flags == 1 && String.IsNullOrEmpty(fake.Current.Server) && String.IsNullOrEmpty(fake.Current.Pac),
                "Clear resets WinINet system proxy");
        }

        private static void TestLogFilter()
        {
            var buffer = new RolePane.LogBuffer();
            buffer.Add("2026-01-01 12:00:00.001 [I] [proxy/stcp.go:100] [session] [frpgui-1234567890ABCDEF12345678] get a user connection [127.0.0.1:12345]");
            buffer.Add("2026-01-01 12:00:00.002 [W] failed to reconnect");
            buffer.Add("2026-01-01 12:00:01.003 [W] failed to reconnect");
            buffer.Add("2026-01-01 12:00:02.004 [I] [web] get a user connection [127.0.0.1:12345]");
            int version = 0;
            string text = buffer.Read(ref version);
            Check(!text.Contains("frpgui-") && text.Contains("共 2 次") && text.Contains("[web]"), "Filter managed probe logs only");
            Console.WriteLine("LOG FILTER PASSED");
        }

        private static void TestAddressSyncCrypto()
        {
            const string frpToken = "unit-frp-token-123456";
            string sealedPayload = AddressSyncClient.Seal("114.114.114.114", frpToken);
            Check(sealedPayload.StartsWith("FGIP1:", StringComparison.Ordinal) && !sealedPayload.Contains("114.114.114.114"),
                "Sealed endpoint hides plaintext IP");
            Check(AddressSyncClient.Open(sealedPayload, frpToken) == "114.114.114.114", "Decrypt endpoint roundtrip");
            bool wrongTokenFailed = false;
            try { AddressSyncClient.Open(sealedPayload, "wrong-token"); }
            catch (InvalidDataException) { wrongTokenFailed = true; }
            Check(wrongTokenFailed, "Wrong FRP token rejected");
            bool pendingFailed = false;
            try { AddressSyncClient.Open(AddressSyncClient.PendingMarker, frpToken); }
            catch (InvalidDataException) { pendingFailed = true; }
            Check(pendingFailed, "Pending marker rejected");
            string share = AddressSyncClient.EncodeShareCode("gitee", "abc123456", "secret-sync-tok");
            string p, g, t;
            Check(AddressSyncClient.TryDecodeShareCode(share, out p, out g, out t) &&
                p == "gitee" && g == "abc123456" && t == "secret-sync-tok", "Share code roundtrip");
            Check(AddressSyncClient.IsPublicIpv4(IPAddress.Parse("114.114.114.114")) &&
                !AddressSyncClient.IsPublicIpv4(IPAddress.Parse("127.0.0.1")) &&
                !AddressSyncClient.IsPublicIpv4(IPAddress.Parse("192.168.1.2")) &&
                !AddressSyncClient.IsPublicIpv4(IPAddress.Parse("100.64.0.1")) &&
                !AddressSyncClient.IsPublicIpv4(IPAddress.Parse("10.0.0.5")), "Public IPv4 classification");
            Console.WriteLine("ADDRESS SYNC CRYPTO PASSED");
        }

        private static async Task TestDynamicAddressSync(MainWindow window, RolePane client, RolePane server,
            ProfileStore store, int mappingPort)
        {
            var tabs = Find<TabControl>(window, "Roles");
            const string syncSecret = "smoke-gitee-secret-token-999";
            using (var mock = new MockGiteeServer(syncSecret, "127.0.0.2"))
            {
                string prevBase = AddressSyncClient.ApiBaseUrl;
                string[] prevProbes = AddressSyncClient.IpProbeUrls;
                bool prevPrivate = AddressSyncClient.AllowPrivateProbeIp;
                TimeSpan prevServer = AddressSyncClient.ServerInterval;
                TimeSpan prevClient = AddressSyncClient.ClientInterval;
                TimeSpan prevRetry = AddressSyncClient.RetryInterval;
                TimeSpan prevWake = AddressSyncClient.WakeCooldown;
                AddressSyncClient.ApiBaseUrl = "http://127.0.0.1:" + mock.Port + "/gists";
                AddressSyncClient.IpProbeUrls = new[] { "http://127.0.0.1:" + mock.Port + "/probe" };
                AddressSyncClient.AllowPrivateProbeIp = true;
                AddressSyncClient.ServerInterval = TimeSpan.FromMilliseconds(350);
                AddressSyncClient.ClientInterval = TimeSpan.FromMilliseconds(350);
                AddressSyncClient.RetryInterval = TimeSpan.FromMilliseconds(250);
                AddressSyncClient.WakeCooldown = TimeSpan.FromMilliseconds(150);
                try
                {
                    tabs.SelectedIndex = 0;
                    if (Find<Button>(client, "ToggleCore").Text == "停止")
                    {
                        Click(client, "ToggleCore");
                        await client.ActiveTask;
                    }
                    tabs.SelectedIndex = 1;
                    if (Find<Button>(server, "ToggleCore").Text == "停止")
                    {
                        Click(server, "ToggleCore");
                        await server.ActiveTask;
                    }
                    Fill(server, "Address", "0.0.0.0");
                    string createdGist = await AddressSyncClient.CreateGistAsync(syncSecret, System.Threading.CancellationToken.None);
                    Check(AddressSyncClient.ValidGistId(createdGist), "Mock Gitee create gist");
                    Dialog("动态地址同步", () => Click(server, "DynamicSync"), form =>
                    {
                        Find<CheckBox>(form, "SyncEnabled").Checked = true;
                        Fill(form, "SyncToken", syncSecret);
                        Fill(form, "SyncGistId", createdGist);
                    });
                    Click(server, "ToggleCore");
                    await Until(() => Logs(server).Contains("动态地址已同步到 Gitee：127.0.0.2"), "Server pushed initial IP", server);
                    Check(!Logs(server).Contains(syncSecret), "Sync token excluded from server logs");

                    tabs.SelectedIndex = 0;
                    Fill(client, "Address", "127.0.0.9");
                    string shareCode = AddressSyncClient.EncodeShareCode("gitee", createdGist, syncSecret);
                    Clipboard.SetText(shareCode);
                    Dialog("动态地址同步", () => Click(client, "DynamicSync"), form =>
                    {
                        Click(form, "PasteSyncCode");
                        Check(Find<TextBox>(form, "SyncGistId").Text == createdGist &&
                            Find<CheckBox>(form, "SyncEnabled").Checked, "Paste sync share code");
                    });
                    Click(client, "ToggleCore");
                    await Until(() => Find<TextBox>(client, "Address").Text == "127.0.0.2" && CanConnect(mappingPort),
                        "Client pulled initial IP and connected", client);
                    Check(await Request(mappingPort, null, false) == "tcp-echo", "TCP works via synced IP 127.0.0.2");

                    mock.CurrentIp = "127.0.0.1";
                    await Until(() => Logs(server).Contains("动态地址已同步到 Gitee：127.0.0.1"), "Server pushed updated IP", server);
                    await Until(() => Find<TextBox>(client, "Address").Text == "127.0.0.1" &&
                        Logs(client).Contains("已切换到新服务端地址 127.0.0.1"), "Client switched to new IP seamlessly", client);
                    await Until(() => CanConnect(mappingPort), "TCP tunnel reconnected on new IP", client);
                    Check(await Request(mappingPort, null, false) == "tcp-echo", "TCP works after seamless IP switch");
                    Check(store.Get(Role.Client).Selected.Address == "127.0.0.1", "Synced IP persisted to client profile");
                    Check(!Logs(client).Contains(syncSecret), "Sync token excluded from client logs");
                    Console.WriteLine("DYNAMIC ADDRESS SYNC AND SEAMLESS RECONNECT PASSED");
                }
                finally
                {
                    AddressSyncClient.ApiBaseUrl = prevBase;
                    AddressSyncClient.IpProbeUrls = prevProbes;
                    AddressSyncClient.AllowPrivateProbeIp = prevPrivate;
                    AddressSyncClient.ServerInterval = prevServer;
                    AddressSyncClient.ClientInterval = prevClient;
                    AddressSyncClient.RetryInterval = prevRetry;
                    AddressSyncClient.WakeCooldown = prevWake;
                }
            }
        }

        private sealed class MockGiteeServer : IDisposable
        {
            private readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            private readonly string expectedToken;
            private readonly Dictionary<string, string> gists = new Dictionary<string, string>();
            private readonly object gate = new object();
            public volatile string CurrentIp;
            public int Port { get { return ((IPEndPoint)listener.LocalEndpoint).Port; } }

            public MockGiteeServer(string expectedToken, string initialIp)
            {
                this.expectedToken = expectedToken;
                CurrentIp = initialIp;
                listener.Start();
                Task.Run(async () =>
                {
                    try
                    {
                        while (true)
                            using (var socket = await listener.AcceptTcpClientAsync())
                            using (var stream = socket.GetStream())
                                await Handle(stream);
                    }
                    catch (ObjectDisposedException) { }
                    catch (SocketException) { }
                });
            }

            private async Task Handle(NetworkStream stream)
            {
                var buffer = new byte[16384];
                int read = 0;
                int headerEnd = -1;
                while (read < buffer.Length)
                {
                    int n = await stream.ReadAsync(buffer, read, buffer.Length - read);
                    if (n <= 0) break;
                    read += n;
                    string head = Encoding.ASCII.GetString(buffer, 0, read);
                    headerEnd = head.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                    if (headerEnd >= 0) break;
                }
                if (headerEnd < 0) return;
                string headerText = Encoding.ASCII.GetString(buffer, 0, headerEnd);
                string[] lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
                string[] requestLine = lines[0].Split(' ');
                string method = requestLine[0];
                string path = requestLine[1];
                int contentLength = 0;
                string auth = "";
                for (int i = 1; i < lines.Length; i++)
                {
                    int sep = lines[i].IndexOf(':');
                    if (sep <= 0) continue;
                    string name = lines[i].Substring(0, sep).Trim();
                    string val = lines[i].Substring(sep + 1).Trim();
                    if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) Int32.TryParse(val, out contentLength);
                    if (name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)) auth = val;
                }
                int bodyStart = headerEnd + 4;
                var bodyBytes = new MemoryStream();
                if (read > bodyStart) bodyBytes.Write(buffer, bodyStart, read - bodyStart);
                while (bodyBytes.Length < contentLength)
                {
                    int n = await stream.ReadAsync(buffer, 0, Math.Min(buffer.Length, contentLength - (int)bodyBytes.Length));
                    if (n <= 0) break;
                    bodyBytes.Write(buffer, 0, n);
                }
                string body = Encoding.UTF8.GetString(bodyBytes.ToArray());

                int status = 200;
                string responseBody;
                if (method == "GET" && path == "/probe")
                {
                    responseBody = CurrentIp;
                }
                else if (auth != "Bearer " + expectedToken)
                {
                    status = 401;
                    responseBody = "{\"message\":\"unauthorized\"}";
                }
                else if (method == "POST" && path == "/gists")
                {
                    string id = "mockgist" + Guid.NewGuid().ToString("N").Substring(0, 8);
                    var json = new JavaScriptSerializer();
                    string content = ExtractContent(json, body) ?? "pending";
                    lock (gate) gists[id] = content;
                    responseBody = json.Serialize(new Dictionary<string, object>
                    {
                        { "id", id },
                        { "public", false },
                        { "files", new Dictionary<string, object> { { AddressSyncClient.PayloadFileName, new Dictionary<string, string> { { "content", content } } } } }
                    });
                }
                else if (path.StartsWith("/gists/", StringComparison.Ordinal))
                {
                    string id = path.Substring("/gists/".Length);
                    var json = new JavaScriptSerializer();
                    lock (gate)
                    {
                        if (!gists.ContainsKey(id))
                        {
                            status = 404;
                            responseBody = "{\"message\":\"not found\"}";
                        }
                        else
                        {
                            if (method == "PATCH")
                            {
                                string content = ExtractContent(json, body);
                                if (content != null) gists[id] = content;
                            }
                            responseBody = json.Serialize(new Dictionary<string, object>
                            {
                                { "id", id },
                                { "files", new Dictionary<string, object> { { AddressSyncClient.PayloadFileName, new Dictionary<string, string> { { "content", gists[id] } } } } }
                            });
                        }
                    }
                }
                else
                {
                    status = 404;
                    responseBody = "not found";
                }

                byte[] payload = Encoding.UTF8.GetBytes(responseBody);
                string statusText = status == 200 ? "OK" : status == 401 ? "Unauthorized" : "Not Found";
                string headers = "HTTP/1.1 " + status + " " + statusText + "\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: " +
                    payload.Length + "\r\nConnection: close\r\n\r\n";
                byte[] headerBytes = Encoding.ASCII.GetBytes(headers);
                await stream.WriteAsync(headerBytes, 0, headerBytes.Length);
                await stream.WriteAsync(payload, 0, payload.Length);
            }

            private static string ExtractContent(JavaScriptSerializer json, string body)
            {
                var map = json.Deserialize<Dictionary<string, object>>(body);
                if (map == null || !map.ContainsKey("files")) return null;
                var files = map["files"] as Dictionary<string, object>;
                if (files == null || !files.ContainsKey(AddressSyncClient.PayloadFileName)) return null;
                var entry = files[AddressSyncClient.PayloadFileName] as Dictionary<string, object>;
                return entry != null && entry.ContainsKey("content") ? Convert.ToString(entry["content"]) : null;
            }

            public void Dispose() { listener.Stop(); }
        }

        private static async Task TestRouting(string root)
        {
            var fixture = Path.Combine(root, "import-rules.json");
            File.WriteAllText(fixture, "{\"routing\":{\"rules\":[{\"outboundTag\":\"direct\",\"domain\":[\"domain:office.example\",\"my-media\"]}," +
                "{\"outboundTag\":\"direct\",\"ip\":[\"8.8.4.4\"]},{\"outboundTag\":\"direct\",\"port\":\"22\",\"domain\":[\"domain:restricted.test\"]}]}}");
            var routing = new ProxyRouting(ProxyRouting.Import(fixture) + "\nhttps://team.example/path\n2001:db8::/32");
            Check(routing.RulesText.Contains("keyword:my-media") && !routing.RulesText.Contains("restricted.test"), "Import only unconditional rules");
            var bypass = routing.WindowsBypass().Split(';');
            Check(bypass.Contains("*.mp.microsoft.com") && bypass.Contains("storeedge.microsoft.com") &&
                bypass.Contains("oneocsp.microsoft.com") && bypass.Contains("*.digicert.com") &&
                bypass.Contains("*.team.example") && !bypass.Contains("*.microsoft.com"), "Store and custom WinINet exceptions");
            int entry = FreeTcpPort(), exit = FreeTcpPort();
            var json = new JavaScriptSerializer();
            using (var direct = new TcpBackend("DIRECT", null))
            using (var remote = new TcpBackend("TUNNEL", null))
            using (var job = new ProcessJob())
            {
                // Replace only the final destination of each freedom outbound with a
                // distinct loopback origin. The real routing rules and SOCKS hop stay in use.
                string directConfig = ProxyConfig.Direct(exit);
                int dohIndex = directConfig.IndexOf("https+local://1.1.1.1/dns-query", StringComparison.Ordinal);
                int localIndex = directConfig.IndexOf("\"address\":\"localhost\"", StringComparison.Ordinal);
                Check(dohIndex > 0 && localIndex > dohIndex &&
                    directConfig.Contains("https+local://8.8.8.8/dns-query") &&
                    directConfig.Contains("\"skipFallback\":true") &&
                    directConfig.Contains("\"domainStrategy\":\"UseIPv4\""), "Client direct proxy prioritizes DoH IPv4 DNS ahead of localhost");
                string routerConfig = routing.Router(entry, exit);
                string[] configs = { directConfig, routerConfig };
                int[] origins = { remote.Port, direct.Port };
                var children = new List<ChildProcess>();
                var coreLog = new StringBuilder();
                try
                {
                    for (int i = 0; i < configs.Length; i++)
                    {
                        var config = json.Deserialize<Dictionary<string, object>>(configs[i]);
                        var outbounds = ((System.Collections.IEnumerable)config["outbounds"]).Cast<Dictionary<string, object>>();
                        outbounds.Single(o => (string)o["protocol"] == "freedom")["settings"] = new { redirect = "127.0.0.1:" + origins[i] };
                        config["dns"] = new { hosts = new Dictionary<string, string> {
                            { "resolved.example.test", "223.5.5.5" },
                            { "x.ai", "223.5.5.5" },
                            { "grok.com", "223.5.5.5" }
                        } };
                        string path = Path.Combine(root, "test-route-" + i + ".json");
                        File.WriteAllText(path, json.Serialize(config));
                        children.Add(job.Start(Path.Combine(root, "xray", "xray.exe"), path, false,
                            line => { lock (coreLog) coreLog.AppendLine(line); }));
                    }
                    for (int i = 0; i < 60 && (!CanConnect(entry) || !CanConnect(exit)); i++) await Task.Delay(100);
                    foreach (string host in new[] { "www.baidu.com", "10.0.0.1", "223.5.5.5", "resolved.example.test", "sub.office.example",
                        "www.my-media.test", "team.example", "8.8.4.4", "storeedge.microsoft.com", "licensing.md.mp.microsoft.com",
                        "oneocsp.microsoft.com", "ocsp.digicert.com",
                        "licensing.mp.microsoft.com", "test.dl.delivery.mp.microsoft.com",
                        "www.google.com", "api.openai.com", "chatgpt.com", "x.ai", "grok.com", "accounts.x.ai", "8.8.8.8" })
                    {
                        using (var socket = new TcpClient())
                        {
                            await socket.ConnectAsync(IPAddress.Loopback, entry);
                            var stream = socket.GetStream();
                            byte[] request = Encoding.ASCII.GetBytes("GET http://" + host + "/ HTTP/1.1\r\nHost: " + host + "\r\nConnection: close\r\n\r\n");
                            await stream.WriteAsync(request, 0, request.Length);
                            using (var reader = new StreamReader(stream))
                            {
                                var read = reader.ReadToEndAsync();
                                string expected = host == "www.google.com" || host == "api.openai.com" || host == "chatgpt.com" ||
                                    host == "x.ai" || host == "grok.com" || host == "accounts.x.ai" || host == "8.8.8.8" ? "TUNNEL" : "DIRECT";
                                Check(await Task.WhenAny(read, Task.Delay(5000)) == read && (await read).EndsWith(expected),
                                    "Unexpected outbound for " + host + ", expected " + expected);
                            }
                        }
                    }
                }
                catch { lock (coreLog) Console.Error.WriteLine(coreLog.ToString()); throw; }
                finally
                {
                    foreach (var child in children) { child.Stop(); child.Completion.Wait(); child.Dispose(); }
                }
            }
            Console.WriteLine("ACTUAL XRAY ROUTES: CHINA, LAN, STORE, CUSTOM, GOOGLE AND DEFAULT PASSED");
        }

        [DllImport("wininet.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr InternetOpenW(string agent, int access, string proxy, string bypass, int flags);
        [DllImport("wininet.dll")]
        private static extern bool InternetCloseHandle(IntPtr handle);
        private static void TestWinInetSession()
        {
            // Microsoft documents INTERNET_OPTION_PER_CONNECTION_OPTION on an
            // InternetOpen handle as process-scoped. Never pass NULL on write.
            var native = new WinInetSettings();
            var fullOriginal = native.Read();
            var original = WinInetSettings.Transfer(IntPtr.Zero, null);
            IntPtr handle = InternetOpenW("FrpGUI isolated test", 1, null, null, 0);
            Check(handle != IntPtr.Zero, "Open private WinINet session");
            try
            {
                var target = new InternetSettings { Flags = 3, Server = "127.0.0.1:17890", Bypass = new ProxyRouting("example.org").WindowsBypass() };
                WinInetSettings.Transfer(handle, target);
                Check(WinInetSettings.Transfer(handle, null).Matches(target), "WinINet connection options applied");
                WinInetSettings.Transfer(handle, original);
                Check(WinInetSettings.Transfer(handle, null).Matches(original), "WinINet connection options restored");
            }
            finally { InternetCloseHandle(handle); }
            string testEnvKey = @"Software\FrpGUI-Smoke-" + Guid.NewGuid().ToString("N");
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(testEnvKey))
                {
                    key.SetValue("HTTP_PROXY", "http://127.0.0.1:17890", RegistryValueKind.String);
                    key.SetValue("ALL_PROXY", "socks5://127.0.0.1:1080", RegistryValueKind.String);
                }
                Check(WinInetSettings.ClearEnvironment(testEnvKey), "ClearEnvironment removes stale proxy vars");
                Check(!WinInetSettings.ClearEnvironment(testEnvKey), "ClearEnvironment is a no-op when clean");
                using (var key = Registry.CurrentUser.OpenSubKey(testEnvKey, false))
                    Check(key.GetValue("HTTP_PROXY") == null && key.GetValue("ALL_PROXY") == null,
                        "Stale proxy env vars deleted");
            }
            finally { Registry.CurrentUser.DeleteSubKeyTree(testEnvKey, false); }
            Check(native.Read().Matches(fullOriginal), "User proxy preserved by isolated session");
            Console.WriteLine("NATIVE WININET SESSION CHECK PASSED");
        }

        private static async Task ProxyChecks(MainWindow window, RolePane client, RolePane server,
            ProfileStore store, string root, int httpPort, int tlsPort, int mappingPort)
        {
            var tabs = Find<TabControl>(window, "Roles");
            var enableClient = Find<CheckBox>(client, "ProxyEnabled");
            var enableServer = Find<CheckBox>(server, "ProxyEnabled");
            int direct = FreeTcpPort(), visitor = FreeTcpPort();
            string code = null;
            tabs.SelectedIndex = 1;
            Click(server, "ToggleCore");
            await server.ActiveTask;
            tabs.SelectedIndex = 0;
            // Start the direct proxy while frps is offline.
            if (!Find<Button>(client, "ToggleCore").Text.Equals("启动"))
            {
                Click(client, "ToggleCore");
                await client.ActiveTask;
            }
            Dialog("代理设置", () => enableClient.Checked = true, form => {
                Fill(form, "LocalProxyPort", direct);
                code = Find<TextBox>(form, "PairingCode").Text;
                Check(ProxyConfig.ValidCode(code), "Generated pairing code");
            });
            Click(client, "ToggleCore");
            await Until(() => ClientInternet.Current.Server == "127.0.0.1:" + direct, "Offline direct proxy", client);
            await VerifyProxy(direct, httpPort, tlsPort);
            Capture(window, Path.Combine(root, "client-proxy.png"));
            tabs.SelectedIndex = 1;
            Dialog("代理设置", () => enableServer.Checked = true, form => {
                Fill(form, "PairingCode", ProxyConfig.NewCode());
                Fill(form, "LocalProxyPort", visitor);
            });
            Click(server, "ToggleCore");
            await Until(() => CanConnect(visitor), "Visitor has bound local port", server);
            await Task.Delay(1750);
            Check(ServerInternet.Current.Matches(ServerInternet.Original) && server.Controls.Find("LaunchAntigravity", true).Length == 0,
                "Listening router alone does not switch system settings for a wrong pairing");
            Click(server, "ToggleCore");
            await server.ActiveTask;
            Dialog("代理设置", () => Click(server, "ProxySettings"), form => Fill(form, "PairingCode", code));
            Click(server, "ToggleCore");
            await Until(() => ServerInternet.Current.Server == "127.0.0.1:" + visitor, "Paired visitor", server);
            Click(server, "ClearSystemProxy");
            await Until(() => !enableServer.Checked && ServerInternet.Current.Flags == 1 && String.IsNullOrEmpty(ServerInternet.Current.Server) &&
                Find<Button>(server, "ClearSystemProxy").Enabled, "Clear system proxy button", server);
            ServerInternet.Current = ServerInternet.Original;
            enableServer.Checked = true;
            await Until(() => ServerInternet.Current.Server == "127.0.0.1:" + visitor, "Re-enable after clear", server);
            Dialog("代理设置", () => Click(server, "ProxySettings"), form =>
            {
                var rulesBox = Find<TextBox>(form, "DirectRules");
                Check(rulesBox.AcceptsReturn && rulesBox.MaxLength == 0 && !rulesBox.ReadOnly, "DirectRules allows multiline unrestricted edits");
                rulesBox.AppendText(Environment.NewLine + "live-edit.example");
                Fill(form, "NewDirectRule", "grok.com");
                Click(form, "AddDirectRule");
                Check(rulesBox.Text.Contains("domain:grok.com") && Find<TextBox>(form, "NewDirectRule").Text == "", "Quick-add appends grok.com");
                CaptureForm(form, Path.Combine(root, "proxy-settings-dialog.png"));
            });
            await Until(() =>
            {
                var bypassList = (ServerInternet.Current.Bypass ?? "").Split(';');
                return bypassList.Contains("*.live-edit.example") && bypassList.Contains("grok.com") && bypassList.Contains("*.grok.com");
            }, "Apply whitelist while running", server);
            Check(store.Get(Role.Server).Selected.DirectRules.Contains("domain:live-edit.example") &&
                store.Get(Role.Server).Selected.DirectRules.Contains("domain:grok.com"), "Edited rules saved to active profile");
            await VerifyProxy(visitor, httpPort, tlsPort);
            Capture(window, Path.Combine(root, "server-proxy.png"));
            Check(await Request(mappingPort, null, false) == "tcp-echo", "Ordinary mapping alongside STCP");
            Click(server, "ToggleCore");
            await server.ActiveTask;
            Check(ServerInternet.Current.Matches(ServerInternet.Original) && ClientInternet.Current.Server == "127.0.0.1:" + direct,
                "Stopping frps restores only the server");
            await VerifyProxy(direct, httpPort, tlsPort);
            Click(server, "ToggleCore");
            await Until(() => ServerInternet.Current.Server == "127.0.0.1:" + visitor, "frps restart reconnects", server);
            tabs.SelectedIndex = 0;
            enableClient.Checked = false;
            await Until(() => ClientInternet.Current.Matches(ClientInternet.Original), "Client restored", client);
            await Until(() => ServerInternet.Current.Matches(ServerInternet.Original), "Lost publisher restores server", server);
            var occupied = new TcpListener(IPAddress.Loopback, direct);
            try
            {
                occupied.Start();
                enableClient.Checked = true;
                await Until(() => Find<Label>(client, "ProxyStatus").Text.Contains("无法监听"), "Occupied proxy port reported", client);
                Check(ClientInternet.Current.Matches(ClientInternet.Original), "Occupied port is not adopted");
                enableClient.Checked = false;
            }
            finally { occupied.Stop(); }
            enableClient.Checked = true;
            await Until(() => ServerInternet.Current.Server == "127.0.0.1:" + visitor, "Publisher reconnect", server);
            window.Close();
            Check(!window.Visible && await ProxyRuntime.Probe(visitor, System.Threading.CancellationToken.None), "Proxy survives tray hide");
            Tray(window, 0);
            Check(store.Get(Role.Client).Selected.PairingCode == code && store.Get(Role.Server).Selected.LocalProxyPort == visitor,
                "Persist pairing and independent ports");
            // Two simulated PCs share one host. Exercise each default endpoint
            // in turn, without disturbing any proxy the real user is running.
            if (!System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(ep => ep.Port == 17890))
            {
                await ChangePort(client, enableClient, ClientInternet, 17890);
                await VerifyProxy(17890, httpPort, tlsPort);
                Capture(window, Path.Combine(root, "client-proxy.png"));
                await ChangePort(client, enableClient, ClientInternet, direct);
                tabs.SelectedIndex = 1;
                await ChangePort(server, enableServer, ServerInternet, 17890);
                await VerifyProxy(17890, httpPort, tlsPort);
                Capture(window, Path.Combine(root, "server-proxy.png"));
                Console.WriteLine("DEFAULT PORT VERIFIED ON BOTH ROLES");
            }
            Console.WriteLine("BOTH PROXY ENDPOINTS, HTTP, HTTPS CONNECT, SOCKS5 TCP, RECOVERY, PAIRING AND RECONNECT PASSED");
        }

        private static async Task ChangePort(RolePane pane, CheckBox toggle, FakeInternet internet, int port)
        {
            toggle.Checked = false;
            await Until(() => toggle.Enabled && internet.Current.Matches(internet.Original), "Release previous endpoint", pane);
            Dialog("代理设置", () => Click(pane, "ProxySettings"), form => Fill(form, "LocalProxyPort", port));
            toggle.Checked = true;
            await Until(() => internet.Current.Server == "127.0.0.1:" + port, "Apply changed port", pane);
        }

        private static async Task VerifyProxy(int proxyPort, int httpPort, int tlsPort)
        {
            foreach (string protocol in new[] { "http", "connect", "socks5h" })
            {
                string endpoint = (protocol == "socks5h" ? "socks5h" : "http") + "://127.0.0.1:" + proxyPort;
                string url = protocol == "connect" ? "https://127.0.0.1:" + tlsPort : "http://127.0.0.1:" + httpPort;
                var psi = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "curl.exe"),
                    "--disable --silent --show-error --insecure --noproxy \"\" --max-time 7 --proxy " + endpoint + " " + url)
                    { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                using (var process = Process.Start(psi))
                {
                    string body = await process.StandardOutput.ReadToEndAsync();
                    string error = await process.StandardError.ReadToEndAsync();
                    await Task.Run(() => process.WaitForExit());
                    Check(process.ExitCode == 0 && body == (protocol == "connect" ? "https-echo" : "http-echo"),
                        protocol + " via " + endpoint + ": " + error + " " + body);
                }
            }
        }

        private static T Find<T>(Control parent, string name) where T : Control
        {
            return parent.Controls.Find(name, true).OfType<T>().Single();
        }

        private static void Fill(Control parent, string name, object value) { Find<TextBox>(parent, name).Text = value.ToString(); }
        private static void Click(Control parent, string name)
        {
            var button = Find<Button>(parent, name);
            Check(button.Enabled && button.Visible, name + " is visible and enabled");
            button.PerformClick();
        }
        private static string Logs(RolePane pane) { return Find<TextBox>(pane, "RuntimeLog").Text; }

        private static void ProfileMenu(RolePane pane, int item, string dialogue, string name)
        {
            var menu = (ContextMenuStrip)typeof(RolePane).GetField("profileMenu", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(pane);
            Dialog(dialogue, () => menu.Items[item].PerformClick(), form => Fill(form, "ProfileName", name));
        }

        private static void Add(RolePane pane, string name, int protocol, int localPort, string entry)
        {
            Dialog("添加映射", () => Click(pane, "AddMapping"), form =>
            {
                Fill(form, "MappingName", name);
                Find<ComboBox>(form, "Protocol").SelectedIndex = protocol;
                Fill(form, "LocalPort", localPort);
                Fill(form, "RemoteEntry", entry);
            });
        }

        private static void Dialog(string title, Action open, Action<Form> fill)
        {
            Exception failure = null;
            bool visited = false;
            using (var timer = new Timer { Interval = 75 })
            {
                timer.Tick += (sender, args) =>
                {
                    var dialog = Application.OpenForms.Cast<Form>().FirstOrDefault(form => form.Text == title);
                    if (dialog == null)
                        return;
                    timer.Stop();
                    visited = true;
                    try
                    {
                        Check(dialog.ClientSize.Height >= 115, title + " layout height");
                        fill(dialog);
                        Click(dialog, "Confirm");
                        if (dialog.DialogResult != DialogResult.OK)
                            throw new InvalidOperationException(title + " failed to accept fixture values.");
                    }
                    catch (Exception error) { failure = error; dialog.DialogResult = DialogResult.Cancel; }
                };
                timer.Start();
                open();
            }
            if (failure != null)
                throw failure;
            Check(visited, title + " opened");
        }

        private static void Tray(MainWindow window, int item)
        {
            var menu = (ContextMenuStrip)typeof(MainWindow).GetField("trayMenu", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(window);
            menu.Items[item].PerformClick();
        }

        private static void Capture(MainWindow window, string file)
        {
            CaptureForm(window, file);
        }

        private static void CaptureForm(Form form, string file)
        {
            form.Refresh();
            using (var image = new Bitmap(form.Width, form.Height))
            {
                form.DrawToBitmap(image, new Rectangle(Point.Empty, form.Size));
                image.Save(file);
            }
        }

        private static async Task Until(Func<bool> test, string label, RolePane pane)
        {
            var stopwatch = Stopwatch.StartNew();
            while (!test() && stopwatch.Elapsed < TimeSpan.FromSeconds(10))
                await Task.Delay(125);
            if (!test())
                throw new InvalidOperationException(label + ": " + Logs(pane));
        }

        private static int FreeTcpPort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            try { listener.Start(); return ((IPEndPoint)listener.LocalEndpoint).Port; }
            finally { listener.Stop(); }
        }

        private static int FreeUdpPort()
        {
            using (var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
                return ((IPEndPoint)socket.Client.LocalEndPoint).Port;
        }

        private static bool CanConnect(int port)
        {
            using (var socket = new TcpClient())
            {
                try { socket.Connect(IPAddress.Loopback, port); return true; }
                catch (SocketException) { return false; }
            }
        }

        private static async Task<string> Request(int port, string host, bool tls)
        {
            using (var socket = new TcpClient())
            {
                await socket.ConnectAsync(IPAddress.Loopback, port);
                using (var stream = socket.GetStream())
                {
                    if (!tls)
                        return await Exchange(stream, host);
                    using (var secure = new SslStream(stream, false, (sender, cert, chain, errors) =>
                        cert != null && cert.Subject == "CN=tls.test"))
                    {
                        await secure.AuthenticateAsClientAsync(host, null, SslProtocols.Tls12, false);
                        return await Exchange(secure, host);
                    }
                }
            }
        }

        private static async Task<string> Exchange(Stream stream, string host)
        {
            if (host != null)
            {
                byte[] request = Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: " + host + "\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(request, 0, request.Length);
            }
            using (var reader = new StreamReader(stream))
            {
                var reply = reader.ReadToEndAsync();
                Check(await Task.WhenAny(reply, Task.Delay(4000)) == reply, "Reply timeout");
                return await reply;
            }
        }

        private static void Check(bool check, string message) { if (!check) throw new InvalidOperationException(message); }

        private sealed class TcpBackend : IDisposable
        {
            private readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
            public int Port { get { return ((IPEndPoint)listener.LocalEndpoint).Port; } }

            public TcpBackend(string response, X509Certificate2 certificate)
            {
                listener.Start();
                Task.Run(async () =>
                {
                    try
                    {
                        while (true)
                            using (var socket = await listener.AcceptTcpClientAsync())
                            using (var stream = socket.GetStream())
                            {
                                if (certificate == null)
                                    await Respond(stream, response);
                                else
                                    using (var secure = new SslStream(stream))
                                    {
                                        await secure.AuthenticateAsServerAsync(certificate, false, SslProtocols.Tls12, false);
                                        await Respond(secure, response);
                                    }
                            }
                    }
                    catch (ObjectDisposedException) { }
                    catch (SocketException) { }
                });
            }

            private static async Task Respond(Stream stream, string response)
            {
                if (response != "tcp-echo")
                {
                    var reader = new StreamReader(stream);
                    while (!String.IsNullOrEmpty(await reader.ReadLineAsync())) { }
                    response = "HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: " + response.Length + "\r\n\r\n" + response;
                }
                var bytes = Encoding.ASCII.GetBytes(response);
                await stream.WriteAsync(bytes, 0, bytes.Length);
            }

            public void Dispose() { listener.Stop(); }
        }
    }
}
