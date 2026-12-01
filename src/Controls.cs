using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace FrpGui
{
    internal static class Controls
    {
        public static readonly Color Blue = Color.FromArgb(0, 91, 196);
        public static readonly Color Quiet = Color.FromArgb(78, 88, 102);
        public static readonly Color Line = Color.FromArgb(219, 225, 233);
        public static readonly Color Surface = Color.FromArgb(246, 248, 251);

        public static Button Button(string name, string text, bool primary = false)
        {
            var button = new Button
            {
                Name = name, Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
                MinimumSize = new Size(62, 32), Padding = new Padding(6, 0, 6, 0), Margin = new Padding(0, 0, 6, 0),
                FlatStyle = FlatStyle.Flat, BackColor = Color.White
            };
            button.FlatAppearance.BorderColor = Color.FromArgb(181, 192, 206);
            if (primary)
            {
                button.FlatAppearance.BorderSize = 0;
                button.EnabledChanged += (sender, args) =>
                {
                    button.BackColor = button.Enabled ? Blue : Surface;
                    button.ForeColor = button.Enabled ? Color.White : Quiet;
                };
                button.BackColor = Blue;
                button.ForeColor = Color.White;
                button.MinimumSize = new Size(90, 34);
            }
            return button;
        }

        public static Label Label(string text)
        {
            return new Label { Text = text, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(0, 0, 7, 0) };
        }

        public static Label Heading(string text)
        {
            var label = Label(text);
            label.Font = new Font("Microsoft YaHei UI", 10F, FontStyle.Bold);
            label.Padding = new Padding(0, 3, 0, 4);
            return label;
        }

        public static TextBox Field(string name, string label, int maxLength = 255)
        {
            return new TextBox
            {
                Name = name, AccessibleName = label, MaxLength = maxLength,
                Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, 3, 10, 3)
            };
        }

        public static FlowLayoutPanel Actions(FlowDirection direction = FlowDirection.LeftToRight)
        {
            return new FlowLayoutPanel
            {
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false,
                Margin = Padding.Empty, FlowDirection = direction, Anchor = AnchorStyles.Left
            };
        }

        public static TableLayoutPanel Table(int columns, int rows)
        {
            return new TableLayoutPanel
            {
                ColumnCount = columns, RowCount = rows, Dock = DockStyle.Fill,
                Margin = Padding.Empty, GrowStyle = TableLayoutPanelGrowStyle.FixedSize
            };
        }

        public static void PutOnClipboard(IWin32Window owner, string text)
        {
            if (String.IsNullOrEmpty(text))
                return;
            try { Clipboard.SetText(text); }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                MessageBox.Show(owner, "剪贴板正忙，请重试。", "FrpGUI", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        public static string AskName(Form owner, string title, string initial, Func<string, string> validate)
        {
            using (var dialog = Dialog(owner, title))
            {
                var grid = Table(2, 3);
                grid.AutoSize = true;
                grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 92));
                grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                var field = Field("ProfileName", "配置名称", 80);
                field.Text = initial;
                grid.Controls.Add(Label("配置名称"), 0, 0);
                grid.Controls.Add(field, 1, 0);
                var feedback = Feedback();
                grid.Controls.Add(feedback, 0, 1);
                grid.SetColumnSpan(feedback, 2);
                Button accept;
                var buttons = DialogButtons(dialog, "确定", out accept);
                grid.Controls.Add(buttons, 0, 2);
                grid.SetColumnSpan(buttons, 2);
                dialog.Controls.Add(grid);
                string result = null;
                accept.Click += (sender, args) =>
                {
                    var candidate = field.Text.Trim();
                    string issue = validate(candidate);
                    feedback.Text = issue ?? "";
                    if (issue == null)
                    {
                        result = candidate;
                        dialog.DialogResult = DialogResult.OK;
                    }
                };
                dialog.Shown += (sender, args) => field.SelectAll();
                return dialog.ShowDialog(owner) == DialogResult.OK ? result : null;
            }
        }

        public static Form Dialog(Form owner, string title)
        {
            return new Form
            {
                Text = title, Font = owner.Font, StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedDialog, ShowInTaskbar = false, MaximizeBox = false,
                MinimizeBox = false, ClientSize = new Size(425, 10), Padding = new Padding(16),
                AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, AutoScaleMode = AutoScaleMode.Dpi,
                AutoScaleDimensions = new SizeF(96F, 96F), BackColor = Color.White
            };
        }

        public static Label Feedback()
        {
            return new Label { AutoSize = true, ForeColor = Color.Firebrick, MaximumSize = new Size(380, 0), Margin = new Padding(0, 6, 0, 6) };
        }

        public static FlowLayoutPanel DialogButtons(Form dialog, string label, out Button accept)
        {
            var buttons = Actions(FlowDirection.RightToLeft);
            buttons.Anchor = AnchorStyles.Right;
            accept = Button("Confirm", label, true);
            var cancel = Button("Cancel", "取消");
            cancel.DialogResult = DialogResult.Cancel;
            buttons.Controls.Add(accept);
            buttons.Controls.Add(cancel);
            dialog.AcceptButton = accept;
            dialog.CancelButton = cancel;
            return buttons;
        }
    }

    internal static class MappingDialog
    {
        public static Mapping Edit(Form owner, Mapping existing, Predicate<string> duplicate)
        {
            using (var dialog = Controls.Dialog(owner, existing == null ? "添加映射" : "编辑映射"))
            {
                var grid = Controls.Table(2, 7);
                grid.AutoSize = true;
                grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 92));
                grid.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                var name = Controls.Field("MappingName", "名称", 80);
                var protocol = new ComboBox
                {
                    Name = "Protocol", AccessibleName = "类型", DropDownStyle = ComboBoxStyle.DropDownList,
                    Anchor = AnchorStyles.Left | AnchorStyles.Right, Margin = new Padding(0, 3, 10, 3)
                };
                protocol.Items.AddRange(new object[] { "TCP", "UDP", "HTTP", "HTTPS" });
                var address = Controls.Field("LocalAddress", "本地地址");
                var port = Controls.Field("LocalPort", "本地端口", 5);
                var entry = Controls.Field("RemoteEntry", "远端端口或域名");
                var entryLabel = Controls.Label("远端端口");
                var hint = Controls.Feedback();
                hint.ForeColor = Controls.Quiet;
                grid.Controls.Add(Controls.Label("名称"), 0, 0);
                grid.Controls.Add(name, 1, 0);
                grid.Controls.Add(Controls.Label("类型"), 0, 1);
                grid.Controls.Add(protocol, 1, 1);
                grid.Controls.Add(Controls.Label("本地地址"), 0, 2);
                grid.Controls.Add(address, 1, 2);
                grid.Controls.Add(Controls.Label("本地端口"), 0, 3);
                grid.Controls.Add(port, 1, 3);
                grid.Controls.Add(entryLabel, 0, 4);
                grid.Controls.Add(entry, 1, 4);
                grid.Controls.Add(hint, 0, 5);
                grid.SetColumnSpan(hint, 2);
                Button accept;
                var buttons = Controls.DialogButtons(dialog, "保存映射", out accept);
                grid.Controls.Add(buttons, 0, 6);
                grid.SetColumnSpan(buttons, 2);
                dialog.Controls.Add(grid);

                bool usesDomain = existing != null && existing.UsesDomain;
                string domain = usesDomain ? existing.Domain : "";
                string remotePort = existing != null && existing.RemotePort.HasValue ? ConfigText.Number(existing.RemotePort.Value) : "";
                name.Text = existing == null ? "" : existing.Name;
                address.Text = existing == null ? "127.0.0.1" : existing.LocalAddress;
                port.Text = existing == null ? "" : ConfigText.Number(existing.LocalPort);
                protocol.SelectedItem = existing == null ? "TCP" : existing.Protocol.ToUpperInvariant();
                entry.Text = usesDomain ? domain : remotePort;

                Action syncProtocol = () =>
                {
                    bool nextUsesDomain = protocol.SelectedIndex >= 2;
                    if (nextUsesDomain != usesDomain)
                    {
                        if (usesDomain)
                            domain = entry.Text;
                        else
                            remotePort = entry.Text;
                        entry.Text = nextUsesDomain ? domain : remotePort;
                        usesDomain = nextUsesDomain;
                    }
                    entryLabel.Text = usesDomain ? "域名" : "远端端口";
                    hint.ForeColor = Controls.Quiet;
                    hint.Text = protocol.SelectedIndex == 3 ? "本地服务需提供 HTTPS。" : "";
                };
                protocol.SelectedIndexChanged += (sender, args) => syncProtocol();
                syncProtocol();
                Mapping result = null;
                accept.Click += (sender, args) =>
                {
                    try
                    {
                        string mappingName = name.Text.Trim();
                        if (mappingName.Length == 0)
                            throw new InvalidDataException("请填写映射名称。");
                        if (duplicate(mappingName))
                            throw new InvalidDataException("此配置已包含同名映射。");
                        result = new Mapping
                        {
                            Name = mappingName,
                            Protocol = protocol.Text.ToLowerInvariant(),
                            LocalAddress = ConfigText.Host(address.Text, "本地地址", false),
                            LocalPort = ConfigText.Port(port.Text, "本地端口"),
                            RemotePort = usesDomain ? (int?)null : ConfigText.Port(entry.Text, "远端端口"),
                            Domain = usesDomain ? ConfigText.Domain(entry.Text) : null,
                            Enabled = existing == null || existing.Enabled
                        };
                        dialog.DialogResult = DialogResult.OK;
                    }
                    catch (InvalidDataException error)
                    {
                        hint.ForeColor = Color.Firebrick;
                        hint.Text = error.Message;
                    }
                };
                return dialog.ShowDialog(owner) == DialogResult.OK ? result : null;
            }
        }
    }
}
