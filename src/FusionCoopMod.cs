using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Godot;
using PVZHE.ModEditor.ModSystem;

namespace FusionCoopRadmin
{
    public sealed class FusionCoopEntry : IXWModRuntimeEntry
    {
        private XWModRuntimeContext _context;
        private IDisposable _uiMountSub;
        private FusionCoopController _controller;

        public void Initialize(XWModRuntimeContext context)
        {
            _context = context;
            _context.Log("[FusionCoopRadmin] Initializing Radmin VPN Co-op mod...");
            _uiMountSub = _context.Hooks.Subscribe(
                XWModHookPoints.UiMount,
                "fusion-coop-radmin.ui-mount",
                OnUiMount
            );
        }

        public void OnAllModsLoaded()
        {
            _context?.Log("[FusionCoopRadmin] All mods loaded.");
        }

        public void Shutdown()
        {
            try
            {
                _uiMountSub?.Dispose();
                _uiMountSub = null;
                _controller?.Dispose();
                _controller = null;
            }
            catch (Exception ex)
            {
                _context?.Warn("[FusionCoopRadmin] Shutdown warning: " + ex.Message);
            }
        }

        private void OnUiMount(XWModUiMountEvent evt)
        {
            if (evt == null || evt.Root == null || !GodotObject.IsInstanceValid(evt.Root))
                return;

            var tree = evt.Root.GetTree();
            if (tree == null || tree.Root == null)
                return;

            if (_controller == null)
                _controller = new FusionCoopController(_context, tree);
            else
                _controller.EnsureMounted(tree);

            _controller.MountMainMenuButton(evt.Root);
        }
    }

    internal sealed class FusionCoopController : IDisposable
    {
        private readonly XWModRuntimeContext _ctx;
        private SceneTree _tree;
        private bool _disposed;
        private bool _frameHooked;
        private bool _mpEventsHooked;

        // Persistent overlay nodes on SceneTree.Root
        private CanvasLayer _layer;
        private Control _backdrop;
        private PanelContainer _lobbyWindow;
        private Label _radminIpLabel;
        private Label _lanIpLabel;
        private Label _roomStatusLabel;
        private Label _feedbackLabel;
        private RichTextLabel _membersLabel;
        private LineEdit _joinIpInput;
        private Button _createBtn;
        private Button _leaveBtn;
        private Button _selectLevelBtn;
        private Button _connectBtn;
        private Button _pasteBtn;
        private Button _copyIpBtn;
        private CheckBox _lowLatencyCheck;
        private VBoxContainer _historyBox;

        // Compact Co-op HUD & Chat
        private PanelContainer _hudPanel;
        private Label _hudTitleLabel;
        private VBoxContainer _chatContainer;
        private RichTextLabel _chatLogLabel;
        private LineEdit _chatInput;
        private Button _chatToggleBtn;
        private bool _chatExpanded = true;

        // Main menu quick button reference
        private Button _menuCoopBtn;

        // Hotkey edge detection
        private bool _f8Down;
        private bool _f9Down;
        private bool _escDown;
        private double _refreshAccum;

        // Low-latency ENet tuning
        private bool _lowLatencyMode = true;
        private readonly HashSet<ulong> _tunedPeers = new HashSet<ulong>();
        private bool _tunedHost;

        // Recent IPs
        private readonly List<string> _recentIps = new List<string>();
        private readonly string _historyPath;

        // Chat log + non-blocking Godot TcpServer/StreamPeerTcp on port 7779
        private readonly List<string> _chatLines = new List<string>();
        private TcpServer _chatServer;
        private readonly List<StreamPeerTcp> _serverClients = new List<StreamPeerTcp>();
        private readonly Dictionary<StreamPeerTcp, string> _rxBuffers = new Dictionary<StreamPeerTcp, string>();
        private StreamPeerTcp _chatClient;
        private string _clientRxBuffer = "";
        private string _lastHostIpForChat = "";
        private int _lastChatPort = 7779;
        private double _chatReconnectCooldown;
        private bool _chatClientNoDelaySet;

        public FusionCoopController(XWModRuntimeContext ctx, SceneTree tree)
        {
            _ctx = ctx;
            _historyPath = ProjectSettings.GlobalizePath("user://fusion_coop_radmin_history.txt");
            LoadHistory();
            EnsureMounted(tree);
        }

        public void EnsureMounted(SceneTree tree)
        {
            if (_disposed || tree == null || tree.Root == null)
                return;

            _tree = tree;
            if (!_frameHooked)
            {
                _tree.ProcessFrame += OnProcessFrame;
                _frameHooked = true;
            }

            HookMultiPlayerEvents();

            if (_layer == null || !GodotObject.IsInstanceValid(_layer))
            {
                BuildOverlay();
                _tree.Root.CallDeferred("add_child", _layer);
            }
        }

        public void MountMainMenuButton(Control root)
        {
            if (_disposed || root == null || !GodotObject.IsInstanceValid(root))
                return;

            var existing = root.GetNodeOrNull<Button>("FusionCoopMenuButton");
            if (existing != null && GodotObject.IsInstanceValid(existing))
            {
                _menuCoopBtn = existing;
                UpdateMenuButtonText();
                return;
            }

            var btn = new Button();
            btn.Name = "FusionCoopMenuButton";
            btn.Text = "Co-op (Radmin) [F8]";
            btn.CustomMinimumSize = new Vector2(228, 44);
            btn.AnchorLeft = 1.0f;
            btn.AnchorRight = 1.0f;
            btn.AnchorTop = 0.0f;
            btn.AnchorBottom = 0.0f;
            btn.OffsetLeft = -244;
            btn.OffsetTop = 16;
            btn.OffsetRight = -16;
            btn.OffsetBottom = 60;
            btn.MouseDefaultCursorShape = Control.CursorShape.PointingHand;

            ApplyButtonStyle(
                btn,
                new Color(0.14f, 0.42f, 0.22f, 0.96f),
                new Color(0.19f, 0.54f, 0.30f, 0.98f),
                new Color(0.10f, 0.32f, 0.16f, 1.0f),
                new Color(0.95f, 0.80f, 0.35f, 1.0f)
            );
            btn.AddThemeColorOverride("font_color", new Color(1.0f, 0.96f, 0.84f, 1.0f));
            btn.AddThemeFontSizeOverride("font_size", 16);

            btn.Pressed += () => ToggleLobby(true);
            root.AddChild(btn);
            _menuCoopBtn = btn;
            UpdateMenuButtonText();
        }

