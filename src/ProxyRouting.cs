using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Web.Script.Serialization;

namespace FrpGui
{
    internal sealed class ProxyRouting
    {
        // Store acquisition, sign-in, licensing and Delivery Optimization endpoints.
        private static readonly string[] StoreDomains = {
            "displaycatalog.mp.microsoft.com", "purchase.md.mp.microsoft.com", "purchase.mp.microsoft.com", "licensing.mp.microsoft.com",
            "storeedgefd.dsx.mp.microsoft.com", "livetileedge.dsx.mp.microsoft.com", "delivery.mp.microsoft.com",
            "prod.do.dsp.mp.microsoft.com", "update.microsoft.com", "windowsupdate.com", "share.microsoft.com",
            "storecatalogrevocation.storequality.microsoft.com", "tsfe.trafficshaping.dsp.mp.microsoft.com",
            "login.live.com", "account.live.com", "login.microsoftonline.com", "clientconfig.passport.net",
            "img-prod-cms-rt-microsoft-com.akamaized.net", "img-s-msn-com.akamaized.net", "store-images.s-microsoft.com"
        };
        private readonly List<string> domains = new List<string>(), ips = new List<string>();

        public ProxyRouting(string text)
        {
            foreach (var line in (text ?? "").Split(new[] { '\r', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string value = line.Trim().ToLowerInvariant();
                if (value.Length == 0) continue;
                Uri url;
                if (Uri.TryCreate(value, UriKind.Absolute, out url) && (url.Scheme == "http" || url.Scheme == "https"))
                    value = url.IdnHost.Trim('[', ']');
                int slash = value.IndexOf('/');
                IPAddress address;
                if (IPAddress.TryParse(slash < 0 ? value : value.Substring(0, slash), out address))
                {
                    if (slash >= 0)
                    {
                        int bits;
                        if (!Int32.TryParse(value.Substring(slash + 1), out bits) || bits < 0 || bits > address.GetAddressBytes().Length * 8)
                            throw new InvalidDataException("无效的 IP 网段：" + value);
                        value = address + "/" + bits;
                    }
                    else value = address.ToString();
                    if (!ips.Contains(value)) ips.Add(value);
                    continue;
                }
                string mode = "domain";
                int colon = value.IndexOf(':');
                if (colon >= 0)
                {
                    mode = value.Substring(0, colon);
                    value = value.Substring(colon + 1);
                    if (mode != "keyword" && mode != "full" && mode != "domain")
                        throw new InvalidDataException("请填写域名、网址、IP、网段或 keyword:关键词。");
                }
                if (value.StartsWith("*.")) value = value.Substring(2);
                if (mode != "keyword") value = ConfigText.Domain(value);
                else if (value.Length == 0 || value.Any(Char.IsWhiteSpace)) throw new InvalidDataException("关键词不能为空或包含空格。");
                value = mode + ":" + value;
                if (!domains.Contains(value)) domains.Add(value);
            }
        }

        public string RulesText { get { return String.Join(Environment.NewLine, domains.Concat(ips)); } }

        public string WindowsBypass()
        {
            var exceptions = new List<string> { "<local>", "localhost", "127.*", "[::1]", "10.*", "192.168.*", "169.254.*", "*.local" };
            for (int i = 16; i <= 31; i++) exceptions.Add("172." + i + ".*");
            // Bypass Store before a sandboxed Windows app has to connect to loopback.
            foreach (var rule in StoreDomains.Select(d => "domain:" + d).Concat(domains))
            {
                string host = rule.Substring(rule.IndexOf(':') + 1);
                if (rule.StartsWith("keyword:")) continue; // Evaluated precisely by Xray.
                exceptions.Add(host);
                if (rule.StartsWith("domain:")) exceptions.Add("*." + host);
            }
            foreach (string ip in ips.Where(s => !s.Contains("/"))) exceptions.Add(ip.Contains(":") ? "[" + ip + "]" : ip);
            return String.Join(";", exceptions.Distinct());
        }

        public string Router(int port, int tunnelPort)
        {
            var directDomains = domains.Concat(StoreDomains.Select(d => "domain:" + d)).ToArray();
            var outbound = new object[] {
                new { protocol = "socks", tag = "tunnel", settings = new { address = "127.0.0.1", port = tunnelPort } },
                new { protocol = "freedom", tag = "direct", settings = new object() }
            };
            var rules = new List<object> {
                new { type = "field", domain = directDomains, outboundTag = "direct" },
                new { type = "field", domain = new[] { "geosite:google" }, outboundTag = "tunnel" },
                new { type = "field", domain = new[] { "geosite:private", "geosite:cn", "domain:cn", "domain:local", "regexp:^[^.]+$" }, outboundTag = "direct" },
                new { type = "field", ip = ips.Concat(new[] { "geoip:private", "geoip:cn" }).ToArray(), outboundTag = "direct" }
            };
            return new JavaScriptSerializer().Serialize(new {
                log = new { access = "none", loglevel = "warning" },
                inbounds = new[] { new { listen = "127.0.0.1", port = port, protocol = "socks", settings = new { auth = "noauth", udp = false } } },
                routing = new { domainStrategy = "IPIfNonMatch", rules = rules }, outbounds = outbound
            });
        }

        public static string FindPreviousConfig()
        {
            string program = DesktopPrograms.Find("v2rayN");
            return program == null ? null : Path.Combine(Path.GetDirectoryName(program), "binConfigs", "config.json");
        }

        public static string Import(string path)
        {
            var json = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(path));
            object routing, rules;
            if (json == null || !json.TryGetValue("routing", out routing) || !(routing is Dictionary<string, object>) ||
                !((Dictionary<string, object>)routing).TryGetValue("rules", out rules) || !(rules is System.Collections.IEnumerable))
                throw new InvalidDataException("文件中没有 Xray 路由规则。请选择 v2rayN 的 binConfigs\\config.json。");
            var items = new List<string>();
            foreach (var rule in ((System.Collections.IEnumerable)rules).OfType<Dictionary<string, object>>())
            {
                object tag, values;
                if (!rule.TryGetValue("outboundTag", out tag) || !Object.Equals(tag, "direct") ||
                    rule.Keys.Any(k => k != "type" && k != "domain" && k != "ip" && k != "outboundTag" && k != "ruleTag") ||
                    (rule.ContainsKey("domain") && rule.ContainsKey("ip"))) continue;
                bool domain = rule.TryGetValue("domain", out values);
                if (!domain && !rule.TryGetValue("ip", out values)) continue;
                var list = values as System.Collections.IEnumerable;
                if (list == null || values is string) continue;
                foreach (var entry in list.OfType<string>())
                {
                    if (entry.StartsWith("geoip:") || entry.StartsWith("geosite:")) continue;
                    string value = domain && !entry.Contains(":") ? "keyword:" + entry : entry;
                    items.Add(new ProxyRouting(value).RulesText);
                }
            }
            return new ProxyRouting(String.Join(Environment.NewLine, items)).RulesText;
        }
    }
}
