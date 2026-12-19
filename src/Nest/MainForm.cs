using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using Nest.Interop;

namespace Nest;

internal sealed class MainForm : Form
{
    private static readonly Color Canvas = Color.FromArgb(13, 16, 23);
    private static readonly Color SidebarColor = Color.FromArgb(17, 21, 30);
    private static readonly Color CardColor = Color.FromArgb(21, 26, 36);
    private static readonly Color SurfaceColor = Color.FromArgb(11, 14, 20);
    private static readonly Color BorderColor = Color.FromArgb(42, 49, 64);
    private static readonly Color MutedColor = Color.FromArgb(142, 153, 173);
    private static readonly Color TextColor = Color.FromArgb(235, 240, 248);
    private static readonly Color AccentColor = Color.FromArgb(81, 211, 190);
    private static readonly Color AccentTextColor = Color.FromArgb(10, 22, 24);

    private static readonly Font WindowTitleFont = new("Segoe UI", 9.5f, FontStyle.Bold, GraphicsUnit.Point);
    private static readonly Font WindowMetaFont = new("Segoe UI", 8f, FontStyle.Regular, GraphicsUnit.Point);

    private const int ToggleFullscreenHotkeyId = 0x4511;
    private const int LeaveFullscreenHotkeyId = 0x4512;
    private const int ResizeBorder = 7;

    private readonly Panel _chromeRoot;
    private readonly Panel _immersiveRoot;
    private readonly SurfacePanel _surface;
    private readonly Panel _surfaceMount;
    private readonly Panel _emptySurface;
    private readonly Label _sessionStatus;
    private readonly Label _windowCount;
    private readonly Label _selectedSummary;
    private readonly Label _emptyListMessage;
    private readonly ListBox _windowList;
    private readonly Button _attachButton;
    private readonly Button _focusButton;
    private readonly Button _leaveButton;
    private readonly Button _fullscreenButton;
    private readonly Button _headerFullscreenButton;
    private readonly WindowEmbeddingSession _session;
    private readonly System.Windows.Forms.Timer _scanTimer;
    private readonly System.Windows.Forms.Timer _popupTimer;
    private readonly System.Windows.Forms.Timer _launchTimer;

    private Process? _launchProcess;
    private DateTime _launchDeadline;
    private Rectangle _preImmersiveBounds;
    private FormWindowState _preImmersiveState;
    private bool _immersive;
    private bool _toggleHotkeyRegistered;
    private bool _leaveHotkeyRegistered;

    internal MainForm()
    {
        Text = "Nest — Windows nested compositor";
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(1420, 900);
        MinimumSize = new Size(1040, 680);
        FormBorderStyle = FormBorderStyle.None;
        BackColor = Canvas;
        ForeColor = TextColor;
        Font = new Font("Segoe UI", 9f, FontStyle.Regular, GraphicsUnit.Point);
        AutoScaleMode = AutoScaleMode.Dpi;
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw, true);