        private void HookMultiPlayerEvents()
        {
            if (_mpEventsHooked)
                return;

            var mp = MultiPlayerManager.Instance;
            if (mp == null || !GodotObject.IsInstanceValid(mp))
                return;

            mp.OnMatchCreated += OnMpMatchCreated;
            mp.OnMatchJoined += OnMpMatchJoined;
            mp.OnMatchLeft += OnMpMatchLeft;
            mp.OnPeerJoined += OnMpPeerJoined;
            mp.OnPeerLeft += OnMpPeerLeft;
            mp.OnPingUpdated += OnMpPingUpdated;
            _mpEventsHooked = true;
        }

        private void UnhookMultiPlayerEvents()
        {
            if (!_mpEventsHooked)
                return;

            var mp = MultiPlayerManager.Instance;
            if (mp != null && GodotObject.IsInstanceValid(mp))
            {
                mp.OnMatchCreated -= OnMpMatchCreated;
                mp.OnMatchJoined -= OnMpMatchJoined;
                mp.OnMatchLeft -= OnMpMatchLeft;
                mp.OnPeerJoined -= OnMpPeerJoined;
                mp.OnPeerLeft -= OnMpPeerLeft;
                mp.OnPingUpdated -= OnMpPingUpdated;
            }
            _mpEventsHooked = false;
        }

