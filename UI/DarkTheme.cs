using System.Runtime.InteropServices;

namespace BdaSignalRadar.UI;

/// <summary>
/// Technical dark-mode palette and styling helpers inspired by RF/broadcast analyzers.
/// </summary>
public static class DarkTheme
{
    public static readonly Color BgWindow = Color.FromArgb(15, 19, 26);
    public static readonly Color BgSurface = Color.FromArgb(23, 29, 39);
    public static readonly Color BgElevated = Color.FromArgb(30, 38, 51);
    public static readonly Color BgInput = Color.FromArgb(20, 26, 36);
    public static readonly Color BgConsole = Color.FromArgb(12, 16, 22);
    public static readonly Color BorderSubtle = Color.FromArgb(42, 53, 70);
    public static readonly Color BorderStrong = Color.FromArgb(58, 74, 98);

    public static readonly Color TextPrimary = Color.FromArgb(232, 238, 248);
    public static readonly Color TextSecondary = Color.FromArgb(148, 164, 188);
    public static readonly Color TextMuted = Color.FromArgb(104, 119, 142);

    public static readonly Color AccentBlue = Color.FromArgb(45, 127, 249);
    public static readonly Color AccentCyan = Color.FromArgb(0, 212, 255);
    public static readonly Color AccentEmerald = Color.FromArgb(0, 230, 118);
    public static readonly Color AccentAmber = Color.FromArgb(255, 179, 0);
    public static readonly Color AccentRed = Color.FromArgb(255, 82, 82);

    public static readonly Font UiFont = new("Segoe UI", 9.5f, FontStyle.Regular);
    public static readonly Font UiBoldFont = new("Segoe UI", 9.5f, FontStyle.Bold);
    public static readonly Font SmallFont = new("Segoe UI", 8.5f, FontStyle.Regular);
    public static readonly Font HeaderFont = new("Segoe UI", 10.5f, FontStyle.Bold);
    public static readonly Font MonoFont = new("Consolas", 9.0f, FontStyle.Regular);
    public static readonly Font MonoBoldFont = new("Consolas", 9.5f, FontStyle.Bold);

    private const int DwmwaUseImmersiveDarkMode = 20;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public static void EnableDarkTitleBar(Form form)
    {
        try
        {
            if (form.Handle == IntPtr.Zero) return;
            int enabled = 1;
            _ = DwmSetWindowAttribute(form.Handle, DwmwaUseImmersiveDarkMode, ref enabled, sizeof(int));
        }
        catch
        {
            // Ignore on older Windows versions where DWM attribute 20 is unsupported
        }
    }

    public static Button CreateButton(string text, Color accentBg, int width = 120, int height = 30)
    {
        var btn = new Button
        {
            Text = text,
            Width = width,
            Height = height,
            FlatStyle = FlatStyle.Flat,
            BackColor = accentBg,
            ForeColor = TextPrimary,
            Font = UiBoldFont,
            Cursor = Cursors.Hand,
            UseVisualStyleBackColor = false
        };
        btn.FlatAppearance.BorderSize = 1;
        btn.FlatAppearance.BorderColor = ControlPaint.Light(accentBg, 0.25f);
        btn.FlatAppearance.MouseOverBackColor = ControlPaint.Light(accentBg, 0.12f);
        btn.FlatAppearance.MouseDownBackColor = ControlPaint.Dark(accentBg, 0.12f);
        return btn;
    }

    public static ComboBox CreateComboBox(int width)
    {
        return new ComboBox
        {
            Width = width,
            DropDownStyle = ComboBoxStyle.DropDownList,
            FlatStyle = FlatStyle.Flat,
            BackColor = BgInput,
            ForeColor = TextPrimary,
            Font = UiFont
        };
    }

    public static void StyleDataGridView(DataGridView grid)
    {
        grid.BackgroundColor = BgConsole;
        grid.GridColor = BorderSubtle;
        grid.BorderStyle = BorderStyle.FixedSingle;
        grid.EnableHeadersVisualStyles = false;
        grid.AllowUserToAddRows = false;
        grid.AllowUserToDeleteRows = false;
        grid.AllowUserToResizeRows = false;
        grid.ReadOnly = true;
        grid.MultiSelect = false;
        grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        grid.RowHeadersVisible = false;
        grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
        grid.RowTemplate.Height = 30;
        grid.ColumnHeadersHeight = 34;
        grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        grid.ColumnHeadersBorderStyle = DataGridViewHeaderBorderStyle.Single;
        grid.CellBorderStyle = DataGridViewCellBorderStyle.SingleHorizontal;

        grid.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = BgElevated,
            ForeColor = TextSecondary,
            Font = UiBoldFont,
            Alignment = DataGridViewContentAlignment.MiddleLeft,
            SelectionBackColor = BgElevated,
            SelectionForeColor = TextSecondary
        };

        grid.DefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = BgSurface,
            ForeColor = TextPrimary,
            Font = MonoFont,
            SelectionBackColor = Color.FromArgb(32, 62, 108),
            SelectionForeColor = Color.White,
            Padding = new Padding(6, 0, 6, 0)
        };

        grid.AlternatingRowsDefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = Color.FromArgb(19, 24, 33),
            ForeColor = TextPrimary,
            Font = MonoFont,
            SelectionBackColor = Color.FromArgb(32, 62, 108),
            SelectionForeColor = Color.White,
            Padding = new Padding(6, 0, 6, 0)
        };
    }
}
