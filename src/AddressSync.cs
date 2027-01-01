using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace FrpGui
{
    internal sealed class AddressSyncClient
    {
        public const string DefaultProvider = "gitee";
        public const string DefaultApiBaseUrl = "https://gitee.com/api/v5/gists";
        public const string PayloadFileName = "frpgui-endpoint.txt";
        public const string PendingMarker = "pending";
        private const string PayloadPrefix = "FGIP1:";
        private const string ShareCodePrefix = "FGS1-";
        private static readonly Regex Ipv4Pattern = new Regex(@"\b(?:\d{1,3}\.){3}\d{1,3}\b", RegexOptions.Compiled);
        private static readonly Regex GistIdPattern = new Regex(@"\A[A-Za-z0-9_-]{6,80}\z", RegexOptions.Compiled);

        public static readonly string[] DefaultIpProbeUrls =
        {
            "https://myip.ipip.net/s",
            "https://ip.3322.net",
            "https://api-ipv4.ip.sb/ip",
            "https://v4.ident.me",
            "https://ipv4.icanhazip.com"
        };

        // Test hooks for offline loopback verification.
        internal static string ApiBaseUrl = DefaultApiBaseUrl;
        internal static string[] IpProbeUrls = DefaultIpProbeUrls;
        internal static bool AllowPrivateProbeIp = false;
        internal static TimeSpan ServerInterval = TimeSpan.FromSeconds(60);
        internal static TimeSpan ClientInterval = TimeSpan.FromSeconds(45);
        internal static TimeSpan RetryInterval = TimeSpan.FromSeconds(15);
        internal static TimeSpan WakeCooldown = TimeSpan.FromSeconds(8);

        static AddressSyncClient()
        {
            try
            {
                // Preserve SystemDefault (TLS 1.3 + 1.2) on .NET 4.8; only ensure TLS 1.2 when explicitly overridden.
                if (ServicePointManager.SecurityProtocol != SecurityProtocolType.SystemDefault)
                    ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            }
            catch (NotSupportedException) { }
        }

        public static bool ValidGistId(string gistId)
        {
            return !String.IsNullOrWhiteSpace(gistId) && GistIdPattern.IsMatch(gistId.Trim());
        }

        public static bool IsConfigured(Profile profile)
        {
            return profile != null && profile.SyncEnabled &&
                !String.IsNullOrWhiteSpace(profile.SyncToken) &&
                ValidGistId(profile.SyncGistId);
        }

        public static string NormalizeProvider(string provider)
        {
            return String.IsNullOrWhiteSpace(provider) ? DefaultProvider : provider.Trim().ToLowerInvariant();
        }

        public static string EncodeShareCode(string provider, string gistId, string syncToken)
        {
            if (!ValidGistId(gistId))
                throw new InvalidDataException("请先填写或自动创建有效的代码片段 ID。");
            if (String.IsNullOrWhiteSpace(syncToken))
                throw new InvalidDataException("请先填写 Gitee 私人令牌。");
            var serializer = new JavaScriptSerializer();
            string json = serializer.Serialize(new Dictionary<string, string>
            {
                { "p", NormalizeProvider(provider) },
                { "g", gistId.Trim() },
                { "t", syncToken.Trim() }
            });
            string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(json))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');
            return ShareCodePrefix + encoded;
        }

        public static bool TryDecodeShareCode(string text, out string provider, out string gistId, out string syncToken)
        {
            provider = DefaultProvider;
            gistId = null;
            syncToken = null;
            if (String.IsNullOrWhiteSpace(text))
                return false;
            string value = text.Trim();
            if (!value.StartsWith(ShareCodePrefix, StringComparison.Ordinal))
                return false;
            try
            {
                string body = value.Substring(ShareCodePrefix.Length).Replace('-', '+').Replace('_', '/');
                switch (body.Length % 4)
                {
                    case 2: body += "=="; break;
                    case 3: body += "="; break;
                }
                string json = Encoding.UTF8.GetString(Convert.FromBase64String(body));
                var map = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
                if (map == null || !map.ContainsKey("g") || !map.ContainsKey("t"))
                    return false;
                string parsedGist = Convert.ToString(map["g"], CultureInfo.InvariantCulture);
                string parsedToken = Convert.ToString(map["t"], CultureInfo.InvariantCulture);
                if (!ValidGistId(parsedGist) || String.IsNullOrWhiteSpace(parsedToken))
                    return false;
                provider = map.ContainsKey("p") ? NormalizeProvider(Convert.ToString(map["p"], CultureInfo.InvariantCulture)) : DefaultProvider;
                gistId = parsedGist.Trim();
                syncToken = parsedToken.Trim();
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static string Seal(string ip, string frpToken)
        {
            IPAddress parsed;
            if (String.IsNullOrWhiteSpace(ip) || !IPAddress.TryParse(ip.Trim(), out parsed))
                throw new InvalidDataException("待同步的公网 IP 无效。");
            if (String.IsNullOrEmpty(frpToken))
                throw new InvalidDataException("请先设置 FRP 令牌，用于加密同步的公网 IP。");

            byte[] encKey, macKey;
            DeriveKeys(frpToken, out encKey, out macKey);
            long unix = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
            string plain = new JavaScriptSerializer().Serialize(new Dictionary<string, object>
            {
                { "v", 1 },
                { "ip", parsed.ToString() },
                { "ts", unix }
            });
            byte[] plainBytes = Encoding.UTF8.GetBytes(plain);
            byte[] iv = new byte[16];
            using (var random = RandomNumberGenerator.Create())
                random.GetBytes(iv);

            byte[] cipher;
            using (var aes = Aes.Create())
            {
                aes.KeySize = 256;
                aes.Mode = CipherMode.CBC;
                aes.Padding = PaddingMode.PKCS7;
                aes.Key = encKey;
                aes.IV = iv;
                using (var encryptor = aes.CreateEncryptor())
                    cipher = encryptor.TransformFinalBlock(plainBytes, 0, plainBytes.Length);
            }

            byte[] ivAndCipher = new byte[iv.Length + cipher.Length];
            Buffer.BlockCopy(iv, 0, ivAndCipher, 0, iv.Length);
            Buffer.BlockCopy(cipher, 0, ivAndCipher, iv.Length, cipher.Length);
            byte[] mac;
            using (var hmac = new HMACSHA256(macKey))
                mac = hmac.ComputeHash(ivAndCipher);

            byte[] combined = new byte[ivAndCipher.Length + mac.Length];
            Buffer.BlockCopy(ivAndCipher, 0, combined, 0, ivAndCipher.Length);
            Buffer.BlockCopy(mac, 0, combined, ivAndCipher.Length, mac.Length);
            return PayloadPrefix + Convert.ToBase64String(combined);
        }

        public static string Open(string payload, string frpToken)
        {
            if (String.IsNullOrWhiteSpace(payload))
                throw new InvalidDataException("代码片段内容为空，请确认服务端已启动。");
            string text = payload.Trim();
            if (String.Equals(text, PendingMarker, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("服务端尚未上报公网 IP，请先启动服务端。");
            if (String.IsNullOrEmpty(frpToken))
                throw new InvalidDataException("请先填写与服务端一致的 FRP 令牌，才能解密动态地址。");
            if (!text.StartsWith(PayloadPrefix, StringComparison.Ordinal))
                throw new InvalidDataException("代码片段中的同步数据格式无效。");

            byte[] combined;
            try { combined = Convert.FromBase64String(text.Substring(PayloadPrefix.Length)); }
            catch (FormatException) { throw new InvalidDataException("代码片段中的同步数据已损坏。"); }
            if (combined.Length < 16 + 16 + 32)
                throw new InvalidDataException("代码片段中的同步数据长度无效。");

            byte[] encKey, macKey;
            DeriveKeys(frpToken, out encKey, out macKey);
            int macOffset = combined.Length - 32;
            byte[] ivAndCipher = new byte[macOffset];
            Buffer.BlockCopy(combined, 0, ivAndCipher, 0, macOffset);
            byte[] expectedMac;
            using (var hmac = new HMACSHA256(macKey))
                expectedMac = hmac.ComputeHash(ivAndCipher);
            if (!FixedTimeEquals(expectedMac, combined, macOffset, 32))
                throw new InvalidDataException("无法解密服务端地址，请确认两端 FRP 令牌一致。");

            byte[] iv = new byte[16];
            byte[] cipher = new byte[macOffset - 16];
            Buffer.BlockCopy(ivAndCipher, 0, iv, 0, 16);
            Buffer.BlockCopy(ivAndCipher, 16, cipher, 0, cipher.Length);
            byte[] plainBytes;
            try
            {
                using (var aes = Aes.Create())
                {
                    aes.KeySize = 256;
                    aes.Mode = CipherMode.CBC;
                    aes.Padding = PaddingMode.PKCS7;
                    aes.Key = encKey;
                    aes.IV = iv;
                    using (var decryptor = aes.CreateDecryptor())
                        plainBytes = decryptor.TransformFinalBlock(cipher, 0, cipher.Length);
                }
            }
            catch (CryptographicException)
            {
                throw new InvalidDataException("无法解密服务端地址，请确认两端 FRP 令牌一致。");
            }

            var data = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(plainBytes));
            if (data == null || !data.ContainsKey("ip"))
                throw new InvalidDataException("同步数据缺少 IP 地址字段。");
            string rawIp = Convert.ToString(data["ip"], CultureInfo.InvariantCulture);
            IPAddress address;
            if (!IPAddress.TryParse(rawIp, out address))
                throw new InvalidDataException("同步数据中的 IP 地址无效。");
            return address.ToString();
        }

        private static void DeriveKeys(string frpToken, out byte[] encKey, out byte[] macKey)
        {
            using (var sha = SHA256.Create())
            {
                encKey = sha.ComputeHash(Encoding.UTF8.GetBytes("frpgui-sync-enc-v1:" + frpToken));
                macKey = sha.ComputeHash(Encoding.UTF8.GetBytes("frpgui-sync-mac-v1:" + frpToken));
            }
        }

        private static bool FixedTimeEquals(byte[] expected, byte[] actual, int actualOffset, int length)
        {
            int diff = 0;
            for (int i = 0; i < length; i++)
                diff |= expected[i] ^ actual[actualOffset + i];
            return diff == 0;
        }

        public static bool IsPublicIpv4(IPAddress address)
        {
            if (address == null || address.AddressFamily != AddressFamily.InterNetwork)
                return false;
            byte[] b = address.GetAddressBytes();
            if (b[0] == 0 || b[0] == 10 || b[0] == 127) return false;
            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return false; // CGNAT 100.64.0.0/10
            if (b[0] == 169 && b[1] == 254) return false;               // Link-local
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return false;  // RFC1918
            if (b[0] == 192 && b[1] == 168) return false;               // RFC1918
            if (b[0] >= 224) return false;                              // Multicast / reserved
            return true;
        }

        public static async Task<string> DetectPublicIpv4Async(CancellationToken stop)
        {
            Exception lastError = null;
            string[] probes = IpProbeUrls;
            foreach (string url in probes)
            {
                stop.ThrowIfCancellationRequested();
                try
                {
                    string body = await SendDirectAsync("GET", url, null, null, 6000, stop).ConfigureAwait(false);
                    var match = Ipv4Pattern.Match(body ?? "");
                    IPAddress address;
                    if (match.Success && IPAddress.TryParse(match.Value, out address) &&
                        address.AddressFamily == AddressFamily.InterNetwork &&
                        (AllowPrivateProbeIp || IsPublicIpv4(address)))
                        return address.ToString();
                    lastError = new IOException("探针返回了非公网 IPv4 地址。");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception error) { lastError = error; }
            }
            throw new IOException("无法获取本机公网 IP：" + (lastError != null ? lastError.Message : "所有探针均不可达。"), lastError);
        }

        public static async Task<string> CreateGistAsync(string syncToken, CancellationToken stop)
        {
            if (String.IsNullOrWhiteSpace(syncToken))
                throw new InvalidDataException("请先填写 Gitee 私人令牌。");
            var payload = new Dictionary<string, object>
            {
                { "description", "FrpGUI Dynamic Endpoint" },
                { "public", false },
                { "files", new Dictionary<string, object> { { PayloadFileName, new Dictionary<string, string> { { "content", PendingMarker } } } } }
            };
            string response = await SendDirectAsync("POST", ApiBaseUrl.TrimEnd('/'), syncToken.Trim(),
                new JavaScriptSerializer().Serialize(payload), 12000, stop).ConfigureAwait(false);
            var parsed = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(response);
            string id = parsed != null && parsed.ContainsKey("id") ? Convert.ToString(parsed["id"], CultureInfo.InvariantCulture) : null;
            if (!ValidGistId(id))
                throw new IOException("Gitee 未返回有效的代码片段 ID。");
            return id.Trim();
        }

        public static async Task PushEndpointAsync(string syncToken, string gistId, string frpToken, string ip, CancellationToken stop)
        {
            if (String.IsNullOrWhiteSpace(syncToken))
                throw new InvalidDataException("请先填写 Gitee 私人令牌。");
            if (!ValidGistId(gistId))
                throw new InvalidDataException("请填写有效的 Gitee 代码片段 ID。");
            string sealedPayload = Seal(ip, frpToken);
            var body = new Dictionary<string, object>
            {
                { "description", "FrpGUI Dynamic Endpoint" },
                { "files", new Dictionary<string, object> { { PayloadFileName, new Dictionary<string, string> { { "content", sealedPayload } } } } }
            };
            string url = ApiBaseUrl.TrimEnd('/') + "/" + Uri.EscapeDataString(gistId.Trim());
            await SendDirectAsync("PATCH", url, syncToken.Trim(),
                new JavaScriptSerializer().Serialize(body), 12000, stop).ConfigureAwait(false);
        }

        public static async Task<string> PullEndpointAsync(string syncToken, string gistId, string frpToken, CancellationToken stop, int? clientProxyPort = null)
        {
            if (String.IsNullOrWhiteSpace(syncToken))
                throw new InvalidDataException("请先填写 Gitee 私人令牌。");
            if (!ValidGistId(gistId))
                throw new InvalidDataException("请填写有效的 Gitee 代码片段 ID。");
            string url = ApiBaseUrl.TrimEnd('/') + "/" + Uri.EscapeDataString(gistId.Trim());
            string response = await SendGetWithFallbackAsync(url, syncToken.Trim(), 12000, stop, clientProxyPort).ConfigureAwait(false);
            var parsed = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(response);
            var files = parsed != null && parsed.ContainsKey("files") ? parsed["files"] as Dictionary<string, object> : null;
            if (files == null || files.Count == 0)
                throw new InvalidDataException("代码片段中没有任何文件。");
            Dictionary<string, object> entry = null;
            if (files.ContainsKey(PayloadFileName))
                entry = files[PayloadFileName] as Dictionary<string, object>;
            if (entry == null)
            {
                foreach (var pair in files)
                {
                    entry = pair.Value as Dictionary<string, object>;
                    if (entry != null) break;
                }
            }
            string content = entry != null && entry.ContainsKey("content") ? Convert.ToString(entry["content"], CultureInfo.InvariantCulture) : null;
            return Open(content, frpToken);
        }

        private static async Task<string> SendGetWithFallbackAsync(string url, string bearerToken, int timeoutMs, CancellationToken stop, int? clientProxyPort)
        {
            Exception firstError;
            try
            {
                return await SendDirectAsync("GET", url, bearerToken, null, timeoutMs, stop, null).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (IOException error)
            {
                // Do not mask real API auth/404/rate-limit errors with transport fallbacks.
                if (error.Message.Contains("HTTP 401") || error.Message.Contains("HTTP 403") ||
                    error.Message.Contains("HTTP 404") || error.Message.Contains("HTTP 429"))
                    throw;
                firstError = error;
            }

            if (clientProxyPort.HasValue && clientProxyPort.Value > 0 && clientProxyPort.Value <= 65535)
            {
                try
                {
                    return await SendDirectAsync("GET", url, bearerToken, null, timeoutMs, stop, clientProxyPort.Value).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception) { }
            }

            if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                string curlResult = await TryCurlGetAsync(url, bearerToken, timeoutMs, stop, clientProxyPort).ConfigureAwait(false);
                if (curlResult != null)
                    return curlResult;
            }
            throw firstError;
        }

        private static Task<string> TryCurlGetAsync(string url, string bearerToken, int timeoutMs, CancellationToken stop, int? clientProxyPort)
        {
            string curlPath = Path.Combine(Environment.SystemDirectory, "curl.exe");
            if (!File.Exists(curlPath))
                return Task.FromResult<string>(null);
            return Task.Run(() =>
            {
                string[] proxyArgs = clientProxyPort.HasValue
                    ? new[] { "--proxy http://127.0.0.1:" + ConfigText.Number(clientProxyPort.Value), "--noproxy \"*\"" }
                    : new[] { "--noproxy \"*\"" };
                foreach (string proxyArg in proxyArgs)
                {
                    stop.ThrowIfCancellationRequested();
                    var psi = new ProcessStartInfo(curlPath, "--disable --silent --show-error --fail --max-time " +
                        ConfigText.Number(Math.Max(5, timeoutMs / 1000)) + " " + proxyArg + " -K -")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardInput = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        StandardOutputEncoding = Encoding.UTF8,
                        StandardErrorEncoding = Encoding.UTF8
                    };
                    foreach (var name in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY" })
                        psi.EnvironmentVariables.Remove(name);
                    try
                    {
                        using (var process = Process.Start(psi))
                        using (stop.Register(() => { try { if (!process.HasExited) process.Kill(); } catch (Exception) { } }))
                        {
                            // Pass URL and Authorization header via stdin so tokens never appear in command-line arguments.
                            var stdin = new StringBuilder();
                            stdin.AppendLine("url = \"" + url.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"");
                            stdin.AppendLine("user-agent = \"FrpGUI/0.2\"");
                            stdin.AppendLine("header = \"Accept: application/json\"");
                            if (!String.IsNullOrEmpty(bearerToken))
                                stdin.AppendLine("header = \"Authorization: Bearer " + bearerToken.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"");
                            process.StandardInput.Write(stdin.ToString());
                            process.StandardInput.Close();
                            string output = process.StandardOutput.ReadToEnd();
                            process.StandardError.ReadToEnd();
                            process.WaitForExit();
                            if (process.ExitCode == 0 && !String.IsNullOrWhiteSpace(output))
                                return output;
                        }
                    }
                    catch (Exception) { }
                }
                return (string)null;
            }, stop);
        }

        private static Task<string> SendDirectAsync(string method, string url, string bearerToken, string jsonBody, int timeoutMs, CancellationToken stop, int? localProxyPort = null)
        {
            return Task.Run(() =>
            {
                for (int attempt = 0; ; attempt++)
                {
                    stop.ThrowIfCancellationRequested();
                    var request = (HttpWebRequest)WebRequest.Create(url);
                    request.Method = method;
                    // Bypass Windows system proxy by default; client pull may explicitly fall back to its own local Xray exit.
                    request.Proxy = localProxyPort.HasValue ? (IWebProxy)new WebProxy("http://127.0.0.1:" + ConfigText.Number(localProxyPort.Value)) : null;
                    // Avoid reusing stale cross-network keep-alive sockets across long poll intervals.
                    request.KeepAlive = false;
                    request.Timeout = timeoutMs;
                    request.ReadWriteTimeout = timeoutMs;
                    request.UserAgent = "FrpGUI/0.2";
                    request.Accept = "application/json, text/plain, */*";
                    if (!String.IsNullOrEmpty(bearerToken))
                        request.Headers[HttpRequestHeader.Authorization] = "Bearer " + bearerToken;
                    using (stop.Register(request.Abort))
                    {
                        try
                        {
                            if (jsonBody != null)
                            {
                                byte[] bytes = Encoding.UTF8.GetBytes(jsonBody);
                                request.ContentType = "application/json; charset=utf-8";
                                request.ContentLength = bytes.Length;
                                using (var stream = request.GetRequestStream())
                                    stream.Write(bytes, 0, bytes.Length);
                            }
                            using (var response = (HttpWebResponse)request.GetResponse())
                            using (var reader = new StreamReader(response.GetResponseStream(), Encoding.UTF8))
                                return reader.ReadToEnd();
                        }
                        catch (WebException error)
                        {
                            if (stop.IsCancellationRequested)
                                throw new OperationCanceledException(stop);
                            var http = error.Response as HttpWebResponse;
                            if (http != null)
                            {
                                int code = (int)http.StatusCode;
                                if (code == 401 || code == 403)
                                    throw new IOException("Gitee 认证失败（HTTP " + code + "），请检查私人令牌是否有效且已勾选 gists 权限。", error);
                                if (code == 404)
                                    throw new IOException("未找到对应的 Gitee 代码片段（HTTP 404），请检查代码片段 ID。", error);
                                if (code == 429)
                                    throw new IOException("Gitee 接口请求过于频繁（HTTP 429），稍后将自动重试。", error);
                                throw new IOException("Gitee 接口返回 HTTP " + code + "。", error);
                            }
                            if (attempt == 0 && (error.Status == WebExceptionStatus.SendFailure ||
                                error.Status == WebExceptionStatus.ReceiveFailure ||
                                error.Status == WebExceptionStatus.KeepAliveFailure ||
                                error.Status == WebExceptionStatus.ConnectionClosed ||
                                error.Status == WebExceptionStatus.SecureChannelFailure))
                            {
                                stop.WaitHandle.WaitOne(800);
                                continue;
                            }
                            string detail = error.InnerException != null && !String.IsNullOrEmpty(error.InnerException.Message)
                                ? error.Message + "（" + error.InnerException.Message + "）"
                                : error.Message;
                            throw new IOException("网络请求失败：" + detail, error);
                        }
                        catch (ObjectDisposedException)
                        {
                            if (stop.IsCancellationRequested)
                                throw new OperationCanceledException(stop);
                            throw;
                        }
                    }
                }
            }, stop);
        }
    }

    internal static class AddressSyncDialog
    {
        public sealed class Result
        {
            public bool Enabled;
            public string Provider;
            public string Token;
            public string GistId;
        }

        public static Result Edit(Form owner, Role role, Result current, string frpToken, bool readOnly, int? clientProxyPort = null)
        {
            bool isServer = role == Role.Server;
            using (var dialog = Controls.Dialog(owner, "动态地址同步"))
            {
                var grid = Controls.Table(2, 6);
                grid.AutoSize = true;
                grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 340));

                var enabled = new CheckBox
                {
                    Name = "SyncEnabled",
                    Text = isServer ? "启用 Gitee 动态 IP 自动上报" : "启用 Gitee 动态 IP 自动同步并重连",
                    AutoSize = true,
                    Checked = current.Enabled,
                    Enabled = !readOnly,
                    Font = new Font("Microsoft YaHei UI", 10F, FontStyle.Bold),
                    Margin = new Padding(0, 0, 0, 6)
                };
                grid.Controls.Add(enabled, 0, 0);
                grid.SetColumnSpan(enabled, 2);

                var desc = Controls.Label(isServer
                    ? "运行时定时探测本机公网 IP，使用当前 FRP 令牌加密后写入 Gitee 私有代码片段。"
                    : "启动及断线时自动从 Gitee 拉取并解密服务端最新公网 IP，IP 变更时无缝切换重连。");
                desc.ForeColor = Controls.Quiet;
                desc.MaximumSize = new Size(440, 0);
                desc.Margin = new Padding(0, 0, 0, 8);
                grid.Controls.Add(desc, 0, 1);
                grid.SetColumnSpan(desc, 2);

                var tokenRow = Controls.Table(2, 1);
                tokenRow.AutoSize = true;
                tokenRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                tokenRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                var syncToken = Controls.Field("SyncToken", "Gitee 私人令牌", 256);
                syncToken.Text = current.Token ?? "";
                syncToken.UseSystemPasswordChar = true;
                syncToken.ReadOnly = readOnly;
                var reveal = Controls.Button("RevealSyncToken", "显示");
                reveal.Margin = Padding.Empty;
                reveal.Click += (s, e) =>
                {
                    syncToken.UseSystemPasswordChar = !syncToken.UseSystemPasswordChar;
                    reveal.Text = syncToken.UseSystemPasswordChar ? "显示" : "隐藏";
                };
                tokenRow.Controls.Add(syncToken, 0, 0);
                tokenRow.Controls.Add(reveal, 1, 0);
                grid.Controls.Add(Controls.Label("Gitee 私人令牌"), 0, 2);
                grid.Controls.Add(tokenRow, 1, 2);

                var gistRow = Controls.Table(isServer ? 2 : 1, 1);
                gistRow.AutoSize = true;
                gistRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                if (isServer) gistRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                var gistId = Controls.Field("SyncGistId", "代码片段 ID", 100);
                gistId.Text = current.GistId ?? "";
                gistId.ReadOnly = readOnly;
                gistRow.Controls.Add(gistId, 0, 0);
                Button createGist = null;
                if (isServer)
                {
                    createGist = Controls.Button("CreateGist", "自动创建");
                    createGist.Margin = Padding.Empty;
                    createGist.Enabled = !readOnly;
                    gistRow.Controls.Add(createGist, 1, 0);
                }
                grid.Controls.Add(Controls.Label("代码片段 ID"), 0, 3);
                grid.Controls.Add(gistRow, 1, 3);

                var tools = Controls.Actions();
                tools.Margin = new Padding(0, 6, 0, 0);
                var share = Controls.Button(isServer ? "CopySyncCode" : "PasteSyncCode", isServer ? "复制同步配置" : "粘贴同步配置");
                var test = Controls.Button("TestSync", isServer ? "测试上报" : "测试拉取");
                tools.Controls.Add(share);
                tools.Controls.Add(test);
                if (!isServer) share.Enabled = !readOnly;
                grid.Controls.Add(tools, 1, 4);

                var feedback = Controls.Feedback();
                feedback.ForeColor = Controls.Quiet;
                feedback.Text = readOnly ? "运行中仅可查看或测试，停止后可修改设置。" : "仅需在 Gitee 令牌中勾选 gists 权限。";
                grid.Controls.Add(feedback, 0, 5);
                grid.SetColumnSpan(feedback, 2);

                var outer = Controls.Table(1, 2);
                outer.AutoSize = true;
                outer.Controls.Add(grid, 0, 0);
                Button accept;
                var buttons = Controls.DialogButtons(dialog, "确定", out accept);
                outer.Controls.Add(buttons, 0, 1);
                dialog.Controls.Add(outer);

                Action<bool> setBusy = busy =>
                {
                    enabled.Enabled = !readOnly && !busy;
                    syncToken.ReadOnly = readOnly || busy;
                    gistId.ReadOnly = readOnly || busy;
                    if (createGist != null) createGist.Enabled = !readOnly && !busy;
                    share.Enabled = (isServer || !readOnly) && !busy;
                    test.Enabled = !busy;
                    accept.Enabled = !busy;
                };

                if (createGist != null)
                {
                    createGist.Click += async (s, e) =>
                    {
                        setBusy(true);
                        feedback.ForeColor = Controls.Quiet;
                        feedback.Text = "正在创建 Gitee 私有代码片段...";
                        try
                        {
                            string id = await AddressSyncClient.CreateGistAsync(syncToken.Text, CancellationToken.None);
                            gistId.Text = id;
                            enabled.Checked = true;
                            feedback.ForeColor = Color.DarkGreen;
                            feedback.Text = "已创建私有代码片段：" + id;
                        }
                        catch (Exception error)
                        {
                            feedback.ForeColor = Color.Firebrick;
                            feedback.Text = error.Message;
                        }
                        finally { setBusy(false); }
                    };
                }

                share.Click += (s, e) =>
                {
                    if (isServer)
                    {
                        try
                        {
                            string code = AddressSyncClient.EncodeShareCode(AddressSyncClient.DefaultProvider, gistId.Text, syncToken.Text);
                            Controls.PutOnClipboard(dialog, code);
                            feedback.ForeColor = Color.DarkGreen;
                            feedback.Text = "已复制同步配置，可到客户端「动态地址」中粘贴。";
                        }
                        catch (Exception error)
                        {
                            feedback.ForeColor = Color.Firebrick;
                            feedback.Text = error.Message;
                        }
                    }
                    else
                    {
                        try
                        {
                            string clip = Clipboard.ContainsText() ? Clipboard.GetText() : "";
                            string provider, parsedGist, parsedToken;
                            if (!AddressSyncClient.TryDecodeShareCode(clip, out provider, out parsedGist, out parsedToken))
                                throw new InvalidDataException("剪贴板中没有有效的 FrpGUI 同步配置。");
                            gistId.Text = parsedGist;
                            syncToken.Text = parsedToken;
                            enabled.Checked = true;
                            feedback.ForeColor = Color.DarkGreen;
                            feedback.Text = "已填入代码片段 ID 和私人令牌。";
                        }
                        catch (Exception error)
                        {
                            feedback.ForeColor = Color.Firebrick;
                            feedback.Text = error.Message;
                        }
                    }
                };

                test.Click += async (s, e) =>
                {
                    setBusy(true);
                    feedback.ForeColor = Controls.Quiet;
                    feedback.Text = isServer ? "正在探测公网 IP 并测试写入 Gitee..." : "正在从 Gitee 拉取并解密服务端地址...";
                    try
                    {
                        if (isServer)
                        {
                            string ip = await AddressSyncClient.DetectPublicIpv4Async(CancellationToken.None);
                            await AddressSyncClient.PushEndpointAsync(syncToken.Text, gistId.Text, frpToken, ip, CancellationToken.None);
                            feedback.ForeColor = Color.DarkGreen;
                            feedback.Text = "上报成功，当前公网 IP：" + ip;
                        }
                        else
                        {
                            string ip = await AddressSyncClient.PullEndpointAsync(syncToken.Text, gistId.Text, frpToken, CancellationToken.None, clientProxyPort);
                            feedback.ForeColor = Color.DarkGreen;
                            feedback.Text = "拉取成功，服务端当前公网 IP：" + ip;
                        }
                    }
                    catch (Exception error)
                    {
                        feedback.ForeColor = Color.Firebrick;
                        feedback.Text = error.Message;
                    }
                    finally { setBusy(false); }
                };

                Result output = null;
                accept.Click += (s, e) =>
                {
                    if (readOnly)
                    {
                        dialog.DialogResult = DialogResult.Cancel;
                        return;
                    }
                    string trimmedToken = syncToken.Text.Trim();
                    string trimmedGist = gistId.Text.Trim();
                    if (enabled.Checked)
                    {
                        if (String.IsNullOrEmpty(trimmedToken))
                        {
                            feedback.ForeColor = Color.Firebrick;
                            feedback.Text = "启用动态地址同步前，请填写 Gitee 私人令牌。";
                            return;
                        }
                        if (!AddressSyncClient.ValidGistId(trimmedGist))
                        {
                            feedback.ForeColor = Color.Firebrick;
                            feedback.Text = isServer ? "请填写有效的代码片段 ID，或点击「自动创建」。" : "请填写有效的代码片段 ID，或粘贴服务端同步配置。";
                            return;
                        }
                        if (String.IsNullOrEmpty(frpToken))
                        {
                            feedback.ForeColor = Color.Firebrick;
                            feedback.Text = "请先在主界面填写 FRP 令牌，再启用动态地址同步。";
                            return;
                        }
                    }
                    output = new Result
                    {
                        Enabled = enabled.Checked,
                        Provider = AddressSyncClient.DefaultProvider,
                        Token = String.IsNullOrEmpty(trimmedToken) ? null : trimmedToken,
                        GistId = String.IsNullOrEmpty(trimmedGist) ? null : trimmedGist
                    };
                    dialog.DialogResult = DialogResult.OK;
                };
                return dialog.ShowDialog(owner) == DialogResult.OK ? output : null;
            }
        }
    }
}