        private void BuildOverlay()
        {
            _layer = new CanvasLayer();
            _layer.Name = "FusionCoopOverlayLayer";
            _layer.Layer = 105;

            _backdrop = new Control();
            _backdrop.Name = "LobbyBackdrop";
            _backdrop.Visible = false;
            _backdrop.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            _backdrop.MouseFilter = Control.MouseFilterEnum.Stop;

            var dim = new ColorRect();
            dim.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            dim.Color = new Color(0.03f, 0.04f, 0.06f, 0.65f);
            dim.MouseFilter = Control.MouseFilterEnum.Ignore;
            _backdrop.AddChild(dim);

            var center = new CenterContainer();
            center.SetAnchorsPreset(Control.LayoutPreset.FullRect);
            _backdrop.AddChild(center);

            _lobbyWindow = new PanelContainer();
            _lobbyWindow.CustomMinimumSize = new Vector2(580, 540);
            _lobbyWindow.AddThemeStyleboxOverride("panel", CreatePanelStyle(
                new Color(0.11f, 0.13f, 0.17f, 0.97f),
                new Color(0.85f, 0.67f, 0.30f, 1.0f),
                3, 12, 18
            ));
            center.AddChild(_lobbyWindow);

            var rootVBox = new VBoxContainer();
            rootVBox.AddThemeConstantOverride("separation", 10);
            _lobbyWindow.AddChild(rootVBox);

            // Header row
            var headerRow = new HBoxContainer();
            headerRow.AddThemeConstantOverride("separation", 8);
            rootVBox.AddChild(headerRow);

            var title = new Label();
            title.Text = "PVZHE — Radmin VPN Co-op";
            title.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            title.AddThemeFontSizeOverride("font_size", 20);
            title.AddThemeColorOverride("font_color", new Color(0.98f, 0.84f, 0.42f, 1.0f));
            headerRow.AddChild(title);

            var closeX = MakeButton("Close [F8]", new Color(0.45f, 0.18f, 0.18f, 1f), 115, 32);
            closeX.Pressed += () => ToggleLobby(false);
            headerRow.AddChild(closeX);

            // Network IP Info Box
            var ipPanel = new PanelContainer();
            ipPanel.AddThemeStyleboxOverride("panel", CreatePanelStyle(
                new Color(0.08f, 0.10f, 0.13f, 0.95f),
                new Color(0.28f, 0.36f, 0.45f, 1.0f),
                1, 8, 10
            ));
            rootVBox.AddChild(ipPanel);

            var ipVBox = new VBoxContainer();
            ipVBox.AddThemeConstantOverride("separation", 4);
            ipPanel.AddChild(ipVBox);

            var radminRow = new HBoxContainer();
            radminRow.AddThemeConstantOverride("separation", 8);
            ipVBox.AddChild(radminRow);

            _radminIpLabel = new Label();
            _radminIpLabel.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            _radminIpLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            _radminIpLabel.AddThemeFontSizeOverride("font_size", 15);
            _radminIpLabel.AddThemeColorOverride("font_color", new Color(0.42f, 0.96f, 0.52f, 1.0f));
            radminRow.AddChild(_radminIpLabel);

            _copyIpBtn = MakeButton("Copy IP", new Color(0.18f, 0.45f, 0.25f, 1f), 115, 30);
            _copyIpBtn.Pressed += OnCopyRadminIpPressed;
            radminRow.AddChild(_copyIpBtn);

            _lanIpLabel = new Label();
            _lanIpLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            _lanIpLabel.AddThemeFontSizeOverride("font_size", 12);
            _lanIpLabel.AddThemeColorOverride("font_color", new Color(0.72f, 0.78f, 0.85f, 1.0f));
            ipVBox.AddChild(_lanIpLabel);

            // Status + Members Box
            var roomPanel = new PanelContainer();
            roomPanel.AddThemeStyleboxOverride("panel", CreatePanelStyle(
                new Color(0.08f, 0.10f, 0.13f, 0.95f),
                new Color(0.32f, 0.36f, 0.42f, 1.0f),
                1, 8, 10
            ));
            rootVBox.AddChild(roomPanel);

            var roomVBox = new VBoxContainer();
            roomVBox.AddThemeConstantOverride("separation", 6);
            roomPanel.AddChild(roomVBox);

            _roomStatusLabel = new Label();
            _roomStatusLabel.Text = "Status: Not in a room";
            _roomStatusLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            _roomStatusLabel.AddThemeFontSizeOverride("font_size", 15);
            _roomStatusLabel.AddThemeColorOverride("font_color", new Color(1.0f, 0.92f, 0.65f, 1.0f));
            roomVBox.AddChild(_roomStatusLabel);

            _membersLabel = new RichTextLabel();
            _membersLabel.BbcodeEnabled = true;
            _membersLabel.CustomMinimumSize = new Vector2(0, 82);
            _membersLabel.FitContent = false;
            _membersLabel.AddThemeFontSizeOverride("normal_font_size", 14);
            roomVBox.AddChild(_membersLabel);

            // Host Action Buttons
            var hostRow = new HBoxContainer();
            hostRow.AddThemeConstantOverride("separation", 8);
            rootVBox.AddChild(hostRow);

            _createBtn = MakeButton("Host Room", new Color(0.16f, 0.48f, 0.24f, 1f), 0, 38);
            _createBtn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            _createBtn.Pressed += OnCreateRoomPressed;
            hostRow.AddChild(_createBtn);

            _selectLevelBtn = MakeButton("Select Level", new Color(0.55f, 0.42f, 0.14f, 1f), 0, 38);
            _selectLevelBtn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            _selectLevelBtn.Pressed += OnSelectLevelPressed;
            hostRow.AddChild(_selectLevelBtn);

            _leaveBtn = MakeButton("Leave Room", new Color(0.55f, 0.20f, 0.20f, 1f), 0, 38);
            _leaveBtn.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            _leaveBtn.Pressed += OnLeaveRoomPressed;
            hostRow.AddChild(_leaveBtn);

            // Client Join Section
            var joinTitle = new Label();
            joinTitle.Text = "Join a friend via Radmin VPN:";
            joinTitle.AddThemeFontSizeOverride("font_size", 14);
            joinTitle.AddThemeColorOverride("font_color", new Color(0.85f, 0.90f, 0.95f, 1.0f));
            rootVBox.AddChild(joinTitle);

            var joinRow = new HBoxContainer();
            joinRow.AddThemeConstantOverride("separation", 8);
            rootVBox.AddChild(joinRow);

            _joinIpInput = new LineEdit();
            _joinIpInput.PlaceholderText = "Enter host Radmin IP (e.g. 26.12.34.56)";
            _joinIpInput.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            _joinIpInput.CustomMinimumSize = new Vector2(0, 36);
            _joinIpInput.TextSubmitted += _ => OnConnectPressed();
            joinRow.AddChild(_joinIpInput);

            _pasteBtn = MakeButton("Paste", new Color(0.24f, 0.28f, 0.36f, 1f), 84, 36);
            _pasteBtn.Pressed += OnPasteIpPressed;
            joinRow.AddChild(_pasteBtn);

            _connectBtn = MakeButton("Join", new Color(0.18f, 0.38f, 0.62f, 1f), 100, 36);
            _connectBtn.Pressed += OnConnectPressed;
            joinRow.AddChild(_connectBtn);

            // Recent IPs
            var histLbl = new Label();
            histLbl.Text = "Recent Friends (click to join):";
            histLbl.AddThemeFontSizeOverride("font_size", 12);
            histLbl.AddThemeColorOverride("font_color", new Color(0.68f, 0.74f, 0.80f, 1.0f));
            rootVBox.AddChild(histLbl);

            _historyBox = new VBoxContainer();
            _historyBox.AddThemeConstantOverride("separation", 4);
            rootVBox.AddChild(_historyBox);

            // Low-latency ENet toggle
            _lowLatencyCheck = new CheckBox();
            _lowLatencyCheck.Text = "Low-Latency Mode (instant ENet packet flush, uncapped bandwidth, 200ms keepalive)";
            _lowLatencyCheck.ButtonPressed = _lowLatencyMode;
            _lowLatencyCheck.AddThemeFontSizeOverride("font_size", 12);
            _lowLatencyCheck.AddThemeColorOverride("font_color", new Color(0.75f, 0.95f, 0.78f, 1.0f));
            _lowLatencyCheck.Toggled += pressed =>
            {
                _lowLatencyMode = pressed;
                _tunedHost = false;
                _tunedPeers.Clear();
                SetFeedback(pressed ? "Low-latency mode enabled." : "Low-latency mode disabled.", new Color(0.65f, 0.95f, 0.7f, 1f));
            };
            rootVBox.AddChild(_lowLatencyCheck);

            // Inline feedback bar
            _feedbackLabel = new Label();
            _feedbackLabel.Text = "";
            _feedbackLabel.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            _feedbackLabel.AddThemeFontSizeOverride("font_size", 12);
            _feedbackLabel.AddThemeColorOverride("font_color", new Color(0.70f, 0.90f, 1.0f, 1.0f));
            rootVBox.AddChild(_feedbackLabel);

            // Footer row
            var footerRow = new HBoxContainer();
            footerRow.AddThemeConstantOverride("separation", 8);
            rootVBox.AddChild(footerRow);

            var hint = new Label();
            hint.Text = "F8: Co-op menu | F9: Toggle chat | Ports: 7777 (UDP) + 7779 (Chat)";
            hint.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            hint.AddThemeFontSizeOverride("font_size", 12);
            hint.AddThemeColorOverride("font_color", new Color(0.62f, 0.68f, 0.74f, 1.0f));
            footerRow.AddChild(hint);

            var origBtn = MakeButton("Original Lobby", new Color(0.28f, 0.28f, 0.32f, 1f), 125, 28);
            origBtn.Pressed += () =>
            {
                ToggleLobby(false);
                DialogManager.Instance?.DialogCreate("MultiplayerLobby", null);
            };
            footerRow.AddChild(origBtn);

            _layer.AddChild(_backdrop);

            BuildHud();
            RefreshHistoryUi();
            RefreshLobbyState();
        }

