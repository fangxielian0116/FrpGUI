using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace FrpGui
{
    internal enum Role { Client, Server }

    [DataContract]
    internal sealed class Mapping
    {
        [DataMember] public string Name;
        [DataMember] public string Protocol;
        [DataMember] public string LocalAddress;
        [DataMember] public int LocalPort;
        [DataMember] public int? RemotePort;
        [DataMember] public string Domain;
        [DataMember] public bool Enabled;

        public bool UsesDomain { get { return Protocol == "http" || Protocol == "https"; } }
        public Mapping Copy() { return (Mapping)MemberwiseClone(); }
    }

    [DataContract]
    internal sealed class Profile
    {
        [DataMember] public string Id;
        [DataMember] public string Name;
        [DataMember] public string Address;
        [DataMember] public int Port;
        [DataMember] public string Token;
        [DataMember] public int? HttpPort;
        [DataMember] public int? HttpsPort;
        [DataMember(EmitDefaultValue = false)] public bool ProxyEnabled;
        [DataMember(EmitDefaultValue = false)] public int? ProxyPort;
        [DataMember(EmitDefaultValue = false)] public string PairingCode;
        [DataMember(EmitDefaultValue = false)] public string DirectRules;
        [DataMember(EmitDefaultValue = false)] public bool SyncEnabled;
        [DataMember(EmitDefaultValue = false)] public string SyncProvider;
        [DataMember(EmitDefaultValue = false)] public string SyncToken;
        [DataMember(EmitDefaultValue = false)] public string SyncGistId;
        public int LocalProxyPort { get { return ProxyPort ?? 17890; } }
        [DataMember] public List<Mapping> Mappings;

        public static Profile Create(string name, string token)
        {
            return new Profile
            {
                Id = Guid.NewGuid().ToString("N"), Name = name, Address = "127.0.0.1",
                Port = 7000, Token = token, Mappings = new List<Mapping>()
            };
        }

        public Profile Copy()
        {
            var copy = (Profile)MemberwiseClone();
            copy.Mappings = Mappings.Select(mapping => mapping.Copy()).ToList();
            return copy;
        }
    }

    [DataContract]
    internal sealed class RoleSettings
    {
        [DataMember] public string SelectedId;
        [DataMember] public List<Profile> Profiles;

        public Profile Selected { get { return Profiles.First(profile => profile.Id == SelectedId); } }

        public static RoleSettings Create(string token)
        {
            var profile = Profile.Create("本机联调", token);
            return new RoleSettings { SelectedId = profile.Id, Profiles = new List<Profile> { profile } };
        }

        public RoleSettings Copy()
        {
            return new RoleSettings { SelectedId = SelectedId, Profiles = Profiles.Select(profile => profile.Copy()).ToList() };
        }

        public void CheckStructure()
        {
            if (Profiles == null || Profiles.Count == 0 ||
                Profiles.Any(profile => profile == null || String.IsNullOrEmpty(profile.Id) ||
                    String.IsNullOrWhiteSpace(profile.Name) || profile.Mappings == null || profile.Mappings.Any(mapping => mapping == null)) ||
                Profiles.Select(profile => profile.Id).Distinct().Count() != Profiles.Count ||
                !Profiles.Any(profile => profile.Id == SelectedId))
                throw new InvalidDataException("配置列表损坏。");
        }
    }

    [DataContract]
    internal sealed class SettingsDocument
    {
        [DataMember] public RoleSettings Client;
        [DataMember] public RoleSettings Server;
    }

    internal sealed class ProfileInUseException : IOException
    {
        public ProfileInUseException(IOException inner) : base("此目录中的 FrpGUI 已在运行，请从系统托盘打开。", inner) { }
    }

    internal sealed class ProfileStore : IDisposable
    {
        private readonly FileStream instanceLock;
        private readonly string settingsPath;
        private SettingsDocument document;
        public string RuntimeDirectory { get; private set; }

        public ProfileStore(string directory)
        {
            Directory.CreateDirectory(directory);
            try
            {
                instanceLock = new FileStream(Path.Combine(directory, "instance.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException error)
            {
                int code = error.HResult & 0xFFFF;
                if (code == 32 || code == 33)
                    throw new ProfileInUseException(error);
                throw;
            }

            settingsPath = Path.Combine(directory, "profiles.json");
            RuntimeDirectory = Path.Combine(directory, "runtime");
            try
            {
                var serializer = new DataContractJsonSerializer(typeof(SettingsDocument));
                if (File.Exists(settingsPath))
                {
                    using (var input = File.OpenRead(settingsPath))
                        document = (SettingsDocument)serializer.ReadObject(input);
                    if (document == null || document.Client == null || document.Server == null)
                        throw new InvalidDataException("配置文件缺少客户端或服务端。");
                    document.Client.CheckStructure();
                    document.Server.CheckStructure();
                }
                else
                {
                    var token = ConfigText.NewToken();
                    document = new SettingsDocument { Client = RoleSettings.Create(token), Server = RoleSettings.Create(token) };
                    Write(document);
                }

                Directory.CreateDirectory(RuntimeDirectory);
                foreach (var stale in Directory.GetFiles(RuntimeDirectory, "frpgui-*.toml"))
                    TryDelete(stale);
                foreach (var stale in Directory.GetFiles(RuntimeDirectory, "frpgui-*.json"))
                    TryDelete(stale);
            }
            catch
            {
                instanceLock.Dispose();
                throw;
            }
        }

        public RoleSettings Get(Role role)
        {
            return (role == Role.Client ? document.Client : document.Server).Copy();
        }

        public void Save(Role role, RoleSettings settings)
        {
            var updated = new SettingsDocument { Client = document.Client, Server = document.Server };
            if (role == Role.Client)
                updated.Client = settings.Copy();
            else
                updated.Server = settings.Copy();
            Write(updated);
            document = updated;
        }

        private void Write(SettingsDocument value)
        {
            var temporaryPath = settingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    new DataContractJsonSerializer(typeof(SettingsDocument)).WriteObject(output, value);
                    output.Flush(true);
                }
                const uint replaceExisting = 0x1;
                const uint writeThrough = 0x8;
                if (!MoveFileEx(temporaryPath, settingsPath, replaceExisting | writeThrough))
                {
                    int code = Marshal.GetLastWin32Error();
                    throw new Win32Exception(code, "无法写入配置：" + new Win32Exception(code).Message);
                }
            }
            finally
            {
                TryDelete(temporaryPath);
            }
        }

        public static void TryDelete(string path)
        {
            try { File.Delete(path); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        public void Dispose() { instanceLock.Dispose(); }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool MoveFileEx(string existing, string destination, uint flags);
    }

    internal static class ConfigText
    {
        public static string NewToken()
        {
            var bytes = new byte[24];
            using (var random = RandomNumberGenerator.Create())
                random.GetBytes(bytes);
            return Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_');
        }

        public static int Port(string text, string label)
        {
            int port;
            if (!Int32.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out port) || port < 1 || port > 65535)
                throw new InvalidDataException(label + "须为 1–65535 的整数。");
            return port;
        }

        public static int? OptionalPort(string text, string label)
        {
            return String.IsNullOrWhiteSpace(text) ? (int?)null : Port(text, label);
        }

        public static string Host(string text, string label, bool ipOnly)
        {
            string value = text.Trim();
            if (value.StartsWith("[", StringComparison.Ordinal) && value.EndsWith("]", StringComparison.Ordinal))
                value = value.Substring(1, value.Length - 2);
            IPAddress address;
            if (IPAddress.TryParse(value, out address))
                return address.ToString();
            if (!ipOnly && Uri.CheckHostName(value) == UriHostNameType.Dns)
                return Domain(value);
            throw new InvalidDataException(label + (ipOnly ? "须为 IP 地址。" : "须为 IP 地址或主机名。"));
        }

        public static string Domain(string text)
        {
            string value = text.Trim().TrimEnd('.');
            try
            {
                value = new IdnMapping { UseStd3AsciiRules = true }.GetAscii(value);
                if (Uri.CheckHostName(value) == UriHostNameType.Dns)
                    return value.ToLowerInvariant();
            }
            catch (ArgumentException) { }
            throw new InvalidDataException("请填写域名，例 web.example.com。");
        }

        public static string Number(int number) { return number.ToString(CultureInfo.InvariantCulture); }

        public static string Quote(string value)
        {
            var result = new StringBuilder("\"");
            foreach (char character in value ?? String.Empty)
            {
                if (character == '"' || character == '\\')
                    result.Append('\\').Append(character);
                // FRP expands Go templates before parsing TOML, so escape opening braces literally.
                else if (Char.IsControl(character) || character == '{')
                    result.Append("\\u").Append(((int)character).ToString("X4", CultureInfo.InvariantCulture));
                else
                    result.Append(character);
            }
            return result.Append('"').ToString();
        }

        public static string Render(Role role, Profile profile, string addressOverride = null)
        {
            var result = new StringBuilder();
            if (role == Role.Client)
            {
                result.AppendLine("serverAddr = " + Quote(String.IsNullOrWhiteSpace(addressOverride) ? profile.Address : addressOverride));
                result.AppendLine("serverPort = " + Number(profile.Port));
                result.AppendLine("transport.tcpMux = false");
                if (profile.ProxyEnabled || profile.SyncEnabled)
                {
                    result.AppendLine("loginFailExit = false");
                    result.AppendLine("transport.heartbeatInterval = 15");
                    result.AppendLine("transport.heartbeatTimeout = 45");
                }
            }
            else
            {
                result.AppendLine("bindAddr = " + Quote(profile.Address));
                result.AppendLine("bindPort = " + Number(profile.Port));
                result.AppendLine("transport.tcpMux = false");
                result.AppendLine("transport.maxPoolCount = 16");
                if (profile.HttpPort.HasValue)
                    result.AppendLine("vhostHTTPPort = " + Number(profile.HttpPort.Value));
                if (profile.HttpsPort.HasValue)
                    result.AppendLine("vhostHTTPSPort = " + Number(profile.HttpsPort.Value));
            }
            result.AppendLine("auth.method = \"token\"");
            result.AppendLine("auth.token = " + Quote(profile.Token));
            result.AppendLine("log.to = \"console\"");
            result.AppendLine("log.disablePrintColor = true");
            if (role == Role.Client)
                foreach (var mapping in profile.Mappings.Where(item => item.Enabled))
                {
                    result.AppendLine();
                    result.AppendLine("[[proxies]]");
                    result.AppendLine("name = " + Quote(mapping.Name));
                    result.AppendLine("type = " + Quote(mapping.Protocol));
                    result.AppendLine("localIP = " + Quote(mapping.LocalAddress));
                    result.AppendLine("localPort = " + Number(mapping.LocalPort));
                    if (mapping.UsesDomain)
                        result.AppendLine("customDomains = [" + Quote(mapping.Domain) + "]");
                    else
                        result.AppendLine("remotePort = " + Number(mapping.RemotePort.Value));
                }
            return result.ToString();
        }
    }
}
