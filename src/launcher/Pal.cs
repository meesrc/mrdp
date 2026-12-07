using System.Drawing;
using System.Drawing.Drawing2D;

namespace Mrdp.Launcher
{
    // The light theme palette, fonts and rounded-rect helper shared by the launcher and dialogs.
    internal static class Pal
    {
        private static Icon _appIcon;
        private static bool _appIconTried;
        // The exe's own icon (set via <ApplicationIcon>), for window title bars / taskbar.
        public static Icon AppIcon
        {
            get
            {
                if (!_appIconTried)
                {
                    _appIconTried = true;
                    try { _appIcon = Icon.ExtractAssociatedIcon(System.Windows.Forms.Application.ExecutablePath); }
                    catch { _appIcon = null; }
                }
                return _appIcon;
            }
        }

        private static Color C(int rgb) => Color.FromArgb((rgb >> 16) & 0xff, (rgb >> 8) & 0xff, rgb & 0xff);

        public static readonly Color Bg = C(0xf7f8fa);
        public static readonly Color White = C(0xffffff);
        public static readonly Color Accent = C(0x4f8cff);
        public static readonly Color AccentH = C(0x3a78ec);
        public static readonly Color Border = C(0xececec);
        public static readonly Color CardBd = C(0xe6e6e6);
        public static readonly Color SelBg = C(0xeef4ff);
        public static readonly Color Circle = C(0xf1f3f5);
        public static readonly Color BtnH = C(0xf0f0f0);
        public static readonly Color BtnBd = C(0xd8d8d8);
        public static readonly Color Dark = C(0x1a1a1a);
        public static readonly Color G555 = C(0x555555);
        public static readonly Color G666 = C(0x666666);
        public static readonly Color G777 = C(0x777777);
        public static readonly Color G888 = C(0x888888);
        public static readonly Color G999 = C(0x999999);
        public static readonly Color Err = C(0xd63a3a);

        private const string Family = "Microsoft YaHei UI";
        public static readonly Font H1 = new Font(Family, 13.5f, FontStyle.Bold);
        public static readonly Font NameF = new Font(Family, 11.25f, FontStyle.Bold);
        public static readonly Font Body = new Font(Family, 9.75f);
        public static readonly Font Small = new Font(Family, 9f);
        public static readonly Font BtnF = new Font(Family, 10.5f);

        // A rounded-rectangle path for fills/strokes (radius in pixels).
        public static GraphicsPath Round(Rectangle r, int radius)
        {
            int d = radius * 2;
            var p = new GraphicsPath();
            if (radius <= 0) { p.AddRectangle(r); return p; }
            p.AddArc(r.Left, r.Top, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }
}