        private void BuildHud()
        {
            _hudPanel = new PanelContainer();
            _hudPanel.Name = "FusionCoopHud";
            _hudPanel.Visible = false;
            _hudPanel.AnchorLeft = 0.0f;
            _hudPanel.AnchorTop = 0.0f;
            _hudPanel.OffsetLeft = 12;
            _hudPanel.OffsetTop = 12;
            _hudPanel.OffsetRight = 326;
            _hudPanel.CustomMinimumSize = new Vector2(314, 0);
            _hudPanel.AddThemeStyleboxOverride("panel", CreatePanelStyle(
                new Color(0.08f, 0.10f, 0.14f, 0.84f),
                new Color(0.75f, 0.60f, 0.25f, 0.9f),
                2, 8, 8
            ));

            var vbox = new VBoxContainer();
            vbox.AddThemeConstantOverride("separation", 6);
            _hudPanel.AddChild(vbox);

            var topBar = new HBoxContainer();
            topBar.AddThemeConstantOverride("separation", 6);
            vbox.AddChild(topBar);

            _hudTitleLabel = new Label();
            _hudTitleLabel.Text = "Co-op";
            _hudTitleLabel.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            _hudTitleLabel.AddThemeFontSizeOverride("font_size", 13);
            _hudTitleLabel.AddThemeColorOverride("font_color", new Color(0.45f, 0.95f, 0.55f, 1.0f));
            topBar.AddChild(_hudTitleLabel);

            _chatToggleBtn = MakeButton("Chat [F9]", new Color(0.22f, 0.26f, 0.34f, 1f), 74, 24);
            _chatToggleBtn.AddThemeFontSizeOverride("font_size", 11);
            _chatToggleBtn.Pressed += () => SetChatExpanded(!_chatExpanded);
            topBar.AddChild(_chatToggleBtn);

            var openBtn = MakeButton("Lobby", new Color(0.28f, 0.36f, 0.20f, 1f), 58, 24);
            openBtn.AddThemeFontSizeOverride("font_size", 11);
            openBtn.Pressed += () => ToggleLobby(true);
            topBar.AddChild(openBtn);

            _chatContainer = new VBoxContainer();
            _chatContainer.AddThemeConstantOverride("separation", 4);
            vbox.AddChild(_chatContainer);

            _chatLogLabel = new RichTextLabel();
            _chatLogLabel.BbcodeEnabled = true;
            _chatLogLabel.ScrollFollowing = true;
            _chatLogLabel.CustomMinimumSize = new Vector2(0, 110);
            _chatLogLabel.AddThemeFontSizeOverride("normal_font_size", 12);
            _chatContainer.AddChild(_chatLogLabel);

            var sendRow = new HBoxContainer();
            sendRow.AddThemeConstantOverride("separation", 4);
            _chatContainer.AddChild(sendRow);

            _chatInput = new LineEdit();
            _chatInput.PlaceholderText = "Type a message...";
            _chatInput.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            _chatInput.CustomMinimumSize = new Vector2(0, 28);
            _chatInput.TextSubmitted += _ => SendChatFromInput();
            sendRow.AddChild(_chatInput);

            var sendBtn = MakeButton("Send", new Color(0.18f, 0.42f, 0.62f, 1f), 58, 28);
            sendBtn.AddThemeFontSizeOverride("font_size", 12);
            sendBtn.Pressed += SendChatFromInput;
            sendRow.AddChild(sendBtn);

            _layer.AddChild(_hudPanel);
        }

        private void OnProcessFrame()
        {
            if (_disposed)
                return;

            HookMultiPlayerEvents();

            bool f8Now = Input.IsKeyPressed(Key.F8);
            if (f8Now && !_f8Down)
                ToggleLobby(_backdrop != null && !_backdrop.Visible);
            _f8Down = f8Now;

            bool f9Now = Input.IsKeyPressed(Key.F9);
            if (f9Now && !_f9Down)
            {
                if (_hudPanel != null && _hudPanel.Visible)
                    SetChatExpanded(!_chatExpanded);
            }
            _f9Down = f9Now;

            bool escNow = Input.IsKeyPressed(Key.Escape);
            if (escNow && !_escDown && _backdrop != null && _backdrop.Visible)
                ToggleLobby(false);
            _escDown = escNow;

            ApplyLowLatencyEnetTick();
            PollChatNetworking();

            _refreshAccum += 1.0 / 60.0;
            if (_refreshAccum >= 0.35)
            {
                _refreshAccum = 0.0;
                RefreshLobbyState();
            }
        }

        private void ApplyLowLatencyEnetTick()
        {
            if (!_lowLatencyMode)
                return;

            try
            {
                var mp = MultiPlayerManager.Instance;
                if (mp == null || !GodotObject.IsInstanceValid(mp))
                    return;

                var api = mp.Multiplayer;
                if (api == null)
                    return;

                if (mp.Multiplayer != null && _tree != null && !_tree.MultiplayerPoll)
                    _tree.MultiplayerPoll = true;

                if (api.MultiplayerPeer is ENetMultiplayerPeer enet)
                {
                    var host = enet.Host;
                    if (host != null)
                    {
                        if (!_tunedHost)
                        {
                            host.BandwidthLimit(0, 0);
                            _tunedHost = true;
                        }

                        var peers = host.GetPeers();
                        if (peers != null)
                        {
                            foreach (var p in peers)
                            {
                                if (p == null) continue;
                                ulong id = p.GetInstanceId();
                                if (!_tunedPeers.Contains(id) && p.IsActive())
                                {
                                    p.PingInterval(200);
                                    p.ThrottleConfigure(5000, 2, 2);
                                    p.SetTimeout(32, 8000, 30000);
                                    _tunedPeers.Add(id);
                                }
                            }
                        }

                        // Flush queued outgoing packets immediately instead of waiting for next ENet tick
                        host.Flush();
                    }
                }
            }
            catch { }
        }

        private void ToggleLobby(bool show)
        {
            if (_backdrop == null || !GodotObject.IsInstanceValid(_backdrop))
                return;
            _backdrop.Visible = show;
            if (show)
                RefreshLobbyState();
        }

        private void SetChatExpanded(bool expanded)
        {
            _chatExpanded = expanded;
            if (_chatContainer != null && GodotObject.IsInstanceValid(_chatContainer))
                _chatContainer.Visible = expanded;
        }

        private void OnCreateRoomPressed()
        {
            var mp = MultiPlayerManager.Instance;
            if (mp == null)
                return;

            _tunedHost = false;
            _tunedPeers.Clear();

            if (mp.CreateMatch())
            {
                int chatPort = mp.CurrentPort + 2;
                StartChatServer(chatPort);
                var radmin = DetectRadminIp();
                if (!string.IsNullOrEmpty(radmin))
                    DisplayServer.ClipboardSet(radmin + ":" + mp.CurrentPort);
                AddSystemChat("Room created! Waiting for friends on Radmin VPN.");
                NotifyUser("Room created! Radmin IP copied to clipboard.", new Color(0.4f, 1.0f, 0.4f, 1.0f));
            }
            else
            {
                NotifyUser("Failed to create room (port may already be in use).", new Color(1.0f, 0.35f, 0.35f, 1.0f));
            }
            RefreshLobbyState();
        }

        private void OnSelectLevelPressed()
        {
            ToggleLobby(false);
            NotifyUser("Pick any level (Adventure, Challenge, or Survival) to start co-op!", new Color(0.95f, 0.85f, 0.35f, 1.0f));
        }

