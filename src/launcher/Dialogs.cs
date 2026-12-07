using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Mrdp.Store;

namespace Mrdp.Launcher
{
    internal static class Ui
    {
        // Rounded button matching the main window's painted buttons (radius 6, hover shade, optional border).
        public static RoundButton FlatBtn(string text, Color back, Color fore, bool border)
        {
            Color hover = back == Pal.Accent ? Pal.AccentH : back == Pal.White ? Pal.BtnH : back;
            return new RoundButton { Text = text, BaseBack = back, HoverBack = hover, ForeColor = fore, HasBorder = border, Font = Pal.BtnF, Height = 34, Cursor = Cursors.Hand };
        }

        public static Label Lab(string text, Font f, Color c, int x, int y, int w)
            => new Label { Text = text, Font = f, ForeColor = c, AutoSize = false, Location = new Point(x, y), Size = new Size(w, 22) };

        public static InputBox Edit(int x, int y, int w, bool password = false)
            => new InputBox(password) { Location = new Point(x, y), Size = new Size(w, 30) };

        // Rounded-rect path (float) for the custom controls.
        public static GraphicsPath RoundF(RectangleF r, float rad)
        {
            float d = rad * 2;
            var p = new GraphicsPath();
            p.AddArc(r.Left, r.Top, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        public static void StyleDialog(Form f, int w, int h, string title)
        {
            f.Text = title;
            f.FormBorderStyle = FormBorderStyle.FixedDialog;
            f.MaximizeBox = false;
            f.MinimizeBox = false;
            f.ShowInTaskbar = false;
            f.StartPosition = FormStartPosition.CenterParent;
            f.BackColor = Pal.White;
            f.Font = Pal.Body;
            // Dialogs are laid out in 96-dpi pixels and scaled to the monitor DPI by DpiDialog itself (via the
            // Win32 GetDpiForWindow). That works without an app.config — keeping mrdp a single portable exe —
            // because the PerMonitorV2 manifest makes GetDpiForWindow report the true DPI. AutoScale is left
            // off so it doesn't fight the manual scaling.
            f.AutoScaleMode = AutoScaleMode.None;
            f.ClientSize = new Size(w, h);
            if (Pal.AppIcon != null) f.Icon = Pal.AppIcon;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hWnd);

        // True per-monitor DPI scale (1.0 = 100%) for a control, straight from Win32 — correct under the
        // PerMonitorV2 manifest regardless of .NET's legacy DPI mode. Falls back to DeviceDpi before the
        // handle exists / on older OSes.
        public static float Scale(Control c)
        {
            try { if (c.IsHandleCreated) { uint d = GetDpiForWindow(c.Handle); if (d >= 48) return d / 96f; } }
            catch { }
            return c.DeviceDpi / 96f;
        }
    }

    // Base for the app's dialogs. Scales its 96-dpi layout to the monitor DPI by hand (Win32 GetDpiForWindow),
    // so it works without an app.config and mrdp stays a single portable exe. Only control bounds and the
    // client size are scaled — the point-size fonts already render larger at high DPI, so scaling them too
    // would double up. Applied in OnHandleCreated (before the dialog is shown, so centering uses the final
    // size) and re-checked in OnShown via a ratio, in case the DPI wasn't settled yet at handle creation.
    internal class DpiDialog : Form
    {
        private float _applied = 1f;
        private static int R(float v) => (int)Math.Round(v);
        private float TargetScale() => (Owner != null && Owner.IsHandleCreated) ? Ui.Scale(Owner) : Ui.Scale(this);

        private void ApplyDpi()
        {
            float target = TargetScale();
            if (Math.Abs(target - _applied) < 0.005f) return;
            float k = target / _applied;
            SuspendLayout();
            ClientSize = new Size(R(ClientSize.Width * k), R(ClientSize.Height * k));
            foreach (Control c in Controls)
                c.Bounds = new Rectangle(R(c.Left * k), R(c.Top * k), R(c.Width * k), R(c.Height * k));
            ResumeLayout(true);
            _applied = target;
            Recenter();
        }

        private void Recenter()
        {
            if (Owner != null && Owner.IsHandleCreated)
            {
                Rectangle o = Owner.Bounds;
                Location = new Point(o.Left + (o.Width - Width) / 2, o.Top + (o.Height - Height) / 2);
            }
            else
            {
                Rectangle a = Screen.FromHandle(Handle).WorkingArea;
                Location = new Point(a.Left + (a.Width - Width) / 2, a.Top + (a.Height - Height) / 2);
            }
        }

        protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); ApplyDpi(); }
        protected override void OnShown(EventArgs e) { base.OnShown(e); ApplyDpi(); }

