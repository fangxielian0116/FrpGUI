using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace FrpGui
{
    internal static class DesktopPrograms
    {
        // A shortcut can wrap the application in cmd.exe to set environment variables.
        // Resolve the named program without replaying the shortcut's shell command.
        public static string Find(string name)
        {
            string exe = name + ".exe";
            foreach (var folder in new[] { Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.Programs,
                Environment.SpecialFolder.CommonDesktopDirectory, Environment.SpecialFolder.CommonPrograms })
            {
                string path = Path.Combine(Environment.GetFolderPath(folder), name + ".lnk");
                if (!File.Exists(path)) continue;
                object shell = null, link = null;
                try
                {
                    var type = Type.GetTypeFromProgID("WScript.Shell", true);
                    shell = Activator.CreateInstance(type);
                    link = type.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { path });
                    var target = (string)link.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, link, null);
                    if (String.Equals(Path.GetFileName(target), exe, StringComparison.OrdinalIgnoreCase) && File.Exists(target)) return target;
                    var dir = (string)link.GetType().InvokeMember("WorkingDirectory", BindingFlags.GetProperty, null, link, null);
                    if (!String.IsNullOrEmpty(dir) && Path.IsPathRooted(dir) && File.Exists(Path.Combine(dir, exe)))
                        return Path.Combine(dir, exe);
                }
                catch (COMException) { }
                catch (TargetInvocationException) { }
                finally
                {
                    if (link != null) Marshal.FinalReleaseComObject(link);
                    if (shell != null) Marshal.FinalReleaseComObject(shell);
                }
            }
            foreach (var folder in new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) })
            {
                string path = Path.Combine(folder, name, exe);
                if (File.Exists(path)) return path;
            }
            return null;
        }

        public static ProcessStartInfo Antigravity(string path, int port)
        {
            string url = "http://127.0.0.1:" + ConfigText.Number(port);
            var start = new ProcessStartInfo(path, "--proxy-server=" + url)
                { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(path) };
            start.EnvironmentVariables["HTTP_PROXY"] = url;
            start.EnvironmentVariables["HTTPS_PROXY"] = url;
            start.EnvironmentVariables["NO_PROXY"] = "localhost,127.0.0.1,::1";
            return start;
        }

        public static void LaunchAntigravity(int port)
        {
            var path = Find("Antigravity");
            if (path == null) throw new FileNotFoundException("未找到 Antigravity.exe，请检查安装目录或桌面快捷方式。");
            var processes = Process.GetProcessesByName("Antigravity");
            try
            {
                if (processes.Length != 0)
                    throw new InvalidOperationException("Antigravity 已运行。请完全退出后再点击此按钮，以使用当前代理端口。");
            }
            finally { foreach (var process in processes) process.Dispose(); }
            using (Process.Start(Antigravity(path, port))) { }
        }
    }
}