        private void OnLeaveRoomPressed()
        {
            StopChatNetworking();
            _tunedHost = false;
            _tunedPeers.Clear();
            MultiPlayerManager.Instance?.LeaveMatch();
            AddSystemChat("You left the room.");
            NotifyUser("Left the co-op room.", new Color(0.9f, 0.8f, 0.5f, 1.0f));
            RefreshLobbyState();
        }

        private void OnPasteIpPressed()
        {
            string clip = DisplayServer.ClipboardGet() ?? "";
            if (_joinIpInput != null && GodotObject.IsInstanceValid(_joinIpInput))
                _joinIpInput.Text = clip.Trim();
        }

        private void OnCopyRadminIpPressed()
        {
            var mp = MultiPlayerManager.Instance;
            int port = mp != null ? mp.CurrentPort : 7777;
            string radmin = DetectRadminIp();
            if (string.IsNullOrEmpty(radmin))
            {
                string[] lans = mp?.GetAllLanIps();
                if (lans != null && lans.Length > 0)
                    radmin = lans[0];
            }
            if (!string.IsNullOrEmpty(radmin))
            {
                string addr = radmin + ":" + port;
                DisplayServer.ClipboardSet(addr);
                NotifyUser("Copied: " + addr, new Color(0.4f, 1.0f, 0.4f, 1.0f));
            }
            else
            {
                NotifyUser("No Radmin VPN IP found!", new Color(1.0f, 0.5f, 0.3f, 1.0f));
            }
        }

        private void OnConnectPressed()
        {
            if (_joinIpInput == null)
                return;
            ConnectToEndpoint(_joinIpInput.Text);
        }

        private void ConnectToEndpoint(string raw)
        {
            var mp = MultiPlayerManager.Instance;
            if (mp == null)
                return;

            string addr = NormalizeEndpoint(raw);
            if (string.IsNullOrEmpty(addr))
            {
                NotifyUser("Enter your friend's Radmin IP (e.g. 26.x.x.x).", new Color(1.0f, 0.4f, 0.4f, 1.0f));
                return;
            }

            if (_joinIpInput != null && GodotObject.IsInstanceValid(_joinIpInput))
                _joinIpInput.Text = addr;

            ExtractHostAndPort(addr, out string hostIp, out int gamePort);
            _lastHostIpForChat = hostIp;
            _lastChatPort = gamePort + 2;
            _tunedHost = false;
            _tunedPeers.Clear();

            if (mp.JoinMatch(addr))
            {
                SaveToHistory(addr);
                AddSystemChat("Connecting to " + addr + "...");
                NotifyUser("Connecting to " + addr + "...", new Color(0.45f, 0.85f, 1.0f, 1.0f));
            }
            else
            {
                NotifyUser("Invalid address or failed to join: " + addr, new Color(1.0f, 0.35f, 0.35f, 1.0f));
            }
            RefreshLobbyState();
        }

        private void RefreshLobbyState()
        {
            var mp = MultiPlayerManager.Instance;
            if (_radminIpLabel == null || !GodotObject.IsInstanceValid(_radminIpLabel))
                return;

            int port = mp != null ? mp.CurrentPort : 7777;
            string radminIp = DetectRadminIp();
            if (!string.IsNullOrEmpty(radminIp))
            {
                _radminIpLabel.Text = "Your Radmin VPN IP: " + radminIp + ":" + port;
                _radminIpLabel.AddThemeColorOverride("font_color", new Color(0.42f, 0.96f, 0.52f, 1.0f));
            }
            else
            {
                _radminIpLabel.Text = "Radmin VPN not detected (start Radmin VPN for 26.x.x.x)";
                _radminIpLabel.AddThemeColorOverride("font_color", new Color(1.0f, 0.62f, 0.35f, 1.0f));
            }

            string[] lans = mp?.GetAllLanIps() ?? Array.Empty<string>();
            var otherIps = new List<string>();
            foreach (var ip in lans)
            {
                if (!string.IsNullOrEmpty(ip) && ip != radminIp && !ip.Contains(":"))
                    otherIps.Add(ip + ":" + port);
            }
            _lanIpLabel.Text = otherIps.Count > 0
                ? "Other IPv4 addresses: " + string.Join(", ", otherIps)
                : "No other local IPv4 addresses found";

            bool inRoom = mp != null && !string.IsNullOrEmpty(mp.currentMatchId);
            bool isJoining = mp != null && mp.IsJoining;
            bool isHost = mp != null && mp.isHost;
            bool connected = mp != null && mp.IsConnect();

            if (isJoining)
                _roomStatusLabel.Text = "Status: Connecting to host...";
            else if (inRoom && isHost)
                _roomStatusLabel.Text = "Status: Hosting on port " + port + " — pick any level to play!";
            else if (inRoom)
                _roomStatusLabel.Text = "Status: Connected — waiting for host to select a level";
            else
                _roomStatusLabel.Text = "Status: Not in a room. Host a room or join a friend's IP.";

            _createBtn.Disabled = inRoom || isJoining;
            _connectBtn.Disabled = inRoom || isJoining;
            _joinIpInput.Editable = !inRoom && !isJoining;
            _leaveBtn.Disabled = !inRoom && !isJoining;
            _selectLevelBtn.Visible = inRoom && isHost;

            int enetRtt = ReadEnetRttMs();
            int enetLoss = ReadEnetLossPct();

            var sb = new StringBuilder();
            if (mp != null && (inRoom || isJoining))
            {
                var members = mp.matchMembers;
                int count = members != null ? members.Count : 0;
                sb.AppendLine("[b]Players (" + count + "):[/b]");
                if (members != null)
                {
                    foreach (var m in members)
                    {
                        string pid = m.AsString();
                        string pname = mp.GetPeerName(pid);
                        if (string.IsNullOrEmpty(pname))
                            pname = pid == mp.peerId ? mp.GetUserDisplayName() : ("Player " + pid);
                        bool isSelf = pid == mp.peerId;
                        bool memberIsHost = pid == "1" || (isSelf && isHost);
                        int ping = mp.GetPeerLatency(pid);
                        if (ping < 0 && !isSelf && enetRtt >= 0)
                            ping = enetRtt;
                        string role = memberIsHost ? "[color=#ffd966][HOST][/color]" : "[color=#88ccff][CLIENT][/color]";
                        string selfTag = isSelf ? " [color=#88ff88](You)[/color]" : "";
                        string pingTag = (!isSelf && ping >= 0) ? " — [color=#aaffaa]" + ping + " ms[/color]" : "";
                        sb.AppendLine(" • " + role + " " + EscapeBbcode(pname) + selfTag + pingTag);
                    }
                }
            }
            else
            {
                sb.Append("[color=#aaaaaa]Room is empty. Host a room and share your Radmin IP with friends.[/color]");
            }
            _membersLabel.Text = sb.ToString();

            if (_hudPanel != null && GodotObject.IsInstanceValid(_hudPanel))
            {
                _hudPanel.Visible = inRoom || isJoining || connected;
                if (_hudPanel.Visible && mp != null)
                {
                    int cnt = mp.matchMembers != null ? mp.matchMembers.Count : 1;
                    int avgPing = enetRtt;
                    if (avgPing < 0 && mp.matchMembers != null)
                    {
                        foreach (var m in mp.matchMembers)
                        {
                            string pid = m.AsString();
                            if (pid != mp.peerId)
                            {
                                int p = mp.GetPeerLatency(pid);
                                if (p >= 0) { avgPing = p; break; }
                            }
                        }
                    }
                    string roleText = isHost ? "Host" : "Client";
                    string pingText = avgPing >= 0 ? (" • " + avgPing + " ms") : "";
                    string lossText = enetLoss > 0 ? (" • " + enetLoss + "% loss") : "";
                    _hudTitleLabel.Text = "Co-op (" + roleText + ") • " + cnt + "p" + pingText + lossText;
                }
            }

            UpdateMenuButtonText();
        }

