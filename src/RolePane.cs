using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using Ui = FrpGui.Controls;

namespace FrpGui
{
    internal sealed class RolePane : UserControl
    {
        private readonly Role role;
        private readonly ProfileStore store;
        private readonly ProcessJob job;
        private readonly string executable;
        private readonly string root;
        private readonly ProxyPanel proxy;
        private readonly Func<SystemProxyLease> newLease;
        private System.Threading.CancellationTokenSource sessionStop, proxyStop;
        private Task proxyTask = Task.FromResult(0);
        private Task syncTask = Task.FromResult(0);
        private SystemProxyLease activeLease;
        private ProxyRuntime activeProxyRuntime;
        private System.Threading.SemaphoreSlim clientSyncWake;
        private readonly object runtimeSync = new object();
        private string currentClientAddress;
        private bool restartingCore;
        private bool proxyChanging;
        private readonly ComboBox selection = new ComboBox();
        private readonly ContextMenuStrip profileMenu = new ContextMenuStrip();
        private readonly Button manage = Ui.Button("ManageProfiles", "管理 ▾");
        private readonly Button save = Ui.Button("SaveProfile", "保存");
        private readonly Button action = Ui.Button("ToggleCore", "启动", true);
        private readonly Label status = Ui.Label("●  已停止");
        private readonly Label syncStatus = Ui.Label("");
        private readonly Button syncButton = Ui.Button("DynamicSync", "动态地址");
        private readonly TextBox address;
        private readonly TextBox port = Ui.Field("ConnectionPort", "连接端口", 5);
        private readonly TextBox token = Ui.Field("Token", "令牌", 1024);
        private readonly TextBox httpPort = Ui.Field("HttpPort", "HTTP 入口端口", 5);
        private readonly TextBox httpsPort = Ui.Field("HttpsPort", "HTTPS 入口端口", 5);
        private readonly Button reveal = Ui.Button("RevealToken", "显示");
        private readonly Button generate = Ui.Button("GenerateToken", "生成");
        private readonly Button copyToken = Ui.Button("CopyToken", "复制");
        private readonly DataGridView mappingGrid = new DataGridView();
        private readonly Button addMapping = Ui.Button("AddMapping", "添加映射");
        private readonly Button editMapping = Ui.Button("EditMapping", "编辑");
        private readonly Button toggleMapping = Ui.Button("ToggleMapping", "停用");
        private readonly Button deleteMapping = Ui.Button("DeleteMapping", "删除");
        private readonly TextBox logText = new TextBox();
        private readonly Button copyLog = Ui.Button("CopyLog", "复制");
        private readonly Timer logTimer = new Timer { Interval = 150 };
        private readonly LogBuffer log = new LogBuffer();

        private RoleSettings settings;
        private List<Mapping> draftMappings;
        private bool syncEnabled;
        private string syncProvider;
        private string syncToken;
        private string syncGistId;
        private bool loading;
        private bool dirty;
        private bool locked;
        private bool running;
        private bool stopping;
        private bool closing;
        private int logVersion;
        private ChildProcess child;
        public Task ActiveTask { get; private set; }

        public RolePane(Role role, ProfileStore store, ProcessJob job, string root, Func<SystemProxyLease> newLease)
        {
            this.role = role;
            this.store = store;
            this.job = job;
            this.root = root;
            this.newLease = newLease;
            proxy = new ProxyPanel(role);
            executable = Path.Combine(root, "frp", role == Role.Client ? "frpc.exe" : "frps.exe");
            settings = store.Get(role);
            ActiveTask = Task.FromResult(0);
            address = Ui.Field("Address", role == Role.Client ? "服务端地址" : "监听地址");
            Dock = DockStyle.Fill;
            AutoScaleMode = AutoScaleMode.Inherit;
            Padding = new Padding(17, 12, 17, 15);
            BackColor = Color.White;

            var layout = Ui.Table(1, 5);
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 132));
            layout.Controls.Add(BuildToolbar(), 0, 0);
            layout.Controls.Add(BuildConnectionForm(), 0, 1);
            layout.Controls.Add(proxy, 0, 2);
            if (role == Role.Client)
                layout.Controls.Add(BuildMappings(), 0, 3);
            var logPanel = BuildLog();
            layout.Controls.Add(logPanel, 0, role == Role.Client ? 4 : 3);
            if (role == Role.Server) layout.SetRowSpan(logPanel, 2);
            Controls.Add(layout);

