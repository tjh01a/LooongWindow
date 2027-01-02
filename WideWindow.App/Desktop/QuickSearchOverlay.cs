using WideWindow.Core;
using WideWindow.Interop;

namespace WideWindow.Desktop;

/// <summary>
/// Ultra-lightweight Win11 Acrylic frosted-glass quick-search overlay (ZERO WPF!).
/// Pops up at the current mouse cursor position via global hotkey or desktop '/'.
/// Click / Enter opens directly on the current screen (without jumping back to home screen);
/// Shift+Enter locates & scrolls to the icon.
/// </summary>
internal sealed class QuickSearchOverlay : Form
{
    public readonly record struct SearchEntry(string Key, string DisplayName, int ScreenNumber);

    private readonly IReadOnlyList<SearchEntry> _allEntries;
    private readonly Action<string, bool> _onSelect; // (key, locateOnly)
    private readonly TextBox _input;
    private readonly ListBox _list;
    private readonly List<SearchEntry> _filtered = new();
    private readonly Font _inputFont;
    private readonly Font _itemFont;
    private readonly SolidBrush _selectedBgBrush = new(Color.FromArgb(62, 128, 224));
    private readonly SolidBrush _normalBgBrush = new(Color.FromArgb(24, 26, 32));
    private int _hoverIndex = -1;
    private bool _committed;