        private int ReadEnetRttMs()
        {
            try
            {
                var api = MultiPlayerManager.Instance?.Multiplayer;
                if (api?.MultiplayerPeer is ENetMultiplayerPeer enet && enet.Host != null)
                {
                    var peers = enet.Host.GetPeers();
                    if (peers != null)
                    {
                        foreach (var p in peers)
                        {
                            if (p != null && p.IsActive())
                            {
                                int rtt = (int)p.GetStatistic(ENetPacketPeer.PeerStatistic.RoundTripTime);
                                if (rtt >= 0) return rtt;
                            }
                        }
                    }
                }
            }
            catch { }
            return -1;
        }

        private int ReadEnetLossPct()
        {
            try
            {
                var api = MultiPlayerManager.Instance?.Multiplayer;
                if (api?.MultiplayerPeer is ENetMultiplayerPeer enet && enet.Host != null)
                {
                    var peers = enet.Host.GetPeers();
                    if (peers != null)
                    {
                        foreach (var p in peers)
                        {
                            if (p != null && p.IsActive())
                            {
                                double loss = p.GetStatistic(ENetPacketPeer.PeerStatistic.PacketLoss);
                                return (int)Math.Round(loss * 100.0 / 65536.0);
                            }
                        }
                    }
                }
            }
            catch { }
            return 0;
        }

        private void UpdateMenuButtonText()
        {
            if (_menuCoopBtn == null || !GodotObject.IsInstanceValid(_menuCoopBtn))
                return;
            var mp = MultiPlayerManager.Instance;
            if (mp != null && !string.IsNullOrEmpty(mp.currentMatchId))
            {
                int cnt = mp.matchMembers != null ? mp.matchMembers.Count : 1;
                _menuCoopBtn.Text = "Co-op: In Room (" + cnt + ") [F8]";
            }
            else
            {
                _menuCoopBtn.Text = "Co-op (Radmin) [F8]";
            }
        }

        // ---- MultiPlayerManager callbacks ----

        private void OnMpMatchCreated(string matchId)
        {
            RefreshLobbyState();
        }

        private void OnMpMatchJoined(string matchId)
        {
            var mp = MultiPlayerManager.Instance;
            if (mp != null && !mp.isHost && !string.IsNullOrEmpty(_lastHostIpForChat))
                StartChatClient(_lastHostIpForChat, _lastChatPort);

            AddSystemChat("Connected to room!");
            NotifyUser("Connected to room!", new Color(0.4f, 1.0f, 0.4f, 1.0f));
            RefreshLobbyState();
        }

        private void OnMpMatchLeft()
        {
            StopChatNetworking();
            _tunedHost = false;
            _tunedPeers.Clear();
            RefreshLobbyState();
        }

        private void OnMpPeerJoined(string username)
        {
            string name = string.IsNullOrEmpty(username) ? "Player" : username;
            AddSystemChat(name + " joined the room.");
            NotifyUser(name + " joined co-op!", new Color(0.45f, 0.95f, 0.55f, 1.0f));
            RefreshLobbyState();
        }

        private void OnMpPeerLeft(string username, string peerId)
        {
            string name = string.IsNullOrEmpty(username) ? ("Player " + peerId) : username;
            AddSystemChat(name + " left the room.");
            NotifyUser(name + " left co-op.", new Color(1.0f, 0.70f, 0.35f, 1.0f));
            RefreshLobbyState();
        }

        private void OnMpPingUpdated(string peerId, int latencyMs)
        {
        }

        // ---- Non-blocking Godot TcpServer / StreamPeerTcp Chat (Port 7779) ----

        private void StartChatServer(int port)
        {
            StopChatNetworking();
            try
            {
                var srv = new TcpServer();
                if (srv.Listen((ushort)port, "*") == Error.Ok)
                    _chatServer = srv;
            }
            catch { }
        }

        private void StartChatClient(string hostIp, int port)
        {
            StopChatNetworking();
            try
            {
                var cli = new StreamPeerTcp();
                if (cli.ConnectToHost(hostIp, port) == Error.Ok)
                {
                    _chatClient = cli;
                    _clientRxBuffer = "";
                    _chatClientNoDelaySet = false;
                }
            }
            catch { }
        }

