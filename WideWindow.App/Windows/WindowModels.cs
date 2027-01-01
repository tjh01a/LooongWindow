namespace WideWindow.Windows;

public sealed class SavedWindowState
{
    public long Hwnd { get; set; }
    public uint Pid { get; set; }
    public string ClassName { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public int OrigX { get; set; }
    public int OrigY { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public double VirtualX { get; set; }
}

public sealed class WindowRecoverySnapshot
{
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public int ScreenWidth { get; set; }
    public int ScreenHeight { get; set; }
    public int WorkLeft { get; set; }
    public int WorkTop { get; set; }
    public int WorkWidth { get; set; }
    public int WorkHeight { get; set; }
    public int OwnerPid { get; set; }
    public List<SavedWindowState> Windows { get; set; } = new();
}
