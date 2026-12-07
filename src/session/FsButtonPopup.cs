using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Mrdp.Session
{
    // The borderless-fullscreen toggle, implemented as a real "4th caption button". It's an independent
    // no-activate popup (so the remote surface can't cover it) that SessionForm positions exactly to the
    // left of the system minimize button (via WM_GETTITLEBARINFOEX) and sizes to match. Two looks:
    //   · windowed   → caption-style button: white bg blends into the title bar, dark "expand" brackets,
    //                  hover/press highlight like the system min/max/close. tip "切换无边框全屏".
    //   · fullscreen → a small dark pill with a ▼ at the top-right of the screen. tip "退出全屏".
    internal sealed class FsButtonPopup : Form
    {
        private readonly SessionForm _owner;
        private readonly ToolTip _tip;
        private bool _hover, _pressed;
        public bool IsFullscreen { get; private set; }

        // Horizontal-drag state (fullscreen ▼ only): press-and-drag slides the button left/right; a press
        // that doesn't move past the threshold is treated as a click (toggle), not a drag.
        private bool _dragging;
        private int _dragStartMouseX, _dragStartMouseY, _dragStartLeft, _dragStartTop, _pressTick;
        private const int ClickMaxMs = 400;   // a press longer than this (with no movement) is a hold, not a click
        private int _dockEdge = -1;   // which edge it's parked on (from SessionForm): 0=top, 1=right, -1=auto/top

        // SessionForm tells us the docked edge so the triangle can point the right way (down on top, left on right).
        public void SetDockEdge(int edge) { if (_dockEdge != edge) { _dockEdge = edge; Invalidate(); } }

        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int WS_EX_TOOLWINDOW = 0x00000080;

        public FsButtonPopup(SessionForm owner)
        {
            _owner = owner;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            // NOT TopMost: an owned window floats above its owner but yields to other apps — so no manual
            // show/hide on activation is needed (that hack was what broke the toggle before).
            Owner = owner;
            DoubleBuffered = true;
            // BackColor stays White so the window's background brush is white: when the popup is resized (e.g.
            // restoring from maximized, where the caption-button slot grows), the newly-exposed strip is white —
            // never a black frame — before OnPaint runs.
            //
            // We do NOT set TransparencyKey here. A layered / color-keyed window can escape Windows Night Light's
            // color transform, so a magenta-keyed popup stays cool-white while the title bar around it is tinted
            // yellow → a visible color patch on the toggle button. So in WINDOWED mode the button is a plain
            // (non-layered) window that gets night-light tinted exactly like the caption it sits in. The magenta
            // key is enabled only in FULLSCREEN mode (set in ApplyState), where the popup must show just the ▼.
            BackColor = Color.White;

            _tip = new ToolTip { InitialDelay = 350, ShowAlways = true };
            SetTip(false);

            MouseEnter += (s, e) => { _hover = true; Invalidate(); };
            // Keep _pressed across MouseLeave: a captured fullscreen drag moves the pointer off this tiny pill.
            MouseLeave += (s, e) => { _hover = false; Invalidate(); };
            MouseDown += OnButtonMouseDown;
            MouseMove += OnButtonMouseMove;
            MouseUp += OnButtonMouseUp;
            // No Click handler on purpose: the toggle-vs-drag decision is made entirely in MouseUp from the
            // actual movement + press duration, so a hold or a drag can never slip through as a click.
        }

        private void OnButtonMouseDown(object s, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            _pressed = true;
            _dragging = false;
            _pressTick = Environment.TickCount;
            _dragStartMouseX = Control.MousePosition.X; _dragStartMouseY = Control.MousePosition.Y;
            _dragStartLeft = Left; _dragStartTop = Top;
            if (IsFullscreen) Capture = true;   // keep getting MouseMove/Up as the pointer leaves this tiny pill
            Invalidate();
        }

        private void OnButtonMouseMove(object s, MouseEventArgs e)
        {
            if (!_pressed || !IsFullscreen) return;
            int dx = Control.MousePosition.X - _dragStartMouseX;
            int dy = Control.MousePosition.Y - _dragStartMouseY;
            int thr = (int)(3 * Dpi());
            if (!_dragging && Math.Abs(dx) < thr && Math.Abs(dy) < thr) return;   // hasn't moved enough yet
            _dragging = true;
            // Free 2-D drag across the whole monitor; on release SessionForm snaps to the nearest edge (top/right).
            Rectangle scr = Screen.FromHandle(Handle).Bounds;
            int nl = Math.Max(scr.Left, Math.Min(_dragStartLeft + dx, scr.Right - Width));
            int nt = Math.Max(scr.Top, Math.Min(_dragStartTop + dy, scr.Bottom - Height));
            if (nl != Left || nt != Top) Location = new Point(nl, nt);
        }

        private void OnButtonMouseUp(object s, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) { Invalidate(); return; }
            bool wasPressed = _pressed;
            bool wasDragging = _dragging;
            _pressed = false; _dragging = false;
            if (Capture) Capture = false;
            Invalidate();
            if (!wasPressed) return;   // the press didn't start on this button

            int thr = (int)(3 * Dpi());
            int dx = Control.MousePosition.X - _dragStartMouseX;
            int dy = Control.MousePosition.Y - _dragStartMouseY;
            bool moved = wasDragging || Math.Abs(dx) > thr || Math.Abs(dy) > thr;
            int heldMs = unchecked(Environment.TickCount - _pressTick);

            if (IsFullscreen)
            {
                if (moved)
                {
                    // Press-and-drag → snap to the nearest edge (top/right) at the drop point. NEVER exit fullscreen.
                    Rectangle scr = Screen.FromHandle(Handle).Bounds;
                    int nl = Math.Max(scr.Left, Math.Min(_dragStartLeft + dx, scr.Right - Width));
                    int nt = Math.Max(scr.Top, Math.Min(_dragStartTop + dy, scr.Bottom - Height));
                    _owner.SetFullscreenButtonPos(nl, nt);
                }
                else if (heldMs <= ClickMaxMs)
                {
                    _owner.ToggleFullscreenExternal();   // only a quick, motionless click exits fullscreen
                }
                // else: press-and-hold (no movement, long press) → do nothing, stay in fullscreen.
            }
            else
            {
                _owner.ToggleFullscreenExternal();   // windowed caption button: a click enters fullscreen
            }
        }

        public float Dpi() { using (var g = CreateGraphics()) return g.DpiX / 96f; }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr GetDC(IntPtr hWnd);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
        [System.Runtime.InteropServices.DllImport("gdi32.dll")]
        private static extern uint GetPixel(IntPtr hdc, int x, int y);

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct POINT { public int X, Y; }
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool LogicalToPhysicalPointForPerMonitorDPI(IntPtr hwnd, ref POINT pt);

        // Read the real caption pixel a couple of px to the LEFT of this button (the empty title-bar strip
        // between the window title and the system minimize button) — the exact colour we must blend into.
        // It already reflects the active/inactive caption state and the theme. It does NOT include Night
        // Light (that's applied after composition, on scan-out), so painting this colour and letting Night
        // Light tint our button and the real caption equally keeps them matched. Falls back to white if the
        // screen DC or the pixel read fails.
        private Color SampleCaptionColor(float f)
        {
            IntPtr dc = GetDC(IntPtr.Zero);
            if (dc == IntPtr.Zero) return Color.White;
            try
            {
                int sx = Left - Math.Max(2, (int)(2 * f));
                int sy = Top + Height / 2;
                // Left/Top are LOGICAL screen coords, but GetPixel on the screen DC reads PHYSICAL pixels —
                // even in a DPI-unaware process (自动拉伸 mode: whole session process virtualized, coords are
                // 96-DPI virtual). Sampling with raw coords there lands up-left of the real caption pixel by
                // the DPI factor and paints the button whatever colour happens to be at that spot. Convert
                // via the OWNER's hwnd (the sample point sits on its caption, 2px outside this popup);
                // identity under PerMonitorV2, so one path serves all 远端缩放 modes. Win 8.1+ API — if it's
                // missing or fails, fall back to the raw coords (correct for non-virtualized processes).
                try
                {
                    var pt = new POINT { X = sx, Y = sy };
                    if (LogicalToPhysicalPointForPerMonitorDPI(_owner.Handle, ref pt)) { sx = pt.X; sy = pt.Y; }
                }
                catch { }
                uint p = GetPixel(dc, sx, sy);
                if (p == 0xFFFFFFFF) return Color.White;   // CLR_INVALID
                return Color.FromArgb((int)(p & 0xFF), (int)((p >> 8) & 0xFF), (int)((p >> 16) & 0xFF));
            }
            finally { ReleaseDC(IntPtr.Zero, dc); }
        }

        // hover/press shading: blend the caption base toward black on a light bar, toward white on a dark one
        // (amount ≈ the alpha of the system button's translucent overlay: ~0.10 hover, ~0.20 press).
        private static Color Shade(Color c, double lum, double amount)
        {
            int t = lum > 128 ? 0 : 255;
            int r = (int)(c.R + (t - c.R) * amount);
            int gg = (int)(c.G + (t - c.G) * amount);
            int b = (int)(c.B + (t - c.B) * amount);
            return Color.FromArgb(r, gg, b);
        }

        // Switch glyph/tooltip; SessionForm sets Size + Location per mode in RepositionFsButton.
        public void ApplyState(bool fullscreen)
        {
            IsFullscreen = fullscreen;
            // Layered (magenta color key) only in fullscreen, where we need just the ▼ to show. In windowed mode
            // a non-layered window (TransparencyKey = Empty) so Night Light tints it like the title bar — no patch.
            Color wantKey = fullscreen ? Color.Magenta : Color.Empty;
            if (TransparencyKey != wantKey) TransparencyKey = wantKey;
            SetTip(fullscreen);
            Invalidate();
        }

        // Tooltip = "<远程名称>-退出无边框全屏" (or "…-切换无边框全屏" when windowed), so the floating
        // toggle always says which session it belongs to. Name comes from the owner window's title.
        private void SetTip(bool fullscreen)
        {
            string name = _owner != null ? _owner.Text : "";
            string prefix = string.IsNullOrEmpty(name) ? "" : name + "-";
            _tip.SetToolTip(this, prefix + (fullscreen ? "退出无边框全屏" : "切换无边框全屏"));
        }

        protected override bool ShowWithoutActivation => true;   // never steal focus from the session
        protected override CreateParams CreateParams
        {
            get { var cp = base.CreateParams; cp.ExStyle |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW; return cp; }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.None;   // GDI-style crisp edges
            var c = ClientRectangle;
            int cx = c.Left + c.Width / 2, cy = c.Top + c.Height / 2;
            float f = Dpi();

            if (!IsFullscreen)
            {
                // Caption button: blend into the title bar; hover/press shades like the system buttons.
                // Instead of a hard-coded white we SAMPLE the real caption pixel just to our left, so the
                // button matches the live title-bar colour — including the active↔inactive grey shift and any
                // accent/coloured-title-bar theme, which a fixed white never could (that grey-vs-white seam on
                // an inactive window was the visible "色差"). hover/press then shade that base in the same
                // direction the system buttons do (darken on a light caption, lighten on a dark one).
                Color baseBg = SampleCaptionColor(f);
                double lum = 0.299 * baseBg.R + 0.587 * baseBg.G + 0.114 * baseBg.B;
                Color bg = _pressed ? Shade(baseBg, lum, 0.20)
                         : _hover ? Shade(baseBg, lum, 0.10)
                         : baseBg;
                g.Clear(bg);
                // 4-corner "expand" brackets sized to match the system maximize □ exactly: 10px footprint
                // (9px span + 1px pen). The owner sizes us to span the visible caption, so the glyph centres
                // on the system glyph row with just a 1px upward nudge. arm 3 keeps clear corner brackets.
                int iw = (int)(9 * f), ih = (int)(9 * f), arm = (int)(3 * f);
                int x0 = cx - iw / 2, y0 = cy - ih / 2 - (int)(1 * f), x1 = x0 + iw, y1 = y0 + ih;
                // Glyph follows the caption brightness too (black on a light bar, white on a dark one) so it
                // reads like the system min/max glyphs instead of a black smudge on a dark title bar.
                using (var pen = new Pen(lum > 128 ? Color.Black : Color.White, 1f))
                {
                    g.DrawLines(pen, new[] { new Point(x0 + arm, y0), new Point(x0, y0), new Point(x0, y0 + arm) });
                    g.DrawLines(pen, new[] { new Point(x1 - arm, y0), new Point(x1, y0), new Point(x1, y0 + arm) });
                    g.DrawLines(pen, new[] { new Point(x0, y1 - arm), new Point(x0, y1), new Point(x0 + arm, y1) });
                    g.DrawLines(pen, new[] { new Point(x1, y1 - arm), new Point(x1, y1), new Point(x1 - arm, y1) });
                }
            }
            else
            {
                // Fullscreen: transparent (magenta key) → only a white triangle shows. Bigger than before; it
                // points DOWN when parked on the top edge and LEFT when parked on the right edge.
                g.Clear(Color.Magenta);
                using (var b = new SolidBrush(Color.White))
                {
                    if (_dockEdge == 1)   // right edge → point LEFT (◀)
                    {
                        int tw = (int)(10 * f), th = (int)(20 * f);
                        int rx = cx + tw / 2, lx = rx - tw, ty = cy - th / 2, by = ty + th;
                        g.FillPolygon(b, new[] { new Point(rx, ty), new Point(rx, by), new Point(lx, cy) });
                    }
                    else                  // top edge (or auto) → point DOWN (▼)
                    {
                        int tw = (int)(20 * f), th = (int)(10 * f);
                        int lx = cx - tw / 2, rx = lx + tw, ty = cy - th / 2, by = ty + th;
                        g.FillPolygon(b, new[] { new Point(lx, ty), new Point(rx, ty), new Point(cx, by) });
                    }
                }
            }
        }
    }
}