        private void PollChatNetworking()
        {
            if (_chatServer != null && _chatServer.IsListening())
            {
                while (_chatServer.IsConnectionAvailable())
                {
                    var peer = _chatServer.TakeConnection();
                    if (peer != null)
                    {
                        peer.SetNoDelay(true);
                        _serverClients.Add(peer);
                        _rxBuffers[peer] = "";
                    }
                }

                for (int i = _serverClients.Count - 1; i >= 0; i--)
                {
                    var c = _serverClients[i];
                    c.Poll();
                    var st = c.GetStatus();
                    if (st == StreamPeerTcp.Status.Error || st == StreamPeerTcp.Status.None)
                    {
                        _serverClients.RemoveAt(i);
                        _rxBuffers.Remove(c);
                        continue;
                    }
                    if (st == StreamPeerTcp.Status.Connected)
                    {
                        int avail = c.GetAvailableBytes();
                        if (avail > 0)
                        {
                            string chunk = c.GetUtf8String(avail);
                            string buf = _rxBuffers[c] + chunk;
                            int nl;
                            while ((nl = buf.IndexOf('\n')) >= 0)
                            {
                                string line = buf.Substring(0, nl).TrimEnd('\r');
                                buf = buf.Substring(nl + 1);
                                if (!string.IsNullOrEmpty(line))
                                {
                                    AppendChatLine(line, true);
                                    BroadcastServerRaw(line, c);
                                }
                            }
                            _rxBuffers[c] = buf;
                        }
                    }
                }
            }

            if (_chatClient != null)
            {
                _chatClient.Poll();
                var st = _chatClient.GetStatus();
                if (st == StreamPeerTcp.Status.Connected)
                {
                    if (!_chatClientNoDelaySet)
                    {
                        _chatClient.SetNoDelay(true);
                        _chatClientNoDelaySet = true;
                    }
                    int avail = _chatClient.GetAvailableBytes();
                    if (avail > 0)
                    {
                        string chunk = _chatClient.GetUtf8String(avail);
                        _clientRxBuffer += chunk;
                        int nl;
                        while ((nl = _clientRxBuffer.IndexOf('\n')) >= 0)
                        {
                            string line = _clientRxBuffer.Substring(0, nl).TrimEnd('\r');
                            _clientRxBuffer = _clientRxBuffer.Substring(nl + 1);
                            if (!string.IsNullOrEmpty(line))
                                AppendChatLine(line, true);
                        }
                    }
                }
                else if (st == StreamPeerTcp.Status.Error || st == StreamPeerTcp.Status.None)
                {
                    _chatClient = null;
                    _clientRxBuffer = "";
                    _chatReconnectCooldown = 2.5;
                }
            }
            else
            {
                var mp = MultiPlayerManager.Instance;
                if (mp != null && !mp.isHost && mp.IsConnect() && !string.IsNullOrEmpty(_lastHostIpForChat))
                {
                    _chatReconnectCooldown -= 1.0 / 60.0;
                    if (_chatReconnectCooldown <= 0.0)
                    {
                        _chatReconnectCooldown = 4.0;
                        StartChatClient(_lastHostIpForChat, _lastChatPort);
                    }
                }
            }
        }

        private void SendChatFromInput()
        {
            if (_chatInput == null || !GodotObject.IsInstanceValid(_chatInput))
                return;
            string text = (_chatInput.Text ?? "").Trim();
            if (string.IsNullOrEmpty(text))
                return;
            _chatInput.Text = "";

            string sender = MultiPlayerManager.Instance?.GetUserDisplayName();
            if (string.IsNullOrEmpty(sender))
                sender = (MultiPlayerManager.Instance != null && MultiPlayerManager.Instance.isHost) ? "Host" : "Player";

            string wireLine = sender + ": " + text;
            AppendChatLine(wireLine, false);

            var mp = MultiPlayerManager.Instance;
            if (mp != null && mp.isHost)
                BroadcastServerRaw(wireLine, null);
            else
                SendClientRaw(wireLine);
        }

        private void BroadcastServerRaw(string line, StreamPeerTcp exclude)
        {
            byte[] data = Encoding.UTF8.GetBytes(line + "\n");
            for (int i = _serverClients.Count - 1; i >= 0; i--)
            {
                var c = _serverClients[i];
                if (c == exclude) continue;
                if (c.GetStatus() == StreamPeerTcp.Status.Connected)
                    c.PutData(data);
            }
        }

        private void SendClientRaw(string line)
        {
            if (_chatClient != null && _chatClient.GetStatus() == StreamPeerTcp.Status.Connected)
            {
                byte[] data = Encoding.UTF8.GetBytes(line + "\n");
                _chatClient.PutData(data);
            }
        }

        private void StopChatNetworking()
        {
            try { _chatServer?.Stop(); } catch { }
            _chatServer = null;
            foreach (var c in _serverClients)
            {
                try { c.DisconnectFromHost(); } catch { }
            }
            _serverClients.Clear();
            _rxBuffers.Clear();

            try { _chatClient?.DisconnectFromHost(); } catch { }
            _chatClient = null;
            _clientRxBuffer = "";
            _chatClientNoDelaySet = false;
        }

        private void AddSystemChat(string text)
        {
            AppendChatLine("[SYSTEM] " + text, false);
        }

        private void AppendChatLine(string line, bool fromRemote)
        {
            if (string.IsNullOrEmpty(line)) return;
            string bb = line.StartsWith("[SYSTEM]")
                ? "[color=#ffd966]" + EscapeBbcode(line) + "[/color]"
                : "[color=#d8f0ff]" + EscapeBbcode(line) + "[/color]";
            _chatLines.Add(bb);
            if (_chatLines.Count > 50)
                _chatLines.RemoveAt(0);

            if (_chatLogLabel != null && GodotObject.IsInstanceValid(_chatLogLabel))
                _chatLogLabel.Text = string.Join("\n", _chatLines);

            if (fromRemote && !_chatExpanded)
                Toast(line, new Color(0.65f, 0.90f, 1.0f, 1.0f));
        }

        // ---- Recent IP history ----

        private void LoadHistory()
        {
            _recentIps.Clear();
            try
            {
                if (File.Exists(_historyPath))
                {
                    foreach (var line in File.ReadAllLines(_historyPath))
                    {
                        var trimmed = line.Trim();
                        if (!string.IsNullOrEmpty(trimmed) && !_recentIps.Contains(trimmed))
                            _recentIps.Add(trimmed);
                        if (_recentIps.Count >= 4) break;
                    }
                }
            }
            catch { }
        }

        private void SaveToHistory(string endpoint)
        {
            _recentIps.Remove(endpoint);
            _recentIps.Insert(0, endpoint);
            if (_recentIps.Count > 4)
                _recentIps.RemoveRange(4, _recentIps.Count - 4);
            try
            {
                File.WriteAllLines(_historyPath, _recentIps);
            }
            catch { }
            RefreshHistoryUi();
        }

