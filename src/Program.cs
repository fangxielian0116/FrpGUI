using System;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

[assembly: AssemblyTitle("FrpGUI")]
[assembly: AssemblyProduct("FrpGUI")]
[assembly: AssemblyVersion("0.2.0.0")]
[assembly: TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]

namespace FrpGui
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            string root = AppDomain.CurrentDomain.BaseDirectory;
            string data = Path.Combine(root, "data");
            string activationName = GetActivationName(data);
            try
            {
                using (var store = new ProfileStore(data))
                using (var job = new ProcessJob())
                using (var window = new MainWindow(store, job, root))
                using (var activation = new EventWaitHandle(false, EventResetMode.AutoReset, activationName))
                {
                    using (var recovery = new SystemProxyLease(SystemProxyLease.UserDirectory, new WinInetSettings()))
                        recovery.Recover();
                    RegisteredWaitHandle registration = null;
                    window.Shown += (sender, args) =>
                    {
                        registration = ThreadPool.RegisterWaitForSingleObject(activation, (state, timedOut) =>
                        {
                            try { window.BeginInvoke(new Action(window.OpenWindow)); }
                            catch (InvalidOperationException) { }
                        }, null, Timeout.Infinite, false);
                    };
                    try { Application.Run(window); }
                    finally
                    {
                        if (registration != null)
                            registration.Unregister(null);
                    }
                }
            }
            catch (ProfileInUseException error)
            {
                if (!SignalRunningInstance(activationName))
                    MessageBox.Show(error.Message, "FrpGUI 已在运行", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception error)
            {
                MessageBox.Show(error.Message + Environment.NewLine + Environment.NewLine + data, "FrpGUI 启动失败",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private static string GetActivationName(string directory)
        {
            string normalized = Path.GetFullPath(directory).ToUpperInvariant();
            using (var sha = SHA256.Create())
                return @"Local\FrpGUI.Show." + BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(normalized)));
        }

        private static bool SignalRunningInstance(string name)
        {
            // The first process may still be loading its profiles and creating the window.
            for (int attempt = 0; attempt < 15; attempt++)
            {
                EventWaitHandle existing;
                try
                {
                    if (EventWaitHandle.TryOpenExisting(name, out existing))
                        using (existing)
                            return existing.Set();
                }
                catch (UnauthorizedAccessException) { return false; }
                Thread.Sleep(100);
            }
            return false;
        }
    }

    internal sealed class MainWindow : Form
    {
        private readonly ProcessJob job;
        private readonly RolePane client;
        private readonly RolePane server;
        private readonly TabControl tabs = new TabControl();
        private readonly ContextMenuStrip trayMenu = new ContextMenuStrip();
        private readonly NotifyIcon tray;
        private readonly Icon appIcon;
        private bool announced;
        private bool quitting;
        private bool allowClose;

        public MainWindow(ProfileStore store, ProcessJob job, string root, Func<Role, SystemProxyLease> proxyLease = null)
        {
            this.job = job;
            Text = "FrpGUI";
            appIcon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            Icon = appIcon ?? SystemIcons.Application;
            Font = new Font("Microsoft YaHei UI", 10F);
            AutoScaleDimensions = new SizeF(96F, 96F);
            AutoScaleMode = AutoScaleMode.Dpi;
            BackColor = Color.White;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(805, 610);
            MinimumSize = new Size(650, 560);

            if (proxyLease == null) proxyLease = r => new SystemProxyLease(SystemProxyLease.UserDirectory, new WinInetSettings());
            client = new RolePane(Role.Client, store, job, root, () => proxyLease(Role.Client));
            server = new RolePane(Role.Server, store, job, root, () => proxyLease(Role.Server));
            tabs.Name = "Roles";
            tabs.Dock = DockStyle.Fill;
            tabs.SizeMode = TabSizeMode.Fixed;
            tabs.ItemSize = new Size(94, 34);
            tabs.DrawMode = TabDrawMode.OwnerDrawFixed;
            tabs.DrawItem += DrawTab;
            tabs.SelectedIndexChanged += (sender, args) => tabs.Invalidate();
            tabs.TabPages.Add(new TabPage("客户端") { Name = "ClientPage", BackColor = Color.White });
            tabs.TabPages.Add(new TabPage("服务端") { Name = "ServerPage", BackColor = Color.White });
            tabs.TabPages[0].Controls.Add(client);
            tabs.TabPages[1].Controls.Add(server);
            Controls.Add(tabs);

            trayMenu.Items.Add("打开", null, (sender, args) => OpenWindow());
            trayMenu.Items.Add("退出", null, async (sender, args) => await Quit());
            tray = new NotifyIcon { Icon = Icon, Text = "FrpGUI", ContextMenuStrip = trayMenu, Visible = true };
            tray.DoubleClick += (sender, args) => OpenWindow();
            tray.BalloonTipClicked += (sender, args) => OpenWindow();
        }

        private void DrawTab(object sender, DrawItemEventArgs e)
        {
            bool selected = e.Index == tabs.SelectedIndex;
            e.Graphics.FillRectangle(Brushes.White, e.Bounds);
            TextRenderer.DrawText(e.Graphics, tabs.TabPages[e.Index].Text, Font, e.Bounds,
                selected ? Color.Black : FrpGui.Controls.Quiet,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
            if (selected)
            {
                int underline = TextRenderer.MeasureText(e.Graphics, tabs.TabPages[e.Index].Text, Font).Width;
                int height = Math.Max(2, (int)(2 * e.Graphics.DpiY / 96F));
                using (var brush = new SolidBrush(FrpGui.Controls.Blue))
                    e.Graphics.FillRectangle(brush, e.Bounds.X + (e.Bounds.Width - underline) / 2, e.Bounds.Bottom - height, underline, height);
                if (tabs.Focused && ShowFocusCues)
                    e.DrawFocusRectangle();
            }
        }

        internal void OpenWindow()
        {
            Show();
            if (WindowState == FormWindowState.Minimized)
                WindowState = FormWindowState.Normal;
            Activate();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!allowClose && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                if (!announced)
                {
                    tray.ShowBalloonTip(3000, "FrpGUI", "FrpGUI 已缩到托盘。双击托盘图标或再次运行 FrpGUI.exe 可打开窗口。", ToolTipIcon.Info);
                    announced = true;
                }
            }
            else if (!quitting && e.CloseReason != CloseReason.UserClosing)
            {
                client.BeginShutdown();
                server.BeginShutdown();
            }
            base.OnFormClosing(e);
        }

        private async Task Quit()
        {
            if (quitting)
                return;
            quitting = true;
            if (!client.ConfirmEdits())
            {
                tabs.SelectedIndex = 0;
                OpenWindow();
                quitting = false;
                return;
            }
            if (!server.ConfirmEdits())
            {
                tabs.SelectedIndex = 1;
                OpenWindow();
                quitting = false;
                return;
            }
            client.BeginShutdown();
            server.BeginShutdown();
            job.Dispose();
            await Task.WhenAll(client.ActiveTask, server.ActiveTask);
            allowClose = true;
            Close();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                tray.Visible = false;
                tray.Dispose();
                trayMenu.Dispose();
                if (appIcon != null)
                    appIcon.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
