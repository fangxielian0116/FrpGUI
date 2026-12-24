using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace FrpGui
{
    internal sealed class ProcessJob : IDisposable
    {
        private readonly SafeFileHandle handle;

        public ProcessJob()
        {
            handle = CreateJobObject(IntPtr.Zero, null);
            if (handle.IsInvalid)
                throw LastError("无法创建 FRP 进程容器");

            var limits = new ExtendedLimits();
            limits.Basic.LimitFlags = 0x00002000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            if (!SetInformationJobObject(handle, 9, ref limits, (uint)Marshal.SizeOf(typeof(ExtendedLimits))))
            {
                var error = LastError("无法设置 FRP 进程退出规则");
                handle.Dispose();
                throw error;
            }
        }

        public ChildProcess Start(string executable, string configPath, bool verify, Action<string> output)
        {
            bool xray = String.Equals(Path.GetFileName(executable), "xray.exe", StringComparison.OrdinalIgnoreCase);
            if (!File.Exists(executable))
                throw new FileNotFoundException((xray ? "缺少代理核心 " : "缺少 FRP 核心 ") + Path.GetFileName(executable) + "。请重新解压完整离线包。", executable);

            var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = executable,
                    Arguments = (xray ? "run " : verify ? "verify " : "") + "-c \"" + configPath + "\"",
                    WorkingDirectory = Path.GetDirectoryName(configPath),
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                }
            };

            if (xray)
                process.StartInfo.EnvironmentVariables["XRAY_LOCATION_ASSET"] = Path.GetDirectoryName(executable);
            // Never let managed FRP/Xray child processes inherit user proxy env vars and loop back.
            foreach (var name in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY" })
                process.StartInfo.EnvironmentVariables.Remove(name);
            DataReceivedEventHandler onOutput = (sender, args) =>
            {
                if (args.Data != null)
                    output(args.Data);
            };
            process.OutputDataReceived += onOutput;
            process.ErrorDataReceived += onOutput;
            bool started = false;
            try
            {
                started = process.Start();
                if (!started)
                    throw new InvalidOperationException("无法启动 FRP 核心。");

                if (!AssignProcessToJobObject(handle, process.Handle))
                {
                    var error = LastError("无法接管 FRP 进程");
                    if (!process.HasExited)
                        throw error;
                }
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                return new ChildProcess(process);
            }
            catch (Exception error)
            {
                try
                {
                    if (started && !process.HasExited)
                        process.Kill();
                }
                finally { process.Dispose(); }
                var launchError = error as Win32Exception;
                if (!started && launchError != null &&
                    (launchError.NativeErrorCode == 5 || launchError.NativeErrorCode == 225 || launchError.NativeErrorCode == 226))
                    throw new InvalidOperationException("Windows 拒绝运行 " + Path.GetFileName(executable) +
                        "（错误 " + launchError.NativeErrorCode + "）。请查看 Windows 安全中心的保护历史记录。", error);
                throw;
            }
        }

        public void Dispose() { handle.Dispose(); }

        private static Win32Exception LastError(string operation)
        {
            int code = Marshal.GetLastWin32Error();
            return new Win32Exception(code, operation + "（" + new Win32Exception(code).Message + "）。");
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicLimits
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ExtendedLimits
        {
            public BasicLimits Basic;
            public ulong ReadOperationCount;
            public ulong WriteOperationCount;
            public ulong OtherOperationCount;
            public ulong ReadTransferCount;
            public ulong WriteTransferCount;
            public ulong OtherTransferCount;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateJobObject(IntPtr attributes, string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref ExtendedLimits limits, uint bytes);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);
    }

    internal sealed class ChildProcess : IDisposable
    {
        private readonly Process process;
        public int Id { get { return process.Id; } }
        public Task<int> Completion { get; private set; }

        public ChildProcess(Process process)
        {
            this.process = process;
            Completion = Task.Run(() =>
            {
                process.WaitForExit(); // Also drains redirected output before reading the result.
                return process.ExitCode;
            });
        }

        public void Stop()
        {
            try
            {
                if (!process.HasExited)
                    process.Kill();
            }
            catch (InvalidOperationException)
            {
                if (!process.HasExited)
                    throw;
            }
            catch (Win32Exception)
            {
                if (!process.HasExited)
                    throw;
            }
        }

        public void Dispose() { process.Dispose(); }
    }
}
