using System.Drawing;

namespace DesktopClone.Host
{
    /// <summary>宿主窗口的深色配色与字体令牌。</summary>
    internal static class HostPalette
    {
        private const string IconFontFamily = "Segoe MDL2 Assets";

        internal static readonly Color SurfaceWindow = ColorTranslator.FromHtml("#20242B");
        internal static readonly Color SurfaceInset = ColorTranslator.FromHtml("#141B26");
        internal static readonly Color SurfaceCard = ColorTranslator.FromHtml("#1E2734");
        internal static readonly Color BorderSubtle = ColorTranslator.FromHtml("#2B3545");
        internal static readonly Color BorderDefault = ColorTranslator.FromHtml("#354152");
        internal static readonly Color TextPrimary = ColorTranslator.FromHtml("#E6EBF2");
        internal static readonly Color Accent = ColorTranslator.FromHtml("#8CABFF");
        internal static readonly Color DangerSubtle = ColorTranslator.FromHtml("#3A2326");
        internal static readonly Color DangerBorder = ColorTranslator.FromHtml("#6B3A3A");
        internal static readonly Color DangerText = ColorTranslator.FromHtml("#FFB7AD");
        internal static readonly Font BodyFont = new Font("Microsoft YaHei UI", 9f);

        /// <summary>图标字体；系统没有该字体时为 null，按钮只显示文字。</summary>
        internal static readonly Font IconFont = CreateIconFont();

        private static Font CreateIconFont()
        {
            // GDI+ 找不到字体时会静默替换成默认字体，私有区码位会画成方框，必须核对名字。
            Font font = new Font(IconFontFamily, 10f);
            if (font.Name == IconFontFamily)
            {
                return font;
            }
            font.Dispose();
            return null;
        }
    }
}
