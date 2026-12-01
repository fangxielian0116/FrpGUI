using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace FrpGui
{
    internal static class Smoke
    {
        private static int result = 1;
        private static int exitControlPort;
        private static int exitProxyPort;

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
            }, null, 45000, System.Threading.Timeout.Infinite))
            using (var certificate = new X509Certificate2(args[1], "smoke-test", X509KeyStorageFlags.UserKeySet))
            using (var store = new ProfileStore(Path.Combine(root, "data")))
            using (var job = new ProcessJob())
            using (var window = new MainWindow(store, job, root))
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

                exitControlPort = controlPort;
                exitProxyPort = proxyTcp;
                Console.WriteLine("SAVED PROFILES, FOUR PROTOCOLS, DISABLED MAPPING, TRAY AND AUTH CHECKS PASSED");
                result = 0;
                Tray(window, 1);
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
            window.Refresh();
            using (var image = new Bitmap(window.Width, window.Height))
            {
                window.DrawToBitmap(image, new Rectangle(Point.Empty, window.Size));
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