            proxy.Switch.CheckedChanged += ChangeProxy;
            proxy.Clear.Click += ClearProxy;
            proxy.Settings.Click += EditProxySettings;
            syncButton.Click += (sender, args) => EditAddressSync();
            selection.SelectedIndexChanged += (sender, args) => SwitchProfile();
            save.Click += (sender, args) => TrySave();
            action.Click += ToggleCore;
            foreach (var field in new[] { address, port, token, httpPort, httpsPort })
                field.TextChanged += (sender, args) => SetDirty();
            reveal.Click += (sender, args) => ShowToken(token.UseSystemPasswordChar);
            generate.Click += (sender, args) => token.Text = ConfigText.NewToken();
            copyToken.Click += (sender, args) => Ui.PutOnClipboard(FindForm(), token.Text);
            addMapping.Click += (sender, args) => OpenMapping(null);
            editMapping.Click += (sender, args) => OpenMapping(SelectedMapping);
            toggleMapping.Click += (sender, args) => ToggleSelectedMapping();
            deleteMapping.Click += (sender, args) => RemoveSelectedMapping();
            logTimer.Tick += (sender, args) => RefreshLog();
            logTimer.Start();
            LoadSelection();
        }

        private Control BuildToolbar()
        {
            var row = Ui.Table(3, 1);
            row.AutoSize = true;
            row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            row.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            row.Padding = new Padding(0, 0, 0, 10);

            var left = Ui.Actions();
            selection.Name = "Profiles";
            selection.AccessibleName = "配置";
            selection.DropDownStyle = ComboBoxStyle.DropDownList;
            selection.Width = 152;
            selection.Margin = new Padding(0, 4, 7, 0);
            left.Controls.AddRange(new Control[] { selection, manage, save });
            row.Controls.Add(left, 0, 0);
            status.Name = "CoreStatus";
            status.Anchor = AnchorStyles.Right;
            status.Margin = new Padding(6, 0, 12, 0);
            status.ForeColor = Ui.Quiet;
            row.Controls.Add(status, 1, 0);
            action.Anchor = AnchorStyles.Right;
            action.Margin = Padding.Empty;
            row.Controls.Add(action, 2, 0);

            profileMenu.Items.Add("新建配置", null, (sender, args) => NewProfile());
            profileMenu.Items.Add("重命名", null, (sender, args) => RenameProfile());
            profileMenu.Items.Add("删除配置", null, (sender, args) => DeleteProfile());
            profileMenu.Opening += (sender, args) => profileMenu.Items[2].Enabled = settings.Profiles.Count > 1;
            manage.Click += (sender, args) => profileMenu.Show(manage, new Point(0, manage.Height));
            return row;
        }

        private Control BuildConnectionForm()
        {
            bool isClient = role == Role.Client;
            var form = Ui.Table(4, isClient ? 3 : 5);
            form.AutoSize = true;
            form.Padding = new Padding(0, 2, 0, 9);
            form.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 116));
            form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
            form.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 124));
            form.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));
            var header = Ui.Table(2, 1);
            header.AutoSize = true;
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            header.Controls.Add(Ui.Heading(isClient ? "连接设置" : "监听设置"), 0, 0);
            var syncTools = Ui.Actions();
            syncTools.Anchor = AnchorStyles.Right;
            syncStatus.Name = "SyncStatus";
            syncStatus.ForeColor = Ui.Quiet;
            syncStatus.Margin = new Padding(0, 6, 8, 0);
            syncButton.Margin = Padding.Empty;
            syncButton.MinimumSize = new Size(74, 28);
            syncTools.Controls.Add(syncStatus);
            syncTools.Controls.Add(syncButton);
            header.Controls.Add(syncTools, 1, 0);
            form.Controls.Add(header, 0, 0);
            form.SetColumnSpan(header, 4);
            form.Controls.Add(Ui.Label(isClient ? "服务端地址" : "监听地址"), 0, 1);
            form.Controls.Add(address, 1, 1);
            form.Controls.Add(Ui.Label("连接端口"), 2, 1);
            form.Controls.Add(port, 3, 1);

            var secret = Ui.Table(2, 1);
            secret.AutoSize = true;
            secret.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            secret.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            var tokenActions = Ui.Actions();
            tokenActions.Controls.Add(reveal);
            if (!isClient)
                tokenActions.Controls.AddRange(new Control[] { generate, copyToken });
            token.UseSystemPasswordChar = true;
            secret.Controls.Add(token, 0, 0);
            secret.Controls.Add(tokenActions, 1, 0);
            form.Controls.Add(Ui.Label("令牌"), 0, 2);
            form.Controls.Add(secret, 1, 2);
            form.SetColumnSpan(secret, 3);
            if (!isClient)
            {
                form.Controls.Add(Ui.Label("HTTP 入口端口"), 0, 3);
                form.Controls.Add(httpPort, 1, 3);
                form.Controls.Add(Ui.Label("HTTPS 入口端口"), 2, 3);
                form.Controls.Add(httpsPort, 3, 3);
                var hint = Ui.Label("留空即关闭对应入口");
                hint.ForeColor = Ui.Quiet;
                hint.Margin = new Padding(0, 4, 0, 0);
                form.Controls.Add(hint, 1, 4);
                form.SetColumnSpan(hint, 3);
            }
            return form;
        }

        private Control BuildMappings()
        {
            var layout = Ui.Table(2, 2);
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.Padding = new Padding(0, 0, 0, 7);
            layout.Controls.Add(Ui.Heading("映射"), 0, 0);
            var commands = Ui.Actions();
            commands.Controls.AddRange(new Control[] { addMapping, editMapping, toggleMapping, deleteMapping });
            layout.Controls.Add(commands, 1, 0);

            mappingGrid.Name = "Mappings";
            mappingGrid.AccessibleName = "映射列表";
            mappingGrid.Dock = DockStyle.Fill;
            mappingGrid.Margin = new Padding(0, 5, 0, 0);
            mappingGrid.BackgroundColor = Color.White;
            mappingGrid.BorderStyle = BorderStyle.FixedSingle;
            mappingGrid.GridColor = Ui.Line;
            mappingGrid.ReadOnly = true;
            mappingGrid.AllowUserToAddRows = false;
            mappingGrid.AllowUserToDeleteRows = false;
            mappingGrid.AllowUserToResizeRows = false;
            mappingGrid.MultiSelect = false;
            mappingGrid.RowHeadersVisible = false;
            mappingGrid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            mappingGrid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            mappingGrid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.AllCells;
            mappingGrid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
            mappingGrid.EnableHeadersVisualStyles = false;
            mappingGrid.ColumnHeadersDefaultCellStyle.BackColor = Ui.Surface;
            mappingGrid.AlternatingRowsDefaultCellStyle.BackColor = Ui.Surface;
            foreach (var column in new[] { "名称", "类型", "本地服务", "远端入口", "启用" })
                mappingGrid.Columns.Add(new DataGridViewTextBoxColumn
                {
                    Name = column, HeaderText = column, SortMode = DataGridViewColumnSortMode.NotSortable,
                    FillWeight = column == "类型" || column == "启用" ? 49 : 110,
                    MinimumWidth = 55
                });
            mappingGrid.SelectionChanged += (sender, args) => UpdateMappingActions();
            mappingGrid.CellDoubleClick += (sender, args) =>
            {
                if (!locked && args.RowIndex >= 0)
                    OpenMapping((Mapping)mappingGrid.Rows[args.RowIndex].Tag);
            };
            layout.Controls.Add(mappingGrid, 0, 1);
            layout.SetColumnSpan(mappingGrid, 2);
            return layout;
        }

        private Control BuildLog()
        {
            var layout = Ui.Table(2, 2);
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.Padding = new Padding(0, 6, 0, 0);
            layout.Controls.Add(Ui.Heading("运行日志"), 0, 0);
            layout.Controls.Add(copyLog, 1, 0);
            copyLog.AccessibleName = "复制运行日志";
            copyLog.Enabled = false;
            copyLog.Click += (sender, args) => Ui.PutOnClipboard(FindForm(), logText.Text);
            logText.Name = "RuntimeLog";
            logText.AccessibleName = "运行日志";
            logText.Multiline = true;
            logText.ReadOnly = true;
            logText.WordWrap = false;
            logText.ScrollBars = ScrollBars.Both;
            logText.BackColor = Ui.Surface;
            logText.Font = new Font("Consolas", 9F);
            logText.Dock = DockStyle.Fill;
            logText.Margin = new Padding(0, 5, 0, 0);
            layout.Controls.Add(logText, 0, 1);
            layout.SetColumnSpan(logText, 2);
            return layout;
        }

        private void LoadSelection()
        {
            loading = true;
            try
            {
                RefreshProfileOptions();
                var profile = settings.Selected;
                proxy.LoadProfile(profile);
                address.Text = profile.Address;
                port.Text = ConfigText.Number(profile.Port);
                token.Text = profile.Token;
                httpPort.Text = PortText(profile.HttpPort);
                httpsPort.Text = PortText(profile.HttpsPort);
                syncEnabled = profile.SyncEnabled;
                syncProvider = profile.SyncProvider;
                syncToken = profile.SyncToken;
                syncGistId = profile.SyncGistId;
                draftMappings = profile.Mappings.Select(mapping => mapping.Copy()).ToList();
                ShowToken(false);
                RefreshMappings(null);
                dirty = false;
                SetStatus("已停止", Ui.Quiet);
                RefreshSyncBadge(null, false);
            }
            finally { loading = false; }
            UpdateActions();
        }

        private void RefreshProfileOptions()
        {
            bool previous = loading;
            loading = true;
            selection.BeginUpdate();
            try
            {
                selection.Items.Clear();
                foreach (var profile in settings.Profiles)
                    selection.Items.Add(profile.Name);
                selection.SelectedIndex = settings.Profiles.FindIndex(profile => profile.Id == settings.SelectedId);
            }
            finally
            {
                selection.EndUpdate();
                loading = previous;
            }
        }

        private static string PortText(int? number) { return number.HasValue ? ConfigText.Number(number.Value) : ""; }

        private void SetDirty()
        {
            if (loading)
                return;
            dirty = true;
            UpdateActions();
        }

        private void ShowToken(bool shown)
        {
            token.UseSystemPasswordChar = !shown;
            reveal.Text = shown ? "隐藏" : "显示";
        }

        private Profile CaptureProfile()
        {
            var current = settings.Selected.Copy();
            string rawAddress = address.Text;
            if (role == Role.Client && syncEnabled && String.IsNullOrWhiteSpace(rawAddress))
                rawAddress = "127.0.0.1";
            current.Address = ConfigText.Host(rawAddress, role == Role.Client ? "服务端地址" : "监听地址", role == Role.Server);
            current.Port = ConfigText.Port(port.Text, "连接端口");
            current.Token = token.Text;
            current.HttpPort = ConfigText.OptionalPort(httpPort.Text, "HTTP 入口端口");
            current.HttpsPort = ConfigText.OptionalPort(httpsPort.Text, "HTTPS 入口端口");
            current.Mappings = draftMappings.Select(mapping => mapping.Copy()).ToList();
            current.ProxyEnabled = proxy.Switch.Checked;
            current.ProxyPort = proxy.Port;
            current.PairingCode = proxy.Code;
            current.DirectRules = proxy.DirectRules;
            current.SyncEnabled = syncEnabled;
            current.SyncProvider = syncEnabled ? AddressSyncClient.NormalizeProvider(syncProvider) : syncProvider;
            current.SyncToken = syncToken;
            current.SyncGistId = syncGistId;
            if (current.ProxyEnabled && !ProxyConfig.ValidCode(current.PairingCode))
                throw new InvalidDataException("请先完成代理配对设置。");
            if (current.SyncEnabled)
            {
                if (String.IsNullOrWhiteSpace(current.SyncToken) || !AddressSyncClient.ValidGistId(current.SyncGistId))
                    throw new InvalidDataException("请先在「动态地址」中填写有效的 Gitee 令牌和代码片段 ID。");
                if (String.IsNullOrEmpty(current.Token))
                    throw new InvalidDataException("启用动态地址同步前，请先填写 FRP 令牌。");
            }
            return current;
        }

        private void EditAddressSync()
        {
            var current = new AddressSyncDialog.Result
            {
                Enabled = syncEnabled,
                Provider = syncProvider,
                Token = syncToken,
                GistId = syncGistId
            };
            int? clientProxyPort = role == Role.Client && proxy.Switch.Checked && running ? (int?)proxy.Port : null;
            var edited = AddressSyncDialog.Edit(FindForm(), role, current, token.Text, locked || closing, clientProxyPort);
            if (edited == null || locked || closing)
                return;
            syncEnabled = edited.Enabled;
            syncProvider = edited.Provider;
            syncToken = edited.Token;
            syncGistId = edited.GistId;
            RefreshSyncBadge(null, false);
            SetDirty();
        }

        private void RefreshSyncBadge(string runtimeText, bool active)
        {
            if (IsDisposed) return;
            Action apply = () =>
            {
                if (IsDisposed) return;
                if (!syncEnabled)
                {
                    syncStatus.Text = "";
                    syncStatus.Visible = false;
                    return;
                }
                syncStatus.Visible = true;
                syncStatus.Text = String.IsNullOrEmpty(runtimeText) ? "●  Gitee 动态 IP" : "●  " + runtimeText;
                syncStatus.ForeColor = active ? Color.FromArgb(24, 115, 62) : Ui.Quiet;
            };
            if (InvokeRequired)
            {
                if (IsHandleCreated)
                    try { BeginInvoke(apply); } catch (InvalidOperationException) { }
            }
            else apply();
        }

        private void Save(Profile profile)
        {
            var updated = settings.Copy();
            updated.Profiles[updated.Profiles.FindIndex(item => item.Id == profile.Id)] = profile;
            store.Save(role, updated);
            settings = updated;
            dirty = false;
            UpdateActions();
        }

        private bool TrySave()
        {
            try { Save(CaptureProfile()); return true; }
            catch (Exception error) { ShowError("保存失败", error); return false; }
        }

        public bool ConfirmEdits()
        {
            if (!dirty)
                return true;
            var result = MessageBox.Show(FindForm(), "保存对「" + settings.Selected.Name + "」的修改吗？",
                role == Role.Client ? "客户端 · 未保存的修改" : "服务端 · 未保存的修改",
                MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button1);
            return result == DialogResult.No || (result == DialogResult.Yes && TrySave());
        }

        private void SwitchProfile()
        {
            if (loading || locked || selection.SelectedIndex < 0)
                return;
            string chosenId = settings.Profiles[selection.SelectedIndex].Id;
            if (chosenId == settings.SelectedId)
                return;
            if (ConfirmEdits())
            {
                var updated = settings.Copy();
                updated.SelectedId = chosenId;
                if (SaveSelection(updated))
                    return;
            }
            RefreshProfileOptions();
        }

        private bool SaveSelection(RoleSettings updated)
        {
            try { store.Save(role, updated); }
            catch (Exception error) { ShowError("保存配置列表失败", error); return false; }
            settings = updated;
            LoadSelection();
            return true;
        }

        private string NameIssue(string name, string exceptId)
        {
            if (name.Length == 0)
                return "请填写配置名称。";
            if (settings.Profiles.Any(profile => profile.Id != exceptId &&
                String.Equals(profile.Name, name, StringComparison.OrdinalIgnoreCase)))
                return "此名称已存在。";
            return null;
        }

        private void NewProfile()
        {
            if (locked || !ConfirmEdits())
                return;
            var name = Ui.AskName(FindForm(), "新建配置", "", text => NameIssue(text, null));
            if (name == null)
                return;
            var updated = settings.Copy();
            var added = Profile.Create(name, role == Role.Server ? ConfigText.NewToken() : "");
            updated.SelectedId = added.Id;
            updated.Profiles.Add(added);
            SaveSelection(updated);
        }

        private void RenameProfile()
        {
            if (locked)
                return;
            var name = Ui.AskName(FindForm(), "重命名配置", settings.Selected.Name, text => NameIssue(text, settings.SelectedId));
            if (name == null || name == settings.Selected.Name)
                return;
            var updated = settings.Copy();
            updated.Selected.Name = name;
            try
            {
                store.Save(role, updated);
                settings = updated;
                RefreshProfileOptions();
            }
            catch (Exception error) { ShowError("重命名失败", error); }
        }

        private void DeleteProfile()
        {
            if (locked || settings.Profiles.Count <= 1 || !ConfirmDelete("配置", settings.Selected.Name))
                return;
            var updated = settings.Copy();
            var index = updated.Profiles.FindIndex(profile => profile.Id == updated.SelectedId);
            updated.Profiles.RemoveAt(index);
            updated.SelectedId = updated.Profiles[Math.Min(index, updated.Profiles.Count - 1)].Id;
            SaveSelection(updated);
        }

        private bool ConfirmDelete(string kind, string name)
        {
            return MessageBox.Show(FindForm(), "删除" + kind + "「" + name + "」？", "FrpGUI",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;
        }

        private Mapping SelectedMapping
        {
            get { return mappingGrid.SelectedRows.Count == 0 ? null : (Mapping)mappingGrid.SelectedRows[0].Tag; }
        }

        private void RefreshMappings(Mapping selected)
        {
            if (role != Role.Client)
                return;
            mappingGrid.Rows.Clear();
            DataGridViewRow selectedRow = null;
            foreach (var mapping in draftMappings)
            {
                string host = mapping.LocalAddress.IndexOf(':') >= 0 ? "[" + mapping.LocalAddress + "]" : mapping.LocalAddress;
                int index = mappingGrid.Rows.Add(mapping.Name, mapping.Protocol.ToUpperInvariant(),
                    host + ":" + ConfigText.Number(mapping.LocalPort),
                    mapping.UsesDomain ? mapping.Domain : PortText(mapping.RemotePort),
                    mapping.Enabled ? "启用" : "停用");
                var row = mappingGrid.Rows[index];
                row.Tag = mapping;
                if (!mapping.Enabled)
                    row.DefaultCellStyle.ForeColor = Ui.Quiet;
                if (mapping == selected)
                    selectedRow = row;
            }
            if (selectedRow != null)
            {
                mappingGrid.CurrentCell = selectedRow.Cells[0];
                selectedRow.Selected = true;
            }
            UpdateMappingActions();
        }

        private void OpenMapping(Mapping mapping)
        {
            if (locked)
                return;
            var result = MappingDialog.Edit(FindForm(), mapping, name => draftMappings.Any(item => item != mapping &&
                String.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)));
            if (result == null)
                return;
            if (mapping == null)
                draftMappings.Add(result);
            else
                draftMappings[draftMappings.IndexOf(mapping)] = result;
            RefreshMappings(result);
            SetDirty();
        }

        private void ToggleSelectedMapping()
        {
            var mapping = SelectedMapping;
            if (locked || mapping == null)
                return;
            mapping.Enabled = !mapping.Enabled;
            RefreshMappings(mapping);
            SetDirty();
        }

        private void RemoveSelectedMapping()
        {
            var mapping = SelectedMapping;
            if (locked || mapping == null || !ConfirmDelete("映射", mapping.Name))
                return;
            draftMappings.Remove(mapping);
            RefreshMappings(null);
            SetDirty();
        }

        private void SetStatus(string text, Color color)
        {
            status.Text = "●  " + text;
            status.AccessibleName = text;
            status.ForeColor = color;
        }

        private void UpdateActions()
        {
            selection.Enabled = manage.Enabled = !locked && !closing;
            save.Enabled = !locked && dirty && !closing;
            address.ReadOnly = port.ReadOnly = token.ReadOnly = httpPort.ReadOnly = httpsPort.ReadOnly = locked || closing;
            generate.Enabled = !locked && !closing;
            syncButton.Enabled = !closing;
            action.Text = running ? "停止" : "启动";
            action.Enabled = !closing && (!locked || (running && !stopping));
            proxy.Switch.Enabled = !closing && !proxyChanging && (!locked || (running && !stopping));
            proxy.Clear.Enabled = !closing && !proxyChanging && (!locked || (running && !stopping));
            proxy.Settings.Enabled = !closing && !proxyChanging && (!locked || (running && !stopping));
            UpdateMappingActions();
        }

        private void UpdateMappingActions()
        {
            var selected = SelectedMapping;
            addMapping.Enabled = !locked && !closing;
            editMapping.Enabled = deleteMapping.Enabled = toggleMapping.Enabled = !locked && !closing && selected != null;
            toggleMapping.Text = selected != null && !selected.Enabled ? "启用" : "停用";
        }

        private void ToggleCore(object sender, EventArgs args)
        {
            if (closing)
                return;
            if (!locked)
                ActiveTask = RunCore();
            else if (running && !stopping)
            {
                try
                {
                    ChildProcess toStop;
                    lock (runtimeSync)
                    {
                        stopping = true;
                        restartingCore = false;
                        toStop = child;
                    }
                    if (toStop != null) toStop.Stop();
                    if (sessionStop != null) sessionStop.Cancel();
                    SetStatus("正在停止", Ui.Quiet);
                    UpdateActions();
                }
                catch (Exception error) { ShowError("停止失败", error); }
            }
        }

        private async void ChangeProxy(object sender, EventArgs args)
        {
            if (loading || proxyChanging) return;
            proxyChanging = true;
            UpdateActions();
            try
            {
                if (proxy.Switch.Checked && !ProxyConfig.ValidCode(proxy.Code) && !proxy.Edit(false))
                {
                    proxy.Switch.Checked = false;
                    return;
                }
                if (running && !stopping && !closing)
                {
                    var profile = CaptureProfile();
                    Save(profile);
                    if (profile.ProxyEnabled) StartProxy(profile);
                    else await StopProxy();
                }
                else SetDirty();
                if (!running || !proxy.Switch.Checked) proxy.SetStatus(proxy.Switch.Checked ? "待启动" : "未启用");
            }
            catch (Exception error)
            {
                proxy.Switch.Checked = settings.Selected.ProxyEnabled;
                proxy.SetStatus(error.Message);
            }
            finally { proxyChanging = false; UpdateActions(); }
        }

        private async void ClearProxy(object sender, EventArgs args)
        {
            if (loading || proxyChanging || closing) return;
            proxyChanging = true;
            UpdateActions();
            try
            {
                if (proxyStop != null)
                {
                    if (proxy.Switch.Checked)
                    {
                        bool previous = loading;
                        loading = true;
                        try { proxy.Switch.Checked = false; }
                        finally { loading = previous; }
                    }
                    await StopProxy();
                    if (running && !stopping && !closing)
                        Save(CaptureProfile());
                }
                using (var lease = newLease()) lease.Clear();
                proxy.SetStatus("已清理系统代理");
                log.Add("已清理 Windows 系统代理。");
            }
            catch (Exception error) { ShowError("清理系统代理", error); }
            finally { proxyChanging = false; UpdateActions(); }
        }

        private async void EditProxySettings(object sender, EventArgs args)
        {
            bool editable = !locked || (running && !stopping && (!proxy.Switch.Checked || proxyTask.IsCompleted));
            string oldRules = proxy.DirectRules;
            if (!proxy.Edit(!editable) || closing || stopping || (!editable && oldRules == proxy.DirectRules)) return;
            if (!locked)
            {
                proxy.SetStatus(proxy.Switch.Checked ? "待启动" : "未启用");
                SetDirty();
                return;
            }
            proxyChanging = true;
            UpdateActions();
            try
            {
                var profile = CaptureProfile();
                Save(profile);
                await StopProxy();
                if (profile.ProxyEnabled && running && !stopping && !closing) StartProxy(profile);
                else proxy.SetStatus("未启用");
            }
            catch (Exception error) { proxy.SetStatus(error.Message); }
            finally { proxyChanging = false; UpdateActions(); }
        }

        private void StartProxy(Profile profile)
        {
            proxyStop = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(sessionStop.Token);
            proxy.SetStatus(role == Role.Client ? "正在启动本地代理" : "等待客户端");
            activeLease = newLease();
            string effectiveAddress;
            lock (runtimeSync) effectiveAddress = currentClientAddress ?? profile.Address;
            Action wakeHint = role == Role.Client && AddressSyncClient.IsConfigured(profile)
                ? (Action)SignalClientSyncWake : null;
            var runner = new ProxyRuntime(role, profile, job, root, store.RuntimeDirectory, activeLease,
                proxy.SetStatus, log.Add, effectiveAddress, wakeHint);
            lock (runtimeSync) activeProxyRuntime = runner;
            proxyTask = runner.Run(proxyStop.Token);
        }

        private async Task StopProxy()
        {
            var active = proxyStop;
            if (active == null) return;
            active.Cancel();
            await proxyTask;
            if (proxyStop == active)
            {
                lock (runtimeSync) activeProxyRuntime = null;
                proxyStop = null;
                activeLease = null;
                active.Dispose();
            }
        }

        private void SignalClientSyncWake()
        {
            var signal = clientSyncWake;
            if (signal == null) return;
            try { signal.Release(); }
            catch (System.Threading.SemaphoreFullException) { }
            catch (ObjectDisposedException) { }
        }

        private void PersistSyncedAddress(string newIp)
        {
            if (IsDisposed) return;
            Action apply = () =>
            {
                if (IsDisposed) return;
                bool previous = loading;
                loading = true;
                try { address.Text = newIp; }
                finally { loading = previous; }
                try
                {
                    var updated = settings.Copy();
                    var active = updated.Profiles.FirstOrDefault(item => item.Id == updated.SelectedId);
                    if (active != null && !String.Equals(active.Address, newIp, StringComparison.Ordinal))
                    {
                        active.Address = newIp;
                        store.Save(role, updated);
                        settings = updated;
                    }
                }
                catch (Exception error) { log.Add("保存同步后的服务端地址失败：" + error.Message); }
            };
            if (InvokeRequired)
            {
                if (IsHandleCreated)
                    try { BeginInvoke(apply); } catch (InvalidOperationException) { }
            }
            else apply();
        }

        private void SwitchClientAddress(string newIp)
        {
            ChildProcess toStop = null;
            ProxyRuntime proxyToUpdate = null;
            lock (runtimeSync)
            {
                if (stopping || closing || !running || String.Equals(currentClientAddress, newIp, StringComparison.Ordinal))
                    return;
                currentClientAddress = newIp;
                restartingCore = true;
                toStop = child;
                proxyToUpdate = activeProxyRuntime;
            }
            log.Add("检测到服务端公网 IP 已变更为 " + newIp + "，正在自动切换并重连。");
            RefreshSyncBadge("已同步 " + newIp, true);
            PersistSyncedAddress(newIp);
            if (proxyToUpdate != null) proxyToUpdate.UpdateServerAddress(newIp);
            if (toStop != null) toStop.Stop();
        }

        private async Task RunServerSync(Profile profile, System.Threading.CancellationToken stop)
        {
            string lastPushed = null;
            while (!stop.IsCancellationRequested)
            {
                TimeSpan delay = AddressSyncClient.ServerInterval;
                try
                {
                    string ip = await AddressSyncClient.DetectPublicIpv4Async(stop).ConfigureAwait(false);
                    if (!String.Equals(ip, lastPushed, StringComparison.Ordinal))
                    {
                        await AddressSyncClient.PushEndpointAsync(profile.SyncToken, profile.SyncGistId, profile.Token, ip, stop).ConfigureAwait(false);
                        lastPushed = ip;
                        log.Add("动态地址已同步到 Gitee：" + ip + "。");
                    }
                    RefreshSyncBadge("已同步 " + ip, true);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception error)
                {
                    delay = AddressSyncClient.RetryInterval;
                    RefreshSyncBadge("同步重试中", false);
                    log.Add("动态地址上报失败（稍后重试）：" + Redact(error.Message, profile.Token, profile.SyncToken));
                }
                try { await Task.Delay(delay, stop).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }

        private async Task RunClientSync(Profile profile, bool initialFailed, System.Threading.CancellationToken stop)
        {
            var lastPull = DateTime.UtcNow;
            bool lastFailed = initialFailed;
            while (!stop.IsCancellationRequested)
            {
                TimeSpan wait = lastFailed ? AddressSyncClient.RetryInterval : AddressSyncClient.ClientInterval;
                try
                {
                    var signal = clientSyncWake;
                    bool woken = signal != null && await signal.WaitAsync(wait, stop).ConfigureAwait(false);
                    if (woken)
                    {
                        TimeSpan elapsed = DateTime.UtcNow - lastPull;
                        if (elapsed < AddressSyncClient.WakeCooldown)
                            await Task.Delay(AddressSyncClient.WakeCooldown - elapsed, stop).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }

                lastPull = DateTime.UtcNow;
                try
                {
                    int? fallbackPort = profile.ProxyEnabled ? (int?)profile.LocalProxyPort : null;
                    string ip = await AddressSyncClient.PullEndpointAsync(profile.SyncToken, profile.SyncGistId, profile.Token, stop, fallbackPort).ConfigureAwait(false);
                    lastFailed = false;
                    string active;
                    lock (runtimeSync) active = currentClientAddress;
                    if (!String.Equals(ip, active, StringComparison.Ordinal))
                        SwitchClientAddress(ip);
                    else
                        RefreshSyncBadge("已同步 " + ip, true);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception error)
                {
                    lastFailed = true;
                    RefreshSyncBadge("同步重试中", false);
                    log.Add("动态地址拉取失败（稍后重试）：" + Redact(error.Message, profile.Token, profile.SyncToken));
                }
            }
        }

        private static bool LooksLikeDisconnect(string line)
        {
            if (String.IsNullOrEmpty(line)) return false;
            return line.Contains("connect to server error") || line.Contains("try to connect to server") ||
                line.Contains("reconnect") || line.Contains("connection refused") ||
                line.Contains("i/o timeout") || line.Contains("EOF");
        }

        private async Task RunCore()
        {
            string activeToken = null;
            string activeSyncToken = null;
            locked = true;
            sessionStop = new System.Threading.CancellationTokenSource();
            syncTask = Task.FromResult(0);
            UpdateActions();
            SetStatus("正在校验", Ui.Quiet);
            try
            {
                var profile = CaptureProfile();
                activeToken = profile.Token;
                activeSyncToken = profile.SyncToken;
                lock (runtimeSync)
                {
                    currentClientAddress = profile.Address;
                    restartingCore = false;
                }
                if (role == Role.Client && profile.ProxyEnabled) StartProxy(profile);
                bool useSync = AddressSyncClient.IsConfigured(profile);
                bool initialPullFailed = false;
                if (role == Role.Client && useSync)
                {
                    clientSyncWake = new System.Threading.SemaphoreSlim(0, 1);
                    SetStatus("正在同步地址", Ui.Quiet);
                    RefreshSyncBadge("正在拉取", false);
                    try
                    {
                        int? fallbackPort = profile.ProxyEnabled ? (int?)profile.LocalProxyPort : null;
                        string syncedIp = await AddressSyncClient.PullEndpointAsync(profile.SyncToken, profile.SyncGistId, profile.Token, sessionStop.Token, fallbackPort);
                        if (!String.Equals(profile.Address, syncedIp, StringComparison.Ordinal))
                        {
                            profile.Address = syncedIp;
                            ProxyRuntime proxyToUpdate;
                            lock (runtimeSync)
                            {
                                currentClientAddress = syncedIp;
                                proxyToUpdate = activeProxyRuntime;
                            }
                            if (proxyToUpdate != null) proxyToUpdate.UpdateServerAddress(syncedIp);
                            bool previous = loading;
                            loading = true;
                            try { address.Text = syncedIp; }
                            finally { loading = previous; }
                        }
                        log.Add("已从 Gitee 获取服务端公网 IP：" + syncedIp + "。");
                        RefreshSyncBadge("已同步 " + syncedIp, true);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception error)
                    {
                        initialPullFailed = true;
                        RefreshSyncBadge("拉取失败，稍后重试", false);
                        log.Add("首次拉取动态地址失败（将使用当前地址并持续重试）：" + Redact(error.Message, profile.Token, profile.SyncToken));
                    }
                    SetStatus("正在校验", Ui.Quiet);
                }
                Action<string> coreLog = line =>
                {
                    if (role == Role.Client && useSync && LooksLikeDisconnect(line))
                        SignalClientSyncWake();
                    log.Add(Redact(line, profile.Token, profile.SyncToken));
                };

                bool firstRun = true;
                while (!stopping && !closing && !sessionStop.IsCancellationRequested)
                {
                    string runAddress;
                    lock (runtimeSync)
                    {
                        restartingCore = false;
                        runAddress = currentClientAddress ?? profile.Address;
                    }
                    string iterConfig = Path.Combine(store.RuntimeDirectory, "frpgui-" + Guid.NewGuid().ToString("N") + ".toml");
                    try
                    {
                        File.WriteAllText(iterConfig, ConfigText.Render(role, profile, runAddress), new UTF8Encoding(false, true));
                        if (firstRun)
                        {
                            log.Add("正在校验配置「" + profile.Name + "」。");
                            int verification;
                            using (var verifier = job.Start(executable, iterConfig, true, coreLog))
                            {
                                if (await Task.WhenAny(verifier.Completion, Task.Delay(TimeSpan.FromSeconds(15))) != verifier.Completion)
                                {
                                    verifier.Stop();
                                    await verifier.Completion;
                                    throw new TimeoutException("FRP 校验超时。");
                                }
                                verification = await verifier.Completion;
                            }
                            if (closing) throw new OperationCanceledException();
                            if (verification != 0)
                                throw new InvalidOperationException("FRP 校验失败，请查看上方的核心输出。");
                            Save(profile);
                            firstRun = false;
                        }

                        using (var started = job.Start(executable, iterConfig, false, coreLog))
                        {
                            bool immediateRestart = false;
                            lock (runtimeSync)
                            {
                                if (stopping || closing)
                                    started.Stop();
                                else if (restartingCore || !String.Equals(currentClientAddress, runAddress, StringComparison.Ordinal))
                                {
                                    immediateRestart = true;
                                    started.Stop();
                                }
                                else
                                {
                                    child = started;
                                    running = true;
                                }
                            }
                            if (!immediateRestart && !stopping && !closing)
                            {
                                SetStatus("运行中", Color.FromArgb(24, 115, 62));
                                if (role == Role.Server && profile.ProxyEnabled && proxyStop == null) StartProxy(profile);
                                if (useSync && syncTask.IsCompleted)
                                {
                                    syncTask = role == Role.Server
                                        ? RunServerSync(profile, sessionStop.Token)
                                        : RunClientSync(profile, initialPullFailed, sessionStop.Token);
                                }
                                UpdateActions();
                            }
                            int exit = await started.Completion;
                            bool shouldRestart;
                            string nextAddress;
                            lock (runtimeSync)
                            {
                                child = null;
                                shouldRestart = !stopping && !closing &&
                                    (immediateRestart || restartingCore || !String.Equals(currentClientAddress, runAddress, StringComparison.Ordinal));
                                nextAddress = currentClientAddress;
                            }
                            if (shouldRestart)
                            {
                                log.Add("已切换到新服务端地址 " + nextAddress + "，正在重新连接。");
                                continue;
                            }
                            if (stopping || closing)
                            {
                                log.Add("已停止。");
                                SetStatus("已停止", Ui.Quiet);
                            }
                            else
                            {
                                log.Add("FRP 进程已退出，退出代码 " + ConfigText.Number(exit) + "。");
                                SetStatus("进程已退出", Color.Firebrick);
                            }
                            break;
                        }
                    }
                    finally { ProfileStore.TryDelete(iterConfig); }
                }
            }
            catch (Exception error)
            {
                if (!closing)
                {
                    SetStatus("启动失败", Color.Firebrick);
                    log.Add(Redact(error.Message, activeToken, activeSyncToken));
                }
            }
            // A failed/disconnected FRP control process must not take down the client's direct proxy.
            if (role == Role.Client && proxyStop != null && !proxyTask.IsCompleted && !closing && !stopping)
            {
                running = true;
                UpdateActions();
                await Task.WhenAny(proxyTask, Task.Delay(-1, sessionStop.Token));
                if (stopping && !closing) SetStatus("已停止", Ui.Quiet);
            }
            sessionStop.Cancel();
            try { await syncTask; } catch (Exception) { }
            await StopProxy();
            if (clientSyncWake != null) { clientSyncWake.Dispose(); clientSyncWake = null; }
            sessionStop.Dispose();
            sessionStop = null;
            lock (runtimeSync)
            {
                child = null;
                currentClientAddress = null;
                restartingCore = false;
            }
            running = stopping = locked = false;
            RefreshSyncBadge(null, false);
            if (!IsDisposed)
            {
                RefreshLog();
                UpdateActions();
            }
        }

        internal static string Redact(string text, params string[] secrets)
        {
            if (String.IsNullOrEmpty(text) || secrets == null)
                return text;
            string result = text;
            foreach (var secret in secrets)
            {
                if (String.IsNullOrEmpty(secret))
                    continue;
                string quoted = ConfigText.Quote(secret);
                result = result.Replace(quoted, "\"••••\"").Replace(secret, "••••");
            }
            return result;
        }

        public void BeginShutdown()
        {
            closing = true;
            if (sessionStop != null) sessionStop.Cancel();
            // Logoff can end the message loop before asynchronous cleanup resumes.
            if (activeLease != null)
            {
                try { activeLease.Suspend(); }
                catch (Exception error) { log.Add("系统代理恢复失败：" + error.Message); }
            }
            UpdateActions();
        }

        private void RefreshLog()
        {
            string snapshot = log.Read(ref logVersion);
            if (snapshot == null)
                return;
            logText.Text = snapshot;
            int lastBreak = snapshot.LastIndexOf('\n');
            logText.SelectionStart = lastBreak + 1;
            logText.ScrollToCaret();
            copyLog.Enabled = logText.TextLength > 0;
        }

        private void ShowError(string title, Exception error)
        {
            MessageBox.Show(FindForm(), error.Message, title, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                logTimer.Dispose();
                profileMenu.Dispose();
            }
            base.Dispose(disposing);
        }

        internal sealed class LogBuffer
        {
            private static readonly Regex ManagedConnection = new Regex(@"\[frpgui-[0-9a-fA-F]{24}\] get a user connection \[[^\]]+\]\s*$");
            private static readonly Regex Timestamp = new Regex(@"^\d{4}[-/]\d\d[-/]\d\d[ T]\d\d:\d\d:\d\d(?:\.\d+)?\s+");
            private readonly Queue<string> lines = new Queue<string>();
            private string lastLine, lastMessage;
            private int occurrences;
            private int version;

            private string LastEntry { get { return occurrences > 1 ? lastLine + "（共 " + occurrences + " 次）" : lastLine; } }

            public void Add(string line)
            {
                if (line.Contains("[I]") && line.Contains("get a user connection") && ManagedConnection.IsMatch(line)) return;
                string message = Timestamp.Replace(line, "");
                lock (lines)
                {
                    if (lastMessage == message) occurrences++;
                    else
                    {
                        if (lines.Count >= 299) lines.Dequeue();
                        if (lastLine != null) lines.Enqueue(LastEntry);
                        lastLine = line.Length > 1500 ? line.Substring(0, 1500) : line;
                        lastMessage = message;
                        occurrences = 1;
                    }
                    version++;
                }
            }

            public string Read(ref int seen)
            {
                lock (lines)
                {
                    if (seen == version)
                        return null;
                    seen = version;
                    return String.Join(Environment.NewLine, lines.Concat(new[] { LastEntry }));
                }
            }
        }
    }
}