    public QuickSearchOverlay(
        IReadOnlyList<SearchEntry> entries,
        Rectangle workBounds,
        Point cursorScreenPt,
        uint dpi,
        Action<string, bool> onSelect)
    {
        _allEntries = entries;
        _onSelect = onSelect;

        float scale = Math.Max(1f, dpi / 96f);
        int width = (int)Math.Round(420 * scale);
        int height = (int)Math.Round(320 * scale);
        int margin = (int)Math.Round(10 * scale);

        int x = Math.Clamp(cursorScreenPt.X - width / 2, workBounds.Left + margin, Math.Max(workBounds.Left + margin, workBounds.Right - width - margin));
        int y = cursorScreenPt.Y + (int)Math.Round(14 * scale);
        if (y + height + margin > workBounds.Bottom)
        {
            y = Math.Max(workBounds.Top + margin, cursorScreenPt.Y - height - (int)Math.Round(14 * scale));
        }

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Color.FromArgb(24, 26, 32);
        Opacity = 0.88;
        Padding = new Padding((int)Math.Round(12 * scale));
        Bounds = new Rectangle(x, y, width, height);

        _inputFont = new Font("Microsoft YaHei UI", 13f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
        _itemFont = new Font("Microsoft YaHei UI", 12f * scale, FontStyle.Regular, GraphicsUnit.Pixel);

        _input = new TextBox
        {
            Dock = DockStyle.Top,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = Color.FromArgb(38, 42, 52),
            ForeColor = Color.White,
            Font = _inputFont,
            PlaceholderText = Loc.IsEnglish
                ? "Search icons... (Click/Enter: Open here, Shift+Enter: Locate)"
                : "跨屏搜索图标...（点击/回车原地打开，Shift+回车定位）"
        };

        _list = new ListBox
        {
            Dock = DockStyle.Fill,
            BorderStyle = BorderStyle.None,
            BackColor = Color.FromArgb(24, 26, 32),
            ForeColor = Color.FromArgb(236, 240, 248),
            Font = _itemFont,
            IntegralHeight = false,
            DrawMode = DrawMode.OwnerDrawFixed,
            ItemHeight = (int)Math.Round(30 * scale)
        };
        _list.DrawItem += OnDrawItem;
        _list.MouseMove += (_, e) =>
        {
            int idx = _list.IndexFromPoint(e.Location);
            if (idx != _hoverIndex)
            {
                _hoverIndex = idx;
                if (idx >= 0 && idx < _list.Items.Count) _list.SelectedIndex = idx;
                _list.Invalidate();
            }
        };
        _list.MouseClick += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            int idx = _list.IndexFromPoint(e.Location);
            if (idx >= 0 && idx < _filtered.Count)
            {
                _list.SelectedIndex = idx;
                CommitSelection(locateOnly: (ModifierKeys & Keys.Shift) != 0);
            }
        };

        Controls.Add(_list);
        Controls.Add(new Panel { Dock = DockStyle.Top, Height = (int)Math.Round(8 * scale), BackColor = BackColor });
        Controls.Add(_input);

        _input.TextChanged += (_, _) => RebuildFilter();
        _input.KeyDown += OnInputKeyDown;
        _list.KeyDown += OnInputKeyDown;
        Deactivate += (_, _) => CloseSafely();

        RebuildFilter();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int dark = 1;
        Win32.DwmSetWindowAttribute(Handle, Win32.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        int round = Win32.DWMWCP_ROUND;
        Win32.DwmSetWindowAttribute(Handle, Win32.DWMWA_WINDOW_CORNER_PREFERENCE, ref round, sizeof(int));
        var margins = new Win32.MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
        Win32.DwmExtendFrameIntoClientArea(Handle, ref margins);
        int acrylic = Win32.DWMSBT_TRANSIENTWINDOW;
        Win32.DwmSetWindowAttribute(Handle, Win32.DWMWA_SYSTEMBACKDROP_TYPE, ref acrylic, sizeof(int));
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Win32.SetForegroundWindow(Handle);
        _input.Focus();
    }

    private void RebuildFilter()
    {
        string q = _input.Text.Trim();
        _filtered.Clear();

        if (string.IsNullOrEmpty(q))
        {
            for (int i = 0; i < Math.Min(40, _allEntries.Count); i++)
            {
                _filtered.Add(_allEntries[i]);
            }
        }
        else
        {
            foreach (var item in _allEntries)
            {
                if (item.DisplayName.StartsWith(q, StringComparison.CurrentCultureIgnoreCase))
                    _filtered.Add(item);
            }
            foreach (var item in _allEntries)
            {
                if (!item.DisplayName.StartsWith(q, StringComparison.CurrentCultureIgnoreCase) &&
                    item.DisplayName.Contains(q, StringComparison.CurrentCultureIgnoreCase))
                {
                    _filtered.Add(item);
                }
            }
        }

        _list.BeginUpdate();
        _list.Items.Clear();
        for (int i = 0; i < _filtered.Count; i++)
        {
            _list.Items.Add(_filtered[i]);
        }
        if (_filtered.Count > 0) _list.SelectedIndex = 0;
        _list.EndUpdate();
    }

    private void OnDrawItem(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= _filtered.Count) return;
        var entry = _filtered[e.Index];
        bool selected = (e.State & DrawItemState.Selected) != 0;

        var bg = selected ? _selectedBgBrush : _normalBgBrush;
        e.Graphics.FillRectangle(bg, e.Bounds);

        string badge = Loc.IsEnglish ? $"Screen {entry.ScreenNumber}" : $"第 {entry.ScreenNumber} 屏";
        Size badgeSize = TextRenderer.MeasureText(badge, _itemFont);
        var badgeRect = new Rectangle(
            e.Bounds.Right - badgeSize.Width - 10,
            e.Bounds.Top + (e.Bounds.Height - badgeSize.Height) / 2,
            badgeSize.Width + 6,
            badgeSize.Height);
        var nameRect = new Rectangle(
            e.Bounds.Left + 8,
            e.Bounds.Top + (e.Bounds.Height - badgeSize.Height) / 2,
            Math.Max(40, badgeRect.Left - e.Bounds.Left - 14),
            badgeSize.Height);

        TextRenderer.DrawText(
            e.Graphics,
            entry.DisplayName,
            _itemFont,
            nameRect,
            Color.White,
            TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(
            e.Graphics,
            badge,
            _itemFont,
            badgeRect,
            selected ? Color.FromArgb(225, 240, 255) : Color.FromArgb(148, 163, 184),
            TextFormatFlags.Right | TextFormatFlags.NoPrefix);
    }

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape)
        {
            e.Handled = true;
            e.SuppressKeyPress = true;
            CloseSafely();
        }
        else if (e.KeyCode == Keys.Down)
        {
            e.Handled = true;
            if (_list.Items.Count > 0)
            {
                _list.SelectedIndex = (_list.SelectedIndex + 1) % _list.Items.Count;
            }
        }
        else if (e.KeyCode == Keys.Up)
        {
            e.Handled = true;
            if (_list.Items.Count > 0)
            {
                _list.SelectedIndex = (_list.SelectedIndex - 1 + _list.Items.Count) % _list.Items.Count;
            }
        }
        else if (e.KeyCode == Keys.Enter)
        {
            e.Handled = true;
            e.SuppressKeyPress = true;
            CommitSelection(locateOnly: e.Shift);
        }
    }

    private void CommitSelection(bool locateOnly)
    {
        if (_committed) return;
        if (_list.SelectedIndex < 0 || _list.SelectedIndex >= _filtered.Count)
        {
            CloseSafely();
            return;
        }
        _committed = true;
        string key = _filtered[_list.SelectedIndex].Key;
        CloseSafely();
        _onSelect(key, locateOnly);
    }

    private void CloseSafely()
    {
        if (!IsDisposed)
        {
            Close();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inputFont.Dispose();
            _itemFont.Dispose();
            _selectedBgBrush.Dispose();
            _normalBgBrush.Dispose();
        }
        base.Dispose(disposing);
    }
}