        private void RefreshHistoryUi()
        {
            if (_historyBox == null || !GodotObject.IsInstanceValid(_historyBox))
                return;

            foreach (Node ch in _historyBox.GetChildren())
            {
                _historyBox.RemoveChild(ch);
                ch.QueueFree();
            }

            if (_recentIps.Count == 0)
            {
                var empty = new Label();
                empty.Text = "  (none yet)";
                empty.AddThemeFontSizeOverride("font_size", 12);
                empty.AddThemeColorOverride("font_color", new Color(0.55f, 0.58f, 0.62f, 1.0f));
                _historyBox.AddChild(empty);
                return;
            }

            var flow = new HFlowContainer();
            flow.AddThemeConstantOverride("h_separation", 6);
            flow.AddThemeConstantOverride("v_separation", 6);
            _historyBox.AddChild(flow);

            foreach (var ip in _recentIps)
            {
                string target = ip;
                var b = MakeButton(target, new Color(0.20f, 0.24f, 0.30f, 1f), 0, 28);
                b.AddThemeFontSizeOverride("font_size", 12);
                b.Pressed += () => ConnectToEndpoint(target);
                flow.AddChild(b);
            }
        }

        // ---- Network helpers ----

        private static string DetectRadminIp()
        {
            try
            {
                string fallback26 = "";
                var ifaces = IP.GetLocalInterfaces();
                if (ifaces != null)
                {
                    foreach (var dict in ifaces)
                    {
                        if (dict == null) continue;
                        string friendly = dict.ContainsKey("friendly") ? dict["friendly"].AsString() : "";
                        string name = dict.ContainsKey("name") ? dict["name"].AsString() : "";
                        bool isRadmin =
                            friendly.IndexOf("Radmin", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            name.IndexOf("Radmin", StringComparison.OrdinalIgnoreCase) >= 0;

                        if (!dict.ContainsKey("addresses")) continue;
                        var addrs = dict["addresses"].AsGodotArray();
                        if (addrs == null) continue;
                        foreach (var a in addrs)
                        {
                            string ip = a.AsString();
                            if (string.IsNullOrEmpty(ip) || ip.Contains(":")) continue;
                            if (isRadmin) return ip;
                            if (ip.StartsWith("26.") && string.IsNullOrEmpty(fallback26))
                                fallback26 = ip;
                        }
                    }
                }
                if (!string.IsNullOrEmpty(fallback26))
                    return fallback26;
            }
            catch { }

            try
            {
                var ips = MultiPlayerManager.Instance?.GetAllLanIps();
                if (ips != null)
                {
                    foreach (var ip in ips)
                    {
                        if (!string.IsNullOrEmpty(ip) && ip.StartsWith("26."))
                            return ip;
                    }
                }
            }
            catch { }
            return "";
        }

        private static string NormalizeEndpoint(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return "";
            string s = raw.Trim();
            if (!s.Contains(":") && !s.Contains("["))
                return s + ":7777";
            return s;
        }

        private static void ExtractHostAndPort(string endpoint, out string host, out int port)
        {
            host = endpoint;
            port = 7777;
            int idx = endpoint.LastIndexOf(':');
            if (idx > 0 && idx < endpoint.Length - 1)
            {
                host = endpoint.Substring(0, idx);
                int.TryParse(endpoint.Substring(idx + 1), out port);
                if (port <= 0) port = 7777;
            }
        }

        private static string EscapeBbcode(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("[", "[lb]").Replace("]", "[rb]");
        }

        private void SetFeedback(string text, Color color)
        {
            if (_feedbackLabel != null && GodotObject.IsInstanceValid(_feedbackLabel))
            {
                _feedbackLabel.Text = text;
                _feedbackLabel.AddThemeColorOverride("font_color", color);
            }
        }

        private void NotifyUser(string text, Color color)
        {
            SetFeedback(text, color);
            Toast(text, color);
        }

        private static void Toast(string text, Color color)
        {
            try
            {
                BroadCastManager.Instance?.BroadCastFloatCreate(text, color);
            }
            catch { }
        }

        // ---- UI Styling helpers ----

        private static StyleBoxFlat CreatePanelStyle(Color bg, Color border, int borderW, int radius, int pad)
        {
            var sb = new StyleBoxFlat();
            sb.BgColor = bg;
            sb.BorderColor = border;
            sb.SetBorderWidthAll(borderW);
            sb.SetCornerRadiusAll(radius);
            sb.ContentMarginLeft = pad;
            sb.ContentMarginRight = pad;
            sb.ContentMarginTop = pad;
            sb.ContentMarginBottom = pad;
            return sb;
        }

        private static Button MakeButton(string text, Color bg, int minW, int minH)
        {
            var btn = new Button();
            btn.Text = text;
            btn.CustomMinimumSize = new Vector2(minW, minH);
            btn.MouseDefaultCursorShape = Control.CursorShape.PointingHand;
            ApplyButtonStyle(
                btn,
                bg,
                new Color(Mathf.Min(1f, bg.R + 0.10f), Mathf.Min(1f, bg.G + 0.10f), Mathf.Min(1f, bg.B + 0.10f), bg.A),
                new Color(bg.R * 0.8f, bg.G * 0.8f, bg.B * 0.8f, bg.A),
                new Color(0.85f, 0.72f, 0.35f, 0.85f)
            );
            btn.AddThemeColorOverride("font_color", new Color(0.98f, 0.96f, 0.90f, 1.0f));
            btn.AddThemeFontSizeOverride("font_size", 14);
            return btn;
        }

        private static void ApplyButtonStyle(Button btn, Color normal, Color hover, Color pressed, Color border)
        {
            btn.AddThemeStyleboxOverride("normal", CreatePanelStyle(normal, border, 1, 6, 8));
            btn.AddThemeStyleboxOverride("hover", CreatePanelStyle(hover, border, 2, 6, 8));
            btn.AddThemeStyleboxOverride("pressed", CreatePanelStyle(pressed, border, 1, 6, 8));
            btn.AddThemeStyleboxOverride("disabled", CreatePanelStyle(new Color(0.18f, 0.18f, 0.20f, 0.7f), new Color(0.35f, 0.35f, 0.38f, 0.6f), 1, 6, 8));
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;

            StopChatNetworking();
            UnhookMultiPlayerEvents();

            if (_frameHooked && _tree != null && GodotObject.IsInstanceValid(_tree))
            {
                try { _tree.ProcessFrame -= OnProcessFrame; } catch { }
            }
            _frameHooked = false;

            if (_menuCoopBtn != null && GodotObject.IsInstanceValid(_menuCoopBtn))
                _menuCoopBtn.QueueFree();

            if (_layer != null && GodotObject.IsInstanceValid(_layer))
                _layer.QueueFree();
        }
    }
}