        _chromeRoot = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(8),
            BackColor = Canvas
        };
        _immersiveRoot = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.Black,
            Visible = false
        };
        _surface = new SurfacePanel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.Black,
            Margin = Padding.Empty
        };
        _surfaceMount = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.Black,
            Margin = Padding.Empty
        };
        _surfaceMount.Controls.Add(_surface);

        _sessionStatus = new Label
        {
            AutoSize = false,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = MutedColor,
            Font = new Font("Segoe UI", 8.5f, FontStyle.Regular, GraphicsUnit.Point),
            AutoEllipsis = true,
            Text = "READY  ·  Choose an app to begin"
        };
        _windowCount = new Label
        {
            AutoSize = false,
            Dock = DockStyle.Right,
            Width = 78,
            TextAlign = ContentAlignment.MiddleRight,
            ForeColor = MutedColor,
            Font = new Font("Segoe UI", 8f, FontStyle.Bold, GraphicsUnit.Point),
            Text = "0 OPEN"
        };
        _selectedSummary = new Label
        {
            AutoSize = false,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = MutedColor,
            Font = new Font("Segoe UI", 8f, FontStyle.Regular, GraphicsUnit.Point),
            AutoEllipsis = true,
            Text = "Select a visible app window to nest it."
        };
        _emptyListMessage = new Label
        {
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter,
            ForeColor = MutedColor,
            BackColor = SurfaceColor,
            Font = new Font("Segoe UI", 9f, FontStyle.Regular, GraphicsUnit.Point),
            Text = "No visible app windows found."
        };
        _windowList = new ListBox
        {
            Dock = DockStyle.Fill,
            IntegralHeight = false,
            BorderStyle = BorderStyle.None,
            DrawMode = DrawMode.OwnerDrawFixed,
            ItemHeight = 70,
            SelectionMode = SelectionMode.One,
            BackColor = SurfaceColor,
            ForeColor = TextColor,
            Font = new Font("Segoe UI", 9f, FontStyle.Regular, GraphicsUnit.Point),
            HorizontalScrollbar = false
        };

        _attachButton = MakeButton("Attach selected", primary: true, width: 260, height: 40);
        _attachButton.Enabled = false;
        _focusButton = MakeButton("Focus", primary: false, width: 72, height: 32);
        _leaveButton = MakeButton("Detach", primary: false, width: 82, height: 32);
        _fullscreenButton = MakeButton("Fullscreen", primary: false, width: 94, height: 32);
        _headerFullscreenButton = MakeButton("Open fullscreen", primary: false, width: 132, height: 40);

        _session = new WindowEmbeddingSession(_surface);
        _scanTimer = new System.Windows.Forms.Timer { Interval = 4500 };
        _popupTimer = new System.Windows.Forms.Timer { Interval = 200 };
        _launchTimer = new System.Windows.Forms.Timer { Interval = 500 };

        Controls.Add(_chromeRoot);
        Controls.Add(_immersiveRoot);
        _immersiveRoot.BringToFront();

        BuildChrome();
        _emptySurface = BuildEmptySurface();
        _surface.Controls.Add(_emptySurface);
        _emptySurface.BringToFront();

        _session.Changed += OnSessionChanged;
        _surface.Resize += (_, _) => _session.ResizeToHost();
        _scanTimer.Tick += (_, _) => RefreshWindowList();
        _popupTimer.Tick += (_, _) => _session.RefreshOwnedWindows();
        _launchTimer.Tick += OnLaunchTimerTick;
        _windowList.DrawItem += DrawWindowItem;
        _windowList.SelectedIndexChanged += (_, _) => UpdateSelectedWindow();
        _windowList.DoubleClick += (_, _) => AttachSelectedWindow();
        _attachButton.Click += (_, _) => AttachSelectedWindow();
        UpdateSessionStatus();
        UpdateSelectedWindow();
        _focusButton.Click += (_, _) => _session.Focus();
        _leaveButton.Click += (_, _) => DetachCurrentWindow();
        _fullscreenButton.Click += (_, _) => ToggleImmersive();
        _headerFullscreenButton.Click += (_, _) => ToggleImmersive();

        Shown += (_, _) =>
        {
            RefreshWindowList();
            _scanTimer.Start();
            _popupTimer.Start();
            RegisterHotkeys();
        };
        FormClosing += (_, _) =>
        {
            _scanTimer.Stop();
            _popupTimer.Stop();
            _launchTimer.Stop();
            if (_immersive)
            {
                ExitImmersive();
            }

            _session.Dispose();
            _launchProcess?.Dispose();
            _launchProcess = null;
        };
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var border = new Pen(BorderColor, 1f);
        e.Graphics.DrawRectangle(border, 0, 0, Math.Max(0, ClientSize.Width - 1), Math.Max(0, ClientSize.Height - 1));
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        RegisterHotkeys();
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        UnregisterHotkeys();
        base.OnHandleDestroyed(e);
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == NativeMethods.WmHotkey)
        {
            var id = message.WParam.ToInt32();
            if (id == ToggleFullscreenHotkeyId)
            {
                ToggleImmersive();
                message.Result = IntPtr.Zero;
                return;
            }

            if (id == LeaveFullscreenHotkeyId && _immersive)
            {
                ExitImmersive();
                message.Result = IntPtr.Zero;
                return;
            }
        }

        if (message.Msg == NativeMethods.WmNcHitTest && !_immersive && WindowState != FormWindowState.Maximized)
        {
            base.WndProc(ref message);
            if (message.Result.ToInt32() == NativeMethods.HtClient)
            {
                var packed = message.LParam.ToInt64();
                var screenPoint = new Point(
                    unchecked((short)(packed & 0xFFFF)),
                    unchecked((short)((packed >> 16) & 0xFFFF)));
                var point = PointToClient(screenPoint);
                var left = point.X < ResizeBorder;
                var right = point.X >= ClientSize.Width - ResizeBorder;
                var top = point.Y < ResizeBorder;
                var bottom = point.Y >= ClientSize.Height - ResizeBorder;

                if (top && left) message.Result = (IntPtr)NativeMethods.HtTopLeft;
                else if (top && right) message.Result = (IntPtr)NativeMethods.HtTopRight;
                else if (bottom && left) message.Result = (IntPtr)NativeMethods.HtBottomLeft;
                else if (bottom && right) message.Result = (IntPtr)NativeMethods.HtBottomRight;
                else if (left) message.Result = (IntPtr)NativeMethods.HtLeft;
                else if (right) message.Result = (IntPtr)NativeMethods.HtRight;
                else if (top) message.Result = (IntPtr)NativeMethods.HtTop;
                else if (bottom) message.Result = (IntPtr)NativeMethods.HtBottom;
            }

            return;
        }

        base.WndProc(ref message);
    }

    private void BuildChrome()
    {
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = Canvas,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var titleBar = BuildTitleBar();
        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Canvas,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 224));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        body.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        body.Controls.Add(BuildSidebar(), 0, 0);
        body.Controls.Add(BuildWorkspace(), 1, 0);
        layout.Controls.Add(titleBar, 0, 0);
        layout.Controls.Add(body, 0, 1);
        _chromeRoot.Controls.Add(layout);
    }

    private Control BuildTitleBar()
    {
        var titleBar = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Canvas,
            Padding = new Padding(12, 4, 4, 4),
            Margin = Padding.Empty
        };
        titleBar.MouseDown += DragWindow;
        titleBar.DoubleClick += (_, _) => ToggleMaximize();

        var brandMark = new Panel
        {
            Width = 28,
            Height = 28,
            Left = 0,
            Top = 5,
            BackColor = AccentColor
        };
        brandMark.Paint += (_, e) =>
        {
            TextRenderer.DrawText(e.Graphics, "N", new Font("Segoe UI", 12f, FontStyle.Bold), brandMark.ClientRectangle,
                AccentTextColor, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        };
        brandMark.MouseDown += DragWindow;

        var brandName = MakeLabel("NEST", 13f, AccentColor, FontStyle.Bold, autoSize: true);
        brandName.Location = new Point(38, 6);
        brandName.MouseDown += DragWindow;

        var tagline = MakeLabel("WINDOWS NESTED COMPOSITOR", 7.5f, MutedColor, FontStyle.Bold, autoSize: true);
        tagline.Location = new Point(92, 10);
        tagline.MouseDown += DragWindow;

        var controls = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            Width = 132,
            Height = 36,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Canvas,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        var minimize = MakeChromeButton("–");
        var maximize = MakeChromeButton("□");
        var close = MakeChromeButton("×", close: true);
        minimize.Click += (_, _) => WindowState = FormWindowState.Minimized;
        maximize.Click += (_, _) => ToggleMaximize();
        close.Click += (_, _) => Close();
        controls.Controls.Add(minimize);
        controls.Controls.Add(maximize);
        controls.Controls.Add(close);

        titleBar.Controls.Add(brandMark);
        titleBar.Controls.Add(brandName);
        titleBar.Controls.Add(tagline);
        titleBar.Controls.Add(controls);
        return titleBar;
    }

    private Control BuildSidebar()
    {
        var sidebar = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = SidebarColor,
            Padding = new Padding(16, 22, 16, 16),
            Margin = Padding.Empty
        };
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 6,
            BackColor = SidebarColor,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 25));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 146));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 90));

        var spaceLabel = MakeLabel("WORKSPACE", 8f, MutedColor, FontStyle.Bold, autoSize: true);
        var navButton = MakeSidebarButton("▰   Nested space", selected: true);
        var modeLabel = MakeLabel("SESSION BOUNDARY", 8f, MutedColor, FontStyle.Bold, autoSize: true);
        modeLabel.Padding = new Padding(0, 8, 0, 0);

        var boundaryCard = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = CardColor,
            Padding = new Padding(12),
            Margin = new Padding(0, 0, 0, 0)
        };
        boundaryCard.Paint += (_, e) =>
        {
            using var pen = new Pen(BorderColor);
            e.Graphics.DrawRectangle(pen, 0, 0, boundaryCard.Width - 1, boundaryCard.Height - 1);
        };
        var boundaryTitle = MakeLabel("NESTED ONLY", 8f, AccentColor, FontStyle.Bold, autoSize: true);
        boundaryTitle.Location = new Point(12, 14);
        var boundaryText = MakeLabel("An app and its owned popups live inside this surface. Windows stays in control of the desktop.",
            8.5f, MutedColor, FontStyle.Regular, autoSize: false);
        boundaryText.Location = new Point(12, 38);
        boundaryText.Size = new Size(165, 78);
        boundaryText.TextAlign = ContentAlignment.TopLeft;
        boundaryCard.Controls.Add(boundaryTitle);
        boundaryCard.Controls.Add(boundaryText);

        var footer = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = SidebarColor,
            Padding = new Padding(0, 8, 0, 0)
        };
        var footerRule = new Panel
        {
            Dock = DockStyle.Top,
            Height = 1,
            BackColor = BorderColor
        };
        var footerTag = MakeLabel("WINDOW CONTAINMENT", 7.5f, MutedColor, FontStyle.Bold, autoSize: true);
        footerTag.Location = new Point(0, 20);
        var footerValue = MakeLabel("No shell swap. No display driver.", 8f, TextColor, FontStyle.Regular, autoSize: false);
        footerValue.Location = new Point(0, 42);
        footerValue.Size = new Size(185, 42);
        footerValue.TextAlign = ContentAlignment.TopLeft;
        footer.Controls.Add(footerRule);
        footer.Controls.Add(footerTag);
        footer.Controls.Add(footerValue);

        layout.Controls.Add(spaceLabel, 0, 0);
        layout.Controls.Add(navButton, 0, 1);
        layout.Controls.Add(modeLabel, 0, 2);
        layout.Controls.Add(boundaryCard, 0, 3);
        layout.Controls.Add(footer, 0, 5);
        sidebar.Controls.Add(layout);
        return sidebar;
    }

    private Control BuildWorkspace()
    {
        var workspace = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Canvas,
            Padding = new Padding(24, 18, 20, 18),
            Margin = Padding.Empty
        };
        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = Canvas,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 116));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var header = BuildWorkspaceHeader();
        var content = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Canvas,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 304));
        content.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var surfaceCard = BuildSurfaceCard();
        surfaceCard.Margin = new Padding(0, 0, 14, 0);
        var pickerCard = BuildWindowPicker();
        pickerCard.Margin = new Padding(0);

        content.Controls.Add(surfaceCard, 0, 0);
        content.Controls.Add(pickerCard, 1, 0);
        layout.Controls.Add(header, 0, 0);
        layout.Controls.Add(content, 0, 1);
        workspace.Controls.Add(layout);
        return workspace;
    }

    private Control BuildWorkspaceHeader()
    {
        var header = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Canvas,
            Margin = Padding.Empty,
            Padding = new Padding(0, 0, 0, 12)
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 278));
        header.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var titleStack = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = Canvas,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        titleStack.RowStyles.Add(new RowStyle(SizeType.Absolute, 17));
        titleStack.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));
        titleStack.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        titleStack.Controls.Add(MakeLabel("WINDOWS  /  NESTED COMPOSITOR", 8f, AccentColor, FontStyle.Bold, autoSize: true), 0, 0);
        titleStack.Controls.Add(MakeLabel("One app. One contained space.", 20f, TextColor, FontStyle.Bold, autoSize: true), 0, 1);
        titleStack.Controls.Add(MakeLabel("Host an app and its linked popups without replacing the Windows shell.", 9f, MutedColor, FontStyle.Regular, autoSize: true), 0, 2);

        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Canvas,
            Margin = Padding.Empty,
            Padding = new Padding(0, 24, 0, 0)
        };
        var launchButton = MakeButton("Launch an app", primary: true, width: 132, height: 40);
        launchButton.Click += (_, _) => LaunchApplication();
        _headerFullscreenButton.Text = "Fullscreen";
        _headerFullscreenButton.Width = 118;
        _headerFullscreenButton.Margin = new Padding(8, 0, 0, 0);
        actions.Controls.Add(launchButton);
        actions.Controls.Add(_headerFullscreenButton);

        header.Controls.Add(titleStack, 0, 0);
        header.Controls.Add(actions, 1, 0);
        return header;
    }

    private Control BuildSurfaceCard()
    {
        var card = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = CardColor,
            Padding = new Padding(1)
        };
        card.Paint += (_, e) =>
        {
            using var pen = new Pen(BorderColor);
            e.Graphics.DrawRectangle(pen, 0, 0, card.Width - 1, card.Height - 1);
        };

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = CardColor,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 54));

        var header = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = CardColor,
            Padding = new Padding(16, 0, 16, 0)
        };
        var surfaceTitle = MakeLabel("NESTED SURFACE", 8f, TextColor, FontStyle.Bold, autoSize: true);
        surfaceTitle.Dock = DockStyle.Left;
        var compositorMode = MakeLabel("DWM  ·  NESTED WINDOW", 7.5f, AccentColor, FontStyle.Bold, autoSize: true);
        compositorMode.Dock = DockStyle.Right;
        header.Controls.Add(surfaceTitle);
        header.Controls.Add(compositorMode);

        var surfaceFrame = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = BorderColor,
            Padding = new Padding(1),
            Margin = Padding.Empty
        };
        surfaceFrame.Controls.Add(_surfaceMount);

        var footer = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = CardColor,
            Padding = new Padding(14, 0, 12, 0),
            Margin = Padding.Empty
        };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 270));
        footer.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var actions = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = CardColor,
            Margin = Padding.Empty,
            Padding = new Padding(0, 10, 0, 0)
        };
        _focusButton.Margin = new Padding(0, 0, 6, 0);
        _fullscreenButton.Margin = new Padding(0, 0, 6, 0);
        _leaveButton.Margin = Padding.Empty;
        actions.Controls.Add(_focusButton);
        actions.Controls.Add(_fullscreenButton);
        actions.Controls.Add(_leaveButton);

        footer.Controls.Add(_sessionStatus, 0, 0);
        footer.Controls.Add(actions, 1, 0);
        layout.Controls.Add(header, 0, 0);
        layout.Controls.Add(surfaceFrame, 0, 1);
        layout.Controls.Add(footer, 0, 2);
        card.Controls.Add(layout);
        return card;
    }

    private Control BuildWindowPicker()
    {
        var card = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = CardColor,
            Padding = new Padding(1)
        };
        card.Paint += (_, e) =>
        {
            using var pen = new Pen(BorderColor);
            e.Graphics.DrawRectangle(pen, 0, 0, card.Width - 1, card.Height - 1);
        };

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = CardColor,
            Margin = Padding.Empty,
            Padding = new Padding(14, 12, 14, 12)
        };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 226));

        var header = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = CardColor,
            Padding = Padding.Empty,
            Margin = Padding.Empty
        };
        var title = MakeLabel("OPEN WINDOWS", 8f, TextColor, FontStyle.Bold, autoSize: true);
        title.Dock = DockStyle.Left;
        var refreshButton = MakeButton("↻", primary: false, width: 32, height: 28);
        refreshButton.Dock = DockStyle.Right;
        refreshButton.Margin = new Padding(0, 1, 0, 0);
        refreshButton.Click += (_, _) => RefreshWindowList();
        header.Controls.Add(title);
        header.Controls.Add(_windowCount);
        header.Controls.Add(refreshButton);

        var listWrap = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = SurfaceColor,
            Margin = Padding.Empty
        };
        listWrap.Controls.Add(_windowList);
        listWrap.Controls.Add(_emptyListMessage);
        _emptyListMessage.BringToFront();

        var footer = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 5,
            BackColor = CardColor,
            Margin = Padding.Empty,
            Padding = new Padding(0, 10, 0, 0)
        };
        footer.RowStyles.Add(new RowStyle(SizeType.Absolute, 62));
        footer.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        footer.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        footer.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
        footer.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var hint = MakeLabel("Best with windowed or borderless apps. Exclusive-fullscreen, elevated, or protected apps may refuse nesting.",
            8f, MutedColor, FontStyle.Regular, autoSize: false);
        hint.Dock = DockStyle.Fill;
        hint.TextAlign = ContentAlignment.TopLeft;
        _selectedSummary.Dock = DockStyle.Fill;
        _attachButton.Dock = DockStyle.Fill;
        _attachButton.Margin = new Padding(0, 1, 0, 5);
        var launch = MakeButton("Browse for an .exe", primary: false, width: 260, height: 34);
        launch.Dock = DockStyle.Fill;
        launch.Margin = new Padding(0, 2, 0, 0);
        launch.Click += (_, _) => LaunchApplication();

        footer.Controls.Add(hint, 0, 0);
        footer.Controls.Add(_selectedSummary, 0, 1);
        footer.Controls.Add(_attachButton, 0, 2);
        footer.Controls.Add(launch, 0, 3);

        layout.Controls.Add(header, 0, 0);
        layout.Controls.Add(listWrap, 0, 1);
        layout.Controls.Add(footer, 0, 2);
        card.Controls.Add(layout);
        return card;
    }

    private Panel BuildEmptySurface()
    {
        var empty = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = SurfaceColor
        };
        var content = new Panel
        {
            Width = 500,
            Height = 284,
            BackColor = SurfaceColor
        };

        var mark = new Panel
        {
            Width = 48,
            Height = 48,
            BackColor = Color.FromArgb(28, 55, 58),
            Left = 226,
            Top = 0
        };
        mark.Paint += (_, e) =>
        {
            using var pen = new Pen(AccentColor, 2f);
            e.Graphics.DrawRectangle(pen, 10, 10, 27, 27);
            e.Graphics.DrawLine(pen, 17, 24, 22, 29);
            e.Graphics.DrawLine(pen, 22, 29, 32, 18);
        };

        var eyebrow = MakeLabel("YOUR APP, INSIDE THIS WINDOW", 8f, AccentColor, FontStyle.Bold, autoSize: false);
        eyebrow.SetBounds(0, 64, 500, 20);
        eyebrow.TextAlign = ContentAlignment.MiddleCenter;
        var headline = MakeLabel("Your nested space is empty", 19f, TextColor, FontStyle.Bold, autoSize: false);
        headline.SetBounds(0, 93, 500, 34);
        headline.TextAlign = ContentAlignment.MiddleCenter;
        var description = MakeLabel("Attach a visible desktop window or launch an app.\nNest only changes where the window is hosted.",
            9f, MutedColor, FontStyle.Regular, autoSize: false);
        description.SetBounds(20, 136, 460, 46);
        description.TextAlign = ContentAlignment.MiddleCenter;

        var launch = MakeButton("Launch an app", primary: true, width: 138, height: 38);
        launch.SetBounds(106, 204, 138, 38);
        launch.Click += (_, _) => LaunchApplication();
        var choose = MakeButton("Choose open window", primary: false, width: 170, height: 38);
        choose.SetBounds(258, 204, 170, 38);
        choose.Click += (_, _) =>
        {
            if (_immersive)
            {
                ExitImmersive();
            }

            if (_windowList.Items.Count > 0 && _windowList.SelectedIndex < 0)
            {
                _windowList.SelectedIndex = 0;
            }

            _windowList.Focus();
        };

        var hotkey = MakeLabel("Ctrl + Shift + F  ·  fullscreen     Ctrl + Shift + Q  ·  return to Nest", 7.5f,
            MutedColor, FontStyle.Regular, autoSize: false);
        hotkey.SetBounds(0, 253, 500, 20);
        hotkey.TextAlign = ContentAlignment.MiddleCenter;

        content.Controls.Add(mark);
        content.Controls.Add(eyebrow);
        content.Controls.Add(headline);
        content.Controls.Add(description);
        content.Controls.Add(launch);
        content.Controls.Add(choose);
        content.Controls.Add(hotkey);
        empty.Controls.Add(content);
        empty.Resize += (_, _) =>
        {
            content.Left = Math.Max(0, (empty.ClientSize.Width - content.Width) / 2);
            content.Top = Math.Max(0, (empty.ClientSize.Height - content.Height) / 2);
        };
        return empty;
    }

    private void RefreshWindowList()
    {
        if (IsDisposed || _windowList.IsDisposed)
        {
            return;
        }

        if (_session.Current is not null && !_session.IsAttached)
        {
            _session.Detach();
        }

        var selectedHandle = (_windowList.SelectedItem as WindowEntry)?.Handle ?? IntPtr.Zero;
        var windows = WindowCatalog.GetVisibleWindows();
        _windowList.BeginUpdate();
        try
        {
            _windowList.Items.Clear();
            foreach (var window in windows)
            {
                _windowList.Items.Add(window);
            }

            if (selectedHandle != IntPtr.Zero)
            {
                for (var index = 0; index < _windowList.Items.Count; index++)
                {
                    if (_windowList.Items[index] is WindowEntry entry && entry.Handle == selectedHandle)
                    {
                        _windowList.SelectedIndex = index;
                        break;
                    }
                }
            }
        }
        finally
        {
            _windowList.EndUpdate();
        }

        _windowCount.Text = $"{windows.Count} OPEN";
        _emptyListMessage.Visible = windows.Count == 0;
        UpdateSelectedWindow();
    }

    private void DrawWindowItem(object? sender, DrawItemEventArgs e)
    {
        e.DrawBackground();
        if (e.Index < 0 || e.Index >= _windowList.Items.Count || _windowList.Items[e.Index] is not WindowEntry entry)
        {
            return;
        }

        var selected = (e.State & DrawItemState.Selected) == DrawItemState.Selected;
        var background = selected ? Color.FromArgb(34, 48, 57) : SurfaceColor;
        var titleColor = selected ? Color.White : TextColor;
        using (var brush = new SolidBrush(background))
        {
            e.Graphics.FillRectangle(brush, e.Bounds);
        }

        using (var dotBrush = new SolidBrush(selected ? AccentColor : Color.FromArgb(90, 116, 129)))
        {
            e.Graphics.FillEllipse(dotBrush, e.Bounds.Left + 13, e.Bounds.Top + 19, 8, 8);
        }

        var titleBounds = new Rectangle(e.Bounds.Left + 31, e.Bounds.Top + 9, Math.Max(20, e.Bounds.Width - 42), 24);
        var metaBounds = new Rectangle(e.Bounds.Left + 31, e.Bounds.Top + 34, Math.Max(20, e.Bounds.Width - 42), 20);
        TextRenderer.DrawText(e.Graphics, entry.Title, WindowTitleFont, titleBounds, titleColor,
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter);
        var metadata = $"{entry.ProcessName}   ·   {entry.Width} × {entry.Height}";
        TextRenderer.DrawText(e.Graphics, metadata, WindowMetaFont, metaBounds, MutedColor,
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter);

        if (selected)
        {
            using var border = new Pen(Color.FromArgb(60, AccentColor), 1f);
            e.Graphics.DrawRectangle(border, e.Bounds.Left, e.Bounds.Top, Math.Max(0, e.Bounds.Width - 1), Math.Max(0, e.Bounds.Height - 1));
        }
    }

    private void UpdateSelectedWindow()
    {
        var selected = _windowList.SelectedItem as WindowEntry;
        _attachButton.Enabled = selected is not null;
        _selectedSummary.Text = selected is null
            ? "Select a visible app window to nest it."
            : $"{selected.Title}  ·  {selected.ProcessName}";
    }

    private void AttachSelectedWindow()
    {
        if (_windowList.SelectedItem is WindowEntry selected)
        {
            AttachWindow(selected);
        }
    }

    private void AttachWindow(WindowEntry entry)
    {
        try
        {
            _session.Attach(entry);
            _emptySurface.Visible = false;
            _sessionStatus.ForeColor = AccentColor;
            _sessionStatus.Text = $"NESTED  ·  {entry.Title}";
            _focusButton.Enabled = true;
            _leaveButton.Enabled = true;
            _session.Focus();
            RefreshWindowList();
        }
        catch (Win32Exception exception)
        {
            UpdateSessionStatus();
            MessageBox.Show(this,
                $"Windows could not nest this window (error {exception.NativeErrorCode}).\n\n" +
                "Try switching the app to windowed or borderless mode and make sure Nest and the app run at the same privilege level. " +
                "Some protected or exclusive-fullscreen apps do not allow window embedding.",
                "Could not nest window", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            RefreshWindowList();
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
        {
            UpdateSessionStatus();
            MessageBox.Show(this, exception.Message, "Could not nest window", MessageBoxButtons.OK, MessageBoxIcon.Information);
            RefreshWindowList();
        }
    }

    private void DetachCurrentWindow()
    {
        _session.Detach();
        UpdateSessionStatus();
        RefreshWindowList();
    }

    private void OnSessionChanged(object? sender, EventArgs eventArgs) => UpdateSessionStatus();

    private void UpdateSessionStatus()
    {
        var current = _session.IsAttached ? _session.Current : null;
        _emptySurface.Visible = current is null;
        _focusButton.Enabled = current is not null;
        _leaveButton.Enabled = current is not null;
        if (current is null)
        {
            _sessionStatus.ForeColor = MutedColor;
            _sessionStatus.Text = "READY  ·  Choose an app to begin";
        }
        else
        {
            _sessionStatus.ForeColor = AccentColor;
            _sessionStatus.Text = $"NESTED  ·  {current.Title}";
        }
    }

    private void LaunchApplication()
    {
        using var dialog = new OpenFileDialog
        {
            Title = "Choose a Windows app to launch",
            Filter = "Windows applications (*.exe)|*.exe|All files (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false,
            RestoreDirectory = true
        };

        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        try
        {
            _launchProcess?.Dispose();
            _launchProcess = Process.Start(new ProcessStartInfo
            {
                FileName = dialog.FileName,
                WorkingDirectory = Path.GetDirectoryName(dialog.FileName) ?? Environment.CurrentDirectory,
                UseShellExecute = true
            });

            if (_launchProcess is null)
            {
                throw new InvalidOperationException("Windows did not return a process for that app.");
            }

            _launchDeadline = DateTime.UtcNow.AddSeconds(45);
            _launchTimer.Start();
            _sessionStatus.ForeColor = AccentColor;
            _sessionStatus.Text = "LAUNCHING  ·  Waiting for the app window";
            RefreshWindowList();
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or ArgumentException)
        {
            MessageBox.Show(this, exception.Message, "Could not launch app", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void OnLaunchTimerTick(object? sender, EventArgs eventArgs)
    {
        if (_launchProcess is null)
        {
            _launchTimer.Stop();
            return;
        }

        if (DateTime.UtcNow >= _launchDeadline)
        {
            FinishLaunchWait("The app started, but no nestable window appeared. You can still select it from Open Windows.");
            return;
        }

        try
        {
            _launchProcess.Refresh();
            if (_launchProcess.HasExited)
            {
                FinishLaunchWait("The launcher closed. If it opened another app, select that window from Open Windows.");
                return;
            }

            var processId = (uint)_launchProcess.Id;
            var launchedWindow = WindowCatalog.GetVisibleWindows().FirstOrDefault(window => window.ProcessId == processId);
            if (launchedWindow is not null)
            {
                _launchTimer.Stop();
                _launchProcess.Dispose();
                _launchProcess = null;
                AttachWindow(launchedWindow);
            }
        }
        catch (InvalidOperationException)
        {
            FinishLaunchWait("The app process ended before a nestable window appeared.");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            FinishLaunchWait("Windows could not inspect the app process. Select its window manually if it is open.");
        }
    }

    private void FinishLaunchWait(string status)
    {
        _launchTimer.Stop();
        _launchProcess?.Dispose();
        _launchProcess = null;
        _sessionStatus.ForeColor = MutedColor;
        _sessionStatus.Text = status;
        RefreshWindowList();
    }

    private void ToggleImmersive()
    {
        if (_immersive)
        {
            ExitImmersive();
        }
        else
        {
            EnterImmersive();
        }
    }

    private void EnterImmersive()
    {
        if (_immersive)
        {
            return;
        }

        if (!_leaveHotkeyRegistered)
        {
            MessageBox.Show(this,
                "Fullscreen was not opened because Windows could not reserve Ctrl + Shift + Q as a safe way back to the Nest controls.",
                "Fullscreen shortcut unavailable", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        _preImmersiveBounds = Bounds;
        _preImmersiveState = WindowState;
        var targetScreen = Screen.FromControl(this);

        _surfaceMount.Controls.Remove(_surface);
        _immersiveRoot.Controls.Add(_surface);
        _surface.Dock = DockStyle.Fill;
        _chromeRoot.Visible = false;
        _immersiveRoot.Visible = true;
        WindowState = FormWindowState.Normal;
        Bounds = targetScreen.Bounds;
        _immersive = true;
        _immersiveRoot.BringToFront();
        _surface.BringToFront();
        _session.ResizeToHost();
    }

    private void ExitImmersive()
    {
        if (!_immersive)
        {
            return;
        }

        _immersiveRoot.Controls.Remove(_surface);
        _surfaceMount.Controls.Add(_surface);
        _surface.Dock = DockStyle.Fill;
        _immersiveRoot.Visible = false;
        _chromeRoot.Visible = true;
        _immersive = false;

        WindowState = FormWindowState.Normal;
        Bounds = _preImmersiveBounds;
        if (_preImmersiveState == FormWindowState.Maximized)
        {
            WindowState = FormWindowState.Maximized;
        }

        _chromeRoot.BringToFront();
        _session.ResizeToHost();
    }

    private void ToggleMaximize()
    {
        if (_immersive)
        {
            return;
        }

        WindowState = WindowState == FormWindowState.Maximized
            ? FormWindowState.Normal
            : FormWindowState.Maximized;
    }

    private void RegisterHotkeys()
    {
        if (!IsHandleCreated)
        {
            return;
        }

        var modifiers = NativeMethods.ModControl | NativeMethods.ModShift | NativeMethods.ModNoRepeat;
        if (!_toggleHotkeyRegistered)
        {
            _toggleHotkeyRegistered = NativeMethods.RegisterHotKey(Handle, ToggleFullscreenHotkeyId, modifiers, (uint)Keys.F);
        }

        if (!_leaveHotkeyRegistered)
        {
            _leaveHotkeyRegistered = NativeMethods.RegisterHotKey(Handle, LeaveFullscreenHotkeyId, modifiers, (uint)Keys.Q);
        }
    }

    private void UnregisterHotkeys()
    {
        var hasHandle = IsHandleCreated;
        var handle = hasHandle ? Handle : IntPtr.Zero;
        if (_toggleHotkeyRegistered)
        {
            if (hasHandle)
            {
                NativeMethods.UnregisterHotKey(handle, ToggleFullscreenHotkeyId);
            }

            _toggleHotkeyRegistered = false;
        }

        if (_leaveHotkeyRegistered)
        {
            if (hasHandle)
            {
                NativeMethods.UnregisterHotKey(handle, LeaveFullscreenHotkeyId);
            }

            _leaveHotkeyRegistered = false;
        }
    }

    private void DragWindow(object? sender, MouseEventArgs eventArgs)
    {
        if (eventArgs.Button != MouseButtons.Left || _immersive || WindowState == FormWindowState.Maximized)
        {
            return;
        }

        NativeMethods.ReleaseCapture();
        NativeMethods.SendMessage(Handle, NativeMethods.WmNcLButtonDown,
            (IntPtr)NativeMethods.HtCaption, IntPtr.Zero);
    }

    private static Button MakeButton(string text, bool primary, int width, int height)
    {
        var button = new Button
        {
            Text = text,
            Width = width,
            Height = height,
            FlatStyle = FlatStyle.Flat,
            UseVisualStyleBackColor = false,
            BackColor = primary ? AccentColor : CardColor,
            ForeColor = primary ? AccentTextColor : TextColor,
            Font = new Font("Segoe UI", 8.5f, FontStyle.Bold, GraphicsUnit.Point),
            Cursor = Cursors.Hand,
            TextAlign = ContentAlignment.MiddleCenter,
            Margin = new Padding(0),
            Padding = new Padding(7, 0, 7, 0)
        };
        button.FlatAppearance.BorderSize = primary ? 0 : 1;
        button.FlatAppearance.BorderColor = BorderColor;
        button.FlatAppearance.MouseOverBackColor = primary
            ? Color.FromArgb(107, 228, 206)
            : Color.FromArgb(34, 41, 54);
        button.FlatAppearance.MouseDownBackColor = primary
            ? Color.FromArgb(57, 187, 168)
            : Color.FromArgb(29, 36, 48);
        return button;
    }

    private static Button MakeSidebarButton(string text, bool selected)
    {
        var button = new Button
        {
            Text = text,
            Dock = DockStyle.Fill,
            FlatStyle = FlatStyle.Flat,
            UseVisualStyleBackColor = false,
            BackColor = selected ? Color.FromArgb(28, 49, 52) : SidebarColor,
            ForeColor = selected ? AccentColor : MutedColor,
            Font = new Font("Segoe UI", 9f, FontStyle.Bold, GraphicsUnit.Point),
            TextAlign = ContentAlignment.MiddleLeft,
            Cursor = Cursors.Default,
            Padding = new Padding(12, 0, 0, 0),
            Margin = new Padding(0, 1, 0, 0)
        };
        button.FlatAppearance.BorderSize = 0;
        button.FlatAppearance.MouseOverBackColor = selected ? Color.FromArgb(31, 56, 58) : SidebarColor;
        return button;
    }

    private static Button MakeChromeButton(string text, bool close = false)
    {
        var button = new Button
        {
            Text = text,
            Width = 40,
            Height = 34,
            FlatStyle = FlatStyle.Flat,
            UseVisualStyleBackColor = false,
            BackColor = Canvas,
            ForeColor = close ? MutedColor : TextColor,
            Font = new Font("Segoe UI", close ? 15f : 12f, FontStyle.Regular, GraphicsUnit.Point),
            Margin = Padding.Empty,
            Padding = Padding.Empty,
            Cursor = Cursors.Hand
        };
        button.FlatAppearance.BorderSize = 0;
        button.FlatAppearance.MouseOverBackColor = close ? Color.FromArgb(190, 55, 70) : Color.FromArgb(35, 42, 55);
        button.FlatAppearance.MouseDownBackColor = close ? Color.FromArgb(155, 42, 55) : Color.FromArgb(27, 34, 46);
        return button;
    }

    private static Label MakeLabel(string text, float fontSize, Color color, FontStyle style, bool autoSize)
    {
        return new Label
        {
            Text = text,
            AutoSize = autoSize,
            BackColor = Color.Transparent,
            ForeColor = color,
            Font = new Font("Segoe UI", fontSize, style, GraphicsUnit.Point),
            Margin = Padding.Empty
        };
    }
}