        // A dialog left open while the session DPI/resolution changes under it (mrdp on a VPS, same session
        // reconnected from a different-scale client) must re-scale too. Raw WM_DPICHANGED — .NET FW 4.8
        // without an app.config high-DPI section never raises OnDpiChanged; fonts repaint at the new DC DPI
        // regardless, so a stale layout clips the grown text. ApplyDpi ratio-scales and no-ops when current.
        private const int WM_DISPLAYCHANGE = 0x007E;
        private const int WM_DPICHANGED = 0x02E0;

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if ((m.Msg == WM_DISPLAYCHANGE || m.Msg == WM_DPICHANGED) && IsHandleCreated) ApplyDpi();
        }
    }

    // Owner-drawn rounded button, same look as the main window's painted buttons.
    internal sealed class RoundButton : Button
    {
        public Color BaseBack { get; set; } = Color.White;
        public Color HoverBack { get; set; } = Color.White;
        public bool HasBorder { get; set; }
        private bool _hover;

        public RoundButton()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint
                   | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            FlatStyle = FlatStyle.Flat; FlatAppearance.BorderSize = 0;
            MouseEnter += (s, e) => { _hover = true; Invalidate(); };
            MouseLeave += (s, e) => { _hover = false; Invalidate(); };
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : BackColor);   // rounded corners blend with the dialog
            float rad = 6f * Ui.Scale(this);
            var rect = new RectangleF(0.5f, 0.5f, Width - 1, Height - 1);
            using (var path = Ui.RoundF(rect, rad))
            {
                using (var b = new SolidBrush(_hover ? HoverBack : BaseBack)) g.FillPath(b, path);
                if (HasBorder) using (var pen = new Pen(Pal.BtnBd, 1f)) g.DrawPath(pen, path);
            }
            TextRenderer.DrawText(g, Text, Font, ClientRectangle, ForeColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
    }

    // A borderless TextBox that paints its own gray placeholder whenever it's empty — INCLUDING while focused,
    // so the hint stays put until the user actually types (EM_SETCUEBANNER can vanish on focus/click).
    internal sealed class HintBox : TextBox
    {
        public string Placeholder { get; set; }

        public HintBox() { BorderStyle = BorderStyle.None; }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg == 0x000F && TextLength == 0 && !string.IsNullOrEmpty(Placeholder))   // WM_PAINT, empty
                using (var g = CreateGraphics())
                    TextRenderer.DrawText(g, Placeholder, Font, ClientRectangle, Pal.G999,
                        TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
        }
    }

    // Rounded, soft-bordered input: a borderless TextBox inset into a painted rounded panel. Focus tints the
    // border to the accent color. Matches the rounded look of the rest of the UI.
    internal sealed class InputBox : Panel
    {
        public readonly HintBox Box;

        // Placeholder hint. Painted by the inner HintBox while editable, or by this panel when Locked (the box
        // is hidden then). Shows whenever the field is empty and stays even while focused — until the user types.
        public string Placeholder { get { return Box.Placeholder; } set { Box.Placeholder = value; Invalidate(); } }

        private bool _locked;
        // Locked = inert: the inner TextBox is hidden so the field can't be clicked, focused or edited, while
        // the panel still shows the hint (or the current value, read-only) and a subdued background.
        public bool Locked
        {
            get { return _locked; }
            set { if (_locked == value) return; _locked = value; Box.Visible = !value; Invalidate(); }
        }

        public InputBox(bool password)
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint
                   | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Pal.White;
            Box = new HintBox { Font = Pal.Body, UseSystemPasswordChar = password, BackColor = Pal.White };
            Box.GotFocus += (s, e) => Invalidate();
            Box.LostFocus += (s, e) => Invalidate();
            Controls.Add(Box);
        }

        public override string Text { get { return Box.Text; } set { Box.Text = value; } }

        protected override void OnSizeChanged(EventArgs e)
        {
            base.OnSizeChanged(e);
            int pad = (int)Math.Round(10 * Ui.Scale(this));   // inset scales with DPI like the rounded border
            int h = Box.PreferredHeight;
            Box.SetBounds(pad, Math.Max(0, (Height - h) / 2), Math.Max(0, Width - pad * 2), h);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : BackColor);
            float rad = 6f * Ui.Scale(this);
            var rect = new RectangleF(0.5f, 0.5f, Width - 1, Height - 1);
            using (var path = Ui.RoundF(rect, rad))
            {
                Color fill = _locked ? Pal.Bg : Pal.White;                                  // subdued when inert
                Color border = _locked ? Pal.Border : (Box.Focused ? Pal.Accent : Pal.BtnBd);
                using (var b = new SolidBrush(fill)) g.FillPath(b, path);
                using (var pen = new Pen(border, 1f)) g.DrawPath(pen, path);
            }
            if (_locked)
            {
                // The TextBox is hidden, so paint the current value (read-only) or the gray placeholder hint.
                int pad = (int)Math.Round(10 * Ui.Scale(this));
                bool hasText = Box.Text.Length > 0;
                string shown = hasText ? Box.Text : (Placeholder ?? "");
                TextRenderer.DrawText(g, shown, Box.Font, new Rectangle(pad, 0, Width - pad * 2, Height),
                    hasText ? Pal.G555 : Pal.G999,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
            }
        }
    }

    // Theme-matching dropdown: a white rounded box with a soft border and a small chevron (instead of the
    // heavy gray system combo), with owner-drawn white list items + accent highlight. The closed box is
    // repainted over the system's after WM_PAINT so no gray button shows.
    internal sealed class FlatCombo : ComboBox
    {
        // Vertical padding added to Font.Height for the item/box height (DPI-scaled). The default matches
        // the 色彩 picker; a compact combo (e.g. 远端缩放) sets a smaller value before the handle exists.
        public int VPad = 8;

        public FlatCombo()
        {
            DropDownStyle = ComboBoxStyle.DropDownList;
            DrawMode = DrawMode.OwnerDrawFixed;
            FlatStyle = FlatStyle.Flat;
            BackColor = Pal.White;
            ForeColor = Pal.Dark;
            // Repaint the (buffered) closed box on the state changes that alter its look (focus / open / value).
            GotFocus += (s, e) => Invalidate();
            LostFocus += (s, e) => Invalidate();
            DropDown += (s, e) => Invalidate();
            DropDownClosed += (s, e) => Invalidate();
            SelectedIndexChanged += (s, e) => Invalidate();
            // Enabled is honoured by PaintClosed (grayed fill/border/text) — but only if we repaint on the
            // change, since WM_PAINT is fully owner-drawn and the system never redraws this control for us.
            EnabledChanged += (s, e) => Invalidate();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ItemHeight = Font.Height + (int)Math.Round(VPad * Ui.Scale(this));
        }

        protected override void OnDrawItem(DrawItemEventArgs e)
        {
            if (e.Index < 0) return;
            bool sel = (e.State & DrawItemState.Selected) != 0;
            using (var b = new SolidBrush(sel ? Pal.SelBg : Pal.White)) e.Graphics.FillRectangle(b, e.Bounds);
            int pad = (int)Math.Round(8 * Ui.Scale(this));
            var tr = new Rectangle(e.Bounds.Left + pad, e.Bounds.Top, e.Bounds.Width - pad, e.Bounds.Height);
            TextRenderer.DrawText(e.Graphics, Items[e.Index].ToString(), Font, tr, Pal.Dark,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        // Fully own WM_PAINT (never let the system draw its gray box first → no flash) and render to an
        // off-screen bitmap for a single clean blit. WM_ERASEBKGND is swallowed so there's no erase flicker.
        protected override void WndProc(ref Message m)
        {
            const int WM_PAINT = 0x000F, WM_ERASEBKGND = 0x0014;
            if (m.Msg == WM_ERASEBKGND) { m.Result = (IntPtr)1; return; }
            if (m.Msg == WM_PAINT)
            {
                PAINTSTRUCT ps;
                IntPtr hdc = BeginPaint(Handle, out ps);
                try
                {
                    // Double-buffer onto a SCREEN-COMPATIBLE DC (not a DIB Bitmap) so GDI ClearType text stays
                    // crisp — rendering text into a Bitmap loses subpixel AA and looks jagged when blitted.
                    using (var bg = BufferedGraphicsManager.Current.Allocate(hdc, ClientRectangle))
                    {
                        PaintClosed(bg.Graphics, Math.Max(1, Width), Math.Max(1, Height));
                        bg.Render(hdc);
                    }
                }
                finally { EndPaint(Handle, ref ps); }
                return;   // do NOT call base for WM_PAINT — the system's gray combo is never drawn
            }
            base.WndProc(ref m);
        }

        private void PaintClosed(Graphics g, int w, int h)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float s = Ui.Scale(this);
            using (var bg = new SolidBrush(Parent != null ? Parent.BackColor : Pal.White)) g.FillRectangle(bg, 0, 0, w, h);
            var rect = new RectangleF(0.5f, 0.5f, w - 1, h - 1);
            bool off = !Enabled;   // 灰掉：与 InputBox.Locked 的观感一致（浅底 + 浅边 + 灰字）
            using (var path = Ui.RoundF(rect, 6f * s))
            {
                using (var wb = new SolidBrush(off ? Pal.Bg : Pal.White)) g.FillPath(wb, path);
                Color bd = off ? Pal.Border : (DroppedDown || Focused ? Pal.Accent : Pal.BtnBd);
                using (var pen = new Pen(bd, 1f)) g.DrawPath(pen, path);
            }
            int pad = (int)Math.Round(8 * s), zone = (int)Math.Round(18 * s);
            string t = SelectedIndex >= 0 ? Items[SelectedIndex].ToString() : "";
            TextRenderer.DrawText(g, t, Font, new Rectangle(pad, 0, w - pad - zone, h), off ? Pal.G999 : Pal.Dark,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
            float cx = w - zone / 2f - 1, cy = h / 2f, a = 3.2f * s;
            using (var pen = new Pen(off ? Pal.G999 : Pal.G666, Math.Max(1.3f, 1.4f * s)))
            {
                pen.StartCap = pen.EndCap = LineCap.Round; pen.LineJoin = LineJoin.Round;
                g.DrawLines(pen, new[] { new PointF(cx - a, cy - a * 0.55f), new PointF(cx, cy + a * 0.6f), new PointF(cx + a, cy - a * 0.55f) });
            }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr BeginPaint(IntPtr hWnd, out PAINTSTRUCT lpPaint);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool EndPaint(IntPtr hWnd, ref PAINTSTRUCT lpPaint);
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct PAINTSTRUCT
        {
            public IntPtr hdc; public int fErase; public int rcLeft, rcTop, rcRight, rcBottom;
            public int fRestore; public int fIncUpdate;
            [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValArray, SizeConst = 32)]
            public byte[] rgbReserved;
        }
    }

    // Top-of-dialog tab strip (一般设置 / 安全设置 / 代理管理). One control — not a container — so DpiDialog's
    // top-level-children scaling covers it, and it renders itself at the monitor DPI via Ui.Scale.
    internal sealed class PageTabs : Control
    {
        private string[] _items = new string[0];
        private int _sel, _hot = -1;
        public event EventHandler SelectedIndexChanged;

        public PageTabs()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint
                   | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Font = Pal.BtnF;
            Cursor = Cursors.Hand;
        }

        public string[] Items
        {
            get { return _items; }
            set { _items = value ?? new string[0]; if (_sel >= _items.Length) _sel = 0; Invalidate(); }
        }

        public int SelectedIndex
        {
            get { return _sel; }
            set
            {
                int v = value < 0 ? 0 : (value >= _items.Length ? _items.Length - 1 : value);
                if (v == _sel) return;
                _sel = v; Invalidate();
                var h = SelectedIndexChanged; if (h != null) h(this, EventArgs.Empty);
            }
        }

        // Equal-width tabs — the three labels are all 4 CJK glyphs, and equal widths keep the underline on a
        // predictable grid at any DPI.
        private int TabW => _items.Length == 0 ? 0 : Width / _items.Length;

        private int HitTest(int x)
        {
            int w = TabW;
            if (w <= 0) return -1;
            int i = x / w;
            return i >= 0 && i < _items.Length ? i : -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int h = HitTest(e.X);
            if (h != _hot) { _hot = h; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hot != -1) { _hot = -1; Invalidate(); }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            int h = HitTest(e.X);
            if (h >= 0) SelectedIndex = h;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Pal.White);
            float s = Ui.Scale(this);
            int w = TabW, baseY = Height - 1;
            using (var pen = new Pen(Pal.Border, 1f)) g.DrawLine(pen, 0, baseY, Width, baseY);
            for (int i = 0; i < _items.Length; i++)
            {
                var r = new Rectangle(i * w, 0, w, Height - 1);
                bool sel = i == _sel;
                if (!sel && i == _hot)
                    using (var b = new SolidBrush(Pal.Bg)) g.FillRectangle(b, r);
                TextRenderer.DrawText(g, _items[i], Font, r, sel ? Pal.Accent : Pal.G666,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                if (sel)
                {
                    float th = Math.Max(2f, 2f * s);
                    using (var b = new SolidBrush(Pal.Accent))
                        g.FillRectangle(b, r.Left + w * 0.18f, baseY - th + 1, w * 0.64f, th);
                }
            }
        }
    }

    // Themed single-selection list (rounded white box, accent-tinted selected row). Written as a plain
    // owner-drawn Control rather than a styled ListBox so the look matches the rest of the dialogs and it
    // stays a single top-level child of the dialog — which is all DpiDialog rescales.
    internal sealed class FlatList : Control
    {
        private readonly System.Collections.Generic.List<string> _items = new System.Collections.Generic.List<string>();
        private int _sel = -1, _hot = -1, _top;
        public string EmptyText = "";
        public event EventHandler SelectedIndexChanged;
        public event EventHandler ItemActivated;   // double-click

        public FlatList()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint
                   | ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
            Font = Pal.Body;
            TabStop = true;
        }

        public int Count => _items.Count;

        public int SelectedIndex
        {
            get { return _sel; }
            set
            {
                int v = (value >= 0 && value < _items.Count) ? value : -1;
                if (v == _sel) return;
                _sel = v; EnsureVisible(); Invalidate();
                var h = SelectedIndexChanged; if (h != null) h(this, EventArgs.Empty);
            }
        }

        public void SetItems(System.Collections.Generic.IEnumerable<string> items)
        {
            _items.Clear();
            if (items != null) _items.AddRange(items);
            if (_sel >= _items.Count) _sel = _items.Count - 1;
            _top = 0; _hot = -1;
            Invalidate();
            var h = SelectedIndexChanged; if (h != null) h(this, EventArgs.Empty);
        }

        private int RowH => (int)Math.Round(30 * Ui.Scale(this));
        private int Pad => (int)Math.Round(4 * Ui.Scale(this));
        private int PageRows => Math.Max(1, (Height - Pad * 2) / RowH);
        private int MaxTop => Math.Max(0, _items.Count - PageRows);

        private void EnsureVisible()
        {
            if (_sel < 0) return;
            if (_sel < _top) _top = _sel;
            else if (_sel >= _top + PageRows) _top = _sel - PageRows + 1;
            _top = Math.Max(0, Math.Min(_top, MaxTop));
        }

        private int HitTest(int y)
        {
            if (y < Pad) return -1;
            int i = _top + (y - Pad) / RowH;
            return (i < _items.Count && i < _top + PageRows) ? i : -1;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int h = HitTest(e.Y);
            if (h != _hot) { _hot = h; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (_hot != -1) { _hot = -1; Invalidate(); }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            int i = HitTest(e.Y);
            if (i >= 0) SelectedIndex = i;
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            if (HitTest(e.Y) >= 0) { var h = ItemActivated; if (h != null) h(this, EventArgs.Empty); }
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            _top = Math.Max(0, Math.Min(MaxTop, _top - Math.Sign(e.Delta) * 2));
            Invalidate();
        }

        protected override bool IsInputKey(Keys k) => k == Keys.Up || k == Keys.Down || base.IsInputKey(k);

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            if (e.KeyCode == Keys.Up && _sel > 0) SelectedIndex = _sel - 1;
            else if (e.KeyCode == Keys.Down && _sel + 1 < _items.Count) SelectedIndex = _sel + 1;
        }

        protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
        protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Pal.White);
            float s = Ui.Scale(this);
            var rect = new RectangleF(0.5f, 0.5f, Width - 1, Height - 1);
            using (var path = Ui.RoundF(rect, 6f * s))
            {
                using (var b = new SolidBrush(Pal.White)) g.FillPath(b, path);
                using (var pen = new Pen(Focused ? Pal.Accent : Pal.BtnBd, 1f)) g.DrawPath(pen, path);
            }
            int pad = Pad, rowH = RowH, tx = (int)Math.Round(10 * s);
            if (_items.Count == 0)
            {
                TextRenderer.DrawText(g, EmptyText, Font, new Rectangle(tx, 0, Width - tx * 2, Height), Pal.G999,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
                return;
            }
            var saved = g.Clip;
            g.SetClip(new Rectangle(1, pad, Width - 2, Height - pad * 2));
            for (int i = _top; i < _items.Count && i < _top + PageRows; i++)
            {
                var r = new Rectangle(pad, pad + (i - _top) * rowH, Width - pad * 2, rowH);
                if (i == _sel) using (var b = new SolidBrush(Pal.SelBg)) g.FillRectangle(b, r);
                else if (i == _hot) using (var b = new SolidBrush(Pal.Bg)) g.FillRectangle(b, r);
                TextRenderer.DrawText(g, _items[i], Font,
                    new Rectangle(r.Left + tx, r.Top, r.Width - tx * 2, r.Height),
                    i == _sel ? Pal.Dark : Pal.G555,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.EndEllipsis);
            }
            g.Clip = saved;
        }
    }

    // Add / edit one proxy (设置 → 代理管理).
    internal sealed class ProxyEditForm : DpiDialog
    {
        private readonly InputBox _name, _host, _port, _user, _pass;
        private readonly ComboBox _kind;
        private readonly Label _err;
        private static readonly int[] KindValues = { ProxyRecord.KindSocks5, ProxyRecord.KindHttp };
        public ProxyRecord Result { get; private set; }

        public ProxyEditForm(ProxyRecord rec)
        {
            bool isAdd = rec.Id == 0;
            Ui.StyleDialog(this, 420, 336, isAdd ? "添加代理" : "编辑代理");
            int lx = 24, fw = 372, half = (fw - 12) / 2;

            Controls.Add(Ui.Lab(isAdd ? "添加代理" : "编辑代理", Pal.H1, Pal.Dark, lx, 18, fw));

            Controls.Add(Ui.Lab("名称", Pal.Small, Pal.G666, lx, 56, half));
            Controls.Add(Ui.Lab("类型", Pal.Small, Pal.G666, lx + half + 12, 56, half));
            _name = Ui.Edit(lx, 78, half); _name.Placeholder = "公司跳板"; Controls.Add(_name);
            _kind = new FlatCombo { Font = Pal.Body };
            _kind.Items.AddRange(new object[] { "SOCKS5", "HTTP" });
            _kind.SetBounds(lx + half + 12, 78, half, 28);
            Controls.Add(_kind);

            Controls.Add(Ui.Lab("地址", Pal.Small, Pal.G666, lx, 118, half));
            Controls.Add(Ui.Lab("端口", Pal.Small, Pal.G666, lx + half + 12, 118, half));
            _host = Ui.Edit(lx, 140, half); _host.Placeholder = "127.0.0.1"; Controls.Add(_host);
            _port = Ui.Edit(lx + half + 12, 140, half); _port.Placeholder = "1080"; Controls.Add(_port);

            Controls.Add(Ui.Lab("用户名（可选）", Pal.Small, Pal.G666, lx, 180, half));
            Controls.Add(Ui.Lab("密码（可选）", Pal.Small, Pal.G666, lx + half + 12, 180, half));
            _user = Ui.Edit(lx, 202, half); Controls.Add(_user);
            _pass = Ui.Edit(lx + half + 12, 202, half, true); Controls.Add(_pass);

            _err = Ui.Lab("", Pal.Small, Pal.Err, lx, 240, fw); Controls.Add(_err);

            var cancel = Ui.FlatBtn("取消", Pal.White, Pal.G555, true);
            cancel.SetBounds(ClientSize.Width - 24 - 96 - 8 - 80, ClientSize.Height - 24 - 34, 80, 34);
            cancel.Click += (s, e) => { DialogResult = DialogResult.Cancel; Close(); };
            var ok = Ui.FlatBtn(isAdd ? "添加" : "保存", Pal.Accent, Pal.White, false);
            ok.SetBounds(ClientSize.Width - 24 - 96, ClientSize.Height - 24 - 34, 96, 34);
            ok.Click += (s, e) => OnSave();
            Controls.Add(cancel); Controls.Add(ok);
            AcceptButton = ok; CancelButton = cancel;

            _name.Text = rec.Name;
            int ki = Array.IndexOf(KindValues, rec.Kind); if (ki < 0) ki = 0;
            _kind.SelectedIndex = ki;
            _host.Text = rec.Host;
            _port.Text = rec.Port > 0 ? rec.Port.ToString() : "";
            _user.Text = rec.Username;
            _pass.Text = rec.Password;

            Result = rec.Clone();
        }

        private void OnSave()
        {
            string host = (_host.Text ?? "").Trim();
            if (host.Length == 0) { _err.Text = "请填写代理地址"; return; }
            int port;
            string ptxt = (_port.Text ?? "").Trim();
            if (ptxt.Length == 0) port = _kind.SelectedIndex == 1 ? 8080 : 1080;   // 未填端口 → 按类型取常用值
            else if (!int.TryParse(ptxt, out port) || port < 1 || port > 65535) { _err.Text = "端口必须是 1-65535"; return; }

            Result.Name = (_name.Text ?? "").Trim();
            Result.Kind = KindValues[_kind.SelectedIndex];
            Result.Host = host;
            Result.Port = port;
            Result.Username = _user.Text;
            Result.Password = _pass.Text;
            DialogResult = DialogResult.OK;
            Close();
        }
    }

    // Add / edit a connection. Includes the "主机/域" field that packs domain + host as `domain\host`.
    internal sealed class EditForm : DpiDialog
    {
        private readonly InputBox _name, _host, _user, _pass, _precmd;
        private readonly CheckBox _pre, _clip, _proxyOn;
        private readonly ComboBox _dpiMode, _winMode, _proxy;
        private readonly long[] _proxyIds;   // picker index -> proxies.id (empty when none are configured)
        private readonly Label _err;
        private readonly ComboBox _depth;
        private bool _depthTouched;   // false until the user actually changes the picker
        private static readonly int[] DepthValues = { 32, 24, 16 };
        // 连接边框 picker order → stored WindowMode value.
        private static readonly int[] WinModeValues =
        {
            ConnectionRecord.WinModeDefault, ConnectionRecord.WinModeMaximized, ConnectionRecord.WinModeBorderless
        };
        public ConnectionRecord Result { get; private set; }

        public EditForm(ConnectionRecord rec, Db db)
        {
            bool isAdd = rec.Id == 0;
            // Layout: title, then label-above-field rows with placeholder hints, a port note,
            // 用户/密码 side by side, then the two option checkboxes, buttons bottom-right.
            Ui.StyleDialog(this, 480, 476, isAdd ? "添加连接" : "编辑连接");
            int lx = 24, fw = 432;

            Controls.Add(Ui.Lab(isAdd ? "添加连接" : "编辑连接", Pal.H1, Pal.Dark, lx, 18, fw));

            Controls.Add(Ui.Lab("名称", Pal.Small, Pal.G666, lx, 56, 200));
            _name = Ui.Edit(lx, 78, fw); _name.Placeholder = "请输入主机名称"; Controls.Add(_name);

            Controls.Add(Ui.Lab("主机 / 域", Pal.Small, Pal.G666, lx, 114, 200));
            _host = Ui.Edit(lx, 136, fw); _host.Placeholder = "192.168.0.3:3389 或 域\\主机:端口"; Controls.Add(_host);
            Controls.Add(Ui.Lab("端口可选，省略默认 3389", Pal.Small, Pal.G999, lx, 168, fw));

            int half = (fw - 12) / 2;
            Controls.Add(Ui.Lab("用户", Pal.Small, Pal.G666, lx, 198, half));
            Controls.Add(Ui.Lab("密码", Pal.Small, Pal.G666, lx + half + 12, 198, half));
            _user = Ui.Edit(lx, 220, half); _user.Placeholder = "Administrator"; Controls.Add(_user);
            _pass = Ui.Edit(lx + half + 12, 220, half, true); Controls.Add(_pass);

            // 连接边框 — how the session window opens. Index maps through WinModeValues (the stored constants
            // are ordered 默认 / 无边框全屏 / 全屏 for DB compatibility, the picker reads better mildest-first).
            // Small font + tight VPad keep the combo (whose real height = ItemHeight + chrome, not the
            // SetBounds height) about as tall as a checkbox's text, centered on its row.
            Controls.Add(Ui.Lab("连接边框:", Pal.Body, Pal.G555, lx, 264, 68));
            _winMode = new FlatCombo { Font = Pal.Small, VPad = 3 };
            _winMode.Items.AddRange(new object[] { "默认", "全屏", "无边框全屏" });
            _winMode.SetBounds(lx + 68, 260, half - 68, 24);
            Controls.Add(_winMode);
            // 远端缩放 — index == DpiMode consts: 0 自适应 (remote told the local scale: crisp + same size),
            // 1 自动拉伸 (remote stays 100%, whole session DPI-virtualized and stretched: same size, blurry).
            // DpiMode100Native (2, remote-100% pixel-perfect but smaller) still works via --dpimode 2 but is
            // deliberately NOT offered here — one more option confused more than it helped.
            Controls.Add(Ui.Lab("远端缩放:", Pal.Body, Pal.G555, lx + half + 12, 264, 68));
            _dpiMode = new FlatCombo { Font = Pal.Small, VPad = 3 };
            _dpiMode.Items.AddRange(new object[] { "自适应（推荐）", "自动拉伸" });
            _dpiMode.SetBounds(lx + half + 12 + 68, 260, half - 68, 24);
            Controls.Add(_dpiMode);
            _pre = new CheckBox { Text = "连接前执行命令", Font = Pal.Body, ForeColor = Pal.G555, Location = new Point(lx, 288), AutoSize = true };
            Controls.Add(_pre);
            // Same row as 连接前执行命令, left-aligned with the 密码 field above. Off = clipboard shared
            // (default); on = clipboard redirection disabled, so nothing can be copy-pasted between remote
            // and local.
            _clip = new CheckBox { Text = "禁止复制粘贴到本地", Font = Pal.Body, ForeColor = Pal.G555, Location = new Point(lx + half + 12, 288), AutoSize = true };
            Controls.Add(_clip);
            _precmd = Ui.Edit(lx, 310, fw); _precmd.Placeholder = @"如:net use Z: \\server\share /user:foo bar"; Controls.Add(_precmd);

            // 启用代理 + 代理选择框 —— 同一行（不换行），未勾选时选择框 Enabled=false，FlatCombo 会画成灰色。
            var proxies = db != null ? db.ListProxies() : new System.Collections.Generic.List<ProxyRecord>();
            _proxyIds = new long[proxies.Count];
            _proxyOn = new CheckBox { Text = "启用代理", Font = Pal.Body, ForeColor = Pal.G555, Location = new Point(lx, 354), AutoSize = true };
            Controls.Add(_proxyOn);
            _proxy = new FlatCombo { Font = Pal.Small, VPad = 4 };
            _proxy.SetBounds(lx + 88, 350, fw - 88, 26);
            for (int i = 0; i < proxies.Count; i++) { _proxyIds[i] = proxies[i].Id; _proxy.Items.Add(proxies[i].Display); }
            if (proxies.Count == 0)
            {
                // Nothing to pick yet — keep the row visible (so the feature is discoverable) but inert.
                _proxy.Items.Add("未配置代理，请先在「设置 → 代理管理」中添加");
                _proxy.SelectedIndex = 0;
                _proxyOn.Enabled = false;
            }
            Controls.Add(_proxy);

            _err = Ui.Lab("", Pal.Small, Pal.Err, lx, 390, fw); Controls.Add(_err);

            var cancel = Ui.FlatBtn("取消", Pal.White, Pal.G555, true);
            cancel.SetBounds(ClientSize.Width - 24 - 96 - 8 - 80, ClientSize.Height - 24 - 34, 80, 34);
            cancel.Click += (s, e) => { DialogResult = DialogResult.Cancel; Close(); };
            var ok = Ui.FlatBtn(isAdd ? "添加" : "保存", Pal.Accent, Pal.White, false);
            ok.SetBounds(ClientSize.Width - 24 - 96, ClientSize.Height - 24 - 34, 96, 34);
            ok.Click += (s, e) => OnSave();
            Controls.Add(cancel); Controls.Add(ok);
            AcceptButton = ok; CancelButton = cancel;

            // "色彩：" label + a bordered color-depth picker at the far left of the button row, hint after it.
            int rowY = ClientSize.Height - 24 - 34;
            Controls.Add(Ui.Lab("色彩:", Pal.Body, Pal.G555, lx, rowY + 8, 44));
            // Custom flat dropdown matching the white/rounded theme (no heavy gray system button).
            _depth = new FlatCombo { Font = Pal.Body };
            _depth.Items.AddRange(new object[] { "32 位", "24 位", "16 位" });
            _depth.SetBounds(lx + 44, rowY + 4, 74, 26);
            Controls.Add(_depth);
            Controls.Add(Ui.Lab("位色越低越省流量", Pal.Small, Pal.G999, lx + 44 + 74 + 8, rowY + 8, 118));

            // prefill
            _name.Text = rec.Name;
            _host.Text = JoinHostDomain(rec.Host, rec.Domain);
            _user.Text = rec.Username;
            _pass.Text = rec.Password;
            int wi = Array.IndexOf(WinModeValues, rec.WindowMode); if (wi < 0) wi = 0;
            _winMode.SelectedIndex = wi;
            _clip.Checked = rec.DisableClipboard;
            // Mode 2 (100% 清晰) isn't in the picker — a record carrying it shows (and saves back) 自适应.
            _dpiMode.SelectedIndex = rec.DpiMode == ConnectionRecord.DpiMode100Stretch ? 1 : 0;
            _pre.Checked = rec.PrecmdEnabled;
            _precmd.Text = rec.Precmd;
            // Unchecked → Locked: the field is inert (can't be clicked / focused / edited) but still shows the
            // gray hint painted by the panel. Checking it makes the field editable and focuses it.
            _precmd.Locked = !rec.PrecmdEnabled;
            _pre.CheckedChanged += (s, e) =>
            {
                _precmd.Locked = !_pre.Checked;
                if (_pre.Checked) _precmd.Box.Focus();
            };
            // 代理：选中记录里存的那个；它已被删除（或从未选过）则回退到第一个并关掉开关。
            if (_proxyIds.Length > 0)
            {
                int pi = Array.IndexOf(_proxyIds, rec.ProxyId);
                _proxy.SelectedIndex = pi >= 0 ? pi : 0;
                _proxyOn.Checked = rec.ProxyEnabled && pi >= 0;
            }
            _proxy.Enabled = _proxyOn.Checked;
            _proxyOn.CheckedChanged += (s, e) => _proxy.Enabled = _proxyOn.Checked;
            // The picker only offers 32/24/16. A record carrying an off-list depth (e.g. an 8/15-bit value
            // already present in an existing database) shows the nearest fallback but its value is preserved
            // on save unless the user actively changes the picker — so editing such a row doesn't silently
            // downgrade it to 32.
            int di = Array.IndexOf(DepthValues, rec.ColorDepth); if (di < 0) di = 0;
            _depth.SelectedIndex = di;
            _depth.SelectedIndexChanged += (s, e) => _depthTouched = true;   // wired AFTER the initial set

            Result = rec.Clone();
        }

        private static string JoinHostDomain(string host, string domain)
            => string.IsNullOrEmpty(domain) ? host : domain + "\\" + host;

        private static void SplitHostDomain(string s, out string host, out string domain)
        {
            s = s ?? "";
            int bs = s.IndexOf('\\');
            if (bs < 0) { host = s.Trim(); domain = ""; }
            else { domain = s.Substring(0, bs).Trim(); host = s.Substring(bs + 1).Trim(); }
        }

        // If no port was typed, default to :3389 so the saved host is explicit. Leaves an existing port alone,
        // and doesn't touch a bare IPv6 (multiple colons, no brackets — that one defaults to 3389 at connect).
        private static string WithDefaultPort(string host)
        {
            string h = (host ?? "").Trim();
            if (h.Length == 0) return h;
            if (h.StartsWith("["))   // [ipv6] or [ipv6]:port
            {
                int rb = h.IndexOf(']');
                return (rb > 0 && h.IndexOf(':', rb) > rb) ? h : h + ":3389";
            }
            return h.IndexOf(':') < 0 ? h + ":3389" : h;   // no colon → hostname/IPv4 without a port
        }

        // Reject a typed port that isn't 1-65535. Finds the port the same way SessionArgs.SplitHostPort does
        // ("[ipv6]:port", or exactly one ':'); without this a typo like host:33890O or host:99999 is saved
        // as-is and the session silently connects to 3389 instead.
        private static bool PortValid(string host)
        {
            string h = (host ?? "").Trim(), p = null;
            if (h.StartsWith("["))
            {
                int rb = h.IndexOf(']');
                int c = rb > 0 ? h.IndexOf(':', rb) : -1;
                if (c > 0) p = h.Substring(c + 1);
            }
            else
            {
                int idx = h.LastIndexOf(':');
                if (idx >= 0 && h.IndexOf(':') == idx) p = h.Substring(idx + 1);
            }
            if (p == null) return true;   // no port typed (or a bare IPv6) → default 3389
            int port;
            return int.TryParse(p.Trim(), out port) && port >= 1 && port <= 65535;
        }

        private void OnSave()
        {
            string host, domain;
            SplitHostDomain(_host.Text, out host, out domain);
            if (string.IsNullOrEmpty(_name.Text.Trim()) || string.IsNullOrEmpty(host))
            {
                _err.Text = "请填写名称和主机";
                return;
            }
            if (!PortValid(host)) { _err.Text = "端口必须是 1-65535"; return; }
            Result.Name = _name.Text.Trim();
            Result.Host = WithDefaultPort(host);   // no port typed → store host:3389
            Result.Domain = domain;
            Result.Username = _user.Text;
            Result.Password = _pass.Text;
            Result.WindowMode = WinModeValues[_winMode.SelectedIndex];
            Result.DisableClipboard = _clip.Checked;
            Result.DpiMode = _dpiMode.SelectedIndex;
            Result.PrecmdEnabled = _pre.Checked;
            Result.Precmd = _precmd.Text;
            Result.ProxyEnabled = _proxyOn.Checked && _proxyIds.Length > 0;
            Result.ProxyId = (_proxyIds.Length > 0 && _proxy.SelectedIndex >= 0) ? _proxyIds[_proxy.SelectedIndex] : 0;
            if (_depthTouched) Result.ColorDepth = DepthValues[_depth.SelectedIndex];   // else keep original (off-list ok)
            DialogResult = DialogResult.OK;
            Close();
        }
    }

    // 设置 —— 顶部三个分页：一般设置（日志）/ 安全设置（启动密码）/ 代理管理（代理列表 + 全局默认代理）。
    // Every page's controls are direct children of the form and are switched by Visible, NOT nested in a
    // container Panel: DpiDialog only rescales its own top-level children, so anything inside a panel would
    // keep its 96-dpi layout on a high-DPI monitor.
    internal sealed class SettingsForm : DpiDialog
    {
        private const int PageGeneral = 0, PageSecurity = 1, PageProxy = 2;

        private readonly Db _db;
        private readonly PageTabs _tabs;
        private readonly System.Collections.Generic.List<Control>[] _pages =
        {
            new System.Collections.Generic.List<Control>(),
            new System.Collections.Generic.List<Control>(),
            new System.Collections.Generic.List<Control>()
        };

        private readonly CheckBox _enable;      // 安全设置
        private readonly InputBox _cur, _new, _confirm;
        private readonly CheckBox _log;         // 一般设置
        private readonly FlatList _proxyList;   // 代理管理
        private readonly CheckBox _globalOn;
        private readonly ComboBox _globalPick;
        private readonly Label _globalHint;
        private readonly RoundButton _pEdit, _pDel;
        private System.Collections.Generic.List<ProxyRecord> _proxies;
        private readonly Label _err;

        public SettingsForm(Db db)
        {
            _db = db;
            Ui.StyleDialog(this, 480, 470, "设置");
            bool set = db.LaunchPasswordEnabled();
            int lx = 24, fw = 432;

            _tabs = new PageTabs { Items = new[] { "一般设置", "安全设置", "代理管理" } };
            _tabs.SetBounds(16, 12, 448, 34);
            _tabs.SelectedIndexChanged += (s, e) => ShowPage(_tabs.SelectedIndex);
            Controls.Add(_tabs);

            // ── 一般设置 ────────────────────────────────────────────────────────
            _log = new CheckBox { Text = "启用日志", Font = Pal.Body, ForeColor = Pal.G555, Location = new Point(lx, 78), AutoSize = true, Checked = db.LoggingEnabled() };
            Add(PageGeneral, _log);
            Add(PageGeneral, Ui.Lab("记录运行日志到 mrdp.log，仅排查问题时开启。", Pal.Small, Pal.G999, lx, 104, fw));

            // ── 安全设置 ────────────────────────────────────────────────────────
            Add(PageSecurity, Ui.Lab("启用后每次打开需输入密码，连接信息用该密码加密；忘记将无法恢复。",
                Pal.Small, Pal.G999, lx, 70, fw));
            _enable = new CheckBox { Text = "启用启动密码", Font = Pal.Body, ForeColor = Pal.G555, Location = new Point(lx, 102), AutoSize = true, Checked = set };
            Add(PageSecurity, _enable);

            int y = 146, flx = 130, ffw = 326;
            Add(PageSecurity, Ui.Lab("当前密码", Pal.Small, Pal.G666, lx, y + 3, 100)); _cur = Ui.Edit(flx, y, ffw, true); Add(PageSecurity, _cur); y += 40;
            Add(PageSecurity, Ui.Lab("新密码", Pal.Small, Pal.G666, lx, y + 3, 100)); _new = Ui.Edit(flx, y, ffw, true); Add(PageSecurity, _new); y += 40;
            Add(PageSecurity, Ui.Lab("确认新密码", Pal.Small, Pal.G666, lx, y + 3, 100)); _confirm = Ui.Edit(flx, y, ffw, true); Add(PageSecurity, _confirm);

            _cur.Enabled = set; _new.Enabled = set; _confirm.Enabled = set;
            _enable.CheckedChanged += (s, e) => { _new.Enabled = _enable.Checked; _confirm.Enabled = _enable.Checked; };

            // ── 代理管理 ────────────────────────────────────────────────────────
            Add(PageProxy, Ui.Lab("代理列表", Pal.Small, Pal.G666, lx, 72, 200));
            var pAdd = Ui.FlatBtn("添加代理", Pal.Accent, Pal.White, false);
            pAdd.SetBounds(lx + fw - 92, 66, 92, 28); pAdd.Font = Pal.Body;
            pAdd.Click += (s, e) => OnProxyAdd();
            Add(PageProxy, pAdd);

            _proxyList = new FlatList { EmptyText = "还没有代理，点右上角「添加代理」" };
            _proxyList.SetBounds(lx, 98, fw, 132);
            _proxyList.ItemActivated += (s, e) => OnProxyEdit();
            _proxyList.SelectedIndexChanged += (s, e) => SyncProxyButtons();
            Add(PageProxy, _proxyList);

            _pEdit = Ui.FlatBtn("编辑", Pal.White, Pal.G555, true);
            _pEdit.SetBounds(lx, 238, 72, 28); _pEdit.Font = Pal.Body;
            _pEdit.Click += (s, e) => OnProxyEdit();
            Add(PageProxy, _pEdit);
            _pDel = Ui.FlatBtn("删除", Pal.White, Pal.G555, true);
            _pDel.SetBounds(lx + 80, 238, 72, 28); _pDel.Font = Pal.Body;
            _pDel.Click += (s, e) => OnProxyDelete();
            Add(PageProxy, _pDel);

            _globalOn = new CheckBox { Text = "使用全局默认代理", Font = Pal.Body, ForeColor = Pal.G555, Location = new Point(lx, 286), AutoSize = true };
            Add(PageProxy, _globalOn);
            _globalHint = Ui.Lab("勾选后，连接自己没有指定代理时走这里选的代理。", Pal.Small, Pal.G999, lx, 310, fw);
            Add(PageProxy, _globalHint);
            _globalPick = new FlatCombo { Font = Pal.Body };
            _globalPick.SetBounds(lx, 334, fw, 28);
            Add(PageProxy, _globalPick);

            _globalOn.Checked = db.GlobalProxyEnabled();
            // 勾选后才显示可选的代理列表（未勾选时整个选择框隐藏）。
            _globalOn.CheckedChanged += (s, e) => SyncGlobalPick();
            ReloadProxies();

            // ── 公共：错误行 + 底部按钮 ─────────────────────────────────────────
            _err = Ui.Lab("", Pal.Small, Pal.Err, lx, ClientSize.Height - 80, fw); Controls.Add(_err);

            var close = Ui.FlatBtn("关闭", Pal.White, Pal.G555, true);
            close.SetBounds(ClientSize.Width - 24 - 96 - 8 - 80, ClientSize.Height - 24 - 34, 80, 34);
            close.Click += (s, e) => { DialogResult = DialogResult.Cancel; Close(); };
            var save = Ui.FlatBtn("保存", Pal.Accent, Pal.White, false);
            save.SetBounds(ClientSize.Width - 24 - 96, ClientSize.Height - 24 - 34, 96, 34);
            save.Click += (s, e) => OnSave();
            Controls.Add(close); Controls.Add(save);
            AcceptButton = save; CancelButton = close;

            ShowPage(PageGeneral);
        }

        private void Add(int page, Control c) { _pages[page].Add(c); Controls.Add(c); }

        private void ShowPage(int page)
        {
            _err.Text = "";
            for (int i = 0; i < _pages.Length; i++)
                foreach (Control c in _pages[i]) c.Visible = (i == page);
            if (page == PageProxy) SyncGlobalPick();   // the picker's visibility also depends on the checkbox
        }

        // ── 代理管理 ────────────────────────────────────────────────────────────
        private void ReloadProxies()
        {
            _proxies = _db.ListProxies();
            long globalId = _db.GlobalProxyId();

            var labels = new System.Collections.Generic.List<string>();
            foreach (var p in _proxies) labels.Add(p.Display);
            int keep = _proxyList.SelectedIndex;
            _proxyList.SetItems(labels);
            if (_proxies.Count > 0) _proxyList.SelectedIndex = Math.Min(Math.Max(keep, 0), _proxies.Count - 1);

            _globalPick.Items.Clear();
            foreach (var p in _proxies) _globalPick.Items.Add(p.Display);
            if (_proxies.Count > 0)
            {
                int gi = _proxies.FindIndex(p => p.Id == globalId);
                _globalPick.SelectedIndex = gi >= 0 ? gi : 0;
            }
            _globalOn.Enabled = _proxies.Count > 0;
            if (_proxies.Count == 0) _globalOn.Checked = false;
            SyncProxyButtons();
            SyncGlobalPick();
        }

        private void SyncProxyButtons()
        {
            bool any = _proxyList.SelectedIndex >= 0 && _proxies != null && _proxies.Count > 0;
            _pEdit.Enabled = any; _pDel.Enabled = any;
            _pEdit.ForeColor = _pDel.ForeColor = any ? Pal.G555 : Pal.G999;
        }

        private void SyncGlobalPick()
        {
            bool show = _globalOn.Checked && _proxies != null && _proxies.Count > 0;
            _globalPick.Visible = show && _tabs.SelectedIndex == PageProxy;
            _globalHint.Visible = _tabs.SelectedIndex == PageProxy;
        }

        private void OnProxyAdd()
        {
            using (var f = new ProxyEditForm(new ProxyRecord()))
                if (f.ShowDialog(this) == DialogResult.OK)
                {
                    if (_db.InsertProxy(f.Result) <= 0) { _err.Text = "保存代理失败"; return; }
                    _proxyList.SelectedIndex = -1;
                    ReloadProxies();
                    if (_proxies.Count > 0) _proxyList.SelectedIndex = _proxies.Count - 1;
                }
        }

        private void OnProxyEdit()
        {
            int i = _proxyList.SelectedIndex;
            if (_proxies == null || i < 0 || i >= _proxies.Count) return;
            using (var f = new ProxyEditForm(_proxies[i]))
                if (f.ShowDialog(this) == DialogResult.OK)
                {
                    if (!_db.UpdateProxy(f.Result)) { _err.Text = "保存代理失败"; return; }
                    ReloadProxies();
                }
        }

        private void OnProxyDelete()
        {
            int i = _proxyList.SelectedIndex;
            if (_proxies == null || i < 0 || i >= _proxies.Count) return;
            var p = _proxies[i];
            if (MessageBox.Show(this, "确定要删除代理 “" + p.Display + "” 吗？\n引用它的连接会退回不使用代理。",
                    "确认删除", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
            // Was this the proxy the 全局默认代理 picker is pointing at? ReloadProxies falls the picker back to
            // the first remaining proxy; with the box still ticked, 保存 would then silently route every
            // proxy-less connection through a proxy the user never chose. Untick it instead.
            bool wasGlobalPick = _globalOn.Checked && _globalPick.SelectedIndex == i;
            if (!_db.RemoveProxy(p.Id)) { _err.Text = "删除代理失败"; return; }
            _proxyList.SelectedIndex = -1;
            ReloadProxies();
            if (wasGlobalPick) _globalOn.Checked = false;
        }

        private void Fail(string m) { _err.Text = m; }

        private void OnSave()
        {
            // The logging toggle and the global-proxy choice are independent of the launch-password flow —
            // persist them first so they stick even if the password validation below bails out.
            _db.SetLoggingEnabled(_log.Checked);
            Mrdp.Log.Enabled = _log.Checked;
            bool gOn = _globalOn.Checked && _proxies != null && _proxies.Count > 0 && _globalPick.SelectedIndex >= 0;
            _db.SetGlobalProxy(gOn, gOn ? _proxies[_globalPick.SelectedIndex].Id : 0);

            bool set = _db.LaunchPasswordEnabled();
            bool on = _enable.Checked;
            string cur = _cur.Text, npw = _new.Text, cfm = _confirm.Text, e;
            if (!set && on)
            {
                if (npw.Length == 0) { _tabs.SelectedIndex = PageSecurity; Fail("请输入新密码"); return; }
                if (npw != cfm) { _tabs.SelectedIndex = PageSecurity; Fail("两次密码不一致"); return; }
                if (!_db.SetLaunchPassword(npw, out e)) { _tabs.SelectedIndex = PageSecurity; Fail(e); return; }
                // Success with a non-null err = the password is set but the residue VACUUM failed — warn,
                // then fall through and close normally (the enabled state is real and must not be rolled back).
                if (e != null) MessageBox.Show(this, e, "mrdp", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            else if (set && !on)
            {
                if (!_db.Unlock(cur)) { _tabs.SelectedIndex = PageSecurity; Fail("当前密码错误"); return; }
                if (!_db.DisableLaunchPassword(out e)) { _tabs.SelectedIndex = PageSecurity; Fail(e); return; }
            }
            else if (set && on && npw.Length > 0)
            {
                // Only verify 当前密码 when the password is actually being CHANGED. Demanding it on every
                // 保存 made the other pages unusable: flipping 启用日志 or picking a 全局默认代理 on a
                // password-protected DB failed with "当前密码错误" on a tab the user never opened — while
                // those settings had already been written above, so the dialog's error contradicted the
                // state on disk. Nothing typed in the password fields now means nothing happens here.
                if (npw != cfm) { _tabs.SelectedIndex = PageSecurity; Fail("两次密码不一致"); return; }
                if (!_db.Unlock(cur)) { _tabs.SelectedIndex = PageSecurity; Fail("当前密码错误"); return; }
                if (!_db.ChangeLaunchPassword(npw, out e)) { _tabs.SelectedIndex = PageSecurity; Fail(e); return; }
            }
            DialogResult = DialogResult.OK;
            Close();
        }
    }

    // Startup gate shown when the DB has a launch password set.
    internal sealed class UnlockForm : DpiDialog
    {
        private readonly Db _db;
        private readonly InputBox _pw;
        private readonly Label _err;

        public UnlockForm(Db db)
        {
            _db = db;
            Ui.StyleDialog(this, 360, 200, "启动密码");
            StartPosition = FormStartPosition.CenterScreen;   // shown at startup with no parent → center on screen
            // Title bar: keep only the close button (StyleDialog already disables maximize/minimize).
            // Closing without unlocking returns Cancel → Program exits (see Program.cs), the desired behavior.
            ControlBox = true;
            Controls.Add(Ui.Lab("请输入启动密码", Pal.NameF, Pal.Dark, 24, 24, 312));
            _pw = Ui.Edit(24, 64, 312, true); Controls.Add(_pw);
            _err = Ui.Lab("", Pal.Small, Pal.Err, 24, 98, 312); Controls.Add(_err);

            var ok = Ui.FlatBtn("解锁", Pal.Accent, Pal.White, false);
            ok.SetBounds(24, ClientSize.Height - 24 - 34, ClientSize.Width - 48, 34);
            ok.Click += (s, e) => OnUnlock();
            Controls.Add(ok);
            AcceptButton = ok;
        }

        private void OnUnlock()
        {
            if (_db.Unlock(_pw.Text)) { DialogResult = DialogResult.OK; Close(); }
            else { _err.Text = "密码错误"; _pw.Box.SelectAll(); _pw.Box.Focus(); }
        }
    }

    // Connect-time credential prompt, shown when a saved connection has no stored user or password.
    // The entered values are used for that one session only and never written back to the database.
    internal sealed class CredPromptForm : DpiDialog
    {
        private readonly InputBox _user, _pass;
        public string Username { get { return _user.Text; } }
        public string Password { get { return _pass.Text; } }

        public CredPromptForm(string connName, string user, string pass)
        {
            Ui.StyleDialog(this, 400, 236, "输入登录凭据");
            int lx = 24, fw = 352;

            Controls.Add(Ui.Lab("连接：" + (string.IsNullOrEmpty(connName) ? "(未命名)" : connName), Pal.NameF, Pal.Dark, lx, 18, fw));
            Controls.Add(Ui.Lab("用户", Pal.Small, Pal.G666, lx, 54, fw));
            _user = Ui.Edit(lx, 76, fw); Controls.Add(_user);
            Controls.Add(Ui.Lab("密码", Pal.Small, Pal.G666, lx, 116, fw));
            _pass = Ui.Edit(lx, 138, fw, true); Controls.Add(_pass);

            _user.Text = user; _pass.Text = pass;

            var cancel = Ui.FlatBtn("取消", Pal.White, Pal.G555, true);
            cancel.SetBounds(ClientSize.Width - 24 - 96 - 8 - 80, ClientSize.Height - 24 - 34, 80, 34);
            cancel.Click += (s, e) => { DialogResult = DialogResult.Cancel; Close(); };
            var ok = Ui.FlatBtn("连接", Pal.Accent, Pal.White, false);
            ok.SetBounds(ClientSize.Width - 24 - 96, ClientSize.Height - 24 - 34, 96, 34);
            ok.Click += (s, e) => { DialogResult = DialogResult.OK; Close(); };
            Controls.Add(cancel); Controls.Add(ok);
            AcceptButton = ok; CancelButton = cancel;
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (string.IsNullOrEmpty(_user.Text)) _user.Box.Focus(); else _pass.Box.Focus();
        }
    }
}
