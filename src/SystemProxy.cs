using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using Microsoft.Win32;

namespace FrpGui
{
    [DataContract]
    internal sealed class InternetSettings
    {
        [DataMember] public int Flags;
        [DataMember] public string Server;
        [DataMember] public string Bypass;
        [DataMember] public string Pac;

        public bool Matches(InternetSettings other)
        {
            return other != null && Flags == other.Flags && (Server ?? "") == (other.Server ?? "") &&
                (Bypass ?? "") == (other.Bypass ?? "") && (Pac ?? "") == (other.Pac ?? "");
        }
    }

    internal interface IInternetSettings
    {
        InternetSettings Read();
        void Write(InternetSettings settings);
        void Clear();
    }

    // The default LAN connection for the current Windows user. WinINet owns the
    // registry representation and notifies applications when it changes.
    internal sealed class WinInetSettings : IInternetSettings
    {
        private const string UserEnvKey = "Environment";
        [StructLayout(LayoutKind.Sequential)]
        private struct Option { public int Id; public IntPtr Value; } // x64 union (DWORD / pointer / FILETIME)
        [StructLayout(LayoutKind.Sequential)]
        private struct OptionList
        {
            public int Size;
            public IntPtr Connection;
            public int Count, Error;
            public IntPtr Options;
        }
        [DllImport("wininet.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool InternetQueryOptionW(IntPtr handle, int option, ref OptionList list, ref int size);
        [DllImport("wininet.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool InternetSetOptionW(IntPtr handle, int option, ref OptionList list, int size);
        [DllImport("wininet.dll", EntryPoint = "InternetSetOptionW", SetLastError = true)]
        private static extern bool Notify(IntPtr handle, int option, IntPtr unused, int length);
        [DllImport("kernel32.dll")]
        private static extern IntPtr GlobalFree(IntPtr memory);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SendMessageTimeoutW(IntPtr hWnd, uint msg, UIntPtr wParam, string lParam, uint flags, uint timeout, out UIntPtr result);

        public InternetSettings Read() { return Transfer(IntPtr.Zero, null); }

        public void Write(InternetSettings settings)
        {
            Transfer(IntPtr.Zero, settings);
            Notify(IntPtr.Zero, 39, IntPtr.Zero, 0); // INTERNET_OPTION_SETTINGS_CHANGED
            Notify(IntPtr.Zero, 37, IntPtr.Zero, 0); // INTERNET_OPTION_REFRESH
        }

        public void Clear()
        {
            Write(new InternetSettings { Flags = 1, Server = "", Bypass = "", Pac = "" });
            if (ClearEnvironment(UserEnvKey))
            {
                UIntPtr unused;
                SendMessageTimeoutW(new IntPtr(0xffff), 0x001a, UIntPtr.Zero, "Environment", 0x0002, 500, out unused);
            }
        }

        internal static bool ClearEnvironment(string subKey)
        {
            bool changed = false;
            using (var key = Registry.CurrentUser.OpenSubKey(subKey, true))
            {
                if (key == null) return false;
                foreach (var name in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY" })
                {
                    if (key.GetValue(name) != null)
                    {
                        key.DeleteValue(name, false);
                        changed = true;
                    }
                }
            }
            return changed;
        }

        internal static InternetSettings Transfer(IntPtr session, InternetSettings value)
        {
            bool read = value == null;
            int stride = Marshal.SizeOf(typeof(Option));
            var list = new OptionList { Size = Marshal.SizeOf(typeof(OptionList)), Count = 4,
                Options = Marshal.AllocHGlobal(4 * stride) };
            string[] strings = read ? new string[3] : new[] { value.Server, value.Bypass, value.Pac };
            var allocated = new IntPtr[3];
            bool queried = false;
            try
            {
                for (int i = 0; i < 3; i++)
                {
                    if (!read) allocated[i] = Marshal.StringToHGlobalUni(strings[i] ?? "");
                    Marshal.StructureToPtr(new Option { Id = 2 + i, Value = allocated[i] },
                        IntPtr.Add(list.Options, stride * i), false);
                }
                var flags = IntPtr.Add(list.Options, 3 * stride);
                // FLAGS_UI reports the user's auto-detect preference even if detection has failed.
                Marshal.StructureToPtr(new Option { Id = read ? 10 : 1,
                    Value = read ? IntPtr.Zero : new IntPtr(value.Flags) }, flags, false);
                int length = list.Size;
                if (read)
                {
                    if (!InternetQueryOptionW(session, 75, ref list, ref length))
                        throw new Win32Exception(Marshal.GetLastWin32Error(), "读取 Windows 系统代理失败。");
                    queried = true;
                    for (int i = 0; i < 3; i++)
                    {
                        var item = (Option)Marshal.PtrToStructure(IntPtr.Add(list.Options, stride * i), typeof(Option));
                        allocated[i] = item.Value;
                        strings[i] = Marshal.PtrToStringUni(item.Value);
                    }
                    var setting = (Option)Marshal.PtrToStructure(flags, typeof(Option));
                    return new InternetSettings { Flags = setting.Value.ToInt32(), Server = strings[0], Bypass = strings[1], Pac = strings[2] };
                }
                if (!InternetSetOptionW(session, 75, ref list, length))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "设置 Windows 系统代理失败。");
                return value;
            }
            finally
            {
                foreach (var ptr in allocated)
                    if (ptr != IntPtr.Zero)
                    {
                        if (queried) GlobalFree(ptr);
                        else Marshal.FreeHGlobal(ptr);
                    }
                Marshal.FreeHGlobal(list.Options);
            }
        }
    }

    [DataContract]
    internal sealed class ProxyChange
    {
        [DataMember] public InternetSettings Before;
        [DataMember] public InternetSettings Applied;
    }

    internal sealed class SystemProxyLease : IDisposable
    {
        private readonly string directory;
        private readonly IInternetSettings settings;
        private FileStream ownership;
        private ProxyChange change;
        private InternetSettings restored;
        public bool UserChanged { get; private set; }
        public static string UserDirectory { get { return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FrpGUI", "SystemProxy"); } }
        private string Journal { get { return Path.Combine(directory, "restore.json"); } }

        public SystemProxyLease(string directory, IInternetSettings settings)
        {
            this.directory = directory;
            this.settings = settings;
        }

        private void Acquire()
        {
            if (ownership != null) return;
            Directory.CreateDirectory(directory);
            ownership = new FileStream(Path.Combine(directory, "owner.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
        }

        public void Recover()
        {
            if (!File.Exists(Journal)) return;
            try { Acquire(); }
            catch (IOException error)
            {
                if ((error.HResult & 0xffff) == 32) return; // Another running copy owns this change.
                throw;
            }
            try { RestoreJournal(); }
            finally { Release(); }
        }

        private void RestoreJournal()
        {
            if (!File.Exists(Journal)) return;
            using (var stream = File.OpenRead(Journal))
                change = (ProxyChange)new DataContractJsonSerializer(typeof(ProxyChange)).ReadObject(stream);
            if (change == null || change.Before == null || change.Applied == null)
                throw new InvalidDataException("系统代理恢复记录损坏。");
            Suspend();
        }

        public void Enable(int port, string bypass)
        {
            if (UserChanged) return;
            if (ownership == null)
            {
                Acquire();
                RestoreJournal();
                if (UserChanged) return;
            }
            var current = settings.Read();
            if (change != null)
            {
                if (!current.Matches(change.Applied)) { UserChanged = true; Suspend(); }
                return;
            }
            if (restored != null && !current.Matches(restored)) { UserChanged = true; return; }
            var next = new ProxyChange { Before = current, Applied = new InternetSettings {
                Flags = 3, Server = "127.0.0.1:" + ConfigText.Number(port), Pac = current.Pac,
                Bypass = bypass } };
            string tmp = Journal + ".tmp";
            using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                new DataContractJsonSerializer(typeof(ProxyChange)).WriteObject(stream, next);
                stream.Flush(true);
            }
            File.Move(tmp, Journal); // Durable before touching the user's settings.
            change = next;
            try { settings.Write(next.Applied); }
            catch
            {
                // Allow a later probe to retry a rejected write; retain the
                // journal if reading or restoring Windows settings also fails.
                if (settings.Read().Matches(next.Before))
                {
                    File.Delete(Journal);
                    change = null;
                }
                else Suspend();
                throw;
            }
        }

        public void Suspend()
        {
            if (change == null) return;
            var current = settings.Read();
            if (current.Matches(change.Applied))
            {
                settings.Write(change.Before);
                restored = change.Before;
            }
            else UserChanged = true;
            File.Delete(Journal);
            change = null;
        }

        public void Clear()
        {
            bool owned = ownership != null;
            if (!owned)
            {
                try { Acquire(); }
                catch (IOException error)
                {
                    if ((error.HResult & 0xffff) == 32)
                        throw new IOException("另一个代理实例正在管理系统代理，请先关闭代理后再清理。", error);
                    throw;
                }
            }
            try
            {
                settings.Clear();
                if (File.Exists(Journal)) File.Delete(Journal);
                change = null;
                restored = null;
                UserChanged = false;
            }
            finally { if (!owned) Release(); }
        }

        private void Release()
        {
            if (ownership != null) { ownership.Dispose(); ownership = null; }
        }
        public void Dispose()
        {
            try { Suspend(); } finally { Release(); }
        }
    }
}
