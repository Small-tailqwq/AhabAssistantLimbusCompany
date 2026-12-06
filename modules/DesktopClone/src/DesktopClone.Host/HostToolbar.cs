using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace DesktopClone.Host
{
    /// <summary>窗口顶部工具栏：声音与输入两个状态开关。</summary>
    internal sealed class HostToolbar : Panel
    {
        private const int LogicalHeight = 48;
        private const int LogicalGutter = 16;
        private const int LogicalSpacing = 8;
        private const string SoundOnGlyph = "";
        private const string SoundOffGlyph = "";
        private const string InputOnGlyph = "";
        private const string InputOffGlyph = "";
        private readonly HostToggleButton _muteButton;
        private readonly HostToggleButton _inputButton;
        private readonly FocusSink _focusSink;

        internal event EventHandler MuteClicked;
        internal event EventHandler InputClicked;

        internal HostToolbar()
        {
            // 设置尺寸会同步触发 OnLayout，按钮必须先创建。
            _muteButton = new HostToggleButton("声音", SoundOnGlyph, SoundOffGlyph);
            _inputButton = new HostToggleButton("输入", InputOnGlyph, InputOffGlyph);
            _focusSink = new FocusSink();
            Dock = DockStyle.Top;
            BackColor = HostPalette.SurfaceWindow;
            Height = LogicalToDeviceUnits(LogicalHeight);
            _muteButton.Click += delegate { MuteClicked?.Invoke(this, EventArgs.Empty); };
            _inputButton.Click += delegate { InputClicked?.Invoke(this, EventArgs.Empty); };
            Controls.Add(_focusSink);
            Controls.Add(_muteButton);
            Controls.Add(_inputButton);
        }

        /// <summary>实际生效的静音状态。</summary>
        internal bool Muted
        {
            set { _muteButton.Restricted = value; }
        }

        /// <summary>实际生效的输入阻止状态。</summary>
        internal bool InputBlocked
        {
            set { _inputButton.Restricted = value; }
        }

        /// <summary>
        /// 阻止输入时把焦点交给不处理按键的承载控件：RDP 控件收不到键盘，
        /// 也不会因为焦点停在开关上而被一次空格解除阻止。
        /// </summary>
        internal void TakeFocus()
        {
            if (_focusSink.CanFocus)
            {
                _focusSink.Focus();
            }
        }

        protected override void OnLayout(LayoutEventArgs eventArgs)
        {
            base.OnLayout(eventArgs);
            int right = ClientSize.Width - LogicalToDeviceUnits(LogicalGutter);
            foreach (HostToggleButton button in new[] { _inputButton, _muteButton })
            {
                button.Size = button.PreferredButtonSize();
                button.Location = new Point(
                    right - button.Width,
                    (ClientSize.Height - button.Height) / 2);
                right = button.Left - LogicalToDeviceUnits(LogicalSpacing);
            }
        }

        protected override void OnDpiChangedAfterParent(EventArgs eventArgs)
        {
            base.OnDpiChangedAfterParent(eventArgs);
            Height = LogicalToDeviceUnits(LogicalHeight);
            PerformLayout();
        }

        protected override void OnPaint(PaintEventArgs eventArgs)
        {
            base.OnPaint(eventArgs);
            using (Pen pen = new Pen(HostPalette.BorderSubtle))
            {
                eventArgs.Graphics.DrawLine(pen, 0, Height - 1, Width, Height - 1);
            }
        }

        /// <summary>可获得焦点、不绘制、不响应按键的 1 像素控件。</summary>
        private sealed class FocusSink : Control
        {
            internal FocusSink()
            {
                SetStyle(ControlStyles.Selectable, true);
                TabStop = false;
                Size = new Size(1, 1);
                Location = Point.Empty;
                AccessibleRole = AccessibleRole.None;
            }
        }
    }

    /// <summary>
    /// 自绘的状态开关：固定名词加图标，表达当前状态而不是下一步动作。被关掉的状态
    /// （静音、阻止输入）用警示色实心填充；主色只用于键盘焦点的独立外环。
    /// </summary>
    internal sealed class HostToggleButton : Control
    {
        private const int LogicalButtonHeight = 30;
        private const int LogicalPadding = 12;
        private const int LogicalIconSpacing = 6;
        private const int LogicalRadius = 6;
        private const int LogicalFocusRing = 2;
        private const int LogicalFocusGap = 1;
        private const int HoverOverlayAlpha = 15;
        private const int PressedOverlayAlpha = 31;
        private const TextFormatFlags ContentFlags =
            TextFormatFlags.NoPadding
            | TextFormatFlags.Left
            | TextFormatFlags.VerticalCenter
            | TextFormatFlags.SingleLine;
        private readonly string _normalGlyph;
        private readonly string _restrictedGlyph;
        private bool _restricted;
        private bool _hovered;
        private bool _pressed;
        private bool _spaceDown;

        internal HostToggleButton(string label, string normalGlyph, string restrictedGlyph)
        {
            _normalGlyph = normalGlyph;
            _restrictedGlyph = restrictedGlyph;
            SetStyle(
                ControlStyles.AllPaintingInWmPaint
                | ControlStyles.OptimizedDoubleBuffer
                | ControlStyles.ResizeRedraw
                | ControlStyles.UserPaint
                | ControlStyles.Selectable,
                true);
            BackColor = HostPalette.SurfaceWindow;
            ForeColor = HostPalette.TextPrimary;
            Font = HostPalette.BodyFont;
            Cursor = Cursors.Hand;
            TabStop = true;
            Text = label;
            AccessibleName = label;
            AccessibleRole = AccessibleRole.CheckButton;
        }

        /// <summary>功能被关掉（静音、阻止输入）时为 true。</summary>
        internal bool Restricted
        {
            get { return _restricted; }
            set
            {
                if (_restricted == value)
                {
                    return;
                }
                _restricted = value;
                AccessibilityNotifyClients(AccessibleEvents.StateChange, -1);
                Invalidate();
            }
        }

        private int RingInset
        {
            get { return LogicalToDeviceUnits(LogicalFocusRing + LogicalFocusGap); }
        }

        internal Size PreferredButtonSize()
        {
            int textWidth = TextRenderer.MeasureText(Text, Font, Size.Empty, ContentFlags).Width;
            int iconWidth = IconWidth();
            int contentWidth = textWidth
                + (iconWidth > 0 ? iconWidth + LogicalToDeviceUnits(LogicalIconSpacing) : 0);
            int inset = RingInset;
            return new Size(
                contentWidth + 2 * LogicalToDeviceUnits(LogicalPadding) + 2 * inset,
                LogicalToDeviceUnits(LogicalButtonHeight) + 2 * inset);
        }

        private int IconWidth()
        {
            Font iconFont = HostPalette.IconFont;
            if (iconFont == null)
            {
                return 0;
            }
            return Math.Max(
                TextRenderer.MeasureText(_normalGlyph, iconFont, Size.Empty, ContentFlags).Width,
                TextRenderer.MeasureText(_restrictedGlyph, iconFont, Size.Empty, ContentFlags).Width);
        }

        protected override AccessibleObject CreateAccessibilityInstance()
        {
            return new ToggleAccessibleObject(this);
        }

        protected override void OnMouseEnter(EventArgs eventArgs)
        {
            base.OnMouseEnter(eventArgs);
            _hovered = true;
            Invalidate();
        }

        protected override void OnMouseLeave(EventArgs eventArgs)
        {
            base.OnMouseLeave(eventArgs);
            _hovered = false;
            Invalidate();
        }

        protected override void OnMouseDown(MouseEventArgs eventArgs)
        {
            base.OnMouseDown(eventArgs);
            if (eventArgs.Button == MouseButtons.Left)
            {
                _pressed = true;
                Invalidate();
            }
        }

        protected override void OnMouseUp(MouseEventArgs eventArgs)
        {
            base.OnMouseUp(eventArgs);
            _pressed = false;
            Invalidate();
        }

        // 与标准 Button 一致：只有在本控件上按下并松开空格才触发；自动重复的
        // KeyDown 只记一次按下，Enter 不处理。焦点在按住空格期间移过来时，
        // 松开产生的 KeyUp 没有配对的按下，会被忽略。
        protected override void OnKeyDown(KeyEventArgs eventArgs)
        {
            base.OnKeyDown(eventArgs);
            if (eventArgs.KeyCode == Keys.Space)
            {
                if (!_spaceDown)
                {
                    _spaceDown = true;
                    _pressed = true;
                    Invalidate();
                }
                eventArgs.Handled = true;
            }
        }

        protected override void OnKeyUp(KeyEventArgs eventArgs)
        {
            base.OnKeyUp(eventArgs);
            if (eventArgs.KeyCode == Keys.Space && _spaceDown)
            {
                _spaceDown = false;
                _pressed = false;
                Invalidate();
                eventArgs.Handled = true;
                OnClick(EventArgs.Empty);
            }
        }

        protected override void OnGotFocus(EventArgs eventArgs)
        {
            base.OnGotFocus(eventArgs);
            Invalidate();
        }

        protected override void OnLostFocus(EventArgs eventArgs)
        {
            base.OnLostFocus(eventArgs);
            _spaceDown = false;
            _pressed = false;
            Invalidate();
        }

        protected override void OnChangeUICues(UICuesEventArgs eventArgs)
        {
            base.OnChangeUICues(eventArgs);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs eventArgs)
        {
            Graphics graphics = eventArgs.Graphics;
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.Clear(BackColor);
            int inset = RingInset;
            int radius = LogicalToDeviceUnits(LogicalRadius);
            Rectangle body = new Rectangle(
                inset,
                inset,
                Width - 1 - 2 * inset,
                Height - 1 - 2 * inset);
            Color fill = _restricted ? HostPalette.DangerSubtle : HostPalette.SurfaceCard;
            Color border = _restricted ? HostPalette.DangerBorder : HostPalette.BorderDefault;
            Color content = _restricted ? HostPalette.DangerText : HostPalette.TextPrimary;
            using (GraphicsPath path = RoundedRectangle(body, radius))
            {
                using (SolidBrush brush = new SolidBrush(fill))
                {
                    graphics.FillPath(brush, path);
                }
                if (_pressed || _hovered)
                {
                    int alpha = _pressed ? PressedOverlayAlpha : HoverOverlayAlpha;
                    using (SolidBrush overlay = new SolidBrush(Color.FromArgb(alpha, Color.White)))
                    {
                        graphics.FillPath(overlay, path);
                    }
                }
                using (Pen pen = new Pen(border))
                {
                    graphics.DrawPath(pen, path);
                }
            }

            if (Focused && ShowFocusCues)
            {
                float ringWidth = LogicalToDeviceUnits(LogicalFocusRing);
                float half = ringWidth / 2f;
                RectangleF ring = new RectangleF(
                    half,
                    half,
                    Width - 1 - ringWidth,
                    Height - 1 - ringWidth);
                using (GraphicsPath path = RoundedRectangle(ring, radius + inset - half))
                using (Pen pen = new Pen(HostPalette.Accent, ringWidth))
                {
                    graphics.DrawPath(pen, path);
                }
            }

            DrawContent(graphics, body, content);
        }

        private void DrawContent(Graphics graphics, Rectangle body, Color color)
        {
            Font iconFont = HostPalette.IconFont;
            int iconWidth = IconWidth();
            int spacing = iconWidth > 0 ? LogicalToDeviceUnits(LogicalIconSpacing) : 0;
            int textWidth = TextRenderer.MeasureText(graphics, Text, Font, Size.Empty, ContentFlags).Width;
            int left = body.Left + (body.Width - (iconWidth + spacing + textWidth)) / 2;
            if (iconWidth > 0)
            {
                TextRenderer.DrawText(
                    graphics,
                    _restricted ? _restrictedGlyph : _normalGlyph,
                    iconFont,
                    new Rectangle(left, body.Top, iconWidth, body.Height),
                    color,
                    ContentFlags);
            }
            TextRenderer.DrawText(
                graphics,
                Text,
                Font,
                new Rectangle(left + iconWidth + spacing, body.Top, textWidth + 1, body.Height),
                color,
                ContentFlags);
        }

        private static GraphicsPath RoundedRectangle(RectangleF bounds, float radius)
        {
            float diameter = radius * 2;
            GraphicsPath path = new GraphicsPath();
            path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
            path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
            path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
            path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
            path.CloseFigure();
            return path;
        }

        /// <summary>功能开启（未被关掉）时报告为已选中。</summary>
        private sealed class ToggleAccessibleObject : ControlAccessibleObject
        {
            private readonly HostToggleButton _owner;

            internal ToggleAccessibleObject(HostToggleButton owner) : base(owner)
            {
                _owner = owner;
            }

            public override AccessibleStates State
            {
                get
                {
                    AccessibleStates state = base.State;
                    if (!_owner._restricted)
                    {
                        state |= AccessibleStates.Checked;
                    }
                    return state;
                }
            }

            public override void DoDefaultAction()
            {
                _owner.OnClick(EventArgs.Empty);
            }
        }
    }
}
