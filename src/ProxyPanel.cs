using System;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace FrpGui
{
    internal sealed class ProxyPanel : TableLayoutPanel
    {
        private readonly Role role;
        internal readonly CheckBox Switch = new CheckBox { Name = "ProxyEnabled", AutoSize = true, Anchor = AnchorStyles.Left };
        internal readonly Button Clear = FrpGui.Controls.Button("ClearSystemProxy", "清理系统代理");
        internal readonly Button Settings = FrpGui.Controls.Button("ProxySettings", "设置");
        private readonly Label state = FrpGui.Controls.Label("");
        private readonly Label endpoint = FrpGui.Controls.Label("");
        internal int Port { get; private set; }
        internal string Code { get; private set; }
        internal string DirectRules { get; private set; }

        public ProxyPanel(Role role)
        {
            this.role = role;
            BackColor = Color.FromArgb(235, 242, 252);
            Padding = new Padding(10, 3, 6, 6);
            Margin = new Padding(0, 0, 0, 6);
            Dock = DockStyle.Fill;
            AutoSize = true;
            ColumnCount = 2;
            RowCount = 3;
            ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            Switch.Text = role == Role.Client ? "开启本地代理" : "使用客户端代理";
            Switch.Font = new Font("Microsoft YaHei UI", 10F, FontStyle.Bold);
            Settings.BackColor = BackColor;
            Settings.ForeColor = FrpGui.Controls.Blue;
            Settings.FlatAppearance.BorderSize = 0;
            state.Name = "ProxyStatus";
            Controls.Add(Switch, 0, 0);
            var actions = FrpGui.Controls.Actions();
            actions.Controls.Add(Clear);
            actions.Controls.Add(Settings);
            Controls.Add(actions, 1, 0);
            Controls.Add(state, 0, 1);
            SetColumnSpan(state, 2);
            Controls.Add(endpoint, 0, 2);
            SetColumnSpan(endpoint, 2);
        }

        public void LoadProfile(Profile profile)
        {
            Code = profile.PairingCode;
            DirectRules = profile.DirectRules;
            if (role == Role.Server && DirectRules == null)
            {
                try
                {
                    string previous = ProxyRouting.FindPreviousConfig();
                    if (File.Exists(previous)) DirectRules = ProxyRouting.Import(previous);
                }
                catch (Exception) { /* Optional discovery. Manual import reports parsing errors in the dialog. */ }
            }
            Port = profile.LocalProxyPort;
            Switch.Checked = profile.ProxyEnabled;
            SetStatus(Switch.Checked ? "待启动" : "未启用");
        }

        public void SetStatus(string text, bool ready = false)
        {
            state.Text = "●  " + text;
            state.ForeColor = text.Contains("已开启") ? Color.DarkGreen : FrpGui.Controls.Quiet;
            endpoint.Text = "127.0.0.1:" + ConfigText.Number(Port);
            endpoint.Visible = Switch.Checked;
        }

        public bool Edit(bool readOnly)
        {
            bool client = role == Role.Client;
            var owner = FindForm();
            using (var dialog = FrpGui.Controls.Dialog(owner, "代理设置"))
            {
                var grid = FrpGui.Controls.Table(2, client ? 5 : 8);
                grid.AutoSize = true;
                grid.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 330));
                var port = FrpGui.Controls.Field("LocalProxyPort", "本地端口", 5);
                port.Text = ConfigText.Number(Port);
                port.ReadOnly = readOnly;
                var code = FrpGui.Controls.Field("PairingCode", "配对码", 80);
                code.Text = client && !ProxyConfig.ValidCode(Code) ? ProxyConfig.NewCode() : Code;
                code.ReadOnly = client || readOnly;
                code.UseSystemPasswordChar = true;
                grid.Controls.Add(FrpGui.Controls.Label("本地端口"), 0, 0);
                grid.Controls.Add(port, 1, 0);
                grid.Controls.Add(FrpGui.Controls.Label("配对码"), 0, 1);
                grid.Controls.Add(code, 1, 1);
                if (client)
                {
                    var copy = FrpGui.Controls.Button("CopyPairingCode", "复制配对码");
                    copy.Anchor = AnchorStyles.Left;
                    copy.Click += (s, e) => FrpGui.Controls.PutOnClipboard(dialog, code.Text);
                    grid.Controls.Add(copy, 1, 2);
                }
                var feedback = FrpGui.Controls.Feedback();
                var rules = new TextBox
                {
                    Name = "DirectRules", AccessibleName = "直连白名单", Multiline = true, AcceptsReturn = true,
                    MaxLength = 0, ScrollBars = ScrollBars.Both, WordWrap = false, Dock = DockStyle.Fill,
                    Height = 110, BackColor = Color.White, Text = DirectRules ?? ""
                };
                TextBox newRule = null;
                if (!client)
                {
                    var desc = FrpGui.Controls.Label("国内网站、局域网、微软商店自动直连。\n额外直连地址每行一条，可填写域名、网址、IP 或网段。");
                    grid.Controls.Add(desc, 0, 2);
                    grid.SetColumnSpan(desc, 2);

                    var addRow = FrpGui.Controls.Table(2, 1);
                    addRow.AutoSize = true;
                    addRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
                    addRow.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                    newRule = FrpGui.Controls.Field("NewDirectRule", "新增直连规则", 512);
                    var addButton = FrpGui.Controls.Button("AddDirectRule", "添加");
                    addButton.Margin = Padding.Empty;
                    Action appendRule = () =>
                    {
                        string entry = newRule.Text.Trim();
                        if (entry.Length == 0)
                        {
                            feedback.ForeColor = Color.Firebrick;
                            feedback.Text = "请先输入要直连的域名、网址、IP 或网段。";
                            return;
                        }
                        try
                        {
                            string normalized = new ProxyRouting(entry).RulesText;
                            rules.Text = new ProxyRouting(rules.Text + Environment.NewLine + normalized).RulesText;
                            rules.SelectionStart = rules.TextLength;
                            rules.ScrollToCaret();
                            newRule.Clear();
                            feedback.ForeColor = Color.DarkGreen;
                            feedback.Text = "已加入直连白名单：" + normalized.Replace(Environment.NewLine, "、") + "（点击确定生效）";
                        }
                        catch (InvalidDataException error)
                        {
                            feedback.ForeColor = Color.Firebrick;
                            feedback.Text = error.Message;
                        }
                    };
                    addButton.Click += (s, e) => appendRule();
                    newRule.KeyDown += (s, e) =>
                    {
                        if (e.KeyCode == Keys.Enter && !String.IsNullOrWhiteSpace(newRule.Text))
                        {
                            e.SuppressKeyPress = true;
                            appendRule();
                        }
                    };
                    addRow.Controls.Add(newRule, 0, 0);
                    addRow.Controls.Add(addButton, 1, 0);
                    grid.Controls.Add(FrpGui.Controls.Label("新增直连"), 0, 3);
                    grid.Controls.Add(addRow, 1, 3);

                    grid.Controls.Add(FrpGui.Controls.Label("直连白名单"), 0, 4);
                    grid.RowStyles.Clear();
                    for (int i = 0; i < 8; i++)
                        grid.RowStyles.Add(i == 4 ? new RowStyle(SizeType.Absolute, 120) : new RowStyle(SizeType.AutoSize));
                    grid.Controls.Add(rules, 1, 4);
                    var import = FrpGui.Controls.Button("ImportDirectRules", "从 v2rayN 导入");
                    import.Anchor = AnchorStyles.Left;
                    import.Click += (s, e) =>
                    {
                        try
                        {
                            using (var choose = new OpenFileDialog { Filter = "Xray 配置 (*.json)|*.json", FileName = "config.json" })
                            {
                                var previous = ProxyRouting.FindPreviousConfig();
                                if (File.Exists(previous)) choose.InitialDirectory = Path.GetDirectoryName(previous);
                                if (choose.ShowDialog(dialog) != DialogResult.OK) return;
                                rules.Text = new ProxyRouting(rules.Text + Environment.NewLine + ProxyRouting.Import(choose.FileName)).RulesText;
                                feedback.ForeColor = Color.DarkGreen;
                                feedback.Text = "已合并直连规则，点击确定后生效。";
                            }
                        }
                        catch (Exception error) { feedback.ForeColor = Color.Firebrick; feedback.Text = error.Message; }
                    };
                    grid.Controls.Add(import, 1, 5);
                }
                else rules.Dispose();
                feedback.Text = client ? "首次配对时，将配对码粘贴到服务端。" :
                    readOnly ? "运行中可直接增删直连白名单，点击确定后自动重启分流。" : "粘贴客户端「代理设置」中的配对码，或在上方输入域名添加直连。";
                feedback.ForeColor = FrpGui.Controls.Quiet;
                grid.Controls.Add(feedback, 0, client ? 3 : 6);
                grid.SetColumnSpan(feedback, 2);
                Button accept;
                var buttons = FrpGui.Controls.DialogButtons(dialog, "确定", out accept);
                grid.Controls.Add(buttons, 0, client ? 4 : 7);
                grid.SetColumnSpan(buttons, 2);
                accept.Click += (s, e) =>
                {
                    try
                    {
                        int selected = ConfigText.Port(port.Text, "本地端口");
                        if (!ProxyConfig.ValidCode(code.Text.Trim()))
                            throw new InvalidDataException("请粘贴客户端生成的完整配对码。");
                        if (!client)
                        {
                            string combined = rules.Text;
                            if (newRule != null && !String.IsNullOrWhiteSpace(newRule.Text))
                                combined = combined + Environment.NewLine + newRule.Text;
                            DirectRules = new ProxyRouting(combined).RulesText;
                        }
                        Port = selected;
                        Code = code.Text.Trim();
                        dialog.DialogResult = DialogResult.OK;
                    }
                    catch (InvalidDataException error) { feedback.ForeColor = Color.Firebrick; feedback.Text = error.Message; }
                };
                if (!client && readOnly && newRule != null)
                    dialog.Shown += (s, e) => newRule.Focus();
                dialog.Controls.Add(grid);
                return dialog.ShowDialog(owner) == DialogResult.OK;
            }
        }
    }
}
