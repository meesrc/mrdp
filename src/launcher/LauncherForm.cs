using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Text;
using System.Windows.Forms;
using Mrdp.Session;
using Mrdp.Store;

namespace Mrdp.Launcher
{
    // The connection manager — a custom-drawn card list (palette, layout, header, button bar and status
    // line). Double-click a row or hit 连接 to spawn a session child.
    public sealed class LauncherForm : Form
    {
        private enum Hit { None, Settings, Add, Edit, Delete, Connect, Card }

        private struct CardHit { public Rectangle R; public long Id; }

        private readonly Db _db;
        private List<ConnectionRecord> _conns = new List<ConnectionRecord>();
        private long _selectedId;
        private Hit _hover = Hit.None;
        private long _hoverCard = -1;
        private float _scale = 1f;

        // Vertical scroll of the card list. _scrollY is the physical-pixel offset; _maxScroll is its clamp
        // (0 when every card fits). The list shows all connections now — overflow scrolls instead of being
        // dropped. Wheel scrolls; the thumb on the right can also be dragged.
        private int _scrollY;
        private int _maxScroll;

        // cached per-paint layout reused by hit testing
        private Rectangle _rSettings, _rAdd, _rEdit, _rDelete, _rConnect, _rList;
        private Rectangle _rTrack, _rThumb;   // scrollbar track + thumb (empty when nothing to scroll)
        private bool _draggingThumb;
        private int _dragGrabDy;              // pointer offset inside the thumb when the drag began
        private readonly List<CardHit> _cards = new List<CardHit>();

        public LauncherForm(Db db)
        {
            _db = db;
            Text = "远程管理";
            if (Pal.AppIcon != null) Icon = Pal.AppIcon;
            BackColor = Pal.Bg;
            Font = Pal.Body;
            // Fixed-size, non-resizable window → no maximize button and no double-click-to-maximize.
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            // Size + position are applied in OnHandleCreated, once the per-monitor DPI is known (the manifest
            // is PerMonitorV2, so Windows won't scale us — we must size for the DPI ourselves).
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;   // the owner-drawn UI is scaled by hand via S()
            DoubleBuffered = true;
            ResizeRedraw = true;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
            Reload();
        }

        private int S(int v) => (int)Math.Round(v * _scale);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hWnd);

        // The true per-monitor DPI straight from Win32 — works because the manifest makes us PerMonitorV2,
        // so it's correct even if .NET's DeviceDpi lags. Falls back to DeviceDpi on the (older) OSes without it.
        private float CurrentScale()
        {
            try { uint d = GetDpiForWindow(Handle); if (d >= 48) return d / 96f; } catch { }
            return DeviceDpi / 96f;
        }

        // Fixed-size logic, made DPI-correct: target ~40%×60% of the monitor's usable area, clamped to
        // a sane 560–720 × 400–540 in *logical* (96-dpi) pixels, then multiplied by the per-monitor DPI scale
        // so the window comes out the right *physical* size. Without this the PerMonitorV2 window is tiny on a
        // 150%/175% display (and its hand-scaled contents overflow it).
        private enum Place { Center, KeepClamped, At }

        // place: Center = first show; KeepClamped = stay where the user put the window, only pulled back
        // inside the work area if it no longer fits (resolution change); At = top-left given by `at` (the
        // rect Windows suggests in WM_DPICHANGED — it keeps the window under the cursor during a drag).
        private void ApplyWindowSize(Place place = Place.Center, Point at = default(Point))
        {
            // For At, pick the monitor from the suggested position: mid-drag the window is straddling two
            // monitors and Screen.FromHandle could still report the one it is leaving.
            var scr = place == Place.At ? Screen.FromRectangle(new Rectangle(at, Size)) : Screen.FromHandle(Handle);
            var wa = scr.WorkingArea;                                // physical px (PerMonitorV2)
            float lw = wa.Width / _scale, lh = wa.Height / _scale;   // back to logical (96-dpi) units
            int w = (int)Math.Round(Clamp((float)Math.Round(lw * 0.4f), 560f, 720f) * _scale);
            int h = (int)Math.Round(Clamp((float)Math.Round(lh * 0.6f), 400f, 540f) * _scale);
            w = Math.Min(w, wa.Width); h = Math.Min(h, wa.Height);   // never exceed the monitor
            ClientSize = new Size(w, h);
            if (place == Place.At)
                Location = at;
            else if (place == Place.KeepClamped)
                Location = new Point(Math.Max(wa.Left, Math.Min(Left, wa.Right - Width)),
                                     Math.Max(wa.Top, Math.Min(Top, wa.Bottom - Height)));
            else
                Location = new Point(wa.Left + (wa.Width - Width) / 2, wa.Top + (wa.Height - Height) / 2);
        }

