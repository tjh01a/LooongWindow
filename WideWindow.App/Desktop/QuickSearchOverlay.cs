using WideWindow.Core;
using WideWindow.Interop;

namespace WideWindow.Desktop;

/// <summary>
/// Ultra-lightweight native WinForms + Win11 DWM rounded quick-search overlay (ZERO WPF!).
/// Triggered on the desktop via '/' or 'Ctrl+Space' to jump across all ultrawide screens to any icon.
/// </summary>
internal sealed class QuickSearchOverlay : Form
{
    public readonly record struct SearchEntry(string Key, string DisplayName, int ScreenNumber);

    private readonly IReadOnlyList<SearchEntry> _allEntries;
    private readonly Action<string, bool> _onSelect; // (key, openImmediately)
    private readonly TextBox _input;
    private readonly ListBox _list;
    private readonly List<SearchEntry> _filtered = new();
    private readonly Font _inputFont;
    private readonly Font _itemFont;
    private bool _committed;

    public QuickSearchOverlay(
        IReadOnlyList<SearchEntry> entries,
        Rectangle monitorBounds,
        uint dpi,
        Action<string, bool> onSelect)
    {
        _allEntries = entries;
        _onSelect = onSelect;

        float scale = Math.Max(1f, dpi / 96f);
        int width = (int)Math.Round(460 * scale);
        int height = (int)Math.Round(340 * scale);

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Color.FromArgb(30, 32, 38);
        Padding = new Padding((int)Math.Round(12 * scale));
        Bounds = new Rectangle(
            monitorBounds.Left + (monitorBounds.Width - width) / 2,
            monitorBounds.Top + (int)Math.Round(monitorBounds.Height * 0.22),
            width,
            height);

        _inputFont = new Font("Microsoft YaHei UI", 13f * scale, FontStyle.Regular, GraphicsUnit.Pixel);
        _itemFont = new Font("Microsoft YaHei UI", 12f * scale, FontStyle.Regular, GraphicsUnit.Pixel);

        _input = new TextBox
        {
            Dock = DockStyle.Top,
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = Color.FromArgb(44, 47, 56),
            ForeColor = Color.White,
            Font = _inputFont,
            PlaceholderText = Loc.IsEnglish
                ? "Search desktop icons across all screens... (Enter: Jump, Ctrl+Enter: Open)"
                : "跨屏搜索桌面图标... (回车跳转，Ctrl+回车直接打开)"
        };

        _list = new ListBox
        {
            Dock = DockStyle.Fill,
            BorderStyle = BorderStyle.None,
            BackColor = Color.FromArgb(30, 32, 38),
            ForeColor = Color.FromArgb(236, 240, 248),
            Font = _itemFont,
            IntegralHeight = false,
            DrawMode = DrawMode.OwnerDrawFixed,
            ItemHeight = (int)Math.Round(30 * scale)
        };
        _list.DrawItem += OnDrawItem;
        _list.DoubleClick += (_, _) => CommitSelection(openImmediately: true);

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
            // Prioritize prefix matches before substring matches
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

        using var bg = new SolidBrush(selected ? Color.FromArgb(56, 118, 210) : Color.FromArgb(30, 32, 38));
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
            CommitSelection(openImmediately: e.Control);
        }
    }

    private void CommitSelection(bool openImmediately)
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
        _onSelect(key, openImmediately);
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
        }
        base.Dispose(disposing);
    }
}