        private static float Clamp(float v, float lo, float hi) => v < lo ? lo : (v > hi ? hi : v);

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            _scale = CurrentScale();
            ApplyWindowSize();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            // Re-apply once the window is on its real monitor — the handle may have been created at the system
            // DPI before being placed, so this guarantees the final size matches the actual display scale.
            float s = CurrentScale();
            if (s != _scale || ClientSize.Width < 100) { _scale = s; ApplyWindowSize(); Invalidate(); }
        }

        // WM_DISPLAYCHANGE: the desktop resolution changed. WM_DPICHANGED: the window's DPI changed. The
        // common case for BOTH here: mrdp runs on a VPS and is viewed through RDP; reconnecting the same
        // session from a different client (e.g. a 27" 2K desktop at 125%, then a 16" 2.8K laptop at 150%)
        // changes the session's resolution and/or scale. They can arrive in either order and either alone,
        // so each one re-fits (RefitToDisplay is idempotent). WM_DPICHANGED must be handled RAW here:
        // without an app.config high-DPI section (deliberately absent — single portable exe) .NET FW 4.8
        // WinForms never raises Form.OnDpiChanged, while the point-size fonts already paint at the new DC
        // DPI — stale layout + grown text is exactly the "文字被裁" bug on cross-device reconnects.
        private const int WM_DISPLAYCHANGE = 0x007E;
        private const int WM_DPICHANGED = 0x02E0;

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (!IsHandleCreated) return;
            if (m.Msg == WM_DPICHANGED)
            {
                // Take the new DPI from wParam and the position from the rect Windows suggests in lParam.
                // Re-centering here (the old behaviour) made the window jump to the middle of the new
                // monitor the moment it was dragged across a different-scale boundary — out from under the
                // cursor, and possibly straight back across the boundary on the next mouse move.
                int dpi = unchecked((int)(long)m.WParam) & 0xFFFF;
                _scale = dpi >= 48 ? dpi / 96f : CurrentScale();
                Point at = Location;
                try
                {
                    var rc = (RECT)System.Runtime.InteropServices.Marshal.PtrToStructure(m.LParam, typeof(RECT));
                    at = new Point(rc.Left, rc.Top);
                }
                catch { }
                ApplyWindowSize(Place.At, at);
                Invalidate();
            }
            else if (m.Msg == WM_DISPLAYCHANGE) RefitToDisplay();
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        // Re-read the current per-monitor DPI and re-fit the window to the (possibly new) working area.
        // The window stays where the user put it; it is only pulled back in if it no longer fits.
        private void RefitToDisplay()
        {
            _scale = CurrentScale();
            ApplyWindowSize(Place.KeepClamped);
            Invalidate();
        }

        private void Reload()
        {
            _conns = _db.List();
            if (!_conns.Exists(c => c.Id == _selectedId)) _selectedId = 0;
            Invalidate();
        }

        private void ComputeLayout()
        {
            int W = ClientSize.Width, H = ClientSize.Height;
            int P = S(20), HEAD = S(44), CARDH = S(76), GAP = S(8), CPAD = S(10), BTNH = S(34), STAT = S(20), BARGAP = S(12);
            // Icon-only ⚙ in the top-right of the header (its original spot, right of the "已保存连接" title).
            _rSettings = new Rectangle(W - P - S(40), P, S(40), S(30));
            int by = H - P - STAT - S(8) - BTNH;
            _rAdd = new Rectangle(P, by, S(84), BTNH);
            _rEdit = new Rectangle(P + S(92), by, S(84), BTNH);
            _rConnect = new Rectangle(W - P - S(100), by, S(100), BTNH);
            _rDelete = new Rectangle(_rConnect.Left - S(8) - S(84), by, S(84), BTNH);
            _rList = Rectangle.FromLTRB(P, P + HEAD + BARGAP, W - P, by - BARGAP);

            _cards.Clear();
            int SBW = S(12);   // width reserved on the right for the scrollbar when it's shown
            int n = _conns.Count;
            int contentH = n > 0 ? 2 * CPAD + n * CARDH + (n - 1) * GAP : 0;   // full height all cards need
            int viewH = _rList.Height;
            _maxScroll = Math.Max(0, contentH - viewH);
            if (_scrollY < 0) _scrollY = 0;
            if (_scrollY > _maxScroll) _scrollY = _maxScroll;   // clamp (e.g. after a delete shrinks the list)
            bool showSb = _maxScroll > 0;

            int cardRight = _rList.Right - CPAD - (showSb ? SBW : 0);
            int y = _rList.Top + CPAD - _scrollY;
            foreach (var c in _conns)
            {
                _cards.Add(new CardHit { R = Rectangle.FromLTRB(_rList.Left + CPAD, y, cardRight, y + CARDH), Id = c.Id });
                y += CARDH + GAP;
            }

            // Scrollbar: thumb length ∝ visible fraction, thumb offset ∝ scroll fraction.
            if (showSb)
            {
                int tx = _rList.Right - SBW + S(3);
                _rTrack = Rectangle.FromLTRB(tx, _rList.Top + CPAD, _rList.Right - S(3), _rList.Bottom - CPAD);
                int th = Math.Max(S(24), (int)((long)_rTrack.Height * viewH / contentH));
                int ty = _rTrack.Top + (int)((long)(_rTrack.Height - th) * _scrollY / _maxScroll);
                _rThumb = new Rectangle(_rTrack.Left, ty, _rTrack.Width, th);
            }
            else { _rTrack = Rectangle.Empty; _rThumb = Rectangle.Empty; }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            ComputeLayout();
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.Clear(Pal.Bg);
            int P = S(20);

            // header
            TextRenderer.DrawText(g, "已保存连接", Pal.H1, new Point(P, P - 2), Pal.Dark, TextFormatFlags.NoPadding);
            TextRenderer.DrawText(g, "双击行直接连接", Pal.Small, new Point(P, P + S(24)), Pal.G888, TextFormatFlags.NoPadding);
            DrawGearButton(g, _rSettings, _hover == Hit.Settings);   // top-right header gear

            // list panel
            Fill(g, _rList, Pal.White, S(10));
            Stroke(g, _rList, Pal.Border, S(10), 1);

            // Clip to the panel so scrolled cards are cut at its edges instead of bleeding over the header/buttons.
            // NB: this GDI+ clip governs the GDI+ drawing below (card box, avatar, icon) — but NOT the
            // TextRenderer.DrawText calls, which go through GDI and ignore Graphics.Clip. Card text is clipped
            // separately via DrawTextV(..., clip) so a half-scrolled card's title doesn't spill onto the buttons.
            Rectangle clip = Rectangle.Inflate(_rList, -S(1), -S(1));
            g.SetClip(clip);
            foreach (var ch in _cards)
            {
                if (!ch.R.IntersectsWith(_rList)) continue;   // fully scrolled out — skip
                var rec = _conns.Find(c => c.Id == ch.Id);
                if (rec == null) continue;
                bool sel = ch.Id == _selectedId;
                Fill(g, ch.R, sel ? Pal.SelBg : Pal.White, S(8));
                Stroke(g, ch.R, sel ? Pal.Accent : Pal.CardBd, S(8), sel ? 1.5f : 1f);

                int pad = S(14);
                int circ = S(40);
                var circle = new Rectangle(ch.R.Left + pad, ch.R.Top + (ch.R.Height - circ) / 2, circ, circ);
                using (var b = new SolidBrush(sel ? Pal.Accent : Pal.Circle)) g.FillEllipse(b, circle);
                DrawComputerIcon(g, circle, sel ? Pal.White : Pal.G777);   // monitor glyph

                int tx = circle.Right + S(12);
                int tw = ch.R.Right - tx - S(96);
                TextRenderer.DrawText(g, rec.Name, Pal.NameF, new Rectangle(tx, ch.R.Top + S(14), tw, S(22)),
                    Pal.Dark, TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | ClipText);
                string sub = rec.Host + (string.IsNullOrEmpty(rec.Username) ? "" : "  ·  " + rec.Username);
                TextRenderer.DrawText(g, sub, Pal.Body, new Rectangle(tx, ch.R.Top + S(40), tw, S(20)),
                    Pal.G666, TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | ClipText);
                TextRenderer.DrawText(g, LastUsed(rec.LastUsed), Pal.Small,
                    new Rectangle(ch.R.Right - S(92), ch.R.Top + S(14), S(80), S(20)), Pal.G999,
                    TextFormatFlags.Right | TextFormatFlags.NoPadding | ClipText);
            }
            g.ResetClip();

            // scrollbar (only when the list overflows)
            if (_maxScroll > 0)
            {
                Fill(g, _rTrack, Pal.Circle, _rTrack.Width / 2);
                Fill(g, _rThumb, _draggingThumb ? Pal.G777 : Pal.G999, _rThumb.Width / 2);
            }

            if (_conns.Count == 0)
                TextRenderer.DrawText(g, "还没有连接，点击 添加 新建一个。", Pal.Body,
                    new Rectangle(_rList.Left, _rList.Top + S(40), _rList.Width, S(24)), Pal.G999,
                    TextFormatFlags.HorizontalCenter);

            // bottom button bar
            DrawButton(g, _rAdd, "添加", _hover == Hit.Add, Pal.Accent, Pal.White, false);
            DrawButton(g, _rEdit, "编辑", _hover == Hit.Edit, Pal.White, Pal.G555, true);
            DrawButton(g, _rDelete, "删除", _hover == Hit.Delete, Pal.White, Pal.Dark, true);
            DrawButton(g, _rConnect, "连接", _hover == Hit.Connect, Pal.Accent, Pal.White, false);

            // status
            TextRenderer.DrawText(g, _conns.Count > 0 ? "就绪 · " + _conns.Count + " 个远程连接" : "就绪", Pal.Small,
                new Point(P, ClientSize.Height - S(20)), Pal.G777, TextFormatFlags.NoPadding);
        }

        // TextRenderer draws via GDI, which by default ignores the GDI+ Graphics.Clip — so a partially-scrolled
        // card's text would spill past the panel (over the header/buttons) even though its GDI+-drawn box is
        // clipped. PreserveGraphicsClipping makes TextRenderer honour the active Graphics.Clip, cutting the text
        // at the panel edge to match. (Applied only to the in-panel card text, not the header/buttons/status.)
        private const TextFormatFlags ClipText = TextFormatFlags.PreserveGraphicsClipping;

        private void DrawButton(Graphics g, Rectangle r, string text, bool hover, Color fill, Color fore, bool border)
        {
            Color f = fill;
            if (hover)
            {
                if (fill == Pal.Accent) f = Pal.AccentH;
                else if (fill == Pal.White) f = Pal.BtnH;
            }
            Fill(g, r, f, S(6));
            if (border) Stroke(g, r, Pal.BtnBd, S(6), 1);
            TextRenderer.DrawText(g, text, Pal.BtnF, r, fore,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }

        // Connection icon: a desktop-computer glyph (monitor + stand) drawn into the avatar circle —
        // the same icon for every entry (not the name's initial). Drawn with GDI vectors so it stays crisp at
        // any DPI (Segoe UI Emoji's 🖥 doesn't render reliably under GDI). Designed for a 40px circle, scaled.
        private static void DrawComputerIcon(Graphics g, Rectangle circle, Color color)
        {
            float u = circle.Width / 40f;
            float cx = circle.Left + circle.Width / 2f, cy = circle.Top + circle.Height / 2f;
            float mw = 22f * u, mh = 15f * u;
            float sx = cx - mw / 2f, sy = cy - 9f * u;     // screen rect, biased up so the stand fits centred
            using (var pen = new Pen(color, Math.Max(1.6f, 2.1f * u)))
            {
                pen.StartCap = pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                using (var screen = RoundRectF(new RectangleF(sx, sy, mw, mh), 2.5f * u)) g.DrawPath(pen, screen);
                g.DrawLine(pen, cx, sy + mh, cx, sy + mh + 3f * u);                                   // neck
                g.DrawLine(pen, cx - 6f * u, sy + mh + 3f * u, cx + 6f * u, sy + mh + 3f * u);        // base
            }
        }

        private static GraphicsPath RoundRectF(RectangleF r, float rad)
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

        // Icon-only settings button: a ⚙ gear glyph centred in a bordered box, no text.
        private static readonly Font GearF = new Font("Segoe UI Symbol", 17f);
        private void DrawGearButton(Graphics g, Rectangle r, bool hover)
        {
            Fill(g, r, hover ? Pal.BtnH : Pal.White, S(6));
            Stroke(g, r, Pal.BtnBd, S(6), 1);
            // The ⚙ glyph sits ~1.5px low within its line box, so VerticalCenter alone leaves it visibly low.
            // Nudge the text rect up so the VISIBLE gear centres in the button.
            var gr = r; gr.Offset(0, -S(2));
            TextRenderer.DrawText(g, "⚙", GearF, gr, Pal.Dark,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        private static void Fill(Graphics g, Rectangle r, Color c, int radius)
        {
            using (var p = Pal.Round(r, radius)) using (var b = new SolidBrush(c)) g.FillPath(b, p);
        }

        private static void Stroke(Graphics g, Rectangle r, Color c, int radius, float w)
        {
            var rr = new Rectangle(r.Left, r.Top, r.Width - 1, r.Height - 1);
            using (var p = Pal.Round(rr, radius)) using (var pen = new Pen(c, w)) g.DrawPath(pen, p);
        }

        private static string LastUsed(long t)
        {
            if (t <= 0) return "未使用";
            var dt = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(t).ToLocalTime();
            return dt.ToString("MM-dd HH:mm");
        }

        // ── input ────────────────────────────────────────────────────────────────
        private Hit HitTest(Point p, out long cardId)
        {
            cardId = -1;
            if (_rSettings.Contains(p)) return Hit.Settings;
            if (_rAdd.Contains(p)) return Hit.Add;
            if (_rEdit.Contains(p)) return Hit.Edit;
            if (_rDelete.Contains(p)) return Hit.Delete;
            if (_rConnect.Contains(p)) return Hit.Connect;
            if (_rList.Contains(p))   // only rows inside the (clipped) list panel are hittable
                foreach (var ch in _cards)
                    if (ch.R.Contains(p)) { cardId = ch.Id; return Hit.Card; }
            return Hit.None;
        }

        private static int Clamp(int v, int lo, int hi) => v < lo ? lo : (v > hi ? hi : v);

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (_maxScroll <= 0) return;
            _scrollY = Clamp(_scrollY - (e.Delta / 120) * S(48), 0, _maxScroll);   // ~⅔ card per notch
            Invalidate();
        }

        // Map a thumb-top position (physical px) to a scroll offset, then clamp.
        private void ScrollThumbTo(int thumbTop)
        {
            int span = _rTrack.Height - _rThumb.Height;
            _scrollY = span <= 0 ? 0 : Clamp((int)((long)(thumbTop - _rTrack.Top) * _maxScroll / span), 0, _maxScroll);
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (_draggingThumb) { ScrollThumbTo(e.Y - _dragGrabDy); return; }
            long cid;
            Hit h = HitTest(e.Location, out cid);
            Hit btn = (h == Hit.Card || h == Hit.None) ? Hit.None : h;
            if (btn != _hover || cid != _hoverCard)
            {
                _hover = btn; _hoverCard = cid;
                Cursor = (h == Hit.None) ? Cursors.Default : Cursors.Hand;
                Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            // Scrollbar takes precedence over the cards underneath it.
            if (_maxScroll > 0 && e.Button == MouseButtons.Left)
            {
                if (_rThumb.Contains(e.Location)) { _draggingThumb = true; _dragGrabDy = e.Y - _rThumb.Top; return; }
                if (_rTrack.Contains(e.Location)) { _draggingThumb = true; _dragGrabDy = _rThumb.Height / 2; ScrollThumbTo(e.Y - _dragGrabDy); return; }
            }
            long cid;
            Hit h = HitTest(e.Location, out cid);
            // WinForms raises MouseDown again for WM_LBUTTONDBLCLK (Clicks=2), so without this a double-clicked
            // button fires twice — e.g. 连接 spawning two session processes, the second kicking the first's
            // session. Cards keep handling it: their double-click action lives in OnMouseDoubleClick.
            if (e.Clicks > 1 && h != Hit.Card) return;
            switch (h)
            {
                case Hit.Card: _selectedId = cid; Invalidate(); break;
                case Hit.Settings: OpenSettings(); break;
                case Hit.Add: OnAdd(); break;
                case Hit.Edit: OnEdit(); break;
                case Hit.Delete: OnDelete(); break;
                case Hit.Connect: OnConnect(); break;
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (_draggingThumb) { _draggingThumb = false; Invalidate(); }
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            long cid;
            if (HitTest(e.Location, out cid) == Hit.Card)
            {
                _selectedId = cid;
                OnConnect();
            }
        }

        private ConnectionRecord Selected() => _conns.Find(c => c.Id == _selectedId);

        private void OnAdd()
        {
            using (var f = new EditForm(new ConnectionRecord(), _db))
                if (f.ShowDialog(this) == DialogResult.OK)
                {
                    if (_db.Insert(f.Result) <= 0) WriteFailed("添加连接");
                    Reload();
                }
        }

        // A failed write (e.g. another mrdp instance holding the DB past the busy timeout) must not vanish
        // silently — the dialog has already closed, so the user would believe the change was saved.
        private void WriteFailed(string what)
        {
            MessageBox.Show(this, what + "失败：数据库写入未成功（可能有其它 mrdp 实例正占用数据库），请重试。",
                "mrdp", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        private void OnEdit()
        {
            var r = Selected();
            if (r == null) return;
            using (var f = new EditForm(r, _db))
                if (f.ShowDialog(this) == DialogResult.OK)
                {
                    if (!_db.Update(f.Result)) WriteFailed("保存连接");
                    Reload();
                }
        }

        private void OnDelete()
        {
            var r = Selected();
            if (r == null) return;
            if (MessageBox.Show(this, "确定要删除连接 “" + r.Name + "” 吗？", "确认删除",
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
            {
                if (!_db.Remove(r.Id)) WriteFailed("删除连接");
                Reload();
            }
        }

        private void OpenSettings()
        {
            using (var f = new SettingsForm(_db)) f.ShowDialog(this);
            Reload();
        }

        private void OnConnect()
        {
            var r = Selected();
            if (r != null) SpawnSession(r);
        }

        // Quote one argv element per the CommandLineToArgvW rules the child's Main(string[]) is parsed by:
        // backslashes are doubled only when they immediately precede a quote (or the closing quote), and an
        // embedded " becomes \". Naive `\"` wrapping breaks on values ending in a backslash (e.g. a name like
        // `Server\` → `"Server\"` would swallow the closing quote). Always wrapped so empty values round-trip.
        private static string Q(string v)
        {
            v = v ?? "";
            var sb = new StringBuilder();
            sb.Append('"');
            int bs = 0;
            foreach (char c in v)
            {
                if (c == '\\') { bs++; continue; }
                if (c == '"') { sb.Append('\\', bs * 2 + 1); sb.Append('"'); }
                else { sb.Append('\\', bs); sb.Append(c); }
                bs = 0;
            }
            sb.Append('\\', bs * 2);   // trailing backslashes doubled so they don't escape the closing quote
            sb.Append('"');
            return sb.ToString();
        }

        private void SpawnSession(ConnectionRecord rec)
        {
            // If the saved connection has no user or no password, prompt for credentials at connect time
            // (used for this session only, never written back — more secure than storing them).
            string user = rec.Username ?? "", pass = rec.Password ?? "";
            if (string.IsNullOrEmpty(user) || string.IsNullOrEmpty(pass))
            {
                using (var cp = new CredPromptForm(rec.Name, user, pass))
                {
                    if (cp.ShowDialog(this) != DialogResult.OK) return;   // cancelled → don't connect
                    user = cp.Username; pass = cp.Password;
                }
            }

            _db.TouchLastUsed(rec.Id);

            string args = "--session --id " + rec.Id
                + " --name " + Q(rec.Name) + " --host " + Q(rec.Host)
                + " --user " + Q(user) + " --domain " + Q(rec.Domain);
            if (rec.WindowMode != ConnectionRecord.WinModeDefault)
                args += " --winmode " + rec.WindowMode;    // 连接边框: 1=无边框全屏 2=全屏(最大化)
            if (rec.DisableClipboard) args += " --noclip"; // disable clipboard redirection (no copy-paste to local)
            if (rec.DpiMode != ConnectionRecord.DpiModeAdaptive)
                args += " --dpimode " + rec.DpiMode;       // 远端缩放: 1=100%拉伸(虚拟化) 2=100%清晰1:1
            args += " --color " + rec.ColorDepth;          // session color depth (bandwidth vs quality)
            if (Mrdp.Log.Enabled) args += " --log";        // only log in children when logging is turned on

            // 代理：启动器（唯一开库的进程）先决定这次连接到底走不走代理 —— 连接自己的代理优先，其次全局
            // 默认代理。口令和会话口令一样走私有环境变量，不上命令行。
            var proxy = _db.ResolveProxy(rec);
            if (proxy != null)
                args += " --proxy " + proxy.Kind + " --proxyhost " + Q(proxy.Host)
                      + " --proxyport " + proxy.Port + " --proxyuser " + Q(proxy.Username);

            var psi = new ProcessStartInfo(Application.ExecutablePath, args) { UseShellExecute = false };
            psi.EnvironmentVariables[SessionArgs.PasswordEnvVar] = pass;   // off the command line
            if (proxy != null) psi.EnvironmentVariables[SessionArgs.ProxyPasswordEnvVar] = proxy.Password ?? "";
            // 100%拉伸 mode: force the child PROCESS DPI-unaware via the Windows compat-layer shim (same
            // engine as the exe-properties "override high DPI" checkbox; read from the child's own
            // environment at process creation, overriding the PerMonitorV2 manifest). It must be process-
            // wide: mstscax creates windows from its OWN worker threads, which a thread-level override in
            // the child can never reach — one stray PerMonitorV2 child inside the virtualized session
            // window is exactly what leaves the desktop sitting small in a gray area.
            if (rec.DpiMode == ConnectionRecord.DpiMode100Stretch)
                psi.EnvironmentVariables["__COMPAT_LAYER"] = "DPIUNAWARE";
            // Pre-connect command: hand it to the session child (off the command line — it may contain
            // secrets). The child runs it bound to a kill-on-close job so it dies when the window closes.
            if (rec.PrecmdEnabled && rec.Precmd.Trim().Length > 0)
                psi.EnvironmentVariables[SessionArgs.PrecmdEnvVar] = rec.Precmd;
            try
            {
                var p = Process.Start(psi);
                // With logging on, record how each session child ends. A native mstscax crash kills the child
                // with NO managed event and no log line of its own — the window just vanishes; this launcher-
                // side exit code (e.g. 0xC0000005) is then the only trace of what happened.
                if (p != null && Mrdp.Log.Enabled)
                {
                    int pid = p.Id;
                    p.Exited += (s, e) =>
                    {
                        try { Mrdp.Log.Line("session child pid=" + pid + " exited code=0x" + ((uint)p.ExitCode).ToString("X8")); }
                        catch { }
                        finally { p.Dispose(); }
                    };
                    p.EnableRaisingEvents = true;   // AFTER subscribing — an instant child death still fires Exited
                }
                else if (p != null) p.Dispose();
            }
            catch (Exception ex) { MessageBox.Show(this, "启动会话失败: " + ex.Message, "mrdp", MessageBoxButtons.OK, MessageBoxIcon.Error); }
            Reload();
        }
    }
}
